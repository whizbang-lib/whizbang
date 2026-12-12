-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1211_AWalkWithNothingToAskParks.sql
-- Date: 2026-12-10
-- Description: The origin-position walk parks when a lap asks its origin nothing, instead of rewriting its cursor row
--              on every lap (#3029).
--
--              A lap that asked nothing (the origin has nothing left held without a position, or every row the lap read
--              is excluded, placed by verification or waiting on its unknown answer's backoff) still wrote its walk row
--              and started another lap after the lap pause: the same rows read and the same row written without end.
--
--                wh_origin_position_walk  parked_lo, parked_hi, parked_count (new): the origin's held set (the XOR of its
--                                 events' digest lanes and their count, 452 and 801) when the walk parked; NULL when it is
--                                 not parked. lap_asked (new): whether the lap in progress has asked anything yet.
--                _wh_origin_held_fingerprint (new): an origin's held set as the maintained totals, their pending
--                                 changes and the unplaced carried events add up, read by primary key and index.
--                wh_origin_position_ask: a lap that ends having asked nothing parks the walk (one write), with a wake time
--                                 at the earliest backoff of a counted, unplaced event it passed (none when nothing waits on
--                                 one), never sooner than the lap pause. A parked walk is due only when that time has come or
--                                 its origin's held set differs from the one it parked on: an event joining it (newly held)
--                                 or leaving it (filled, placed, excluded) wakes it at the next ask. Until then it is not
--                                 read and not written. The signature is unchanged, so an instance of the previous release
--                                 calls it as before and its walks park too; the form without a recheck interval (a release
--                                 before 800) never parks, since a walk it parked could not be woken by a recheck.
--
--              Cost: one aggregate over the origin's rows of wh_unsequenced_digest_totals and wh_unsequenced_digest_changes
--              and its partial index of wh_unplaced_carried_events, per parked walk, per ask; there is one walk per origin.
--              No write on the emit, claim, inbox or perspective path: the held set is maintained by the triggers 452 added.
--
--              Number 1211: after 1210 (#3015) on this branch.
--
-- Reversal: reversible (1211_AWalkWithNothingToAskParks.down.sql restores 1210's ask and drops the columns and the helper)
-- Dependencies: 452 (wh_unsequenced_digest_totals, wh_unsequenced_digest_changes), 561 (wh_origin_position_walk),
--               801 (wh_unplaced_carried_events), 1176 (wh_verified_placements), 1210 (wh_origin_position_ask,
--               _wh_unknown_backoff)
-- Objects: wh_origin_position_walk, _wh_origin_held_fingerprint, wh_origin_position_ask

ALTER TABLE __SCHEMA__.wh_origin_position_walk ADD COLUMN IF NOT EXISTS parked_lo BIGINT NULL;
ALTER TABLE __SCHEMA__.wh_origin_position_walk ADD COLUMN IF NOT EXISTS parked_hi BIGINT NULL;
ALTER TABLE __SCHEMA__.wh_origin_position_walk ADD COLUMN IF NOT EXISTS parked_count BIGINT NULL;
ALTER TABLE __SCHEMA__.wh_origin_position_walk ADD COLUMN IF NOT EXISTS lap_asked BOOLEAN NOT NULL DEFAULT FALSE;

COMMENT ON COLUMN __SCHEMA__.wh_origin_position_walk.parked_count IS
'1211 (#3029): with parked_lo and parked_hi, the origin''s held set when a lap that asked nothing parked the walk; NULL when it is not parked. A parked walk is due only when next_lap_at has come or the held set differs.';
COMMENT ON COLUMN __SCHEMA__.wh_origin_position_walk.lap_asked IS
'1211 (#3029): whether the lap in progress has asked its origin anything yet; a lap that ends without having asked parks the walk.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- An origin's held set: the XOR of the digest lanes of the counted events held from it without its position, and their
-- count, from the maintained totals and their pending changes (XOR and sum fold the same either way, so a fold of the
-- changes into the totals leaves it unchanged), plus the events a cut carried without a position and not placed yet.
-- <docs>resilience/stream-integrity#a-walk-with-nothing-to-ask-parks</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_ALapThatAsksNothing_ParksTheWalk_WhichWritesNothingUntilANewlyHeldEventWakesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_AnOriginWithNothingLeftHeld_ParksItsWalk_AndALaterHeldEventWakesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_origin_held_fingerprint(p_origin UUID)
RETURNS TABLE(lo BIGINT, hi BIGINT, n BIGINT) AS $$
  SELECT COALESCE(bit_xor(x.lo), 0), COALESCE(bit_xor(x.hi), 0), COALESCE(sum(x.n), 0)::bigint
  FROM (
    SELECT t.digest_lo AS lo, t.digest_hi AS hi, t.event_count AS n
    FROM __SCHEMA__.wh_unsequenced_digest_totals t WHERE t.origin_service_id = p_origin
    UNION ALL
    SELECT c.digest_lo, c.digest_hi, c.event_count::bigint
    FROM __SCHEMA__.wh_unsequenced_digest_changes c WHERE c.origin_service_id = p_origin
    UNION ALL
    SELECT __SCHEMA__._wh_digest_lane(u.event_id, 0), __SCHEMA__._wh_digest_lane(u.event_id, 1), 1::bigint
    FROM __SCHEMA__.wh_unplaced_carried_events u WHERE u.origin_service_id = p_origin AND u.placed_position IS NULL
  ) x;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_origin_held_fingerprint(UUID) IS
'1211 (#3029): an origin''s held set as one value: the XOR of the digest lanes of the counted events held from it without a position and their count, from the held totals, their pending changes and the unplaced carried events. A parked position walk wakes when it changes.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');

-- ── wh_origin_position_ask: last word 1210, copied whole; 1211 parks a walk whose lap asked nothing ──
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_AsksEveryEventTheCheckpointCounts_EphemeralOnesToo_AndPassesTheRestUnaskedAsync</tests>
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
      (SELECT es.event_id, es.created_at, __DIGEST_ELIGIBLE_V2__(es) AS counted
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
                     AND __DIGEST_ELIGIBLE_V2__(es))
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
'561 (#2544): the next batch of one origin''s held rows without a position, after its walk''s cursor. 800 (#2701): an unknown answer older than p_unknown_recheck is asked again. 976 (#2862): only counted events are asked, reading up to p_max_read rows. 1176 (#2979): an event placed by verification is never asked. 1210 (#3015): with p_unknown_bound and p_backoff_factor, an event answered unknown n >= p_unknown_bound times waits p_unknown_recheck * p_backoff_factor ^ (n - p_unknown_bound + 1). 1211 (#3029): a lap that asked nothing parks the walk until its origin''s held set changes or the earliest backoff it passed comes due.';
