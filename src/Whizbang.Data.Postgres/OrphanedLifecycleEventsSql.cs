// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The lifecycle reconciliation both Postgres work coordinators run: the completion marker a finished lifecycle writes,
/// and the replay's reads behind <see cref="Whizbang.Core.Messaging.IWorkCoordinator.GetOrphanedLifecycleEventsAsync"/>
/// and <see cref="Whizbang.Core.Messaging.IWorkCoordinator.CountOrphanedLifecycleEventsAsync"/>, with the envelope each
/// orphan is replayed with. The query texts are held apart so a plan-shape test can EXPLAIN the very text the coordinator
/// runs.
/// </summary>
/// <remarks>
/// <para>
/// The Dapper coordinator used to inherit the interface's inert defaults for both, so on that driver no completion was
/// recorded and the startup reconciliation found nothing to replay, however many lifecycles a crash had orphaned (#2051).
/// </para>
/// <para>
/// A window is read in slices of <see cref="Slice"/> (#3335). No B-tree index leads with <c>created_at</c> for every
/// event, so a statement over a whole day reads and sorts the whole day for each page of 100 events, and a backlog would
/// cost its length times the day. A slice reads its own hour through the BRIN index, and no statement runs longer than
/// one hour of events takes.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/storage-maintenance#brin-indexes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/BrinIndexCandidatesTests.cs:TheOrphanedLifecycleQuery_ReadsTheWindowThroughTheBrinIndexAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrphanedLifecycleReplaySqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperLifecycleAndCatalogTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Identifiers cannot be parameterized: the schema prefix is built by PgIdentifier and the object names are constants. Every value is a bound parameter.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3265:Non-flags enums should not be used in bitwise operations", Justification = "NpgsqlDbType composes Array with the element type by design.")]
internal static class OrphanedLifecycleEventsSql {
  /// <summary>A stored event the reconciliation found orphaned, as read.</summary>
  internal sealed record Row(Guid EventId, Guid StreamId, string EventData, string EventType, string? Scope, DateTimeOffset CreatedAt, string? Metadata);

  /// <summary>The rows of one page, and where the next one starts; null when the window is read to its end.</summary>
  internal readonly record struct Page(IReadOnlyList<Row> Rows, OrphanedLifecyclePosition? Next);

  /// <summary>
  /// Runs one statement on a coordinator's command, given the command and its schema prefix. The coordinator takes its gate
  /// slot and connection for that statement alone, so a long window leaves both free for normal work between slices.
  /// </summary>
  internal delegate Task RunStatement(Func<DbCommand, string, Task> statement);

  /// <summary>How much of a window one statement reads.</summary>
  internal static readonly TimeSpan Slice = TimeSpan.FromHours(1);

  /// <summary>
  /// The page query over the tables <paramref name="prefix"/> qualifies: the unfinished events of one slice after a
  /// position, oldest first, with their bodies. Parameters: <c>@types</c> and <c>@names</c>, the expected (event type,
  /// perspective) pairs as parallel arrays; <c>@start</c> and <c>@until</c>, the slice; <c>@after</c>, the event at
  /// <c>@start</c> to go on from; <c>@cap</c>, the most rows.
  /// </summary>
  /// <remarks>
  /// The slice's events without a marker are found and put in order first (<c>OFFSET 0</c> keeps the planner from merging
  /// the two queries), so cursors are read for those alone, one event at a time, until the page is full. Read together, a
  /// slice in which every event is unfinished, as a crash leaves its last minutes, read the cursors of all of them for each
  /// page of 100.
  /// </remarks>
  /// <docs>operations/infrastructure/storage-maintenance#brin-indexes</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/BrinIndexCandidatesTests.cs:TheOrphanedLifecycleQuery_ReadsTheWindowThroughTheBrinIndexAsync</tests>
  internal static string BuildPage(string prefix) => $@"
      WITH {EXPECTED},
      page AS (
        SELECT o.event_id, o.stream_id, o.event_type, o.scope, o.created_at
        FROM (
          SELECT e.event_id, e.stream_id, e.event_type, e.scope, e.created_at, e.version
          {_unmarked(prefix)}
            AND (e.created_at, e.event_id) > (@start, @after)
          ORDER BY e.created_at, e.event_id
          OFFSET 0
        ) o
        WHERE {_applied(prefix)}
        ORDER BY o.created_at, o.event_id
        LIMIT @cap
      )
      SELECT p.event_id, p.stream_id, eb.event_data, p.event_type, p.scope, p.created_at, eb.metadata::text
      FROM page p
      LEFT JOIN {prefix}wh_event_body eb ON eb.event_id = p.event_id
      ORDER BY p.created_at, p.event_id";

  /// <summary>The count query over one slice: the parameters of <see cref="BuildPage"/> without the position and the cap.</summary>
  /// <docs>operations/infrastructure/storage-maintenance#brin-indexes</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/BrinIndexCandidatesTests.cs:TheOrphanedLifecycleQuery_ReadsTheWindowThroughTheBrinIndexAsync</tests>
  internal static string BuildCount(string prefix) => $@"
      WITH {EXPECTED}
      SELECT count(*)
      FROM (
        SELECT e.stream_id, e.event_type, e.version
        {_unmarked(prefix)}
        OFFSET 0
      ) o
      WHERE {_applied(prefix)}";

  private const string EXPECTED = @"expected AS (
        SELECT * FROM unnest(@types::text[], @names::text[]) AS x(event_type, perspective_name)
      )";

  /// <summary>The events of the slice, of the expected types, that have no completion marker.</summary>
  /// <remarks>
  /// The marker is probed by its key for each event, written as a scalar subquery because the planner cannot turn one into a
  /// join: given NOT EXISTS it may hash the whole marker table, days of markers, once for every slice.
  /// </remarks>
  private static string _unmarked(string prefix) => $@"FROM {prefix}wh_event_store e
          WHERE e.created_at >= @start AND e.created_at < @until
            AND e.event_type = ANY(@types::text[])
            AND (SELECT lc.event_id FROM {prefix}wh_lifecycle_completions lc WHERE lc.event_id = e.event_id) IS NULL";

  /// <summary>That every perspective expected for the unmarked event <c>o</c> has a cursor at or past it.</summary>
  private static string _applied(string prefix) => $@"(
            SELECT COUNT(DISTINCT pc.perspective_name)
            FROM {prefix}wh_perspective_cursors pc
            JOIN expected x ON x.event_type = o.event_type AND x.perspective_name = pc.perspective_name
            WHERE pc.stream_id = o.stream_id
              -- #2801: the cursor has passed the event when its own event is at or after the event's place in the stream
              -- (its version), never by comparing ids. One primary-key probe of the cursor's event.
              AND (SELECT ce.version FROM {prefix}wh_event_store ce WHERE ce.event_id = pc.last_event_id) >= o.version
          ) = (SELECT COUNT(*) FROM expected n WHERE n.event_type = o.event_type)";

  /// <summary>
  /// The expectation pairs the query takes as parallel arrays: one (event type, perspective) per expected perspective.
  /// Empty when no type expects a perspective.
  /// </summary>
  internal static (string[] Types, string[] Names) Pairs(Dictionary<string, IReadOnlyList<string>> perspectivesPerEventType) {
    var types = new List<string>();
    var names = new List<string>();
    foreach (var (eventType, perspectives) in perspectivesPerEventType) {
      foreach (var perspective in perspectives) {
        types.Add(eventType);
        names.Add(perspective);
      }
    }
    return ([.. types], [.. names]);
  }

  /// <summary>
  /// Reads the window from <paramref name="after"/> on, slice by slice, until the page has <paramref name="cap"/> events or
  /// the window ends.
  /// </summary>
  internal static async Task<Page> ReadPageAsync(
      RunStatement run, string[] types, string[] names, OrphanedLifecycleWindow window,
      OrphanedLifecyclePosition? after, int cap, CancellationToken cancellationToken) {
    var rows = new List<Row>();
    var limit = Math.Max(1, cap);
    var (start, afterId) = after is { } position ? (position.CreatedAt, position.EventId) : (window.From, Guid.Empty);
    while (start < window.To) {
      var (from, fromId, until) = (start, afterId, _sliceEnd(start, window.To));
      await run(async (cmd, prefix) => {
        _prepareSlice(cmd, BuildPage(prefix), types, names, from, until);
        cmd.Parameters.Add(new NpgsqlParameter(nameof(after), NpgsqlDbType.Uuid) { Value = fromId });
        cmd.Parameters.Add(new NpgsqlParameter(nameof(cap), NpgsqlDbType.Integer) { Value = limit - rows.Count });
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
          rows.Add(await _readAsync(reader, cancellationToken).ConfigureAwait(false));
        }
      }).ConfigureAwait(false);
      if (rows.Count == limit) {
        return new Page(rows, new OrphanedLifecyclePosition(rows[^1].CreatedAt, rows[^1].EventId));
      }
      (start, afterId) = (until, Guid.Empty);
    }
    return new Page(rows, null);
  }

  /// <summary>
  /// Counts the unfinished events stored from <paramref name="from"/> until <paramref name="before"/>, slice by slice. With
  /// no <paramref name="from"/> it starts at the oldest marker, and counts nothing when there is none.
  /// </summary>
  internal static async Task<long> CountAsync(
      RunStatement run, string[] types, string[] names, DateTimeOffset? from, DateTimeOffset before, CancellationToken cancellationToken) {
    var start = from ?? await _oldestMarkerAsync(run, cancellationToken).ConfigureAwait(false) ?? before;
    var count = 0L;
    while (start < before) {
      var (sliceStart, until) = (start, _sliceEnd(start, before));
      await run(async (cmd, prefix) => {
        _prepareSlice(cmd, BuildCount(prefix), types, names, sliceStart, until);
        count += (long)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
      }).ConfigureAwait(false);
      start = until;
    }
    return count;
  }

  private static async Task<DateTimeOffset?> _oldestMarkerAsync(RunStatement run, CancellationToken cancellationToken) {
    DateTimeOffset? oldest = null;
    await run(async (cmd, prefix) => {
      cmd.CommandText = $"SELECT min(completed_at) FROM {prefix}wh_lifecycle_completions";
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      oldest = await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<DateTimeOffset>(0);
    }).ConfigureAwait(false);
    return oldest;
  }

  private static DateTimeOffset _sliceEnd(DateTimeOffset start, DateTimeOffset end) => end - start > Slice ? start + Slice : end;

  private static void _prepareSlice(
      DbCommand cmd, string sql, string[] types, string[] names, DateTimeOffset start, DateTimeOffset until) {
    cmd.CommandText = sql;
    cmd.Parameters.Add(new NpgsqlParameter(nameof(types), NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = types });
    cmd.Parameters.Add(new NpgsqlParameter(nameof(names), NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = names });
    cmd.Parameters.Add(new NpgsqlParameter(nameof(start), NpgsqlDbType.TimestampTz) { Value = start.ToUniversalTime() });
    cmd.Parameters.Add(new NpgsqlParameter(nameof(until), NpgsqlDbType.TimestampTz) { Value = until.ToUniversalTime() });
  }

  private static async Task<Row> _readAsync(DbDataReader reader, CancellationToken cancellationToken) => new(
    reader.GetGuid(0), reader.GetGuid(1),
    await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? string.Empty : reader.GetString(2),
    reader.GetString(3),
    await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4),
    reader.GetFieldValue<DateTimeOffset>(5),
    await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(6));

  /// <summary>The rows as events to replay. A row whose stored form cannot be read is reported and left out.</summary>
  internal static IReadOnlyList<OrphanedLifecycleEvent> ToEvents(
      IReadOnlyList<Row> rows, JsonSerializerOptions jsonOptions, Action<Exception, Row> onUnreadable, Action<Exception> onScopeUnreadable) {
    var events = new List<OrphanedLifecycleEvent>(rows.Count);
    foreach (var row in rows) {
      try {
        events.Add(new OrphanedLifecycleEvent(
          row.EventId, row.StreamId, ToEnvelope(row.EventId, row.EventData, row.Scope, row.Metadata, jsonOptions, onScopeUnreadable)));
      } catch (Exception ex) {
        onUnreadable(ex, row);
      }
    }
    return events;
  }

  /// <summary>Whether the event has its completion marker.</summary>
  internal static async Task<bool> IsCompletedAsync(DbCommand cmd, string prefix, Guid eventId, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT EXISTS (SELECT 1 FROM {prefix}wh_lifecycle_completions WHERE event_id = @e)";
    cmd.Parameters.Add(new NpgsqlParameter("e", eventId));
    return (bool)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>The database's clock, the one that stamps <c>created_at</c>.</summary>
  internal static async Task<DateTimeOffset> DatabaseTimeAsync(DbCommand cmd, CancellationToken cancellationToken) {
    cmd.CommandText = "SELECT clock_timestamp()";
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return reader.GetFieldValue<DateTimeOffset>(0);
  }

  /// <summary>Records that the event's lifecycle completed; recording it again is absorbed.</summary>
  internal static async Task RecordCompletionAsync(
      DbCommand cmd, string prefix, Guid eventId, Guid instanceId, CancellationToken cancellationToken) {
    cmd.CommandText = $"INSERT INTO {prefix}wh_lifecycle_completions (event_id, instance_id) VALUES (@e, @i) ON CONFLICT DO NOTHING";
    cmd.Parameters.Add(new NpgsqlParameter("e", eventId));
    cmd.Parameters.Add(new NpgsqlParameter("i", instanceId));
    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The envelope an orphan is replayed with: the payload as a <see cref="JsonElement"/> (the concrete type is resolved
  /// downstream), and the stored scope restored as hops so the replayed stages run under it. A scope that cannot be read
  /// is reported to <paramref name="onScopeUnreadable"/> and the event replays unscoped.
  /// </summary>
  internal static MessageEnvelope<JsonElement> ToEnvelope(
      Guid eventId, string eventData, string? scope, string? metadata, JsonSerializerOptions jsonOptions, Action<Exception> onScopeUnreadable) {
    JsonElement payload;
    try {
      // GetTypeInfo answers for exactly the type asked or throws (caught below), so this is the JsonElement contract.
      var typeInfo = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<JsonElement>)jsonOptions.GetTypeInfo(typeof(JsonElement));
      payload = JsonSerializer.Deserialize(eventData, typeInfo);
    } catch (NotSupportedException) {
      // The chained type resolver may answer with polymorphic IEvent type info; parse directly (AOT-safe).
      payload = JsonElement.Parse(eventData);
    } catch (InvalidOperationException ex) when (ex.Message.Contains("incompatible JsonTypeInfo", StringComparison.Ordinal)) {
      payload = JsonElement.Parse(eventData);
    }
    MessageParseDiagnostics.Record(eventId, MessageParseSource.EventStoreRead, MessageParseKind.Envelope);

    var hops = new List<MessageHop>();
    try {
      StoredScope.RestoreInto(hops, StoredScope.Read(scope, jsonOptions));
    } catch (Exception ex) {
      // Best-effort for reconciliation, but a parse failure silently drops the stored scope: always reported.
      onScopeUnreadable(ex);
    }

    return new MessageEnvelope<JsonElement> {
      MessageId = new MessageId(eventId),
      Payload = payload,
      Contract = string.IsNullOrEmpty(metadata) ? null : MessageContractStamp.In(JsonElement.Parse(metadata)),
      Hops = hops,
      DispatchContext = new MessageDispatchContext {
        Mode = DispatchModes.Local,
        Source = MessageSource.Local
      }
    };
  }
}
