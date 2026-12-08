-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1052_AnEventAfterTheCursorInItsOriginsOrderIsAppliedWithoutARewind.sql (#2933):
-- complete_perspective_cursor_work and update_perspective_cursors go back to their 903 definitions (a pending row below
-- the cursor is judged by version alone); then the fetch with the verdict, the helper and the cursor's at_ columns go.
-- Workers on this release call a fetch that is then gone, so they are rolled back with it.
-- Objects: complete_perspective_cursor_work, update_perspective_cursors, get_stream_events_with_origin_order,
--          _wh_follows_origin_marks, wh_perspective_cursors


-- ── complete_perspective_cursor_work: last word 902, copied whole, writing the origin marks (903) ──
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
-- <docs>fundamentals/perspectives/rewind#origin-marks</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:AnInstantCompletion_RecordsTheMarksTooAsync</tests>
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
        rewind_first_flagged_at = CASE WHEN v_keep_flag THEN rewind_first_flagged_at END,
        -- 903 (#2788): the origin marks of what this run applied, merged; a rewind's recomputed from what it replayed.
        (mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins) = (
          SELECT m.origin, m.pos, m.id, m.uid, m.pid, m.other
          FROM __SCHEMA__._wh_merged_origin_marks(
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_origin END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_position END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_id END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_unpositioned_id END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_positioned_id END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_other_origins END,
            __SCHEMA__._wh_origin_marks_of(p_stream_id, p_perspective_name, v_event_ids || p_last_event_id,
                                           p_replayed_through_commit_sequence)) m),
        marks_complete = CASE WHEN p_replayed_through_commit_sequence IS NOT NULL THEN TRUE ELSE marks_complete END
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name;
  ELSE
    -- A pair with no cursor gets one at the reported event, as update_perspective_cursors creates a missing one (#2366).
    -- Before, this path only updated, so a new stream completed here never had a cursor. A reported event the store
    -- does not hold cannot be placed, so it creates none.
    SELECT e.version INTO v_position_version
    FROM __SCHEMA__.wh_event_store e WHERE e.event_id = p_last_event_id AND e.stream_id = p_stream_id;
    IF v_position_version IS NOT NULL THEN
      -- 903 (#2788): the pair's first run made the cursor, so its marks are complete.
      INSERT INTO __SCHEMA__.wh_perspective_cursors
        (stream_id, perspective_name, last_event_id, status, processed_at, error, replayed_through_commit_sequence,
         mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins, marks_complete)
      SELECT p_stream_id, p_perspective_name, p_last_event_id, p_status & ~(32::SMALLINT), NOW(), p_error_message,
             p_replayed_through_commit_sequence, m.origin, m.pos, m.id, m.uid, m.pid, m.other, TRUE
      FROM __SCHEMA__._wh_merged_origin_marks(NULL, NULL, NULL, NULL, NULL, NULL,
             __SCHEMA__._wh_origin_marks_of(p_stream_id, p_perspective_name, v_event_ids || p_last_event_id,
                                            p_replayed_through_commit_sequence)) m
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
'903 (#2788): writes the origin marks of what the run applied (a rewind recomputes them, complete). 902 (#2788): with p_generation, a run that read an older cursor generation than the stored one leaves the cursor as it is (a writer asked for a rewind meanwhile) and marks only its events processed. #2366: records a perspective run on its cursor in the stream''s one order (version): never moved back, the replay frontier stored and never lowered, the rewind flag cleared only at or past its trigger or once a replay read it, and a straggler detected by version, never one a replay read. Marks only the reported events processed.';


-- ── update_perspective_cursors: last word 902, copied whole, writing the origin marks (903) ──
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
-- <docs>fundamentals/perspectives/rewind#origin-marks</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:AFirstCompletion_RecordsEachOriginsMarks_TheFirstInColumns_AnotherInTheMap_AndThemCompleteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:LaterCompletions_RaiseTheMarks_AndNeverLowerThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:ACursorFromAnotherWriter_StaysIncomplete_UntilARewindRecomputesItFromThePerspectivesEventsAsync</tests>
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
    SELECT g.stream_id, g.perspective_name, g.is_complete, g.replayed_through, b.event_id, b.version,
      -- 903 (#2788): the origin marks of the events the pair's runs applied (a rewind's: of what it replayed).
      __SCHEMA__._wh_origin_marks_of(g.stream_id, g.perspective_name,
        ARRAY(SELECT r.event_id FROM ran r WHERE r.stream_id = g.stream_id AND r.perspective_name = g.perspective_name),
        g.replayed_through) AS new_marks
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
        replayed_through_commit_sequence = GREATEST(pc.replayed_through_commit_sequence, p.replayed_through),
        -- 903 (#2788): merged into the marks held; a rewind's replace them and make them complete.
        (mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins) = (
          SELECT m.origin, m.pos, m.id, m.uid, m.pid, m.other
          FROM __SCHEMA__._wh_merged_origin_marks(
            CASE WHEN p.replayed_through IS NULL THEN pc.mark_origin END,
            CASE WHEN p.replayed_through IS NULL THEN pc.mark_position END,
            CASE WHEN p.replayed_through IS NULL THEN pc.mark_id END,
            CASE WHEN p.replayed_through IS NULL THEN pc.mark_unpositioned_id END,
            CASE WHEN p.replayed_through IS NULL THEN pc.mark_positioned_id END,
            CASE WHEN p.replayed_through IS NULL THEN pc.mark_other_origins END,
            p.new_marks) m),
        marks_complete = CASE WHEN p.replayed_through IS NOT NULL THEN TRUE ELSE pc.marks_complete END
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
  -- 903 (#2788): a cursor the pair's first run makes has complete marks.
  INSERT INTO __SCHEMA__.wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, replayed_through_commit_sequence,
    mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins, marks_complete)
  SELECT p.stream_id, p.perspective_name, p.event_id, CASE WHEN p.is_complete THEN 2 ELSE 0 END, p.replayed_through,
    m.origin, m.pos, m.id, m.uid, m.pid, m.other, TRUE
  FROM positioned p
  CROSS JOIN LATERAL __SCHEMA__._wh_merged_origin_marks(NULL, NULL, NULL, NULL, NULL, NULL, p.new_marks) m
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
'cursor generation (Generation) than the stored one is left as it is, flag and position included. 903 (#2788): writes the '
'origin marks of what the runs applied, merged; a rewind''s (ReplayedThroughCommitSequence) recomputed and complete.';

SELECT __SCHEMA__.drop_all_overloads('get_stream_events_with_origin_order');
DROP FUNCTION IF EXISTS __SCHEMA__._wh_follows_origin_marks(UUID, BIGINT, BIGINT, UUID, UUID, BIGINT, UUID, UUID, UUID, JSONB);
-- RECLAIM: not required: the at_ columns are a few bytes per cursor row, reused as cursors are rewritten. Nothing reads
--          them once the functions above are restored.
ALTER TABLE __SCHEMA__.wh_perspective_cursors
  DROP COLUMN IF EXISTS at_event_id,
  DROP COLUMN IF EXISTS at_origin,
  DROP COLUMN IF EXISTS at_commit_sequence;
