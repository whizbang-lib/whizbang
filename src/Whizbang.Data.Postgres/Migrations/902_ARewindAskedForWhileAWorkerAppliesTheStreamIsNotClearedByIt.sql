-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 902_ARewindAskedForWhileAWorkerAppliesTheStreamIsNotClearedByIt.sql
-- Date: 2026-12-04
-- Description: A perspective cursor carries a generation, raised each time a writer asks for a rewind on it (#2788).
--
--              A perspective worker keeps a stream's cursor in memory once it has read it (for 15 minutes of quiet). A
--              rewind another writer asked for afterwards (the receive chain's declaration, the origin-position fill, a
--              repair) set the flag in the table, which that worker never read again: it applied the stream live, and
--              its completion settled the flag. The rewind was lost.
--
--                wh_perspective_cursors.generation  new column, not indexed (the row stays HOT-updatable)
--                _wh_raise_cursor_generation  BEFORE UPDATE and BEFORE INSERT triggers that raise it when a rewind is
--                                 asked for (the flag set, a trigger named, a flag time stamped, the replay frontier
--                                 cleared), never when one is settled or a position advances: an ordinary completion
--                                 never invokes it, and needs no opt-out
--                get_stream_events_with_cursor_generation  the drain fetch (get_stream_events_in_stream_order,
--                                 576, whose result never changes under its name, 454) copied whole, with each row's
--                                 cursor generation joined in the same statement by the cursor's key: a worker holding an
--                                 older one reads the cursor again before it applies anything. Measured on copies of the
--                                 tables at 100 to 100,000 fetched rows: 4 more shared buffers at every size (each pair's
--                                 cursor is read once) and 3% to 11% more time (a column attached to each row); a wrapper over
--                                 the 576 function cost up to 40% more, from re-materializing and re-sorting its rows
--                complete_perspective_cursor_work, update_perspective_cursors  copied whole (455, 531) with a fence: a
--                                 completion naming the generation its run read, when the stored one has moved on,
--                                 leaves the cursor as it is (flag, trigger and position) and only retires its events
--
--              Rolling deploys: an older instance names no generation, so its completions are written as before, and it
--              still calls get_stream_events_in_stream_order; the new parameter of complete_perspective_cursor_work
--              defaults to NULL.
--
--              Cost: the triggers' WHEN is a column compare on each cursor update, firing only for a rewind asked for;
--              the fetch reads one cursor key per fetched row; the fence is a compare inside the existing statements.
--              No statement and no write is added to a hot path.
--
--              Number 902: above 901 (#2788's straggler test).
--
-- Reversal: reversible (the down file drops the triggers, their function, the fetch and the column, and restores 455's
--           and 531's functions)
-- Dependencies: 455 (complete_perspective_cursor_work), 531 (update_perspective_cursors), 576
--               (get_stream_events_in_stream_order, copied), 664 (the cursor's other trigger)
-- Objects: wh_perspective_cursors, _wh_raise_cursor_generation, get_stream_events_with_cursor_generation,
--          complete_perspective_cursor_work, update_perspective_cursors
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_perspective_cursors ADD COLUMN IF NOT EXISTS generation BIGINT DEFAULT 0;

COMMENT ON COLUMN __SCHEMA__.wh_perspective_cursors.generation IS
'902 (#2788): raised each time a writer asks for a rewind on the cursor (_wh_raise_cursor_generation); NULL reads as 0 (a '
'cursor restored from an archive''s parked record names none). A worker that '
'read an older generation reads the cursor again before applying, and its completion leaves a newer rewind in place.';

-- <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:ARewindAskedFor_RaisesTheGeneration_AndAnOrdinaryOrSettlingWriteDoesNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:ACursorInsertedFlagged_StartsAtGenerationOne_AndAnUnflaggedOneAtZeroAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:TheGenerationTrigger_WatchesEveryRewindColumnOfTheTableAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_raise_cursor_generation() RETURNS TRIGGER AS $$
BEGIN
  NEW.generation := COALESCE(CASE WHEN TG_OP = 'UPDATE' THEN OLD.generation ELSE NEW.generation END, 0) + 1;
  RETURN NEW;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_raise_cursor_generation() IS
'902 (#2788): raises a perspective cursor''s generation; its triggers fire only when a rewind is asked for.';

DROP TRIGGER IF EXISTS trg_wh_cursor_generation_on_update ON __SCHEMA__.wh_perspective_cursors;
CREATE TRIGGER trg_wh_cursor_generation_on_update
  BEFORE UPDATE ON __SCHEMA__.wh_perspective_cursors
  FOR EACH ROW
  WHEN ((NEW.status & 32) = 32 AND (OLD.status & 32) = 0
        OR (NEW.rewind_trigger_event_id IS NOT NULL AND NEW.rewind_trigger_event_id IS DISTINCT FROM OLD.rewind_trigger_event_id)
        OR (NEW.rewind_flagged_at IS NOT NULL AND NEW.rewind_flagged_at IS DISTINCT FROM OLD.rewind_flagged_at)
        OR (NEW.rewind_first_flagged_at IS NOT NULL AND NEW.rewind_first_flagged_at IS DISTINCT FROM OLD.rewind_first_flagged_at)
        OR (NEW.replayed_through_commit_sequence IS NULL AND OLD.replayed_through_commit_sequence IS NOT NULL))
  EXECUTE FUNCTION __SCHEMA__._wh_raise_cursor_generation();

DROP TRIGGER IF EXISTS trg_wh_cursor_generation_on_insert ON __SCHEMA__.wh_perspective_cursors;
CREATE TRIGGER trg_wh_cursor_generation_on_insert
  BEFORE INSERT ON __SCHEMA__.wh_perspective_cursors
  FOR EACH ROW
  WHEN ((NEW.status & 32) = 32)
  EXECUTE FUNCTION __SCHEMA__._wh_raise_cursor_generation();

SELECT __SCHEMA__.drop_all_overloads('get_stream_events_with_cursor_generation');

-- <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:TheDrainFetch_CarriesEachRowsCursorGeneration_AndNoneForAPairWithoutACursorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.get_stream_events_with_cursor_generation(
  p_instance_id UUID,
  p_stream_ids UUID[],
  p_now TIMESTAMPTZ DEFAULT NOW(),
  p_lease_seconds INTEGER DEFAULT 300
) RETURNS TABLE(
  out_stream_id UUID,
  out_event_id UUID,
  out_event_type TEXT,
  out_event_data TEXT,
  out_metadata TEXT,
  out_scope TEXT,
  out_event_work_id UUID,
  out_perspective_name VARCHAR(200),
  out_commit_sequence BIGINT,
  out_attempts INTEGER,
  out_failures INTEGER,
  out_first_in_stream BOOLEAN,
  out_version BIGINT,
  out_cursor_generation BIGINT
) AS $$
DECLARE
  v_lease_expiry TIMESTAMPTZ;
  v_stamp_grace CONSTANT INTERVAL := INTERVAL '5 seconds';
  v_stamp_cutoff TIMESTAMPTZ;
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
BEGIN
  v_lease_expiry := p_now + (p_lease_seconds || ' seconds')::INTERVAL;
  v_stamp_cutoff := p_now - v_stamp_grace;

  -- Atomic claim+fetch (slice 25) + grace-windowed unstamped gate (mig 058) + live-owner gate
  -- (mig 059). A row is claimable only if its stream is NOT owned by a DIFFERENT live instance:
  -- enforcing single-writer-per-stream so two pods never apply one stream concurrently.
  -- 536: the event and the ledger row are each one probe per work row (LATERAL ... LIMIT 1 cannot be flattened into a
  -- join, so no plan can scan either table whole against the batch).
  WITH
  -- 566 (#2555): in map mode, the partitions this instance owns, read once per call through wh_partitions_i_own (the set
  -- form of wh_i_own: the same rule over the same table) and tested by hash membership, as the rank was tested by
  -- arithmetic. A per-row probe over the window would cost one index probe per row the window reads. Empty when off.
  mine_partitions AS MATERIALIZED (
    SELECT mp.partition_number
    FROM __SCHEMA__.wh_partitions_i_own(p_instance_id) AS mp(partition_number)
    WHERE v_map
  ),
  eligible AS (
    SELECT pe.event_work_id, pe.instance_id, pe.attempts
    FROM __SCHEMA__.wh_perspective_events pe
    CROSS JOIN LATERAL (
      SELECT es.commit_sequence
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = pe.event_id
        AND es.stream_id = pe.stream_id
      LIMIT 1
    ) es
    LEFT JOIN LATERAL (
      -- mig 059: single-writer gate. Do not claim a row whose stream is owned by a different LIVE instance. 317
      -- (#2027): the owner counts while the one liveness rule calls it live. Caller-owned / unowned / dead-owner
      -- streams stay claimable.
      SELECT 1 AS held
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = pe.stream_id
        AND ast.assigned_instance_id IS NOT NULL
        AND ast.assigned_instance_id <> p_instance_id
        AND ast.assigned_instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
        -- 566: the stored owner decides nothing in map mode, so the ledger is not read.
        AND NOT v_map
      LIMIT 1
    ) owner ON TRUE
    WHERE pe.stream_id = ANY(p_stream_ids)
      AND pe.processed_at IS NULL
      AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
      -- 536: the lease test is a filter on the batch's rows, never an index condition (IS TRUE keeps it out of the
      -- lease and per-instance indexes): as a range over a lease index it read every row the instance holds, or every
      -- lapsed row, whichever the statistics guessed was the smaller.
      AND (
        pe.instance_id IS NULL
        OR pe.lease_expiry < p_now
      ) IS TRUE
      AND (es.commit_sequence IS NOT NULL OR pe.created_at <= v_stamp_cutoff)
      -- 566 (#2555): in map mode a row is fetched exactly when this instance owns its partition (the set form of
      -- wh_i_own); the live-owner gate is the legacy mode's.
      AND CASE WHEN v_map THEN (pe.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp) ELSE owner.held IS NULL END
    ORDER BY pe.event_work_id
    FOR UPDATE OF pe SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_perspective_events pe
  SET instance_id = p_instance_id,
      lease_expiry = v_lease_expiry,
      attempts = pe.attempts + 1
  -- 536: by key, the locked rows as an index condition (an UPDATE ... FROM may be planned as a pass over the queue).
  WHERE pe.event_work_id = ANY(ARRAY(SELECT e.event_work_id FROM eligible e));

  RETURN QUERY
  SELECT
    pe.stream_id,
    es.event_id,
    es.event_type::TEXT,
    eb.event_data::TEXT,
    eb.metadata::TEXT,
    es.scope::TEXT,
    pe.event_work_id,
    pe.perspective_name,
    es.commit_sequence,
    pe.attempts,
    pe.failures,
    -- 264 (#1878): the event's position decides it, never a row. A version-1 event is first unless its stream also
    -- holds a version 0 (numbered from 0, before numbering was unified); the probe runs for version-1 rows only.
    CASE
      WHEN es.version = 0 THEN TRUE
      WHEN es.version = 1 THEN NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store e0
        WHERE e0.stream_id = es.stream_id AND e0.version = 0
      )
      ELSE FALSE
    END,
    -- 576 (#2551): the event's stream position, which the drain applies the stream in.
    es.version::BIGINT,
    -- 902 (#2788): the pair's cursor generation; null when it has no cursor. The planner reads each pair's cursor once.
    CASE WHEN pc.stream_id IS NOT NULL THEN COALESCE(pc.generation, 0) END
  FROM __SCHEMA__.wh_perspective_events pe
  -- 536: the event by its key, one probe per work row.
  CROSS JOIN LATERAL (
    SELECT s.event_id, s.stream_id, s.event_type, s.scope, s.commit_sequence, s.version
    FROM __SCHEMA__.wh_event_store s
    WHERE s.event_id = pe.event_id
      AND s.stream_id = pe.stream_id
    LIMIT 1
  ) es
  -- Migration 072: COALESCE the offloaded ephemeral body back in. Sourced events have a non-NULL
  -- inline body so the join contributes nothing; ephemeral events read their body from wh_event_body.
  -- 536: by its key, one probe per work row.
  LEFT JOIN LATERAL (
    SELECT b.event_data, b.metadata
    FROM __SCHEMA__.wh_event_body b
    WHERE b.event_id = es.event_id
    LIMIT 1
  ) eb ON TRUE
  -- 536: the batch's rows by stream, the lease a filter on them (IS TRUE: as an index condition on the instance's lease
  -- it read every row the instance holds, which during a fan-out is the whole backlog).
  -- 902 (#2788): the pair's cursor, by its key.
  LEFT JOIN __SCHEMA__.wh_perspective_cursors pc
    ON pc.stream_id = pe.stream_id AND pc.perspective_name = pe.perspective_name
  WHERE (pe.instance_id = p_instance_id AND pe.lease_expiry > p_now) IS TRUE
    AND pe.processed_at IS NULL
    AND pe.stream_id = ANY(p_stream_ids)
    AND (es.commit_sequence IS NOT NULL OR pe.created_at <= v_stamp_cutoff)
  -- 575 (#2551): an unstamped event is read in stream order, its version, never by id.
  ORDER BY pe.stream_id, es.commit_sequence ASC NULLS LAST, es.version;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.get_stream_events_with_cursor_generation(UUID, UUID[], TIMESTAMPTZ, INTEGER) IS
'902 (#2788): get_stream_events_in_stream_order (576) copied whole, with each row''s cursor generation read in the same '
'statement (null when the pair has no cursor). A new name, because a function''s result never changes under its name (454).';

-- ── complete_perspective_cursor_work: last word 455, copied whole, with the generation fence (902) ──
SELECT __SCHEMA__.drop_all_overloads('complete_perspective_cursor_work');

-- Records a perspective run's completion or failure on the stream's cursor (the immediate path; the batched path is
-- update_perspective_cursors). Copied whole from 005 with #2366's delta: one order (version), never backward.
-- <docs>fundamentals/perspectives/rewind#one-order-for-a-stream</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorOneOrderSqlTests.cs:CompleteCursorWork_AnEarlierVersionThanTheCursor_LeavesTheCursorWhereItIsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorOneOrderSqlTests.cs:CompleteCursorWork_AReplayAtTheLastVersion_MovesTheCursorStoresItsFrontierAndClearsTheFlagAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorOneOrderSqlTests.cs:CompleteCursorWork_APositionBelowTheTrigger_KeepsTheFlagAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorOneOrderSqlTests.cs:CompleteCursorWork_APendingRowBelowTheCursorByVersion_IsFlagged_UnlessAReplayReadItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorOneOrderSqlTests.cs:CompleteCursorWork_AStreamWithNoCursor_GetsOneAtTheReportedEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorOneOrderSqlTests.cs:CompleteCursorWork_AnEventTheStoreDoesNotHold_CreatesNoCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorOneOrderSqlTests.cs:CompleteCursor_AStreamWithNoCursor_GetsTheSameCursorOnTheImmediateAndTheBatchedPathAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.cs:TwoServices_SupersededReap_Redelivery_AndRewind_TogetherConverge_WithNoLoopAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.cs:AStuckCursorOnTheHighestIdAtTheLowestVersion_ConvergesAfterOneRewind_AndARequeuedCopyIsNotRewoundAsync</tests>
-- <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:AnInstantCompletion_WithAStaleGeneration_LeavesTheNewerRewindAndThePosition_ACurrentOneIsWrittenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.complete_perspective_cursor_work(
  p_stream_id UUID,
  p_perspective_name TEXT,
  p_last_event_id UUID,
  p_processed_event_ids JSONB,
  p_status SMALLINT,
  p_error_message TEXT DEFAULT NULL,
  p_replayed_through_commit_sequence BIGINT DEFAULT NULL,
  p_generation BIGINT DEFAULT NULL
) RETURNS VOID AS $$
DECLARE
  v_found BOOLEAN;
  v_is_catching_up BOOLEAN;
  v_event_ids UUID[];
  v_cursor_version BIGINT;
  v_reported_version BIGINT;
  v_position_event_id UUID;
  v_position_version BIGINT;
  v_replayed_through BIGINT;
  v_trigger UUID;
  v_trigger_version BIGINT;
  v_trigger_sequence BIGINT;
  v_keep_flag BOOLEAN := FALSE;
  v_straggler_event_id UUID;
  v_straggler_version BIGINT;
  v_generation BIGINT;
BEGIN
  -- Parse JSONB array of event IDs to UUID[] for use in queries
  IF p_processed_event_ids IS NOT NULL
     AND jsonb_typeof(p_processed_event_ids) = 'array'
     AND jsonb_array_length(p_processed_event_ids) > 0 THEN
    SELECT array_agg(e::UUID) INTO v_event_ids
    FROM jsonb_array_elements_text(p_processed_event_ids) AS e;
  ELSE
    v_event_ids := '{}'::UUID[];
  END IF;

  -- The cursor as it stands, locked: CatchingUp, its position's version, its frontier and the trigger it is flagged for.
  SELECT TRUE, (c.status & 8) = 8, ce.version, c.replayed_through_commit_sequence,
         CASE WHEN (c.status & 32) = 32 THEN c.rewind_trigger_event_id END, COALESCE(c.generation, 0)
  INTO v_found, v_is_catching_up, v_cursor_version, v_replayed_through, v_trigger, v_generation
  FROM __SCHEMA__.wh_perspective_cursors c
  LEFT JOIN __SCHEMA__.wh_event_store ce ON ce.event_id = c.last_event_id
  WHERE c.stream_id = p_stream_id
    AND c.perspective_name = p_perspective_name
  FOR UPDATE OF c;

  -- 902 (#2788): a run that read an older generation applied the stream before a writer asked for a rewind. Its events
  -- are marked processed (the rewind replays them from the store), and the cursor is left as it is, flag included.
  IF v_found AND p_generation IS NOT NULL AND v_generation <> p_generation THEN
    UPDATE __SCHEMA__.wh_perspective_events pe
    SET processed_at = NOW()
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name
      AND processed_at IS NULL
      AND event_id = ANY(v_event_ids);
    RETURN;
  END IF;

  IF v_found THEN
    -- One order (#2366): the cursor moves only to an event later in the stream by version, never back. A cursor whose
    -- event the store no longer holds is behind any event it does; a reported event the store does not hold cannot be
    -- placed, so it moves only a cursor that cannot be placed either (the report is then all there is to go by).
    SELECT e.version INTO v_reported_version FROM __SCHEMA__.wh_event_store e WHERE e.event_id = p_last_event_id;
    IF (v_reported_version IS NOT NULL AND (v_cursor_version IS NULL OR v_reported_version > v_cursor_version))
       OR (v_reported_version IS NULL AND v_cursor_version IS NULL) THEN
      v_position_event_id := p_last_event_id;
      v_position_version := v_reported_version;
    ELSE
      v_position_version := v_cursor_version;
    END IF;
    v_replayed_through := GREATEST(v_replayed_through, p_replayed_through_commit_sequence);

    -- The flag stays until the cursor is at or past its trigger, or a completed replay read the trigger.
    IF v_trigger IS NOT NULL THEN
      SELECT e.version, e.commit_sequence INTO v_trigger_version, v_trigger_sequence
      FROM __SCHEMA__.wh_event_store e WHERE e.event_id = v_trigger;
      v_keep_flag := v_trigger_version IS NOT NULL
        AND (v_position_version IS NULL OR v_trigger_version > v_position_version)
        AND NOT (v_trigger_sequence IS NOT NULL AND v_trigger_sequence <= COALESCE(v_replayed_through, -1));
    END IF;

    UPDATE __SCHEMA__.wh_perspective_cursors
    SET last_event_id = COALESCE(v_position_event_id, last_event_id),
        status = p_status | CASE WHEN v_keep_flag THEN 32 ELSE 0 END,
        processed_at = NOW(),
        error = p_error_message,
        replayed_through_commit_sequence = v_replayed_through,
        rewind_trigger_event_id = CASE WHEN v_keep_flag THEN rewind_trigger_event_id END,
        rewind_flagged_at = CASE WHEN v_keep_flag THEN rewind_flagged_at END,
        rewind_first_flagged_at = CASE WHEN v_keep_flag THEN rewind_first_flagged_at END
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name;
  ELSE
    -- A pair with no cursor gets one at the reported event, as update_perspective_cursors creates a missing one (#2366).
    -- Before, this path only updated, so a new stream completed here never had a cursor. A reported event the store
    -- does not hold cannot be placed, so it creates none.
    SELECT e.version INTO v_position_version
    FROM __SCHEMA__.wh_event_store e WHERE e.event_id = p_last_event_id AND e.stream_id = p_stream_id;
    IF v_position_version IS NOT NULL THEN
      INSERT INTO __SCHEMA__.wh_perspective_cursors
        (stream_id, perspective_name, last_event_id, status, processed_at, error, replayed_through_commit_sequence)
      VALUES (p_stream_id, p_perspective_name, p_last_event_id, p_status & ~(32::SMALLINT), NOW(), p_error_message,
              p_replayed_through_commit_sequence)
      ON CONFLICT (stream_id, perspective_name) DO NOTHING;
      v_found := FOUND;
      v_is_catching_up := FALSE;
      v_replayed_through := p_replayed_through_commit_sequence;
    END IF;
  END IF;

  -- CRITICAL: Mark ONLY actually-processed perspective events
  -- Uses explicit event ID array instead of range-based marking (event_id <= cursor)
  -- to prevent concurrent late-arriving events from being incorrectly marked as processed.
  UPDATE __SCHEMA__.wh_perspective_events pe
  SET processed_at = NOW()
  WHERE stream_id = p_stream_id
    AND perspective_name = p_perspective_name
    AND processed_at IS NULL
    AND event_id = ANY(v_event_ids);

  IF NOT COALESCE(v_found, FALSE) THEN
    RETURN;
  END IF;

  -- A straggler is an unprocessed row below the cursor in the stream's order (by version), which the run never saw.
  -- A row for an event a completed replay read through is covered, never a straggler: it is a copy queued again.
  SELECT pe.event_id, e.version INTO v_straggler_event_id, v_straggler_version
  FROM __SCHEMA__.wh_perspective_events pe
  JOIN __SCHEMA__.wh_event_store e ON e.event_id = pe.event_id
  WHERE pe.stream_id = p_stream_id
    AND pe.perspective_name = p_perspective_name
    AND pe.processed_at IS NULL
    AND e.version < v_position_version
    AND NOT (e.commit_sequence IS NOT NULL AND e.commit_sequence <= COALESCE(v_replayed_through, -1))
  ORDER BY e.version, pe.event_id
  LIMIT 1;

  IF v_straggler_event_id IS NOT NULL THEN
    UPDATE __SCHEMA__.wh_perspective_cursors
    SET status = status | 32,  -- RewindRequired flag (1 << 5)
        rewind_trigger_event_id = CASE
          WHEN NOT v_keep_flag OR v_straggler_version < v_trigger_version THEN v_straggler_event_id
          ELSE rewind_trigger_event_id
        END,
        rewind_flagged_at = NOW(),
        rewind_first_flagged_at = COALESCE(rewind_first_flagged_at, NOW())
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name;
  END IF;

  -- If we were catching up and successfully completed, clear the CatchingUp flag
  IF v_is_catching_up AND (p_status & 2) = 2 THEN  -- Completed flag
    UPDATE __SCHEMA__.wh_perspective_cursors
    SET status = status & ~8  -- Clear CatchingUp flag (bitwise AND NOT)
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name;
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.complete_perspective_cursor_work(UUID, TEXT, UUID, JSONB, SMALLINT, TEXT, BIGINT, BIGINT) IS
'902 (#2788): with p_generation, a run that read an older cursor generation than the stored one leaves the cursor as it is (a writer asked for a rewind meanwhile) and marks only its events processed. #2366: records a perspective run on its cursor in the stream''s one order (version): never moved back, the replay frontier stored and never lowered, the rewind flag cleared only at or past its trigger or once a replay read it, and a straggler detected by version, never one a replay read. Marks only the reported events processed.';

-- ── update_perspective_cursors: last word 531, copied whole, with the generation fence (902) ──
SELECT __SCHEMA__.drop_all_overloads('update_perspective_cursors');

-- Copied whole from 455 with #2432's delta: a pending row of an event the completion reports its run applied
-- (LastEventId and ProcessedEventIds) is not a gap. The worker queues a cursor and the retirement of its rows on one
-- channel that the flusher cuts by size and time, so the cursor can be flushed before its rows; the gate then saw the
-- run's own event pending and held the cursor before it, and the later flush that retired the row carried no cursor.
-- <docs>fundamentals/work-coordinator/batched-flushers#perspective-cursors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorAdvanceSqlTests.cs:CompletePerspective_ProductionMode_CreatesTheMissingCursorAtTheCompletionsEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorAdvanceSqlTests.cs:CompletePerspective_ProductionMode_AdvancesAnExistingCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorAdvanceSqlTests.cs:CompletePerspective_AnEarlierEventThanTheCursor_LeavesTheCursorWhereItIsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorAdvanceSqlTests.cs:CompletePerspective_TwoCompletionsForOneStreamInABatch_TheLaterEventWinsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorAdvanceSqlTests.cs:CompletePerspective_ACompletionWithNoEvent_CreatesNoCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorAdvanceSqlTests.cs:CompletePerspective_AnEventTheStoreDoesNotHold_IsSkippedAndTheRestOfTheBatchRecordedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorOneOrderSqlTests.cs:CompletePerspective_AReplayFrontier_IsStoredOnTheCursor_AndNeverLoweredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorAdvanceSqlTests.cs:CompletePerspective_AnEarlierEventStillPending_HoldsTheCursorBeforeItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorAdvanceSqlTests.cs:CompletePerspective_TheCursorFlushedBeforeItsWork_MovesToTheReportedEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Cursors/PerspectiveCursorAdvanceSqlTests.cs:CompletePerspective_APendingEventTheRunDidNotReport_StillHoldsTheCursorBeforeItAsync</tests>
-- <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:ABatchedCompletion_WithAStaleGeneration_LeavesTheNewerRewindAndThePosition_ACurrentOneIsWrittenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:ACompletionWithoutAGeneration_IsWrittenAsBeforeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.update_perspective_cursors(
  p_completed_events JSONB,  -- [{StreamId, PerspectiveName, LastEventId, ReplayedThroughCommitSequence, ...}]
  p_debug_mode BOOLEAN DEFAULT FALSE
) RETURNS VOID AS $$
BEGIN
  -- Lock the existing cursors of every reported pair in one order, so two batches touching the same pairs queue
  -- instead of deadlocking.
  PERFORM 1
  FROM __SCHEMA__.wh_perspective_cursors pc
  JOIN (
    SELECT DISTINCT (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID AS stream_id, elem->>'PerspectiveName' AS perspective_name
    FROM jsonb_array_elements(p_completed_events) AS elem
  ) p ON p.stream_id = pc.stream_id AND p.perspective_name = pc.perspective_name
  ORDER BY pc.stream_id, pc.perspective_name
  FOR UPDATE OF pc;

  -- 531 (#2432): a pending row of an event the pair's run reports applied is no gap: the run folded it, and the row
  -- waits only for the flush that retires it.
  -- The position of each (stream, perspective) is the latest of: the event its completions report (LastEventId), and
  -- any processed rows still present (debug mode keeps them; production deletes them before this runs, which is why
  -- the reported event is needed at all). It never passes the first event still unprocessed for the pair (the gap
  -- invariant: an event behind the cursor would never be applied), and never moves the cursor back. An event the store
  -- does not hold cannot be a cursor (fk_perspective_cursors_event) and is not a candidate. Every reported pair's
  -- status becomes 2 when nothing is left unprocessed, whether or not its position moved. The highest replay frontier
  -- reported for the pair is stored (#2366).
  WITH pairs AS (
    SELECT (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID AS stream_id, elem->>'PerspectiveName' AS perspective_name,
      max((elem->>'ReplayedThroughCommitSequence')::BIGINT) AS replayed_through,
      -- 902 (#2788): the newest cursor generation the pair's runs read; null when none names one (an older instance).
      max((elem->>'Generation')::BIGINT) AS generation
    FROM jsonb_array_elements(p_completed_events) AS elem
    GROUP BY 1, 2
  ),
  reported AS (
    SELECT (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID AS stream_id, elem->>'PerspectiveName' AS perspective_name,
      (elem->>'LastEventId')::UUID AS last_event_id
    FROM jsonb_array_elements(p_completed_events) AS elem
    WHERE elem->>'LastEventId' IS NOT NULL
      AND (elem->>'LastEventId')::UUID <> __EMPTY_UUID__::UUID
  ),
  -- 531 (#2432): the events each pair's runs applied. Their rows may still be pending, waiting on a later flush.
  ran AS (
    SELECT (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID AS stream_id, elem->>'PerspectiveName' AS perspective_name,
      applied.event_id::UUID AS event_id
    FROM jsonb_array_elements(p_completed_events) AS elem
    CROSS JOIN LATERAL jsonb_array_elements_text(
      CASE WHEN jsonb_typeof(elem->'ProcessedEventIds') = 'array' THEN elem->'ProcessedEventIds' ELSE '[]'::JSONB END
    ) AS applied(event_id)
    UNION
    SELECT r.stream_id, r.perspective_name, r.last_event_id
    FROM reported r
  ),
  gate AS (
    SELECT p.stream_id, p.perspective_name, p.replayed_through,
      (SELECT min(e.version)
         FROM __SCHEMA__.wh_perspective_events pe
         JOIN __SCHEMA__.wh_event_store e ON e.event_id = pe.event_id
        WHERE pe.stream_id = p.stream_id AND pe.perspective_name = p.perspective_name
          AND pe.processed_at IS NULL
          AND NOT EXISTS (
            SELECT 1 FROM ran x
            WHERE x.stream_id = p.stream_id AND x.perspective_name = p.perspective_name AND x.event_id = pe.event_id)
      ) AS first_unprocessed_version,
      NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.stream_id = p.stream_id AND pe.perspective_name = p.perspective_name
          AND pe.processed_at IS NULL
          AND NOT EXISTS (
            SELECT 1 FROM ran x
            WHERE x.stream_id = p.stream_id AND x.perspective_name = p.perspective_name AND x.event_id = pe.event_id)
      ) AS is_complete
    FROM pairs p
  ),
  candidates AS (
    SELECT r.stream_id, r.perspective_name, e.event_id, e.version
    FROM reported r
    JOIN __SCHEMA__.wh_event_store e ON e.event_id = r.last_event_id
    UNION ALL
    SELECT pe.stream_id, pe.perspective_name, e.event_id, e.version
    FROM pairs p
    JOIN __SCHEMA__.wh_perspective_events pe
      ON pe.stream_id = p.stream_id AND pe.perspective_name = p.perspective_name AND pe.processed_at IS NOT NULL
    JOIN __SCHEMA__.wh_event_store e ON e.event_id = pe.event_id
  ),
  best AS (
    SELECT DISTINCT ON (c.stream_id, c.perspective_name) c.stream_id, c.perspective_name, c.event_id, c.version
    FROM candidates c
    JOIN gate g ON g.stream_id = c.stream_id AND g.perspective_name = c.perspective_name
    WHERE g.first_unprocessed_version IS NULL OR c.version < g.first_unprocessed_version
    ORDER BY c.stream_id, c.perspective_name, c.version DESC
  ),
  positioned AS (
    SELECT g.stream_id, g.perspective_name, g.is_complete, g.replayed_through, b.event_id, b.version
    FROM gate g
    LEFT JOIN best b ON b.stream_id = g.stream_id AND b.perspective_name = g.perspective_name
  ),
  updated AS (
    UPDATE __SCHEMA__.wh_perspective_cursors pc
    SET last_event_id = CASE
          -- Never backwards. A cursor whose event the store no longer holds is behind any event it does.
          WHEN p.event_id IS NOT NULL
               AND p.version > COALESCE(
                 (SELECT e.version FROM __SCHEMA__.wh_event_store e WHERE e.event_id = pc.last_event_id), -1)
            THEN p.event_id
          ELSE pc.last_event_id
        END,
        status = CASE WHEN p.is_complete THEN 2 ELSE pc.status END,
        replayed_through_commit_sequence = GREATEST(pc.replayed_through_commit_sequence, p.replayed_through)
    FROM positioned p
    WHERE pc.stream_id = p.stream_id AND pc.perspective_name = p.perspective_name
      -- 902 (#2788): a pair whose runs read an older generation than the stored one is left as it is: a writer asked
      -- for a rewind while they applied the stream, and the flag, the trigger and the position stay for it.
      AND NOT EXISTS (
        SELECT 1 FROM pairs f
        WHERE f.stream_id = pc.stream_id AND f.perspective_name = pc.perspective_name
          AND f.generation IS NOT NULL AND f.generation <> COALESCE(pc.generation, 0))
    RETURNING pc.stream_id, pc.perspective_name
  )
  INSERT INTO __SCHEMA__.wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, replayed_through_commit_sequence)
  SELECT p.stream_id, p.perspective_name, p.event_id, CASE WHEN p.is_complete THEN 2 ELSE 0 END, p.replayed_through
  FROM positioned p
  WHERE p.event_id IS NOT NULL
    AND NOT EXISTS (SELECT 1 FROM updated u WHERE u.stream_id = p.stream_id AND u.perspective_name = p.perspective_name)
  ORDER BY p.stream_id, p.perspective_name
  ON CONFLICT (stream_id, perspective_name) DO NOTHING;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.update_perspective_cursors(JSONB, BOOLEAN) IS
'#1363: persists each stream perspective cursor at the latest of the reported event and any processed rows still '
'present, never past the first unprocessed event and never moved back: created when missing, advanced otherwise. '
'Status is 2 for every reported pair with no unprocessed work left. #2366: stores the highest replay frontier reported. '
'531 (#2432): a pending row of an event the completion reports applied (LastEventId, ProcessedEventIds) is no gap and '
'no unfinished work, so a cursor flushed before its rows still moves. 902 (#2788): a pair whose runs read an older '
'cursor generation (Generation) than the stored one is left as it is, flag and position included.';
