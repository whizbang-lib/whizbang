-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1052_AnEventAfterTheCursorInItsOriginsOrderIsAppliedWithoutARewind.sql
-- Date: 2026-12-07
-- Description: An event that comes after the cursor in its origin's order is applied without a rewind, whatever local
--              order the consumer stored it in (#2933).
--
--              A received stream's order is its events' origin positions (#2801): a replay deals each origin's events
--              into the places that origin holds, in the origin's order (ReplayEventOrder). Three checks judged a
--              pending event by a LOCAL key instead: the completion's straggler test and the batched completion's gate
--              (by stream version), and the worker's inversion detector (by local commit sequence). An event the
--              consumer stored before another but that its origin placed after it, pending while the other was
--              applied, was then rewound for, although applying it live is applying it in order.
--
--              The receive chain already judges a newcomer by the replay's rule from the cursor's origin marks (903,
--              913). This file names that rule once, for an event that is not new:
--
--                _wh_follows_origin_marks  whether an event comes after every applied event of its origin, read from the
--                                 cursor's marks: the chain's rule, strict (an applied event never follows itself), and
--                                 sound (true only where the marks prove it; a pending unpositioned event is placed by
--                                 positioned events the marks do not hold, so it is judged to follow only when nothing
--                                 applied of its origin carries a position or a version). Checked against the replay
--                                 itself (ReplayEventOrder) on random streams.
--                complete_perspective_cursor_work  903's copied whole: a pending row below the cursor is no straggler
--                                 when the cursor's event is of the row's origin and the row follows that origin's
--                                 applied events
--                update_perspective_cursors  903's copied whole: such a row does not hold the cursor before it; the marks
--                                 the write stores are read once, for the gate and the write
--                get_stream_events_with_origin_order  the drain fetch (902's get_stream_events_with_cursor_generation)
--                                 copied whole, with each row's verdict: the commit sequence of the cursor's event when
--                                 the row is below it and follows it in its origin's order, else null. The worker skips
--                                 a row only when that is the commit sequence its own cursor holds.
--
--              Why the cursor's event must be of the row's origin: a replay keeps local events, and the interleaving of
--              different origins, where they were stored. A row stored below a local event, or another origin's, that
--              the run applied comes before it in every replay, so it stays a straggler. With the cursor's event of the
--              row's origin, the row, following every applied event of that origin, is dealt into a place after it.
--
--              Rolling deploys: an older instance calls get_stream_events_with_cursor_generation, which is unchanged, and
--              judges by its local keys, so it rewinds where a newer one applies (the rewind is correct, only not
--              needed). The completion functions keep their signatures, so the database holds one definition of each for
--              every instance.
--
--                wh_perspective_cursors.at_event_id, at_origin, at_commit_sequence  the cursor's event as the completion
--                                 that placed it read it (none indexed); the fetch trusts them only while at_event_id is
--                                 last_event_id
--
--              Cost: the fetch reads the row's origin columns from the event-store row it already reads and the cursor's
--              event from the cursor row it already joins; the completions write three more columns in the cursor write
--              they already make, read from the event-store rows they already read, and read the marks their own write
--              returns. No statement, no read and no write is added.
--
--              Number 1052: the first of the range reserved for round 5B (1052 to 1069).
--
-- Reversal: reversible (the down file restores 903's completion functions and drops the fetch, the helper and the at_
--           columns, which are derived state)
-- Dependencies: 903 (the origin marks, complete_perspective_cursor_work, update_perspective_cursors), 913 (the version
--               marks), 902 (get_stream_events_with_cursor_generation, copied)
-- Objects: wh_perspective_cursors, _wh_follows_origin_marks, get_stream_events_with_origin_order,
--          complete_perspective_cursor_work, update_perspective_cursors
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- The cursor's event as the completion that placed the cursor on it read it: its id (the last_event_id it describes), its
-- origin and its commit sequence. Written in the statement that already writes the cursor; a writer that moves the cursor
-- without them leaves at_event_id naming another event, and the fetch then judges nothing.
ALTER TABLE __SCHEMA__.wh_perspective_cursors
  ADD COLUMN IF NOT EXISTS at_event_id UUID,
  ADD COLUMN IF NOT EXISTS at_origin UUID,
  ADD COLUMN IF NOT EXISTS at_commit_sequence BIGINT;

COMMENT ON COLUMN __SCHEMA__.wh_perspective_cursors.at_event_id IS
'1052 (#2933): the event at_origin and at_commit_sequence describe; they describe the cursor''s event only while this is '
'last_event_id. Written by the completion that placed the cursor, in the statement that writes it.';

-- ── _wh_follows_origin_marks: whether an event comes after every applied event of its origin, from the cursor's marks ──
-- Judged from a cursor's complete marks by the replay's rule (ReplayEventOrder, #2379, #2800), and sound: it answers true
-- only when the replay places the event after every applied event of its origin, whatever events of the origin are not
-- applied yet; where the marks cannot tell, it answers false, and the caller keeps today's rewind. False for a local
-- event (no origin), and for the event itself once applied (an equal mark).
--   A positioned event is placed among the positioned events by its position, so it follows when no applied position is
--   at or after its own (p), no applied version is at or after its own (w), and no applied unpositioned event's id sorts
--   above both its own and every applied positioned id (u, q: the receive chain's 903 test, which deals that event after
--   it).
--   An unpositioned event is placed by the positioned events around it, applied or not, which the marks do not hold. It
--   follows only when nothing applied of its origin carries a position or a version and every applied id sorts below its
--   own (i); a versioned one is never judged to follow.
-- The receive chain's straggler test (903, 913) is the same rule for a newcomer, without these two guards. One expression,
-- so the planner inlines it into the statement that calls it.
-- <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:TheFollowsRule_AgreesWithTheReplay_ForEveryPendingEventOfTheCursorsOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:TheFollowsRule_IsFalse_ForALocalEvent_AndForAnAppliedEventAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_follows_origin_marks(
  p_origin UUID,
  p_position BIGINT,
  p_origin_version BIGINT,
  p_event_id UUID,
  p_mark_origin UUID,
  p_mark_position BIGINT,
  p_mark_id UUID,
  p_mark_unpositioned_id UUID,
  p_mark_positioned_id UUID,
  p_mark_other_origins JSONB
) RETURNS BOOLEAN AS $$
  -- The origin's marks: the fixed columns for the stream's first origin, its entry in the map for any other; the version
  -- mark (w) is in the map for every origin (913).
  SELECT CASE
    WHEN p_origin IS NULL THEN FALSE
    WHEN p_position IS NULL THEN
      p_origin_version IS NULL
      AND (p_mark_other_origins -> (p_origin::TEXT) ->> 'w') IS NULL
      AND CASE WHEN p_mark_origin = p_origin THEN p_mark_position
               ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'p')::BIGINT END IS NULL
      AND NOT COALESCE(CASE WHEN p_mark_origin = p_origin THEN p_mark_id
                            ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'i')::UUID END >= p_event_id, FALSE)
    ELSE NOT (
      COALESCE(CASE WHEN p_mark_origin = p_origin THEN p_mark_position
                    ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'p')::BIGINT END >= p_position, FALSE)
      OR COALESCE((p_mark_other_origins -> (p_origin::TEXT) ->> 'w')::BIGINT >= p_origin_version, FALSE)
      OR COALESCE(
           CASE WHEN p_mark_origin = p_origin THEN p_mark_unpositioned_id
                ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'u')::UUID END > p_event_id
           AND (CASE WHEN p_mark_origin = p_origin THEN p_mark_unpositioned_id
                     ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'u')::UUID END
                  > CASE WHEN p_mark_origin = p_origin THEN p_mark_positioned_id
                         ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'q')::UUID END
                OR CASE WHEN p_mark_origin = p_origin THEN p_mark_positioned_id
                        ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'q')::UUID END IS NULL
                OR (p_mark_other_origins -> (p_origin::TEXT) ->> 'w') IS NOT NULL), FALSE))
  END
$$ LANGUAGE sql IMMUTABLE PARALLEL SAFE;

COMMENT ON FUNCTION __SCHEMA__._wh_follows_origin_marks(UUID, BIGINT, BIGINT, UUID, UUID, BIGINT, UUID, UUID, UUID, JSONB) IS
'1052 (#2933): whether an event comes after every applied event of its origin, from a cursor''s complete origin marks by '
'the replay''s rule, answering true only where the marks prove it; false for a local event and for the event once applied.';

-- ── get_stream_events_with_origin_order: 902's get_stream_events_with_cursor_generation copied whole, with each row's verdict ──
SELECT __SCHEMA__.drop_all_overloads('get_stream_events_with_origin_order');

-- <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:TheDrainFetch_CarriesEachRowsCursorGeneration_AndNoneForAPairWithoutACursorAsync</tests>
-- <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:TheDrainFetch_NamesTheCursorsSequence_ForARowBelowItThatFollowsItInItsOriginsOrder_AndNoneOtherwiseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.InversionByOriginPosition.cs:AnEventAfterTheCursorByOriginPosition_StoredWithALowerLocalSequence_IsAppliedWithoutARewindAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.get_stream_events_with_origin_order(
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
  out_cursor_generation BIGINT,
  out_follows_cursor_at BIGINT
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
    CASE WHEN pc.stream_id IS NOT NULL THEN COALESCE(pc.generation, 0) END,
    -- 1052 (#2933): the commit sequence of the cursor's event when this row is below it by commit sequence yet follows it
    -- in the stream's order: the cursor's event is of the row's origin, and the row follows every applied event of that
    -- origin by the cursor's complete marks. Null otherwise. Read from the cursor row the statement already joins (its
    -- at_ columns, written with the cursor), so no row reads anything more.
    CASE WHEN pc.at_event_id = pc.last_event_id
              AND pc.at_origin = es.origin_service_id
              AND pc.at_commit_sequence > es.commit_sequence
              AND COALESCE(pc.marks_complete, FALSE)
              AND __SCHEMA__._wh_follows_origin_marks(es.origin_service_id, es.origin_commit_sequence,
                    es.origin_stream_version, es.event_id, pc.mark_origin, pc.mark_position, pc.mark_id,
                    pc.mark_unpositioned_id, pc.mark_positioned_id, pc.mark_other_origins)
         THEN pc.at_commit_sequence
    END
  FROM __SCHEMA__.wh_perspective_events pe
  -- 536: the event by its key, one probe per work row.
  CROSS JOIN LATERAL (
    -- 1052 (#2933): and its origin columns, from the same row.
    SELECT s.event_id, s.stream_id, s.event_type, s.scope, s.commit_sequence, s.version,
           s.origin_service_id, s.origin_commit_sequence, s.origin_stream_version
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
COMMENT ON FUNCTION __SCHEMA__.get_stream_events_with_origin_order(UUID, UUID[], TIMESTAMPTZ, INTEGER) IS
'1052 (#2933): get_stream_events_with_cursor_generation (902) copied whole, with each row''s verdict against its cursor: '
'the cursor event''s commit sequence when the row is below it yet follows it in its origin''s order, else null. A new '
'name, because a function''s result never changes under its name (454).';


-- ── complete_perspective_cursor_work: last word 903, copied whole; 1052: a row that follows the cursor in its origin's order is no straggler ──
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
-- <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:AnInstantCompletion_APendingRowBelowTheCursorThatFollowsItInItsOriginsOrder_IsNoStragglerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:AnInstantCompletion_APendingRowBeforeAnAppliedEventOfItsOrigin_IsAStragglerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:AnInstantCompletion_APendingRowBelowACursorOnAnotherOrigin_IsAStragglerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.InversionByOriginPosition.cs:AnEventAfterTheCursorByOriginPosition_StoredWithALowerLocalSequence_IsAppliedWithoutARewindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.InversionByOriginPosition.cs:AnEventBeforeTheCursorByOriginPosition_StoredWithALowerLocalSequence_IsRewoundAsync</tests>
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
'1052 (#2933): a pending row below the cursor that follows it in its origin''s order (the cursor''s event is of its '
'origin, and the row follows that origin''s applied events by the marks) is no straggler. '
'903 (#2788): writes the origin marks of what the run applied (a rewind recomputes them, complete). 902 (#2788): with p_generation, a run that read an older cursor generation than the stored one leaves the cursor as it is (a writer asked for a rewind meanwhile) and marks only its events processed. #2366: records a perspective run on its cursor in the stream''s one order (version): never moved back, the replay frontier stored and never lowered, the rewind flag cleared only at or past its trigger or once a replay read it, and a straggler detected by version, never one a replay read. Marks only the reported events processed.';


-- ── update_perspective_cursors: last word 903, copied whole; 1052: a row that follows the candidate in its origin's order holds no cursor ──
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
-- <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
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
        status = CASE WHEN p.is_complete THEN 2 ELSE pc.status END,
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

COMMENT ON FUNCTION __SCHEMA__.update_perspective_cursors(JSONB, BOOLEAN) IS
'#1363: persists each stream perspective cursor at the latest of the reported event and any processed rows still '
'present, never past the first unprocessed event and never moved back: created when missing, advanced otherwise. '
'Status is 2 for every reported pair with no unprocessed work left. #2366: stores the highest replay frontier reported. '
'531 (#2432): a pending row of an event the completion reports applied (LastEventId, ProcessedEventIds) is no gap and '
'no unfinished work, so a cursor flushed before its rows still moves. 902 (#2788): a pair whose runs read an older '
'cursor generation (Generation) than the stored one is left as it is, flag and position included. 903 (#2788): writes the '
'origin marks of what the runs applied, merged; a rewind''s (ReplayedThroughCommitSequence) recomputed and complete. '
'1052 (#2933): an unprocessed row that follows the candidate in its origin''s order (the candidate is of its origin, and '
'the row follows that origin''s applied events by the marks) does not hold the cursor before it.';
