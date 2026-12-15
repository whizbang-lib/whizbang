-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1364_AnAbsenceKeepsTheCollectivesItsReturnNeeds.sql
-- Date: 2026-12-15
-- Description: The two absence extension points 1360 left empty are filled with the absences 1353 records (#3028 addendum
--              A.7 with D4 and D8).
--
--                _wh_collective_apply_awaits_return   (last word 1360) whether an absence of the apply's model may still
--                                 need the apply at its record's return: an apply that defers the absence's state (its
--                                 recorded coverage), in the record's tenant or of none, stamped, and either an absence
--                                 still open whose left_mark the collective committed after or whose unfinished list names
--                                 it, or one returned and still catching up (caught_up_at unset) whose caught_up_through
--                                 is below the apply, with the collective committed at or before its return. These are
--                                 the applies the catch-up at the return reads (CollectiveStamps.PendingSql), so the gate
--                                 and the apply-record sweep keep exactly what a return can still need. Each branch is an
--                                 index probe
--                _wh_prune_collective_absences_of_stream   (last word 1360) the stamp prune's batch deletes, within the
--                                 budget its stamps left, the absences of a stream whose history below its floor is gone
--                                 that are closed and caught up and whose return the floor has passed
--                                 (wh_collective_absence_prunable, with the floor as a commit position: the lowest
--                                 snapshot_commit_sequence of the snapshots a replay can still start from)
--                wh_collective_absences.returned_at   (new column) when the record came back: a collective archived
--                                 before then committed before the return, whatever its commit sequence (D12)
--                ix_collective_absences_open_left   (new) the open absences of a model by left_mark
--                ix_collective_absences_open_unfinished   (new, GIN) the open absences by the collectives in flight when
--                                 they left
--                ix_collective_absences_settled   (new) the caught-up absences by record, for the prune
--
--              Cost: three partial indexes on wh_collective_absences, written when a record leaves, returns or finishes
--              catching up (never on the apply's batch); the gate and the sweep probe them per apply.
--
-- Reversal: reversible (the down file puts both functions back to 1360's extension points and drops the indexes and
--           returned_at).
-- Dependencies: 1353 (wh_collective_absences, wh_collective_absence_prunable), 1360 (the extension points,
--               _wh_collective_stamp_floor), 1352 (wh_collective_apply_progress.coverage, tenant, stamped)
-- Objects: wh_collective_absences.returned_at, _wh_collective_apply_awaits_return (last word 1360),
--          _wh_prune_collective_absences_of_stream (last word 1360),
--          ix_collective_absences_open_left, ix_collective_absences_open_unfinished, ix_collective_absences_settled
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- When the record came back (#3028 A.7, D12): a collective whose stream an archive took out of the hot store before then
-- committed before the return, though its commit sequence may sit above the hot store's highest at the return
-- (returned_mark), which the archive lowered. Set by the returns from 1390; null reads returned_mark alone.
ALTER TABLE __SCHEMA__.wh_collective_absences ADD COLUMN IF NOT EXISTS returned_at TIMESTAMPTZ;

CREATE INDEX IF NOT EXISTS ix_collective_absences_open_left
  ON __SCHEMA__.wh_collective_absences (model_name, left_mark) WHERE returned_mark IS NULL;
CREATE INDEX IF NOT EXISTS ix_collective_absences_open_unfinished
  ON __SCHEMA__.wh_collective_absences USING GIN (unfinished) WHERE returned_mark IS NULL;
CREATE INDEX IF NOT EXISTS ix_collective_absences_settled
  ON __SCHEMA__.wh_collective_absences (row_id) WHERE caught_up_at IS NOT NULL;

-- _wh_collective_apply_awaits_return: last word 1360 (the extension point), with the absences.
SELECT __SCHEMA__.drop_all_overloads('_wh_collective_apply_awaits_return');

-- Whether an absence of the apply's model may still need the apply at its record's return (#3028 addendum A.7, D8): the
-- catch-up at the return decides each stamped apply that defers the absence's state (soft deleted: coverage bits 0-1;
-- archived or dropped: 2-3; evicted: 4-5), in the record's tenant or of none, whose collective committed after the record
-- left or was in flight then; an absence that returned keeps needing those at or before its return until its catch-up
-- has passed them. Probed by the open absences' left_mark, their unfinished list, and the few absences still catching up.
-- <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:AnAbsence_AwaitsAnApply_OnlyWhileTheRecordsReturnMayStillCatchItUpAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyRecordSweepTests.cs:ARecordWithStampsOrAnOpenAbsence_IsNotSweptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:APurge_WithLiveStampsOrOpenAbsences_IsRefusedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_apply_awaits_return(p_apply_id BIGINT, p_model_key INTEGER, p_event_id UUID)
RETURNS BOOLEAN AS $$
  WITH ap AS (
    SELECT p.tenant, COALESCE(p.coverage, 0)::INTEGER AS coverage, m.model_name,
           COALESCE((SELECT e.commit_sequence FROM __SCHEMA__.wh_event_store e WHERE e.event_id = p_event_id),
                    (SELECT ar.commit_sequence FROM __SCHEMA__.wh_event_archive ar WHERE ar.event_id = p_event_id)) AS cs,
           (SELECT ar.archived_at FROM __SCHEMA__.wh_event_archive ar WHERE ar.event_id = p_event_id) AS archived_at
    FROM __SCHEMA__.wh_collective_apply_progress p
    JOIN __SCHEMA__.wh_collective_models m ON m.model_key = p_model_key
    WHERE p.apply_id = p_apply_id AND p.stamped
  )
  SELECT EXISTS (
    SELECT 1
    FROM ap
    CROSS JOIN LATERAL (
      SELECT a.kind, a.tenant FROM __SCHEMA__.wh_collective_absences a
      WHERE a.model_name = ap.model_name AND a.returned_mark IS NULL AND a.left_mark < ap.cs
      UNION ALL
      SELECT a.kind, a.tenant FROM __SCHEMA__.wh_collective_absences a
      WHERE a.returned_mark IS NULL AND a.unfinished @> ARRAY[p_event_id] AND a.model_name = ap.model_name
      UNION ALL
      SELECT a.kind, a.tenant FROM __SCHEMA__.wh_collective_absences a
      WHERE a.returned_mark IS NOT NULL AND a.caught_up_at IS NULL AND a.model_name = ap.model_name
        AND (a.left_mark < ap.cs OR p_event_id = ANY(a.unfinished))
        AND (ap.cs IS NULL OR ap.cs <= a.returned_mark OR ap.archived_at <= a.returned_at)
        AND (a.caught_up_through IS NULL OR a.caught_up_through < p_apply_id)
    ) a
    WHERE (ap.tenant = a.tenant OR ap.tenant IS NULL)
      AND ((ap.coverage >> (CASE a.kind WHEN 1 THEN 0 WHEN 4 THEN 4 ELSE 2 END)) & 3) = 2);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_collective_apply_awaits_return(BIGINT, INTEGER, UUID) IS
  'Issue #3028 (A.7, D8): whether an absence of the model may still need the apply at its record''s return: the applies '
  'the catch-up there decides, while the absence is open or still catching up below the apply.';

-- _wh_prune_collective_absences_of_stream: last word 1360 (the extension point), with the absences.
SELECT __SCHEMA__.drop_all_overloads('_wh_prune_collective_absences_of_stream');

-- Deletes at most p_limit absence records of p_stream_id's records that are closed and caught up and whose return the
-- record's replay floor has passed (wh_collective_absence_prunable): no replay from the floor reaches the return, so the
-- episode has nothing left to decide (#3028 addendum A.7, D4). The floor exists only once the stream's history below it
-- is gone (_wh_collective_stamp_floor); as a commit position it is the lowest snapshot_commit_sequence of the snapshots a
-- replay can still start from, and with none every caught-up absence is past it. Called by the stamp prune's batch with
-- the budget its stamps left.
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ThePrune_TakesTheClosedCaughtUpAbsencesTheFloorPassed_WithinItsBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ThePrune_AsksTheAbsencesExtensionPoint_WithTheBudgetItsStampsLeftAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_prune_collective_absences_of_stream(p_stream_id UUID, p_limit INTEGER)
RETURNS BIGINT AS $$
DECLARE
  v_floor BIGINT;
  v_rows BIGINT := 0;
BEGIN
  IF __SCHEMA__._wh_collective_stamp_floor(p_stream_id) IS NULL THEN
    RETURN 0;
  END IF;
  WITH starts AS (
    SELECT COALESCE(
             min(sn.snapshot_commit_sequence) FILTER (WHERE sn.archived_through_version IS NULL),
             min(sn.snapshot_commit_sequence) FILTER (WHERE sn.snapshot_version >= sn.archived_through_version)) AS mark
    FROM __SCHEMA__.wh_perspective_snapshots sn
    WHERE sn.stream_id = p_stream_id AND sn.snapshot_commit_sequence IS NOT NULL
    GROUP BY sn.perspective_name
  )
  SELECT COALESCE(min(s.mark), 9223372036854775807) INTO v_floor FROM starts s;
  WITH doomed AS (
    SELECT a.absence_id
    FROM __SCHEMA__.wh_collective_absences a
    WHERE a.row_id = p_stream_id AND a.caught_up_at IS NOT NULL
      AND __SCHEMA__.wh_collective_absence_prunable(a.returned_mark, a.caught_up_at, v_floor)
    ORDER BY a.absence_id
    LIMIT p_limit
  )
  DELETE FROM __SCHEMA__.wh_collective_absences a
  USING doomed d
  WHERE a.absence_id = d.absence_id;
  GET DIAGNOSTICS v_rows = ROW_COUNT;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_prune_collective_absences_of_stream(UUID, INTEGER) IS
  'Issue #3028 (A.7, D4): deletes at most p_limit of a stream''s closed, caught-up absences whose return its replay floor '
  'has passed; none while the stream keeps its history.';
