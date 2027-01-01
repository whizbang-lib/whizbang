-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1337_TheMaintenanceCycleClosesOneEpochPerCall.sql
-- Date: 2026-12-15
-- Description: The maintenance cycle closes digest epochs one per call, and drains the drifted-epoch heal queue once per
--              cycle (#3087, owner's decision).
--
--              The cycle called close_digest_epochs once with its whole cap (Sealing:MaxClosuresPerCycle, default 64), so
--              one statement folded as many epochs as were due: at production volume a consumer's closure folded three
--              epochs in one statement, three times the work a statement is held to. The cycle now calls it in a loop,
--              up to its cap, with a budget of one epoch per call, and stops at the first call that closes nothing; the
--              option keeps its meaning (epochs closed per cycle). These changes make each call one epoch's work:
--                wh_close_digest_epochs (new) close_digest_epochs' body, 1329's copied whole, with four changes:
--                                      - a spent budget ends the call: the lanes after the one that took it are not
--                                        visited (no frontier pinned, no settled maximum read). Before, every lane was
--                                        probed after the budget was spent, which a loop of one-epoch calls would repeat
--                                        once per call. The next call takes the lane that has waited longest, as before
--                                        (least recently advanced first, never-seen lanes leading).
--                                      - the budget counts epochs read, not only epochs closed: an epoch found blocked by
--                                        an unsettled event was read whole to find it so, and the call ends there.
--                                      - it skips the lanes in p_skip_lanes and answers the lanes it found blocked
--                                        (OUT closed, OUT blocked_lanes). A blocked lane has waited longest, so it sorts
--                                        first and every one-epoch call of a cycle would read its epoch again before
--                                        closing another lane's; the cycle passes the lanes its earlier calls found
--                                        blocked, so each is read once per cycle. The list lives in the cycle, in memory:
--                                        nothing stores it, and the next cycle reads each blocked lane once again.
--                                      - the drifted-epoch heal (593) is no longer run inside it. The cycle runs it once,
--                                        in its own statement after its closures (wh_heal_queued_digest_epochs with the
--                                        integrity_epoch_heal_per_cycle budget, default 8), so its refolds are never
--                                        part of a closure's statement and its budget is drained once per cycle, not
--                                        once per epoch closed.
--                close_digest_epochs   the same signature and the same answer, the epochs closed, through the new
--                                      function with no lane skipped. A new name rather than a parameter: 092's COMMENT
--                                      ON names close_digest_epochs without its arguments, so an overload, or a changed
--                                      return type, would break its re-run.
--
--              What is closed is unchanged: the same epochs, in the same lane order, under the same settle window and
--              stall escape. A direct call with a larger budget still closes up to that budget, less any epoch it found
--              blocked.
--
--              Cost: one epoch's fold per closure statement, plus a few index probes for the lanes visited before it; the
--              heal's cost is unchanged (at most its budget of folds per cycle, nothing once its queue is drained).
--
--              Rolling deploys. A host of an earlier release still calls close_digest_epochs with its whole cap, which is
--              honored; its cycles no longer heal, which the hosts of this release do once per cycle (the queue is a
--              one-off drain of epochs that drifted before 592). A host of this release against a store without 1337
--              heals in each closure call as well as once after them: more refold checks, never fewer.
--
--              Number 1337: reserved for this change.
--
-- Reversal: reversible (the down file restores 1329's close_digest_epochs and drops wh_close_digest_epochs)
-- Dependencies: 1329 (close_digest_epochs), 593 (wh_heal_queued_digest_epochs, integrity_epoch_heal_per_cycle)
-- Objects: wh_close_digest_epochs, close_digest_epochs
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_close_digest_epochs (new): close_digest_epochs' body (1329's, copied whole); 1337 stops at its budget of epochs
-- ── read, skips the lanes the cycle found blocked and answers the ones it finds, and leaves the heal to the cycle ──
SELECT __SCHEMA__.drop_all_overloads('wh_close_digest_epochs');
-- <docs>resilience/stream-integrity</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_NothingLeftToClose_CostFollowsTheLanesNotTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_FindsTheLocalLaneAndEveryReceivedLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_ReceivedLaneWithoutDigestBuckets_IsStillALaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_ARegisteredLane_IsVisitedFromItsFrontierAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_LocalEventsWithoutABucket_BecomeALaneOnceFoldedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_LedgerOnlyOrigin_GetsAFrontierRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_StarvedLane_GoesFirstUnderTheBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_ABudgetOfOne_ClosesOneEpoch_AndVisitsNoLaneAfterItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:Coordinator_ACycle_ReadsABlockedLaneOnce_ClosesTheOthers_AndTheNextCycleReadsItAgainAsync</tests>
-- <docs>resilience/stream-integrity#healing-epochs-that-drifted</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AClosureStatement_LeavesTheHealQueue_ToItsCycleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:ACycle_ThatClosesSeveralEpochs_HealsOnce_WithItsBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.OneRead.cs:CloseDigestEpochs_OnTheLocalLane_ReadsTheEpochOnce_ItsFoldAnswersWhetherItIsSettledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.OneRead.cs:CloseDigestEpochs_OnAConsumer_ReadsEachEpochOnce_ReceivedAndLocalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_FreshArrivalWithOldOriginSequence_BlocksThatEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_AFreshEventTheFoldDoesNotCount_StillBlocksItsEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_PermanentTrickle_StallEscapeClosesAnywayAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_close_digest_epochs(
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER,
  p_max_epochs     INTEGER,
  p_skip_lanes     UUID[] DEFAULT '{}',
  OUT closed        INTEGER,
  OUT blocked_lanes UUID[]
)
LANGUAGE plpgsql
AS $$
DECLARE
  c_zero CONSTANT UUID := __EMPTY_UUID__::uuid;
  v_default_width BIGINT;
  v_total   INTEGER := 0;
  v_reads   INTEGER := 0;
  v_lane    UUID;
  v_width   BIGINT;
  v_frontier BIGINT;
  v_settled_max BIGINT;
  v_target  BIGINT;
  v_epoch   BIGINT;
  v_max_stall INTEGER;
  v_stalled BOOLEAN;
  v_frontier_updated TIMESTAMPTZ;
BEGIN
  blocked_lanes := '{}';
  SELECT setting_value::bigint INTO v_default_width
  FROM __SCHEMA__.wh_settings WHERE setting_key = 'integrity_epoch_width';
  v_default_width := COALESCE(v_default_width, 100000);

  -- #515: stall escape window (settings table, live-tunable). A lane whose frontier has not
  -- advanced for longer than this closes its blocked epoch anyway: the verify sweep refolds
  -- on drift, so a late straggler is corrected by the existing backstop instead of pinning
  -- the lane forever. Non-positive disables the escape.
  SELECT setting_value::int INTO v_max_stall
  FROM __SCHEMA__.wh_settings WHERE setting_key = 'integrity_epoch_max_stall_seconds';
  v_max_stall := COALESCE(v_max_stall, 3600);

  -- #515: an origin with ledger history but no local events is the LOSS signature, and it must
  -- exist as a lane for the verify machinery to flag rather than vanish from the audit. Ordering
  -- is least-recently-advanced first (never-seen lanes lead), so the global closure budget
  -- round-robins across lanes over cycles instead of letting scan order starve the tail.
  --
  -- 193: every source is walked one index entry per lane, never row by row (see the header). Each
  -- walk is the same shape: the smallest lane, then repeatedly the smallest lane above the last,
  -- until there is none.
  FOR v_lane IN
    WITH RECURSIVE
    store_lanes AS (
      (SELECT es.origin_service_id AS lane
       FROM __SCHEMA__.wh_event_store es
       WHERE es.origin_service_id IS NOT NULL
       ORDER BY es.origin_service_id
       LIMIT 1)
      UNION ALL
      SELECT (SELECT es.origin_service_id
              FROM __SCHEMA__.wh_event_store es
              WHERE es.origin_service_id > sl.lane
              ORDER BY es.origin_service_id
              LIMIT 1)
      FROM store_lanes sl
      WHERE sl.lane IS NOT NULL
    ),
    digest_lanes AS (
      (SELECT d.origin_service_id AS lane
       FROM __SCHEMA__.wh_stream_digests d
       ORDER BY d.origin_service_id
       LIMIT 1)
      UNION ALL
      SELECT (SELECT d.origin_service_id
              FROM __SCHEMA__.wh_stream_digests d
              WHERE d.origin_service_id > dl.lane
              ORDER BY d.origin_service_id
              LIMIT 1)
      FROM digest_lanes dl
      WHERE dl.lane IS NOT NULL
    ),
    ledger_lanes AS (
      (SELECT il.origin_service_id AS lane
       FROM __SCHEMA__.wh_integrity_ledger il
       ORDER BY il.origin_service_id
       LIMIT 1)
      UNION ALL
      SELECT (SELECT il.origin_service_id
              FROM __SCHEMA__.wh_integrity_ledger il
              WHERE il.origin_service_id > ll.lane
              ORDER BY il.origin_service_id
              LIMIT 1)
      FROM ledger_lanes ll
      WHERE ll.lane IS NOT NULL
    )
    SELECT lanes.lane
    FROM (
      SELECT sl.lane FROM store_lanes sl WHERE sl.lane IS NOT NULL
      UNION
      SELECT dl.lane FROM digest_lanes dl WHERE dl.lane IS NOT NULL
      UNION
      SELECT ll.lane FROM ledger_lanes ll WHERE ll.lane IS NOT NULL
      UNION
      SELECT fr.origin_service_id FROM __SCHEMA__.wh_digest_epoch_frontiers fr
    ) lanes
    LEFT JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = lanes.lane
    ORDER BY f.updated_at ASC NULLS FIRST
  LOOP
    -- 1337 (#3087): a spent budget ends the call. The maintenance cycle closes one epoch per call, so the lanes after the
    -- one that took it are visited by the next call, never probed by this one. The budget counts epochs read: one found
    -- blocked was read whole to find it so.
    EXIT WHEN v_reads >= p_max_epochs;
    -- 1337 (#3087): a lane an earlier call of the cycle found blocked is not read again this cycle.
    CONTINUE WHEN v_lane = ANY(p_skip_lanes);

    -- Pin the width on first contact with this lane.
    INSERT INTO __SCHEMA__.wh_digest_epoch_frontiers
      (origin_service_id, closed_through_epoch, epoch_width, updated_at)
    VALUES (v_lane, -1, v_default_width, p_now)
    ON CONFLICT (origin_service_id) DO NOTHING;

    SELECT f.closed_through_epoch, f.epoch_width, f.updated_at INTO v_frontier, v_width, v_frontier_updated
    FROM __SCHEMA__.wh_digest_epoch_frontiers f
    WHERE f.origin_service_id = v_lane;
    v_stalled := v_max_stall > 0
      AND v_frontier_updated < p_now - make_interval(secs => v_max_stall);

    -- The lane's settled maximum. The epoch containing it stays open: the lane keeps appending
    -- into it, so only strictly lower epochs are closure candidates.
    IF v_lane = c_zero THEN
      SELECT MAX(es.commit_sequence) INTO v_settled_max
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id IS NULL
        AND es.commit_sequence IS NOT NULL
        AND es.created_at < p_now - make_interval(secs => p_settle_seconds);
    ELSE
      SELECT MAX(es.origin_commit_sequence) INTO v_settled_max
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id = v_lane
        AND es.origin_commit_sequence IS NOT NULL
        AND es.created_at < p_now - make_interval(secs => p_settle_seconds);
    END IF;

    CONTINUE WHEN v_settled_max IS NULL;
    v_target := (v_settled_max / v_width) - 1;

    v_epoch := v_frontier + 1;
    WHILE v_epoch <= v_target AND v_reads < p_max_epochs LOOP
      -- The redelivery guard: any UNSETTLED event inside the range means the fold would be incomplete. The frontier is
      -- contiguous, so this lane stops here for now. 1329 (#3087): the write of the epoch's fold answers it from its own
      -- read of the range, and writes nothing when one is there.
      v_reads := v_reads + 1;
      IF NOT __SCHEMA__._wh_write_epoch_fold(
               v_lane, v_epoch, v_width, p_now, p_now - make_interval(secs => p_settle_seconds)) THEN
        -- #515: a stalled lane forces its FIRST blocked epoch through (once per call: the escape is a trickle, not an
        -- open gate); an unstalled blocked lane waits as before. Only this escape reads the range a second time.
        -- 1337 (#3087): a lane that waits is answered as blocked, so the cycle's later calls skip it.
        IF NOT v_stalled THEN
          blocked_lanes := array_append(blocked_lanes, v_lane);
          EXIT;
        END IF;
        v_stalled := FALSE;
        PERFORM __SCHEMA__._wh_fold_digest_epoch(v_lane, v_epoch, v_width, p_now);
      END IF;

      UPDATE __SCHEMA__.wh_digest_epoch_frontiers f
      SET closed_through_epoch = v_epoch, updated_at = p_now
      WHERE f.origin_service_id = v_lane;

      v_total := v_total + 1;
      v_epoch := v_epoch + 1;
    END LOOP;
  END LOOP;

  -- 1337 (#3087): the drifted-epoch heal (593) is no longer run here. The maintenance cycle runs it once, in its own
  -- statement beside its closures (wh_heal_queued_digest_epochs with integrity_epoch_heal_per_cycle), since the cycle
  -- now closes one epoch per call and a heal in each call would drain its budget once per epoch.
  closed := v_total;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_close_digest_epochs(TIMESTAMPTZ, INTEGER, INTEGER, UUID[]) IS
'Advances each lane''s contiguous epoch frontier, folding closable epochs from the event store. An epoch closes only when the settled max lies beyond it AND no unsettled event sits in its range (redelivery can land a fresh event with an old origin sequence). Runs on the maintenance cadence; the emit chain is untouched. 193: lanes are found from the frontiers, the digest buckets, the integrity ledger and the lane index, one index entry per lane, never by reading the event store row by row. 593 (#2572): re-checked a bounded batch of queued sealed received epochs after closing, which 1337 (#3087) moved to its own statement, run once per maintenance cycle. 1329 (#3087): an epoch''s range is read once, by the write of its fold, which also answers whether an unsettled event sits in it. 1337 (#3087): a call stops at its budget, visiting no lane after it; the maintenance cycle calls it once per epoch. 1337 (#3087): the budget counts epochs read, closed or found blocked; lanes in p_skip_lanes are not visited, and the lanes found blocked are answered in blocked_lanes, so a maintenance cycle reads each once.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── close_digest_epochs: the same signature and answer, through wh_close_digest_epochs with no lane skipped ──
-- <docs>resilience/stream-integrity</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_NothingLeftToClose_CostFollowsTheLanesNotTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_FindsTheLocalLaneAndEveryReceivedLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_ReceivedLaneWithoutDigestBuckets_IsStillALaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_ARegisteredLane_IsVisitedFromItsFrontierAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_LocalEventsWithoutABucket_BecomeALaneOnceFoldedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_LedgerOnlyOrigin_GetsAFrontierRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_StarvedLane_GoesFirstUnderTheBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_ABudgetOfOne_ClosesOneEpoch_AndVisitsNoLaneAfterItAsync</tests>
-- <docs>resilience/stream-integrity#healing-epochs-that-drifted</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AClosureStatement_LeavesTheHealQueue_ToItsCycleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:ACycle_ThatClosesSeveralEpochs_HealsOnce_WithItsBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.OneRead.cs:CloseDigestEpochs_OnTheLocalLane_ReadsTheEpochOnce_ItsFoldAnswersWhetherItIsSettledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.OneRead.cs:CloseDigestEpochs_OnAConsumer_ReadsEachEpochOnce_ReceivedAndLocalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_FreshArrivalWithOldOriginSequence_BlocksThatEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_AFreshEventTheFoldDoesNotCount_StillBlocksItsEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_PermanentTrickle_StallEscapeClosesAnywayAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.close_digest_epochs(
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER,
  p_max_epochs     INTEGER
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
BEGIN
  -- 1337 (#3087): the body lives in wh_close_digest_epochs, which also answers the lanes it found blocked.
  RETURN (SELECT c.closed FROM __SCHEMA__.wh_close_digest_epochs(p_now, p_settle_seconds, p_max_epochs, '{}'::uuid[]) c);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.close_digest_epochs(TIMESTAMPTZ, INTEGER, INTEGER) IS
'Advances each lane''s contiguous epoch frontier, folding closable epochs from the event store, and answers the epochs closed. 1337 (#3087): wh_close_digest_epochs with no lane skipped; see its comment.';
