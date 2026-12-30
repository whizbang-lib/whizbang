-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1740_AFrameworkStreamOfReapedPointersLeavesWhole.sql
-- Date: 2026-12-27
-- Description: A stream of the framework's own ephemeral events leaves the store whole once its pointers are past the
--              retention (#3354).
--
--              The prune never removed the newest pointer of a stream. The framework writes each occurrence of its own
--              ephemeral events to a stream of its own (a rewind's two events share one; a rebuild's, a run request's, a
--              checkpoint and a manifest stand alone), so one pointer per occurrence was the newest of its stream and
--              stayed for good: 4.8 million of 14.1 million events in one store.
--
--              The newest pointer of an APPLICATION stream still stays, whatever its age. It is what the stream's next
--              version is numbered from, and a receiver orders an origin's events of a stream by the origin's versions: a
--              stream numbered from 1 again would place its next event before the ones a cursor there already applied.
--              Only the types of __EPHEMERAL_OWN_STREAM_TYPES__ (constants.txt), whose streams nothing appends to
--              after the occurrence, give up their last pointer, and only when nothing rests on the stream
--              (_wh_ephemeral_stream_leaves_whole) and the pointer does not hold a lane's highest position.
--
--              The whole rule is judged by the two ends of the stream and by keyed probes, never by reading the stream
--              (#3349). The stream's fold watermark goes with it.
--
--              One call is one short transaction. It reads one batch of pointers (default 1000, was 50000), judges each, removes
--              those that may go and leaves its place, so its work depends on the batch and never on how many pointers wait
--              or stay. The LIMIT was on the pointers that pass the rule, so a store whose pointers mostly stay had every
--              one of them read on every call; and a statement that long holds one of the few server connections a service
--              has behind its pooler (#3349). A cycle repeats calls until its budget is spent (the maintenance worker).
--
--              Every call moves its place past the pointers it read, whether they went or stayed, so a drain ends whatever
--              the batch size and however many pointers are kept.
--
--              wh_pending_reclamation counts by the same rule.
--
-- Reversal: reversible (the prune goes back to its 596 definition, the pending count to its 1006 one)
-- Dependencies: 596 (prune_ancient_ephemeral_pointers), 1006 (wh_pending_reclamation), 113 (wh_apply_fold_watermarks),
--               260 (wh_stream_lifecycle), 180 (wh_stream_purge_markers)
-- Objects: _wh_ephemeral_stream_leaves_whole, _wh_fold_apply_paths_within, prune_ancient_ephemeral_pointers, wh_pending_reclamation
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- Whether the last pointer of an ephemeral stream may go, and the stream with it: it is the stream's only event, it has its
-- commit sequence, and nothing names the event or the stream. The caller has checked its type, its age and its body.
-- plpgsql, so each test is a keyed probe under a plan of its own, whatever the caller's plan is.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/events/ephemeral-events#a-framework-stream-leaves-whole</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_AFrameworkStreamSomethingRestsOn_KeepsItsNewestPointerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_AFrameworkEventStillInTheOutboxOrTheInbox_KeepsItsPointerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_AFrameworkStreamWithADurableEventBelow_KeepsItsNewestPointerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_AHugeFrameworkStream_IsNotReadInFullToJudgeItsNewestPointerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_ephemeral_stream_leaves_whole(p_event_id UUID, p_stream_id UUID)
RETURNS BOOLEAN
LANGUAGE plpgsql
STABLE
-- Called once per pointer, so its plan is kept, also under a caller that keeps none.
SET plan_cache_mode = auto
AS $$
BEGIN
  RETURN
    -- The two ends of the stream are this event: one probe of (stream_id, version) each, however long the stream is.
    p_event_id = (SELECT es.event_id FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id ORDER BY es.version LIMIT 1)
    AND p_event_id = (SELECT es.event_id FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id ORDER BY es.version DESC LIMIT 1)
    AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = p_event_id AND es.commit_sequence IS NOT NULL)
    -- No perspective knows the stream: not a cursor, wherever it rests, nor a snapshot, nor work, done or not.
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_cursors c WHERE c.stream_id = p_stream_id)
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_snapshots s WHERE s.stream_id = p_stream_id)
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_events pe WHERE pe.event_id = p_event_id)
    -- The message has left both queues.
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_outbox o WHERE o.message_id = p_event_id)
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_inbox i WHERE i.message_id = p_event_id)
    -- The lifecycle ledger holds only streams that had a durable event, and a purge marker is read beside its stream.
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = p_stream_id)
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_stream_purge_markers m WHERE m.stream_id = p_stream_id);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_ephemeral_stream_leaves_whole(UUID, UUID) IS
  '1740 (#3354): whether the event is the only one of its stream, stamped, with no cursor, snapshot, perspective work, queued '
  'message, lifecycle row or purge marker beside it, so an ephemeral stream may leave the store whole. Keyed probes only.';

-- ---------------------------------------------------------------------------------------------
-- fold_stream_apply_paths (113) for a caller that may read no stream in full: the same fold of the same streams, over each
-- stream's first p_max_events events. A longer stream's path ends in '...', so the census never states a part as the whole.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/events/ephemeral-events#pruning-ancient-pointers</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:FoldWithin_AStreamInsideTheBound_FoldsAsTheWholeFoldDoes_AndALongerOneSaysItIsCutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:OneCall_ReadsNoMoreThanItsBatchAllows_WhateverWaits_OrStays_OrHowLongAStreamIsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_fold_apply_paths_within(p_stream_ids UUID[], p_max_events INTEGER)
RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
  WITH read AS MATERIALIZED (
    SELECT t.stream_id, e.version, e.event_type, e.created_at,
           ROW_NUMBER() OVER (PARTITION BY t.stream_id ORDER BY e.version) AS position
    FROM (SELECT DISTINCT u.stream_id FROM unnest(p_stream_ids) AS u(stream_id)) t
    CROSS JOIN LATERAL (
      SELECT es.version, es.event_type, es.created_at
      FROM __SCHEMA__.wh_event_store es
      WHERE es.stream_id = t.stream_id
      ORDER BY es.version
      LIMIT p_max_events + 1) e
    WHERE (SELECT w.stream_id FROM __SCHEMA__.wh_apply_fold_watermarks w WHERE w.stream_id = t.stream_id) IS NULL
  ),
  runs AS (
    SELECT r.stream_id, r.version, r.event_type, r.created_at,
           CASE WHEN lag(r.event_type) OVER (PARTITION BY r.stream_id ORDER BY r.version)
                     IS DISTINCT FROM r.event_type THEN 1 ELSE 0 END AS run_break
    FROM read r
    WHERE r.position <= p_max_events
  ),
  grouped AS (
    SELECT x.stream_id, x.event_type, x.created_at,
           SUM(x.run_break) OVER (PARTITION BY x.stream_id ORDER BY x.version) AS run_no
    FROM runs x
  ),
  collapsed AS (
    SELECT g.stream_id, g.run_no,
           CASE WHEN COUNT(*) > 1 THEN MIN(g.event_type) || '+' ELSE MIN(g.event_type) END AS element,
           MAX(g.created_at) AS last_at
    FROM grouped g
    GROUP BY g.stream_id, g.run_no
  ),
  paths AS (
    SELECT c.stream_id,
           array_agg(c.element::TEXT ORDER BY c.run_no)
             || CASE WHEN c.stream_id IN (SELECT r.stream_id FROM read r WHERE r.position > p_max_events)
                     THEN ARRAY['...'] ELSE '{}'::TEXT[] END AS path,
           MAX(c.last_at) AS head_at
    FROM collapsed c
    GROUP BY c.stream_id
  ),
  marked AS (
    INSERT INTO __SCHEMA__.wh_apply_fold_watermarks (stream_id)
    SELECT p.stream_id FROM paths p
    ON CONFLICT (stream_id) DO NOTHING
    RETURNING stream_id
  )
  INSERT INTO __SCHEMA__.wh_apply_paths AS ap (path, stream_count, first_seen, last_seen)
  SELECT p.path, COUNT(*), MIN(p.head_at), MAX(p.head_at)
  FROM paths p
  JOIN marked m ON m.stream_id = p.stream_id
  GROUP BY p.path
  ON CONFLICT (path) DO UPDATE SET
    stream_count = ap.stream_count + EXCLUDED.stream_count,
    first_seen = LEAST(ap.first_seen, EXCLUDED.first_seen),
    last_seen = GREATEST(ap.last_seen, EXCLUDED.last_seen);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_fold_apply_paths_within(UUID[], INTEGER) IS
  '1740 (#3354): folds the streams not yet folded into wh_apply_paths and watermarks them, as fold_stream_apply_paths does, '
  'reading at most p_max_events + 1 events of each; a longer stream''s path ends in ''...''.';

-- ---------------------------------------------------------------------------------------------
-- prune_ancient_ephemeral_pointers, last word 596_APrunedPointerIsNeverOneACursorRestsOn.sql, copied whole, with the last
-- pointer of a framework stream.
-- It plans every statement afresh: each runs a few times a call, over tables that grow and shrink between calls, and a plan
-- kept from when the fold watermarks were empty joined a batch to them without a key.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/events/ephemeral-events#pruning-ancient-pointers</docs>
-- <docs>fundamentals/events/ephemeral-events#a-framework-stream-leaves-whole</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralPointerPruneSqlTests.cs:Prune_APointerACursorRestsOn_IsKept_AndTheRestOfTheBatchPrunesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralPointerPruneSqlTests.cs:Prune_APointerASnapshotRestsOn_IsKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralPointerPruneSqlTests.cs:Prune_KeepsNewestPointerPerStream_PrunesOlderReapedEphemeralPointersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralPointerPruneSqlTests.cs:Prune_ABacklogLargerThanABatch_DrainsOverSuccessiveCalls_ThenWaitsForTheIntervalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralPointerPruneSqlTests.cs:Prune_PointersThatDoNotQualify_StayWhileTheBacklogDrainsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_AOneEventFrameworkStream_PastTheRetention_LeavesWholeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_ATwoEventFrameworkStream_LeavesWholeInOneCallAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_AnApplicationStream_KeepsItsNewestPointer_AndItsNextVersionContinuesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_ThePointerHoldingTheLocalHead_StaysUntilALaterEventSettlesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_ThePointerHoldingAnOriginsHead_StaysUntilALaterEventOfThatOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_AWholeStream_LeavesNoRowBehindInAnyTableKeyedByStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_AnyBatchSize_WithAHeldHeadFirst_AndPointersThatStay_EndsItsDrainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:OneCall_ReadsNoMoreThanItsBatchAllows_WhateverWaits_OrStays_OrHowLongAStreamIsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Prune_WhileAnotherCallHoldsTheClaim_LeavesAtOnce_AndTheDrainGoesOnFromItsPlaceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceEphemeralStreamPruneTests.cs:TheTwoSidesPruneWholeStreamsAtDifferentTimes_AndThePairStaysConvergedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.prune_ancient_ephemeral_pointers()
RETURNS TABLE(rows_pruned BIGINT, status TEXT) AS $$
DECLARE
  -- 1740: an event this old has settled whatever the integrity settle window (minutes) is.
  c_settled CONSTANT INTERVAL := INTERVAL '1 hour';
  -- 1740: the positions above a lane's candidate one call looks at for a settled event, and the events of a stream it folds.
  c_head_probe CONSTANT INTEGER := 1000;
  c_fold_events CONSTANT INTEGER := 1000;
  v_enabled BOOLEAN;
  v_debug BOOLEAN;
  v_retention_days INTEGER;
  v_dedup_days INTEGER;
  v_interval_days INTEGER;
  v_horizon_days INTEGER;
  v_batch_size INTEGER;   -- 442
  v_previous TEXT;        -- 442: when the last drain ended
  v_ids UUID[];           -- 442: this call's batch
  v_fold_targets UUID[];
  v_last UUID[];          -- 1740: the pointers of the batch that are the last of their stream
  v_gone UUID[];          -- 1740: the streams that left whole
  v_held UUID[];          -- 1740: last pointers kept because they hold a lane's highest position
  v_total BIGINT := 0;    -- 1740: the pointers the call removed
  v_resume TEXT;          -- 1740: the place the drain's last call left
  v_after_at TIMESTAMPTZ; -- 1740: the last pointer read, as idx_event_store_ephemeral_reap orders them
  v_after_id UUID;
BEGIN
  -- Opt-in gate. Pruning append-only pointers is a deliberate storage-economy choice; off by default.
  SELECT COALESCE(
    (SELECT setting_value::BOOLEAN FROM __SCHEMA__.wh_settings WHERE setting_key = 'ephemeral_deep_maintenance_enabled'),
    FALSE) INTO v_enabled;
  IF NOT v_enabled THEN
    RETURN QUERY SELECT 0::BIGINT, 'disabled'::TEXT;
    RETURN;
  END IF;

  -- debug_mode retains forensic rows: the reaper (073) and completed-message purges honor it, so must this.
  SELECT COALESCE(
    (SELECT setting_value::BOOLEAN FROM __SCHEMA__.wh_settings WHERE setting_key = 'debug_mode'),
    FALSE) INTO v_debug;
  IF v_debug THEN
    RETURN QUERY SELECT 0::BIGINT, 'skipped (debug_mode=true)'::TEXT;
    RETURN;
  END IF;

  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'ephemeral_pointer_prune_interval_days'),
    30) INTO v_interval_days;
  -- 442 (#2327): the pointers one call reads. 1740 (#3354): 1000 when nothing sets it, so a call is short everywhere,
  -- an instance that still calls once a cycle included.
  SELECT GREATEST(COALESCE(
    (SELECT CASE WHEN btrim(setting_value) ~ '^[0-9]{1,9}$' THEN btrim(setting_value)::INTEGER END
     FROM __SCHEMA__.wh_settings WHERE setting_key = 'ephemeral_pointer_prune_batch_size'), 1000), 1)
    INTO v_batch_size;

  -- Self-gate (multi-pod safe). 1740 (#3354): the row lock on the watermark is the claim, held for this one short call. An
  -- instance that finds it taken leaves at once, holding nothing, rather than wait for it on a connection. The watermark
  -- moves only when a drain ends, so while one is under way every call of any instance is due, and goes on from the place
  -- the last one left; a call that fails rolls back its removals and its place together.
  SELECT s.setting_value INTO v_previous
  FROM __SCHEMA__.wh_settings s
  WHERE s.setting_key = 'ephemeral_pointer_prune_last_run'
  FOR UPDATE SKIP LOCKED;
  IF NOT FOUND AND EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'ephemeral_pointer_prune_last_run') THEN
    RETURN QUERY SELECT 0::BIGINT, 'running on another instance'::TEXT;
    RETURN;
  END IF;
  IF v_previous IS NULL OR v_previous::TIMESTAMPTZ >= NOW() - (v_interval_days * INTERVAL '1 day') THEN
    RETURN QUERY SELECT 0::BIGINT, 'not due'::TEXT;
    RETURN;
  END IF;

  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'ephemeral_pointer_retention_days'),
    90) INTO v_retention_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'dedup_retention_days'),
    30) INTO v_dedup_days;
  -- Safety floor: the horizon can NEVER be shorter than the dedup window; a still-deduped redelivery must never find
  -- its pointer already gone.
  v_horizon_days := GREATEST(v_retention_days, v_dedup_days);

  -- 1740 (#3354): the call reads one batch of pointers, oldest first, from the place the last call left, and tests only what
  -- it read. The tests are not index conditions, so a LIMIT on the pointers that pass them read every pointer past the
  -- horizon when few did (3.9 million, each with a MAX(version) probe, to remove none).
  SELECT s.setting_value INTO v_resume FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'ephemeral_pointer_prune_resume_after';
  v_after_at := COALESCE(NULLIF(split_part(v_resume, '|', 1), '')::TIMESTAMPTZ, '-infinity'::TIMESTAMPTZ);
  v_after_id := COALESCE(NULLIF(split_part(v_resume, '|', 2), '')::UUID, __EMPTY_UUID__::UUID);

  -- 442 (#2327): this call's batch, oldest first through idx_event_store_ephemeral_reap (created_at leads it), under
  -- the prune's own rule: ephemeral, past the horizon, body already reaped, no pending perspective work, and not the
  -- newest pointer of its stream, which the stream's next version is numbered from. 1740 (#3354): or the only pointer
  -- of a stream nothing will append to again and nothing rests on. Each test is a scalar subquery, so it is a probe by
  -- key per pointer read, never a join the planner may answer by reading a whole table.
  WITH walked AS MATERIALIZED (
    SELECT es.event_id, es.stream_id, es.event_type, es.version, es.created_at
    FROM __SCHEMA__.wh_event_store es
    WHERE (es.flags & 8) = 8
      AND es.created_at < NOW() - (v_horizon_days * INTERVAL '1 day')
      AND (es.created_at, es.event_id) > (v_after_at, v_after_id)
    ORDER BY es.created_at, es.event_id
    LIMIT v_batch_size
  ),
  picked AS (
    SELECT w.event_id, w.stream_id, n.is_last
    FROM walked w
    CROSS JOIN LATERAL (
      SELECT w.version = (SELECT MAX(es2.version) FROM __SCHEMA__.wh_event_store es2 WHERE es2.stream_id = w.stream_id) AS is_last
      OFFSET 0) n
    WHERE (NOT n.is_last
           OR (split_part(w.event_type, ',', 1) = ANY(__EPHEMERAL_OWN_STREAM_TYPES__)
               AND __SCHEMA__._wh_ephemeral_stream_leaves_whole(w.event_id, w.stream_id)))
      AND (SELECT eb.event_id FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = w.event_id) IS NULL
      AND (SELECT pe.event_id FROM __SCHEMA__.wh_perspective_events pe
           WHERE pe.event_id = w.event_id AND pe.processed_at IS NULL LIMIT 1) IS NULL
      -- 596 (#2574): no cursor rests on it. A cursor names the last event ITS perspective applied, which is often not the
      -- stream's newest pointer, and fk_perspective_cursors_event is RESTRICT on the EF Core schema: one such pointer in
      -- the batch failed the whole call, rolled back the watermark claim with it, and the prune failed on every cycle.
      AND (SELECT c.last_event_id FROM __SCHEMA__.wh_perspective_cursors c
           WHERE c.stream_id = w.stream_id AND c.last_event_id = w.event_id LIMIT 1) IS NULL
      -- 596 (#2574): no snapshot rests on it either: a rewind restores a snapshot and moves the cursor onto its event.
      AND (SELECT s.snapshot_event_id FROM __SCHEMA__.wh_perspective_snapshots s
           WHERE s.stream_id = w.stream_id AND s.snapshot_event_id = w.event_id LIMIT 1) IS NULL
  )
  SELECT COALESCE((SELECT w.created_at FROM walked w ORDER BY w.created_at DESC, w.event_id DESC LIMIT 1), v_after_at),
         COALESCE((SELECT w.event_id FROM walked w ORDER BY w.created_at DESC, w.event_id DESC LIMIT 1), v_after_id),
         COALESCE(array_agg(p.event_id) FILTER (WHERE NOT p.is_last), '{}'),
         COALESCE(array_agg(DISTINCT p.stream_id) FILTER (WHERE NOT p.is_last), '{}'),
         COALESCE(array_agg(p.event_id) FILTER (WHERE p.is_last), '{}')
    INTO v_after_at, v_after_id, v_ids, v_fold_targets, v_last
  FROM picked p;

  -- Fold-before-discard: the streams about to lose pointers fold their path first. Watermark-aware, so a stream folded
  -- earlier (a close, a settled fold) costs one probe. 1740: each stream's first c_fold_events events at most, since a stream
  -- of a hundred thousand events would otherwise be read whole here.
  PERFORM __SCHEMA__._wh_fold_apply_paths_within(v_fold_targets, c_fold_events);

  DELETE FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(v_ids)
    -- 1740: written apart from idx_event_store_ephemeral_reap's own predicate, which let the planner find the batch by walking
    -- that whole index: the key finds it.
    AND (es.flags & 8) <> 0
    AND (SELECT eb.event_id FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = es.event_id) IS NULL
    AND (SELECT pe.event_id FROM __SCHEMA__.wh_perspective_events pe
         WHERE pe.event_id = es.event_id AND pe.processed_at IS NULL LIMIT 1) IS NULL
    -- 596 (#2574): read again at the delete, so a cursor or snapshot that came to rest on a pointer after the batch was
    -- chosen keeps it instead of failing the statement.
    AND (SELECT c.last_event_id FROM __SCHEMA__.wh_perspective_cursors c
         WHERE c.stream_id = es.stream_id AND c.last_event_id = es.event_id LIMIT 1) IS NULL
    AND (SELECT s.snapshot_event_id FROM __SCHEMA__.wh_perspective_snapshots s
         WHERE s.stream_id = es.stream_id AND s.snapshot_event_id = es.event_id LIMIT 1) IS NULL;
  GET DIAGNOSTICS v_total = ROW_COUNT;

  -- 1740 (#3354): a last pointer that is now alone on its stream (a rewind's completion, its start just removed) goes in the
  -- same call, not an interval later: the newest pointer of each stream shortened above, by one probe of its key each.
  SELECT v_last || COALESCE(array_agg(c.event_id), '{}') INTO v_last
  FROM (
    SELECT es.event_id
    FROM unnest(v_fold_targets) AS t(stream_id)
    CROSS JOIN LATERAL (
      SELECT n.event_id, n.stream_id, n.event_type, n.flags, n.created_at
      FROM __SCHEMA__.wh_event_store n
      WHERE n.stream_id = t.stream_id
      ORDER BY n.version DESC
      LIMIT 1) es
    WHERE (es.flags & 8) = 8
      AND es.created_at < NOW() - (v_horizon_days * INTERVAL '1 day')
      AND (SELECT eb.event_id FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = es.event_id) IS NULL
      AND split_part(es.event_type, ',', 1) = ANY(__EPHEMERAL_OWN_STREAM_TYPES__)
      AND __SCHEMA__._wh_ephemeral_stream_leaves_whole(es.event_id, es.stream_id)
  ) c;

  -- 1740 (#3354): the highest position of a lane outlives its pointer. An ephemeral event is in no digest, but its row can
  -- be the one that holds the store's highest commit sequence, the local lane's, or an origin's: what an origin answers as
  -- its settled maximum, what a checkpoint starts from, and what a lane's next epoch closes by. Each is judged once per
  -- call, at the batch's highest: when none of the next c_head_probe events above it has settled, the last pointer holding
  -- it stays. The bound keeps the probe short in a lane whose next event is far above; that pointer is then kept as well.
  WITH chosen AS (
    SELECT es.event_id, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_last)
  ),
  lanes AS (
    SELECT c.origin_service_id AS origin, MAX(c.commit_sequence) AS store_pos, MAX(c.origin_commit_sequence) AS origin_pos
    FROM chosen c
    GROUP BY c.origin_service_id
  ),
  heads AS (
    -- The store's head, whatever the lane.
    SELECT l.store_pos AS store_pos, NULL::UUID AS origin, NULL::BIGINT AS origin_pos
    FROM (SELECT MAX(x.store_pos) AS store_pos FROM lanes x) l
    WHERE NOT EXISTS (
      SELECT 1 FROM (
        SELECT h.created_at FROM __SCHEMA__.wh_event_store h
        WHERE h.commit_sequence > l.store_pos
        ORDER BY h.commit_sequence LIMIT c_head_probe) n
      WHERE n.created_at < NOW() - c_settled)
    UNION ALL
    -- The local lane's.
    SELECT l.store_pos, NULL, NULL
    FROM lanes l
    WHERE l.origin IS NULL
      AND NOT EXISTS (
        SELECT 1 FROM (
          SELECT h.created_at, h.origin_service_id FROM __SCHEMA__.wh_event_store h
          WHERE h.commit_sequence > l.store_pos
          ORDER BY h.commit_sequence LIMIT c_head_probe) n
        WHERE n.origin_service_id IS NULL AND n.created_at < NOW() - c_settled)
    UNION ALL
    -- Each origin's.
    SELECT NULL, l.origin, l.origin_pos
    FROM lanes l
    WHERE l.origin IS NOT NULL AND l.origin_pos IS NOT NULL
      AND NOT EXISTS (
        SELECT 1 FROM (
          SELECT h.created_at FROM __SCHEMA__.wh_event_store h
          WHERE h.origin_service_id = l.origin AND h.origin_commit_sequence > l.origin_pos
          ORDER BY h.origin_commit_sequence LIMIT c_head_probe) n
        WHERE n.created_at < NOW() - c_settled)
  )
  SELECT COALESCE(array_agg(DISTINCT c.event_id), '{}') INTO v_held
  FROM chosen c
  JOIN heads t ON c.commit_sequence = t.store_pos
    OR (c.origin_service_id = t.origin AND c.origin_commit_sequence = t.origin_pos);

  -- 1740 (#3354): the streams that leave whole. Every test is read again at the delete. Each is one event long, so its path is
  -- its type: the row that is removed folds it, unless the stream is watermarked as folded already.
  WITH gone AS (
    DELETE FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_last)
      AND es.event_id <> ALL(v_held)
      AND (es.flags & 8) <> 0   -- by the key, as above
      AND (SELECT eb.event_id FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = es.event_id) IS NULL
      AND __SCHEMA__._wh_ephemeral_stream_leaves_whole(es.event_id, es.stream_id)
    RETURNING es.stream_id, es.event_type, es.created_at
  ),
  folded AS (
    INSERT INTO __SCHEMA__.wh_apply_paths AS ap (path, stream_count, first_seen, last_seen)
    SELECT ARRAY[g.event_type::TEXT], count(*), MIN(g.created_at), MAX(g.created_at)
    FROM gone g
    WHERE (SELECT w.stream_id FROM __SCHEMA__.wh_apply_fold_watermarks w WHERE w.stream_id = g.stream_id) IS NULL
    GROUP BY g.event_type
    ORDER BY g.event_type
    ON CONFLICT (path) DO UPDATE SET
      stream_count = ap.stream_count + EXCLUDED.stream_count,
      first_seen = LEAST(ap.first_seen, EXCLUDED.first_seen),
      last_seen = GREATEST(ap.last_seen, EXCLUDED.last_seen)
  )
  SELECT COALESCE(array_agg(g.stream_id), '{}') INTO v_gone FROM gone g;
  v_total := v_total + cardinality(v_gone);

  -- 1740 (#3354): the fold watermark is the one companion row such a stream has, and goes with it.
  DELETE FROM __SCHEMA__.wh_apply_fold_watermarks w WHERE w.stream_id = ANY(v_gone);

  -- 1740 (#3354): the call's place is the last pointer it read, whether that one went or stayed, so every call moves on and a
  -- drain ends whatever stays: a pointer held for its position, or one that comes to qualify behind the place, is the next
  -- drain's. While a pointer past the horizon lies beyond the place the watermark stays where it was, and the next call is
  -- due at once; the call that reaches the horizon ends the drain, and the interval runs from there.
  IF EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store es
      WHERE (es.flags & 8) = 8
        AND es.created_at < NOW() - (v_horizon_days * INTERVAL '1 day')
        AND (es.created_at, es.event_id) > (v_after_at, v_after_id)) THEN
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description)
    VALUES ('ephemeral_pointer_prune_resume_after', v_after_at::TEXT || '|' || v_after_id::TEXT, 'string',
            'The last pointer the ephemeral pointer prune read; its drain goes on after it (1740, #3354). Do not edit manually.')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value, updated_at = NOW();
    RETURN QUERY SELECT v_total, 'ok (more due, next cycle)'::TEXT;
    RETURN;
  END IF;

  DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'ephemeral_pointer_prune_resume_after';
  UPDATE __SCHEMA__.wh_settings SET setting_value = NOW()::TEXT WHERE setting_key = 'ephemeral_pointer_prune_last_run';
  RETURN QUERY SELECT v_total, 'ok'::TEXT;
END;
$$ LANGUAGE plpgsql SET plan_cache_mode = force_custom_plan;

COMMENT ON FUNCTION __SCHEMA__.prune_ancient_ephemeral_pointers() IS
  'Opt-in (ephemeral_deep_maintenance_enabled) prune of ancient ephemeral pointers: body reaped, past the horizon, no '
  'pending perspective work, never the newest pointer of a stream an application may append to, never one a cursor or a '
  'snapshot rests on (596, #2574); folds each stream first. 1740 (#3354): a stream of the framework''s own that nothing rests '
  'on leaves whole, except a pointer that holds a lane''s highest position. One call is one short transaction: it reads at most '
  'ephemeral_pointer_prune_batch_size pointers (default 1000), oldest first, leaves its place in '
  'ephemeral_pointer_prune_resume_after and answers ''ok (more due, next cycle)'' until it reaches the horizon; then '
  'ephemeral_pointer_prune_interval_days run. A call that finds another at work answers at once.';

-- ---------------------------------------------------------------------------------------------
-- wh_pending_reclamation, last word 1006_APendingCountReadsAtMostItsCap.sql, copied whole, with the pointer prune's count
-- under the rule above.
-- ---------------------------------------------------------------------------------------------
-- Counted (each predicate copied from the task, each served by the index named):
--   purge_completed_perspective_events  processed_at IS NOT NULL (idx_perspective_events_processed, 031)
--   purge_old_deduplication             first_seen_at past dedup_retention_days (idx_message_dedup_first_seen)
--   purge_instance_evictions            evicted_at past instance_eviction_retention_hours (idx_instance_evictions_evicted_at)
--   prune_collective_ordering_heads     updated_at past collective_ordering_head_retention_days
--                                       (idx_collective_ordering_heads_updated_at)
--   purge_idle_routes                   last_seen past route_idle_days (idx_routes_last_seen)
--   prune_ancient_ephemeral_pointers    442 (#2327): the pointers the opt-in prune would remove once due, under its own
--                                       rule (idx_event_store_ephemeral_reap, created_at past the horizon); nothing
--                                       while the prune is disabled, under debug_mode, or (1006, #2912) not due; and
--                                       (1006) among at most p_cap + 1 pointers read, capped when the read stopped there
--   convert_audit_record_bodies         444 (#2326): the audit records the body conversion has yet to read, from its
--                                       walk's stored progress (wh_type_history_walks, operation audit-body); 0 once
--                                       its walk is complete
--   convert_metadata_history            441 (#2322): the event rows the historical metadata conversion has yet to read,
--                                       past its cursor (the wh_event_body key); 0 once the conversion is complete,
--                                       nothing while it is skipped (debug mode, switched off, or the Full form)
-- Not counted, because no index serves the predicate: purge_completed_outbox and purge_completed_inbox (every
-- processed_at index is partial on IS NULL), purge_recovered_dead_letters, reap_consumed_ephemeral_bodies (the
-- per-type grace and the TTL in body metadata leave the ephemeral index unbounded: pointers whose bodies were already
-- reaped stay in it), reap_expired_perspective_rows and the perspective row caps (expires_at is not indexed), and the
-- ledger trims of reap_unbounded_ledgers other than the routes.
-- Under debug_mode the tasks that skip under it report nothing, since they would remove nothing.
-- <docs>operations/observability/metrics#pending-reclamation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PendingReclamationSqlTests.cs:EachTask_CountsWhatItWouldRemove_AndNothingElseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PendingReclamationSqlTests.cs:ACountPastTheCap_StopsAtTheCap_AndSaysSoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PendingReclamationSqlTests.cs:UnderDebugMode_TheTasksThatSkip_ReportNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MetadataHistoryConversionSqlTests.cs:Remaining_CountsTheRowsPastTheCursor_AndReachesZeroAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralPointerPruneSqlTests.cs:Pending_CountsWhatThePruneWouldRemove_OnlyWhileItIsEnabledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralPointerPruneSqlTests.cs:Pending_ReadsAtMostTheCapPlusOnePointers_AndSaysAtLeastWhatItFoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralPointerPruneSqlTests.cs:Pending_IsReadOnlyWhileThePruneIsDueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditBodyConversionSqlTests.cs:Step_ConvertsInBoundedBatches_Resumes_AndReportsWhatIsLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:Pending_CountsAStreamThatWouldLeaveWhole_AndNotOneThatWouldStayAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_pending_reclamation(p_cap INTEGER)
RETURNS TABLE(task_name TEXT, pending BIGINT, capped BOOLEAN)
LANGUAGE plpgsql
STABLE
AS $$
DECLARE
  v_limit BIGINT := GREATEST(p_cap, 1)::BIGINT + 1;
  v_debug_mode BOOLEAN;
  v_dedup_retention_days INTEGER;
  v_instance_eviction_retention_hours INTEGER;
  v_ordering_head_retention_days INTEGER;
  v_route_days INTEGER;
  v_rows BIGINT;
  v_prune_enabled BOOLEAN;   -- 442
  v_prune_horizon INTEGER;   -- 442
  v_prune_interval_days INTEGER;     -- 1006
  v_prune_last_run TIMESTAMPTZ;      -- 1006
  v_read BIGINT;                     -- 1006
  v_prune_resume TEXT;               -- 1740
BEGIN
  -- Every setting read as the maintenance cycle reads it, with the same default, so a count is what the next cycle
  -- would remove.
  SELECT COALESCE(
    (SELECT setting_value::BOOLEAN FROM __SCHEMA__.wh_settings WHERE setting_key = 'debug_mode'), FALSE)
    INTO v_debug_mode;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'dedup_retention_days'), 30)
    INTO v_dedup_retention_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'instance_eviction_retention_hours'), 24)
    INTO v_instance_eviction_retention_hours;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'collective_ordering_head_retention_days'), 7)
    INTO v_ordering_head_retention_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'route_idle_days'), 365)
    INTO v_route_days;

  IF NOT v_debug_mode THEN
    SELECT count(*) INTO v_rows FROM (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events WHERE processed_at IS NOT NULL LIMIT v_limit) x;
    RETURN QUERY SELECT 'purge_completed_perspective_events'::TEXT, LEAST(v_rows, v_limit - 1), v_rows = v_limit;
  END IF;

  SELECT count(*) INTO v_rows FROM (
    SELECT 1 FROM __SCHEMA__.wh_message_deduplication
    WHERE first_seen_at < NOW() - (v_dedup_retention_days || ' days')::INTERVAL LIMIT v_limit) x;
  RETURN QUERY SELECT 'purge_old_deduplication'::TEXT, LEAST(v_rows, v_limit - 1), v_rows = v_limit;

  SELECT count(*) INTO v_rows FROM (
    SELECT 1 FROM __SCHEMA__.wh_instance_evictions
    WHERE evicted_at < NOW() - (v_instance_eviction_retention_hours * INTERVAL '1 hour') LIMIT v_limit) x;
  RETURN QUERY SELECT 'purge_instance_evictions'::TEXT, LEAST(v_rows, v_limit - 1), v_rows = v_limit;

  SELECT count(*) INTO v_rows FROM (
    SELECT 1 FROM __SCHEMA__.wh_collective_ordering_heads
    WHERE updated_at < NOW() - (v_ordering_head_retention_days * INTERVAL '1 day') LIMIT v_limit) x;
  RETURN QUERY SELECT 'prune_collective_ordering_heads'::TEXT, LEAST(v_rows, v_limit - 1), v_rows = v_limit;

  IF NOT v_debug_mode THEN
    SELECT count(*) INTO v_rows FROM (
      SELECT 1 FROM __SCHEMA__.wh_routes
      WHERE last_seen < NOW() - (v_route_days * INTERVAL '1 day') LIMIT v_limit) x;
    RETURN QUERY SELECT 'purge_idle_routes'::TEXT, LEAST(v_rows, v_limit - 1), v_rows = v_limit;
  END IF;

  -- 442 (#2327): what the ephemeral pointer prune would remove once due, read as the prune reads its settings.
  SELECT COALESCE(
    (SELECT setting_value::BOOLEAN FROM __SCHEMA__.wh_settings WHERE setting_key = 'ephemeral_deep_maintenance_enabled'), FALSE)
    INTO v_prune_enabled;
  SELECT GREATEST(
    COALESCE((SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'ephemeral_pointer_retention_days'), 90),
    COALESCE((SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'dedup_retention_days'), 30))
    INTO v_prune_horizon;
  -- 1006 (#2912): read only while the prune is due, as the prune's own gate decides it. A prune that ran within its
  -- interval removes nothing now; one that took a full batch puts its watermark back, so it stays due and its backlog
  -- is still counted.
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'ephemeral_pointer_prune_interval_days'), 30)
    INTO v_prune_interval_days;
  SELECT setting_value::TIMESTAMPTZ INTO v_prune_last_run
    FROM __SCHEMA__.wh_settings WHERE setting_key = 'ephemeral_pointer_prune_last_run';
  SELECT setting_value INTO v_prune_resume
    FROM __SCHEMA__.wh_settings WHERE setting_key = 'ephemeral_pointer_prune_resume_after';
  IF v_prune_enabled AND NOT v_debug_mode
     AND v_prune_last_run < NOW() - (v_prune_interval_days * INTERVAL '1 day') THEN
    -- 1006 (#2912): at most v_limit pointers READ, in the index's order, and the prune's rule tested on those alone. The
    -- rule's tests are not index conditions, so a LIMIT on the rows that pass it read every pointer past the horizon
    -- until enough passed (87,037 read, each with a MAX(version) probe, to report 10,001). What the read finds is a
    -- lower bound when it stopped at v_limit.
    SELECT count(*) FILTER (
             WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = r.event_id)
               AND NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_perspective_events pe WHERE pe.event_id = r.event_id AND pe.processed_at IS NULL)
               -- 1740 (#3354): or the last pointer of a framework stream that would leave whole.
               AND (r.version < (SELECT MAX(es2.version) FROM __SCHEMA__.wh_event_store es2 WHERE es2.stream_id = r.stream_id)
                    OR (split_part(r.event_type, ',', 1) = ANY(__EPHEMERAL_OWN_STREAM_TYPES__)
                        AND __SCHEMA__._wh_ephemeral_stream_leaves_whole(r.event_id, r.stream_id)))),
           count(*)
      INTO v_rows, v_read
      FROM (
        SELECT es.event_id, es.stream_id, es.version, es.event_type FROM __SCHEMA__.wh_event_store es
        WHERE (es.flags & 8) = 8
          AND es.created_at < NOW() - (v_prune_horizon * INTERVAL '1 day')
          -- 1740 (#3354): from where the prune's drain goes on, when one is under way.
          AND (es.created_at, es.event_id) > (
            COALESCE(NULLIF(split_part(v_prune_resume, '|', 1), '')::TIMESTAMPTZ, '-infinity'::TIMESTAMPTZ),
            COALESCE(NULLIF(split_part(v_prune_resume, '|', 2), '')::UUID, __EMPTY_UUID__::UUID))
        ORDER BY es.created_at, es.event_id
        LIMIT v_limit) r;
    RETURN QUERY SELECT 'prune_ancient_ephemeral_pointers'::TEXT, LEAST(v_rows, v_limit - 1), v_read = v_limit;
  END IF;

  -- 444 (#2326): what the audit body conversion has left to read, from its walk's progress; nothing before it starts.
  RETURN QUERY SELECT 'convert_audit_record_bodies'::TEXT,
      CASE WHEN h.completed_at IS NULL THEN GREATEST(h.events_total - h.events_matched, 0) ELSE 0 END, FALSE
    FROM __SCHEMA__.wh_type_history_walks h
    WHERE h.operation = 'audit-body';

  -- 441 (#2322): what the historical metadata conversion has left to read.
  RETURN QUERY SELECT 'convert_metadata_history'::TEXT, r.remaining, r.capped
    FROM __SCHEMA__.wh_metadata_history_remaining(p_cap) r;
END;
$$;


COMMENT ON FUNCTION __SCHEMA__.wh_pending_reclamation(INTEGER) IS
  'The rows each index-served maintenance task would remove now, one bounded count each (at most p_cap + 1 rows '
  'read); capped means at least p_cap (#2289). For the pointer prune (1006, #2912) the count is of at most p_cap + 1 '
  'pointers read, capped when the read stopped there (a lower bound), and nothing while the prune is not due. Read by '
  'the pending-reclamation sampler, never by the maintenance cycle.';
