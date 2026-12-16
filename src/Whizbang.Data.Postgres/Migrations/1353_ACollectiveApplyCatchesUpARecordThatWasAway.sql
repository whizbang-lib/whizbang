-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1353_ACollectiveApplyCatchesUpARecordThatWasAway.sql
-- Date: 2026-12-14
-- Description: A collective apply reaches a record that was away when it ran, at the point the record came back (#3028,
--              phase 4, addendum A.7, Option C).
--
--                wh_collective_absences   (new) a record away from the covered set, by its model's name (a
--                                 departure never registers a model key, so it never waits on a first apply): soft deleted under an apply that
--                                 defers it (kind 1), archived (2), dropped (3), evicted (4). left_mark is the
--                                 commit-order position of collective events when it left; unfinished the collectives at
--                                 or below it whose apply had not passed it (no fence: a batch and a departure racing on
--                                 the record are ordered by its row lock). returned_mark and return_event_id say where
--                                 it came back; the catch-up decides the applies that passed it while away, in apply
--                                 order, through caught_up_through, and sets caught_up_at
--                wh_perspective_cursors.catch_up_pending   (new column) a record that came back keeps its rewind flag
--                                 until its catch-up has run; a completion keeps it in the statement it already runs
--                wh_collective_absence_prunable   (new) whether a closed, caught-up absence can go with the stamps the
--                                 row's replay floor has passed (the stamp prune's predicate)
--                _wh_collective_depart, _wh_collective_return   (new) record a departure (with the collectives a
--                                 replay deferred for a deleted record), and a return with its cursor flagged (an undelete,
--                                 or a record made again where it had been away from its table); called by the record's
--                                 own write, in its statement
--                _wh_collective_flag_return   (new) flags a returned record's cursor, making one where none is left
--                _wh_collective_return_archived   (new) the return of a stream's records an archive moved out and put
--                                 back, with their cursors flagged (a parked one where it is parked)
--                _wh_start_new_generations   (redefined whole, 299's) records that return once the rows are back
--                _wh_evict_perspective_row_companions   (redefined whole, 854's) records the departure of each
--                                 evicted record
--                complete_perspective_cursor_work   (redefined, 1352's) and update_perspective_cursors (1052's) keep the
--                                 flag of a record whose catch-up is pending
--                _wh_collective_depart_archived   (new) the departure of each collective-covered record of a stream
--                                 archived whole whose table drops or archives it (a Keep record never leaves)
--                wh_archive_stream   (redefined whole, 929's) records those departures before the rows are disposed
--                wh_delete_stream_archive   (redefined, 299's) closes the open absences of the stream's archived
--                                 records: with the archive gone they can never return from it
--
-- Reversal: reversible (the down file drops the absences, the column and the functions, and restores the two cursor
--           functions as 1052 and 1352 left them, the two archive functions as 929 and 299 left them, the new
--           generation's as 299 left it and the eviction companions' as 854 left it)
-- Dependencies: 1052 (update_perspective_cursors), 1352 (complete_perspective_cursor_work, the stamps), 929
--               (wh_archive_stream), 299 (wh_delete_stream_archive, _wh_start_new_generations, the archived-rows
--               policy), 854 (_wh_evict_perspective_row_companions)
-- Objects: wh_collective_absences, wh_perspective_cursors.catch_up_pending, _wh_collective_depart, _wh_collective_return,
--          _wh_collective_flag_return, _wh_collective_return_archived, _wh_collective_depart_archived,
--          wh_collective_absence_prunable, complete_perspective_cursor_work, update_perspective_cursors,
--          wh_archive_stream, wh_delete_stream_archive, _wh_start_new_generations, _wh_evict_perspective_row_companions
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).


-- =============================================================================================================
-- Phase 4, part 1 (#3028 addendum A.7, Option C): absences. A record that leaves the covered set (soft deleted under a
-- deferring apply, archived, dropped, evicted) records the commit-order position P of collective events when it left
-- and the collectives at or below P whose apply had not passed it then (Option C: no fence; a batch and a departure
-- racing on the record are ordered by its row lock). When it returns, the return point is recorded and the record's
-- cursor is flagged with a catch-up that its completion keeps; the replay that passes the return point decides each
-- pending apply there, at most CollectiveDefaults.MaxCatchUpAppliesPerRewind at a time.
-- =============================================================================================================

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_collective_absences (
  absence_id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  model_name TEXT NOT NULL,
  row_id UUID NOT NULL,
  life_id UUID NOT NULL,
  kind SMALLINT NOT NULL,
  tenant TEXT,
  left_mark BIGINT NOT NULL,
  unfinished UUID[] NOT NULL DEFAULT '{}',
  left_event_id UUID,
  left_commit_sequence BIGINT,
  returned_mark BIGINT,
  return_event_id UUID,
  caught_up_through BIGINT,
  caught_up_at TIMESTAMPTZ
);

COMMENT ON TABLE __SCHEMA__.wh_collective_absences IS
  'Issue #3028 (addendum A.7): a record away from the covered set: soft deleted (kind 1), archived (2), dropped (3) or '
  'evicted (4). left_mark is the commit-order position of collective events when it left; unfinished the collectives at '
  'or below it whose apply had not passed it. returned_mark and return_event_id say where it came back; the catch-up '
  'decides the applies that passed it while away, in apply order, through caught_up_through, and sets caught_up_at.';

CREATE UNIQUE INDEX IF NOT EXISTS ux_collective_absences_open
  ON __SCHEMA__.wh_collective_absences (model_name, row_id) WHERE returned_mark IS NULL;
CREATE INDEX IF NOT EXISTS ix_collective_absences_catching_up
  ON __SCHEMA__.wh_collective_absences (row_id, model_name) WHERE returned_mark IS NOT NULL AND caught_up_at IS NULL;

-- Whether an absence can go (addendum A.7): closed and caught up, and the row's replay floor (the commit sequence its
-- floor snapshot stands at) at or past its return. A replay from that floor never reaches the return, so the absence
-- has nothing left to decide. The stamp prune (P5) deletes absences with the stamps it prunes, by this predicate.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs:AnAbsence_IsPrunable_OnlyCaughtUp_AndOnceTheFloorPassesItsReturnAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_collective_absence_prunable(
  p_returned_mark BIGINT, p_caught_up_at TIMESTAMPTZ, p_floor_commit_sequence BIGINT
) RETURNS BOOLEAN AS $$
  SELECT COALESCE(p_returned_mark IS NOT NULL AND p_caught_up_at IS NOT NULL AND p_floor_commit_sequence >= p_returned_mark, FALSE);
$$ LANGUAGE sql IMMUTABLE;

-- Nullable, read as false: a cursor an archive parked before this migration is stored as JSON without the column, and a
-- restore brings it back through jsonb_populate_record, which writes NULL for a missing key (a NOT NULL column would
-- refuse the restore of every stream archived before it).
ALTER TABLE __SCHEMA__.wh_perspective_cursors
  ADD COLUMN IF NOT EXISTS catch_up_pending BOOLEAN DEFAULT FALSE;

-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageSoftDeleteTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs:ADeparture_IsMarkedAtTheHotMaximum_SoAnApplyAboveItIsCaughtUp_ThoughTheSequenceRanAheadAsync</tests>
-- The departure's mark (left_mark) is the highest commit sequence the hot rows hold, and must stay so: never the
-- commit-order stamper's sequence (_wh_commit_order_mark, which a return reads). The two marks must err in opposite
-- directions. A departure mark too LOW is safe: the catch-up covers a wider range, and the no-stamp check leaves out what
-- already reached the record. One too HIGH is not: the sequence runs ahead of commits in flight, so an apply committing just
-- after the departure with a lower sequence would sit below the mark and never be caught up. A return mark must err HIGH.
-- p_deferred (H43): collectives a replay's decisions deferred for the deleted record. They join the absence's unfinished,
-- on the open absence when there is one, so the undelete catches them up; with none deferred an open absence is kept as
-- it is.
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_depart(
  p_model TEXT, p_row UUID, p_life UUID, p_kind SMALLINT, p_tenant TEXT, p_left_event UUID, p_left_commit_sequence BIGINT,
  p_types TEXT[], p_deferred UUID[] DEFAULT '{}'
) RETURNS BIGINT AS $$
DECLARE
  v_key INTEGER;
  v_mark BIGINT;
  v_id BIGINT;
BEGIN
  -- A model with no collective handler has nothing to catch up. NULL types (a departure through no fold, an archive):
  -- any collective in flight counts, and the return reads only the applies of the record's own model.
  IF p_types IS NOT NULL AND cardinality(p_types) = 0 THEN
    RETURN NULL;
  END IF;
  -- The model's key when an apply has registered it; never registered here. The first apply of a model registers its
  -- key in the batch statement that locks its records, so a departure registering it, behind a record it holds, would
  -- deadlock with that batch. With no key yet, no apply of the model is visible: only queued collectives are unfinished.
  SELECT m.model_key INTO v_key FROM __SCHEMA__.wh_collective_models m WHERE m.model_name = p_model;
  -- Option C: every collective committed at or below P is decided by now or listed as unfinished below. P is the hot
  -- maximum, deliberately low (see above): never _wh_commit_order_mark.
  SELECT COALESCE(max(e.commit_sequence), 0) INTO v_mark FROM __SCHEMA__.wh_event_store e;
  INSERT INTO __SCHEMA__.wh_collective_absences
    (model_name, row_id, life_id, kind, tenant, left_mark, unfinished, left_event_id, left_commit_sequence)
  SELECT p_model, p_row, p_life, p_kind, p_tenant, v_mark,
    ARRAY(SELECT DISTINCT u FROM unnest(COALESCE(p_deferred, '{}') || COALESCE((
      -- Bounded by the work in flight, never a scan of the event store: a collective still queued for its apply, or
      -- one whose apply of this model has not passed the record.
      SELECT array_agg(e.event_id ORDER BY e.event_id)
      FROM (
        SELECT pe.event_id FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.perspective_name = '__collective__' AND pe.processed_at IS NULL
        UNION
        SELECT p.event_id FROM __SCHEMA__.wh_collective_apply_progress p
        WHERE p.model_key = v_key AND NOT p.completed AND (p.through_id IS NULL OR p.through_id < p_row)
      ) c
      JOIN __SCHEMA__.wh_event_store e ON e.event_id = c.event_id
      WHERE (p_types IS NULL OR e.event_type = ANY(p_types))
        AND ((e.scope ->> 't') IS NULL OR (e.scope ->> 't') IS NOT DISTINCT FROM p_tenant)
        AND (e.commit_sequence IS NULL OR e.commit_sequence <= v_mark)
        -- Not one that already reached the record: no stamp of its apply on it.
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_collective_apply_progress p
          JOIN __SCHEMA__.wh_collective_stamps s ON s.apply_id = p.apply_id AND s.model_key = v_key AND s.row_id = p_row
          WHERE p.event_id = e.event_id)
        -- Nor one whose apply of this model completed or moved past the record.
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_collective_apply_progress p
          WHERE p.event_id = e.event_id AND p.model_key = v_key AND (p.completed OR p.through_id >= p_row))), '{}')) AS d(u)
      ORDER BY u),
    p_left_event, p_left_commit_sequence
  ON CONFLICT (model_name, row_id) WHERE returned_mark IS NULL DO UPDATE
    SET unfinished = ARRAY(SELECT DISTINCT u FROM unnest(__SCHEMA__.wh_collective_absences.unfinished || p_deferred) AS d(u) ORDER BY u)
    WHERE cardinality(p_deferred) > 0
  RETURNING absence_id INTO v_id;
  RETURN v_id;
END;
$$ LANGUAGE plpgsql;

-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageSoftDeleteTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_return(
  p_model TEXT, p_row UUID, p_return_event UUID, p_perspective TEXT
) RETURNS BIGINT AS $$
DECLARE
  v_id BIGINT;
  v_event UUID;
BEGIN
  -- A return event: the record came back in place (an undelete). None: the record was made again where it had been away
  -- from its table (archived, dropped or evicted, H38), and it comes back at the event it left on, before what woke it.
  UPDATE __SCHEMA__.wh_collective_absences a
  SET returned_mark = (SELECT COALESCE(max(e.commit_sequence), 0) FROM __SCHEMA__.wh_event_store e),
      return_event_id = COALESCE(p_return_event, a.left_event_id)
  WHERE a.model_name = p_model AND a.row_id = p_row AND a.returned_mark IS NULL
    AND (p_return_event IS NOT NULL OR (a.kind <> 1 AND a.left_event_id IS NOT NULL))
  RETURNING a.absence_id, a.return_event_id INTO v_id, v_event;
  IF v_id IS NOT NULL AND p_perspective IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_collective_flag_return(p_row, p_perspective, v_event);
  END IF;
  RETURN v_id;
END;
$$ LANGUAGE plpgsql;

-- Flags a returned record's cursor for its catch-up (#3028 addendum A.7): the rewind the return asks for runs the
-- catch-up, and the completion keeps the flag until it has. A record made again where its cursor went with it (an
-- eviction removes the cursor) gets one, at the return point; the run that made the record moves it on.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_flag_return(p_row UUID, p_perspective TEXT, p_event UUID)
RETURNS VOID AS $$
  INSERT INTO __SCHEMA__.wh_perspective_cursors AS c
    (stream_id, perspective_name, last_event_id, status, rewind_trigger_event_id, rewind_flagged_at,
     rewind_first_flagged_at, catch_up_pending)
  VALUES (p_row, p_perspective, p_event, 32, p_event, NOW(), NOW(), TRUE)  -- RewindRequired flag (1 << 5)
  ON CONFLICT (stream_id, perspective_name) DO UPDATE
  SET status = c.status | 32,
      rewind_trigger_event_id = CASE
        WHEN (c.status & 32) = 0 OR c.rewind_trigger_event_id IS NULL THEN p_event
        WHEN (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = p_event) < COALESCE(
               (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = c.rewind_trigger_event_id),
               9223372036854775807)
          THEN p_event
        ELSE c.rewind_trigger_event_id
      END,
      rewind_flagged_at = NOW(),
      rewind_first_flagged_at = COALESCE(c.rewind_first_flagged_at, NOW()),
      catch_up_pending = TRUE;
$$ LANGUAGE sql;

-- update_perspective_cursors: 1052's, keeping the flag of a row whose catch-up has not run.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:ABatchedCompletion_WithAStaleGeneration_LeavesTheNewerRewindAndThePosition_ACurrentOneIsWrittenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:ACompletionWithoutAGeneration_IsWrittenAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:AFirstCompletion_RecordsEachOriginsMarks_TheFirstInColumns_AnotherInTheMap_AndThemCompleteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:LaterCompletions_RaiseTheMarks_AndNeverLowerThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:ACursorFromAnotherWriter_StaysIncomplete_UntilARewindRecomputesItFromThePerspectivesEventsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:ABatchedCompletion_APendingRowThatFollowsTheReportedEventInItsOriginsOrder_DoesNotHoldTheCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:ABatchedCompletion_APendingRowBeforeAnAppliedEventOfItsOrigin_HoldsTheCursorBeforeItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:ABatchedCompletion_APendingRowBelowAnEventOfAnotherOrigin_HoldsTheCursorBeforeItAsync</tests>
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
  -- 1052 (#2933): the marks each pair's cursor holds after this completion (903's merge, read once here for the gate and
  -- the write): merged into the held ones, a rewind's recomputed; complete when a rewind recomputed them, the pair's first
  -- run makes the cursor, or they already were.
  marked AS (
    SELECT p.stream_id, p.perspective_name,
      (p.replayed_through IS NOT NULL OR pc.stream_id IS NULL OR COALESCE(pc.marks_complete, FALSE)) AS complete,
      m.origin, m.pos, m.id, m.uid, m.pid, m.other,
      -- The version of the cursor's event, read once here for the write (which read it for its own CASE before).
      (SELECT e.version FROM __SCHEMA__.wh_event_store e WHERE e.event_id = pc.last_event_id) AS cursor_version
    FROM pairs p
    LEFT JOIN __SCHEMA__.wh_perspective_cursors pc
      ON pc.stream_id = p.stream_id AND pc.perspective_name = p.perspective_name
    -- One row per pair (LIMIT 1: a set-returning function is estimated at 1,000 rows, which priced the statement past the
    -- JIT threshold and spent more compiling it than running it).
    CROSS JOIN LATERAL (
      SELECT * FROM __SCHEMA__._wh_merged_origin_marks(
        CASE WHEN p.replayed_through IS NULL THEN pc.mark_origin END,
        CASE WHEN p.replayed_through IS NULL THEN pc.mark_position END,
        CASE WHEN p.replayed_through IS NULL THEN pc.mark_id END,
        CASE WHEN p.replayed_through IS NULL THEN pc.mark_unpositioned_id END,
        CASE WHEN p.replayed_through IS NULL THEN pc.mark_positioned_id END,
        CASE WHEN p.replayed_through IS NULL THEN pc.mark_other_origins END,
        -- 903 (#2788): the origin marks of the events the pair's runs applied (a rewind's: of what it replayed).
        __SCHEMA__._wh_origin_marks_of(p.stream_id, p.perspective_name,
          ARRAY(SELECT r.event_id FROM ran r WHERE r.stream_id = p.stream_id AND r.perspective_name = p.perspective_name),
          p.replayed_through))
      LIMIT 1
    ) m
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
    SELECT r.stream_id, r.perspective_name, e.event_id, e.version, e.origin_service_id, e.commit_sequence
    FROM reported r
    JOIN __SCHEMA__.wh_event_store e ON e.event_id = r.last_event_id
    UNION ALL
    SELECT pe.stream_id, pe.perspective_name, e.event_id, e.version, e.origin_service_id, e.commit_sequence
    FROM pairs p
    JOIN __SCHEMA__.wh_perspective_events pe
      ON pe.stream_id = p.stream_id AND pe.perspective_name = p.perspective_name AND pe.processed_at IS NOT NULL
    JOIN __SCHEMA__.wh_event_store e ON e.event_id = pe.event_id
  ),
  best AS (
    SELECT DISTINCT ON (c.stream_id, c.perspective_name) c.stream_id, c.perspective_name, c.event_id, c.version,
      c.origin_service_id, c.commit_sequence
    FROM candidates c
    JOIN gate g ON g.stream_id = c.stream_id AND g.perspective_name = c.perspective_name
    JOIN marked mk ON mk.stream_id = c.stream_id AND mk.perspective_name = c.perspective_name
    WHERE g.first_unprocessed_version IS NULL OR c.version < g.first_unprocessed_version
       -- 1052 (#2933): or every unprocessed row at or below it is of its origin and follows every applied event of that
       -- origin (the replay deals it after them), so applying it live after the candidate is applying it in order.
       OR (mk.complete AND c.origin_service_id IS NOT NULL AND NOT EXISTS (
             SELECT 1
             FROM __SCHEMA__.wh_perspective_events pe
             JOIN __SCHEMA__.wh_event_store e ON e.event_id = pe.event_id
             WHERE pe.stream_id = c.stream_id AND pe.perspective_name = c.perspective_name
               AND pe.processed_at IS NULL
               AND e.version <= c.version
               AND NOT EXISTS (
                 SELECT 1 FROM ran x
                 WHERE x.stream_id = c.stream_id AND x.perspective_name = c.perspective_name AND x.event_id = pe.event_id)
               AND NOT (e.event_id <> c.event_id
                        AND e.origin_service_id = c.origin_service_id
                        AND __SCHEMA__._wh_follows_origin_marks(e.origin_service_id, e.origin_commit_sequence,
                              e.origin_stream_version, e.event_id, mk.origin, mk.pos, mk.id, mk.uid, mk.pid, mk.other))))
    ORDER BY c.stream_id, c.perspective_name, c.version DESC
  ),
  positioned AS (
    SELECT g.stream_id, g.perspective_name, g.is_complete, g.replayed_through, b.event_id, b.version,
      mk.origin, mk.pos, mk.id, mk.uid, mk.pid, mk.other,
      b.origin_service_id AS at_origin, b.commit_sequence AS at_commit_sequence,
      -- Never backwards. A cursor whose event the store no longer holds is behind any event it does.
      (b.event_id IS NOT NULL AND b.version > COALESCE(mk.cursor_version, -1)) AS moves
    FROM gate g
    JOIN marked mk ON mk.stream_id = g.stream_id AND mk.perspective_name = g.perspective_name
    LEFT JOIN best b ON b.stream_id = g.stream_id AND b.perspective_name = g.perspective_name
  ),
  updated AS (
    UPDATE __SCHEMA__.wh_perspective_cursors pc
    SET last_event_id = CASE WHEN p.moves THEN p.event_id ELSE pc.last_event_id END,
        -- 1052 (#2933): the event the cursor moves to, as the candidates read it; kept when it does not move.
        at_event_id = CASE WHEN p.moves THEN p.event_id ELSE pc.at_event_id END,
        at_origin = CASE WHEN p.moves THEN p.at_origin ELSE pc.at_origin END,
        at_commit_sequence = CASE WHEN p.moves THEN p.at_commit_sequence ELSE pc.at_commit_sequence END,
        -- 1353 (#3028 A.7): a row that returned keeps its flag until its catch-up has run.
        status = CASE WHEN p.is_complete THEN 2 | CASE WHEN pc.catch_up_pending THEN 32 ELSE 0 END ELSE pc.status END,
        replayed_through_commit_sequence = GREATEST(pc.replayed_through_commit_sequence, p.replayed_through),
        -- 903 (#2788): merged into the marks held; a rewind's replace them and make them complete. 1052: as marked merged
        -- them, from the row this statement locked.
        mark_origin = p.origin, mark_position = p.pos, mark_id = p.id, mark_unpositioned_id = p.uid,
        mark_positioned_id = p.pid, mark_other_origins = p.other,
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
    mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins, marks_complete,
    at_event_id, at_origin, at_commit_sequence)
  SELECT p.stream_id, p.perspective_name, p.event_id, CASE WHEN p.is_complete THEN 2 ELSE 0 END, p.replayed_through,
    p.origin, p.pos, p.id, p.uid, p.pid, p.other, TRUE, p.event_id, p.at_origin, p.at_commit_sequence
  FROM positioned p
  WHERE p.event_id IS NOT NULL
    AND NOT EXISTS (SELECT 1 FROM updated u WHERE u.stream_id = p.stream_id AND u.perspective_name = p.perspective_name)
  ORDER BY p.stream_id, p.perspective_name
  ON CONFLICT (stream_id, perspective_name) DO NOTHING;
END;
$$ LANGUAGE plpgsql;

SELECT __SCHEMA__.drop_all_overloads('complete_perspective_cursor_work');
-- complete_perspective_cursor_work: 1352's, keeping the flag of a record whose catch-up is pending.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:AStragglerFoundAtCompletion_RecordsWhereTheHistoryChangedAsync</tests>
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
  -- 1052 (#2933): the origin of the cursor's event, of the reported one, and of the position the run leaves; and the
  -- marks the write leaves on the cursor.
  v_cursor_origin UUID;
  v_reported_origin UUID;
  v_reported_sequence BIGINT;
  v_position_origin UUID;
  v_mark_origin UUID;
  v_mark_position BIGINT;
  v_mark_id UUID;
  v_mark_unpositioned_id UUID;
  v_mark_positioned_id UUID;
  v_mark_other_origins JSONB;
  v_marks_complete BOOLEAN;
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
         CASE WHEN (c.status & 32) = 32 THEN c.rewind_trigger_event_id END, COALESCE(c.generation, 0), ce.origin_service_id
  INTO v_found, v_is_catching_up, v_cursor_version, v_replayed_through, v_trigger, v_generation, v_cursor_origin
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
    SELECT e.version, e.origin_service_id, e.commit_sequence INTO v_reported_version, v_reported_origin, v_reported_sequence
    FROM __SCHEMA__.wh_event_store e WHERE e.event_id = p_last_event_id;
    IF (v_reported_version IS NOT NULL AND (v_cursor_version IS NULL OR v_reported_version > v_cursor_version))
       OR (v_reported_version IS NULL AND v_cursor_version IS NULL) THEN
      v_position_event_id := p_last_event_id;
      v_position_version := v_reported_version;
      v_position_origin := v_reported_origin;
    ELSE
      v_position_version := v_cursor_version;
      v_position_origin := v_cursor_origin;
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
        -- 1052 (#2933): the event the cursor moves to, as read above; kept when it does not move.
        at_event_id = CASE WHEN v_position_event_id IS NOT NULL THEN v_position_event_id ELSE at_event_id END,
        at_origin = CASE WHEN v_position_event_id IS NOT NULL THEN v_reported_origin ELSE at_origin END,
        at_commit_sequence = CASE WHEN v_position_event_id IS NOT NULL THEN v_reported_sequence ELSE at_commit_sequence END,
        -- 1353 (#3028 A.7): a row that returned keeps its flag until its catch-up has run.
        status = p_status | CASE WHEN v_keep_flag OR catch_up_pending THEN 32 ELSE 0 END,
        processed_at = NOW(),
        error = p_error_message,
        replayed_through_commit_sequence = v_replayed_through,
        rewind_trigger_event_id = CASE WHEN v_keep_flag OR catch_up_pending THEN rewind_trigger_event_id END,
        rewind_flagged_at = CASE WHEN v_keep_flag OR catch_up_pending THEN rewind_flagged_at END,
        rewind_first_flagged_at = CASE WHEN v_keep_flag OR catch_up_pending THEN rewind_first_flagged_at END,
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
      AND perspective_name = p_perspective_name
    -- 1052 (#2933): the marks the cursor now holds, which the straggler test below reads.
    RETURNING mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins, marks_complete
    INTO v_mark_origin, v_mark_position, v_mark_id, v_mark_unpositioned_id, v_mark_positioned_id, v_mark_other_origins,
         v_marks_complete;
  ELSE
    -- A pair with no cursor gets one at the reported event, as update_perspective_cursors creates a missing one (#2366).
    -- Before, this path only updated, so a new stream completed here never had a cursor. A reported event the store
    -- does not hold cannot be placed, so it creates none.
    SELECT e.version, e.origin_service_id, e.commit_sequence INTO v_position_version, v_position_origin, v_reported_sequence
    FROM __SCHEMA__.wh_event_store e WHERE e.event_id = p_last_event_id AND e.stream_id = p_stream_id;
    IF v_position_version IS NOT NULL THEN
      -- 903 (#2788): the pair's first run made the cursor, so its marks are complete.
      INSERT INTO __SCHEMA__.wh_perspective_cursors
        (stream_id, perspective_name, last_event_id, status, processed_at, error, replayed_through_commit_sequence,
         mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins, marks_complete,
         at_event_id, at_origin, at_commit_sequence)
      SELECT p_stream_id, p_perspective_name, p_last_event_id, p_status & ~(32::SMALLINT), NOW(), p_error_message,
             p_replayed_through_commit_sequence, m.origin, m.pos, m.id, m.uid, m.pid, m.other, TRUE,
             p_last_event_id, v_position_origin, v_reported_sequence
      FROM __SCHEMA__._wh_merged_origin_marks(NULL, NULL, NULL, NULL, NULL, NULL,
             __SCHEMA__._wh_origin_marks_of(p_stream_id, p_perspective_name, v_event_ids || p_last_event_id,
                                            p_replayed_through_commit_sequence)) m
      ON CONFLICT (stream_id, perspective_name) DO NOTHING
      -- 1052 (#2933): the marks the new cursor holds.
      RETURNING mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins,
                marks_complete
      INTO v_mark_origin, v_mark_position, v_mark_id, v_mark_unpositioned_id, v_mark_positioned_id, v_mark_other_origins,
           v_marks_complete;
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
  -- 1052 (#2933): nor is a row that follows the cursor in the stream's order although it was stored below it: the
  -- cursor's event is of the row's origin, and the row follows every applied event of that origin (the replay deals it
  -- into a place after them). A row below a local event, or another origin's, keeps its place before it.
  SELECT pe.event_id, e.version INTO v_straggler_event_id, v_straggler_version
  FROM __SCHEMA__.wh_perspective_events pe
  JOIN __SCHEMA__.wh_event_store e ON e.event_id = pe.event_id
  WHERE pe.stream_id = p_stream_id
    AND pe.perspective_name = p_perspective_name
    AND pe.processed_at IS NULL
    AND e.version < v_position_version
    AND NOT (e.commit_sequence IS NOT NULL AND e.commit_sequence <= COALESCE(v_replayed_through, -1))
    AND NOT (COALESCE(v_marks_complete, FALSE)
             AND e.origin_service_id = v_position_origin
             AND __SCHEMA__._wh_follows_origin_marks(e.origin_service_id, e.origin_commit_sequence, e.origin_stream_version,
                   e.event_id, v_mark_origin, v_mark_position, v_mark_id, v_mark_unpositioned_id, v_mark_positioned_id,
                   v_mark_other_origins))
  ORDER BY e.version, pe.event_id
  LIMIT 1;

  IF v_straggler_event_id IS NOT NULL THEN
    UPDATE __SCHEMA__.wh_perspective_cursors
    SET status = status | 32,  -- RewindRequired flag (1 << 5)
        rewind_trigger_event_id = CASE
          WHEN NOT v_keep_flag OR v_straggler_version < v_trigger_version THEN v_straggler_event_id
          ELSE rewind_trigger_event_id
        END,
        -- 1352 (#3028 I3): a straggler found at completion is a late event: the history changed there.
        history_changed_at = CASE
          WHEN NOT v_keep_flag OR history_changed_at IS NULL THEN v_straggler_event_id
          WHEN v_straggler_version < COALESCE(
                 (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = history_changed_at),
                 9223372036854775807)
            THEN v_straggler_event_id
          ELSE history_changed_at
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

-- Records the absence of each collective-covered record of an archived stream (#3028 addendum A.7): for every perspective
-- whose cursor the archive parked, the stream's live record in its table, archived (kind 2: moved to the archive) or
-- dropped (kind 3) by the table's policy. A record its table keeps (Keep) never leaves. The archive comes through no fold, so the record's collective
-- types are not known here: any collective in flight is listed as unfinished, and the return's catch-up reads only the
-- applies of the record's own model. Its life is the one its latest stamp names, else the stream's first event.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_depart_archived(p_stream_id UUID, p_tenant TEXT)
RETURNS INTEGER AS $$
DECLARE
  v_schema TEXT := replace('__SCHEMA__', '"', '');
  v_table RECORD;
  v_live BOOLEAN;
  v_left_event UUID;
  v_left_cs BIGINT;
  v_first UUID;
  v_life UUID;
  v_count INTEGER := 0;
BEGIN
  SELECT a.event_id, a.commit_sequence INTO v_left_event, v_left_cs
  FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id ORDER BY a.version DESC LIMIT 1;
  SELECT a.event_id INTO v_first
  FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id ORDER BY a.version LIMIT 1;
  FOR v_table IN
    WITH declared AS (
      SELECT split_part(d.line, '=', 1) AS perspective_name, split_part(d.line, '=', 2) AS policy
      FROM __SCHEMA__.wh_settings s
      CROSS JOIN LATERAL unnest(string_to_array(s.setting_value, E'\n')) AS d(line)
      WHERE s.setting_key = 'archived_stream_rows'
        AND split_part(d.line, '=', 2) IN ('Keep', 'Drop', 'Archive'))
    SELECT r.clr_type_name AS model, r.table_name,
           -- The table's policy as _wh_dispose_archived_stream_rows resolves it: Keep wins, then Archive, else Drop.
           CASE WHEN bool_or(dp.policy IS NULL OR dp.policy = 'Keep') THEN 'Keep'
                WHEN bool_or(dp.policy = 'Archive') THEN 'Archive'
                ELSE 'Drop' END AS policy
    FROM __SCHEMA__.wh_perspective_registry r
    CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
    LEFT JOIN declared dp ON dp.perspective_name = n.perspective_name
    WHERE EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_archive_cursors pc
      WHERE pc.stream_id = p_stream_id AND pc.perspective_name = ANY(r.perspective_names))
    GROUP BY r.clr_type_name, r.table_name
    ORDER BY r.table_name
  LOOP
    -- A record its table keeps in place (Keep, the default) stays in the covered set: collectives reach it there.
    CONTINUE WHEN v_table.policy = 'Keep' OR to_regclass(format('%I.%I', v_schema, v_table.table_name)) IS NULL;
    -- The live record only: a deleted life of the stream is away already.
    IF EXISTS (SELECT 1 FROM pg_attribute a
               WHERE a.attrelid = to_regclass(format('%I.%I', v_schema, v_table.table_name))
                 AND a.attname = 'deleted_id' AND NOT a.attisdropped) THEN
      EXECUTE format('SELECT EXISTS (SELECT 1 FROM %I.%I t WHERE t.id = $1 AND t.deleted_id = $2)',
        v_schema, v_table.table_name) INTO v_live USING p_stream_id, __EMPTY_UUID__::uuid;  -- PerspectiveLives.LiveKey
    ELSE
      EXECUTE format('SELECT EXISTS (SELECT 1 FROM %I.%I t WHERE t.id = $1)', v_schema, v_table.table_name)
        INTO v_live USING p_stream_id;
    END IF;
    CONTINUE WHEN NOT v_live;
    SELECT s.life_id INTO v_life
    FROM __SCHEMA__.wh_collective_stamps s
    JOIN __SCHEMA__.wh_collective_models m ON m.model_key = s.model_key
    WHERE m.model_name = v_table.model AND s.row_id = p_stream_id
    ORDER BY s.seq DESC LIMIT 1;
    IF __SCHEMA__._wh_collective_depart(
         v_table.model, p_stream_id, COALESCE(v_life, v_first, p_stream_id),
         (CASE v_table.policy WHEN 'Drop' THEN 3 ELSE 2 END)::SMALLINT, p_tenant, v_left_event, v_left_cs, NULL) IS NOT NULL THEN
      v_count := v_count + 1;
    END IF;
  END LOOP;
  RETURN v_count;
END;
$$ LANGUAGE plpgsql;

SELECT __SCHEMA__.drop_all_overloads('wh_archive_stream');
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs</tests>
-- <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Write_ThenRestore_KeepEachEventsDerivationFingerprintAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:APrefixArchive_LeavesTheRowWhereItIs_WhateverThePolicyAsync</tests>
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:ArchiveWhole_KeepsTheBucketCarried_AndARestoreTakesItBack_NothingBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Heal_ABucketWhoseWholeStreamWasCut_IsKept_NotReportedAsAPhantomAsync</tests>
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AnArchiveOrACut_OfAStreamWhoseRestoreRequestIsOpen_IsRefusedAwaitingReplayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:ARestoredStream_IsNotArchivedAgainInTheSamePass_AndItsWaitingAppendLandsOnTheNextRecoveryAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_archive_stream(
  p_stream_id UUID, p_through_version BIGINT, p_locator TEXT)
RETURNS TABLE(archive_status TEXT, events_archived BIGINT, last_version BIGINT, origin_generation BIGINT) AS $$
DECLARE
  v_debug BOOLEAN;
  v_last BIGINT;
  v_status TEXT;
  v_count BIGINT := 0;
  v_blocked BIGINT;
  v_held BIGINT;
  v_generation BIGINT;
  v_type TEXT;
  v_tenant TEXT;
  v_first_at TIMESTAMPTZ;
  v_bucket TIMESTAMPTZ;
  v_bytes BIGINT;
  v_kept_bytes BIGINT;
  c_flag_ephemeral CONSTANT INTEGER := 8;      -- EventFlags.Ephemeral (1 << 3), never in a sealed epoch
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), never in a sealed epoch (214)
  c_flags_off_the_ledger CONSTANT INTEGER := 24;  -- ephemeral (8) or a compaction origin (16): no ledger row (260)
BEGIN
  SELECT (s.setting_value)::bigint INTO v_generation
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_generation';

  -- 271 (#1738): a prefix always removes at least version 1, so an archived stream always shows a gap at its start
  -- (a stream's first version is 0 or 1), and a read from the start sees it without asking the archive.
  IF p_through_version IS NOT NULL AND p_through_version < 1 THEN
    RETURN QUERY SELECT 'not_past_first_version'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
    RETURN;
  END IF;

  -- debug_mode retains forensic history; an archive removes hot detail, so it is skipped like the truncate.
  SELECT (s.setting_value = 'true') INTO v_debug FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'debug_mode';
  IF COALESCE(v_debug, FALSE) THEN
    RETURN QUERY SELECT 'debug_skipped'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
    RETURN;
  END IF;

  -- The emit chains' and the direct append's per-stream key: nothing is appended to the stream while it moves.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));

  SELECT MAX(es.version) INTO v_last FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id;
  IF v_last IS NULL
     OR (p_through_version IS NOT NULL AND NOT EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_event_store es
       WHERE es.stream_id = p_stream_id AND es.version <= p_through_version)) THEN
    RETURN QUERY SELECT 'nothing_to_archive'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
    RETURN;
  END IF;

  -- 271 (#1738): a prefix never takes the newest snapshot any perspective holds for the stream, so the snapshot's event
  -- and everything after it stay hot and a rewind to it never reads the archive. Refused rather than shortened: the
  -- caller gets exactly the archive it asked for or none, and chooses a cut below the snapshot itself. A snapshot that
  -- records no version cannot be placed in the stream and is not counted.
  IF p_through_version IS NOT NULL AND EXISTS (
    SELECT 1
    FROM (
      SELECT MAX(sn.snapshot_version) AS newest
      FROM __SCHEMA__.wh_perspective_snapshots sn
      WHERE sn.stream_id = p_stream_id
        AND sn.snapshot_version IS NOT NULL
      GROUP BY sn.perspective_name
    ) latest
    WHERE latest.newest <= p_through_version) THEN
    RETURN QUERY SELECT 'snapshot_in_range'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
    RETURN;
  END IF;

  -- The stream's ledger identity by 260's rules, read while every event is still hot, for a stream the ledger has no row
  -- for yet (the backfill has not reached it): the first event's type, tenant and time, the UTC hour of the newest event.
  -- The first event that counts for the ledger, or else the first event at all, so a stream of only ephemeral events
  -- still gets a tombstone that refuses reuse of its versions.
  SELECT es.aggregate_type, es.scope ->> 't', es.created_at INTO v_type, v_tenant, v_first_at
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id
  ORDER BY (COALESCE(es.flags, 0) & c_flags_off_the_ledger <> 0), es.version
  LIMIT 1;
  SELECT date_trunc('hour', MAX(es.created_at), 'UTC') INTO v_bucket
  FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id;

  -- The body bytes the ledger counts (events on the ledger, as stored), split into what this archive moves and what
  -- stays hot, so approx_bytes keeps measuring the hot store.
  SELECT COALESCE(SUM(b.sz) FILTER (WHERE p_through_version IS NULL OR b.version <= p_through_version), 0),
         COALESCE(SUM(b.sz) FILTER (WHERE p_through_version IS NOT NULL AND b.version > p_through_version), 0)
  INTO v_bytes, v_kept_bytes
  FROM (
    SELECT es.version, COALESCE(pg_column_size(eb.event_data), 0) + COALESCE(pg_column_size(eb.metadata), 0) AS sz
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = p_stream_id AND COALESCE(es.flags, 0) & c_flags_off_the_ledger = 0
  ) b;

  IF p_through_version IS NOT NULL THEN
    -- A prefix: copy, then the gated truncate. A refusal raises WHA00 so the subtransaction undoes the copy.
    BEGIN
      INSERT INTO __SCHEMA__.wh_event_archive
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, event_data, metadata, scope, version, created_at,
         flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint)
      SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type,
             eb.event_data, eb.metadata, es.scope, es.version, es.created_at,
             es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.insert_order,
             es.origin_stream_version, es.derivation_fingerprint
      FROM __SCHEMA__.wh_event_store es
      LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
      WHERE es.stream_id = p_stream_id AND es.version <= p_through_version
      ON CONFLICT (event_id) DO NOTHING;

      SELECT t.truncate_status, t.events_truncated INTO v_status, v_count
      FROM __SCHEMA__.wh_truncate_stream_prefix(p_stream_id, p_through_version, FALSE) t;
      IF v_status <> 'truncated' THEN
        RAISE EXCEPTION USING ERRCODE = 'WHA00', MESSAGE = v_status;
      END IF;
    EXCEPTION WHEN SQLSTATE 'WHA00' THEN
      RETURN QUERY SELECT v_status, 0::BIGINT, NULL::BIGINT, v_generation;
      RETURN;
    END;
  ELSE
    -- The whole stream. Consumption gate: no perspective may still owe any of its events.
    SELECT count(*) INTO v_blocked
    FROM __SCHEMA__.wh_perspective_events pe
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = pe.event_id
    WHERE es.stream_id = p_stream_id AND pe.processed_at IS NULL;
    IF v_blocked > 0 THEN
      RETURN QUERY SELECT 'blocked'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
      RETURN;
    END IF;

    -- Hold guard: an active destruction hold is a recorded decision to keep that event hot.
    SELECT count(*) INTO v_held
    FROM __SCHEMA__.wh_event_destruction_hold h
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = h.event_id
    WHERE es.stream_id = p_stream_id AND h.hold_until > NOW();
    IF v_held > 0 THEN
      RETURN QUERY SELECT 'held'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
      RETURN;
    END IF;

    -- 900 (#2802): restore wait. A stream restored for the appends waiting on it stays hot until they are replayed; a
    -- prefix waits inside the truncate.
    IF __SCHEMA__._wh_stream_awaits_replay(p_stream_id) THEN
      RETURN QUERY SELECT 'awaiting_replay'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
      RETURN;
    END IF;

    -- 460 (#2363): seal gate. A whole-stream archive removes only history this service has sealed; asked for above
    -- the seal it moves nothing and the caller asks again later. A prefix waits inside the truncate.
    IF __SCHEMA__._wh_cut_awaits_seal(ARRAY[p_stream_id], NULL) THEN
      RETURN QUERY SELECT 'awaiting_seal'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
      RETURN;
    END IF;

    INSERT INTO __SCHEMA__.wh_event_archive
      (event_id, stream_id, aggregate_id, aggregate_type, event_type, event_data, metadata, scope, version, created_at,
       flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint)
    SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type,
           eb.event_data, eb.metadata, es.scope, es.version, es.created_at,
           es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.insert_order,
             es.origin_stream_version, es.derivation_fingerprint
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = p_stream_id
    ON CONFLICT (event_id) DO NOTHING;

    -- Park the cursors: nothing hot is left for them to point at, and a restore puts them back as they were.
    INSERT INTO __SCHEMA__.wh_event_archive_cursors (stream_id, perspective_name, cursor_row)
    SELECT c.stream_id, c.perspective_name, to_jsonb(c)
    FROM __SCHEMA__.wh_perspective_cursors c
    WHERE c.stream_id = p_stream_id
    ON CONFLICT (stream_id, perspective_name) DO UPDATE SET cursor_row = EXCLUDED.cursor_row, archived_at = NOW();
    DELETE FROM __SCHEMA__.wh_perspective_cursors c WHERE c.stream_id = p_stream_id;

    -- 460 (#2363): every counted event of the stream is carried, not removed from the digest: the stream's buckets keep
    -- their digest with all of it carried, and the epochs record it as removed. Nothing is refolded (before 460: the
    -- buckets were deleted, the covering epochs refolded and the generation bumped).
    PERFORM __SCHEMA__._wh_carry_cut(ARRAY[p_stream_id], NULL, NOW());

    -- Finished work rows and lapsed holds of the stream's events; the guards above proved nothing else is left.
    DELETE FROM __SCHEMA__.wh_perspective_events pe
    WHERE pe.stream_id = p_stream_id AND pe.processed_at IS NOT NULL;

    DELETE FROM __SCHEMA__.wh_event_destruction_hold h
    USING __SCHEMA__.wh_event_store es
    WHERE h.event_id = es.event_id AND es.stream_id = p_stream_id;

    DELETE FROM __SCHEMA__.wh_event_body eb
    USING __SCHEMA__.wh_event_store es
    WHERE eb.event_id = es.event_id AND es.stream_id = p_stream_id;

    DELETE FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id;
    GET DIAGNOSTICS v_count = ROW_COUNT;
  END IF;

  -- 460 (#2363): an archive carries what it moves, so it rewrites nothing a consumer verified and bumps nothing (before
  -- 460 every archive bumped the generation). The generation it returns is the current one.
  SELECT (s.setting_value)::bigint INTO v_generation
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_generation';

  IF p_through_version IS NULL THEN
    -- The tombstone: the stream is archived through v_last, and no append may reuse a version at or below it. Nothing
    -- of it is hot, so it counts no bytes.
    INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
      (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes, state,
       archive_locator, origin_generation)
    VALUES (p_stream_id, v_type, v_tenant, v_first_at, v_bucket, v_last, 0, 'Archived', p_locator, v_generation)
    ON CONFLICT (stream_id) DO UPDATE SET
      state = 'Archived',
      last_version = GREATEST(l.last_version, EXCLUDED.last_version),
      approx_bytes = 0,
      archive_locator = EXCLUDED.archive_locator,
      origin_generation = EXCLUDED.origin_generation;

    -- 299 (#1739): the stream's rows of the perspectives whose policy is Drop or Archive leave with it, after the
    -- tombstone, which an archived row references.
    -- 1353 (#3028 addendum A.7): each collective-covered record of the stream leaves the covered set before its row is
    -- disposed: the absence records which collectives were unfinished, so its return catches up the ones that passed it.
    PERFORM __SCHEMA__._wh_collective_depart_archived(p_stream_id, v_tenant);
    PERFORM __SCHEMA__._wh_dispose_archived_stream_rows(p_stream_id);
  ELSE
    -- A prefix: the stream stays as it was; its row records where the prefix went and stops counting its bytes.
    INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
      (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes, state,
       archive_locator, origin_generation)
    VALUES (p_stream_id, v_type, v_tenant, v_first_at, v_bucket, v_last, v_kept_bytes, 'Active', p_locator, v_generation)
    ON CONFLICT (stream_id) DO UPDATE SET
      approx_bytes = GREATEST(l.approx_bytes - v_bytes, 0),
      archive_locator = EXCLUDED.archive_locator,
      origin_generation = EXCLUDED.origin_generation;
  END IF;

  -- 271 (#1738): the snapshots the archive covers record how far it reaches, so a rewind from one of them, or a full
  -- rebuild, reads through the archive: a prefix marks those at or below its cut, a whole stream marks them all.
  UPDATE __SCHEMA__.wh_perspective_snapshots sn
  SET archived_through_version = GREATEST(COALESCE(sn.archived_through_version, 0), COALESCE(p_through_version, v_last))
  WHERE sn.stream_id = p_stream_id
    AND (p_through_version IS NULL OR sn.snapshot_version <= p_through_version);

  RETURN QUERY SELECT 'archived'::TEXT, v_count, CASE WHEN p_through_version IS NULL THEN v_last END, v_generation;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_archive_stream(UUID, BIGINT, TEXT) IS
'Archives a stream into wh_event_archive and removes it from the hot store in one transaction (#1736). A prefix (p_through_version given) runs wh_truncate_stream_prefix with all its guards and returns its refusal unchanged; the whole stream (NULL) refuses with blocked or held, parks its cursors in wh_event_archive_cursors and leaves a tombstone (wh_stream_lifecycle state Archived, last_version, archive_locator). Every archive bumps the origin generation. Returns nothing_to_archive when the batch names no hot event, debug_skipped under debug_mode. 271: refuses a prefix through a version below 1 (not_past_first_version) and one that reaches the newest snapshot any perspective holds for the stream (snapshot_in_range), and marks the snapshots an archive covers with how far it reaches (archived_through_version) (#1738). 299: a whole-stream archive drops or archives the stream''s perspective rows by each perspective''s policy (_wh_dispose_archived_stream_rows, #1739). 460 (#2363): carries what it moves instead of deleting the buckets, refolding and bumping, so no archive bumps the generation any more; a whole stream returns awaiting_seal above the seal. 900 (#2802): returns awaiting_replay while the stream waits for the replay of appends it was restored for (_wh_stream_awaits_replay).'
  ' 921 (#2800): each event keeps the version its origin appended it at (origin_stream_version).'
  ' 929 (#2832): and the fingerprint of the inputs its id was derived from (derivation_fingerprint).'
  ' 1353 (#3028): a whole-stream archive records the absence of each collective-covered record of the stream '
  '(_wh_collective_depart_archived) before its row is disposed.';

-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_delete_stream_archive(p_stream_id UUID)
RETURNS BIGINT AS $$
DECLARE
  v_deleted BIGINT;
BEGIN
  DELETE FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id;
  GET DIAGNOSTICS v_deleted = ROW_COUNT;
  DELETE FROM __SCHEMA__.wh_event_archive_cursors p WHERE p.stream_id = p_stream_id;
  -- 299 (#1739): an archived perspective row is part of the archive; nothing can bring it back without the events.
  DELETE FROM __SCHEMA__.wh_event_archive_rows ar WHERE ar.stream_id = p_stream_id;
  -- 1353 (#3028 addendum A.7): with its archive gone the stream's records can never return from it, so their open
  -- absences close: a record of the stream made later is a new one, not a return to catch up.
  DELETE FROM __SCHEMA__.wh_collective_absences a
  WHERE a.row_id = p_stream_id AND a.returned_mark IS NULL AND a.kind IN (2, 3);
  -- The tombstone stays, without a locator: the versions were seen downstream and are never reused. A row that named an
  -- archive records that its archive was deleted (#1958), so a rebuild never reads the stream as one never archived.
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET archive_locator = NULL,
      archive_deleted_at = CASE WHEN l.archive_locator IS NOT NULL THEN NOW() ELSE l.archive_deleted_at END
  WHERE l.stream_id = p_stream_id;
  RETURN v_deleted;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_delete_stream_archive(UUID) IS
'Deletes a stream''s archived events and parked cursors for good and clears the tombstone''s locator; the tombstone itself stays, so the stream''s versions are never reused (#1736). A row that named an archive is stamped archive_deleted_at, so a rebuild can tell its lost history from a stream never archived (#1958). 299: deletes the stream''s archived perspective rows with it (#1739). Returns the archived events deleted. 1353 (#3028): closes the open absences of the stream''s archived records.';

-- _wh_evict_perspective_row_companions: 854's, recording the departure of each evicted record first (#3028 addendum A.7,
-- kind 4). Every eviction path calls it after deleting the records, in the same transaction, so the record's row lock is
-- held while the departure reads Option C's mark: a batch that updated the record before the eviction committed first, and
-- one after it finds the record gone. The database cannot tell which models collectives cover (a model enters
-- wh_collective_models only when an apply first reaches it, and a model's first apply may come while its record is
-- evicted), so every evicted record records one; the runner checks for a return only on the models that have collectives.
-- The record left on the event its removed cursor names (else its stream's last stored event), in that event's tenant; its
-- life is the one its latest stamp names, else its stream's first event.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H38_EvictedRowWokenByAnEvent_CaughtUpBeforeTheWakingEvent_OrNotAsync</tests>
-- <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_evict_perspective_row_companions(
  p_table_name TEXT,
  p_row_ids UUID[])
RETURNS INTEGER AS $$
DECLARE
  v_names     TEXT[];
  v_cursors   INTEGER := 0;
  v_snapshots INTEGER := 0;
BEGIN
  IF COALESCE(cardinality(p_row_ids), 0) = 0 THEN
    RETURN 0;
  END IF;

  SELECT array_agg(DISTINCT n.perspective_name)
    INTO v_names
    FROM __SCHEMA__.wh_perspective_registry r
    CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
   WHERE r.table_name = p_table_name;

  IF v_names IS NULL THEN
    RETURN 0;
  END IF;

  -- 1353 (#3028 addendum A.7): the departure of each evicted record, before its cursors go.
  PERFORM __SCHEMA__._wh_collective_depart(
            reg.clr_type_name, ids.row_id, COALESCE(lf.life_id, fe.event_id, ids.row_id), 4::SMALLINT,
            le.scope ->> 't', le.event_id, le.commit_sequence, NULL)
     FROM unnest(p_row_ids) AS ids(row_id)
     CROSS JOIN (SELECT DISTINCT r.clr_type_name FROM __SCHEMA__.wh_perspective_registry r WHERE r.table_name = p_table_name) reg
     LEFT JOIN LATERAL (
       SELECT x.event_id, x.commit_sequence, x.scope
         FROM (
           SELECT e.event_id, e.commit_sequence, e.scope, 0 AS pick
             FROM __SCHEMA__.wh_perspective_cursors c
             JOIN __SCHEMA__.wh_event_store e ON e.event_id = c.last_event_id
            WHERE c.stream_id = ids.row_id AND c.perspective_name = ANY(v_names)
           UNION ALL
           (SELECT e.event_id, e.commit_sequence, e.scope, 1
              FROM __SCHEMA__.wh_event_store e
             WHERE e.stream_id = ids.row_id
             ORDER BY e.version DESC LIMIT 1)) x
        ORDER BY x.pick, x.commit_sequence DESC NULLS LAST
        LIMIT 1) le ON TRUE
     LEFT JOIN LATERAL (
       SELECT s.life_id
         FROM __SCHEMA__.wh_collective_stamps s
         JOIN __SCHEMA__.wh_collective_models m ON m.model_key = s.model_key
        WHERE m.model_name = reg.clr_type_name AND s.row_id = ids.row_id
        ORDER BY s.seq DESC LIMIT 1) lf ON TRUE
     LEFT JOIN LATERAL (
       SELECT e.event_id FROM __SCHEMA__.wh_event_store e
        WHERE e.stream_id = ids.row_id ORDER BY e.version LIMIT 1) fe ON TRUE;

  -- 854 (#2726): the removed cursors' positions become the eviction record, in the same statement.
  WITH removed AS (
    DELETE FROM __SCHEMA__.wh_perspective_cursors c
     WHERE c.stream_id = ANY(p_row_ids)
       AND c.perspective_name = ANY(v_names)
    RETURNING c.stream_id, c.perspective_name, c.last_event_id
  ), recorded AS (
    INSERT INTO __SCHEMA__.wh_perspective_evictions (stream_id, perspective_name, folded_through, evicted_at)
    SELECT r.stream_id, r.perspective_name, es.commit_sequence, NOW()
      FROM removed r
      JOIN __SCHEMA__.wh_event_store es ON es.event_id = r.last_event_id
     WHERE es.commit_sequence IS NOT NULL
    ON CONFLICT (stream_id, perspective_name) DO UPDATE
      SET folded_through = EXCLUDED.folded_through, evicted_at = EXCLUDED.evicted_at
  )
  SELECT count(*) INTO v_cursors FROM removed;

  DELETE FROM __SCHEMA__.wh_perspective_snapshots s
   USING (
     SELECT sn.stream_id, sn.perspective_name, sn.snapshot_event_id,
            ROW_NUMBER() OVER (
              -- 620 (#2463): the latest floor and the latest tip are kept apart, so a tip never costs the row its floor.
              PARTITION BY sn.stream_id, sn.perspective_name, sn.is_tip
              ORDER BY sn.snapshot_version DESC NULLS LAST, sn.sequence_number DESC) AS rn
       FROM __SCHEMA__.wh_perspective_snapshots sn
      WHERE sn.stream_id = ANY(p_row_ids)
        AND sn.perspective_name = ANY(v_names)) ranked
   WHERE ranked.rn > 1
     AND s.stream_id = ranked.stream_id
     AND s.perspective_name = ranked.perspective_name
     AND s.snapshot_event_id = ranked.snapshot_event_id;
  GET DIAGNOSTICS v_snapshots = ROW_COUNT;

  RETURN v_cursors + v_snapshots;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__._wh_evict_perspective_row_companions(TEXT, UUID[]) IS
  'Issue #1483: for rows just evicted from a perspective table, removes each folding perspective''s '
  'cursor and all but its latest snapshot for those streams. Called by every eviction path. 620 (#2463): the latest '
  'floor and the latest tip snapshot are each kept. 854 (#2726): each removed cursor leaves an eviction record. '
  '1353 (#3028): each evicted record of a model a collective has reached records its departure (an absence, kind 4).';

-- The return of a stream's records whose archive moved them out of their tables and has put them back (#3028 addendum
-- A.7, kind 2): each open absence returns at the event it left on (else the stream's last event, archived or stored),
-- and the cursor of each of the record's perspectives is flagged for the catch-up. A live cursor is flagged as a return flags it; one the
-- archive parked is flagged where it is parked (it names an archived event, which a live cursor cannot), and a perspective
-- resuming from it (wh_perspective_resume_cursors) rewinds first. A record its table dropped (kind 3) is made again by
-- its perspective's run, which records its return then (_wh_collective_return). Returns how many records returned.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs:ReturnArchived_ReturnsTheMovedRecords_AtTheLastArchivedEvent_WithTheParkedCursorFlaggedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H36_NewGenerationAppend_PendingAppliesFoldBeforeTheNewEventAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_return_archived(p_stream_id UUID)
RETURNS INTEGER AS $$
DECLARE
  v_event UUID;
  v_names TEXT[];
  v_absence RECORD;
  v_count INTEGER := 0;
BEGIN
  -- The stream's last event: still in the archive for a new generation, back in the hot store after a restore. A record
  -- returns at the event it left on, which is that event unless the absence recorded none.
  SELECT x.event_id INTO v_event FROM (
    (SELECT a.event_id, 0 AS pick FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id ORDER BY a.version DESC LIMIT 1)
    UNION ALL
    (SELECT e.event_id, 1 FROM __SCHEMA__.wh_event_store e WHERE e.stream_id = p_stream_id ORDER BY e.version DESC LIMIT 1)) x
  ORDER BY x.pick LIMIT 1;
  FOR v_absence IN
    UPDATE __SCHEMA__.wh_collective_absences a
    SET returned_mark = (SELECT COALESCE(max(e.commit_sequence), 0) FROM __SCHEMA__.wh_event_store e),
        return_event_id = COALESCE(a.left_event_id, v_event)
    WHERE a.row_id = p_stream_id AND a.returned_mark IS NULL AND a.kind = 2
      AND COALESCE(a.left_event_id, v_event) IS NOT NULL
    RETURNING a.model_name, a.return_event_id
  LOOP
    v_count := v_count + 1;
    SELECT array_agg(DISTINCT n.perspective_name) INTO v_names
    FROM __SCHEMA__.wh_perspective_registry r
    CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
    WHERE r.clr_type_name = v_absence.model_name;
    PERFORM __SCHEMA__._wh_collective_flag_return(p_stream_id, c.perspective_name, v_absence.return_event_id)
    FROM __SCHEMA__.wh_perspective_cursors c
    WHERE c.stream_id = p_stream_id AND c.perspective_name = ANY(v_names);
    UPDATE __SCHEMA__.wh_event_archive_cursors p
    SET cursor_row = p.cursor_row || jsonb_build_object(
          'status', COALESCE((p.cursor_row ->> 'status')::INTEGER, 0) | 32,  -- RewindRequired flag (1 << 5)
          'rewind_trigger_event_id', CASE
            WHEN COALESCE((p.cursor_row ->> 'status')::INTEGER, 0) & 32 <> 0 AND p.cursor_row ->> 'rewind_trigger_event_id' IS NOT NULL
              THEN p.cursor_row -> 'rewind_trigger_event_id'
            ELSE to_jsonb(v_absence.return_event_id) END,
          'rewind_flagged_at', NOW(),
          'rewind_first_flagged_at', COALESCE(NULLIF(p.cursor_row -> 'rewind_first_flagged_at', 'null'::jsonb), to_jsonb(NOW())),
          'catch_up_pending', TRUE)
    WHERE p.stream_id = p_stream_id AND p.perspective_name = ANY(v_names)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_cursors c
        WHERE c.stream_id = p.stream_id AND c.perspective_name = p.perspective_name);
  END LOOP;
  RETURN v_count;
END;
$$ LANGUAGE plpgsql;

-- _wh_start_new_generations: 299's, recording the return of the records the archive moved out of their tables once they
-- are back (#3028 addendum A.7, H36): the applies that passed them while away fold before the new generation's first
-- event.
-- <docs>fundamentals/events/archive-store#new-generation</docs>
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H36_NewGenerationAppend_PendingAppliesFoldBeforeTheNewEventAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_start_new_generations(p_stream_ids UUID[])
RETURNS INTEGER AS $$
DECLARE
  v_started UUID[];
  v_stream_id UUID;
BEGIN
  WITH started AS (
    UPDATE __SCHEMA__.wh_stream_lifecycle l
    SET state = 'Active'
    WHERE l.stream_id IN (SELECT g.new_generation_stream_id FROM __SCHEMA__._wh_new_generation_streams(p_stream_ids) g)
    RETURNING l.stream_id)
  SELECT COALESCE(array_agg(s.stream_id), ARRAY[]::UUID[]) INTO v_started FROM started s;

  -- 299 (#1739): a new generation continues the stream from where its perspectives stopped, so the rows the archive moved
  -- out of their tables are live again.
  FOREACH v_stream_id IN ARRAY v_started LOOP
    PERFORM __SCHEMA__._wh_restore_archived_stream_rows(v_stream_id);
    -- 1353 (#3028 A.7): and they have returned, so what passed them while away is caught up.
    PERFORM __SCHEMA__._wh_collective_return_archived(v_stream_id);
  END LOOP;
  RETURN cardinality(v_started);
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__._wh_start_new_generations(UUID[]) IS
  'Starts the new generation of each NewGeneration stream an append reaches (#1734): Active again, its archive kept as a '
  'prefix. 299: returns the perspective rows the archive moved out of their tables (#1739). Returns how many streams started one. '
  '1353 (#3028): records the return of those rows, so the collectives that passed them while away are caught up.';
