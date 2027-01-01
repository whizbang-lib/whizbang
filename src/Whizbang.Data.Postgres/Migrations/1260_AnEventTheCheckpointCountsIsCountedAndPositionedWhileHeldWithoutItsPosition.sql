-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1260_AnEventTheCheckpointCountsIsCountedAndPositionedWhileHeldWithoutItsPosition.sql
-- Date: 2026-12-10
-- Description: An event the continuity checkpoint counts is counted by the consumer's recount, and asked its position by
--              the fill, while the consumer holds it without its origin position (#3045).
--
--              The checkpoint counts by the INTEGRITY_COUNTED_V2 constant, which keeps ephemeral events (received live, its row
--              kept when its body is reaped); every digest folds by the DIGEST_ELIGIBLE_V2 constant, which leaves them out. The
--              consumer's recount adds back the events it holds without a position through the held fold, a digest, so
--              an ephemeral event published before its origin stamped it was counted by the origin and not by the
--              recount: a complete window was CONFIRMED as a gap. And the fill asked only about events a digest counts
--              (976, #2862), so nothing ever gave such an event its position: once repair's attempts were spent, every
--              window that held one warned again.
--
--                wh_unsequenced_received_counted_outside_digests  new: for one (tenant, type), the events held from
--                                       an origin without its position that the checkpoint counts and no digest folds,
--                                       reading at most p_limit of them through idx_event_store_unsequenced_received.
--                                       The checkpoint receptor adds them to its recount after the held fold, only for
--                                       a bucket still short, bounded by its deficit.
--                wh_origin_position_ask  last word 1176, copied whole; an event is asked when the checkpoint counts it
--                                       (the INTEGRITY_COUNTED_V2 constant), so the fill positions every event a count includes.
--
--              Cost: the new read runs only for a checkpoint bucket still short after the held fold, and stops at the
--              deficit; nothing on the receive, claim or drain path reads it. The ask reads the rows it read before.
--
--              Rolling deploy: an instance of an earlier release calls the same ask and asks the events this one does;
--              its checkpoint receptor never calls the new function and recounts as before.
--
--              Number 1260: the first of the range reserved for #3044 and #3045 (1260 to 1269).
--
-- Reversal: reversible (the down file restores 1176's ask and drops the new function)
-- Dependencies: 1176 (wh_origin_position_ask), 452 (idx_event_store_unsequenced_received)
-- Objects: wh_unsequenced_received_counted_outside_digests, wh_origin_position_ask
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply
--            time (README rule 12).

-- ── wh_unsequenced_received_counted_outside_digests: new in 1260 ──
SELECT __SCHEMA__.drop_all_overloads('wh_unsequenced_received_counted_outside_digests');
-- <docs>resilience/stream-integrity#events-held-without-an-origin-sequence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedCountedOutsideDigestsSqlTests.cs:Count_CountsTheHeldEventsTheCheckpointCountsAndNoDigestFolds_OnlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedCountedOutsideDigestsSqlTests.cs:Count_ReadsNoMoreThanItsLimitAsync</tests>
-- <docs>resilience/integrity-convergence-harness#the-scenario-set</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceScenarioTests.cs:Scenario_RunToItsFixedPoint_ReachesTheVerdictItRecordsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unsequenced_received_counted_outside_digests(
  p_origin_service_id UUID,
  p_scope_tenant TEXT,
  p_event_type TEXT,
  p_limit INTEGER
) RETURNS INTEGER AS $$
  SELECT count(*)::int
  FROM (
    SELECT 1
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id = p_origin_service_id
      AND es.origin_service_id IS NOT NULL
      AND es.origin_commit_sequence IS NULL
      AND es.event_type = p_event_type
      AND COALESCE(es.scope ->> 't', '') = COALESCE(p_scope_tenant, '')
      AND __INTEGRITY_COUNTED_V2__(es)
      AND NOT __DIGEST_ELIGIBLE_V2__(es)
    LIMIT GREATEST(p_limit, 0)
  ) h;
$$ LANGUAGE sql STABLE;
COMMENT ON FUNCTION __SCHEMA__.wh_unsequenced_received_counted_outside_digests(UUID, TEXT, TEXT, INTEGER) IS
'1260 (#3045): the events of one (tenant, type) held from the origin without its commit sequence that the checkpoint counts (the INTEGRITY_COUNTED_V2 constant) and no digest folds (the DIGEST_ELIGIBLE_V2 constant): ephemeral events. Reads at most p_limit rows. Read-only.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');

-- ── wh_origin_position_ask: last word 1176, copied whole; 1260 asks every event the checkpoint counts ──
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_AsksEveryEventTheCheckpointCounts_EphemeralOnesToo_AndPassesTheRestUnaskedAsync</tests>
-- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:ThePositionAsk_PassesAPlacedEvent_SoItIsNotReportedForAnOperatorAgainAsync</tests>
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_ReadsPastRowsItDoesNotAsk_UpToItsReadBound_SoABatchIsNotSpentOnThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_ABoundReachedBeforeAnyAskableRow_AdvancesPastWhatItReadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_WalksOneOriginInBoundedBatches_AndRestartsTheLapOnlyAfterThePauseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_ServesTheOriginServedLeastRecently_AndLeavesOutUnknownAnswersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_AnUnknownAnswerOlderThanTheRecheck_IsAskedOnceMore_AndWaitsTheIntervalAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_OnALargeStore_ReadsOnlyItsBatchOfTheHeldIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_WithoutARecheck_NeverAsksAnUnknownAnswerAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACarriedEventAnsweredUnknown_IsAskedAgainAfterTheRecheckInterval_ButNeverByThePreviousReleasesFormAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/DuplicateOverloadSweepTests.cs:Initialize_OnACleanDatabase_DoesNotTriggerTheSweepAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ,
  p_unknown_recheck INTERVAL DEFAULT NULL,
  p_max_read INTEGER DEFAULT NULL
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN, passed_unknown INTEGER, passed_ineligible INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_batch INTEGER := GREATEST(p_batch_size, 1);
  v_bound INTEGER := GREATEST(p_batch_size, COALESCE(p_max_read, p_batch_size), 1);
  v_origin UUID;
  v_after_at TIMESTAMPTZ;
  v_after_id UUID;
  v_ids UUID[];
  v_read INTEGER;
  v_consumed INTEGER;
  v_unknown INTEGER;
  v_ineligible INTEGER;
  v_last_at TIMESTAMPTZ;
  v_last_id UUID;
  v_lap_ended BOOLEAN;
BEGIN
  -- Every origin holding a row without its position, one index probe per origin (a skip scan of the held index).
  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  -- 801 (#2700): and every origin with a carried event still waiting for a position, one probe of the partial index each.
  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
     WHERE u.placed_position IS NULL ORDER BY u.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
            WHERE u.placed_position IS NULL AND u.origin_service_id > o.id
            ORDER BY u.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT w.origin_service_id, w.after_created_at, w.after_event_id INTO v_origin, v_after_at, v_after_id
  FROM __SCHEMA__.wh_origin_position_walk w
  WHERE w.next_lap_at IS NULL OR w.next_lap_at <= p_now
  ORDER BY w.updated_at ASC NULLS FIRST, w.origin_service_id
  LIMIT 1
  FOR UPDATE SKIP LOCKED;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  -- 976 (#2862): up to v_bound rows in the walk's order, each marked counted (the rule) and askable (counted, and not
  -- answered unknown within the recheck interval); the batch consumes every row up to its v_batch-th askable one.
  WITH r AS (
    SELECT z.event_id, z.created_at, z.counted,
           z.counted
           -- 1176 (#2979): an event placed by verification is settled, and never asked about again.
           AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = z.event_id)
           AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
                                     WHERE u.event_id = z.event_id
                                       -- 800 (#2701): an unknown answer at least p_unknown_recheck old is asked again.
                                       AND (p_unknown_recheck IS NULL OR u.recorded_at > p_now - p_unknown_recheck)) AS askable
    FROM (
      -- 1260 (#3045): counted by the checkpoint's rule, which keeps an ephemeral event a digest leaves out: the fill
      -- positions everything a count includes, so no count reads such an event short for want of its position.
      (SELECT es.event_id, es.created_at, __INTEGRITY_COUNTED_V2__(es) AS counted
       FROM __SCHEMA__.wh_event_store es
       WHERE es.origin_service_id = v_origin
         AND es.origin_commit_sequence IS NULL
         AND (v_after_at IS NULL OR (es.created_at, es.event_id) > (v_after_at, v_after_id))
       ORDER BY es.created_at, es.event_id
       LIMIT v_bound)
      UNION ALL
      (-- 801 (#2700): the carried events still waiting, after the same cursor; a cut carries only counted events
       SELECT u.event_id, u.created_at, TRUE
       FROM __SCHEMA__.wh_unplaced_carried_events u
       WHERE u.origin_service_id = v_origin
         AND u.placed_position IS NULL
         AND (v_after_at IS NULL OR (u.created_at, u.event_id) > (v_after_at, v_after_id))
       ORDER BY u.created_at, u.event_id
       LIMIT v_bound)
    ) z
    ORDER BY z.created_at, z.event_id
    LIMIT v_bound
  ),
  n AS (
    SELECT r.*, count(*) FILTER (WHERE r.askable) OVER (ORDER BY r.created_at, r.event_id ROWS UNBOUNDED PRECEDING) AS taken
    FROM r
  ),
  b AS (
    SELECT n.* FROM n WHERE n.taken < v_batch OR (n.askable AND n.taken = v_batch)
  )
  SELECT COALESCE(array_agg(b.event_id ORDER BY b.created_at, b.event_id) FILTER (WHERE b.askable), ARRAY[]::UUID[]),
         count(*)::int,
         (count(*) FILTER (WHERE b.counted AND NOT b.askable))::int,
         (count(*) FILTER (WHERE NOT b.counted))::int,
         (array_agg(b.created_at ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (array_agg(b.event_id ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (SELECT count(*)::int FROM r)
    INTO v_ids, v_consumed, v_unknown, v_ineligible, v_last_at, v_last_id, v_read
  FROM b;

  -- 800 (#2701): an unknown answer asked again waits the whole interval before the next time.
  IF p_unknown_recheck IS NOT NULL AND cardinality(v_ids) > 0 THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = p_now
    WHERE u.event_id = ANY(v_ids);
  END IF;

  v_lap_ended := v_read < v_bound AND v_consumed = v_read;
  IF v_lap_ended THEN
    -- The lap reached the end: start over after the pause, so an event the origin has not stamped yet is asked again.
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, next_lap_at = p_now + p_lap_pause, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  ELSE
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = v_last_at, after_event_id = v_last_id, next_lap_at = NULL, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  END IF;

  RETURN QUERY SELECT v_origin, v_ids, v_lap_ended, v_unknown, v_ineligible;
END;
$$ LANGUAGE plpgsql;
