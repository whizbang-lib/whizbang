// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// One stamp of a row, as a replay folds it (#3028 I1): the collective and handler of the apply that reached the row, the
/// stamp's order, the life it reached, and the row's last folded event when it did (its anchor). A stamp whose apply
/// record is gone names no collective (<see cref="CollectiveId"/> null) and keeps its apply's id.
/// </summary>
/// <param name="ApplyId">The apply's id.</param>
/// <param name="CollectiveId">The collective the apply ran, or null when its apply record is gone.</param>
/// <param name="EntryKey">The apply's handler, or null when its apply record is gone.</param>
/// <param name="Seq">The stamp's order.</param>
/// <param name="AnchorEventId">The row's last folded event when the apply reached it, or null when it had none.</param>
/// <param name="AnchorCommitSequence">That event's commit sequence, or null when the row's store records none.</param>
/// <param name="Tenant">The tenant the apply recorded, or null.</param>
internal sealed record CollectiveStampFold(
  long ApplyId, Guid? CollectiveId, string? EntryKey, long Seq, Guid? AnchorEventId, long? AnchorCommitSequence, string? Tenant);

/// <summary>
/// What a replay of one row reads about stamping, in one statement (#3028): the row's stamps of stamped applies, in
/// order; which applies of the collectives it merges by the rule before stamping are stamped; whether stamping is in
/// force, so a collective still queued is known to stamp when the sink applies it; and where the row's history changed,
/// when its cursor says so (I3).
/// </summary>
/// <param name="Stamps">The row's stamps, in stamp order.</param>
/// <param name="StampedApplies">The stamped applies among the collectives asked about, by collective and handler.</param>
/// <param name="StampingInForce">Whether an apply created now stamps.</param>
internal sealed record CollectiveStampRead(
  IReadOnlyList<CollectiveStampFold> Stamps, IReadOnlySet<(Guid CollectiveId, string EntryKey)> StampedApplies, bool StampingInForce) {
  /// <summary>Nothing stamped: no stamp, no stamped apply, stamping not in force.</summary>
  public static CollectiveStampRead None { get; } = new([], new HashSet<(Guid, string)>(), false);

  /// <summary>
  /// The earliest event, by stream version, where the history the replay folds changed (the cursor's
  /// <c>history_changed_at</c>), or null when it changed nowhere: the replay then decides nothing again (#3028 I3).
  /// </summary>
  public Guid? HistoryChangedAt { get; init; }
}

/// <summary>What a replay of one row asks the stamp read (#3028).</summary>
/// <param name="Model">The model's CLR name, as its stamps record it.</param>
/// <param name="Row">The row, or null to read no stamp.</param>
/// <param name="AfterSeq">The start's stamp mark: only the stamps above it are read; null reads every stamp of the row.</param>
/// <param name="CollectiveIds">The collectives the replay merges by the rule before stamping.</param>
/// <param name="Perspective">The perspective whose cursor says where the row's history changed, or null to read none.</param>
internal sealed record CollectiveStampQuery(
  string Model, Guid? Row, long? AfterSeq, IReadOnlyList<Guid> CollectiveIds, string? Perspective);

/// <summary>
/// A decision of "not reached" (#3028 I2): a completed stamped apply of the row's model and tenant that left no stamp on
/// the row. A history change before its cut decides it again (I3).
/// </summary>
/// <param name="ApplyId">The apply's id.</param>
/// <param name="CollectiveId">The collective it ran.</param>
/// <param name="EntryKey">Its handler.</param>
/// <param name="CommitSequence">The collective's commit sequence: its cut on the row is after the last event committed before it.</param>
internal sealed record CollectiveMarker(long ApplyId, Guid CollectiveId, string EntryKey, long CommitSequence);

/// <summary>One page of a row's markers (#3028 I3), in commit order, after <see cref="After"/>.</summary>
/// <param name="Model">The model's CLR name.</param>
/// <param name="Row">The row.</param>
/// <param name="Tenant">The row's tenant, or null.</param>
/// <param name="AfterCommitSequence">Only applies committed after it: the earliest commit sequence at or after the change.</param>
/// <param name="After">The last marker of the previous page, by commit sequence and apply, or null for the first page.</param>
/// <param name="Limit">The page size.</param>
internal sealed record CollectiveMarkerQuery(
  string Model, Guid Row, string? Tenant, long AfterCommitSequence, (long CommitSequence, long ApplyId)? After, int Limit);

/// <summary>
/// The reads a replay and a snapshot make of a row's collective stamps (#3028): the stamps to fold, with the stamped
/// state of the applies the replay merges, and the highest stamp a snapshot of the row holds.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema identifier is formatted in, quoted by PgIdentifier; every value is a bound parameter.")]
internal static class CollectiveStamps {
  /// <summary>
  /// The read of one row's stamps and of the stamped applies among <c>@ids</c>: one statement, four kinds of row. A
  /// stamp's apply record is joined by its id; a stamp of an apply that is no longer stamped (partial, #3028 E13) is the
  /// rule before stamping's, and a stamp whose record is gone comes back with no collective. The fourth is where the
  /// row's history changed, read from its cursor while its rewind flag is set (I3), so a rewind learns it with no
  /// statement of its own; one a cleared flag left behind is not read.
  /// </summary>
  internal static string ReadSql(string? schema) {
    var stamps = _bothTables(schema);
    var models = PgIdentifier.Qualify(schema, "wh_collective_models");
    var progress = PgIdentifier.Qualify(schema, "wh_collective_apply_progress");
    var inForce = PgIdentifier.Qualify(schema, "_wh_collective_stamping_in_force");
    var cursors = PgIdentifier.Qualify(schema, "wh_perspective_cursors");
    return "SELECT 0 AS kind, s.apply_id, p.event_id, p.entry_key, s.seq, s.anchor_event_id, s.anchor_commit_sequence, p.tenant "
      + $"FROM {stamps} s JOIN {models} m ON m.model_key = s.model_key LEFT JOIN {progress} p ON p.apply_id = s.apply_id "
      + "WHERE m.model_name = @model AND s.row_id = @row AND (@after::bigint IS NULL OR s.seq > @after::bigint) "
      + "AND (p.apply_id IS NULL OR p.stamped) "
      + "UNION ALL SELECT 1, NULL, p.event_id, p.entry_key, NULL, NULL, NULL, NULL "
      + $"FROM {progress} p WHERE p.event_id = ANY(@ids) AND p.stamped "
      + $"UNION ALL SELECT 2, NULL, NULL, NULL, NULL, NULL, NULL, CASE WHEN {inForce}() THEN 'in force' END "
      + "UNION ALL SELECT 3, NULL, c.history_changed_at, NULL, NULL, NULL, NULL, NULL "
      + $"FROM {cursors} c WHERE c.stream_id = @row AND c.perspective_name = @perspective AND c.history_changed_at IS NOT NULL "
      + "AND (c.status & 32) <> 0 "
      + "ORDER BY 1, 5";
  }

  /// <summary>Reads what a replay of a row needs to know about stamping.</summary>
  /// <param name="database">The service's database.</param>
  /// <param name="query">The model, the row, the start's stamp mark, the merged collectives and the cursor's perspective.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The read.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs</tests>
  internal static async Task<CollectiveStampRead> ReadAsync(
      PostgresArchiveConnection database, CollectiveStampQuery query, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(ReadSql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter("model", NpgsqlDbType.Text) { Value = query.Model });
    command.Parameters.Add(new NpgsqlParameter("row", NpgsqlDbType.Uuid) { Value = (object?)query.Row ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Bigint) { Value = (object?)query.AfterSeq ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = query.CollectiveIds.ToArray() });
    command.Parameters.Add(new NpgsqlParameter("perspective", NpgsqlDbType.Text) { Value = (object?)query.Perspective ?? DBNull.Value });
    var stamps = new List<CollectiveStampFold>();
    var stamped = new HashSet<(Guid, string)>();
    var inForce = false;
    Guid? changedAt = null;
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      switch (reader.GetInt32(0)) {
        case 0:
          stamps.Add(new CollectiveStampFold(
            reader.GetInt64(1),
            await _guidAsync(reader, 2, cancellationToken).ConfigureAwait(false),
            await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(3),
            reader.GetInt64(4),
            await _guidAsync(reader, 5, cancellationToken).ConfigureAwait(false),
            await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(6),
            await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(7)));
          break;
        case 1:
          stamped.Add((reader.GetGuid(2), reader.GetString(3)));
          break;
        case 2:
          inForce = !await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false);
          break;
        default:
          changedAt = reader.GetGuid(2);
          break;
      }
    }
    return new CollectiveStampRead(stamps, stamped, inForce) { HistoryChangedAt = changedAt };
  }

  /// <summary>
  /// One page of a row's markers (#3028 I3): the completed, stamped, not abandoned applies of the model in the row's
  /// tenant that left no stamp on the row, committed after <c>@after_cs</c>, in commit order. A collective archived whole is
  /// placed by its archived commit sequence.
  /// </summary>
  internal static string MarkersSql(string? schema) {
    var stamps = PgIdentifier.Qualify(schema, "wh_collective_stamps");
    var models = PgIdentifier.Qualify(schema, "wh_collective_models");
    var progress = PgIdentifier.Qualify(schema, "wh_collective_apply_progress");
    var events = PgIdentifier.Qualify(schema, "wh_event_store");
    var archive = PgIdentifier.Qualify(schema, "wh_event_archive");
    var archived = PgIdentifier.Qualify(schema, "wh_collective_stamps_archive");
    return "SELECT p.apply_id, p.event_id, p.entry_key, c.cs "
      + $"FROM {progress} p JOIN {models} m ON m.model_key = p.model_key "
      + $"CROSS JOIN LATERAL (SELECT COALESCE((SELECT e.commit_sequence FROM {events} e WHERE e.event_id = p.event_id), "
      + $"(SELECT a.commit_sequence FROM {archive} a WHERE a.event_id = p.event_id)) AS cs) c "
      + "WHERE m.model_name = @model AND p.tenant IS NOT DISTINCT FROM @tenant AND p.stamped AND p.completed AND NOT p.abandoned "
      + "AND c.cs > @after_cs AND (@page_cs::bigint IS NULL OR (c.cs, p.apply_id) > (@page_cs::bigint, @page_apply::bigint)) "
      + $"AND NOT EXISTS (SELECT 1 FROM {stamps} s WHERE s.model_key = p.model_key AND s.row_id = @row AND s.apply_id = p.apply_id) "
      + $"AND NOT EXISTS (SELECT 1 FROM {archived} s WHERE s.model_key = p.model_key AND s.row_id = @row AND s.apply_id = p.apply_id) "
      + "ORDER BY c.cs, p.apply_id LIMIT @limit";
  }

  /// <summary>Reads one page of a row's markers.</summary>
  /// <param name="database">The service's database.</param>
  /// <param name="query">The row, its tenant, the commit sequence the markers follow, and the page.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The page, in commit order.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs</tests>
  internal static async Task<IReadOnlyList<CollectiveMarker>> MarkersAsync(
      PostgresArchiveConnection database, CollectiveMarkerQuery query, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(MarkersSql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter("model", NpgsqlDbType.Text) { Value = query.Model });
    command.Parameters.Add(new NpgsqlParameter("row", NpgsqlDbType.Uuid) { Value = query.Row });
    command.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Text) { Value = (object?)query.Tenant ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("after_cs", NpgsqlDbType.Bigint) { Value = query.AfterCommitSequence });
    command.Parameters.Add(new NpgsqlParameter("page_cs", NpgsqlDbType.Bigint) { Value = (object?)query.After?.CommitSequence ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("page_apply", NpgsqlDbType.Bigint) { Value = (object?)query.After?.ApplyId ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = query.Limit });
    var markers = new List<CollectiveMarker>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      markers.Add(new CollectiveMarker(reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3)));
    }
    return markers;
  }

  /// <summary>
  /// The highest stamp of the row, leaving out those anchored at <c>@last</c> when it is given (#3028 I5); zero for a row
  /// with no stamp.
  /// </summary>
  internal static string MarkSql(string? schema) =>
    $"SELECT COALESCE(max(s.seq), 0) FROM {_bothTables(schema)} s "
    + $"JOIN {PgIdentifier.Qualify(schema, "wh_collective_models")} m ON m.model_key = s.model_key "
    + "WHERE m.model_name = @model AND s.row_id = @row AND (@last::uuid IS NULL OR s.anchor_event_id IS DISTINCT FROM @last::uuid)";

  /// <summary>Reads the stamp mark a snapshot of <paramref name="rowId"/> records.</summary>
  /// <param name="database">The service's database.</param>
  /// <param name="modelName">The model's CLR name, as its stamps record it.</param>
  /// <param name="rowId">The row.</param>
  /// <param name="lastEventId">The row's last event after the write the snapshot follows, or null to count every stamp.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The mark.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs</tests>
  internal static async Task<long> MarkAsync(
      PostgresArchiveConnection database, string modelName, Guid rowId, Guid? lastEventId, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(MarkSql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter("model", NpgsqlDbType.Text) { Value = modelName });
    command.Parameters.Add(new NpgsqlParameter("row", NpgsqlDbType.Uuid) { Value = rowId });
    command.Parameters.Add(new NpgsqlParameter("last", NpgsqlDbType.Uuid) { Value = (object?)lastEventId ?? DBNull.Value });
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>
  /// The delete of a record's stamps a purge (<c>ModelAction.Purge</c>) runs with its delete of the record (#3028 A.1, E17):
  /// every life of the record goes, so no replay of it folds a stamp again, and a later life starts with none. The stamps
  /// table is taken beside the record's table, in the same schema, and reached by the model's key, so the delete is a range
  /// of the stamps' primary key.
  /// </summary>
  /// <param name="store">The live store as the statements name it, bare or qualified.</param>
  /// <param name="id">The record's parameter.</param>
  /// <param name="model">The parameter bound to the model's CLR name, as its stamps record it.</param>
  /// <param name="hold">The purge's hold predicate, or null.</param>
  /// <param name="archived">The stamps kept beside the archive (#3028 D4) rather than the hot ones; a purge runs both.</param>
  /// <returns>The statement.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveStampingRetentionTests.cs:H24_ErasureOfAStampedStream_RemovesItsStampsAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectivePurgeStampsTests.cs:APurge_RemovesTheRecordsStamps_AndUnderAStaleFenceRemovesNothingAsync</tests>
  internal static string PurgeSql(string store, string id, string model, string? hold, bool archived = false) {
    var dot = store.LastIndexOf('.');
    var schema = dot < 0 ? "" : store[..(dot + 1)];
    var table = archived ? "wh_collective_stamps_archive" : "wh_collective_stamps";
    return $"DELETE FROM {schema}{table} s USING {schema}wh_collective_models m "
      + $"WHERE m.model_name = {model} AND s.model_key = m.model_key AND s.row_id = {id}"
      + (hold is null ? "" : " AND " + hold);
  }

  /// <summary>The stream of each of <c>@ids</c> the hot store holds.</summary>
  internal static string StreamsSql(string? schema) =>
    $"SELECT event_id, stream_id FROM {PgIdentifier.Qualify(schema, "wh_event_store")} WHERE event_id = ANY(@ids)";

  /// <summary>
  /// The streams the hot store holds the given collectives on (#3028 referenced-payload reads): a stamp names its
  /// collective, and the replay reads exactly that collective's stream.
  /// </summary>
  /// <param name="database">The service's database.</param>
  /// <param name="collectiveIds">The collectives.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each collective the hot store holds, with its stream.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs</tests>
  internal static async Task<IReadOnlyDictionary<Guid, Guid>> StreamsAsync(
      PostgresArchiveConnection database, IReadOnlyList<Guid> collectiveIds, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(StreamsSql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = collectiveIds.ToArray() });
    var streams = new Dictionary<Guid, Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      streams[reader.GetGuid(0)] = reader.GetGuid(1);
    }
    return streams;
  }

  /// <summary>
  /// A row's stamps wherever they are kept (#3028 D4): the hot table and, for the stamps whose anchor is archived, the table
  /// beside the archive. Each is read by its own primary key, the row's quals pushed into both halves.
  /// </summary>
  private static string _bothTables(string? schema) =>
    "(SELECT model_key, row_id, life_id, apply_id, seq, anchor_event_id, anchor_commit_sequence FROM "
    + PgIdentifier.Qualify(schema, "wh_collective_stamps")
    + " UNION ALL SELECT model_key, row_id, life_id, apply_id, seq, anchor_event_id, anchor_commit_sequence FROM "
    + PgIdentifier.Qualify(schema, "wh_collective_stamps_archive") + ")";

  /// <summary>The forced losses among <c>@applies</c> (<c>wh_report_forced_collective_losses</c>).</summary>
  internal static string ForcedLossesSql(string? schema) =>
    "SELECT apply_id, collective_id, entry_key, tenant, reported_now FROM "
    + PgIdentifier.Qualify(schema, "wh_report_forced_collective_losses") + "(@applies)";

  /// <summary>
  /// The applies among <paramref name="applyIds"/> whose collective's stream an operator purged anyway (#3028 D8, the owner's
  /// decision 2): each loss as the forced purge's report names it, and whether this read reported it first, so one replay
  /// in the fleet alerts and counts it.
  /// </summary>
  /// <param name="database">The service's database.</param>
  /// <param name="applyIds">The applies whose collective a replay cannot read.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The forced losses among them.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectivePayloadLossTests.cs:AStampedCollectiveWhoseStreamWasForcedAway_IsLeftOut_RecordedOnceNamingIt_AlertedAndCounted_AndTheRebuildReportsItAsync</tests>
  internal static async Task<IReadOnlyList<CollectiveLossRow>> ForcedLossesAsync(
      PostgresArchiveConnection database, IReadOnlyList<long> applyIds, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(ForcedLossesSql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter("applies", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = applyIds.ToArray() });
    var losses = new List<CollectiveLossRow>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      losses.Add(new CollectiveLossRow(
        reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2),
        await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(3),
        reader.GetBoolean(4)));
    }
    return losses;
  }

  private static async Task<Guid?> _guidAsync(System.Data.Common.DbDataReader reader, int ordinal, CancellationToken cancellationToken) =>
    await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(ordinal);
}
