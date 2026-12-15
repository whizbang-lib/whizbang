// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The statement that writes a row together with the decisions a rewind made again on it (#3028 I3): the row write, then,
/// only when it landed, each decision of "reached" as a stamp at its new anchor under a new stamp order, the stamp of each
/// decision of "not reached" deleted, the apply's stamp count raised for a stamp it never wrote before, and the row's
/// snapshots after the rewind's start deleted (E29). A stamp kept beside the archive (D4) is decided where it is kept. One
/// statement, so a crash leaves the row and its stamps as they were, and a write the row's version refuses writes no stamp
/// either.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveDecisionWriteTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveDecisionWriteTests.cs:AWriteCarryingDecisions_DecidesAnArchivedStampWhereItIsKept_WithNoHotCopyAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the row write the store rendered and identifiers quoted by PgIdentifier are formatted in; every value is a bound parameter.")]
public static class CollectiveDecisionSql {
  private const string MODEL = "wd_model";

  /// <summary>Whether <paramref name="command"/> writes decisions (<see cref="Bind"/> bound a set), so it is read with a scalar read.</summary>
  /// <param name="command">The store's command.</param>
  /// <returns>True when it does.</returns>
  public static bool IsBound(DbCommand command) {
    ArgumentNullException.ThrowIfNull(command);
    return command.Parameters.Contains(MODEL);
  }

  /// <summary>
  /// Wraps <paramref name="rowWrite"/>, a single <c>INSERT</c> or <c>UPDATE</c> of the row with no <c>RETURNING</c>, so it
  /// writes the decisions too. The statement returns how many rows the write affected, read with a scalar read.
  /// </summary>
  /// <param name="rowWrite">The row write.</param>
  /// <param name="schema">The schema of the stamp, progress and snapshot tables, or null for unqualified names.</param>
  /// <param name="lifeExpression">The life of the written row, as the batch statement names it
  /// (<see cref="CollectiveApplyStamping.LifeExpression"/>).</param>
  /// <param name="idParameter">The name of the store's parameter that holds the row's id, without its <c>@</c>.</param>
  /// <param name="recordsAbsence">Whether the write also records the record's absence (#3028 A.7,
  /// <see cref="CollectiveAbsenceSql.Bind"/>): its departure or return, in the same statement.</param>
  /// <returns>The statement.</returns>
  public static string Wrap(string rowWrite, string? schema, string lifeExpression, string idParameter, bool recordsAbsence = false) {
    ArgumentException.ThrowIfNullOrWhiteSpace(rowWrite);
    ArgumentException.ThrowIfNullOrWhiteSpace(lifeExpression);
    var id = "@" + PgIdentifier.RequireBare(idParameter, nameof(idParameter));
    var stamps = PgIdentifier.Qualify(schema, CollectiveTables.STAMPS);
    var archivedStamps = PgIdentifier.Qualify(schema, CollectiveTables.STAMPS_ARCHIVE);
    var models = PgIdentifier.Qualify(schema, CollectiveTables.MODELS);
    var modelKey = PgIdentifier.Qualify(schema, CollectiveTables.MODEL_KEY_FUNCTION);
    var sequence = PgIdentifier.Qualify(schema, CollectiveTables.STAMP_SEQUENCE);
    var progress = PgIdentifier.Qualify(schema, CollectiveTables.APPLY_PROGRESS);
    var snapshots = PgIdentifier.Qualify(schema, "wh_perspective_snapshots");
    var events = PgIdentifier.Qualify(schema, "wh_event_store");
    var absences = PgIdentifier.Qualify(schema, CollectiveTables.ABSENCES);
    var cursors = PgIdentifier.Qualify(schema, "wh_perspective_cursors");
    return $"WITH wd_w AS ({rowWrite} RETURNING id, {lifeExpression} AS wd_life), "
      + $"wd_del AS (DELETE FROM {stamps} s USING {models} m WHERE m.model_name = @wd_model AND s.model_key = m.model_key "
      + $"AND s.row_id = {id} AND s.apply_id = ANY(@wd_unreached) AND s.life_id IN (SELECT wd_life FROM wd_w) RETURNING 1), "
      // #3028 D4: a stamp kept beside the archive is decided where it is kept: deleted there, or moved to its new anchor
      // there, never copied into the hot table (a replay reads both, so a copy would fold twice).
      + $"wd_del_ar AS (DELETE FROM {archivedStamps} s USING {models} m WHERE m.model_name = @wd_model AND s.model_key = m.model_key "
      + $"AND s.row_id = {id} AND s.apply_id = ANY(@wd_unreached) AND s.life_id IN (SELECT wd_life FROM wd_w) RETURNING 1), "
      // The reached decisions in their order, each with its new stamp order, drawn once in that order for both tables.
      + $"wd_seq AS (SELECT q.id, q.wd_life, q.apply_id, q.anchor, q.cs, nextval('{sequence}') AS seq FROM (SELECT w.id, w.wd_life, "
      + "d.apply_id, d.anchor, d.cs FROM wd_w w "
      + "CROSS JOIN unnest(@wd_reached::bigint[], @wd_anchors::uuid[], @wd_cs::bigint[]) WITH ORDINALITY AS d(apply_id, anchor, cs, ord) "
      + "ORDER BY d.ord) q), "
      + $"wd_ar AS (UPDATE {archivedStamps} s SET seq = q.seq, anchor_event_id = q.anchor, anchor_commit_sequence = q.cs "
      + $"FROM {models} m, wd_seq q WHERE m.model_name = @wd_model AND s.model_key = m.model_key AND s.row_id = q.id "
      + "AND s.life_id = q.wd_life AND s.apply_id = q.apply_id RETURNING s.apply_id), "
      + $"wd_up AS (INSERT INTO {stamps} (model_key, row_id, life_id, apply_id, seq, anchor_event_id, anchor_commit_sequence) "
      + $"SELECT {modelKey}(@wd_model::text), q.id, q.wd_life, q.apply_id, q.seq, q.anchor, q.cs FROM wd_seq q "
      + "WHERE q.apply_id NOT IN (SELECT apply_id FROM wd_ar) ORDER BY q.seq "
      + "ON CONFLICT (model_key, row_id, life_id, apply_id) DO UPDATE SET seq = EXCLUDED.seq, "
      + "anchor_event_id = EXCLUDED.anchor_event_id, anchor_commit_sequence = EXCLUDED.anchor_commit_sequence "
      + "RETURNING apply_id, (xmax = 0) AS wd_new), "
      + $"wd_count AS (UPDATE {progress} p SET stamps = p.stamps + 1 FROM wd_up u WHERE u.wd_new AND p.apply_id = u.apply_id RETURNING 1), "
      + $"wd_snap AS (DELETE FROM {snapshots} sn WHERE EXISTS (SELECT 1 FROM wd_w) AND sn.stream_id = {id} "
      + "AND sn.perspective_name = @wd_perspective AND sn.snapshot_event_id IS DISTINCT FROM @wd_start::uuid "
      + "AND (@wd_start::uuid IS NULL OR sn.snapshot_version IS NULL OR sn.snapshot_version > COALESCE("
      + $"(SELECT e.version FROM {events} e WHERE e.event_id = @wd_start::uuid), "
      + $"(SELECT st.snapshot_version FROM {snapshots} st WHERE st.stream_id = {id} AND st.perspective_name = @wd_perspective "
      + "AND st.snapshot_event_id = @wd_start::uuid LIMIT 1))) RETURNING 1), "
      // #3028 A.7: the catch-ups these decisions advance, and the cursor's catch-up released once none is left pending.
      + $"wd_cu AS (UPDATE {absences} a SET caught_up_through = c.through, caught_up_at = CASE WHEN c.done THEN NOW() END "
      + "FROM unnest(@wd_cu_ids::bigint[], @wd_cu_through::bigint[], @wd_cu_done::boolean[]) AS c(id, through, done) "
      + "WHERE EXISTS (SELECT 1 FROM wd_w) AND a.absence_id = c.id RETURNING 1), "
      + $"wd_cp AS (UPDATE {cursors} cp SET catch_up_pending = FALSE WHERE EXISTS (SELECT 1 FROM wd_w) "
      + $"AND cp.stream_id = {id} AND cp.perspective_name = @wd_perspective AND cardinality(@wd_cu_ids::bigint[]) > 0 "
      + "AND (SELECT bool_and(d) FROM unnest(@wd_cu_done::boolean[]) AS d) RETURNING 1) "
      + (recordsAbsence
        ? $", {CollectiveAbsenceSql.Ctes("wd_w", schema)} SELECT (SELECT count(*) FROM wd_w)::int{CollectiveAbsenceSql.TAIL}"
        : "SELECT count(*)::int FROM wd_w");
  }

  /// <summary>Binds <paramref name="set"/>'s parameters to the store's command; nothing for no set.</summary>
  /// <param name="command">The command running <see cref="Wrap"/>'s statement.</param>
  /// <param name="set">The decisions, or null for a write that carries none.</param>
  public static void Bind(DbCommand command, CollectiveRowDecisionSet? set) {
    ArgumentNullException.ThrowIfNull(command);
    if (set is null) {
      return;
    }
    var reached = set.Decisions.Where(static d => d.Reached).ToList();
    command.Parameters.Add(new NpgsqlParameter(MODEL, NpgsqlDbType.Text) { Value = set.ModelName });
    command.Parameters.Add(new NpgsqlParameter("wd_perspective", NpgsqlDbType.Text) { Value = set.PerspectiveName });
    command.Parameters.Add(new NpgsqlParameter("wd_start", NpgsqlDbType.Uuid) { Value = (object?)set.StartEventId ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("wd_unreached", NpgsqlDbType.Array | NpgsqlDbType.Bigint) {
      Value = set.Decisions.Where(static d => !d.Reached).Select(static d => d.ApplyId).ToArray(),
    });
    command.Parameters.Add(new NpgsqlParameter("wd_reached", NpgsqlDbType.Array | NpgsqlDbType.Bigint) {
      Value = reached.ConvertAll(static d => d.ApplyId).ToArray(),
    });
    command.Parameters.Add(new NpgsqlParameter("wd_anchors", NpgsqlDbType.Array | NpgsqlDbType.Uuid) {
      Value = reached.ConvertAll(static d => d.AnchorEventId).ToArray(),
    });
    command.Parameters.Add(new NpgsqlParameter("wd_cs", NpgsqlDbType.Array | NpgsqlDbType.Bigint) {
      Value = reached.ConvertAll(static d => d.AnchorCommitSequence).ToArray(),
    });
    command.Parameters.Add(new NpgsqlParameter("wd_cu_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint) {
      Value = set.CatchUps.Select(static c => c.AbsenceId).ToArray(),
    });
    command.Parameters.Add(new NpgsqlParameter("wd_cu_through", NpgsqlDbType.Array | NpgsqlDbType.Bigint) {
      Value = set.CatchUps.Select(static c => c.ThroughApplyId).ToArray(),
    });
    command.Parameters.Add(new NpgsqlParameter("wd_cu_done", NpgsqlDbType.Array | NpgsqlDbType.Boolean) {
      Value = set.CatchUps.Select(static c => c.Done).ToArray(),
    });
  }
}
