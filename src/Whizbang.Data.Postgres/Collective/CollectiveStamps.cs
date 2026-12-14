// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Perspectives;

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
  long ApplyId, Guid? CollectiveId, string? EntryKey, long Seq, Guid? AnchorEventId, long? AnchorCommitSequence, string? Tenant) {
  /// <summary>The apply's recorded coverage (#3028 addendum A.4), or null for an apply that recorded none.</summary>
  public short? Coverage { get; init; }

  /// <summary>The apply's recorded fingerprints (#3028 addendum A.5); each null where it recorded none.</summary>
  public CollectiveRecordedFingerprints Fingerprints { get; init; } = CollectiveRecordedFingerprints.None;
}

/// <summary>The fingerprints an apply recorded (#3028 addendum A.5): its options, predicate and SET list; each null where none.</summary>
/// <param name="Options">SHA-256 of the semantic resolved options.</param>
/// <param name="Predicate">SHA-256 of the rendered WHERE and its values.</param>
/// <param name="Setters">SHA-256 of the rendered SET list and its values.</param>
internal sealed record CollectiveRecordedFingerprints(byte[]? Options, byte[]? Predicate, byte[]? Setters) {
  /// <summary>None recorded.</summary>
  public static CollectiveRecordedFingerprints None { get; } = new(null, null, null);
}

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

  /// <summary>
  /// The applies a recapture decides again on this row (#3028 addendum A.6), each with the soft-deleted treatment of its
  /// target options: read from an open recapture pass whose delta has passed the row, so a flagged rewind decides them
  /// again under the target. Empty when none.
  /// </summary>
  public IReadOnlyDictionary<long, SoftDeletedRowTreatment> Recaptured { get; init; } = new Dictionary<long, SoftDeletedRowTreatment>();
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
internal sealed record CollectiveMarker(long ApplyId, Guid CollectiveId, string EntryKey, long CommitSequence) {
  /// <summary>The apply's recorded coverage, or null for an apply that recorded none.</summary>
  public short? Coverage { get; init; }

  /// <summary>Whether the apply left a stamp on the row: only an apply read by its id (a recapture's) can have one.</summary>
  public bool Stamped { get; init; }
}

/// <summary>One page of a row's markers (#3028 I3), in commit order, after <see cref="After"/>.</summary>
/// <param name="Model">The model's CLR name.</param>
/// <param name="Row">The row.</param>
/// <param name="Tenant">The row's tenant, or null.</param>
/// <param name="AfterCommitSequence">Only applies committed after it: the earliest commit sequence at or after the change.</param>
/// <param name="After">The last marker of the previous page, by commit sequence and apply, or null for the first page.</param>
/// <param name="Limit">The page size.</param>
internal sealed record CollectiveMarkerQuery(
  string Model, Guid Row, string? Tenant, long AfterCommitSequence, (long CommitSequence, long ApplyId)? After, int Limit) {
  /// <summary>
  /// Only these applies, whether or not they left a stamp on the row and wherever they were committed (a recapture's or the
  /// legacy settling pass's); null reads the row's markers after <see cref="AfterCommitSequence"/>.
  /// </summary>
  public IReadOnlyList<long>? ApplyIds { get; init; }
}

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
    var stamps = PgIdentifier.Qualify(schema, "wh_collective_stamps");
    var models = PgIdentifier.Qualify(schema, "wh_collective_models");
    var progress = PgIdentifier.Qualify(schema, "wh_collective_apply_progress");
    var inForce = PgIdentifier.Qualify(schema, "_wh_collective_stamping_in_force");
    var cursors = PgIdentifier.Qualify(schema, "wh_perspective_cursors");
    var recaptures = PgIdentifier.Qualify(schema, "wh_collective_recaptures");
    var recaptured = PgIdentifier.Qualify(schema, "wh_collective_recapture_applies");
    const string NO_FINGERPRINTS = ", NULL::smallint, NULL::bytea, NULL::bytea, NULL::bytea ";
    return "SELECT 0 AS kind, s.apply_id, p.event_id, p.entry_key, s.seq, s.anchor_event_id, s.anchor_commit_sequence, p.tenant, "
      + "p.coverage, p.options_fp, p.predicate_fp, p.setters_fp "
      + $"FROM {stamps} s JOIN {models} m ON m.model_key = s.model_key LEFT JOIN {progress} p ON p.apply_id = s.apply_id "
      + "WHERE m.model_name = @model AND s.row_id = @row AND (@after::bigint IS NULL OR s.seq > @after::bigint) "
      + "AND (p.apply_id IS NULL OR p.stamped) "
      + "UNION ALL SELECT 1, NULL, p.event_id, p.entry_key, NULL, NULL, NULL, NULL" + NO_FINGERPRINTS
      + $"FROM {progress} p WHERE p.event_id = ANY(@ids) AND p.stamped "
      + $"UNION ALL SELECT 2, NULL, NULL, NULL, NULL, NULL, NULL, CASE WHEN {inForce}() THEN 'in force' END" + NO_FINGERPRINTS
      + "UNION ALL SELECT 3, NULL, c.history_changed_at, NULL, NULL, NULL, NULL, NULL" + NO_FINGERPRINTS
      + $"FROM {cursors} c WHERE c.stream_id = @row AND c.perspective_name = @perspective AND c.history_changed_at IS NOT NULL "
      + "AND (c.status & 32) <> 0 "
      // #3028 addendum A.6: the applies an open recapture decides again on this row, once its delta has passed the row; only
      // a rewind (which names its perspective) decides them, never a rebuild.
      + "UNION ALL SELECT 4, a.apply_id, NULL, NULL, NULL, NULL, NULL, NULL, a.target_coverage, NULL, NULL, NULL "
      + $"FROM {recaptures} r JOIN {recaptured} a ON a.pass_id = r.pass_id JOIN {models} m ON m.model_key = r.model_key "
      + "WHERE @perspective::text IS NOT NULL AND m.model_name = @model AND r.finished_at IS NULL "
      + "AND (r.delta_done_at IS NOT NULL OR @row <= r.cursor_row_id) "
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
    var recaptured = new Dictionary<long, SoftDeletedRowTreatment>();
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
            await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(7)) {
            Coverage = await reader.IsDBNullAsync(8, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt16(8),
            Fingerprints = new CollectiveRecordedFingerprints(
              await _bytesAsync(reader, 9, cancellationToken).ConfigureAwait(false),
              await _bytesAsync(reader, 10, cancellationToken).ConfigureAwait(false),
              await _bytesAsync(reader, 11, cancellationToken).ConfigureAwait(false)),
          });
          break;
        case 1:
          stamped.Add((reader.GetGuid(2), reader.GetString(3)));
          break;
        case 2:
          inForce = !await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false);
          break;
        case 3:
          changedAt = reader.GetGuid(2);
          break;
        default:
          recaptured[reader.GetInt64(1)] = CollectiveCoverageBits.SoftDeletedRows(reader.GetInt16(8));
          break;
      }
    }
    return new CollectiveStampRead(stamps, stamped, inForce) { HistoryChangedAt = changedAt, Recaptured = recaptured };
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
    // #3028 addendum A.6, D5: an apply named by its id (a recapture's, or one the legacy settling pass settles) is read
    // whether or not it is stamped or left a stamp on the row, wherever it was committed; it is still read only in the row's
    // tenant and only when it completed.
    return "SELECT p.apply_id, p.event_id, p.entry_key, c.cs, p.coverage, "
      + $"EXISTS (SELECT 1 FROM {stamps} s WHERE s.model_key = p.model_key AND s.row_id = @row AND s.apply_id = p.apply_id) AS stamped "
      + $"FROM {progress} p JOIN {models} m ON m.model_key = p.model_key "
      + $"CROSS JOIN LATERAL (SELECT COALESCE((SELECT e.commit_sequence FROM {events} e WHERE e.event_id = p.event_id), "
      + $"(SELECT a.commit_sequence FROM {archive} a WHERE a.event_id = p.event_id)) AS cs) c "
      + "WHERE m.model_name = @model AND p.tenant IS NOT DISTINCT FROM @tenant AND p.completed AND NOT p.abandoned "
      + "AND (@page_cs::bigint IS NULL OR (c.cs, p.apply_id) > (@page_cs::bigint, @page_apply::bigint)) "
      + "AND CASE WHEN @applies::bigint[] IS NULL THEN p.stamped AND c.cs > @after_cs "
      + $"AND NOT EXISTS (SELECT 1 FROM {stamps} s WHERE s.model_key = p.model_key AND s.row_id = @row AND s.apply_id = p.apply_id) "
      + "ELSE p.apply_id = ANY(@applies::bigint[]) AND c.cs IS NOT NULL END "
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
    command.Parameters.Add(new NpgsqlParameter("applies", NpgsqlDbType.Array | NpgsqlDbType.Bigint) {
      Value = query.ApplyIds is { } applies ? applies.ToArray() : DBNull.Value,
    });
    var markers = new List<CollectiveMarker>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      markers.Add(new CollectiveMarker(reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3)) {
        Coverage = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt16(4),
        Stamped = reader.GetBoolean(5),
      });
    }
    return markers;
  }

  /// <summary>
  /// The highest stamp of the row, leaving out those anchored at <c>@last</c> when it is given (#3028 I5); zero for a row
  /// with no stamp.
  /// </summary>
  internal static string MarkSql(string? schema) =>
    $"SELECT COALESCE(max(s.seq), 0) FROM {PgIdentifier.Qualify(schema, "wh_collective_stamps")} s "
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

  private static async Task<byte[]?> _bytesAsync(System.Data.Common.DbDataReader reader, int ordinal, CancellationToken cancellationToken) =>
    await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false) ? null : (byte[])reader.GetValue(ordinal);

  private static async Task<Guid?> _guidAsync(System.Data.Common.DbDataReader reader, int ordinal, CancellationToken cancellationToken) =>
    await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(ordinal);
}
