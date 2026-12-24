-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1600_ATwinsCompositeIsAskedAgainInBoundedBatches.sql
-- Date: 2026-12-23
-- Description: The first answer at integrity level 2 from an origin records that the twinned composites' children are to
--              be asked again, and the position fill's cycle asks them in bounded batches, each its own statement,
--              resuming from a cursor the origin's row keeps (#3281).
--
--              1571 (#3264) made that first answer ask every child of a twinned composite again itself: inside the
--              answer's own transaction, one twin probe (_wh_composite_twinned) per unknown row the consumer held for the
--              origin. With thousands of them the answer ran past its command timeout and rolled back, the recorded level
--              with it, so the origin stayed at level 1 and its next answer paid the same scan and timed out too. The
--              once-only step never committed, and every answer from that origin was retried and dropped: the
--              failed-init-latches-the-gate shape, a one-time step done inside the work it gates.
--
--                wh_origin_answers_ids.twin_reask_after (new): where the origin's pass stands, the last unknown row (by
--                                   event id) a batch read; the empty id when no batch has run yet; NULL when no pass
--                                   is due or the pass ended.
--                wh_record_origin_answers_ids: 1571's, copied whole; the first answer at level 2 records the level and the
--                                   pass (twin_reask_after = the empty id) in the one primary-key write it made already,
--                                   and reads no unknown row. Its cost no longer grows with what the consumer holds.
--                wh_origin_position_twin_reask (new): one batch of one origin's pass, the lowest origin id with a pass
--                                   due that no other batch holds: reads at most p_max_rows of the origin's unknown rows
--                                   past its cursor, makes each child of a twinned composite among them due at once
--                                   (recorded_at -infinity, as 1571 did), wakes the origin's walk when it made any due,
--                                   and moves the cursor on, ending the pass when it read fewer rows than it may. Rows
--                                   and a walk an ask holds are skipped, as 1571 skipped them. The twin probe runs only
--                                   over the batch's rows, so a batch's cost is bounded by p_max_rows.
--
--              The position fill (OriginPositionFillStep) runs the batches at the start of each cycle, at most
--              MaxBatchesPerCycle of MaxRowsReadPerBatch rows, so the children it makes due are asked by the same cycle's
--              walk. A batch that fails costs that batch: the level and the answers stay recorded, and the next cycle
--              resumes from the cursor.
--
--              Cost: on the answer path, nothing added (the level write carries the cursor). Per batch: one
--              primary-key probe of the origin's row, one primary-key range read of at most p_max_rows unknown rows of
--              the origin, the twin probe per such row, and one primary-key write of the origin's row. Nothing on the
--              emit, claim, inbox, outbox or apply path.
--
--              Rolling deploys: both directions. An earlier consumer of 1571's release calls wh_record_origin_answers_ids
--              with the same arguments and gets this behavior: its answers are applied, and a consumer of this release
--              runs the batches. A consumer of this release whose database an earlier one shares runs the batches
--              alone; until one runs, the children wait their recheck interval as before 1571.
--
--              Number 1600: in the range reserved for this change (1600 to 1609).
--
-- Reversal: reversible (the down file restores 1571's wh_record_origin_answers_ids and drops the batch function and the
--           cursor column; a pass not yet ended leaves its remaining children waiting their recheck interval)
-- Dependencies: 1305/1571 (wh_origin_answers_ids, wh_record_origin_answers_ids), 1571 (integrity_level, _wh_composite_twinned),
--               561/1210 (wh_origin_position_unknown), 1211 (wh_origin_position_walk)
-- Objects: wh_origin_answers_ids.twin_reask_after, wh_record_origin_answers_ids, wh_origin_position_twin_reask
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_origin_answers_ids ADD COLUMN IF NOT EXISTS twin_reask_after UUID;

COMMENT ON COLUMN __SCHEMA__.wh_origin_answers_ids.twin_reask_after IS
'1600 (#3281): where the origin''s pass of asking the twinned composites'' children again stands (wh_origin_position_twin_reask): the last of its unknown rows, by event id, a batch read; the empty id when the origin first answered at level 2 and no batch has run; NULL when no pass is due or the pass ended.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_record_origin_answers_ids');
-- ── wh_record_origin_answers_ids: 1571's, copied whole; 1600 records the twin re-ask as due and asks nothing itself ──
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerAtTheLevelThatNamesIds_RecordsItsOriginOnce_AndOnlyThenAreItsChildrenAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownSqlTests.cs:AnOriginFirstAnsweringAsANewRelease_MakesItsChildrenAnsweredByTheEarlierOneDueAtOnce_AndWakesItsWalkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerToAnotherRequest_LeavesAPlacedChildsReaskOpen_AndTheAnswerToItSettlesItAsync</tests>
-- <docs>resilience/legacy-composite-children#the-re-ask-runs-in-bounded-batches</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.TwinReask.cs:AFirstAnswerAtTheTwinLevel_FromAnOriginWithMoreUnknownsThanATimeoutAllows_IsApplied_AndTheReaskFinishesInBoundedBatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.TwinReask.cs:TheTwinReask_ReadsAtMostItsBatchOfTheOriginsRows_FromItsCursor_AndEndsOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.TwinLevel.cs:AnOriginFirstAnsweringAtTheTwinLevel_AsksEveryChildBesideATwinAgainAtOnce_AndWakesItsWalk_OnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_origin_answers_ids(
  p_origin UUID, p_now TIMESTAMPTZ, p_answered UUID[], p_request_id UUID DEFAULT NULL, p_level INTEGER DEFAULT 1)
RETURNS VOID AS $$
BEGIN
  -- 1600 (#3281): an origin whose first answer of all is at level 2 has its twin re-ask due from the start.
  INSERT INTO __SCHEMA__.wh_origin_answers_ids (origin_service_id, recorded_at, integrity_level, twin_reask_after)
  VALUES (p_origin, p_now, GREATEST(COALESCE(p_level, 1), 1), CASE WHEN COALESCE(p_level, 1) >= 2 THEN __EMPTY_UUID__::uuid END)
  ON CONFLICT (origin_service_id) DO NOTHING;
  -- 1314 (#3076): the first answer as such a release: the children only an earlier release answered unknown are asked
  -- again at once, under the walk's batch, and the walk parked over them wakes.
  IF FOUND THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = '-infinity'
    WHERE u.origin_service_id = p_origin AND u.unable_answers > 0;
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET parked_lo = NULL, parked_hi = NULL, parked_count = NULL, next_lap_at = NULL
    WHERE w.origin_service_id = p_origin;
  ELSE
    -- 1571 (#3264): the first answer at level 2 of an origin recorded before; one primary-key probe that writes nothing
    -- once the level is recorded. 1600 (#3281): the same write records the twin re-ask as due, from the start of the
    -- origin's rows. The re-ask itself is wh_origin_position_twin_reask's, in bounded batches outside this transaction:
    -- run here, its cost grew with the unknown rows the consumer held for the origin, and an answer that ran past its
    -- command timeout rolled back with the level, so the next answer paid it again.
    UPDATE __SCHEMA__.wh_origin_answers_ids a
    SET integrity_level = p_level, twin_reask_after = __EMPTY_UUID__::uuid
    WHERE a.origin_service_id = p_origin AND a.integrity_level < 2 AND p_level >= 2;
  END IF;
  -- A placed child such an origin answered is not asked again: it named the id when it could place the child, and a
  -- child it could not place is not placed by asking again. Only one whose answer was lost is asked again. 1343 (#3087):
  -- only an answer to the request the child was asked under settles it; an answer to another question (the stream-version
  -- walk asks a placed child by the id it is held under, without the held set) leaves its re-ask open.
  UPDATE __SCHEMA__.wh_placed_child_reasks r
  SET next_ask_at = 'infinity'
  WHERE r.event_id = ANY(p_answered) AND r.origin_service_id = p_origin AND r.asked_request_id = p_request_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_origin_answers_ids(UUID, TIMESTAMPTZ, UUID[], UUID, INTEGER) IS
'1600 (#3281): the first answer at level 2 records the twin re-ask as due (twin_reask_after) and reads no unknown row; wh_origin_position_twin_reask asks the children in bounded batches. 1571 (#3264): records the highest integrity level the origin answered at (p_level, default 1). 1343 (#3087): called for an answer from an instance at the level that names composite child ids, and settles only the re-asks asked under the answered request (p_request_id). 1305 (#3010): records, once, an origin that answered a positions ask as a release that names its ids does (with stream versions), and stops asking it again about the placed children it answered. 1314 (#3076): the first time, its children only an earlier release answered unknown are due at once, and its position walk wakes.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- One batch of one origin's twin re-ask: the lowest origin id whose pass is due and that no other batch holds. Reads at
-- most p_max_rows (at least 1) of the origin's unknown rows past its cursor, by event id; makes each child of a twinned
-- composite among them, waiting on an unknown answer, due at once; wakes the origin's walk when it made any due; moves
-- the cursor to the last row it read, or ends the pass when it read fewer than it may. Returns no row when no pass is due.
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_twin_reask');
-- <docs>resilience/legacy-composite-children#the-re-ask-runs-in-bounded-batches</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.TwinReask.cs:TheTwinReask_ReadsAtMostItsBatchOfTheOriginsRows_FromItsCursor_AndEndsOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.TwinReask.cs:AFirstAnswerAtTheTwinLevel_FromAnOriginWithMoreUnknownsThanATimeoutAllows_IsApplied_AndTheReaskFinishesInBoundedBatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceOriginBeforeTwinSetAsideTests.cs:AnOriginsFirstTwinLevelAnswer_WhoseReaskRunsPastItsTimeoutInOneStatement_IsApplied_AndSealsToTheHeadAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_twin_reask(p_max_rows INTEGER)
RETURNS TABLE(origin_service_id UUID, rows_read INTEGER, made_due INTEGER, finished BOOLEAN) AS $$
DECLARE
  v_origin UUID;
  v_after UUID;
  v_max INTEGER := GREATEST(COALESCE(p_max_rows, 1), 1);
  v_ids UUID[];
  v_read INTEGER;
  v_due INTEGER;
BEGIN
  -- Another batch holding an origin's row is running that origin's pass; this one takes the next origin, never waits.
  SELECT a.origin_service_id, a.twin_reask_after INTO v_origin, v_after
  FROM __SCHEMA__.wh_origin_answers_ids a
  WHERE a.twin_reask_after IS NOT NULL
  ORDER BY a.origin_service_id
  LIMIT 1
  FOR UPDATE SKIP LOCKED;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;
  SELECT array_agg(b.event_id ORDER BY b.event_id) INTO v_ids
  FROM (
    SELECT y.event_id
    FROM __SCHEMA__.wh_origin_position_unknown y
    WHERE y.origin_service_id = v_origin AND y.event_id > v_after
    ORDER BY y.event_id
    LIMIT v_max) b;
  v_read := COALESCE(cardinality(v_ids), 0);
  -- The twin probe runs only over the batch's rows: the cheap conditions are settled in a materialized step first, so
  -- the planner cannot move the probe onto every event the origin is held for.
  WITH batch AS MATERIALIZED (
    SELECT y.event_id
    FROM __SCHEMA__.wh_origin_position_unknown y
    JOIN __SCHEMA__.wh_event_store s ON s.event_id = y.event_id
    WHERE y.event_id = ANY(COALESCE(v_ids, ARRAY[]::UUID[])) AND y.origin_service_id = v_origin
      AND y.recorded_at > '-infinity'::timestamptz
      AND s.origin_service_id = v_origin AND s.origin_commit_sequence IS NULL AND COALESCE(s.flags, 0) & 256 = 0
  ),
  twinned AS MATERIALIZED (
    SELECT b.event_id FROM batch b WHERE __SCHEMA__._wh_composite_twinned(b.event_id, v_origin)
  ),
  due AS (
    -- A row an ask holds is being asked now; waiting on it could deadlock with the ask, so it is skipped, as 1571 did.
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = '-infinity'::timestamptz
    WHERE u.event_id IN (
      SELECT k.event_id FROM __SCHEMA__.wh_origin_position_unknown k
      WHERE k.event_id IN (SELECT t.event_id FROM twinned t)
      FOR UPDATE OF k SKIP LOCKED)
    RETURNING 1
  )
  SELECT count(*)::int INTO v_due FROM due;
  IF v_due > 0 THEN
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET parked_lo = NULL, parked_hi = NULL, parked_count = NULL, next_lap_at = NULL,
        after_created_at = NULL, after_event_id = NULL
    WHERE w.origin_service_id IN (
      SELECT k.origin_service_id FROM __SCHEMA__.wh_origin_position_walk k
      WHERE k.origin_service_id = v_origin
      FOR UPDATE SKIP LOCKED);
  END IF;
  UPDATE __SCHEMA__.wh_origin_answers_ids a
  SET twin_reask_after = CASE WHEN v_read < v_max THEN NULL ELSE v_ids[v_read] END
  WHERE a.origin_service_id = v_origin;
  RETURN QUERY SELECT v_origin, v_read, v_due, v_read < v_max;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_twin_reask(INTEGER) IS
'1600 (#3281): one batch of one origin''s pass of asking the twinned composites'' children again, which the origin''s first answer at integrity level 2 makes due: reads at most p_max_rows of the origin''s unknown rows past its cursor (wh_origin_answers_ids.twin_reask_after), makes each child of a twinned composite (_wh_composite_twinned) among them due at once, wakes the origin''s walk when it made any due, and moves the cursor on, ending the pass when it read fewer rows than it may. Rows, a walk and an origin another statement holds are skipped. Returns no row when no pass is due. Run by the position fill''s cycle, so the answer that made it due does not pay for it.';
