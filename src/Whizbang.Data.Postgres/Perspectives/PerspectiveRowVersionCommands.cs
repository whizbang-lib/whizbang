// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Generated;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>
/// The statements and the parameter shape a checked perspective write is built from, shared by both
/// PostgreSQL drivers.
/// </summary>
/// <remarks>
/// <para>
/// A perspective row's version is its <c>xmin</c>: the id of the transaction that wrote the row's
/// current version. Every <c>UPDATE</c> produces a new one, whichever path issued it, so a write
/// conditioned on <c>xmin</c> lands only on the row the apply actually read. A locking read does not
/// move it and a rolled-back update does not keep it, which is what makes it usable as a version
/// rather than merely as a counter.
/// </para>
/// <para>
/// Shared rather than written twice. The two drivers reach a connection differently -- one through a
/// DbContext, one through a connection string -- but the SQL, the reader mapping and the ordering
/// guard are the semantics themselves, and a second copy of those is a second thing to be wrong.
/// The Dapper store served the interface defaults and did no checking at all, so a per-stream apply
/// computed from a stale read could overwrite a concurrent collective write there while the same
/// apply was refused under Entity Framework.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
public static class PerspectiveRowVersionCommands {
  /// <summary>
  /// The read a per-stream apply makes before it loads the model: the row's version together with
  /// the metadata the runner's idempotency filter reads and the row's scope, in one statement.
  /// </summary>
  /// <param name="qualifiedTable">The quoted, schema-qualified perspective table.</param>
  /// <returns>The statement, taking a single <c>@id</c> parameter.</returns>
  public static string ReadForApplySql(string qualifiedTable) {
    ArgumentException.ThrowIfNullOrWhiteSpace(qualifiedTable);
    return "SELECT xmin, metadata->>'EventId', metadata->>'EventType', metadata->>'CommitSequence', scope::text, "
      + "metadata->>'LifeId', metadata->>'EventsSinceSnapshot' FROM " + qualifiedTable + " WHERE id = @id";
  }

  /// <summary>The read of a row's current version alone.</summary>
  /// <param name="qualifiedTable">The quoted, schema-qualified perspective table.</param>
  /// <param name="lockRow">
  /// Hold the row for the rest of the caller's transaction (<c>FOR UPDATE</c>), so no writer can
  /// move it between this check and the write that follows.
  /// </param>
  /// <returns>The statement, taking a single <c>@id</c> parameter.</returns>
  public static string ReadVersionSql(string qualifiedTable, bool lockRow) => ReadVersionSql(qualifiedTable, lockRow, string.Empty);

  /// <summary>The read of a row's current version alone, narrowed by <paramref name="livePredicate"/> (#3063).</summary>
  /// <param name="qualifiedTable">The quoted, schema-qualified perspective table.</param>
  /// <param name="lockRow">Hold the row for the rest of the caller's transaction (<c>FOR UPDATE</c>).</param>
  /// <param name="livePredicate">The predicate, with a leading <c>AND</c>, that narrows the read to the live record.</param>
  /// <returns>The statement, taking a single <c>@id</c> parameter.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs:TheUpsert_LandsOnTheLiveRecord_AndNeverTouchesADeletedOneAsync</tests>
  public static string ReadVersionSql(string qualifiedTable, bool lockRow, string livePredicate) {
    ArgumentException.ThrowIfNullOrWhiteSpace(qualifiedTable);
    ArgumentNullException.ThrowIfNull(livePredicate);
    return "SELECT xmin FROM " + qualifiedTable + " WHERE id = @id" + livePredicate + (lockRow ? " FOR UPDATE" : string.Empty);
  }

  /// <summary>
  /// Whether a write takes the versioned guard (<see cref="OrderingGuard(string, string, bool, string)"/>): a model
  /// marked <see cref="IVersionedApplyTarget"/>, written by anything but a rebuild. The name is historical: the
  /// versioned guard orders by the stream position of the row's event, never by its id (#3153).
  /// </summary>
  /// <remarks>
  /// A rebuild re-derives the row from every event of the stream, folded from an empty model, so the question the
  /// versioned guard asks, "has the row already moved past this event?", has no meaning for its write (#1819). A
  /// rebuild's write therefore takes the commit-sequence guard every other model's rebuild takes, on the position a
  /// rebuild records as the highest among the events it folded (#1352). A stale read is not what either guard stops:
  /// the checked write still refuses it on the row version, in every mode. The live apply and the rewind take the
  /// versioned guard.
  /// </remarks>
  /// <param name="isVersionedTarget">Whether the model opts into the versioned guard.</param>
  /// <param name="mode">The ambient processing mode of the write, null for live processing.</param>
  /// <returns>True when the write takes the versioned guard rather than the commit-sequence guard.</returns>
  /// <docs>fundamentals/perspectives/versioned-apply</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/VersionedRebuildOrderingTests.cs:RebuildStreamsAsync_VersionedModelWithEventsAppendedOutOfIdOrder_WritesTheFoldedRowAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionCommandsTests.cs</tests>
  public static bool OrdersOnEventId(bool isVersionedTarget, ProcessingMode? mode) =>
    isVersionedTarget && mode is not ProcessingMode.Rebuild;

  /// <summary>
  /// The clause a replay write adds to <see cref="OrderingGuard(string, string, bool, string)"/> when it consults its row's change point (#3028 I3): a
  /// removal that moved the row's cursor back below the row's recorded position flagged the rewind and recorded where the
  /// history changed (<c>history_changed_at</c>). While that flag is set, the write lowers the recorded position to an
  /// incoming one at or above the change point's, in its own statement. An ordinary late event's change point carries a
  /// fresh commit sequence, above the row's position, so it never lowers it; with no flag the clause admits nothing.
  /// </summary>
  /// <param name="prefix">The schema prefix of the cursor and event tables (empty for the search path).</param>
  /// <param name="rowId">The SQL expression for the row's id: its stream.</param>
  /// <param name="perspective">The SQL expression for the perspective whose cursor records the change point.</param>
  /// <param name="incoming">The SQL expression for the incoming metadata.</param>
  /// <param name="isVersionedTarget">
  /// Whether the write takes the versioned guard, as <see cref="OrderingGuard(string, string, bool, string)"/> takes it: the
  /// change point then admits an incoming event at or after it in the stream (#3153), else at or above its commit sequence.
  /// </param>
  /// <returns>A boolean SQL expression, true when the change point admits the write.</returns>
  /// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperRowHistoryChangeGuardTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveStampingConvergenceTests.cs:H07_RewriteRemovesTheAnchor_ReDecidesAtTheCommitOrderCutOfTheAnchorAsync</tests>
  public static string HistoryChangeGuard(string prefix, string rowId, string perspective, string incoming, bool isVersionedTarget) {
    ArgumentNullException.ThrowIfNull(prefix);
    ArgumentException.ThrowIfNullOrWhiteSpace(rowId);
    ArgumentException.ThrowIfNullOrWhiteSpace(perspective);
    ArgumentException.ThrowIfNullOrWhiteSpace(incoming);
    var bySequence = $"({incoming}->>'CommitSequence')::bigint >= he.commit_sequence";
    // #3153: the incoming event's place in the stream against the change point's, by version; the commit sequence only
    // when the incoming event is not one of the change point's stream.
    var admits = isVersionedTarget
      ? $"COALESCE((SELECT wb_in.version >= he.version FROM {prefix}wh_event_store wb_in "
        + $"WHERE wb_in.event_id = {_eventIdOf(incoming)} AND wb_in.stream_id = he.stream_id), {bySequence})"
      : bySequence;
    return $"EXISTS (SELECT 1 FROM {prefix}wh_perspective_cursors hc JOIN {prefix}wh_event_store he ON he.event_id = hc.history_changed_at "
      + $"WHERE hc.stream_id = {rowId} AND hc.perspective_name = {perspective} AND (hc.status & 32) <> 0 AND {admits})";
  }

  /// <summary>
  /// The ordering guard a write is conditioned on, so an event the row has already moved past is
  /// skipped rather than applied backwards, with the event store read through the connection's search path.
  /// </summary>
  /// <param name="qualifiedTable">The quoted, schema-qualified perspective table.</param>
  /// <param name="incoming">The SQL expression for the incoming metadata.</param>
  /// <param name="isVersionedTarget">Whether the write takes the versioned guard; callers pass <see cref="OrdersOnEventId"/>.</param>
  /// <returns>A boolean SQL expression, true when the write may proceed.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionCommandsTests.cs:OrderingGuard_WithoutAPrefix_ReadsTheEventStoreThroughTheSearchPathAsync</tests>
  public static string OrderingGuard(string qualifiedTable, string incoming, bool isVersionedTarget) =>
    OrderingGuard(qualifiedTable, incoming, isVersionedTarget, string.Empty);

  /// <summary>
  /// The ordering guard a write is conditioned on, so an event the row has already moved past is
  /// skipped rather than applied backwards.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A write that takes the versioned guard (see <see cref="OrdersOnEventId"/>: a model marked
  /// <see cref="IVersionedApplyTarget"/>, outside a rebuild) is ordered by the stream position in force (#3153): the
  /// version the event store holds the incoming event at, against the version of the event the row is stamped at, when
  /// both are events of one stream. That is the order the stream was written in and the order the live apply folds it
  /// in, and the re-sequence of a received stream keeps it equal to the stream's one order. An event id is minted by
  /// whoever produced the event: an event derived from an older cause (#2274) carries an id that sorts before events
  /// stored ahead of it, so ordering on the id refused its live apply and rewound the stream once per such event. Where
  /// the two events are not of one stream (or the store holds either no longer), the commit sequence orders them, and
  /// an absent sequence on either side is no opinion, as for every other model.
  /// </para>
  /// <para>
  /// The guard is written against whatever expression carries the incoming metadata, which differs between the two
  /// statement shapes: <c>EXCLUDED.metadata</c> in an upsert, the bound parameter in a conditional update. The two
  /// event store reads are probes of its key, made only when the write meets a stored row.
  /// </para>
  /// <para>
  /// Both forms admit a write AT the stored position, not only past it (#1608). A rewind or a rebuild re-folds the
  /// stream and records the stream's frontier, which is the position the row already holds whenever the late event
  /// sits below the newest one. Refusing it refused every correction of a row that had applied its newest event first,
  /// and the late event was then reported applied while the row never received it. A stale read is not what this
  /// guard stops: the checked write refuses it on the row version.
  /// </para>
  /// <para>
  /// A rebuild's write never takes the versioned guard (#1819): it re-derived the row from every event.
  /// </para>
  /// </remarks>
  /// <param name="qualifiedTable">The quoted, schema-qualified perspective table.</param>
  /// <param name="incoming">The SQL expression for the incoming metadata.</param>
  /// <param name="isVersionedTarget">
  /// Whether the write takes the versioned guard; callers pass <see cref="OrdersOnEventId"/>.
  /// </param>
  /// <param name="eventStorePrefix">
  /// The schema prefix of the event store the versioned guard reads positions from (empty for the search path).
  /// </param>
  /// <returns>A boolean SQL expression, true when the write may proceed.</returns>
  /// <docs>fundamentals/perspectives/versioned-apply</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLateEventApplyTests.cs:TheLaterEventCommitsFirst_EveryRowStillHoldsBothEventsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/VersionedApplyTargetTests.cs:RebuildWriteWithAnEarlierEventId_OnVersionedTarget_LandsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/VersionedApplyTargetTests.cs:LiveWriteOfALaterStreamEventWithAnOlderId_OnVersionedTarget_LandsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.DerivedIdLiveApply.cs:AVersionedTarget_ADerivedEventAppendedAfterANewerId_IsAppliedLiveWithoutARewind_AndTheRowIsStampedAtItAsync</tests>
  public static string OrderingGuard(string qualifiedTable, string incoming, bool isVersionedTarget, string eventStorePrefix) {
    ArgumentException.ThrowIfNullOrWhiteSpace(qualifiedTable);
    ArgumentException.ThrowIfNullOrWhiteSpace(incoming);
    ArgumentNullException.ThrowIfNull(eventStorePrefix);
    var bySequence = $"{qualifiedTable}.metadata->>'CommitSequence' IS NULL "
      + $"OR {incoming}->>'CommitSequence' IS NULL "
      + $"OR ({incoming}->>'CommitSequence')::bigint >= ({qualifiedTable}.metadata->>'CommitSequence')::bigint";
    if (!isVersionedTarget) {
      return bySequence;
    }
    return $"{qualifiedTable}.metadata->>'EventId' IS NULL OR COALESCE("
      + $"(SELECT wb_in.version >= wb_at.version FROM {eventStorePrefix}wh_event_store wb_at, {eventStorePrefix}wh_event_store wb_in "
      + $"WHERE wb_at.event_id = {_eventIdOf(qualifiedTable + ".metadata")} AND wb_in.event_id = {_eventIdOf(incoming)} "
      + $"AND wb_in.stream_id = wb_at.stream_id), {bySequence})";
  }

  /// <summary>
  /// The event id a metadata expression records, as a <c>uuid</c>; null when it records none or one that is not a
  /// canonical id, so a hand-written metadata value never fails the write.
  /// </summary>
  private static string _eventIdOf(string metadata) =>
    $"CASE WHEN {metadata}->>'EventId' ~* '^[0-9a-f]{{8}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{12}}$' "
    + $"THEN ({metadata}->>'EventId')::uuid END";

  /// <summary>
  /// The apply read, mapped from a reader positioned on <see cref="ReadForApplySql"/>'s result.
  /// </summary>
  /// <param name="reader">The reader, not yet advanced.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>
  /// <see cref="PerspectiveRowVersion.Absent"/> with no metadata when there is no row; otherwise the
  /// row's version, the metadata the idempotency filter reads, and the row's scope (null when it has none).
  /// </returns>
  public static async Task<PerspectiveApplyRead> ReadApplyAsync(
      DbDataReader reader, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(reader);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return new PerspectiveApplyRead(PerspectiveRowVersion.Absent, null);
    }
    return await ApplyReadAtAsync(reader, 0, lifeOrdinal: 5, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The read <see cref="ReadForApplySql"/> makes, for many rows at once: each row's id, then the same columns. The
  /// batched row read of a set-based batch (#2246).
  /// </summary>
  /// <param name="qualifiedTable">The quoted, schema-qualified perspective table.</param>
  /// <returns>The statement, taking a single <c>@ids</c> parameter (a <c>uuid[]</c>).</returns>
  /// <docs>fundamentals/perspectives/write-modes#state-source</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectivePrepareCompleteIntegrationTests.StateSource.cs</tests>
  public static string ReadForApplyManySql(string qualifiedTable) {
    ArgumentException.ThrowIfNullOrWhiteSpace(qualifiedTable);
    return "SELECT id, xmin, metadata->>'EventId', metadata->>'EventType', metadata->>'CommitSequence', scope::text, "
      + "metadata->>'LifeId', metadata->>'EventsSinceSnapshot' FROM " + qualifiedTable + " WHERE id = ANY(@ids)";
  }

  /// <summary>The apply reads of <see cref="ReadForApplyManySql"/>'s result, by row id; an absent row is left out.</summary>
  /// <param name="reader">The reader, not yet advanced.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>Each present row's apply read, by id.</returns>
  /// <docs>fundamentals/perspectives/write-modes#state-source</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectivePrepareCompleteIntegrationTests.StateSource.cs</tests>
  public static async Task<IReadOnlyDictionary<Guid, PerspectiveApplyRead>> ReadApplyManyAsync(
      DbDataReader reader, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(reader);
    var reads = new Dictionary<Guid, PerspectiveApplyRead>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var id = await reader.GetFieldValueAsync<Guid>(0, cancellationToken).ConfigureAwait(false);
      reads[id] = await ApplyReadAtAsync(reader, 1, lifeOrdinal: 6, cancellationToken).ConfigureAwait(false);
    }
    return reads;
  }

  /// <summary>
  /// Maps the apply-read columns of the current row, starting at <paramref name="first"/> (the <c>xmin</c>). The record's
  /// life is at <paramref name="lifeOrdinal"/> and the events counted since its stream's newest snapshot right after it.
  /// </summary>
  internal static async Task<PerspectiveApplyRead> ApplyReadAtAsync(
      DbDataReader reader, int first, int lifeOrdinal, CancellationToken cancellationToken) {
    var metadata = new PerspectiveMetadata {
      EventId = await _textAsync(reader, first + 1, cancellationToken).ConfigureAwait(false) ?? string.Empty,
      EventType = await _textAsync(reader, first + 2, cancellationToken).ConfigureAwait(false) ?? string.Empty,
      CommitSequence = await _textAsync(reader, first + 3, cancellationToken).ConfigureAwait(false) is { } sequence
        ? long.Parse(sequence, NumberStyles.Integer, CultureInfo.InvariantCulture)
        : null,
      // #3028: the record's life, which the next write carries forward.
      LifeId = await _textAsync(reader, lifeOrdinal, cancellationToken).ConfigureAwait(false),
      // #3360: the events counted toward the stream's next snapshot, which the next write carries forward.
      EventsSinceSnapshot = await _textAsync(reader, lifeOrdinal + 1, cancellationToken).ConfigureAwait(false) is { } counted
        ? int.Parse(counted, NumberStyles.Integer, CultureInfo.InvariantCulture)
        : null,
    };
    var xmin = await reader.GetFieldValueAsync<uint>(first, cancellationToken).ConfigureAwait(false);
    // A perspective row's scope column is NOT NULL and always holds an object, in both drivers.
    var scope = JsonSerializer.Deserialize(reader.GetString(first + 4), InfrastructureJsonContext.Default.PerspectiveScope);
    return new PerspectiveApplyRead(PerspectiveRowVersion.Of(xmin), metadata, scope);
  }

  /// <summary>
  /// The parameter a conditional write binds its expected version to. <c>xmin</c> is an <c>xid</c>,
  /// and the version stored its unsigned value.
  /// </summary>
  /// <param name="name">The parameter name, without the marker.</param>
  /// <param name="expected">The version the write must land on.</param>
  /// <returns>The bound parameter.</returns>
  public static NpgsqlParameter ExpectedVersionParameter(string name, PerspectiveRowVersion expected) =>
    new(name, NpgsqlDbType.Xid) { Value = (uint)expected.Value };

  private static async ValueTask<string?> _textAsync(
      DbDataReader reader, int ordinal, CancellationToken cancellationToken) =>
    await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(ordinal);
}
