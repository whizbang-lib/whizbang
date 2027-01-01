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
  /// <summary>
  /// The coverage the apply recorded (#3028 addendum A.4, bit-packed as <see cref="Whizbang.Core.Perspectives.ResolvedCollectiveOptions.Coverage"/>),
  /// or 0 when its apply record is gone: a re-decision at a cut where the record is deleted follows its soft-deleted
  /// treatment (H43).
  /// </summary>
  public short Coverage { get; init; }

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
  /// The row's absences that returned and are not caught up yet (#3028 A.7): each with the event it returned at, where the
  /// replay that passes it decides the applies that passed the row while it was away.
  /// </summary>
  public IReadOnlyList<(long AbsenceId, Guid ReturnEventId)> Returns { get; init; } = [];

  /// <summary>
  /// The applies a recapture decides again on this row (#3028 addendum A.6), each with the coverage of its target options: read from an open recapture pass whose delta has passed the row, so a flagged rewind decides them
  /// again under the target. Empty when none.
  /// </summary>
  public IReadOnlyDictionary<long, short> Recaptured { get; init; } = new Dictionary<long, short>();
}


/// <summary>
/// One episode a record spent away from its table and came back from (#3028 addendum A.7): archived or dropped (kinds 2 and
/// 3) or evicted (4). A recapture decides an apply that passed the record while it was away at the return, under the target's
/// treatment of that state.
/// </summary>
/// <param name="Kind">The absence's kind.</param>
/// <param name="LeftMark">The commit-order position of collective events when the record left.</param>
/// <param name="Unfinished">The collectives in flight when it left.</param>
/// <param name="ReturnedMark">The commit-order position when it came back.</param>
/// <param name="ReturnEventId">The event it came back at.</param>
internal sealed record CollectiveAbsenceEpisode(short Kind, long LeftMark, IReadOnlyList<Guid> Unfinished, long ReturnedMark, Guid ReturnEventId) {
  /// <summary>Whether the collective at <paramref name="commitSequence"/> passed the record while it was away.</summary>
  /// <param name="collectiveId">The collective.</param>
  /// <param name="commitSequence">Its commit sequence.</param>
  /// <returns>True when it did.</returns>
  public bool Covers(Guid collectiveId, long? commitSequence) =>
    (commitSequence > LeftMark || Unfinished.Contains(collectiveId)) && commitSequence <= ReturnedMark;

  /// <summary>
  /// Where a decision made again under <paramref name="coverage"/> is placed (#3028 A.6, A.7): an apply that passed the record
  /// while one of <paramref name="episodes"/> had it away is decided at that episode's return, or left out (not reached)
  /// where the coverage skips that state; any other at <paramref name="cut"/>, as is one whose return the replay does not
  /// fold.
  /// </summary>
  /// <param name="episodes">The record's episodes away that ended in a return.</param>
  /// <param name="cut">The decision's commit-order cut.</param>
  /// <param name="collectiveId">The apply's collective.</param>
  /// <param name="commitSequence">The collective's commit sequence.</param>
  /// <param name="coverage">The coverage the decision is made under.</param>
  /// <param name="cutAt">The replay's cut at an event: after it, -1 before every one, or null when it does not fold it.</param>
  /// <returns>The cut the decision is placed after, and whether it is left out.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveAbsenceEpisodeTests.cs</tests>
  public static (int After, bool LeftOut) Place(
      IReadOnlyList<CollectiveAbsenceEpisode> episodes, int cut, Guid collectiveId, long? commitSequence, short coverage,
      Func<Guid, int?> cutAt) {
    if (episodes.FirstOrDefault(e => e.Covers(collectiveId, commitSequence)) is not { } episode) {
      return (cut, false);
    }
    var returned = cutAt(episode.ReturnEventId) ?? cut;
    return CollectiveCoverageBits.AbsentRows(coverage, episode.Kind) switch {
      AbsentRowTreatment.Skip => (returned, true),
      AbsentRowTreatment.Defer => (returned, false),
      _ => (cut, false),
    };
  }
}

/// <summary>An apply that passed a record while it was away, pending at its return (#3028 A.7).</summary>
/// <param name="ApplyId">The apply's id.</param>
/// <param name="CollectiveId">The collective it ran.</param>
/// <param name="EntryKey">Its handler.</param>
/// <param name="Tenant">The tenant the apply recorded, or null.</param>
internal sealed record CollectivePendingApply(long ApplyId, Guid CollectiveId, string EntryKey, string? Tenant) {
  /// <summary>The coverage the apply recorded (#3028 addendum A.4), bit-packed.</summary>
  public short Coverage { get; init; }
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
  /// <summary>The coverage the apply recorded (#3028 addendum A.4), bit-packed.</summary>
  public short Coverage { get; init; }

  /// <summary>Whether the apply left a stamp on the row, hot or archived: only an apply read by its id (a recapture's) can have one.</summary>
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
  private const string MODEL_PARAMETER = "model";

  /// <summary>
  /// The read of one row's stamps and of the stamped applies among <c>@ids</c>: one statement, six kinds of row. A
  /// stamp's apply record is joined by its id; a stamp of an apply that is no longer stamped (partial, #3028 E13) is the
  /// rule before stamping's, and a stamp whose record is gone comes back with no collective. Then whether stamping is in
  /// force; where the row's history changed, read from its cursor while its rewind flag is set (I3), so a rewind learns
  /// it with no statement of its own (one a cleared flag left behind is not read); the row's absences that returned and
  /// are still catching up (A.7); and the applies an open recapture decides again on the row (A.6).
  /// </summary>
  internal static string ReadSql(string? schema) {
    var stamps = _bothTables(schema);
    var models = PgIdentifier.Qualify(schema, CollectiveTables.MODELS);
    var progress = PgIdentifier.Qualify(schema, CollectiveTables.APPLY_PROGRESS);
    var inForce = PgIdentifier.Qualify(schema, "_wh_collective_stamping_in_force");
    var cursors = PgIdentifier.Qualify(schema, "wh_perspective_cursors");
    var absences = PgIdentifier.Qualify(schema, CollectiveTables.ABSENCES);
    var recaptures = PgIdentifier.Qualify(schema, CollectiveTables.RECAPTURES);
    var recaptured = PgIdentifier.Qualify(schema, CollectiveTables.RECAPTURE_APPLIES);
    const string NO_FINGERPRINTS = ", NULL::smallint, NULL::bytea, NULL::bytea, NULL::bytea ";
    return "SELECT 0 AS kind, s.apply_id, p.event_id, p.entry_key, s.seq, s.anchor_event_id, s.anchor_commit_sequence, p.tenant, "
      + "COALESCE(p.coverage, 0)::smallint AS coverage, p.options_fp, p.predicate_fp, p.setters_fp "
      + $"FROM {stamps} s JOIN {models} m ON m.model_key = s.model_key LEFT JOIN {progress} p ON p.apply_id = s.apply_id "
      + "WHERE m.model_name = @model AND s.row_id = @row AND (@after::bigint IS NULL OR s.seq > @after::bigint) "
      + "AND (p.apply_id IS NULL OR p.stamped) "
      + "UNION ALL SELECT 1, NULL, p.event_id, p.entry_key, NULL, NULL, NULL, NULL" + NO_FINGERPRINTS
      + $"FROM {progress} p WHERE p.event_id = ANY(@ids) AND p.stamped "
      + $"UNION ALL SELECT 2, NULL, NULL, NULL, NULL, NULL, NULL, CASE WHEN {inForce}() THEN 'in force' END" + NO_FINGERPRINTS
      // #3028 A.7: the row's absences that returned and are not caught up yet, each at the event it returned at.
      + "UNION ALL SELECT 4, a.absence_id, a.return_event_id, NULL, NULL, NULL, NULL, NULL" + NO_FINGERPRINTS
      + $"FROM {absences} a WHERE a.model_name = @model AND a.row_id = @row "
      + "AND a.returned_mark IS NOT NULL AND a.caught_up_at IS NULL "
      + "UNION ALL SELECT 3, NULL, c.history_changed_at, NULL, NULL, NULL, NULL, NULL" + NO_FINGERPRINTS
      + $"FROM {cursors} c WHERE c.stream_id = @row AND c.perspective_name = @perspective AND c.history_changed_at IS NOT NULL "
      + "AND (c.status & 32) <> 0 "
      // #3028 addendum A.6: the applies an open recapture decides again on this row, once its delta has passed the row; only
      // a rewind (which names its perspective) decides them, never a rebuild.
      + "UNION ALL SELECT 5, a.apply_id, NULL, NULL, NULL, NULL, NULL, NULL, a.target_coverage, NULL, NULL, NULL "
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
    command.Parameters.Add(new NpgsqlParameter(MODEL_PARAMETER, NpgsqlDbType.Text) { Value = query.Model });
    command.Parameters.Add(new NpgsqlParameter("row", NpgsqlDbType.Uuid) { Value = (object?)query.Row ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Bigint) { Value = (object?)query.AfterSeq ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = query.CollectiveIds.ToArray() });
    command.Parameters.Add(new NpgsqlParameter("perspective", NpgsqlDbType.Text) { Value = (object?)query.Perspective ?? DBNull.Value });
    var stamps = new List<CollectiveStampFold>();
    var stamped = new HashSet<(Guid, string)>();
    var recaptured = new Dictionary<long, short>();
    var inForce = false;
    Guid? changedAt = null;
    var returns = new List<(long, Guid)>();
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
            Coverage = reader.GetInt16(8),
            Fingerprints = new CollectiveRecordedFingerprints(
              reader.GetValue(9) as byte[],
              reader.GetValue(10) as byte[],
              reader.GetValue(11) as byte[]),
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
        case 4:
          returns.Add((reader.GetInt64(1), reader.GetGuid(2)));
          break;
        default:
          recaptured[reader.GetInt64(1)] = reader.GetInt16(8);
          break;
      }
    }
    return new CollectiveStampRead(stamps, stamped, inForce) { HistoryChangedAt = changedAt, Returns = returns, Recaptured = recaptured };
  }

  /// <summary>
  /// One page of a row's markers (#3028 I3): the completed, stamped, not abandoned applies of the model in the row's
  /// tenant that left no stamp on the row, committed after <c>@after_cs</c>, in commit order. A collective archived whole is
  /// placed by its archived commit sequence.
  /// </summary>
  internal static string MarkersSql(string? schema) {
    var stamps = PgIdentifier.Qualify(schema, CollectiveTables.STAMPS);
    var models = PgIdentifier.Qualify(schema, CollectiveTables.MODELS);
    var progress = PgIdentifier.Qualify(schema, CollectiveTables.APPLY_PROGRESS);
    var events = PgIdentifier.Qualify(schema, "wh_event_store");
    var archive = PgIdentifier.Qualify(schema, "wh_event_archive");
    var archived = PgIdentifier.Qualify(schema, CollectiveTables.STAMPS_ARCHIVE);
    // #3028 addendum A.6, D5: an apply named by its id (a recapture's, or one the legacy settling pass settles) is read
    // whether or not it is stamped or left a stamp on the row, hot or archived (D4), wherever it was committed; it is still
    // read only in the row's tenant and only when it completed.
    return "SELECT p.apply_id, p.event_id, p.entry_key, c.cs, COALESCE(p.coverage, 0)::smallint, "
      + $"(EXISTS (SELECT 1 FROM {stamps} s WHERE s.model_key = p.model_key AND s.row_id = @row AND s.apply_id = p.apply_id) "
      + $"OR EXISTS (SELECT 1 FROM {archived} s WHERE s.model_key = p.model_key AND s.row_id = @row AND s.apply_id = p.apply_id)) AS stamped "
      + $"FROM {progress} p JOIN {models} m ON m.model_key = p.model_key "
      + $"CROSS JOIN LATERAL (SELECT COALESCE((SELECT e.commit_sequence FROM {events} e WHERE e.event_id = p.event_id), "
      + $"(SELECT a.commit_sequence FROM {archive} a WHERE a.event_id = p.event_id)) AS cs) c "
      + "WHERE m.model_name = @model AND p.tenant IS NOT DISTINCT FROM @tenant AND p.completed AND NOT p.abandoned "
      + "AND (@page_cs::bigint IS NULL OR (c.cs, p.apply_id) > (@page_cs::bigint, @page_apply::bigint)) "
      + "AND CASE WHEN @applies::bigint[] IS NULL THEN p.stamped AND c.cs > @after_cs "
      + $"AND NOT EXISTS (SELECT 1 FROM {stamps} s WHERE s.model_key = p.model_key AND s.row_id = @row AND s.apply_id = p.apply_id) "
      + $"AND NOT EXISTS (SELECT 1 FROM {archived} s WHERE s.model_key = p.model_key AND s.row_id = @row AND s.apply_id = p.apply_id) "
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
    command.Parameters.Add(new NpgsqlParameter(MODEL_PARAMETER, NpgsqlDbType.Text) { Value = query.Model });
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
        Coverage = reader.GetInt16(4),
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
    $"SELECT COALESCE(max(s.seq), 0) FROM {_bothTables(schema)} s "
    + $"JOIN {PgIdentifier.Qualify(schema, CollectiveTables.MODELS)} m ON m.model_key = s.model_key "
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
    command.Parameters.Add(new NpgsqlParameter(MODEL_PARAMETER, NpgsqlDbType.Text) { Value = modelName });
    command.Parameters.Add(new NpgsqlParameter("row", NpgsqlDbType.Uuid) { Value = rowId });
    command.Parameters.Add(new NpgsqlParameter("last", NpgsqlDbType.Uuid) { Value = (object?)lastEventId ?? DBNull.Value });
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>
  /// The applies pending at an absence's return (#3028 A.7, Option C): stamped applies of the record's model and tenant,
  /// whose recorded coverage defers the state the record was in, whose collective committed after the departure's mark or
  /// was unfinished then, and at or before the return; that passed the record while it was away, left no stamp on it, and
  /// were not decided by an earlier catch-up. In apply order, at most <c>@limit</c>. A stamp of the apply on the record,
  /// hot or archived with its anchor (#3028 D4), says it reached the record; an apply whose collective an operator forced
  /// away (D8) is not pending. A collective the stamper has not reached yet (no commit sequence) counts as after the departure.
  /// The catch-up decides the pending applies in apply order (H44), so an unstamped one takes its place by its apply, as a
  /// stamped one does.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs:Pending_TakesAnApplyWhoseCollectiveTheStamperHasNotReachedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs:Pending_LeavesOutAnApplyWhosePayloadWasForcedAwayAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs:Pending_LeavesOutAnApplyThatStampedTheRecord_HotOrArchivedAsync</tests>
  internal static string PendingSql(string? schema) {
    var absences = PgIdentifier.Qualify(schema, CollectiveTables.ABSENCES);
    var models = PgIdentifier.Qualify(schema, CollectiveTables.MODELS);
    var progress = PgIdentifier.Qualify(schema, CollectiveTables.APPLY_PROGRESS);
    var stamps = PgIdentifier.Qualify(schema, CollectiveTables.STAMPS);
    var events = PgIdentifier.Qualify(schema, "wh_event_store");
    var archive = PgIdentifier.Qualify(schema, "wh_event_archive");
    var archivedStamps = PgIdentifier.Qualify(schema, CollectiveTables.STAMPS_ARCHIVE);
    return "SELECT p.apply_id, p.event_id, p.entry_key, p.tenant, COALESCE(p.coverage, 0)::smallint "
      + $"FROM {absences} a JOIN {models} m ON m.model_name = a.model_name JOIN {progress} p ON p.model_key = m.model_key "
      + $"CROSS JOIN LATERAL (SELECT COALESCE((SELECT e.commit_sequence FROM {events} e WHERE e.event_id = p.event_id), "
      + $"(SELECT ar.commit_sequence FROM {archive} ar WHERE ar.event_id = p.event_id)) AS cs) c "
      + "WHERE a.absence_id = @absence AND p.stamped AND (p.tenant = a.tenant OR p.tenant IS NULL) "
      + "AND ((p.coverage >> (CASE a.kind WHEN 1 THEN 0 WHEN 4 THEN 4 ELSE 2 END)) & 3) = 2 "
      // A collective the stamper has not reached yet has no commit sequence: it can only be newer than the departure (one that
      // reached the record before it left left a stamp), so it counts as after it, never passed over.
      + "AND (c.cs IS NULL OR c.cs > a.left_mark OR p.event_id = ANY(a.unfinished)) AND (c.cs IS NULL OR c.cs <= a.returned_mark) "
      // #3156: whether the apply passed the record, asked of the one implementation.
      + $"AND {PgIdentifier.Qualify(schema, "wh_collective_apply_passed")}(p.completed, p.through_id, a.row_id) "
      // #3028 D8: a collective an operator forced away is left out of every replay, so the return does not wait on it.
      + "AND p.payload_lost_at IS NULL "
      + "AND (a.caught_up_through IS NULL OR p.apply_id > a.caught_up_through) "
      + $"AND NOT EXISTS (SELECT 1 FROM {stamps} s WHERE s.model_key = m.model_key AND s.row_id = a.row_id AND s.apply_id = p.apply_id) "
      // #3028 D4: a stamp archived with its anchor's history says the apply reached the record as much as a hot one.
      + $"AND NOT EXISTS (SELECT 1 FROM {archivedStamps} s WHERE s.model_key = m.model_key AND s.row_id = a.row_id AND s.apply_id = p.apply_id) "
      + "ORDER BY p.apply_id LIMIT @limit";
  }

  /// <summary>Reads the applies pending at <paramref name="absenceId"/>'s return.</summary>
  /// <param name="database">The service's database.</param>
  /// <param name="absenceId">The absence.</param>
  /// <param name="limit">At most this many.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pending applies, in apply order.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageSoftDeleteTests.cs</tests>
  internal static async Task<IReadOnlyList<CollectivePendingApply>> PendingAsync(
      PostgresArchiveConnection database, long absenceId, int limit, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(PendingSql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter("absence", NpgsqlDbType.Bigint) { Value = absenceId });
    command.Parameters.Add(new NpgsqlParameter(nameof(limit), NpgsqlDbType.Integer) { Value = limit });
    var pending = new List<CollectivePendingApply>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      pending.Add(new CollectivePendingApply(reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2),
        await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(3)) {
        Coverage = reader.GetInt16(4),
      });
    }
    return pending;
  }

  /// <summary>Closes an absence that has nothing pending, and the catch-up its cursor kept flagged for it.</summary>
  internal static string CloseSql(string? schema) =>
    $"UPDATE {PgIdentifier.Qualify(schema, CollectiveTables.ABSENCES)} SET caught_up_at = NOW() WHERE absence_id = @absence; "
    + $"UPDATE {PgIdentifier.Qualify(schema, "wh_perspective_cursors")} SET catch_up_pending = FALSE "
    + "WHERE stream_id = @row AND perspective_name = @perspective";

  /// <summary>Closes <paramref name="absenceId"/>, which has nothing pending (#3028 A.7).</summary>
  /// <param name="database">The service's database.</param>
  /// <param name="absenceId">The absence.</param>
  /// <param name="rowId">Its row.</param>
  /// <param name="perspective">The perspective whose cursor kept the catch-up flagged.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageSoftDeleteTests.cs</tests>
  internal static async Task CloseAsync(
      PostgresArchiveConnection database, long absenceId, Guid rowId, string perspective, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(CloseSql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter("absence", NpgsqlDbType.Bigint) { Value = absenceId });
    command.Parameters.Add(new NpgsqlParameter("row", NpgsqlDbType.Uuid) { Value = rowId });
    command.Parameters.Add(new NpgsqlParameter(nameof(perspective), NpgsqlDbType.Text) { Value = perspective });
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The row's episodes away from its table that ended in a return (#3028 A.7), in the order they ended.</summary>
  internal static string EpisodesSql(string? schema) =>
    "SELECT a.kind, a.left_mark, a.unfinished, a.returned_mark, a.return_event_id "
    + $"FROM {PgIdentifier.Qualify(schema, CollectiveTables.ABSENCES)} a "
    + "WHERE a.model_name = @model AND a.row_id = @row AND a.kind IN (2, 3, 4) AND a.return_event_id IS NOT NULL "
    + "ORDER BY a.returned_mark, a.absence_id";

  /// <summary>Reads <paramref name="rowId"/>'s episodes away from its table that ended in a return (#3028 A.7).</summary>
  /// <param name="database">The service's database.</param>
  /// <param name="modelName">The model's CLR name.</param>
  /// <param name="rowId">The record.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The episodes.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveOptionsRecaptureTests.cs:H56_CoverageMismatch_ReDecideOn_RowsReDecided_AndTheRecordedOptionsReplacedAsync</tests>
  internal static async Task<IReadOnlyList<CollectiveAbsenceEpisode>> EpisodesAsync(
      PostgresArchiveConnection database, string modelName, Guid rowId, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(EpisodesSql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter(MODEL_PARAMETER, NpgsqlDbType.Text) { Value = modelName });
    command.Parameters.Add(new NpgsqlParameter("row", NpgsqlDbType.Uuid) { Value = rowId });
    var episodes = new List<CollectiveAbsenceEpisode>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      episodes.Add(new CollectiveAbsenceEpisode(
        reader.GetInt16(0), reader.GetInt64(1), reader.GetFieldValue<Guid[]>(2), reader.GetInt64(3), reader.GetGuid(4)));
    }
    return episodes;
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
    + PgIdentifier.Qualify(schema, CollectiveTables.STAMPS)
    + " UNION ALL SELECT model_key, row_id, life_id, apply_id, seq, anchor_event_id, anchor_commit_sequence FROM "
    + PgIdentifier.Qualify(schema, CollectiveTables.STAMPS_ARCHIVE) + ")";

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
