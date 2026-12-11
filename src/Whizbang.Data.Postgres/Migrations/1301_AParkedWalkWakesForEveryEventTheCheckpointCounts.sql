-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1301_AParkedWalkWakesForEveryEventTheCheckpointCounts.sql
-- Date: 2026-12-11
-- Description: A parked origin-position walk wakes for every event the checkpoint counts, an ephemeral one too (#3029,
--              #3045).
--
--              Since 1260 the walk asks every event the checkpoint counts (the INTEGRITY_COUNTED_V2 constant), an
--              ephemeral one too; 1211's parking still read the digest rule (DIGEST_ELIGIBLE_V2), which leaves ephemeral
--              events out. A walk that parked over an ephemeral event on its backoff took no wake time from it, and one
--              parked when an ephemeral event was then held never saw it: the held set it parks on is the digests' (the
--              totals 452's triggers maintain), which such an event does not change. Either way the event was never asked
--              again, and the seal stopped below it.
--
--                wh_origin_position_ask  last word 1300, copied whole; the wake time a walk parks with is the earliest
--                                       backoff of an event the lap would ask, by the rule it asks by.
--                wh_unsequenced_received_counted_outside_digests  last word 1260, copied whole: when it finds an event
--                                       the checkpoint counts and no digest folds, it wakes the origin's parked walk.
--                                       The checkpoint's recount reads it only for a bucket still short after the held
--                                       fold, so the count that reads such an event short is what wakes the walk that
--                                       positions it.
--
--              Cost: the ask reads what it read; the count writes the origin's walk row by primary key only when it found
--              such an event and the walk is parked. Nothing on the receive, claim or drain path changes: the held set is
--              not widened, so the receive path's triggers write nothing more.
--
--              Rolling deploy: an instance of an earlier release parks by the digest rule as before; a walk it parked is
--              woken by this release's count as any other.
--
-- Reversal: reversible (1301_AParkedWalkWakesForEveryEventTheCheckpointCounts.down.sql restores 1300's ask and 1260's count)
-- Dependencies: 1300 (wh_origin_position_ask), 1260 (wh_unsequenced_received_counted_outside_digests), 1211
--               (wh_origin_position_walk park columns)
-- Objects: wh_unsequenced_received_counted_outside_digests, wh_origin_position_ask
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_unsequenced_received_counted_outside_digests');

-- ── wh_unsequenced_received_counted_outside_digests: last word 1260, copied whole; 1301 wakes the origin's parked walk ──
-- <docs>resilience/stream-integrity#events-held-without-an-origin-sequence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedCountedOutsideDigestsSqlTests.cs:Count_CountsTheHeldEventsTheCheckpointCountsAndNoDigestFolds_OnlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedCountedOutsideDigestsSqlTests.cs:Count_ReadsNoMoreThanItsLimitAsync</tests>
-- <docs>resilience/stream-integrity#a-walk-with-nothing-to-ask-parks</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Count_AnEphemeralEventHeldWhileTheWalkIsParked_WakesTheWalk_WhichAsksItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Count_FindingNothing_LeavesAParkedWalkParkedAsync</tests>
-- <docs>resilience/integrity-convergence-harness#the-scenario-set</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceScenarioTests.cs:Scenario_RunToItsFixedPoint_ReachesTheVerdictItRecordsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unsequenced_received_counted_outside_digests(
  p_origin_service_id UUID,
  p_scope_tenant TEXT,
  p_event_type TEXT,
  p_limit INTEGER
) RETURNS INTEGER AS $$
DECLARE
  v_found INTEGER;
BEGIN
  SELECT count(*)::int INTO v_found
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
  -- 1301 (#3045): the walk parks on the held set the digests maintain (1211), which such an event never changes, so the
  -- count that reads one short wakes the origin's parked walk, which then asks its position. One write by primary key,
  -- only when the count found one and the walk is parked: the checkpoint reads this only for a bucket still short.
  IF v_found > 0 THEN
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET parked_lo = NULL, parked_hi = NULL, parked_count = NULL, next_lap_at = NULL
    WHERE w.origin_service_id = p_origin_service_id AND w.parked_count IS NOT NULL;
  END IF;
  RETURN v_found;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.wh_unsequenced_received_counted_outside_digests(UUID, TEXT, TEXT, INTEGER) IS
'1260 (#3045): the events of one (tenant, type) held from the origin without its commit sequence that the checkpoint counts (the INTEGRITY_COUNTED_V2 constant) and no digest folds (the DIGEST_ELIGIBLE_V2 constant): ephemeral events. Reads at most p_limit rows. 1301 (#3045): when it finds one, it wakes the origin''s parked position walk, whose held set no such event changes.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');

-- ── wh_origin_position_ask: last word 1300, copied whole; 1301 parks with the wake time of every event the lap asks ──
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_AParkedWalk_WakesWhenTheBackoffOfAnEphemeralEventItPassedComesDueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_AsksEveryEventTheCheckpointCounts_EphemeralOnesToo_AndPassesTheRestUnaskedAsync</tests>
-- <docs>resilience/stream-integrity#a-walk-with-nothing-to-ask-parks</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_ALapThatAsksNothing_ParksTheWalk_WhichWritesNothingUntilANewlyHeldEventWakesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_AParkedWalk_WakesWhenThePassedEventsBackoffComesDueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_AnOriginWithNothingLeftHeld_ParksItsWalk_AndALaterHeldEventWakesItAsync</tests>
-- <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownBackoff.cs:Ask_PastTheBound_WaitsTheRecheckTimesTheFactorToThePowerOfTheAnswersPastIt_AndWithoutTheBoundAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownBackoffTests.cs:AnEventTheOriginKeepsAnsweringUnknown_IsAskedOnABackoff_AndEscalatedOnce_FromWhatTheStoreKeepsAsync</tests>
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
  p_max_read INTEGER DEFAULT NULL,
  p_unknown_bound INTEGER DEFAULT NULL,
  p_backoff_factor DOUBLE PRECISION DEFAULT NULL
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
  v_lap_asked BOOLEAN;
  v_lo BIGINT;
  v_hi BIGINT;
  v_n BIGINT;
  v_due TIMESTAMPTZ;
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

  -- 1211 (#3029): a parked walk is due only when its wake time has come or its origin's held set has changed since it
  -- parked; otherwise it is neither read nor written.
  SELECT w.origin_service_id, w.after_created_at, w.after_event_id, w.lap_asked INTO v_origin, v_after_at, v_after_id, v_lap_asked
  FROM __SCHEMA__.wh_origin_position_walk w
  WHERE CASE
          WHEN w.parked_count IS NULL THEN w.next_lap_at IS NULL OR w.next_lap_at <= p_now
          ELSE (w.next_lap_at IS NOT NULL AND w.next_lap_at <= p_now)
               OR NOT EXISTS (SELECT 1 FROM __SCHEMA__._wh_origin_held_fingerprint(w.origin_service_id) f
                              WHERE f.lo = w.parked_lo AND f.hi = w.parked_hi AND f.n = w.parked_count)
        END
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
                                       -- 1210 (#3015): past the bound, the wait grows by the factor with each answer.
                                       AND (p_unknown_recheck IS NULL
                                            OR u.recorded_at > p_now - p_unknown_recheck
                                                 * __SCHEMA__._wh_unknown_backoff(u.answers, p_unknown_bound, p_backoff_factor))) AS askable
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
  v_lap_asked := COALESCE(v_lap_asked, FALSE) OR cardinality(v_ids) > 0;
  IF v_lap_ended AND NOT v_lap_asked AND p_unknown_recheck IS NOT NULL THEN
    -- 1211 (#3029): the whole lap asked nothing: every row it read is excluded, placed or waiting on its backoff, or there
    -- was none. The walk parks on the origin's held set as it is now, until the earliest backoff of a counted, unplaced
    -- event it passed comes due (no time when none waits on one), never sooner than the lap pause. One write, here. The
    -- form without a recheck interval (a release before 800) never parks: it cannot say when an unknown answer is due,
    -- and a walk it parked would keep a later release from rechecking.
    SELECT f.lo, f.hi, f.n INTO v_lo, v_hi, v_n FROM __SCHEMA__._wh_origin_held_fingerprint(v_origin) f;
    SELECT min(u.recorded_at + p_unknown_recheck * __SCHEMA__._wh_unknown_backoff(u.answers, p_unknown_bound, p_backoff_factor))
      INTO v_due
    FROM __SCHEMA__.wh_origin_position_unknown u
    WHERE u.origin_service_id = v_origin
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = u.event_id)
      AND (EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                   WHERE es.event_id = u.event_id AND es.origin_service_id = v_origin AND es.origin_commit_sequence IS NULL
                     -- 1301 (#3045): by the rule the lap asks by, so an ephemeral event on its backoff wakes the walk too.
                     AND __INTEGRITY_COUNTED_V2__(es))
           OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_unplaced_carried_events c
                      WHERE c.event_id = u.event_id AND c.origin_service_id = v_origin AND c.placed_position IS NULL));
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, updated_at = p_now, lap_asked = FALSE,
        next_lap_at = CASE WHEN v_due IS NULL THEN NULL ELSE GREATEST(v_due, p_now + p_lap_pause) END,
        parked_lo = v_lo, parked_hi = v_hi, parked_count = v_n
    WHERE w.origin_service_id = v_origin;
  ELSIF v_lap_ended THEN
    -- The lap reached the end: start over after the pause, so an event the origin has not stamped yet is asked again.
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, next_lap_at = p_now + p_lap_pause, updated_at = p_now,
        lap_asked = FALSE, parked_lo = NULL, parked_hi = NULL, parked_count = NULL
    WHERE w.origin_service_id = v_origin;
  ELSE
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = v_last_at, after_event_id = v_last_id, next_lap_at = NULL, updated_at = p_now,
        lap_asked = v_lap_asked, parked_lo = NULL, parked_hi = NULL, parked_count = NULL
    WHERE w.origin_service_id = v_origin;
  END IF;

  RETURN QUERY SELECT v_origin, v_ids, v_lap_ended, v_unknown, v_ineligible;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTERVAL, INTEGER, INTEGER, DOUBLE PRECISION) IS
'561 (#2544): the next batch of one origin''s held rows without a position, after its walk''s cursor. 800 (#2701): an unknown answer older than p_unknown_recheck is asked again. 976 (#2862): only counted events are asked, reading up to p_max_read rows. 1176 (#2979): an event placed by verification is never asked. 1210 (#3015): with p_unknown_bound and p_backoff_factor, an event answered unknown n >= p_unknown_bound times waits p_unknown_recheck * p_backoff_factor ^ (n - p_unknown_bound + 1). 1211 (#3029): a lap that asked nothing parks the walk until its origin''s held set changes or the earliest backoff it passed comes due. 1260, 1300 (#3045): an event is asked when the checkpoint counts it (INTEGRITY_COUNTED_V2), an ephemeral one too. 1301 (#3045): a parked walk wakes at the backoff of any event the lap would ask, by the same rule.';
