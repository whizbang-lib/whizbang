-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 901_AStragglerIsJudgedFromTheCursorsOriginMarks.sql
-- Date: 2026-12-04
-- Description: The perspective cursor keeps per-origin high-water marks of the events its perspective applied, and the
--              receive chain judges a straggler from them instead of walking the stream (#2788).
--
--              898 judged a late event without an origin position against every applied event of its origin, walking
--              the stream's events at or below the cursor: linear in the stream's length for an event that arrives in
--              order (4,736 shared buffers at 100,000 applied events, against 853's 4). The cursor now keeps, per
--              origin, four marks of what its perspective applied: the highest origin position, the highest id, the
--              highest id among the events without a position, and the highest id among those with one. With them the
--              straggler test is the replay's own rule (#2379), read from the cursor row the chain already joins:
--                a positioned newcomer is a straggler when an applied position is after its own, or when an applied
--                unpositioned event's id sorts above both its own and every applied positioned id (the replay then places
--                that event after it); an unpositioned one, when any applied id of its origin sorts above its own.
--
--                wh_perspective_cursors  mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id
--                                 (the stream's first origin), mark_other_origins (jsonb: any other origin, keyed by its
--                                 id, {p, i, u, q}), marks_complete; none indexed
--                wh_max_uuid      an aggregate: the greatest uuid (Postgres has no max(uuid)); uuid order is byte order,
--                                 the order of the canonical text, so no value is cast to text
--                _wh_origin_marks_of     the marks of a run's events (a rewind's: of the perspective's events it replayed)
--                _wh_merged_origin_marks  marks merged into the ones a cursor holds
--                complete_perspective_cursor_work, update_perspective_cursors  copied whole (899) writing the marks in the
--                                 statement that already writes the cursor: merged on a live completion, recomputed and
--                                 complete on a rewind's (it names a replay frontier); a cursor a pair's first run makes
--                                 has complete marks
--                _emit_event_store_chain_for_inbox  copied whole (898): complete marks decide from the cursor row; a
--                                 cursor whose marks are not complete (made by another writer, or before this migration)
--                                 keeps 898's walk until its next rewind recomputes them
--
--              Rolling deploys: an older instance's completions run these functions too (the database holds one
--              definition), so the marks are written whatever instance completes. No signature changes.
--
--              Cost: the chain reads no event-store row for a cursor with complete marks; the completion aggregates the
--              events it already names by key, and a rewind's completion reads the perspective's events of the stream
--              once (the rewind read them all already). No statement and no write is added.
--
--              Number 901: above 899 (#2788's cursor generation) and the 900 an open pull request takes.
--
-- Reversal: reversible (the down file restores 899's completion functions and 898's chain, then drops the helpers, the
--           aggregate and the columns; the marks are derived state)
-- Dependencies: 899 (complete_perspective_cursor_work, update_perspective_cursors), 898 (_emit_event_store_chain_for_inbox)
-- Objects: wh_perspective_cursors, _wh_greater_uuid, wh_max_uuid, _wh_origin_marks_of, _wh_merged_origin_marks,
--          complete_perspective_cursor_work, update_perspective_cursors, _emit_event_store_chain_for_inbox
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_perspective_cursors
  ADD COLUMN IF NOT EXISTS mark_origin UUID,
  ADD COLUMN IF NOT EXISTS mark_position BIGINT,
  ADD COLUMN IF NOT EXISTS mark_id UUID,
  ADD COLUMN IF NOT EXISTS mark_unpositioned_id UUID,
  ADD COLUMN IF NOT EXISTS mark_positioned_id UUID,
  ADD COLUMN IF NOT EXISTS mark_other_origins JSONB,
  ADD COLUMN IF NOT EXISTS marks_complete BOOLEAN;

COMMENT ON COLUMN __SCHEMA__.wh_perspective_cursors.marks_complete IS
'901 (#2788): true when the origin marks hold every event the perspective applied (the cursor''s first run made it, or a '
'rewind recomputed them); otherwise the receive chain walks the stream as 898 did.';

-- <docs>fundamentals/perspectives/rewind#origin-marks</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:AFirstCompletion_RecordsEachOriginsMarks_TheFirstInColumns_AnotherInTheMap_AndThemCompleteAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_greater_uuid(p_held UUID, p_next UUID) RETURNS UUID AS $$
  SELECT GREATEST(p_held, p_next)
$$ LANGUAGE sql IMMUTABLE PARALLEL SAFE;

COMMENT ON FUNCTION __SCHEMA__._wh_greater_uuid(UUID, UUID) IS '901 (#2788): the step of wh_max_uuid.';

CREATE OR REPLACE AGGREGATE __SCHEMA__.wh_max_uuid(UUID) (
  SFUNC = __SCHEMA__._wh_greater_uuid,
  STYPE = UUID,
  COMBINEFUNC = __SCHEMA__._wh_greater_uuid,
  PARALLEL = SAFE
);

COMMENT ON AGGREGATE __SCHEMA__.wh_max_uuid(UUID) IS
'901 (#2788): the greatest uuid; Postgres has no max(uuid). uuid order is byte order, the canonical text''s order.';

-- <docs>fundamentals/perspectives/rewind#origin-marks</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:AFirstCompletion_RecordsEachOriginsMarks_TheFirstInColumns_AnotherInTheMap_AndThemCompleteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:ACursorFromAnotherWriter_StaysIncomplete_UntilARewindRecomputesItFromThePerspectivesEventsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_origin_marks_of(
  p_stream_id UUID,
  p_perspective_name TEXT,
  p_event_ids UUID[],
  p_replayed_through BIGINT
) RETURNS JSONB AS $$
DECLARE
  v_marks JSONB;
BEGIN
  -- Per origin: the highest position (p), id (i), unpositioned id (u), positioned id (q), and the first version (v), which
  -- picks the origin a cursor keeps in its columns. A live run's events by their keys; a rewind's, also every event of the
  -- perspective's types it replayed (at or below its frontier).
  IF p_replayed_through IS NULL THEN
    SELECT jsonb_object_agg(x.origin, jsonb_strip_nulls(jsonb_build_object('p', x.p, 'i', x.i, 'u', x.u, 'q', x.q, 'v', x.v)))
    INTO v_marks
    FROM (
      SELECT e.origin_service_id AS origin, max(e.origin_commit_sequence) AS p, __SCHEMA__.wh_max_uuid(e.event_id) AS i,
             __SCHEMA__.wh_max_uuid(e.event_id) FILTER (WHERE e.origin_commit_sequence IS NULL) AS u,
             __SCHEMA__.wh_max_uuid(e.event_id) FILTER (WHERE e.origin_commit_sequence IS NOT NULL) AS q,
             min(e.version) AS v
      FROM __SCHEMA__.wh_event_store e
      WHERE e.event_id = ANY(p_event_ids) AND e.stream_id = p_stream_id AND e.origin_service_id IS NOT NULL
      GROUP BY e.origin_service_id
    ) x;
  ELSE
    SELECT jsonb_object_agg(x.origin, jsonb_strip_nulls(jsonb_build_object('p', x.p, 'i', x.i, 'u', x.u, 'q', x.q, 'v', x.v)))
    INTO v_marks
    FROM (
      SELECT e.origin_service_id AS origin, max(e.origin_commit_sequence) AS p, __SCHEMA__.wh_max_uuid(e.event_id) AS i,
             __SCHEMA__.wh_max_uuid(e.event_id) FILTER (WHERE e.origin_commit_sequence IS NULL) AS u,
             __SCHEMA__.wh_max_uuid(e.event_id) FILTER (WHERE e.origin_commit_sequence IS NOT NULL) AS q,
             min(e.version) AS v
      FROM __SCHEMA__.wh_event_store e
      WHERE e.stream_id = p_stream_id AND e.origin_service_id IS NOT NULL
        AND (e.event_id = ANY(p_event_ids)
             OR (e.commit_sequence <= p_replayed_through
                 AND e.event_type IN (
                   SELECT ma.normalized_message_type FROM __SCHEMA__.wh_message_associations ma
                   WHERE ma.target_name = p_perspective_name AND ma.association_type = __CATEGORY_PERSPECTIVE__)))
      GROUP BY e.origin_service_id
    ) x;
  END IF;
  RETURN v_marks;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_origin_marks_of(UUID, TEXT, UUID[], BIGINT) IS
'901 (#2788): per origin, the highest position, id, unpositioned id and positioned id of a run''s events (a rewind''s: '
'also the perspective''s events at or below its frontier), with each origin''s first version.';

-- <docs>fundamentals/perspectives/rewind#origin-marks</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:AFirstCompletion_RecordsEachOriginsMarks_TheFirstInColumns_AnotherInTheMap_AndThemCompleteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:LaterCompletions_RaiseTheMarks_AndNeverLowerThemAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_merged_origin_marks(
  p_origin UUID,
  p_position BIGINT,
  p_id UUID,
  p_unpositioned_id UUID,
  p_positioned_id UUID,
  p_other JSONB,
  p_new JSONB
) RETURNS TABLE(origin UUID, pos BIGINT, id UUID, uid UUID, pid UUID, other JSONB) AS $$
DECLARE
  v_key TEXT;
  v_mark JSONB;
BEGIN
  origin := p_origin; pos := p_position; id := p_id; uid := p_unpositioned_id; pid := p_positioned_id; other := p_other;
  IF p_new IS NOT NULL THEN
    -- The columns keep the stream's first origin: the one whose first event has the lowest version.
    IF origin IS NULL THEN
      SELECT e.key::UUID INTO origin FROM jsonb_each(p_new) e ORDER BY (e.value ->> 'v')::BIGINT, e.key LIMIT 1;
    END IF;
    FOR v_key, v_mark IN SELECT e.key, e.value FROM jsonb_each(p_new) e LOOP
      IF v_key::UUID = origin THEN
        pos := GREATEST(pos, (v_mark ->> 'p')::BIGINT);
        id := GREATEST(id, (v_mark ->> 'i')::UUID);
        uid := GREATEST(uid, (v_mark ->> 'u')::UUID);
        pid := GREATEST(pid, (v_mark ->> 'q')::UUID);
      ELSE
        other := COALESCE(other, '{}'::JSONB) || jsonb_build_object(v_key, jsonb_strip_nulls(jsonb_build_object(
          'p', GREATEST((other -> v_key ->> 'p')::BIGINT, (v_mark ->> 'p')::BIGINT),
          'i', GREATEST((other -> v_key ->> 'i')::UUID, (v_mark ->> 'i')::UUID),
          'u', GREATEST((other -> v_key ->> 'u')::UUID, (v_mark ->> 'u')::UUID),
          'q', GREATEST((other -> v_key ->> 'q')::UUID, (v_mark ->> 'q')::UUID))));
      END IF;
    END LOOP;
  END IF;
  RETURN NEXT;
END;
$$ LANGUAGE plpgsql IMMUTABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_merged_origin_marks(UUID, BIGINT, UUID, UUID, UUID, JSONB, JSONB) IS
'901 (#2788): origin marks merged into a cursor''s (each the greater): the stream''s first origin in the columns, any '
'other in the map.';

-- ── complete_perspective_cursor_work: last word 899, copied whole, writing the origin marks (901) ──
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

  -- 899 (#2788): a run that read an older generation applied the stream before a writer asked for a rewind. Its events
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
        -- 901 (#2788): the origin marks of what this run applied, merged; a rewind's recomputed from what it replayed.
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
      -- 901 (#2788): the pair's first run made the cursor, so its marks are complete.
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
'901 (#2788): writes the origin marks of what the run applied (a rewind recomputes them, complete). 899 (#2788): with p_generation, a run that read an older cursor generation than the stored one leaves the cursor as it is (a writer asked for a rewind meanwhile) and marks only its events processed. #2366: records a perspective run on its cursor in the stream''s one order (version): never moved back, the replay frontier stored and never lowered, the rewind flag cleared only at or past its trigger or once a replay read it, and a straggler detected by version, never one a replay read. Marks only the reported events processed.';


-- ── update_perspective_cursors: last word 899, copied whole, writing the origin marks (901) ──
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
      -- 899 (#2788): the newest cursor generation the pair's runs read; null when none names one (an older instance).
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
      -- 901 (#2788): the origin marks of the events the pair's runs applied (a rewind's: of what it replayed).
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
        -- 901 (#2788): merged into the marks held; a rewind's replace them and make them complete.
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
      -- 899 (#2788): a pair whose runs read an older generation than the stored one is left as it is: a writer asked
      -- for a rewind while they applied the stream, and the flag, the trigger and the position stay for it.
      AND NOT EXISTS (
        SELECT 1 FROM pairs f
        WHERE f.stream_id = pc.stream_id AND f.perspective_name = pc.perspective_name
          AND f.generation IS NOT NULL AND f.generation <> COALESCE(pc.generation, 0))
    RETURNING pc.stream_id, pc.perspective_name
  )
  -- 901 (#2788): a cursor the pair's first run makes has complete marks.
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
'no unfinished work, so a cursor flushed before its rows still moves. 899 (#2788): a pair whose runs read an older '
'cursor generation (Generation) than the stored one is left as it is, flag and position included. 901 (#2788): writes the '
'origin marks of what the runs applied, merged; a rewind''s (ReplayedThroughCommitSequence) recomputed and complete.';


-- ── _emit_event_store_chain_for_inbox: last word 898, copied whole, with the origin marks (901) ──
SELECT __SCHEMA__.drop_all_overloads('_emit_event_store_chain_for_inbox');
-- <docs>data/event-store#packed-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PackedVectorStorageSqlTests.cs:WritePath_StoresJsonNumbersWhileTheGateIsClosed_AndPackedVectorsOnceItIsOpenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PackedVectorStorageSqlTests.cs:WirePath_TheOutboxAndInboxRowsKeepJsonNumbers_WhileTheStoredBodyIsPackedAsync</tests>
-- <docs>fundamentals/events/stream-end-of-life#the-stream-lifecycle-ledger</docs>
-- <docs>fundamentals/messaging/collective-events#only-handled-types-are-queued</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CollectiveRowGateSqlTests.cs:Inbox_OnceTheMarkerExists_AHandledTypeGetsItsRow_AndAnUnhandledTypeGetsNoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CollectiveRowGateSqlTests.cs:Inbox_WithoutAGateMarker_EveryCollectiveEventGetsItsRowAsync</tests>
-- <docs>fundamentals/events/stream-end-of-life#a-sealed-stream-refuses-appends</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamLifecycleLedgerSqlTests.cs:InboxAppend_CreatesAndAdvancesTheRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamOrderSqlTests.cs:TwoClaimsOfOneStream_TheHeadsClaimCommitsLast_VersionsFollowTheProducerOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditDigestLaneSqlTests.cs:InboxStoredAuditRecord_LeavesTheOriginsDigestLaneUntouched_WhileADomainEventFoldsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamSealingSqlTests.cs:TerminalEvent_OnTheInbox_SealsTheStream_AndLaterRowsAreRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamSealingSqlTests.cs:InboxAppend_ToASealedStream_DeadLettersTheRow_AndStoresTheRestAsync</tests>
-- <docs>fundamentals/events/archive-store#appending-to-an-archived-stream</docs>
-- <docs>fundamentals/events/superseding-events#across-services</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingEventReaperSqlTests.cs:Emit_Inbox_StampsTheKey_AndQueuesTheOlderOneAsync</tests>
-- <docs>fundamentals/events/superseding-events#superseding-groups</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingGroupSqlTests.cs:Emit_Inbox_StampsTheGroup_AndQueuesAcrossTypesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:InboxAppend_Refuse_DeadLettersTheRow_AndStoresTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:InboxAppend_AutoRestore_DeadLettersAwaitingRestore_AndQueuesTheRequestAsync</tests>
-- <docs>data/event-store#stored-metadata</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredMetadataWriteSqlTests.cs:InboxChain_DefaultForm_StoresTheSlimRow_AndStagesTheFullFormAsync</tests>
-- <docs>fundamentals/events/archive-store#new-generation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveNewGenerationSqlTests.cs:InboxAppend_StoresTheReceivedEventAtTheNextVersionAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestWritersTests.cs:InboxEmitChain_FoldsEveryLaneIntoTheOriginsBucketAsync</tests>
-- <docs>fundamentals/work-coordinator/claim-loop#the-claim-runs-only-what-can-find-work</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimFixedCostSqlTests.cs:StorePass_ARowWhoseEventIsAlreadyStored_IsStamped_WithoutRunningTheCopyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimFixedCostSqlTests.cs:StorePass_AfterAPassWithNoCandidate_AReadyRowIsStoredByTheNextClaimAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimFixedCostSqlTests.cs:StorePass_AnOrdinaryEvent_RunsNoCollectiveRoutingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimFixedCostSqlTests.cs:StorePass_ACollectiveEvent_IsStillRoutedToTheCollectiveSinkAsync</tests>
-- <docs>fundamentals/work-coordinator/claim-loop#a-held-back-stream-is-claimed-whole</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldBackStreamsClaimSqlTests.cs:Claim_ARowHeldBackBehindAPredecessorAPeerHolds_IsNotChargedAnAttemptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldBackStreamsClaimSqlTests.cs:Claim_AHeldBackRowAcquiredByAnEarlierClaim_IsNotRefundedAgainAsync</tests>
-- <docs>fundamentals/events/superseding-events#the-digest-counts-the-key</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingCountsTheKeySqlTests.cs:Emit_CopiesOfAKey_AreCountedOnce_AsTheKeysSlotAsync</tests>
-- <docs>data/event-store#row-values</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredMetadataWriteSqlTests.cs:InboxChain_DefaultForm_StoresTheSlimRow_AndStagesTheFullFormAsync</tests>
-- <docs>fundamentals/work-coordinator/claim-loop#a-row-waiting-for-its-stream-head</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AwaitingStreamHeadSqlTests.cs:Claim_ARowHeldBackBehindAnUnstoredHead_ShowsItAwaitsTheStreamHeadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AwaitingStreamHeadSqlTests.cs:Claim_AWaitingRowWhoseLeaseLapsed_IsReclaimedStillAwaitingTheHead_NotAsALeaseExpiryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AwaitingStreamHeadSqlTests.cs:Claim_OnceTheHeadIsHeld_TheWaitingRowIsStored_AndNoLongerShowsItWaitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AwaitingStreamHeadSqlTests.cs:Claim_AHeldBackRowCarryingAnEarlierLeaseExpiry_ShowsItAwaitsTheHeadInsteadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AwaitingStreamHeadSqlTests.cs:Claim_AHeldBackRowCarryingAnotherRecordedFailure_KeepsItAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <docs>fundamentals/event-store/version-ordering#receive-order</docs>
-- <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGapWaitSqlTests.cs:InOrder_ThePredecessorStoredFirst_TheEventIsStoredAtOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGapWaitSqlTests.cs:Reordered_TheEventWaits_UntilItsPredecessorArrives_ThenBothAreStoredInTheOriginsOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGapWaitSqlTests.cs:BothInOneClaim_ThePredecessorIsStoredFirst_AndNothingWaitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGapWaitSqlTests.cs:ALaterEventOfTheStream_WaitsBehindTheWaitingOne_WhateverItsOwnFlowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGapWaitSqlTests.cs:ThePredecessorNeverArrives_TheEventProceedsAtTheBound_AndTheLateOneDeclaresTheRewindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGapWaitSqlTests.cs:AnotherOriginsEventAtThatPosition_DoesNotEndTheWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGapWaitSqlTests.cs:NoPredecessorRecorded_IsTheNormalFlow_EvenWithAGapAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderedDeliveryE2ETests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveOrderVersioningSqlTests.cs:OneClaim_AnOriginsEvents_AreVersionedByTheOriginsSequence_NotByIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveOrderVersioningSqlTests.cs:AnUnpositionedEvent_TakesTheReplaysPlace_AmongItsOriginsPositionedEventsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveOrderVersioningSqlTests.cs:TwoOrigins_KeepTheirArrivalSlots_EachDealtInItsOwnOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveOrderVersioningSqlTests.cs:AnOriginsEarlierEvent_HeldElsewhere_HoldsBackTheLaterOne_WhateverTheIdsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveOrderVersioningSqlTests.cs:ALaterArrivalHeldElsewhere_DoesNotHoldBackAnEarlierArrivalOfAnotherOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReconcileRewindDeclarationSqlTests.cs:InboxEmitChain_LateEventBelowCursor_DeclaresRewindOnTheCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReconcileRewindDeclarationSqlTests.cs:InboxEmitChain_EventAboveCursor_DoesNotDeclareRewindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReconcileRewindDeclarationSqlTests.cs:InboxEmitChain_AnotherOriginsEvent_WithALowerId_DoesNotDeclareRewindAsync</tests>
-- <docs>fundamentals/perspectives/rewind#origin-marks</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:TheMarks_DeclareExactlyWhenTheReplayNeedsIt_AndAs898sWalkDoesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:WithCompleteMarks_AnUnpositionedNewcomerBelowTheHighestAppliedId_DeclaresAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:WithCompleteMarks_APositionedNewcomer_BeforeAnUnpositionedEventTheReplayPlacesLater_DeclaresAsync</tests>
-- <docs>fundamentals/perspectives/rewind#detection</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnpositionedStragglerDeclarationSqlTests.cs:UnpositionedLateEvent_WhoseIdSortsBetweenTheAppliedEvents_DeclaresTheRewindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnpositionedStragglerDeclarationSqlTests.cs:PositionedLateEvent_BeforeAnAppliedPosition_WhileTheCursorsLastEventHasNone_DeclaresTheRewindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnpositionedStragglerDeclarationSqlTests.cs:UnpositionedLateEvent_WhoseIdSortsAboveEveryAppliedEvent_DoesNotDeclareAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnpositionedStragglerDeclarationSqlTests.cs:UnpositionedLateEvent_AnotherOriginsAppliedEventWithAHigherId_DoesNotDeclareAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnpositionedStragglerDeclarationSqlTests.cs:PositionedLateEvent_AfterTheAppliedPositions_DoesNotDeclare_WhateverTheIdsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.UnpositionedLateEvent.cs:AnUnpositionedCreatingEvent_WhoseIdSortsBetweenTheAppliedUpdates_IsFoldedFirstByTheRewindItDeclaresAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.UnpositionedLateEvent.cs:AnUnpositionedCreatingEvent_WhoseIdSortsBelowTheAppliedUpdates_IsFoldedFirstByTheRewindItDeclaresAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.UnpositionedLateEvent.cs:AnUnpositionedCreatingEvent_WhoseIdSortsAboveTheAppliedUpdates_IsFoldedFirstOnceTheFillPlacesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._emit_event_store_chain_for_inbox(
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER DEFAULT 10000
) RETURNS INTEGER AS $$
DECLARE
  v_stored_event_ids UUID[];
  v_count INTEGER;
  v_local_service_id UUID;
  c_field_message_id CONSTANT TEXT := __ENVELOPE_FIELD_MESSAGE_ID__;
  c_field_hops CONSTANT TEXT := 'Hops';
  c_source_perspective CONSTANT TEXT := __CATEGORY_PERSPECTIVE__;
  -- Migration 061: collective routing sink + flag bit (EventFlags.Collective = 1 << 0).
  c_collective_sink CONSTANT TEXT := '__collective__';
  c_flag_collective CONSTANT INTEGER := 1;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  -- 260: EventFlags.Ephemeral (1 << 3) | EventFlags.Compacted (1 << 4), the events the lifecycle ledger does not count.
  c_flags_off_the_ledger CONSTANT INTEGER := 24;
  -- 228 (#1546): the rows this pass would copy, for the refusal before the copy.
  v_candidate_ids UUID[];
  v_candidate_streams UUID[];
  v_candidate_flags INTEGER[];
  v_candidate_types TEXT[];
  c_flag_terminal CONSTANT INTEGER := 64;  -- 266: EventFlags.Terminal (1 << 6)
  c_flag_superseding CONSTANT INTEGER := 128;  -- 295: EventFlags.Superseding (1 << 7)
  v_superseding_ids UUID[];                -- 295: the stored events that carry a superseding key
  v_sealed_refused UUID[];                 -- 266: the rows a sealed stream refused
  v_any_sealed BOOLEAN;                    -- 271: a candidate's stream is sealed
  v_any_archived BOOLEAN;                  -- 271: a candidate's stream is archived (and not sealed)
  v_archived_refused UUID[];               -- 271: the rows an archived stream refused
  v_write_form TEXT;                       -- 285: Full, Slim or Linked
  v_full_for TEXT[];                       -- 285: the type names and namespaces kept full
  v_trim BOOLEAN;                          -- 537: the trim gate is open (wh_settings metadata_trim_row_values)
  v_pack BOOLEAN;                          -- 720: the packing gate is open (the packed-vectors conversion is journaled)
  v_keep_all BOOLEAN;                      -- 285: debug mode or the Full form keeps every row full
  v_any_collective BOOLEAN;                -- 367: an event this pass stored carries the collective flag
  -- 551 (#1630): the failure reasons a held-back row's state is read and written with (MessageFailureReason).
  c_reason_awaiting_stream_head CONSTANT INTEGER := 30;  -- AwaitingStreamHead
  c_reason_lease_expired CONSTANT INTEGER := 6;          -- LeaseExpired, as the claim's lapsed-lease branch records it
  c_reason_unknown CONSTANT INTEGER := 99;               -- Unknown, the column's default: a row that has not failed
  -- 853 (#1627): an order-critical event waiting, for a bounded time, for its predecessor (AwaitingPredecessor), and the
  -- rows this pass held back for that reason.
  c_reason_awaiting_predecessor CONSTANT INTEGER := 32;
  v_gap_waiting UUID[];
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
BEGIN
  -- Migration 087: resolve the LOCAL service id once. store_inbox_messages (062) COALESCEs a
  -- missing envelope SourceServiceId to the local id, so a wh_inbox row attributed to SELF (or
  -- zero) is a locally-originated event (loopback), its origin_service_id must stay NULL,
  -- matching the 046 contract ("NULL for locally-originated events").
  SELECT service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config LIMIT 1;

  -- Phase H step 10 slice 2: per-stream advisory locks. Mirrors _emit_event_store_chain (lines
  -- 311-329). Without these, two concurrent claim_work calls (e.g., NOTIFY-driven wake racing
  -- a heartbeat-driven poll) can both read MAX(version)=N from wh_event_store for the same
  -- stream and both attempt INSERT at version=N+1, violating idx_event_store_stream
  -- UNIQUE(stream_id, version) (PG error 23505). Reproduced in production on a consumer's
  -- service during job creation. Lock order is hashtext(stream_id::text), sorted ASC,
  -- ensures deadlock-free nesting between any pair of transactions touching overlapping stream
  -- sets. pg_advisory_xact_lock auto-releases at commit/rollback.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || sid::text))
  FROM (
    -- 162: every column this pass reads is on wh_inbox_state, so the lock pass never touches the
    -- wide message row at all. chain_emitted_at moved here precisely so this predicate stays on one
    -- table and one partial index can cover it; see idx_inbox_state_chain_pending.
    SELECT DISTINCT ist.stream_id AS sid
    FROM __SCHEMA__.wh_inbox_state ist
    WHERE ist.instance_id = p_instance_id
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      -- 158: only rows this chain has never read (idx_inbox_state_chain_pending); every held row was
      -- read against the event store on every poll before, twice.
      AND ist.chain_emitted_at IS NULL
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
    ORDER BY ist.stream_id
  ) AS streams_to_lock;

  -- 367: no candidate, nothing to copy. The lock pass selects by the same predicate as every later read of this pass
  -- (the refusals' candidates, the copy's inbox_events), so when it locks nothing they find nothing, and only the stamp
  -- below has work: rows whose event is already stored. Each statement skipped is one not planned, and this function
  -- inherits claim_work's force_custom_plan. A row a concurrent claim commits after this read is not lost: it is still
  -- unstamped, so the next claim's guard runs this pass for it, as it would have after any pass that missed it.
  IF NOT FOUND THEN
    UPDATE __SCHEMA__.wh_inbox_state ist
    SET chain_emitted_at = p_now,
        -- 551 (#1630): a row that waited for its stream's head and is now stored no longer waits.
        -- 853 (#1627): so does a row that waited for its predecessor.
        failure_reason = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                              THEN c_reason_unknown ELSE ist.failure_reason END,
        error = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                     THEN NULL ELSE ist.error END
    WHERE ist.instance_id = p_instance_id
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      );
    RETURN 0;
  END IF;

  -- 228 (#1546): a received event that would make its stream hold both ephemeral and Sourced events is refused
  -- before the copy. Nobody awaits a claim, so every refusal here is dead-lettered: recorded in wh_dead_letters and
  -- its lease row completed in place, so the copy below no longer sees it and the claim never offers it again. The
  -- message row is not touched here: this runs inside claim_work after the stream ledger, and wh_inbox comes first
  -- in the canonical lock order. The rows are the ones the copy reads, by the same predicate, under the locks taken
  -- above.
  --
  -- 574 (#2551): the candidates are listed in RECEIVE ORDER, the order this pass versions each stream in and the order
  -- the refusals judge "first" and "after" by (their position in these arrays). Never by id: an id is time-ordered,
  -- never stream position. Receive order is the order a replay folds the stream in (ReplayEventOrder, #2257), so what
  -- is stored and what a replay folds agree:
  --   * each origin's events in the origin's order: its commit sequence (the origin position the event carries);
  --   * an origin's event that carries no position (0: a fan-out child, or a redelivery that lost it) goes before the
  --     first of its origin's positioned events, in origin order, whose id sorts after its own, and after them all when
  --     none does. This is the replay's rule for it (#2379) and the one fallback to an id: nothing positional exists;
  --   * between origins, the arrival order: each origin's events are dealt, in the origin's order, into the arrival
  --     slots that origin holds (received_at, then origin, then the origin's own order breaking a tie).
  -- A received event of this service, or one with no origin, is one origin (the empty id), as the copy files it.
  WITH cand AS (
    SELECT ist.message_id, ist.stream_id, i.flags, i.message_type, ist.received_at,
           CASE WHEN i.source_service_id IS NULL OR i.source_service_id = __EMPTY_UUID__::uuid
                     OR i.source_service_id = v_local_service_id
                THEN __EMPTY_UUID__::uuid ELSE i.source_service_id END AS origin,
           NULLIF(i.source_commit_sequence, 0) AS origin_seq
    FROM __SCHEMA__.wh_inbox_state ist
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = ist.message_id
    WHERE ist.instance_id = p_instance_id
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
  ),
  -- The origin-order key: a positioned event's own (position, id); for an unpositioned event, the (position, id) of the
  -- positioned event it goes just before (#2379), and none when it goes after them all.
  keyed AS (
    SELECT k.*,
           COALESCE(k.origin_seq, nx.origin_seq) AS origin_key,
           CASE WHEN k.origin_seq IS NOT NULL THEN k.message_id ELSE nx.message_id END AS origin_key_id
    FROM cand k
    LEFT JOIN LATERAL (
      SELECT p.origin_seq, p.message_id FROM cand p
      WHERE p.stream_id = k.stream_id AND p.origin = k.origin AND p.origin_seq IS NOT NULL
        AND p.message_id > k.message_id
      ORDER BY p.origin_seq, p.message_id
      LIMIT 1
    ) AS nx ON k.origin_seq IS NULL
  ),
  -- The event's rank in its origin's order: by the key, an unpositioned event just before the positioned one whose key it
  -- took, the id breaking what is left (the replay's tie-break).
  ranked AS (
    SELECT r.*,
           row_number() OVER (PARTITION BY r.stream_id, r.origin
                              ORDER BY r.origin_key NULLS LAST, r.origin_key_id, (r.origin_seq IS NOT NULL), r.message_id)
             AS origin_rank
    FROM keyed r
  ),
  -- The arrival slots, and each slot's rank among its origin's slots.
  slotted AS (
    SELECT s.*,
           row_number() OVER (PARTITION BY s.stream_id ORDER BY s.received_at, s.origin, s.origin_rank) AS slot
    FROM ranked s
  ),
  -- The event of origin rank n takes its origin's n-th slot. Each side is numbered over the whole batch in (stream,
  -- origin, rank) order, so the n-th event and the n-th slot of an origin share one number and the two meet on a single
  -- key: a join on (stream, origin) with the rank as a filter compared every pair of an origin's rows.
  events AS (
    SELECT e.message_id, e.stream_id, e.flags, e.message_type,
           row_number() OVER (ORDER BY e.stream_id, e.origin, e.origin_rank) AS pair
    FROM slotted e
  ),
  slots AS (
    SELECT p.slot, row_number() OVER (ORDER BY p.stream_id, p.origin, p.slot) AS pair
    FROM slotted p
  )
  SELECT array_agg(e.message_id ORDER BY e.stream_id, place.slot), array_agg(e.stream_id ORDER BY e.stream_id, place.slot),
         array_agg(e.flags ORDER BY e.stream_id, place.slot), array_agg(e.message_type ORDER BY e.stream_id, place.slot)
    INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
  FROM events e
  JOIN slots place ON place.pair = e.pair;
  -- 266 (#1733): a sealed stream refuses every append, so its rows are dead-lettered and completed in place first, as
  -- the mixed-stream refusal does, and leave the candidates.
  -- 271 (#1738): so does an archived stream, by its type's AppendToArchived policy, after the seal. One probe per stream
  -- of idx_stream_lifecycle_closed, which holds only the sealed and the archived streams, answers both, so the common
  -- case (none of either, no terminal event) costs what 266's probe cost.
  IF v_candidate_ids IS NOT NULL THEN
    SELECT COALESCE(bool_or(l.sealed_at IS NOT NULL), false),
           COALESCE(bool_or(l.sealed_at IS NULL AND l.state = 'Archived'), false)
      INTO v_any_sealed, v_any_archived
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.stream_id = ANY(v_candidate_streams)
      AND (l.sealed_at IS NOT NULL OR l.state = 'Archived');
    IF v_any_sealed OR EXISTS (
         SELECT 1 FROM unnest(v_candidate_flags) AS f(bits)
         WHERE COALESCE(f.bits, 0) & c_flag_terminal <> 0
           AND COALESCE(f.bits, 0) & c_flags_off_the_ledger = 0) THEN
      v_sealed_refused := __SCHEMA__._wh_refuse_sealed_stream_inbox_events(
        v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types, p_instance_id, p_now);
      IF cardinality(v_sealed_refused) > 0 THEN
        SELECT array_agg(k.id ORDER BY k.ord), array_agg(k.sid ORDER BY k.ord), array_agg(k.bits ORDER BY k.ord),
               array_agg(k.type_name ORDER BY k.ord)
          INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
        FROM unnest(v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types)
               WITH ORDINALITY AS k(id, sid, bits, type_name, ord)
        WHERE k.id <> ALL(v_sealed_refused);
      END IF;
    END IF;
    IF v_any_archived AND v_candidate_ids IS NOT NULL THEN
      v_archived_refused := __SCHEMA__._wh_refuse_archived_stream_inbox_events(
        v_candidate_ids, v_candidate_streams, p_instance_id, p_now);
      IF cardinality(v_archived_refused) > 0 THEN
        SELECT array_agg(k.id ORDER BY k.ord), array_agg(k.sid ORDER BY k.ord), array_agg(k.bits ORDER BY k.ord),
               array_agg(k.type_name ORDER BY k.ord)
          INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
        FROM unnest(v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types)
               WITH ORDINALITY AS k(id, sid, bits, type_name, ord)
        WHERE k.id <> ALL(v_archived_refused);
      END IF;
      -- 296 (#1734): the archived streams the refusal left alone start their new generation.
      IF v_candidate_ids IS NOT NULL THEN
        PERFORM __SCHEMA__._wh_start_new_generations(v_candidate_streams);
      END IF;
    END IF;
  END IF;
  IF v_candidate_ids IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_refuse_mixed_stream_inbox_events(
      v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types, p_instance_id, p_now);
  END IF;

  -- 285 (#1725): the stored-metadata settings, read once for the whole batch.
  SELECT s.write_form, s.full_for, s.keep_all INTO v_write_form, v_full_for, v_keep_all
  FROM __SCHEMA__._wh_metadata_write_settings() s;
  -- 537 (#2323): the trim gate, read once for the whole batch, beside the settings.
  v_trim := __SCHEMA__._wh_metadata_trim_on();
  -- 720 (#2625): the packing gate, read once for the whole batch, beside the trim gate.
  v_pack := __SCHEMA__._wh_vector_packing_on();

  -- Auto-create event_store rows for inbox rows owned by this instance that:
  --   - are events (is_event = true)
  --   - have a stream_id
  --   - aren't yet in wh_event_store (idempotent, ON CONFLICT swallows duplicates)
  -- Bounded by lease ownership so we don't scan the whole inbox every tick.
  -- 574 (#2551): versions follow the candidates' receive order (their position in v_candidate_ids), never the id.
  -- Migration 061: i.flags carried into wh_event_store.flags (was dropped here previously).
  WITH inbox_events AS (
    SELECT
      i.message_id,
      ist.stream_id,
      i.message_type,
      i.event_data,
      i.metadata,
      i.scope,
      i.flags,
      i.source_service_id,
      i.source_commit_sequence,
      -- 853 (#1627): what an order-critical event waits for (852); NULL for every other row.
      i.source_predecessor_sequence,
      i.predecessor_wait_ms,
      ist.received_at,
      -- 574 (#2551): the event's place in receive order, and its receive-order key (arrival, origin, origin position;
      -- an unpositioned event sorts after its origin's positioned events of the same arrival, then by id, the one
      -- fallback where nothing positional exists), which the hold-back below compares with a row this pass does not hold.
      cand.position AS receive_position,
      CASE WHEN i.source_service_id IS NULL OR i.source_service_id = __EMPTY_UUID__::uuid
                OR i.source_service_id = v_local_service_id
           THEN __EMPTY_UUID__::uuid ELSE i.source_service_id END AS receive_origin,
      COALESCE(NULLIF(i.source_commit_sequence, 0), 9223372036854775807) AS receive_seq
    -- 162: this pass needs the message body, so both tables. The LEASE table drives the join, so
    -- selection happens on the narrow table and the wide row is fetched only for the rows that
    -- survive it, which is the opposite of scanning the wide row to apply the same predicate.
    -- 574: a row the candidates do not list (committed by a concurrent claim after they were read) is left for the
    -- next pass, unstamped, as a row that pass would have missed.
    FROM __SCHEMA__.wh_inbox_state ist
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = ist.message_id
    JOIN unnest(v_candidate_ids) WITH ORDINALITY AS cand(message_id, position) ON cand.message_id = ist.message_id
    WHERE ist.instance_id = p_instance_id
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL  -- 158: see the lock pass above
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
  ),
  -- 230 (#1607): a received stream is stored in its receive order, however many claims carry it. A claim numbers
  -- the rows it holds after the stream's tail, so a claim that holds a stream's later events and reaches this pass
  -- first would number them ahead of the head another claim leased earlier and has not stored yet. The head is visible
  -- here as a pending event of the stream that this pass does not hold: not yet in the event store, and not leased to
  -- this instance under a live lease (a peer's lease, an expired one, none, or a lease a concurrent claim has not
  -- committed). A row of this batch waits when such an event comes before it, and so does every row after it in the
  -- batch's receive order: it is not stored and not stamped, so the next claim re-reads it, and fetch_inbox_batch does
  -- not hand it to the dispatcher before it is stored. Rows before it are stored now, so the head never waits.
  --
  -- 574 (#2551): "comes before" is the receive-order key (arrival, origin, origin position, then the id for an
  -- unpositioned event), never the id alone. The key is a strict total order, so two claims of one stream can never
  -- each wait for the other. An event of another origin that arrived after this row is never its head: between origins
  -- the arrival order stands.
  --
  -- One probe per stream, over idx_inbox_state_stream_order (stream_id, received_at, message_id), bounded by the
  -- batch: only rows received no later than the batch's newest row can hold it back. In a stream's FIFO backlog that
  -- range is the batch and the rows before it, never the rows queued behind it, and the lease test is answered from the
  -- index, so only a row this pass does not hold reads the heap (and its message row, for the origin). No index is
  -- added: wh_inbox_state's index count is a gated design property (InboxStateWriteCostScenarioTests).
  batch_streams AS (
    SELECT ie.stream_id, MAX(ie.received_at) AS newest_received_at
    FROM inbox_events ie
    GROUP BY ie.stream_id
  ),
  held_back_from AS (
    SELECT s.stream_id, h.received_at, h.origin, h.seq, h.message_id
    FROM batch_streams s
    CROSS JOIN LATERAL (
      SELECT b.received_at,
             CASE WHEN bi.source_service_id IS NULL OR bi.source_service_id = __EMPTY_UUID__::uuid
                       OR bi.source_service_id = v_local_service_id
                  THEN __EMPTY_UUID__::uuid ELSE bi.source_service_id END AS origin,
             COALESCE(NULLIF(bi.source_commit_sequence, 0), 9223372036854775807) AS seq,
             b.message_id
      FROM __SCHEMA__.wh_inbox_state b
      JOIN __SCHEMA__.wh_inbox bi ON bi.message_id = b.message_id
      WHERE b.stream_id = s.stream_id
        AND b.processed_at IS NULL
        AND b.received_at <= s.newest_received_at
        AND NOT COALESCE(b.instance_id = p_instance_id AND b.lease_expiry > p_now, false)
        AND b.is_event = true
        AND b.chain_emitted_at IS NULL
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = b.message_id
        )
      ORDER BY b.received_at, 2, 3, b.message_id
      LIMIT 1
    ) AS h
  ),
  -- 853 (#1627): an order-critical event whose predecessor (an event of its origin, at the position the producer named,
  -- of a type this service consumes) is not stored yet waits for it, until its wait runs out (received_at plus
  -- predecessor_wait_ms, against this claim's clock). The predecessor ends the wait once it is stored, or when this pass
  -- stores it ahead of the event (an earlier row of the same origin and stream at that position: the batch is ranked in
  -- origin order, so it comes first). A row of another origin at the same number is not it: positions number one
  -- origin's commits. Only a row that recorded a predecessor is tested at all, so the normal flow reads nothing new; for
  -- such a row, one probe of idx_event_store_origin_lane (origin_service_id, origin_commit_sequence). At the bound the
  -- event is stored, and when the predecessor arrives later the rewind declared below corrects the read model, so a lost,
  -- at-most-once or filtered predecessor never stalls the stream. A received event of this service (the empty origin)
  -- never waits.
  gap_waiting AS (
    SELECT ie.stream_id, ie.receive_position, ie.message_id
    FROM inbox_events ie
    WHERE ie.source_predecessor_sequence IS NOT NULL
      AND ie.predecessor_wait_ms IS NOT NULL
      AND ie.receive_origin <> __EMPTY_UUID__::uuid
      AND ie.received_at + ie.predecessor_wait_ms * INTERVAL '1 millisecond' > p_now
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store pe
        WHERE pe.origin_service_id = ie.receive_origin
          AND pe.origin_commit_sequence = ie.source_predecessor_sequence
      )
      AND NOT EXISTS (
        SELECT 1 FROM inbox_events pb
        WHERE pb.stream_id = ie.stream_id
          AND pb.receive_origin = ie.receive_origin
          AND pb.receive_seq = ie.source_predecessor_sequence
          AND pb.receive_position < ie.receive_position
      )
  ),
  -- Per stream, the first row (in receive order) that the unheld head comes before, or (853) that waits for its
  -- predecessor; it and every row after it wait.
  first_waiting AS (
    SELECT w.stream_id, MIN(w.position) AS position
    FROM (
      SELECT ie.stream_id, ie.receive_position AS position
      FROM inbox_events ie
      JOIN held_back_from h ON h.stream_id = ie.stream_id
      WHERE (h.received_at, h.origin, h.seq, h.message_id) < (ie.received_at, ie.receive_origin, ie.receive_seq, ie.message_id)
      UNION ALL
      SELECT g.stream_id, g.receive_position
      FROM gap_waiting g
    ) w
    GROUP BY w.stream_id
  ),
  storable_events AS (
    SELECT ie.*,
           ROW_NUMBER() OVER (PARTITION BY ie.stream_id ORDER BY ie.receive_position) AS row_num
    FROM inbox_events ie
    LEFT JOIN first_waiting w ON w.stream_id = ie.stream_id
    WHERE w.position IS NULL OR ie.receive_position < w.position
  ),
  -- Phase H step 10 slice 3: version computed via correlated subquery rather than a
  -- pre-materialized CTE. Inside the per-stream advisory lock the values are equivalent, but
  -- the per-row form is defensive, see _emit_event_store_chain above for the rationale.
  -- Migration 072: materialize the extracted payload + built metadata ONCE (see outbox fn above).
  computed_full AS (
    SELECT
      ie.message_id,
      ie.stream_id,
      SPLIT_PART(__SCHEMA__.normalize_event_type(ie.message_type), ',', 1) AS aggregate_type,
      __SCHEMA__.normalize_event_type(ie.message_type) AS event_type,
      -- 720 (#2625): once the packing gate is open, the stored body holds the vectors of a type with registered paths
      -- packed binary32. The wire form (ie.event_data) is unchanged. An event of a type with no paths runs nothing new.
      CASE WHEN vp.paths IS NULL THEN COALESCE(ie.event_data::jsonb -> 'p', ie.event_data::jsonb -> 'Payload', ie.event_data::jsonb -> 'payload')
           ELSE __SCHEMA__._wh_pack_vectors(COALESCE(ie.event_data::jsonb -> 'p', ie.event_data::jsonb -> 'Payload', ie.event_data::jsonb -> 'payload'), vp.paths)
      END AS body_data,
      COALESCE(ie.event_data::jsonb -> 'h', ie.event_data::jsonb -> c_field_hops, ie.event_data::jsonb -> 'hops', '[]'::jsonb) AS hops,
      jsonb_build_object(
        c_field_message_id, COALESCE(ie.event_data::jsonb -> 'id', ie.event_data::jsonb -> c_field_message_id, ie.event_data::jsonb -> 'messageId'),
        c_field_hops, COALESCE(ie.event_data::jsonb -> 'h', ie.event_data::jsonb -> c_field_hops, ie.event_data::jsonb -> 'hops', '[]'::jsonb)
      ) || CASE
        WHEN ie.metadata IS NOT NULL
             AND jsonb_typeof(ie.metadata::jsonb -> 'ett') = 'number'
        THEN jsonb_build_object('ephemeral_expires_at',
               p_now + ((ie.metadata::jsonb ->> 'ett')::int * INTERVAL '1 second'))
        ELSE '{}'::jsonb
      END AS full_meta,
      ie.scope,
      ie.row_num,
      ie.flags,
      -- 295 (#1729): a superseding event's key, from the metadata the dispatch or receive path stamped it in. Only
      -- a row carrying the flag gets one, so a stray 'sk' on another event is never read.
      CASE WHEN COALESCE(ie.flags, 0) & c_flag_superseding <> 0 THEN ie.metadata::jsonb ->> 'sk' END AS supersede_key,
      -- 352 (#2124): and the superseding group the receive path stamped beside the key, on a flagged row only.
      CASE WHEN COALESCE(ie.flags, 0) & c_flag_superseding <> 0 THEN ie.metadata::jsonb ->> 'sg' END AS supersede_group,
      -- Migration 087: normalize the received origin, self/zero means locally-originated (NULL).
      CASE
        WHEN ie.source_service_id IS NULL
             OR ie.source_service_id = __EMPTY_UUID__::uuid
             OR ie.source_service_id = v_local_service_id
        THEN NULL
        ELSE ie.source_service_id
      END AS origin_service_id,
      NULLIF(ie.source_commit_sequence, 0) AS origin_commit_sequence
    FROM storable_events ie
    -- 720 (#2625): the type's vector paths, read only while the gate is open (a one-time filter: closed, no scan).
    LEFT JOIN LATERAL (
      SELECT p.paths FROM __SCHEMA__.wh_event_vector_paths p
      WHERE v_pack AND p.event_type = __SCHEMA__.normalize_event_type(ie.message_type)
    ) vp ON true
  ),
  -- 285 (#1725): each event's route id, and the metadata its row keeps: the full form (plus the route id) under debug
  -- mode, under the Full form or for a listed type, otherwise the slim form. Pure CPU on values already in hand.
  -- Materialized, so each event's route id is computed once however many times the next step reads it.
  computed_routes AS MATERIALIZED (
    SELECT cf.*, __SCHEMA__._wh_route_id(split_part(cf.event_type, ',', 1), cf.hops) AS route_id
    FROM computed_full cf
  ),
  computed AS (
    SELECT cr.*,
      CASE
        WHEN v_keep_all OR __SCHEMA__._wh_metadata_kept_full(split_part(cr.event_type, ',', 1), v_full_for)
        THEN cr.full_meta || jsonb_build_object('rid', cr.route_id)
        -- 537 (#2323): once the trim gate is open, less what the row holds in its own columns, its event id and scope.
        WHEN v_trim THEN __SCHEMA__._wh_trim_row_values(
               __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id), cr.message_id, cr.scope::jsonb)
        ELSE __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id)
      END AS body_meta
    FROM computed_routes cr
  ),
  stored_events AS (
    INSERT INTO __SCHEMA__.wh_event_store (
      event_id, stream_id, aggregate_id, aggregate_type, event_type,
      scope, version, created_at, flags, origin_service_id, origin_commit_sequence, supersede_key, supersede_group
    )
    SELECT
      c.message_id,
      c.stream_id,
      c.stream_id,
      c.aggregate_type,
      c.event_type,
      c.scope,
      -- 296 (#1734): see _emit_event_store_chain.
      COALESCE((SELECT MAX(es.version) FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = c.stream_id),
               CASE WHEN v_any_archived THEN
                 (SELECT l.last_version FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = c.stream_id)
               END,
               0) + c.row_num,
      p_now,
      c.flags,
      -- Migration 087: stamp the origin identity the transport delivered (046 columns were never
      -- populated by the emit chain before this, consumer-side origin-keyed verification needs them).
      c.origin_service_id,
      CASE WHEN c.origin_service_id IS NULL THEN NULL ELSE c.origin_commit_sequence END,
      c.supersede_key,
      c.supersede_group
    FROM computed c
    -- Phase H step 10 slice 4: DO NOTHING with NO constraint specifier so PG handles BOTH the
    -- event_id PK conflict (idempotent re-store) AND the idx_event_store_stream (stream_id, version)
    -- UNIQUE conflict gracefully. Conflicting rows are silently skipped; the next claim_work cycle
    -- re-attempts them with a fresh MAX(version) snapshot.
    ON CONFLICT DO NOTHING
    RETURNING event_id, stream_id, version, supersede_key, flags
  ),
  -- Migration 077 (full split): offload EVERY body (see outbox fn above).
  stored_bodies AS (
    INSERT INTO __SCHEMA__.wh_event_body (event_id, event_data, metadata)
    SELECT c.message_id, c.body_data, c.body_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    -- Constraint-LESS form (event_id PK is wh_event_body's only constraint, so semantics are
    -- identical), keeps the emit-chain source free of constraint-specific ON CONFLICT forms,
    -- which the version-ordering regression lock forbids (a specific-constraint form on
    -- wh_event_store once let idx_event_store_stream conflicts bubble up as PG 23505).
    ON CONFLICT DO NOTHING
    RETURNING event_id
  ),
  -- 285 (#1725): under the Linked form, the full form is appended to the staging table for maintenance to distill into
  -- routes and traces. Append-only: the key is new for every stored event, so there is nothing to check.
  staged_metadata AS (
    INSERT INTO __SCHEMA__.wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata)
    SELECT c.message_id, p_now, c.route_id, split_part(c.event_type, ',', 1), c.full_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE v_write_form = 'Linked'
  ),
  -- Migration 087 (A1c): incrementally fold the just-stored events into wh_stream_digests.
  -- Bucket + predicates mirror ComputeStreamDigestsAsync (the full-sweep recompute) exactly:
  -- ephemeral (flags & 8) and at-most-once occurrences are excluded; XOR is self-inverse, so
  -- ON CONFLICT folds new hashes in by XOR. Joined to stored_events so an idempotent re-store
  -- (ON CONFLICT DO NOTHING above) never double-folds. Bucket conflicts across concurrent
  -- transactions are impossible here: the bucket key contains stream_id and the per-stream
  -- advisory locks serialize same-stream emits; ORDER BY is belt-and-suspenders lock ordering.
  -- The zero-uuid origin bucket = locally-originated events; a non-zero origin = events
  -- received FROM that origin (inbox flavor only).
  digest_folds AS (
    -- 336 (#2106): every lane, through the one fold helper. Referenced by the statement's final SELECT, so it
    -- always runs (a CTE that writes nothing runs only when read).
    SELECT __SCHEMA__._wh_fold_stream_digests(
      array_agg(COALESCE(c.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(COALESCE(c.scope::jsonb ->> 't', '')), array_agg(c.event_type),
      array_agg(c.stream_id),
      -- 461 (#2364): a superseding copy counts as its key's slot, once: only when the store holds no copy of its key yet,
      -- and only the first such copy of this batch. The slot is passed already: the rows this statement stores are not
      -- visible to it, so the helper could not read them back.
      array_agg(CASE WHEN c.supersede_key IS NULL THEN c.message_id
                     ELSE __SCHEMA__._wh_slot_id(c.stream_id, COALESCE(c.supersede_group, c.event_type), c.supersede_key) END),
      'fold', p_now, TRUE) AS folded
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE __DIGEST_ELIGIBLE_V2__(c)
      AND (c.supersede_key IS NULL
           OR (NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_event_store o
                 WHERE o.stream_id = c.stream_id
                   AND COALESCE(o.supersede_group, o.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND o.supersede_key = c.supersede_key)
               AND NOT EXISTS (
                 SELECT 1 FROM computed c2
                 JOIN stored_events se2 ON se2.event_id = c2.message_id
                 WHERE c2.stream_id = c.stream_id
                   AND COALESCE(c2.supersede_group, c2.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND c2.supersede_key = c.supersede_key
                   AND se2.version < se.version)))
  ),
  -- 260 (#1732): the stream lifecycle ledger. One row per stream this call stored a Sourced event on, in the same
  -- statement as the copy: one set-based upsert per batch, grouped by stream (never a write per event), in stream id
  -- order under the per-stream advisory locks taken above, so it can wait only on a batch that holds the same stream.
  -- An event that is ephemeral or a compaction origin (flags & 24) does not count, and neither does a stream-less event:
  -- an ephemeral stream is reaped by its time to live and never reaches end of life. The update touches no indexed
  -- column (last_version, approx_bytes, and a bucket that changes only when the UTC hour does), so it stays heap-only.
  -- 266 (#1733): a terminal event among them seals the stream in this statement (see _emit_event_store_chain).
  lifecycle_upsert AS (
    INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
      (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes,
       state, sealed_at, sealed_reason)
    SELECT
      se.stream_id,
      (array_agg(c.aggregate_type ORDER BY se.version))[1],
      (array_agg(c.scope::jsonb ->> 't' ORDER BY se.version))[1],
      p_now,
      date_trunc('hour', p_now, 'UTC'),
      MAX(se.version),
      SUM(COALESCE(pg_column_size(c.body_data), 0) + COALESCE(pg_column_size(c.body_meta), 0)),
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN 'Sealed' ELSE 'Active' END,
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN p_now END,
      (array_agg(__SCHEMA__._wh_terminal_seal_reason(c.aggregate_type, c.message_id) ORDER BY se.version)
         FILTER (WHERE COALESCE(c.flags, 0) & c_flag_terminal <> 0))[1]
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE COALESCE(c.flags, 0) & c_flags_off_the_ledger = 0
      AND se.stream_id <> __EMPTY_UUID__::uuid
    GROUP BY se.stream_id
    ORDER BY se.stream_id
    ON CONFLICT (stream_id) DO UPDATE SET
      last_version = GREATEST(l.last_version, EXCLUDED.last_version),
      approx_bytes = l.approx_bytes + EXCLUDED.approx_bytes,
      last_appended_bucket = GREATEST(l.last_appended_bucket, EXCLUDED.last_appended_bucket),
      state = CASE WHEN EXCLUDED.sealed_at IS NOT NULL AND l.sealed_at IS NULL AND l.state = 'Active'
                   THEN 'Sealed' ELSE l.state END,
      sealed_reason = CASE WHEN l.sealed_at IS NULL THEN EXCLUDED.sealed_reason ELSE l.sealed_reason END,
      sealed_at = COALESCE(l.sealed_at, EXCLUDED.sealed_at)
  )
  SELECT array_agg(event_id), array_agg(event_id) FILTER (WHERE supersede_key IS NOT NULL),
         -- 367: whether the collective routing below has anything to route, from the rows this statement stored.
         COALESCE(bool_or((COALESCE(flags, 0) & c_flag_collective) = c_flag_collective), false),
         -- 853 (#1627): the rows held back for their predecessor, for the state the refund below records.
         (SELECT array_agg(g.message_id) FROM gap_waiting g)
    INTO v_stored_event_ids, v_superseding_ids, v_any_collective, v_gap_waiting
  FROM stored_events CROSS JOIN digest_folds;
  v_stored_event_ids := COALESCE(v_stored_event_ids, '{}');
  v_count := cardinality(v_stored_event_ids);

  -- 295 (#1729): a stored superseding event queues the older events of its stream, type and key for the reaper. A
  -- separate statement, so it sees every event this batch stored as well as the ones before it. Skipped outright when
  -- the batch stored none, so an ordinary batch pays nothing; otherwise one probe of idx_event_store_superseding per
  -- superseding event.
  IF v_superseding_ids IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_queue_superseded_events(v_superseding_ids, p_now);
  END IF;

  -- 158: stamp the held rows the chain is finished with, so the next poll reads none of them.
  -- "Finished" is the row's event being in the event store: either this pass inserted it, or it was
  -- already there and the pass above excluded the row for exactly that reason. A row whose insert hit
  -- ON CONFLICT DO NOTHING has no event-store row, so it stays unstamped and the next poll re-attempts
  -- it with a fresh version snapshot, which is the contract that conflict clause states. The stamp runs
  -- before the nothing-was-stored return below, because that return is the steady state of a busy
  -- instance (every held event already chained) and the case the stamp exists for. The stamp and the
  -- inserts share this transaction, so a failure leaves both undone.
  -- 162: the stamp is the write this migration helps most. It used to rewrite a row carrying the
  -- whole message body across twenty-four indexes to set one timestamp, measured at about 41 blocks
  -- per row stamped with only 30 of those spent finding the rows. It now writes the narrow table,
  -- and the predicate that finds them is local to it.
  UPDATE __SCHEMA__.wh_inbox_state ist
  SET chain_emitted_at = p_now,
      -- 551 (#1630): a row that waited for its stream's head and is now stored no longer waits.
      -- 853 (#1627): so does a row that waited for its predecessor.
      failure_reason = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                            THEN c_reason_unknown ELSE ist.failure_reason END,
      error = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                   THEN NULL ELSE ist.error END
  WHERE ist.instance_id = p_instance_id
    AND ist.lease_expiry > p_now
    AND ist.processed_at IS NULL
    AND ist.is_event = true
    AND ist.stream_id IS NOT NULL
    AND ist.chain_emitted_at IS NULL
    AND EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
    );

  -- 411 (#2120): a row this claim leased (its lease is the one this claim set) that the pass above held back keeps the
  -- attempt the claim counted for it. The claim charges an attempt to every row it acquires (claim_orphaned_inbox), but
  -- a held-back row is not stored, so the re-offer never hands it to the drain (349) and the attempt bought nothing:
  -- waiting behind an earlier event its stream needs first is not failing. Only rows this claim acquired are refunded; a
  -- row held back since an earlier claim was refunded by that claim's pass.
  UPDATE __SCHEMA__.wh_inbox_state ist
  -- 551 (#1630): and shows that it waits for its stream's head (MessageFailureReason.AwaitingStreamHead), so a waiting row
  -- is told apart from a fresh one and from a failing one. The error names the stream and when the wait began; a row
  -- already waiting keeps the time it began, however many claims re-lease it. The state replaces the claim's lapsed-lease
  -- record (an unstored row was never dispatched, so a lease that ran out on it was a wait, not a dispatch cut off), and
  -- nothing else a row recorded: that failure is the better diagnostic. Once a row shows it waits, the claim's
  -- lapsed-lease branch (guarded on error IS NULL) leaves it as it is. The stamps above clear the state when the row is
  -- stored. The same statement as the refund, on the same rows: no extra read.
  SET attempts = GREATEST(ist.attempts - 1, 0),
      -- 853 (#1627): a row held back for its own predecessor shows that wait instead (AwaitingPredecessor), naming the
      -- position and when the wait ends; a row behind it shows the stream-head wait, as before. Its predecessor is read
      -- only for such a row.
      failure_reason = CASE
        WHEN ist.message_id = ANY(v_gap_waiting)
             AND (ist.error IS NULL
                  OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_stream_head, c_reason_awaiting_predecessor))
        THEN c_reason_awaiting_predecessor
        WHEN ist.error IS NULL
             OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
        THEN c_reason_awaiting_stream_head
        ELSE ist.failure_reason
      END,
      error = CASE
        WHEN ist.message_id = ANY(v_gap_waiting) AND ist.failure_reason = c_reason_awaiting_predecessor THEN ist.error
        WHEN ist.message_id = ANY(v_gap_waiting)
             AND (ist.error IS NULL OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_stream_head))
        THEN (SELECT 'Waiting for its predecessor since ' || p_now::text || ': the event of origin '
                     || i.source_service_id::text || ' at position ' || i.source_predecessor_sequence::text
                     || ', of a type this service consumes, is not yet stored, so this event is held back, unstored and'
                     || ' undispatched, until it is or until '
                     || (i.received_at + i.predecessor_wait_ms * INTERVAL '1 millisecond')::text
                     || '. The wait is not charged an attempt.'
              FROM __SCHEMA__.wh_inbox i WHERE i.message_id = ist.message_id)
        WHEN ist.failure_reason = c_reason_awaiting_stream_head THEN ist.error
        WHEN ist.error IS NULL OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_predecessor)
        THEN 'Waiting for the stream head since ' || p_now::text || ': an earlier event of stream '
             || ist.stream_id::text || ' is not yet stored and is not held by this instance, so this event is held back,'
             || ' unstored and undispatched, until it is. The wait is not charged an attempt.'
        ELSE ist.error
      END
  WHERE ist.instance_id = p_instance_id
    AND ist.lease_expiry = p_lease_expiry
    AND ist.processed_at IS NULL
    AND ist.is_event = true
    AND ist.stream_id IS NOT NULL
    AND ist.chain_emitted_at IS NULL
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
    );

  IF v_count = 0 THEN
    RETURN 0;
  END IF;

  -- Auto-create perspective_events for the newly-stored events.
  -- Phase H step 6 slice 2: populate partition_number for symmetric load balancing.
  -- Slice 26.14: route the lease through wh_active_streams (live owner wins; fall back to
  -- commit instance when no live owner). Mirror of the outbox-side change in
  -- _emit_event_store_chain.
  INSERT INTO __SCHEMA__.wh_perspective_events (
    event_work_id, stream_id, perspective_name, event_id,
    partition_number, status, attempts, created_at, instance_id, lease_expiry, priority
  )
  SELECT DISTINCT
    gen_random_uuid(),
    es.stream_id,
    ma.target_name,
    es.event_id,
    __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
    1,                  -- Stored flag
    0,
    p_now,
    -- Slice 26.14: when caller is actively leasing (p_lease_expiry IS NOT NULL),
    -- route through wh_active_streams to the stream's pinned owner. When caller passed
    -- NULL p_lease_expiry / NULL p_instance_id (strategy-flush path, "leave unleased so
    -- claim_orphaned picks it up"), preserve that contract; otherwise we'd land in
    -- instance_id-set-but-lease-NULL purgatory that claim_orphaned's filter excludes.
    -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
    -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
    CASE WHEN p_lease_expiry IS NULL THEN NULL
         WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
         ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
    CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
    COALESCE(src.priority, 150)   -- 149: the projection is scheduled with the source row's number
  FROM __SCHEMA__.wh_event_store es
  LEFT JOIN __SCHEMA__.wh_inbox src ON src.message_id = es.event_id
  INNER JOIN __SCHEMA__.wh_message_associations ma
    ON es.event_type = ma.normalized_message_type
    AND ma.association_type = c_source_perspective
  LEFT JOIN LATERAL (
    SELECT ast.assigned_instance_id
    FROM __SCHEMA__.wh_active_streams ast
    WHERE ast.stream_id = es.stream_id
      AND ast.assigned_instance_id IS NOT NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_service_instances si
        WHERE si.instance_id = ast.assigned_instance_id
      )
      -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
      AND NOT v_map
  ) owner ON TRUE
  WHERE es.event_id = ANY(v_stored_event_ids)
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
      WHERE pe_check.stream_id = es.stream_id
        AND pe_check.perspective_name = ma.target_name
        AND pe_check.event_id = es.event_id
    )
  ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;

  -- 100: reconcile self-declares the rewind. Any of THIS invocation's fresh work items that
  -- slots BELOW its cursor's last-applied event is a straggler by construction: its fresh local
  -- commit_sequence sits above the cursor and hides it from the runtime inversion detector forever.
  -- Flag the cursor RewindRequired with the earliest straggler as trigger (min-merge with any
  -- existing trigger); the worker's existing rewind routing replays the stream through the
  -- corrected order.
  -- 574 (#2551): "below the cursor" is the replay's order, never the id. A stored event is appended after everything
  -- the cursor applied, and a replay moves it only within its own origin's slots (#2257), so it is a straggler exactly
  -- when its origin had already delivered a later event the cursor applied: the origin's latest event at or below the
  -- cursor's version comes after it in the origin's order (origin sequence). 898 (#2788): when either carries none, the
  -- replay's rule for an unpositioned event (#2379), applied to every event of the origin at or below the cursor: one
  -- of them comes after it. A local event, or another origin's, keeps its place and is never one. The earliest straggler, and the earlier of it and an existing trigger, are by stream version; the worker judges
  -- the replay floor from the trigger in the replay's order (ReplayFloor).
  UPDATE __SCHEMA__.wh_perspective_cursors pc
  SET status = pc.status | 32,  -- RewindRequired flag (1 << 5)
      rewind_trigger_event_id = CASE
        WHEN pc.rewind_trigger_event_id IS NULL THEN s.straggler_event_id
        WHEN s.straggler_version < COALESCE(
               (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = pc.rewind_trigger_event_id),
               9223372036854775807)
          THEN s.straggler_event_id
        ELSE pc.rewind_trigger_event_id
      END,
      rewind_flagged_at = p_now,
      rewind_first_flagged_at = COALESCE(pc.rewind_first_flagged_at, p_now)
  FROM (
    SELECT pe.stream_id, pe.perspective_name,
           (array_agg(pe.event_id ORDER BY se.version))[1] AS straggler_event_id,
           MIN(se.version) AS straggler_version
    FROM __SCHEMA__.wh_perspective_events pe
    JOIN __SCHEMA__.wh_perspective_cursors c
      ON c.stream_id = pe.stream_id AND c.perspective_name = pe.perspective_name
    JOIN __SCHEMA__.wh_event_store se ON se.event_id = pe.event_id
    -- The cursor's position: the stream version of its last applied event (a bound on the stream, never a judgment of
    -- which copy of a superseding key is newer, which _wh_supersedes alone decides).
    -- 901 (#2788): read only for a cursor whose origin marks are not complete (898's walk); one with complete marks
    -- decides from its own row.
    LEFT JOIN LATERAL (
      SELECT ce.version AS through_version FROM __SCHEMA__.wh_event_store ce
      WHERE ce.event_id = c.last_event_id AND NOT COALESCE(c.marks_complete, FALSE)
    ) AS cursor_at ON TRUE
    LEFT JOIN LATERAL (
      -- The origin's latest event at or below the cursor's version: one backward probe of idx_event_store_stream.
      SELECT a.event_id, a.origin_commit_sequence
      FROM __SCHEMA__.wh_event_store a
      WHERE a.stream_id = se.stream_id
        AND a.origin_service_id = se.origin_service_id
        AND a.version <= cursor_at.through_version
      ORDER BY a.version DESC
      LIMIT 1
    ) AS applied ON TRUE
    -- 901 (#2788): the newcomer's origin's marks, from the cursor row: its fixed columns, or its entry in the map.
    CROSS JOIN LATERAL (
      SELECT CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_position
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'p')::BIGINT END AS pos,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'i')::UUID END AS id,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_unpositioned_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'u')::UUID END AS uid,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_positioned_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'q')::UUID END AS pid
    ) AS mk
    WHERE pe.event_id = ANY(v_stored_event_ids)
      AND pe.processed_at IS NULL
      AND c.last_event_id IS NOT NULL
      AND se.origin_service_id IS NOT NULL
      AND CASE
               -- 901 (#2788): complete marks decide by the replay's rule from the cursor row. A positioned newcomer is a
               -- straggler when an applied position is after its own, or when an applied unpositioned event's id sorts
               -- above both its own and every applied positioned id (the replay then places that event after it); an
               -- unpositioned one, when any applied id of its origin sorts above its own.
               WHEN COALESCE(c.marks_complete, FALSE) THEN
                 CASE WHEN se.origin_commit_sequence IS NOT NULL
                      THEN mk.pos > se.origin_commit_sequence OR mk.uid > GREATEST(mk.pid, se.event_id)
                      ELSE mk.id > se.event_id
                 END
               WHEN applied.event_id IS NULL THEN FALSE
               WHEN se.origin_commit_sequence IS NOT NULL AND applied.origin_commit_sequence IS NOT NULL
               THEN se.origin_commit_sequence < applied.origin_commit_sequence
               -- 898 (#2788): when either side has no position, the replay merges the unpositioned events among all of
               -- the origin's events by id (#2379), so the late event is compared with every event of its origin at or
               -- below the cursor, never with the last one alone: it is a straggler when any of them comes after it in
               -- the replay (a later position, both positioned; else a higher id). The walk stops at the first.
               ELSE EXISTS (
                 SELECT 1
                 FROM __SCHEMA__.wh_event_store o
                 WHERE o.stream_id = se.stream_id
                   AND o.origin_service_id = se.origin_service_id
                   AND o.version <= cursor_at.through_version
                   AND CASE WHEN se.origin_commit_sequence IS NOT NULL AND o.origin_commit_sequence IS NOT NULL
                            THEN o.origin_commit_sequence > se.origin_commit_sequence
                            ELSE o.event_id > se.event_id
                       END
               )
          END
    GROUP BY pe.stream_id, pe.perspective_name
  ) s
  WHERE pc.stream_id = s.stream_id AND pc.perspective_name = s.perspective_name;

  -- 367: only when an event this pass stored is collective; v_any_collective is read from the stored rows themselves.
  IF v_any_collective THEN
    -- Migration 061: collective-event routing (inbox path). See _emit_event_store_chain above.
    INSERT INTO __SCHEMA__.wh_perspective_events (
      event_work_id, stream_id, perspective_name, event_id,
      partition_number, status, attempts, created_at, instance_id, lease_expiry, priority
    )
    SELECT DISTINCT
      gen_random_uuid(),
      es.stream_id,
      c_collective_sink,
      es.event_id,
      __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
      1,                  -- Stored flag
      0,
      p_now,
      -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
      -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
      CASE WHEN p_lease_expiry IS NULL THEN NULL
           WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
           ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
      CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
      COALESCE(src.priority, 150)   -- 149: the projection is scheduled with the source row's number
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_inbox src ON src.message_id = es.event_id
    LEFT JOIN LATERAL (
      SELECT ast.assigned_instance_id
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = es.stream_id
        AND ast.assigned_instance_id IS NOT NULL
        AND EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_service_instances si
          WHERE si.instance_id = ast.assigned_instance_id
        )
        -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
        AND NOT v_map
    ) owner ON TRUE
    WHERE es.event_id = ANY(v_stored_event_ids)
      AND (es.flags & c_flag_collective) = c_flag_collective
      -- 391 (#2145): only a type a handler on this service applies, once every service registered here gates.
      AND __SCHEMA__._wh_collective_row_wanted(es.event_type)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
        WHERE pe_check.stream_id = es.stream_id
          AND pe_check.perspective_name = c_collective_sink
          AND pe_check.event_id = es.event_id
      )
    ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;
  END IF;

  -- Slice 26.4: wake the commit-order stamper. See _emit_event_store_chain above for
  -- the rationale and dedup semantics. Inbox backfill is generally a smaller fan-in
  -- than outbox-emit, but the NOTIFY is just as cheap and keeps the stamper hot path
  -- responsive whether events arrive locally or via transport.
  PERFORM __SCHEMA__._queue_doorbell('wh_committed', '');

  RETURN v_count;
END;
$$ LANGUAGE plpgsql;
