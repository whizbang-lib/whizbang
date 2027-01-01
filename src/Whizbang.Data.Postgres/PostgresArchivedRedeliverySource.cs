// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// #2970: the archive a Postgres origin reads through when it answers a redelivery request, for the events it wrote and has
/// archived: rows of the archive table (<c>wh_event_archive</c>, the table store and the archiving truncate), and events in
/// the objects of an object store, found through the positions the archive records of them (<c>wh_archived_event_positions</c>,
/// #2701) and read through the archive coordinator (<see cref="PostgresObjectArchiveStore"/>): its location check, its
/// replicas and its checksum.
/// </summary>
/// <remarks>
/// <para>
/// <b>What a selection reads.</b> Positions only, never a body: one index range per named event (the primary key), per
/// named stream, or per named type, each in commit order under the selection's limit, from both tables
/// (<see cref="ConcurrentIndexBuild.FrameworkIndexes"/> holds the four indexes, built after the migrations; until they
/// are, the same read answers more slowly). A request that names no event, stream or type selects nothing here: no index
/// bounds it.
/// </para>
/// <para>
/// <b>What a read reads.</b> The archive table's rows by primary key, with SQL, bounded by the positions given. Each
/// archive object at most once per call, in the order its first position is given, sized from the manifest first so the
/// <see cref="ArchivedRedeliveryBudget"/> decides before a byte is fetched. An object holds a run of one stream's events
/// and is read whole; only the events the positions name are kept.
/// </para>
/// <para>
/// <b>What is never shipped.</b> An event whose object is missing, unreadable, fails its check or is recorded in a
/// location this service is not configured for, and an event its object does not hold although the index names it:
/// returned as unreadable, logged once per object, and left to the receiver as the deficit it is. An object no manifest
/// row names any more was restored or deleted since the selection: its events are live again, or gone for good, and are
/// not reported. An object still awaiting the read-back of its positions (#2708) cannot be selected yet: its stream is
/// named when the request named it.
/// </para>
/// </remarks>
/// <param name="database">The service's database.</param>
/// <param name="objects">The archive coordinator, when an object store is configured; null reads the archive table only,
/// and reports every position an object holds as unreadable.</param>
/// <param name="logger">Where unreadable objects are reported.</param>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRedeliverySourceTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRedeliverySourceTests.Objects.cs</tests>
public sealed partial class PostgresArchivedRedeliverySource(
    PostgresArchiveConnection database,
    PostgresObjectArchiveStore? objects = null,
    ILogger<PostgresArchivedRedeliverySource>? logger = null) : IArchivedRedeliverySource {
  private const int AT_MOST_ONCE = (int)EventFlags.AtMostOnce;

  private readonly PostgresArchiveConnection _database = database ?? throw new ArgumentNullException(nameof(database));
  private readonly string _prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
  private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

  /// <inheritdoc />
  public async Task<ArchivedRedeliverySelection> SelectAsync(RedeliveryRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    var path = _accessPath(request);
    if (request.AuthoredBy is null || path is null || request.MaxEvents <= 0) {
      return ArchivedRedeliverySelection.None;
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    var positions = new List<ArchivedRedeliveryPosition>();
    await using (var command = new WhizbangNpgsqlCommand(_selectSql(path.Value), connection)) {
      AddFilters(command, request);
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        positions.Add(new ArchivedRedeliveryPosition(
          reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2),
          ObjectFirstVersion: reader.IsDBNull(3) ? null : reader.GetInt64(3),
          Version: reader.IsDBNull(4) ? null : reader.GetInt64(4)));
      }
    }
    return new ArchivedRedeliverySelection(positions, await _awaitingAsync(connection, request, cancellationToken).ConfigureAwait(false)) {
      StreamsWithLiveEvents = await _alsoLiveAsync(connection, positions, request, cancellationToken).ConfigureAwait(false),
      PositionsStillAwaited = path == AccessPath.Types && await _anyAwaitingAsync(connection, cancellationToken).ConfigureAwait(false),
    };
  }

  /// <summary>
  /// #2977: of the streams with a selected position, those with a live event this service wrote inside the request's window
  /// and types: one probe of the stream's own index range per stream, stopping at its first such event. A request that
  /// names events is left to their ids: the live part carries only what it names. Nothing is asked for a window, which merges
  /// the live and archived events into one page.
  /// </summary>
  private async Task<IReadOnlyList<Guid>> _alsoLiveAsync(
      NpgsqlConnection connection, List<ArchivedRedeliveryPosition> positions, RedeliveryRequest request, CancellationToken cancellationToken) {
    if (positions.Count == 0 || request.OrderByCommitSequence) {
      return [];
    }
    await using var command = new WhizbangNpgsqlCommand($"""
      SELECT s.stream_id FROM unnest(@p_selected::uuid[]) AS s(stream_id)
      WHERE EXISTS (SELECT 1 FROM {_prefix}wh_event_store es
                    WHERE es.stream_id = s.stream_id
                      AND es.origin_service_id IS NULL
                      AND es.commit_sequence > COALESCE(@p_from::bigint, -1)
                      AND (@p_to::bigint IS NULL OR es.commit_sequence <= @p_to::bigint)
                      AND ((@p_types::text[]) IS NULL OR es.event_type IN (SELECT {_prefix}normalize_event_type(t) FROM unnest(@p_types::text[]) AS t))
                      AND ((@p_ids::uuid[]) IS NULL OR es.event_id = ANY(@p_ids::uuid[])))
      """, connection);
    AddFilters(command, request);
    command.Parameters.Add(new NpgsqlParameter("p_selected", NpgsqlDbType.Array | NpgsqlDbType.Uuid) {
      Value = positions.Select(p => p.StreamId).Distinct().ToArray(),
    });
    var live = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      live.Add(reader.GetGuid(0));
    }
    return live;
  }

  /// <summary>
  /// #2977: whether any archive object still awaits the read-back of its positions, read from the partial index that holds
  /// only those (empty once the read-back caught up). None without an object store.
  /// </summary>
  private async Task<bool> _anyAwaitingAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    if (objects is null) {
      return false;
    }
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT EXISTS (SELECT 1 FROM {_prefix}wh_archive_manifest m WHERE NOT m.positions_indexed)", connection);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async Task<ArchivedRedeliveryRead> ReadAsync(
      IReadOnlyList<ArchivedRedeliveryPosition> positions, RedeliveryRequest request, ArchivedRedeliveryBudget budget,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(positions);
    ArgumentNullException.ThrowIfNull(request);
    ArgumentNullException.ThrowIfNull(budget);
    if (string.IsNullOrWhiteSpace(request.AuthoredBy)) {
      throw new ArgumentException("A read serves only events this service wrote: the request names its author.", nameof(request));
    }
    var read = new Read();
    Guid[] rows = [.. positions.Where(p => p.ObjectFirstVersion is null).Select(p => p.EventId)];
    if (rows.Length > 0) {
      await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
      await _readRowsAsync(connection, rows, request.AuthoredBy, read, cancellationToken).ConfigureAwait(false);
    }
    var lines = await _readObjectsAsync(positions, budget, read, cancellationToken).ConfigureAwait(false);
    if (lines.Count > 0) {
      await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
      await _wireFormAsync(connection, lines, request.AuthoredBy, read, cancellationToken).ConfigureAwait(false);
    }
    return new ArchivedRedeliveryRead(
      [.. read.Events.OrderBy(e => e.StreamId).ThenBy(e => e.Version)], read.Deferred, read.Unreadable, read.Failed);
  }

  /// <summary>What one read gathers.</summary>
  private sealed class Read {
    public List<RedeliveryEvent> Events { get; } = [];
    public List<ArchivedRedeliveryPosition> Deferred { get; } = [];
    public List<ArchivedRedeliveryPosition> Unreadable { get; } = [];
    public List<ArchivedObjectFailure> Failed { get; } = [];
  }

  // ── Selecting ─────────────────────────────────────────────────────────────────────────────────────

  /// <summary>The index a selection reads through: named events, named streams or named types.</summary>
  private enum AccessPath {
    Events,
    Streams,
    Types,
  }

  private static AccessPath? _accessPath(RedeliveryRequest request) {
    if (request.EventIds is { Count: > 0 }) {
      return AccessPath.Events;
    }
    if (request.StreamIds is { Count: > 0 }) {
      return AccessPath.Streams;
    }
    return request.EventTypes is { Count: > 0 } ? AccessPath.Types : null;
  }

  /// <summary>The selection's SQL for <paramref name="request"/> (its parameters from <see cref="AddFilters"/>), so its plan can be read.</summary>
  /// <exception cref="ArgumentException">The request names no event, stream or type.</exception>
  internal string SelectSql(RedeliveryRequest request) =>
    _selectSql(_accessPath(request) ?? throw new ArgumentException("A selection names its events, streams or types.", nameof(request)));

  /// <summary>
  /// The positions of both tables, each read through one index range per key of <paramref name="path"/> in commit order
  /// under the limit, merged in commit order under the limit.
  /// </summary>
  private string _selectSql(AccessPath path) {
    var table = _branch(path, $"{_prefix}wh_event_archive", "a",
      "a.version::bigint", "NULL::bigint", "a.scope ->> 't'",
      // The table's own written events with a position: the predicate of both of its indexes.
      "a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL");
    var objectsIndex = _branch(path, $"{_prefix}wh_archived_event_positions", "p",
      "NULL::bigint", "p.first_version", "p.tenant_scope", "true");
    return $"SELECT u.event_id, u.stream_id, u.commit_sequence, u.first_version, u.version FROM ({table} UNION ALL {objectsIndex}) AS u " +
      "ORDER BY u.commit_sequence LIMIT @p_max";
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "One branch of the selection: the access path, the table, its alias, and the four columns and predicate that differ between the two tables.")]
  private string _branch(AccessPath path, string table, string alias, string version, string firstVersion, string tenant, string own) {
    var columns = $"{alias}.event_id, {alias}.stream_id, {alias}.commit_sequence, {firstVersion} AS first_version, {version} AS version";
    var filters = $"""
      {own}
        AND {alias}.commit_sequence > COALESCE(@p_from::bigint, -1)
        AND (@p_to::bigint IS NULL OR {alias}.commit_sequence <= @p_to::bigint)
        AND (@p_tenant::text IS NULL OR {tenant} = @p_tenant::text)
        AND ((@p_types::text[]) IS NULL OR {alias}.event_type IN (SELECT {_prefix}normalize_event_type(t) FROM unnest(@p_types::text[]) AS t))
        AND ((@p_streams::uuid[]) IS NULL OR {alias}.stream_id = ANY(@p_streams::uuid[]))
        AND ((@p_ids::uuid[]) IS NULL OR {alias}.event_id = ANY(@p_ids::uuid[]))
      """;
    return path switch {
      AccessPath.Events => $"(SELECT {columns} FROM {table} {alias} WHERE {filters} ORDER BY {alias}.commit_sequence LIMIT @p_max)",
      AccessPath.Streams => "(SELECT x.* FROM unnest(@p_streams::uuid[]) AS keys(stream_id) CROSS JOIN LATERAL (" +
        $"SELECT {columns} FROM {table} {alias} WHERE {alias}.stream_id = keys.stream_id AND {filters} " +
        $"ORDER BY {alias}.commit_sequence LIMIT @p_max) AS x)",
      _ => $"(SELECT x.* FROM (SELECT DISTINCT {_prefix}normalize_event_type(t) AS name FROM unnest(@p_types::text[]) AS t) AS keys " +
        $"CROSS JOIN LATERAL (SELECT {columns} FROM {table} {alias} WHERE {alias}.event_type = keys.name AND {filters} " +
        $"ORDER BY {alias}.commit_sequence LIMIT @p_max) AS x)",
    };
  }

  /// <summary>The selection's parameters.</summary>
  internal static void AddFilters(NpgsqlCommand command, RedeliveryRequest request) {
    command.Parameters.Add(new NpgsqlParameter("p_from", NpgsqlDbType.Bigint) { Value = (object?)request.FromCommitSequence ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("p_to", NpgsqlDbType.Bigint) { Value = (object?)request.ToCommitSequence ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("p_tenant", NpgsqlDbType.Text) { Value = (object?)request.TenantScope ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("p_types", NpgsqlDbType.Array | NpgsqlDbType.Text) {
      Value = request.EventTypes is null ? DBNull.Value : request.EventTypes.ToArray(),
    });
    command.Parameters.Add(new NpgsqlParameter("p_streams", NpgsqlDbType.Array | NpgsqlDbType.Uuid) {
      Value = request.StreamIds is null ? DBNull.Value : request.StreamIds.ToArray(),
    });
    command.Parameters.Add(new NpgsqlParameter("p_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) {
      Value = request.EventIds is null ? DBNull.Value : request.EventIds.ToArray(),
    });
    command.Parameters.Add(new NpgsqlParameter("p_max", NpgsqlDbType.Integer) { Value = request.MaxEvents });
  }

  /// <summary>
  /// The named streams with an object whose positions are still being read back (#2708), one manifest range per stream.
  /// None without an object store, or when the request named no stream.
  /// </summary>
  private async Task<IReadOnlyList<Guid>> _awaitingAsync(NpgsqlConnection connection, RedeliveryRequest request, CancellationToken cancellationToken) {
    if (objects is null || request.StreamIds is not { Count: > 0 } streams) {
      return [];
    }
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT DISTINCT m.stream_id FROM {_prefix}wh_archive_manifest m WHERE m.stream_id = ANY($1) AND NOT m.positions_indexed",
      connection);
    command.Parameters.AddWithValue(streams.ToArray());
    var awaiting = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      awaiting.Add(reader.GetGuid(0));
    }
    return awaiting;
  }

  // ── Reading ───────────────────────────────────────────────────────────────────────────────────────

  /// <summary>
  /// The archive table's rows of <paramref name="eventIds"/>, as the live selection reads its rows: the body in the wire
  /// form, and only an event this service wrote, with a body, that is not at-most-once. A row restored since the selection
  /// is simply not found: it is live again.
  /// </summary>
  private async Task _readRowsAsync(
      NpgsqlConnection connection, Guid[] eventIds, string authoredBy, Read read, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand($"""
      SELECT a.event_id, a.stream_id, a.version::bigint, a.commit_sequence, a.event_type::text,
             {_prefix}wh_event_body_wire_form(a.event_type, a.event_data)::text, a.metadata::text, a.scope::text,
             COALESCE(a.flags, 0), a.derivation_fingerprint
      FROM {_prefix}wh_event_archive a
      WHERE a.event_id = ANY(@p_ids)
        AND a.event_data IS NOT NULL
        AND COALESCE(a.flags, 0) & {AT_MOST_ONCE} = 0
        AND {RedeliverySql.WrittenBy("a.origin_service_id", "a.metadata", "@p_authored::text")}
      """, connection);
    command.Parameters.Add(new NpgsqlParameter("p_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = eventIds });
    command.Parameters.Add(new NpgsqlParameter("p_authored", NpgsqlDbType.Text) { Value = authoredBy });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      read.Events.Add(new RedeliveryEvent {
        EventId = reader.GetGuid(0),
        StreamId = reader.GetGuid(1),
        Version = reader.GetInt64(2),
        CommitSequence = reader.GetInt64(3),
        EventType = reader.GetString(4),
        EventData = reader.GetString(5),
        Metadata = reader.IsDBNull(6) ? null : reader.GetString(6),
        Scope = reader.IsDBNull(7) ? null : reader.GetString(7),
        Flags = reader.GetInt32(8),
        DerivationFingerprint = reader.IsDBNull(9) ? null : reader.GetInt32(9),
      });
    }
  }

  /// <summary>
  /// Reads each object the positions name, once, in the order its first position is given, while the budget admits it;
  /// returns the lines the positions name that pass the live selection's rules in C# (a body, not at-most-once, no origin),
  /// for the wire form and the authorship rule in SQL.
  /// </summary>
  private async Task<List<ArchiveChunkLine>> _readObjectsAsync(
      IReadOnlyList<ArchivedRedeliveryPosition> positions, ArchivedRedeliveryBudget budget, Read read, CancellationToken cancellationToken) {
    var kept = new List<ArchiveChunkLine>();
    var groups = positions.Where(p => p.ObjectKey is not null).GroupBy(p => p.ObjectKey!.Value).ToList();
    if (groups.Count == 0) {
      return kept;
    }
    if (objects is null) {
      foreach (var group in groups) {
        _unreadable(read, group, "no archive object store is configured to read it from");
      }
      return kept;
    }
    var sizes = await objects.ObjectSizesAsync([.. groups.Select(g => g.Key)], cancellationToken).ConfigureAwait(false);
    foreach (var group in groups) {
      // Not listed: restored (live again) or deleted (gone for good) since it was selected.
      if (!sizes.TryGetValue(group.Key, out var size)) {
        continue;
      }
      if (!budget.TryTake(size)) {
        read.Deferred.AddRange(group);
        continue;
      }
      IReadOnlyList<ArchiveChunkLine>? lines;
      try {
        lines = await objects.ReadObjectForRedeliveryAsync(group.Key.Stream, group.Key.FirstVersion, cancellationToken).ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException && !cancellationToken.IsCancellationRequested) {
        _unreadable(read, group, ex.Message);
        LogObjectUnreadable(_logger, group.Key.Stream, group.Key.FirstVersion, group.Count(), ex);
        continue;
      }
      if (lines is null) {
        continue;
      }
      _keep(group, lines, read, kept);
    }
    return kept;
  }

  /// <summary>
  /// The lines of one object its positions name, filtered by the live selection's rules; a position the object does not
  /// hold is unreadable (the index and the object disagree), reported once for the object.
  /// </summary>
  private void _keep(IGrouping<(Guid Stream, long FirstVersion), ArchivedRedeliveryPosition> group, IReadOnlyList<ArchiveChunkLine> lines,
      Read read, List<ArchiveChunkLine> kept) {
    var byId = new Dictionary<Guid, ArchiveChunkLine>(lines.Count);
    foreach (var line in lines) {
      byId[line.EventId] = line;
    }
    var missing = new List<ArchivedRedeliveryPosition>();
    foreach (var position in group) {
      if (!byId.TryGetValue(position.EventId, out var line)) {
        missing.Add(position);
      } else if (line.EventData is not null && line.OriginServiceId is null && ((line.Flags ?? 0) & AT_MOST_ONCE) == 0) {
        kept.Add(line);
      }
    }
    if (missing.Count > 0) {
      read.Unreadable.AddRange(missing);
      read.Failed.Add(new ArchivedObjectFailure(group.Key.Stream, group.Key.FirstVersion,
        $"the object does not hold {missing.Count} event(s) the archive's index places in it"));
      LogIndexDisagrees(_logger, group.Key.Stream, group.Key.FirstVersion, missing.Count);
    }
  }

  private static void _unreadable(Read read, IGrouping<(Guid Stream, long FirstVersion), ArchivedRedeliveryPosition> group, string reason) {
    read.Unreadable.AddRange(group);
    read.Failed.Add(new ArchivedObjectFailure(group.Key.Stream, group.Key.FirstVersion, reason));
  }

  /// <summary>
  /// The kept lines' bodies in the wire form (#2626) and the authorship rule (#2032), in one statement, as the live
  /// selection applies both in SQL; a line its first hop says another service wrote is dropped.
  /// </summary>
  private async Task _wireFormAsync(
      NpgsqlConnection connection, List<ArchiveChunkLine> lines, string authoredBy, Read read, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand($"""
      SELECT u.n, {_prefix}wh_event_body_wire_form(u.t, u.d::jsonb)::text
      FROM unnest(@p_types::text[], @p_data::text[], @p_metadata::text[]) WITH ORDINALITY AS u(t, d, m, n)
      WHERE {RedeliverySql.WrittenBy("NULL", "u.m::jsonb", "@p_authored::text")}
      ORDER BY u.n
      """, connection);
    command.Parameters.Add(new NpgsqlParameter("p_types", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = lines.ConvertAll(l => l.EventType).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("p_data", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = lines.ConvertAll(l => l.EventData).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("p_metadata", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = lines.ConvertAll(l => l.Metadata).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("p_authored", NpgsqlDbType.Text) { Value = authoredBy });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var line = lines[(int)reader.GetInt64(0) - 1];
      read.Events.Add(new RedeliveryEvent {
        EventId = line.EventId,
        StreamId = line.StreamId,
        Version = line.Version,
        CommitSequence = line.CommitSequence,
        EventType = line.EventType,
        EventData = reader.GetString(1),
        Metadata = line.Metadata,
        Scope = line.Scope,
        Flags = line.Flags ?? 0,
        DerivationFingerprint = line.DerivationFingerprint,
      });
    }
  }

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "A redelivery answer could not read the archive object of stream {StreamId} from version {FirstVersion}; its {Events} selected event(s) are left out and stay a deficit at the requester (#2970)")]
  static partial void LogObjectUnreadable(ILogger logger, Guid streamId, long firstVersion, int events, Exception exception);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "The archive object of stream {StreamId} from version {FirstVersion} does not hold {Events} event(s) the archive's position index places in it; they are left out of the redelivery answer (#2970)")]
  static partial void LogIndexDisagrees(ILogger logger, Guid streamId, long firstVersion, int events);
}
