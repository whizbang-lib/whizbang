-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1016_TheClaimPollKeepsThePlansOfItsProbes.sql
-- Date: 2026-12-07
-- Description: The claim poll keeps the plans of its probes between polls (#2919).
--
--              claim_work runs under plan_cache_mode = force_custom_plan (157), so every statement of every poll is
--              planned again, on every instance, several times a second. Measured on PostgreSQL 17 over 20,000 rows
--              per queue held by a live peer (a poll that finds nothing to take): 4.2 to 4.9 ms per poll, about 3 ms of
--              it planning. 157 forced custom plans because a plan kept from a poll of empty tables scanned them once
--              they filled; since 207 the poll refreshes a queue table's statistics itself when they fall far behind,
--              and that analyze replaces every kept plan of the table, so a kept plan no longer outlives an empty
--              table. Not every statement may keep its plan: measured with every statement of the poll left to the
--              plan cache, the acquisitions and the re-offer walks ran 40 to 50 percent slower on their kept plans,
--              and each expired-lease guard (EXISTS ... lease_expiry < now) kept a plan that cannot know how many
--              leases have expired, chose a sequential scan, and read every held row on every poll (48 ms over
--              200,000 perspective events).
--
--              So the statements that keep their plans are only the poll's probes, each in a helper declared with
--              plan_cache_mode = auto, and everything else is planned for every call as before:
--                _wh_claim_has_work        whether any queue holds pending work (three probes, no parameter).
--                _wh_claim_idle_oldest     the age of the oldest idle-band row the instance may take, read from the
--                                          idle band's arrival index as before.
--                _wh_claim_rank            the instance's rank among the live instances eligible for work, over the
--                                          instance registry (a few rows).
--                _wh_claim_acquisition_open  the outbox and perspective-event acquisition guards: an unowned pending
--                                          row, or a held lease that ran out. The lease guard reads the earliest lease
--                                          from the lease-expiry index (158) and compares it with the poll's time,
--                                          which answers the same question with a plan that has nothing left to guess.
--              The inbox guards, the owner's renewal of its own expired inbox leases, the re-offer walks and every
--              acquisition stay in claim_work and are planned per call: the inbox lease guard is answered by an index
--              only some databases have built (idx_inbox_state_lease_order, built concurrently), and the others are
--              the statements whose best plan follows the tables.
--
--              Cost: none added. Each probe statement moves into a helper the poll calls in its place; the helpers
--              write nothing. Measured in one run, before and after (ClaimPlanningMeasureTests): a poll over 20,000 held
--              rows per queue 4.86 to 2.91 ms at the median and 7.58 to 4.52 ms at p95; an acquiring poll over an
--              unowned backlog 81.0 to 78.3 ms at the median and 143 to 124 ms at p95.
--
-- Reversal: reversible (the down file restores 740's claim_work verbatim and drops the helpers)
-- Dependencies: 158 (idx_outbox_lease_expiry, idx_perspective_lease_expiry), 207 (wh_refresh_stale_queue_statistics),
--               740 (claim_work, its last word)
-- Objects: _wh_claim_has_work, _wh_claim_idle_oldest, _wh_claim_rank, _wh_claim_acquisition_open, claim_work

-- ── _wh_claim_has_work: whether any queue holds pending work (claim_work's first probe, 150) ──
-- <docs>fundamentals/work-coordinator/claim-loop#planning</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimPlanCacheTests.cs:ASteadyPoll_PlansItsProbesOnce_AndReadsNoBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimPlanCacheTests.cs:TheProbes_KeepTheirPlans_AndEverythingElsePlansPerCallAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_claim_has_work() RETURNS BOOLEAN AS $$
BEGIN
  -- 115: coalesce-pending rows are not claim-pump work, they wait for the coalesce worker. 462: no probe of the
  -- receptor-processing table, which nothing writes.
  RETURN EXISTS (SELECT 1 FROM __SCHEMA__.wh_outbox WHERE processed_at IS NULL AND coalesce_group IS NULL LIMIT 1)
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_inbox_state WHERE processed_at IS NULL LIMIT 1)
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_events WHERE processed_at IS NULL LIMIT 1);
END;
$$ LANGUAGE plpgsql SET plan_cache_mode = auto;

COMMENT ON FUNCTION __SCHEMA__._wh_claim_has_work() IS
  'Whether any queue holds pending work: claim_work''s first probe (150), which ends an empty poll. 1016 (#2919): a '
  'helper of its own, under plan_cache_mode = auto, so the probe keeps its plan between polls; claim_work plans its '
  'other statements per call (157).';

-- ── _wh_claim_idle_oldest: the age of the oldest idle-band row the instance may take (167) ──
-- <docs>fundamentals/work-coordinator/claim-loop#planning</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimPlanCacheTests.cs:ASteadyPoll_PlansItsProbesOnce_AndReadsNoBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimPlanCacheTests.cs:TheProbes_KeepTheirPlans_AndEverythingElsePlansPerCallAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_claim_idle_oldest(
  p_instance_id UUID,
  p_now TIMESTAMPTZ
) RETURNS INTERVAL AS $$
DECLARE
  v_oldest INTERVAL;
BEGIN
  -- MIN of the timestamp rather than MAX of the age: the aggregate has to be over an indexed COLUMN for the planner to
  -- answer it by walking to the first qualifying entry and stopping. LEAST ignores NULLs, so a band empty on one side
  -- still reports the other, and empty on both leaves this NULL, which claim_work reads as nothing to admit.
  SELECT p_now - LEAST(
    (SELECT MIN(i.received_at)
     FROM __SCHEMA__.wh_inbox_state i
     WHERE i.processed_at IS NULL
       AND i.is_event = TRUE
       AND i.priority > 399
       AND (i.instance_id = p_instance_id OR i.instance_id IS NULL OR i.lease_expiry < p_now)
       AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)),
    (SELECT MIN(pe.created_at)
     FROM __SCHEMA__.wh_perspective_events pe
     WHERE pe.processed_at IS NULL
       AND pe.priority > 399
       AND (pe.instance_id = p_instance_id OR pe.instance_id IS NULL OR pe.lease_expiry < p_now)
       AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now))
  ) INTO v_oldest;
  RETURN v_oldest;
END;
$$ LANGUAGE plpgsql SET plan_cache_mode = auto;

COMMENT ON FUNCTION __SCHEMA__._wh_claim_idle_oldest(UUID, TIMESTAMPTZ) IS
  'The age of the oldest idle-band row (priority above 399) the instance may take, inbox or perspective event, or NULL '
  'when there is none: claim_work''s idle admission (167). 1016 (#2919): a helper of its own, under plan_cache_mode = '
  'auto, so the probe keeps its plan between polls.';

-- ── _wh_claim_rank: the instance's rank among the live instances eligible for work (204, 229) ──
-- <docs>fundamentals/work-coordinator/claim-loop#planning</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimPlanCacheTests.cs:ASteadyPoll_PlansItsProbesOnce_AndReadsNoBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimPlanCacheTests.cs:TheProbes_KeepTheirPlans_AndEverythingElsePlansPerCallAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_claim_rank(
  p_instance_id UUID
) RETURNS TABLE(
  rank_out INTEGER,
  count_out INTEGER
) AS $$
BEGIN
  RETURN QUERY
  SELECT ranked.instance_rank, ranked.active_instance_count
  FROM (
    SELECT live.instance_id,
           (ROW_NUMBER() OVER (ORDER BY live.instance_id) - 1)::INTEGER AS instance_rank,
           COUNT(*) OVER ()::INTEGER AS active_instance_count
    FROM (
      -- 204 (#1286): the liveness rule. A fresh heartbeat, or a direct instance whose alive-lock is held: the slow
      -- cadence of a lock holder never counts it out, and a direct instance that lost its lock is judged by its
      -- heartbeat at once, like a pooled one. The lock is consulted only for a direct row past the cutoff (the OR
      -- short-circuits), as a hashed subplan built once per claim.
      -- 229 (#1638): and only a peer eligible for work is counted (wh_instance_is_eligible_for_work): alive is not
      -- ready, and a starting or draining peer's share must go to the others at once. Read from the rows this scan
      -- already reads; the caller is counted below whatever its own row says, as it always was.
      SELECT si.instance_id
      FROM __SCHEMA__.wh_service_instances si
      WHERE __SCHEMA__.wh_instance_liveness(si, si.instance_id IN (SELECT h.instance_id FROM __SCHEMA__.wh_direct_alive_lock_holders() h))
        AND __SCHEMA__.wh_instance_is_eligible_for_work(si)
      UNION
      SELECT p_instance_id
    ) live
  ) ranked
  WHERE ranked.instance_id = p_instance_id;
END;
$$ LANGUAGE plpgsql SET plan_cache_mode = auto;

COMMENT ON FUNCTION __SCHEMA__._wh_claim_rank(UUID) IS
  'The instance''s rank (from 0) and the number of live instances eligible for work, the instance itself always '
  'counted: claim_work''s self-ranking when it holds no current partition assignment (204, 229). 1016 (#2919): a '
  'helper of its own, under plan_cache_mode = auto, so the probe keeps its plan between polls.';

-- ── _wh_claim_acquisition_open: the outbox and perspective-event acquisition guards (158) ──
-- <docs>fundamentals/work-coordinator/claim-loop#planning</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimPlanCacheTests.cs:ASteadyPoll_PlansItsProbesOnce_AndReadsNoBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimPlanCacheTests.cs:TheProbes_KeepTheirPlans_AndEverythingElsePlansPerCallAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimPlanCacheTests.cs:TheAcquisitionGuard_OpensForAnUnownedRow_AndForALeaseThatRanOut_AndOnlyThenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_claim_acquisition_open(
  p_queue SMALLINT,
  p_now TIMESTAMPTZ
) RETURNS BOOLEAN AS $$
BEGIN
  -- 158: two index probes, not one scan: unowned rows under instance_id IS NULL, and a held lease that ran out. The
  -- second reads the earliest held lease, the head of the lease-expiry index, and compares it with the poll's time:
  -- the same answer as testing lease_expiry < now, with no parameter in the index read, so the plan kept for it is
  -- the plan made for it (#2919). NULL (no held lease) is no expired lease.
  IF p_queue = 0 THEN
    RETURN EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_outbox
             WHERE processed_at IS NULL
               AND coalesce_group IS NULL  -- 115: pending singles are never orphan-claimable
               AND instance_id IS NULL
             LIMIT 1)
        OR COALESCE((
             SELECT min(o.lease_expiry) FROM __SCHEMA__.wh_outbox o
             WHERE o.processed_at IS NULL
               AND o.coalesce_group IS NULL
               AND o.instance_id IS NOT NULL) < p_now, FALSE);
  END IF;
  RETURN EXISTS (
           SELECT 1 FROM __SCHEMA__.wh_perspective_events
           WHERE processed_at IS NULL
             AND instance_id IS NULL
           LIMIT 1)
      OR COALESCE((
           SELECT min(pe.lease_expiry) FROM __SCHEMA__.wh_perspective_events pe
           WHERE pe.processed_at IS NULL
             AND pe.instance_id IS NOT NULL) < p_now, FALSE);
END;
$$ LANGUAGE plpgsql SET plan_cache_mode = auto;

COMMENT ON FUNCTION __SCHEMA__._wh_claim_acquisition_open(SMALLINT, TIMESTAMPTZ) IS
  'Whether an acquisition has anything it could take: an unowned pending row, or a held lease that ran out (158). '
  'p_queue 0 is the outbox, any other value the perspective events. 1016 (#2919): a helper of its own, under '
  'plan_cache_mode = auto, so the guards keep their plans between polls; the lease guard compares the earliest held '
  'lease with the poll''s time, so its kept plan reads the head of the lease-expiry index whatever the parameters.';

-- ---------------------------------------------------------------------------------------------
-- claim_work: copied from its last word (740), with the 1016 delta: its probes run in the _wh_claim_* helpers above.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('claim_work');

-- <docs>fundamentals/work-coordinator/claim-loop</docs>
-- <docs>fundamentals/identity/whizbang-ids#a-receptor-invoked-locally</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimDerivationSchemeSqlTests.cs</tests>
-- <docs>fundamentals/work-coordinator/claim-loop#the-claim-runs-only-what-can-find-work</docs>
-- <docs>fundamentals/work-coordinator/per-stream-drain#working-set-budget</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimInboxWorkingSetSqlTests.cs:ClaimWork_WithoutInboxAcquisition_LeasesNoNewInboxRow_AndStillReOffersWhatItHoldsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimInboxWorkingSetSqlTests.cs:ClaimWork_WithoutInboxAcquisition_StillAcquiresPerspectiveWorkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimFixedCostSqlTests.cs:InboxReOffer_AnInstanceHoldingOneLane_WalksOnlyThatLane_AndOffersItsStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimFixedCostSqlTests.cs:InboxReOffer_ALaneHoldingOnlyUnfetchableRows_IsStillWalked_AndOffersNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimFixedCostSqlTests.cs:Claim_AnInstanceHoldingNothing_RunsNoReOfferWalkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimFixedCostSqlTests.cs:PerspectiveReOffer_AnInstanceHoldingOneBucket_WalksOnlyThatBucket_AndOffersItsStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimFixedCostSqlTests.cs:PerspectiveReOffer_TheIdleBucketWhileWithheld_IsNotOffered_AndNotWalkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldBackEventsDoNotCrowdTheReOfferTests.cs:OneStreamReOffer_PassesOverAHeldBackEvent_ToAFetchableCheckpointAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldBackEventsDoNotCrowdTheReOfferTests.cs:HeldBackStream_OnceItsPredecessorIsHeldToo_IsStoredAndReOfferedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimReofferPlanShapeTests.cs:TheReOfferWalk_ReadsTheWorkTableOnlyThroughItsHeldLanesIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkSqlTests.cs:ClaimWork_OutboxHasUnprocessedWork_ReturnsThatWorkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimOrphanedAcquisitionBoundSqlTests.cs:ClaimWork_DoesNotAcquireMoreThanItsCallerAskedForAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BucketAwareClaimSqlTests.cs:ClaimOrphanedInbox_BackgroundStreams_KeepAFloorOfTheBatchAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdleBandHeldRowReOfferTests.cs:WhileBusy_AnIdleBandCommandTheClaimLeases_IsReOfferedToTheDrainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdleBandHeldRowReOfferTests.cs:AnIdleBandCommandPastMaxAttempts_ReclaimedAfterItsLeaseLapses_ReachesTheDrainEveryCycleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunSqlTests.cs:ClaimWork_OneLongStream_DrainsInRunsNotRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunSqlTests.cs:ClaimWork_ReOffersOneRowPerHeldStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunSqlTests.cs:ClaimWork_OutboxAcquisitionFillsItsBound_RaisesTheFullNoticeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkRegistrationSqlTests.cs:ClaimWork_HeldOpen_AHeartbeatForTheSameInstanceDoesNotWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkRegistrationSqlTests.cs:ClaimWork_HeldOpen_TheRegistrationCallDoesNotWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkRegistrationSqlTests.cs:ClaimWork_StaleRegistration_LeavesTheRowAlone_AndAsksForRegistrationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkRegistrationSqlTests.cs:ClaimWork_MissingRegistration_DoesNotInsertIt_AndAsksForRegistrationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkRegistrationSqlTests.cs:ClaimWork_StaleOwnRegistration_StillRanksItselfAmongTheLiveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkRegistrationSqlTests.cs:ClaimWork_MissingOwnRegistration_StillRanksItselfAmongTheLiveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimLedgerLockOrderSqlTests.cs:ClaimWork_LedgerRowsOfEveryAcquisition_AreTakenInOneStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimLedgerLockOrderSqlTests.cs:ClaimWork_AStreamLeasedByTwoAcquisitions_IsWrittenOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimLedgerLockOrderSqlTests.cs:ConcurrentInboxClaims_WithNoInstanceEverRegistered_NeverDeadlockAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimLedgerLockOrderSqlTests.cs:ConcurrentOutboxAndInboxClaims_WithNoInstanceEverRegistered_NeverDeadlockAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionAssignmentSqlTests.cs:ClaimWork_WithTheCurrentAssignment_RanksByItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionAssignmentSqlTests.cs:ClaimWork_WithASupersededAssignment_RanksItselfAndAsksForARefreshAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionAssignmentSqlTests.cs:ClaimWork_WithAnExpiredAssignment_RanksItselfAndAsksForARefreshAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionAssignmentSqlTests.cs:ClaimWork_WhenNotAMemberOfTheCurrentAssignment_RanksItselfWithoutANoticeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AliveLockLivenessSqlTests.cs:Rank_ADirectPeerOnTheSlowCadenceHoldingItsLock_IsCountedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AliveLockLivenessSqlTests.cs:Rank_ADirectPeerWhoseLockIsReleased_IsCountedOutAtOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AliveLockLivenessSqlTests.cs:Rank_APooledPeerPastTheCutoff_IsCountedOutWhateverLockItsSessionHoldsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AliveLockLivenessSqlTests.cs:Notice_ADirectCallerHoldingItsLock_IsNotAskedToRegisterBetweenSlowBeatsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AliveLockLivenessSqlTests.cs:Notice_APooledCallerPastTheCutoff_IsStillAskedToRegisterAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Rank_APeerInMigrating_IsNotCounted_SoTheCallerCoversEveryPartitionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Rank_APeerThatReachesAcceptingCommands_IsCountedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Rank_ADrainingPeer_ItsShareMovesToTheCallerAtOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Rank_ADirectPeerHoldingItsLockInMigrating_IsNotCountedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Rank_AnOlderPeerThatRecordsNoPhase_IsCountedAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Rank_ACallerThatIsNotYetEligible_StillCountsItselfAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Claim_ADrainingCaller_StillClaimsItsShareAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Claim_ACallerThatRecordsNoPhase_StillClaimsItsShareAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Claim_ARefusedCallerWhoseRowIsStale_IsStillAskedToRegisterAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Notice_ACallerWhoseRowRecordsAnotherPhase_IsAskedToRegisterAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Notice_ACallerWhoseRowRecordsItsPhase_IsNotAskedToRegisterAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Notice_ADrainingCallerWhoseRowSaysSo_IsNotAskedToRegisterAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkEligibilitySqlTests.cs:Notice_ACallerThatSaysNothingOfItsPhase_IsJudgedAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LivenessRuleReadersSqlTests.cs:Rank_ADirectPeerThatLostItsLock_IsNotCountedPastOneBeatAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LivenessRuleReadersSqlTests.cs:Rank_ADirectPeerWithoutItsLock_IsCountedInsideOneBeatAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LivenessRuleReadersSqlTests.cs:Rank_APeerInsideItsOwnWindow_IsCountedPastTheOldThirtySecondCutoffAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LivenessRuleReadersSqlTests.cs:Caller_LiveByTheRule_IsNotAskedToReRegisterAsync</tests>
-- <docs>fundamentals/work-coordinator/claim-loop#an-owner-renews-the-leases-it-let-run-out</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnerLeaseRenewalSqlTests.cs:Claim_AHeldRowWhoseLeaseRanOut_OnAStreamItsRankOwns_IsRenewedAndOffered_WithoutAnAttemptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnerLeaseRenewalSqlTests.cs:Claim_ARenewedStream_IsLeasedInTheLedgerToTheRenewingInstanceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnerLeaseRenewalSqlTests.cs:Claim_EveryExpiredRowOfARenewedStream_IsRenewedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnerLeaseRenewalSqlTests.cs:Claim_AHeldRowWhoseLeaseIsLive_KeepsItsLeaseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnerLeaseRenewalSqlTests.cs:Claim_PastTheAcquisitionBound_TheRestOfItsExpiredRowsAreRenewed_NotChargedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnerLeaseRenewalSqlTests.cs:Claim_RenewsAtMostTheClaimWindow_OldestLeaseFirstAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnerLeaseRenewalSqlTests.cs:Claim_WhenTheInstanceCountChanged_AndThePartitionFallsToALivePeer_LeavesTheRowToAcquisitionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnerLeaseRenewalSqlTests.cs:Claim_WhenThePartitionFallsToAPeer_ButTheHoldersLedgerLeaseIsLive_RenewsTheRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnerLeaseRenewalSqlTests.cs:Claim_WhenALivePeerHoldsTheStream_LeavesTheRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnerLeaseRenewalSqlTests.cs:Claim_WithStealingAllowed_TheRenewalStillDoesNotSteal_AcquisitionDoesAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkPlanShapeTests.ExpiredLeases.cs:ClaimWork_HeldRowsWhoseLeaseRanOut_AreRenewed_AndTheNextPollDoesNotPassOverThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkPlanShapeTests.ExpiredLeases.cs:ClaimWork_RenewingExpiredLeases_ReadsThemThroughTheLeaseOrderIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimReofferWalkCostSqlTests.cs:PerspectiveReOffer_OnStatisticsThatSayEveryLeaseLapsed_ReadsWhatItHolds_OncePerStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimReofferWalkCostSqlTests.cs:InboxReOffer_OnStatisticsThatSayEveryLeaseLapsed_ReadsWhatItHolds_OncePerStreamAsync</tests>
-- <docs>fundamentals/work-coordinator/claim-loop#the-re-offer-walk-start</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWalkSeedSqlTests.cs:ClaimWork_AsInstalled_DrawsEveryWalkStartThroughTheSeedableStartAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWalkSeedSqlTests.cs:ClaimWork_Seeded_ReOffersTheHeldStreamsThatFollowTheSeed_InStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Performance/ClaimPollPerCallCostScenarioTests.cs:ClaimPollPerCallCost_TwoFillsOfOneDepth_AreOneWorkloadAtOneCostAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:Perspective_TheMapMovesThePartition_TheNewOwnerClaimsTheStream_AndTheStoredOwnerNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:AClaimerOutsideTheMap_ClaimsNothing_InAnyQueueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:WithNoValidMap_NothingIsClaimed_AndTheClaimSaysSoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:AnAssignerLapse_DoesNotStallClaims_WhileTheMapsMembersAreLiveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:Inbox_AnExpiredLeaseOnAPartitionThatMovedAway_IsNotRenewedByItsHolderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:SwitchOff_TheStoredOwnerKeepsItsStream_AsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ClaimPathsDecideThroughTheOwnershipTableGuardTests.cs:EveryClaimFunction_DecidesThroughWhIOwn_AndRanksOnlyInTheLegacyBranchAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionMapClaimSqlTests.cs:ClaimWork_Outbox_WithAMap_TakesThePartitionsTheMapGivesIt_NotItsResidueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionMapClaimSqlTests.cs:ClaimWork_WithAMapButAStaleVersion_RanksItselfByTheResidueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionMapClaimSqlTests.cs:ClaimWork_WithAMapThatLeavesItOut_RanksItselfByTheResidueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionMapClaimSqlTests.cs:ClaimWork_HeldInboxLeases_AreRenewedOnlyOnPartitionsTheMapGivesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimPlanCacheTests.cs:ASteadyPoll_PlansItsProbesOnce_AndReadsNoBacklogAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.claim_work(
  p_instance_id UUID,
  p_service_name TEXT,
  p_host_name TEXT,
  p_process_id INTEGER,
  p_max_streams INTEGER DEFAULT 1000,
  p_partition_count INTEGER DEFAULT 10000,
  p_lease_seconds INTEGER DEFAULT 300,
  p_fresh_share DOUBLE PRECISION DEFAULT 0.5,
  p_max_rows INTEGER DEFAULT NULL,
  p_allow_steal BOOLEAN DEFAULT FALSE,
  p_max_perspective_streams INTEGER DEFAULT NULL,
  -- 167: the idle band. The CALLER owns settledness -- it already tracks the dwell for housekeeping
  -- -- and passes it in. Computing it here would mean counting the backlog on every poll, which is
  -- the cost the claim is measured against.
  p_idle_settled BOOLEAN DEFAULT FALSE,
  p_idle_trickle_after INTERVAL DEFAULT INTERVAL '30 minutes',
  p_idle_trickle_slice INTEGER DEFAULT 10,
  p_idle_force_after INTERVAL DEFAULT INTERVAL '4 hours',
  -- 171: the outbox's own row bound, independent of the stream window. NULL is the previous
  -- behavior: acquisition bounded by p_max_streams rows.
  p_max_outbox_rows INTEGER DEFAULT NULL,
  -- 171: how many consecutive rows one outbox stream may lease per claim. NULL (or 1) is the
  -- previous behavior: one row per chosen head.
  p_outbox_run_length INTEGER DEFAULT NULL,
  -- 203 (#1254): the partition assignment the caller has cached, by version. When it is still the published one and
  -- its lease has not run out, this instance's rank and the member count come from it instead of from ranking the
  -- heartbeat rows; otherwise the claim ranks itself as before and raises
  -- NOTICE 'whizbang.partition_assignment_stale=true' so the caller refreshes. NULL: no assignment, rank as before.
  p_assignment_epoch BIGINT DEFAULT NULL,
  p_assignment_revision BIGINT DEFAULT NULL,
  -- 204 (#1286): whether the caller holds its session alive-lock right now. A direct caller holding it is live by
  -- the lock, so its registration is not reported stale between the slow beats of its heartbeat.
  p_alive_lock_held BOOLEAN DEFAULT FALSE,
  -- 229 (#1638): the lifecycle phase the caller announces. When its row records another phase (a transition write that
  -- was lost, or overwritten by a beat built before it), the registration is reported stale and the caller's
  -- registration writes the phase, so a ready instance cannot stay ineligible for work while it claims. NULL (an older
  -- caller): the row is judged by liveness alone, as before.
  p_lifecycle_phase TEXT DEFAULT NULL,
  -- 390 (#1853): whether to lease new inbox rows on this poll. The caller passes FALSE while the inbox rows it holds in
  -- memory are at their byte budget, so rows its drain would only hand back are not leased; the inbox it already holds
  -- is re-offered as before, and every other acquisition is untouched.
  p_acquire_inbox BOOLEAN DEFAULT TRUE,
  -- 740 (#2633): the calling build's derivation scheme, handed to the inbox acquisition, which stamps it on a row's
  -- first claim. NULL (a build before 740) stamps nothing.
  p_derivation_scheme SMALLINT DEFAULT NULL
) RETURNS TABLE(
  source VARCHAR(20),           -- __CATEGORY_OUTBOX__ | __CATEGORY_INBOX__ | 'perspective_stream'
  work_id UUID,
  work_stream_id UUID,
  partition_number INTEGER,
  destination VARCHAR(200),
  message_type VARCHAR(500),
  envelope_type VARCHAR(500),
  message_data TEXT,
  metadata JSONB,
  status INTEGER,
  attempts INTEGER,
  is_newly_stored BOOLEAN,
  is_orphaned BOOLEAN,
  perspective_name VARCHAR(200),
  priority INTEGER,             -- 150: the inbox row's effective priority (NULL for other sources)
  received_at TIMESTAMPTZ       -- 150: the inbox row's arrival (NULL for other sources)
) AS $$
DECLARE
  c_source_outbox CONSTANT VARCHAR(20) := __CATEGORY_OUTBOX__;
  c_source_inbox CONSTANT VARCHAR(20) := __CATEGORY_INBOX__;
  v_has_any_work BOOLEAN;
  -- 167: the idle band's admission, decided once per poll in the outer block. 170: it bounds inbox
  -- ACQUISITION and the perspective lane loop; the inbox re-offer no longer reads it.
  v_idle_admitted BOOLEAN := FALSE;  -- may the idle band be claimed at all on this poll
  v_idle_capped BOOLEAN := FALSE;    -- admitted by trickle, so bounded to a slice
  -- What to hand acquisition: 0 withheld, NULL full width, N a trickle slice.
  v_idle_acquire_rows INTEGER := 0;
  v_idle_oldest INTERVAL;            -- age of the oldest idle row this instance can see
BEGIN
  -- 157: this function runs under plan_cache_mode = force_custom_plan (see its closing clause), so
  -- the plans below and in the acquisition functions it calls are made for the tables as they are
  -- at each poll, never kept from a poll that found them empty. 1016 (#2919): except its probes, which
  -- run in the _wh_claim_* helpers under their own plan_cache_mode = auto and keep their plans.
  -- Empty-call short-circuit: cheap indexed EXISTS lookups on partial indexes.
  -- Each LIMIT 1 against an existing partial index is sub-millisecond when buffer-cached.
  -- 115: coalesce-pending rows are not claim-pump work, they wait for the coalesce worker.


  -- 1016 (#2919): the probe keeps its plan between polls (_wh_claim_has_work); the claim's own statements below are
  -- planned for every call.
  v_has_any_work := __SCHEMA__._wh_claim_has_work();
  -- 462: no probe of the receptor-processing table. Nothing writes it, so the probe found nothing on every poll.

  IF NOT v_has_any_work THEN
    RETURN;  -- empty result set; orphan-claim sub-functions never invoked
  END IF;

  -- 207 (#1349): plan the acquisitions below on statistics that describe the tables as they are. A queue table
  -- analyzed while empty and filled since, with its autovacuum worker stuck behind the claim scans, made every
  -- candidate index look free, and one claim read the backlog once per stream it captured. On a healthy database
  -- this is a catalog read per table and analyzes nothing; autovacuum always gets there first.
  PERFORM __SCHEMA__.wh_refresh_stale_queue_statistics();

  -- Non-empty path: claim outbox work and return it.
  DECLARE
    v_now TIMESTAMPTZ := NOW();
    v_lease_expiry TIMESTAMPTZ := v_now + (p_lease_seconds || ' seconds')::INTERVAL;
    v_stale_cutoff TIMESTAMPTZ := v_now - INTERVAL '30 seconds';
    v_rank INTEGER;
    -- 203: set when the cached assignment passed the fence and supplied the rank.
    v_assigned BOOLEAN := FALSE;
    -- 300 (#1636): the caller's own row, read once by the registration probe.
    v_caller __SCHEMA__.wh_service_instances%ROWTYPE;
    v_caller_found BOOLEAN;
    v_count INTEGER;
    -- 566 (#2558): the published partition map, read with the rank when the caller's assignment passes the fence; NULL
    -- otherwise, so a claim that ranks itself ranks by modulo as before.
    v_owners SMALLINT[];
    -- v0.661: track per-category RETURN QUERY rowcount so the drain-mode hint
    -- can be derived from ROW_COUNT instead of four fresh COUNT(*) queries.
    v_outbox_rows INTEGER := 0;
    v_inbox_rows INTEGER := 0;
    v_perspective_rows INTEGER := 0;
    -- 171: the outbox acquisition's row bound and what it actually leased, for the full notice.
    v_outbox_bound INTEGER := COALESCE(p_max_outbox_rows, p_max_streams);
    v_outbox_acquired INTEGER := 0;
    -- 158: the lane walks that re-offer held inbox and perspective streams.
    v_bucket INTEGER;
    v_is_event BOOLEAN;
    v_start UUID;
    v_remaining INTEGER;
    v_rows INTEGER;
    -- 202 (#1256): every stream the acquisitions below lease work on, with its partition number, in step. The
    -- acquisitions no longer write the stream ledger themselves; it is written once, after the last of them.
    v_ledger_streams UUID[] := '{}';
    v_ledger_partitions INTEGER[] := '{}';
    -- 367: whether this instance holds any pending row in each re-offer lane, read once before the walks. Inbox lanes
    -- are indexed bucket * 2 + 1 for commands and bucket * 2 + 2 for events; perspective buckets are bucket + 1.
    v_inbox_lanes_held BOOLEAN[];
    v_perspective_buckets_held BOOLEAN[];
    -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
    v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  BEGIN
    -- 167: whether the idle band may be claimed at all on this poll.
    --
    -- Idle work is work nobody waits for, so it is withheld while the service is busy. A bucket that
    -- is withheld can starve, and its first occupant is auditing, so withholding is bounded by TIME
    -- rather than by the service happening to go quiet:
    --
    --   settled            -> drain at full width, which is the point of the band
    --   older than force   -> drain at full width anyway, however busy. The floor.
    --   older than trickle -> take a slice, so progress is never zero
    --   otherwise          -> withheld
    --
    -- One probe against the held-lane index answers all three, and only when the instance holds idle
    -- work at all: no idle rows, no cost.
    -- CLAIMABLE idle work, not merely work this instance already holds. An earlier draft asked only
    -- about held rows, which cannot admit anything: idle rows arrive unowned, so the band could
    -- never be entered, nothing was ever leased, and the probe went on reporting nothing to do. The
    -- band must be admitted on what this instance COULD take.
    --
    -- Both tables, because the band's first occupant is auditing and audit lands in perspective
    -- events; a gate derived from the inbox alone would withhold a perspective backlog for ever.
    --
    -- MIN of the timestamp rather than MAX of the age: the aggregate has to be over an indexed
    -- COLUMN for the planner to answer it by walking to the first qualifying entry and stopping.
    -- MAX(v_now - received_at) is an expression, and costs a pass over the whole band instead.
    -- LEAST ignores NULLs in Postgres, so a band empty on one side still reports the other, and
    -- empty on both leaves this NULL, which is the "nothing to admit" case below.
    -- 1016 (#2919): read by _wh_claim_idle_oldest, which keeps its plan between polls.
    v_idle_oldest := __SCHEMA__._wh_claim_idle_oldest(p_instance_id, v_now);

    IF v_idle_oldest IS NULL THEN
      v_idle_admitted := FALSE;
    ELSIF p_idle_settled OR v_idle_oldest >= p_idle_force_after THEN
      v_idle_admitted := TRUE;
    ELSIF v_idle_oldest >= p_idle_trickle_after THEN
      v_idle_admitted := TRUE;
      v_idle_capped := TRUE;
    END IF;

    -- Inbox acquisition and the perspective re-offer are both derived from the one decision above.
    IF NOT v_idle_admitted THEN
      v_idle_acquire_rows := 0;
    ELSIF v_idle_capped THEN
      v_idle_acquire_rows := GREATEST(p_idle_trickle_slice, 0);
    ELSE
      v_idle_acquire_rows := NULL;
    END IF;
    -- 196 (#1226): the claim reads this instance's registration and never writes it. It used to
    -- repair a missing or stale row here, inside the claim's transaction, and the row stayed locked
    -- until the claim committed: record_heartbeat for this instance then waited for the whole claim,
    -- so a slow claim made the heartbeat late and a late heartbeat made the next claim hold the row.
    --
    -- A missing or stale row is reported instead, and the caller registers in a statement of its
    -- own once this claim has returned. On the healthy path that costs one primary-key probe, the
    -- one the repair's guard already paid.
    -- 204 (#1286): a direct caller that holds its alive-lock is live by the lock, which is how its peers rank it, so a
    -- row older than the cutoff is not stale for it: its heartbeat runs on the slow cadence while it holds the lock.
    -- 229 (#1638): and a row that records another phase than the one the caller announces is stale as well; the same
    -- primary-key probe reads it, so the check costs nothing.
    -- 300 (#1636): the same primary-key probe reads the caller's row once, for the registration check and for whether
    -- the caller may claim at all. No second lookup: the probe already fetched this row.
    SELECT * INTO v_caller FROM __SCHEMA__.wh_service_instances WHERE instance_id = p_instance_id;
    v_caller_found := FOUND;
    IF NOT v_caller_found
       OR NOT __SCHEMA__.wh_instance_liveness(v_caller, p_alive_lock_held)
       OR NOT (p_lifecycle_phase IS NULL OR v_caller.lifecycle_phase = p_lifecycle_phase) THEN
      RAISE NOTICE 'whizbang.instance_registration_stale=true';
    END IF;

    -- 300 (#1636): a caller whose own row says it may not claim (not eligible for work, and not draining) gets nothing.
    -- Its share is already its peers': they rank it out (229) and the assigner leaves it out (229), so refusing it
    -- leaves nothing unclaimed. A caller with no row is served as before: a running instance whose row was reaped, or
    -- one that has not registered yet, re-registers on the notice above and is ranked as live meanwhile.
    IF v_caller_found AND NOT __SCHEMA__.wh_instance_may_claim(v_caller) THEN
      RETURN;
    END IF;

    -- 566 (#2554): in map mode nothing ranks itself. Every acquisition below decides through wh_i_own, the published
    -- map's ownership table, and a claimer with no valid map claims nothing and waits: the map is valid while its lease
    -- runs, and past its lease while every one of its members is live, so an assigner lapse never stalls claims. The
    -- caller's cached version is not consulted: the ownership table is the map, read in this statement.
    IF v_map AND NOT __SCHEMA__.wh_partition_map_is_valid() THEN
      RAISE NOTICE 'whizbang.partition_map_unavailable=true';
      RETURN;
    END IF;

    -- The rank counts this instance as live whatever its row says: it is running this claim. Ranked
    -- as absent it would fall to a solo rank and widen its claim over every peer's partitions until
    -- its registration lands. Peers are ranked as before, on a fresh heartbeat row. Their view of
    -- this instance catches up when the caller registers, which is no later than it did when the
    -- repair ran here: a write inside this transaction was invisible to them until the claim
    -- committed anyway.
    -- 203 (#1254): the fence where the assignment is read. The caller's cached version must still be the published
    -- one (epoch and revision) and its lease unexpired, and this instance a member of it. One read of a one-row table,
    -- which replaces the ranking below rather than adding to it. Deliberately not keyed on the singleton primary key:
    -- the table is one row by its constraint, so a scan of its one page costs one buffer where the key would cost an
    -- index page as well (PartitionAssignmentClaimCostScenarioTests).
    -- 566: the rank below is the legacy mode's alone; in map mode no claim ranks.
    IF NOT v_map AND p_assignment_epoch IS NOT NULL THEN
      SELECT array_position(pa.members, p_instance_id) - 1, cardinality(pa.members), pa.partition_owners
      INTO v_rank, v_count, v_owners
      FROM __SCHEMA__.wh_published_partition_assignment pa
      WHERE pa.epoch = p_assignment_epoch
        AND pa.revision = p_assignment_revision
        AND pa.lease_expires_at > v_now;
      v_assigned := v_rank IS NOT NULL;
      IF NOT FOUND THEN
        -- Superseded or expired: the caller refreshes, and this claim ranks itself. Never stop claiming.
        RAISE NOTICE 'whizbang.partition_assignment_stale=true';
      END IF;
    END IF;

    IF NOT v_map AND NOT v_assigned THEN
    -- 566 (#2558): a claim that ranks itself ranks by modulo, never by a map it is not a member of, so the map read
    -- with a rank it did not keep is cleared in the same statement.
    -- 1016 (#2919): ranked by _wh_claim_rank, which keeps its plan between polls.
    SELECT r.rank_out, r.count_out, NULL::SMALLINT[] INTO v_rank, v_count, v_owners
    FROM __SCHEMA__._wh_claim_rank(p_instance_id) r;
    END IF;

    -- v0.683, per-inner-function guards. The existing v_has_any_work short-circuit
    -- (top of the function) only fires when ALL four queues are empty. Under steady
    -- import load, that's rare, but the typical pattern is "one queue has work,
    -- the others don't." Without per-function guards, claim_work paid the full
    -- claim_orphaned_*/emit_chain scan cost on every call regardless. Each guard
    -- uses an existing partial index (idx_{outbox,inbox}_unprocessed_claiming WHERE
    -- processed_at IS NULL, etc.) so the EXISTS probe is sub-millisecond. Behavior
    -- is preserved: if a guard returns false, the corresponding inner function had
    -- no rows to claim anyway, so skipping its scan is a pure win.

    -- Claim orphaned / unowned outbox work, only if any outbox row is unprocessed
    -- AND either unowned or has an expired lease (the orphan predicate matched by
    -- claim_orphaned_outbox's WHERE clause).
    -- 158: two index probes, not one scan. A single predicate over "unowned or expired" has to examine
    -- every pending row to prove there is none, which on a busy instance is its whole holdings on
    -- every poll. Unowned rows are found under instance_id IS NULL through the outstanding-by-instance
    -- index (123); expired leases are the head of the lease-expiry index (158), so an instance whose
    -- leases are all live proves it at the first entry.
    -- 1016 (#2919): the same two probes, in _wh_claim_acquisition_open, which keeps their plans between polls.
    IF __SCHEMA__._wh_claim_acquisition_open(0::SMALLINT, v_now) THEN
      -- Bounded for the same reason as the inbox call below: without a limit this acquires the whole
      -- eligible backlog in one statement, and the caller's claim limit never reaches the flood.
      -- 171: bounded by the OUTBOX row bound, not the stream window. The window is a stream count
      -- that starts at its floor and grows only on inbox evidence; as a row cap it leased one row on
      -- each of the oldest streams per claim, so a backlog on a few long streams drained one row per
      -- stream per cycle. The window still chooses how many streams move (the heads); each of them
      -- then leases a run of its next rows. Counted, so a full acquisition can say so below.
      -- 202: the ledger is deferred (the last argument) and collected for the one pass below.
      SELECT count(*)::INTEGER,
             v_ledger_streams || COALESCE(array_agg(a.stream_id), '{}'),
             v_ledger_partitions || COALESCE(array_agg(a.partition_number), '{}')
      INTO v_outbox_acquired, v_ledger_streams, v_ledger_partitions
      FROM __SCHEMA__.claim_orphaned_outbox(
        p_instance_id, v_rank, v_count, v_lease_expiry, v_now, p_partition_count, v_stale_cutoff,
        v_outbox_bound, GREATEST(COALESCE(p_outbox_run_length, 1), 1), p_max_streams,
        TRUE,
        v_owners
      ) a;
    END IF;

    -- Claim orphaned / unowned inbox work, same predicate shape.
    -- 158: two index probes; see the outbox guard above.
    -- 390 (#1853): not while the caller's inbox working set is at its byte budget. Its drain would hand every new row
    -- back, so leasing them is a claim, a fetch and a release on every poll for nothing. The probes are skipped too.
    IF p_acquire_inbox AND (EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_inbox_state
      WHERE processed_at IS NULL
        AND instance_id IS NULL
      LIMIT 1
    ) OR EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_inbox_state
      WHERE lease_expiry < v_now
        AND processed_at IS NULL
        AND instance_id IS NOT NULL
      LIMIT 1
    )) THEN
      -- p_max_streams bounds ACQUISITION here, not just the re-emission below. Omitting it let this
      -- call lease the entire eligible backlog in one statement, charging an attempt to every row ,
      -- while the caller's claim window and outstanding budget bounded only what came back out of
      -- eligible_inbox. Both throttles sat downstream of the flood, so neither could ever have held.
      -- 145: acquisition has its own ROW bound. p_max_streams is a stream count; handing it to the
      -- acquisition as a row cap turned fat streams into one row per cycle (#714). The caller passes
      -- the rows it can afford; a caller that does not is bounded by the stream count as before.
      -- 202: the ledger is deferred (the last argument) and collected for the one pass below.
      SELECT v_ledger_streams || COALESCE(array_agg(a.stream_id), '{}'),
             v_ledger_partitions || COALESCE(array_agg(a.partition_number), '{}')
      INTO v_ledger_streams, v_ledger_partitions
      FROM __SCHEMA__.claim_orphaned_inbox(
        p_instance_id, v_rank, v_count, v_lease_expiry, v_now, p_partition_count, v_stale_cutoff,
        COALESCE(p_max_rows, p_max_streams), p_allow_steal,
        -- 167: the admission decided once per poll, carrying its size. 170: this is where the band
        -- is withheld; whatever is acquired is re-offered below in full, so a leased idle row can
        -- never be held unoffered.
        v_idle_acquire_rows,
        TRUE,
        v_owners,
        p_derivation_scheme
      ) a;
    END IF;

    -- 462 (#2345): this instance's inbox rows whose lease ran out, on streams it still owns, are renewed and offered
    -- again by the walk below; before, the walk passed over each of them on every poll until acquisition re-leased it.
    -- Ownership is acquisition's rule without stealing: the stream's ledger lease is this instance's and live, or the
    -- row's partition falls to its rank and no live peer holds the stream (the instance count changing moves the
    -- partition, and a stream a peer drains is the peer's). Anything else is left to acquisition, as before. No
    -- attempt is charged and no failure recorded: the row waited, it did not fail. Read oldest lease first through
    -- idx_inbox_state_lease_order, a claim window at a time, so the cost follows the batch; locked SKIP LOCKED, so
    -- the renewal never waits; and the streams join the one ledger pass below, so a stream whose rows this instance
    -- holds under a live lease is its stream in the ledger.
    IF EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_inbox_state
      WHERE lease_expiry < v_now
        AND processed_at IS NULL
        AND instance_id IS NOT NULL
        AND instance_id = p_instance_id
      LIMIT 1
    ) THEN
      WITH expired AS (
        SELECT i.ctid AS row_ctid, i.stream_id, i.partition_number
        FROM __SCHEMA__.wh_inbox_state i
        WHERE i.lease_expiry < v_now
          AND i.processed_at IS NULL
          AND i.instance_id IS NOT NULL
          AND i.instance_id = p_instance_id
        ORDER BY i.lease_expiry, i.received_at, i.message_id
        LIMIT GREATEST(p_max_streams, COALESCE(p_max_rows, 0), 1) * 8
      ),
      owned AS (
        SELECT e.row_ctid
        FROM expired e
        -- 566 (#2555): in map mode a row is renewed exactly when this instance owns its partition (wh_i_own); the
        -- stored owner and the rank are the legacy mode's.
        WHERE (NOT v_map AND EXISTS (
                SELECT 1 FROM __SCHEMA__.wh_active_streams ast
                WHERE ast.stream_id = e.stream_id
                  AND ast.assigned_instance_id = p_instance_id
                  AND ast.lease_expiry > v_now))
           OR ((e.partition_number IS NULL OR CASE WHEN v_map THEN __SCHEMA__.wh_i_own(e.partition_number, p_instance_id) IS NOT NULL ELSE __SCHEMA__.wh_partition_in_share(e.partition_number, v_rank, v_count, v_owners) END)
               AND (v_map OR NOT EXISTS (
                 SELECT 1
                 FROM __SCHEMA__.wh_active_streams ast
                 JOIN __SCHEMA__.wh_service_instances si ON si.instance_id = ast.assigned_instance_id
                 WHERE ast.stream_id = e.stream_id
                   AND ast.assigned_instance_id <> p_instance_id
                   AND ast.lease_expiry > v_now
                   AND __SCHEMA__.wh_instance_liveness(si, si.instance_id IN (SELECT h.instance_id FROM __SCHEMA__.wh_direct_alive_lock_holders() h)))))
      ),
      -- By row address, so the lock and the write each reach exactly the rows the window read (a TID scan), never
      -- the table. A row another session changed since this statement's snapshot no longer matches its address
      -- under the lock and is skipped, as SKIP LOCKED skips one it holds: the next poll looks again.
      locked AS (
        SELECT i.ctid AS row_ctid
        FROM __SCHEMA__.wh_inbox_state i
        WHERE i.ctid = ANY (ARRAY(SELECT o.row_ctid FROM owned o))
          AND i.instance_id = p_instance_id
          AND i.processed_at IS NULL
          AND i.lease_expiry < v_now
        FOR UPDATE OF i SKIP LOCKED
      ),
      renewed AS (
        UPDATE __SCHEMA__.wh_inbox_state i
        SET lease_expiry = v_lease_expiry
        WHERE i.ctid = ANY (ARRAY(SELECT l.row_ctid FROM locked l))
        RETURNING i.stream_id AS r_stream_id, i.partition_number AS r_partition_number
      )
      SELECT v_ledger_streams || COALESCE(array_agg(r.r_stream_id), '{}'),
             v_ledger_partitions || COALESCE(array_agg(r.r_partition_number), '{}')
      INTO v_ledger_streams, v_ledger_partitions
      FROM renewed r;
    END IF;

    -- Claim orphaned perspective events, same predicate shape on
    -- wh_perspective_events.
    -- 158: two index probes; see the outbox guard above.
    -- 1016 (#2919): the same two probes, in _wh_claim_acquisition_open, which keeps their plans between polls.
    IF __SCHEMA__._wh_claim_acquisition_open(2::SMALLINT, v_now) THEN
      -- 145 (#719): perspective ACQUISITION has its own bound. The caller passes 0 while its drain channel is
      -- above its cap, so a perspective backlog is drained before more is leased; re-emission of held work
      -- below stays on p_max_streams so the drain keeps moving.
      -- 160: the perspective acquisition gets a ROW bound as well as its stream bound. It used to
      -- take a batch of streams and lease every pending event of each, so one poll leased whatever
      -- a consumer's streams happened to hold and cost accordingly. The caller's own budget is used
      -- when it passes one; otherwise a multiple of the batch, because handing a stream count
      -- straight to an acquisition as a row cap is 145's #714 mistake in reverse.
      -- 202: the ledger is deferred (the last argument) and collected for the one pass below.
      SELECT v_ledger_streams || COALESCE(array_agg(a.stream_id), '{}'),
             v_ledger_partitions || COALESCE(array_agg(a.partition_number), '{}')
      INTO v_ledger_streams, v_ledger_partitions
      FROM __SCHEMA__.claim_orphaned_perspective_events(
        p_instance_id, v_lease_expiry, v_now, COALESCE(p_max_perspective_streams, p_max_streams), v_rank, v_count,
        COALESCE(p_max_rows, GREATEST(COALESCE(p_max_perspective_streams, p_max_streams), 1) * 8),
        TRUE,
        v_owners
      ) a;
    END IF;

    -- 202 (#1256): the stream ledger for every stream the acquisitions above leased work on, in ONE stream_id
    -- pass. Each acquisition used to write its own streams' rows before the next one ran, so a claim took its
    -- ledger rows in up to three ascending runs, and two claims could each hold a row the other's later
    -- acquisition needed (rule 5 of the work-table lock order, ai-docs/load-under-bulk-import.md). Written
    -- here, after every queue row this claim locks, it also keeps the work-table order (162): the ledger last.
    --
    -- What a later acquisition saw changes in one case only: a stream an earlier acquisition in this same
    -- call took for the first time is not yet this instance's in the ledger when the later one ranks its
    -- rows, so they are claimed by partition as any unowned stream's are, and by ownership from the next
    -- call on. The emit chain below still reads the ledger after this pass, as it did.
    IF cardinality(v_ledger_streams) > 0 THEN
      PERFORM __SCHEMA__.wh_lease_claimed_streams(p_instance_id, v_now, v_lease_expiry, v_ledger_streams, v_ledger_partitions);
    END IF;

    -- Back-fill wh_event_store + wh_perspective_events for inbox events claimed above.
    -- Replaces legacy process_work_batch Phase 4.5B + 4.6 self-healing, ensures that by the
    -- time an inbox event row reaches InboxDispatchWorker, its event_store row exists and
    -- perspective_events have been created so PerspectiveWorker can pick them up.
    --
    -- v0.683 guard: only call when this instance owns at least one unprocessed
    -- inbox event row with a stream_id. emit_chain's own internal NOT EXISTS
    -- check against wh_event_store filters out already-emitted rows; we don't
    -- repeat that check here because a production measurement
    -- showed the wrapping NOT EXISTS predicate at 42 ms mean (~4-5% of total
    -- DB time) under heavy inbox load, overwhelming the savings from skipping
    -- emit_chain. The simpler EXISTS uses idx_inbox_instance_lease and is
    -- sub-millisecond. The handler-delay backlog scenario where every event_id
    -- is already in wh_event_store is rare and is more appropriately addressed
    -- on the handler side (composite events) than in the work-pump.
    -- 158: only rows the chain has never read (idx_inbox_chain_pending). A holder in steady state
    -- has none, and the poll skips the chain without touching a held row.
    IF EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_inbox_state i
      WHERE i.instance_id = p_instance_id
        AND i.processed_at IS NULL
        AND i.is_event = true
        AND i.stream_id IS NOT NULL
        AND i.chain_emitted_at IS NULL
      LIMIT 1
    ) THEN
      PERFORM __SCHEMA__._emit_event_store_chain_for_inbox(p_instance_id, v_lease_expiry, v_now, p_partition_count);
    END IF;

    -- Return outbox work owned by this instance, oldest first, a batch of it.
    -- 158: a walk of idx_outbox_held_arrival that stops at the batch. The previous shape ranked every
    -- held row per stream with a window function it never read and sorted them all before taking the
    -- batch, so the poll priced itself by the holdings: a busy instance holds thousands of leased rows
    -- and polls several times a second. Same rows in the same order, ties broken by message id.
    RETURN QUERY
    -- Per-stream-drain projection (Phase H step 5b): claim_work returns stream_ids only for
    -- outbox. The OutboxDrainWorker consumes WorkBatch.OutboxStreamIds and pulls full payloads
    -- on demand via fetch_outbox_batch. Body columns are NULL, keeps the bytes-on-the-wire
    -- proportional to the active stream set, not the leased-row count × payload size.
    --
    -- 171: one row per held STREAM, a batch of streams. The drain reads stream ids, and a claim now
    -- leases runs, so returning held rows let one stream's run fill the batch and hide every other
    -- stream this instance holds from the drain. The held rows are walked exactly as before (the
    -- same predicate and order, a Sort + Limit over this instance's leased rows, 166), bounded by
    -- the larger of the stream window and the outbox row bound, and folded to each stream's most
    -- urgent row. A row with no routable stream id is its own stream, as the drain keys it.
    SELECT
      c_source_outbox               AS source,
      h.message_id                  AS work_id,
      h.stream_id                   AS work_stream_id,
      h.partition_number,
      NULL::VARCHAR(200)            AS destination,
      NULL::VARCHAR(500)            AS message_type,
      NULL::VARCHAR(500)            AS envelope_type,
      NULL::TEXT                    AS message_data,
      NULL::JSONB                   AS metadata,
      h.status,
      h.attempts,
      false                         AS is_newly_stored,
      false                         AS is_orphaned,
      NULL::VARCHAR(200)            AS perspective_name,
      h.priority                    AS priority,   -- 166: what this row was scheduled on
      NULL::TIMESTAMPTZ             AS received_at
    FROM (
      SELECT DISTINCT ON (held.stream_key) held.*
      FROM (
        SELECT o.message_id, o.stream_id, o.partition_number, o.status, o.attempts, o.priority, o.created_at,
               CASE WHEN o.stream_id IS NULL OR o.stream_id = __EMPTY_UUID__::uuid
                    THEN o.message_id ELSE o.stream_id END AS stream_key
        FROM __SCHEMA__.wh_outbox o
        WHERE o.instance_id = p_instance_id
          AND o.processed_at IS NULL
          AND o.coalesce_group IS NULL  -- 115: pending singles; the index predicate
          AND o.lease_expiry > v_now
          AND o.published_at IS NULL  -- skip debug-mode forensic rows (production never sets this, row is deleted)
          AND (o.scheduled_for IS NULL OR o.scheduled_for <= v_now)
        -- 166: priority first, arrival as the tiebreak. Every other queue in the path honors the
        -- number the producer declared -- the inbox through its band lanes, the read-model claim by
        -- ordering on it -- and this one selected by arrival alone, so a reply someone was waiting for
        -- published behind whatever bulk work happened to be queued first.
        --
        -- On the NUMBER, not the band, because that is what the priority contract says: scheduling
        -- works on the bucket, and inside a bucket the number orders work.
        --
        -- This costs no index HERE. The branch is already narrowed to one instance's leased rows by
        -- idx_outbox_outstanding_by_instance, and it already sorts, because that index carries
        -- lease_expiry rather than created_at. Measured on a deployed database the plan is identical
        -- either way (Sort, cost 1.12..1.13), so priority joins an existing sort key. The ACQUISITION
        -- side is the one that needed idx_outbox_pending_priority_arrival (166); that restraint
        -- matters because the outbox is the hottest write path during a bulk load.
        ORDER BY o.priority, o.created_at, o.message_id
        LIMIT GREATEST(p_max_streams, v_outbox_bound, 0)
      ) held
      ORDER BY held.stream_key, held.priority, held.created_at, held.message_id
    ) h
    ORDER BY h.priority, h.created_at, h.message_id
    LIMIT p_max_streams;

    -- v0.661: track this category's RETURN QUERY rowcount so the drain-mode
    -- hint at function end can be derived from ROW_COUNT instead of a fresh
    -- COUNT(*) scan. See drain-mode hint block below.
    GET DIAGNOSTICS v_outbox_rows = ROW_COUNT;

    -- Return inbox work owned by this instance: one row per lane a held stream appears in, a batch
    -- of them.
    -- 158: the poll is priced by the batch, never by the holdings. The streams an instance holds are
    -- enumerated through idx_inbox_held_lanes one index-only probe per stream, lane by lane in the
    -- order the batch is ordered: most urgent bucket first (150), commands before events inside a
    -- bucket (145). Inside a lane the fresh and retried classes are walked side by side (126), each
    -- able to take the whole batch, because the share must not hold a slot empty when the other
    -- class is: what apportions them is the interleave below, not the walks. A lane's walk starts at
    -- a stream id drawn per poll and wraps once, so a lane larger than the batch does not enumerate
    -- the same streams on every poll; a lane no larger than the batch is enumerated whole. One step
    -- lands on one stream, so a lane costs exactly the streams it enumerates.
    --
    -- One row stands for a held stream in a lane: the oldest row the instance holds of it there,
    -- carrying that row's number, arrival and attempts. A stream whose rows span lanes is returned
    -- once per lane, exactly as before, and the batch hooks fold those rows to the stream's most
    -- urgent number and oldest arrival (ClaimedInboxStreamFolder), unchanged. What is no longer
    -- returned is a stream's further rows inside one lane: the drain consumes stream ids and pulls a
    -- stream's rows on demand (fetch_inbox_batch), so they carried nothing a caller read, and ranking
    -- them is what cost the poll. A stream met in both classes of a lane stands as its retried row,
    -- which is its head -- an attempt is charged at the head and everything older is processed, so a
    -- stream with a retried row has a retried head, and stream FIFO means the fresh rows behind it
    -- cannot dispatch anyway (126). The previous shape ranked every held row with three window
    -- functions on every poll and fetched every held row's heap page to do it, and a busy instance
    -- holds thousands of rows and polls several times a second.
    --
    -- GREATEST drops a NULL, so a NULL batch leaves nothing to fill and the re-offer returns nothing.
    -- Nothing passes NULL (the parameter defaults to 1000 and the coordinators pass an integer), and
    -- returning nothing is the safe reading of "no batch size": the previous LIMIT NULL meant no
    -- bound at all, which is the failure this migration exists to stop.
    -- 367: a walk runs only for a lane the instance holds a row in. Under plan_cache_mode = force_custom_plan, and on a
    -- pooled connection that is reset between calls, every execution of a statement is planned afresh, so the eight
    -- inbox walks below and the perspective walks after them were a plan each per claim, most of them for lanes holding
    -- nothing (on a busy service the walks returned a row on about one execution in five). One statement asks every
    -- lane of both loops instead: one correlated probe per lane, planned once, each the first entry of its held-lanes
    -- index under (instance, bucket[, kind]), so it costs the same whatever the instance holds. It asks only whether a
    -- pending row is held there, which every row a walk can land on satisfies, so a lane it reports empty is one whose
    -- walk would return nothing; a lane holding only rows a walk passes over (a lapsed lease, an unstored event) is
    -- walked exactly as before. Read after the store pass, which is what makes rows fetchable, and after every
    -- acquisition, in this transaction; nothing between here and the perspective walks writes a perspective event.
    SELECT
      (SELECT array_agg(EXISTS (
                SELECT 1 FROM __SCHEMA__.wh_inbox_state i
                WHERE i.instance_id = p_instance_id
                  AND i.processed_at IS NULL
                  AND (CASE WHEN i.priority <= 99 THEN 0 WHEN i.priority <= 199 THEN 1 WHEN i.priority <= 399 THEN 2 ELSE 3 END) = l.bucket
                  AND i.is_event = l.is_event) ORDER BY l.lane)
       FROM (VALUES (1, 0, false), (2, 0, true), (3, 1, false), (4, 1, true),
                    (5, 2, false), (6, 2, true), (7, 3, false), (8, 3, true)) AS l(lane, bucket, is_event)),
      (SELECT array_agg(EXISTS (
                SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
                WHERE pe.instance_id = p_instance_id
                  AND pe.processed_at IS NULL
                  AND (CASE WHEN pe.priority <= 99 THEN 0 WHEN pe.priority <= 199 THEN 1 WHEN pe.priority <= 399 THEN 2 ELSE 3 END) = l.bucket)
                ORDER BY l.bucket)
       FROM (VALUES (0), (1), (2), (3)) AS l(bucket))
    INTO v_inbox_lanes_held, v_perspective_buckets_held;
    v_remaining := GREATEST(p_max_streams, 0);
    <<inbox_lanes>>
    FOR v_bucket IN 0..3 LOOP
      -- 170: the idle band (bucket 3) is re-offered like every other bucket. These walks visit only
      -- rows this instance already holds under a live lease, so there is nothing left to withhold:
      -- the lease is taken and the attempt charged. 167 skipped the bucket unless the band was
      -- admitted, and acquisition takes idle commands and lapsed idle rows regardless, so a held row
      -- could sit here unoffered, lapse, be re-acquired and charged again, for ever -- never reaching
      -- the dispatcher that enforces the attempt ceiling. Admission bounds ACQUISITION
      -- (claim_orphaned_inbox's p_idle_max_rows); it never hides what is already held.
      FOREACH v_is_event IN ARRAY ARRAY[false, true] LOOP
        EXIT inbox_lanes WHEN v_remaining <= 0;
        -- 367: an empty lane is not walked; see the lane probe above.
        CONTINUE WHEN NOT v_inbox_lanes_held[v_bucket * 2 + CASE WHEN v_is_event THEN 2 ELSE 1 END];
        -- 598 (#2580): drawn at random, or the session's measurement seed (_claim_walk_start).
        v_start := __SCHEMA__._claim_walk_start();
        RETURN QUERY
        WITH RECURSIVE lanes AS (
          -- Two walks side by side, one per class, seeded at the drawn point. A seed is a bound and
          -- not a candidate.
          SELECT c.fresh_lane, v_start AS stream_id, false AS wrapped, true AS is_seed, 0 AS steps,
                 NULL::INTEGER AS priority, NULL::UUID AS message_id, NULL::TIMESTAMPTZ AS received_at,
                 NULL::INTEGER AS attempts, NULL::INTEGER AS partition_number, NULL::INTEGER AS status
          FROM (VALUES (true), (false)) AS c(fresh_lane)
          UNION ALL
          SELECT h.fresh_lane, n.stream_id, n.wrapped, false, h.steps + 1,
                 n.priority, n.message_id, n.received_at, n.attempts, n.partition_number, n.status
          FROM lanes h
          CROSS JOIN LATERAL (
            -- The lane's next stream after the current one, up to the drawn point once wrapped. The
            -- index is keyed (holder, bucket, kind, class, stream, arrival, id) and covers every
            -- column below, so this is one index-only probe: it lands on the stream's oldest row in
            -- the lane and the next stream is one probe away. The upper bound is written as a CASE
            -- rather than an OR so it stays an index condition; as a filter the walk would read past
            -- the drawn point instead of stopping at it.
            (SELECT i.stream_id, i.priority, i.message_id, i.received_at, i.attempts,
                    i.partition_number, i.status, h.wrapped AS wrapped
             FROM __SCHEMA__.wh_inbox_state i
             WHERE i.instance_id = p_instance_id
               AND i.processed_at IS NULL
               AND (CASE WHEN i.priority <= 99 THEN 0 WHEN i.priority <= 199 THEN 1 WHEN i.priority <= 399 THEN 2 ELSE 3 END) = v_bucket
               AND i.is_event = v_is_event
               AND (i.attempts = 0) = h.fresh_lane
               -- 545 (#2474): a filter on the held-lanes entry (which covers the lease), never an index condition, so
               -- statistics that say every lease lapsed cannot hand the walk to idx_inbox_state_lease_order.
               AND (i.lease_expiry > v_now) IS TRUE
               -- 349 (#2117): fetch_inbox_batch never returns an event the store pass left unstored, so the
               -- walk does not land on one; a stream whose held rows are all such events is not offered.
               AND (NOT i.is_event OR i.chain_emitted_at IS NOT NULL)
               AND i.stream_id > h.stream_id
               AND i.stream_id <= CASE WHEN h.wrapped THEN v_start ELSE __MAX_UUID__::UUID END
             ORDER BY i.stream_id, i.received_at, i.message_id
             LIMIT 1)
            UNION ALL
            -- ...or, past the lane's last stream, its first one: the walk wraps, once.
            (SELECT i.stream_id, i.priority, i.message_id, i.received_at, i.attempts,
                    i.partition_number, i.status, true
             FROM __SCHEMA__.wh_inbox_state i
             WHERE i.instance_id = p_instance_id
               AND i.processed_at IS NULL
               AND (CASE WHEN i.priority <= 99 THEN 0 WHEN i.priority <= 199 THEN 1 WHEN i.priority <= 399 THEN 2 ELSE 3 END) = v_bucket
               AND i.is_event = v_is_event
               AND (i.attempts = 0) = h.fresh_lane
               AND (i.lease_expiry > v_now) IS TRUE  -- 545: see above
               -- 349 (#2117): fetch_inbox_batch never returns an event the store pass left unstored, so the
               -- walk does not land on one; a stream whose held rows are all such events is not offered.
               AND (NOT i.is_event OR i.chain_emitted_at IS NOT NULL)
               AND NOT h.wrapped
               AND i.stream_id <= v_start
             ORDER BY i.stream_id, i.received_at, i.message_id
             LIMIT 1)
            LIMIT 1
          ) n
          -- One step, one stream: each class may take the whole batch, and the interleave apportions.
          WHERE h.steps < v_remaining
        ),
        inbox_candidates AS (
          -- A stream met in both classes stands as its retried row: that row is its head (126).
          SELECT DISTINCT ON (l.stream_id)
                 l.stream_id, l.priority, l.message_id, l.received_at, l.attempts,
                 l.partition_number, l.status
          FROM lanes l
          WHERE NOT l.is_seed
          ORDER BY l.stream_id, l.fresh_lane
        ),
        ranked_inbox AS (
          SELECT c.stream_id, c.priority, c.message_id, c.received_at, c.attempts,
                 c.partition_number, c.status,
                 (c.attempts = 0) AS is_fresh,
                 ROW_NUMBER() OVER (PARTITION BY (c.attempts = 0) ORDER BY c.received_at, c.message_id) AS class_rank
          FROM inbox_candidates c
        ),
        ordered_inbox AS (
          SELECT ri.stream_id, ri.priority, ri.message_id, ri.received_at, ri.attempts,
                 ri.partition_number, ri.status
          FROM ranked_inbox ri
          ORDER BY
            -- 126: fresh-head streams receive p_fresh_share of the batch, retried-head streams the
            -- remainder, each class in arrival order; an empty class hands its share to the other,
            -- because the key only competes candidates that exist.
            CASE WHEN ri.is_fresh
                 THEN (ri.class_rank - 1)::DOUBLE PRECISION / GREATEST(LEAST(p_fresh_share, 1.0), 0.000001)
                 ELSE (ri.class_rank - 1)::DOUBLE PRECISION / GREATEST(1.0 - LEAST(p_fresh_share, 1.0), 0.000001)
            END,
            ri.received_at,
            ri.message_id
          LIMIT v_remaining
        )
        -- Per-stream-drain projection (Phase H step 5d): inbox follows outbox into stream-ids-only.
        -- InboxDrainWorker reads stream_ids off IInboxDrainChannel and pulls payloads on demand
        -- via fetch_inbox_batch. Body columns are NULL -- keeps claim_work's bytes-on-the-wire
        -- proportional to active stream count.
        SELECT
          c_source_inbox                AS source,
          oi.message_id                 AS work_id,
          oi.stream_id                  AS work_stream_id,
          oi.partition_number,
          NULL::VARCHAR(200)            AS destination,
          NULL::VARCHAR(500)            AS message_type,
          NULL::VARCHAR(500)            AS envelope_type,
          NULL::TEXT                    AS message_data,
          NULL::JSONB                   AS metadata,
          oi.status,
          oi.attempts,
          false                         AS is_newly_stored,
          false                         AS is_orphaned,
          NULL::VARCHAR(200)            AS perspective_name,
          oi.priority                   AS priority,
          oi.received_at                AS received_at
        FROM ordered_inbox oi;

        GET DIAGNOSTICS v_rows = ROW_COUNT;
        v_remaining := v_remaining - v_rows;
      END LOOP;
    END LOOP;

    -- v0.661: the category's row count feeds the drain-mode hint at the end.
    v_inbox_rows := GREATEST(p_max_streams, 0) - v_remaining;

    -- Return perspective work as one row per distinct stream owned by this instance, most urgent
    -- bucket first, oldest event first within a bucket, a batch of streams.
    -- 158: the poll is priced by the batch, never by the holdings. The streams an instance holds are
    -- enumerated through idx_perspective_held_lanes one index-only probe per stream, bucket by bucket,
    -- most urgent first; the first entry of a stream in its bucket is its oldest held event there,
    -- which is what orders the streams within the bucket. The walk starts at a stream id drawn per
    -- poll and wraps once, so a bucket larger than the batch does not enumerate the same streams on
    -- every poll, and one no larger than the batch is enumerated whole. One step lands on one stream,
    -- so a bucket costs exactly the streams it enumerates. The previous shape aggregated every held
    -- event per poll to put streams with a hundred or fewer pending events ahead of larger ones; that
    -- tier guarded a batch of rows against one large stream, and the drain has been per stream with an
    -- unbounded channel since Phase H, so a large stream no longer displaces small ones.
    v_remaining := GREATEST(p_max_streams, 0);
    FOR v_bucket IN 0..3 LOOP
      -- 167: the idle band is bucket 3 and is skipped unless time or quiet admitted it.
      CONTINUE WHEN v_bucket = 3 AND NOT v_idle_admitted;
      IF v_bucket = 3 AND v_idle_capped THEN
        -- admitted by trickle, not by quiet: a slice, never a burst.
        v_remaining := LEAST(v_remaining, GREATEST(p_idle_trickle_slice, 0));
      END IF;
      EXIT WHEN v_remaining <= 0;
      -- 367: an empty bucket is not walked (the lane probe before the inbox walks). Skipped where the walk would run, after the trickle bound above, so the
      -- remaining count, and the perspective row count derived from it below, are what they were.
      CONTINUE WHEN NOT v_perspective_buckets_held[v_bucket + 1];
      -- 598 (#2580): drawn at random, or the session's measurement seed (_claim_walk_start).
      v_start := __SCHEMA__._claim_walk_start();
      RETURN QUERY
      WITH RECURSIVE lane AS (
        -- Seeded at the drawn point; the seed is not a candidate.
        SELECT v_start AS stream_id, NULL::UUID AS event_id, false AS wrapped, true AS is_seed, 0 AS steps
        UNION ALL
        SELECT n.stream_id, n.event_id, n.wrapped, false, h.steps + 1
        FROM lane h
        CROSS JOIN LATERAL (
          -- The bucket's next stream after the current one, up to the drawn point once wrapped...
          (SELECT pe.stream_id, pe.event_id, h.wrapped AS wrapped
           FROM __SCHEMA__.wh_perspective_events pe
           WHERE pe.instance_id = p_instance_id
             AND pe.processed_at IS NULL
             AND (CASE WHEN pe.priority <= 99 THEN 0 WHEN pe.priority <= 199 THEN 1 WHEN pe.priority <= 399 THEN 2 ELSE 3 END) = v_bucket
             -- 545 (#2474): a filter on the held-lanes entry (which carries the lease), never an index condition, so
             -- statistics that say every lease lapsed cannot hand the walk to the lease-expiry index.
             AND (pe.lease_expiry > v_now) IS TRUE
             AND pe.stream_id > h.stream_id
             AND pe.stream_id <= CASE WHEN h.wrapped THEN v_start ELSE __MAX_UUID__::UUID END
           ORDER BY pe.stream_id, pe.event_id
           LIMIT 1)
          UNION ALL
          -- ...or, past the bucket's last stream, its first one: the walk wraps.
          (SELECT pe.stream_id, pe.event_id, true
           FROM __SCHEMA__.wh_perspective_events pe
           WHERE pe.instance_id = p_instance_id
             AND pe.processed_at IS NULL
             AND (CASE WHEN pe.priority <= 99 THEN 0 WHEN pe.priority <= 199 THEN 1 WHEN pe.priority <= 399 THEN 2 ELSE 3 END) = v_bucket
             AND (pe.lease_expiry > v_now) IS TRUE  -- 545: see above
             AND NOT h.wrapped
             AND pe.stream_id <= v_start
           ORDER BY pe.stream_id, pe.event_id
           LIMIT 1)
          LIMIT 1
        ) n
        WHERE h.steps < v_remaining
      )
      SELECT
        'perspective_stream'::VARCHAR(20) AS source,
        NULL::UUID                        AS work_id,
        l.stream_id                       AS work_stream_id,
        NULL::INTEGER                     AS partition_number,
        NULL::VARCHAR(200)                AS destination,
        NULL::VARCHAR(500)                AS message_type,
        NULL::VARCHAR(500)                AS envelope_type,
        NULL::TEXT                        AS message_data,
        NULL::JSONB                       AS metadata,
        0::INTEGER                        AS status,
        0::INTEGER                        AS attempts,
        false                             AS is_newly_stored,
        false                             AS is_orphaned,
        NULL::VARCHAR(200)                AS perspective_name,
        NULL::INTEGER                     AS priority,
        NULL::TIMESTAMPTZ                 AS received_at
      FROM lane l
      WHERE NOT l.is_seed
      ORDER BY l.event_id, l.stream_id
      LIMIT v_remaining;

      GET DIAGNOSTICS v_rows = ROW_COUNT;
      v_remaining := v_remaining - v_rows;
    END LOOP;

    -- v0.661: the category's row count feeds the drain-mode hint at the end.
    v_perspective_rows := GREATEST(p_max_streams, 0) - v_remaining;

    -- 130 doorbell debounce: finding work stamps this instance's watermark, the signal
    -- producers use to suppress redundant notifies while this drainer is awake. Rides
    -- inside the claim (zero extra round trips) and skips the empty case so the
    -- empty-call short-circuit's ~1 ms idle floor is untouched.
    -- 140: the stamp never waits (issue #699). The store's debounce touches the same rows inside
    -- its own transaction; under a burst the two met in opposite orders with the inbox row locks
    -- and deadlocked. A watermark row another session holds is skipped this tick: the stamp is a
    -- freshness hint and the next tick re-stamps it. Rows that do not exist yet are created; rows
    -- that exist and are free are stamped in place.
    WITH kinds AS (
      SELECT k.kind
      FROM (VALUES (c_source_outbox), (c_source_inbox), (__CATEGORY_PERSPECTIVE__)) AS k(kind)
    WHERE (k.kind = c_source_outbox AND v_outbox_rows > 0)
       OR (k.kind = c_source_inbox AND v_inbox_rows > 0)
       -- 133: the perspective watermark must reflect DRAINABLE progress, not merely a
       -- claimed Stored-but-fence-held row. claim_work returns a perspective_stream row for
       -- any leased unprocessed perspective_event, but a row whose underlying event is still
       -- unstamped (commit_sequence IS NULL, held by the per-database ordering fence) cannot
       -- be surfaced by the fetch gate, the drainer spins with no progress. Arming the
       -- watermark for it lets the doorbell debounce (130/131) suppress the fence-clearing
       -- stamp's make-up ring, stranding visibility on the adaptive poll cap (issue #677).
       -- The EXISTS runs at most once: the k.kind guard short-circuits it away for the
       -- outbox/inbox VALUES rows.
       -- 158: the question is asked of a batch of the rows leased longest, not of every held row.
       -- Over all of them it was priced by the holdings whenever the fence held (#677 is exactly
       -- that state), joining every leased row to the event store per poll. A held row whose event is
       -- stamped is found among the oldest leases if it is found at all; when none of them is, the
       -- watermark stays unarmed and the make-up ring goes through, which is the safe direction.
       OR (k.kind = __CATEGORY_PERSPECTIVE__ AND v_perspective_rows > 0 AND EXISTS (
             SELECT 1
             FROM (
               SELECT pe.event_id
               FROM __SCHEMA__.wh_perspective_events pe
               WHERE pe.instance_id = p_instance_id
                 AND pe.lease_expiry > v_now
                 AND pe.processed_at IS NULL
               ORDER BY pe.lease_expiry
               LIMIT GREATEST(p_max_streams, 1)
             ) held
             JOIN __SCHEMA__.wh_event_store es ON es.event_id = held.event_id
             WHERE es.commit_sequence IS NOT NULL))
    ),
    lockable AS (
      SELECT ns.instance_id, ns.payload_kind
      FROM __SCHEMA__.wh_notify_state ns
      JOIN kinds ON kinds.kind = ns.payload_kind
      WHERE ns.instance_id = p_instance_id
      FOR UPDATE OF ns SKIP LOCKED
    ),
    stamped AS (
      UPDATE __SCHEMA__.wh_notify_state ns
      SET last_work_at = NOW()
      FROM lockable
      WHERE ns.instance_id = lockable.instance_id AND ns.payload_kind = lockable.payload_kind
      RETURNING ns.payload_kind
    )
    INSERT INTO __SCHEMA__.wh_notify_state (instance_id, payload_kind, last_work_at)
    SELECT p_instance_id, kinds.kind, NOW()
    FROM kinds
    WHERE NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_notify_state ns2
      WHERE ns2.instance_id = p_instance_id AND ns2.payload_kind = kinds.kind)
    ON CONFLICT (instance_id, payload_kind) DO NOTHING;

    -- Drain-mode hint: if any of the four return categories filled its LIMIT
    -- (rows == p_max_streams), there's likely more eligible work for this
    -- instance, RAISE NOTICE so the C# claim worker skips its wait and
    -- re-polls immediately. Survives pgbouncer (protocol message, not a
    -- session-state thing).
    --
    -- v0.661 forensic (gate.hold_duration_ms histogram during a consumer's
    -- draft-job import): the prior implementation ran four separate
    -- COUNT(*) queries here (one per category, plus a COUNT(DISTINCT
    -- stream_id) on wh_perspective_events). Under import load with millions
    -- of leased rows per instance, those counts dominated claim_work hold
    -- time, ClaimWorkAsync at p99 5031 ms / avg 128 ms. We don't need
    -- exact counts; we only need to know whether ANY category filled its
    -- LIMIT. ROW_COUNT after each RETURN QUERY gives us that for free.
    IF v_outbox_rows = p_max_streams
       OR v_inbox_rows = p_max_streams
       OR v_perspective_rows = p_max_streams THEN
      RAISE NOTICE 'whizbang.has_more=true';
    END IF;

    -- 171: the outbox acquisition leased its whole row bound, so the backlog it was taken from is
    -- at least that large again. Distinct from has_more above, which also fires when this instance
    -- merely HOLDS a full batch (a re-offer), and a claim loop that re-claimed on a re-offer would
    -- spin. This one is only ever raised by NEW work, so the claim loop may claim again at once;
    -- what bounds that loop is the row bound itself, which the caller sizes from what it holds.
    IF v_outbox_bound > 0 AND v_outbox_acquired >= v_outbox_bound THEN
      RAISE NOTICE 'whizbang.outbox_acquisition_full=true';
    END IF;
  END;

  RETURN;
END;
-- 157: custom plans for the poll and everything it calls. The queue tables are empty between loads,
-- and a session that polled while they were empty kept generic plans made for empty tables; once
-- the tables filled those plans scanned them whole, nested, on every poll, until the next analyze
-- invalidated them. Measured: a poll that takes well under a second with fresh plans did not finish
-- inside the command timeout with the empty-table plans. Planning per call costs milliseconds.
$$ LANGUAGE plpgsql SET plan_cache_mode = force_custom_plan;

COMMENT ON FUNCTION __SCHEMA__.claim_work(UUID, TEXT, TEXT, INTEGER, INTEGER, INTEGER, INTEGER, DOUBLE PRECISION, INTEGER, BOOLEAN, INTEGER, BOOLEAN, INTERVAL, INTEGER, INTERVAL, INTEGER, INTEGER, BIGINT, BIGINT, BOOLEAN, TEXT, BOOLEAN, SMALLINT) IS
  '1016 (#2919): the poll''s probes (whether any queue holds work, the idle band''s oldest row, the rank, and the outbox and perspective acquisition guards) run in the _wh_claim_* helpers, which keep their plans between polls; every other statement is planned for each call (157). The claim poll: acquires orphaned and unowned work for an instance (outbox, inbox, perspective events) and '
  'returns what it holds. 196: never writes the caller''s registration. 202: the acquisitions defer the '
  'stream ledger, and it is written once for every stream they leased (wh_lease_claimed_streams), in one stream_id '
  'pass after the last queue row is locked. 203: a cached partition assignment (epoch, revision) that is still '
  'published and unexpired supplies the rank and member count; otherwise the claim ranks itself and raises '
  'whizbang.partition_assignment_stale. 204: a peer is ranked live by a fresh heartbeat or, when it is direct, by its '
  'held alive-lock (wh_direct_alive_lock_holders); p_alive_lock_held keeps a direct caller holding its lock from being '
  'asked to re-register between the slow beats of its heartbeat. 229: only a peer eligible for work '
  '(wh_instance_is_eligible_for_work) is ranked, and p_lifecycle_phase reports a registration that records another '
  'phase than the caller''s stale. 300: a caller whose own row may not claim (wh_instance_may_claim: not eligible '
  'for work and not draining) gets nothing; a caller with no row is served as before. 349: the inbox re-offer skips '
  'a held event the store pass left unstored, which the drain cannot fetch. 367: a re-offer walk runs only for a lane '
  'the instance holds a pending row in, read for every lane of both walks in one statement before them. 390: '
  'p_acquire_inbox = FALSE leases no new inbox row on the poll (the caller''s inbox working set is at its byte '
  'budget); held inbox is re-offered as before. 462: the inbox rows this instance holds whose lease ran out, on '
  'streams it still owns (its live ledger lease, or its rank''s partition with no live peer holding the stream), are '
  'renewed without an attempt, a claim window at a time, and offered again; their streams join the ledger pass. The '
  'receptor-processing table, which nothing writes, is no longer read. 545: both re-offer walks test the lease as a '
  'filter on their held-lanes entry ((lease_expiry > now) IS TRUE), never as an index condition, so a walk is one '
  'probe per held stream on any statistics. 566 (#2554, #2555): with the service''s switch on (wh_partition_ownership_by_map), decided through wh_i_own alone. 598 (#2580): each walk starts at _claim_walk_start(), a random stream '
  'unless the session set the measurement seed whizbang.claim_walk_seed, which nothing in the framework sets. 740 (#2633): '
  'p_derivation_scheme, the calling build''s derivation scheme, is stamped on an inbox row''s first claim.';
