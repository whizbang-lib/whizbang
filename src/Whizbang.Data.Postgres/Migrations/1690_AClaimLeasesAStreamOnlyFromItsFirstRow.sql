-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1690_AClaimLeasesAStreamOnlyFromItsFirstRow.sql
-- Date: 2026-12-25
-- Description: What a claim leases of a stream is a prefix of it: the stream's pending rows in emission order, from the
--              first one the claimer does not already have in flight, ending at the first one it cannot take (#2995).
--
--              The claim reads the oldest claimable rows (its heads) to choose which streams move, and leased every head it
--              locked, whatever stood before the head in its stream. A stream's later row was so leased while its earlier
--              row was in someone else's hands, and two instances could publish the stream out of order. 1340 (#2845)
--              closed one case, the stream's oldest head held by another session (the stream is then skipped whole). It
--              left four, each reproduced:
--                - a held row between two heads: the head behind it was leased;
--                - a first row another instance still leases, its heartbeat stale: it is not claimable, so it is no head,
--                  and the rows behind it were;
--                - in map mode, a first row under another holder's lapsed lease, which the claim does not read while the
--                  safety sweep runs (1121, C6);
--                - a first row whose arrival time sorts after a later row's (producers' clocks disagree), held elsewhere.
--
--                claim_orphaned_outbox  copied from its last word (1340), with the delta:
--                                       - every chosen stream is walked, at a run length of 1 too, and only its walk's
--                                         prefix is leased. A head is a reading that chooses a stream, no longer a row
--                                         leased on its own. The walk covers the stream's heads when they are more than
--                                         its share, so a stream moves as far as before;
--                                       - the lock sequence is 1340's, over the walk alone: the gate is the first of the
--                                         stream's open walk rows in the one order, and the rest follow it sorted, as in
--                                         the continuation;
--                                       - rows with no stream, or on the empty stream id, are independent messages: each
--                                         is still taken on its own, and a held one holds back no other;
--                                       - legacy mode only: a row behind one that a vanished instance still leases
--                                         chooses no stream (held_elsewhere). Such a stream cannot move until the lease
--                                         ends, and without this the oldest of them would take every head's place and
--                                         the claim would come back empty for as long as the lease lives.
--
--              Lock order: unchanged from 1340. The statement still locks its outbox rows in one ascending
--              (stream_id, created_at, message_id) sequence, the streams driven in that order and each stream's rest sorting
--              after its gate, before it writes anything and before the ledger. So a wait the engine imposes is on a row
--              that sorts after every row the statement holds, and closes no cycle (#2845).
--
--              Cost: no write, statement or round trip added. Buffers of one claim, 1340 then 1690, median of 5, PostgreSQL
--              17.7, map mode, the plan claim_work runs it on (force_custom_plan), a row bound of 1,000:
--                100,000 rows on 50,000 streams    25 heads, runs of 100   2,652 -> 2,686    1,000 heads  55,546 -> 55,730
--                100,000 rows on 20 streams        25 heads, runs of 100  52,114 -> 52,021   1,000 heads  55,385 -> 55,518
--                1,000,000 rows on 500,000 streams 25 heads, runs of 100   2,746 -> 2,756    1,000 heads  58,773 -> 58,773
--                1,000,000 rows on 50 streams      25 heads, runs of 100  53,385 -> 53,390   1,000 heads  57,970 -> 57,867
--                25 heads, runs of 1 (walked now, not before)              1,390 to 1,588 -> 1,501 to 1,632
--                1,000 rows on 100 streams         25 heads, runs of 100  10,055 -> 10,880   1,000 heads  44,123 -> 45,853
--              Forced onto a generic plan, which no caller uses, both read more and the two stay within 2 percent (the last
--              row: 126,152 -> 126,602). Time is level but for deep streams, where it falls (1,000,000 rows on 50 streams:
--              25 heads 76 -> 28 ms, 1,000 heads 576 -> 32 ms): the walk's bound was hidden from the planner, whose estimate
--              then passed jit_above_cost, and most of the claim's time was compiling it. The walk now carries a bound the
--              planner reads.
--
-- Reversal: reversible (the down file restores 1340's claim_orphaned_outbox verbatim)
-- Dependencies: 1340 (claim_orphaned_outbox), 579 (emission_position, idx_outbox_stream_emission), 576
--               (idx_outbox_outstanding_by_instance), 317 (the liveness rule), 172 (the lock order)
-- Objects: claim_orphaned_outbox
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- claim_orphaned_outbox: copied from its last word (1340), with the 1690 delta: a stream moves only as a prefix.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('claim_orphaned_outbox');

-- <docs>fundamentals/work-coordinator/claim-loop</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MapModeStarvationSqlTests.cs:Outbox_APeerBacklogOlderThanTheWindow_DoesNotHideTheClaimersDueRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MapModeStarvationSqlTests.cs:OutboxAndPerspective_ARowOfNoRecordedOwner_IsStillTakenByThePartitionsOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimIntakeIndexSqlTests.cs:OutboxAndPerspectiveWindows_ReadEachOwnerRangeOnce_AndNoPeerRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxAcquisitionWindowSqlTests.cs:ClaimOrphanedOutbox_BacklogOwnedByALivePeer_CostFollowsTheBatchNotTheBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxAcquisitionWindowSqlTests.cs:ClaimOrphanedOutbox_AnExpiredLeaseBehindAPeerBacklog_IsStillReclaimedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxAcquisitionWindowSqlTests.cs:ClaimOrphanedOutbox_UnownedStreamInsideTheWindow_IsTakenFromItsHeadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ClaimOrphanedOutbox_RefreshesTheStreamLedgerInStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ClaimOrphanedOutbox_RefreshedAndPinnedStreams_TakesTheirLedgerRowsInOneStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ConcurrentClaimsDrainsContinuationsCompletionsAndFailureReleases_NeverDeadlockAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ConcurrentClaims_WithNoInstanceEverRegistered_NeverDeadlockAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimLedgerLockOrderSqlTests.cs:ClaimWork_LedgerRowsOfEveryAcquisition_AreTakenInOneStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimOrphanedDeadlockMitigationSqlTests.cs:ClaimOrphanedOutbox_AlreadyOwnedWithLiveLease_RefreshesLastActivityAtAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimOrphanedDeadlockMitigationSqlTests.cs:ClaimOrphanedOutbox_NullOwner_StillTakesPinPathAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimOrphanedDeadlockMitigationSqlTests.cs:ClaimOrphanedOutbox_NeverPinned_PinPathInsertsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunSqlTests.cs:ClaimWork_OneLongStream_DrainsInRunsNotRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunSqlTests.cs:ClaimOrphanedOutbox_RunStopsAtTheFirstRowItMayNotTakeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimOrphanedAttemptsIncrementSqlTests.cs:ClaimOrphanedOutbox_FirstClaim_BumpsToOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ListenLivenessSqlTests.cs:ClaimOrphanedOutbox_DirectOwnerHoldingItsAliveLock_LeasesNotReclaimedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ListenLivenessSqlTests.cs:ClaimOrphanedOutbox_StaleHeartbeat_WithOnlyAConnectionNamedForIt_LeasesReclaimableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ListenLivenessSqlTests.cs:ClaimOrphanedInbox_StaleHeartbeat_WithOnlyAConnectionNamedForIt_LeasesReclaimableAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:Outbox_TheMapMovesThePartition_TheNewOwnerClaimsTheStream_AndTheStoredOwnerNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ClaimPathsDecideThroughTheOwnershipTableGuardTests.cs:EveryClaimFunction_DecidesThroughWhIOwn_AndRanksOnlyInTheLegacyBranchAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionMapClaimSqlTests.cs:ClaimWork_Outbox_WithAMap_TakesThePartitionsTheMapGivesIt_NotItsResidueAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#scheduled-messages</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduledRowStreamOrderSqlTests.cs:ClaimOrphanedOutbox_ADueRowBehindARowNotYetDue_IsClaimedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduledRowStreamOrderSqlTests.cs:ClaimOrphanedOutbox_ARunWalksPastARowNotYetDue_InEmissionOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduledRowStreamOrderSqlTests.cs:ClaimOrphanedOutbox_ARetryDeferredAfterAFailure_StillHoldsTheRowsAfterItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduledRowStreamOrderSqlTests.cs:ClaimWork_ARowNotYetDue_TakesItsPlaceWhenItComesDue_AndDueRowsKeepTheirOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduledRowStreamOrderSqlTests.cs:ClaimWork_AStreamWhoseOnlyRowsAreNotYetDue_YieldsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperScheduledRowStreamOrderTests.cs:ClaimWork_DueRowsBehindARowNotYetDue_AreClaimedInTheirOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SoleOwnerClaimSqlTests.cs</tests>
-- <docs>fundamentals/work-coordinator/failure-and-recovery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.OnePass.cs:ClaimWork_TakesItsOutboxHeadsAndRunsInOneCanonicalSequence_InStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.OnePass.cs:ClaimOrphanedOutbox_AStreamAnotherClaimHolds_IsReplacedByTheNextStreamWithinTheCallAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.OnePass.cs:ClaimOrphanedOutbox_AHeadAnotherTransactionHolds_LeavesNoneOfItsStreamsRowsLockedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.OnePass.cs:ClaimOrphanedOutbox_InMapMode_TakesNoStreamTokensAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_AStreamWhoseFirstRowAnotherSessionHolds_IsNotClaimedPastItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_ARowAnotherSessionHoldsBetweenTwoHeads_EndsTheStreamThereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_AStreamWhoseFirstRowAnotherInstanceStillLeases_IsNotClaimedPastItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_StreamsHeldByAVanishedInstance_DoNotKeepTheClaimFromTheStreamsBehindThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_AVanishedInstancesLeaseBehindAFreeRow_HoldsBackOnlyWhatFollowsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_AFirstRowThatArrivedLast_IsNotPassedWhileAnotherSessionHoldsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_InMapMode_AFirstRowUnderAnotherHoldersLapsedLease_GoesFirstAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_SeveralHeadsOfOneStream_AreAllTakenAtARunOfOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_AHeldFirstRow_OnceReleased_TheStreamMovesFromIt_InOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_SingletonsAndTheEmptyStreamId_AreTakenEachOnItsOwn_AHeldOneBlocksNoOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_ARunRowAnotherSessionHolds_EndsTheRunBeforeIt_AndTheRestIsTakenLaterInOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:TwoClaimsInFlight_NeverLeaseARowTwice_AndNothingIsStrandedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:ClaimOrphanedOutbox_OnAHotStream_TheLockPassProbesThePrimaryKey_NotTheBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs:Claim_OnADeepStream_IsEstimatedByItsBounds_AndNeverCompiledByJitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ConcurrentInstances_PublishEveryStreamInEmissionOrder_ThroughOverlappingClaimsAndLapsingLeasesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Claim_ARowParkedForever_HoldsBackNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.claim_orphaned_outbox(
  p_instance_id UUID,
  p_instance_rank INTEGER,
  p_active_instance_count INTEGER,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER,
  p_stale_cutoff TIMESTAMPTZ,
  p_max_rows INTEGER DEFAULT NULL,
  -- 171: how many consecutive rows one stream may lease in one call. 1 is the previous behavior.
  p_run_length INTEGER DEFAULT 1,
  -- 171: how many of the oldest rows choose the streams that move. NULL means p_max_rows, the
  -- previous behavior; claim_work passes its stream window.
  p_max_heads INTEGER DEFAULT NULL,
  -- 202 (#1256): TRUE leaves the stream ledger to the caller. claim_work passes it so its acquisitions
  -- write no ledger row of their own; it writes every claimed stream's row once, in one stream_id pass,
  -- after the last acquisition (wh_lease_claimed_streams). A direct caller keeps the default and gets
  -- the same one-pass write here, inside this statement.
  p_ledger_deferred BOOLEAN DEFAULT FALSE,
  -- 566 (#2558): the published partition map, when the caller's assignment carries one: entry p + 1 is the index in
  -- the assignment's members of the member partition p belongs to. NULL ranks by modulo, as before. Every legacy-mode
  -- partition test in this function reads it through wh_partition_in_share.
  p_partition_owners SMALLINT[] DEFAULT NULL,
  -- 1340 (#2845): how many candidate heads the call reads per head it may take, so a claimer that loses a stream to a
  -- peer's token takes the next one instead. claim_work passes ClaimWorkerOptions.OutboxHeadOverfetch; NULL or below 1 is 1.
  p_head_overfetch INTEGER DEFAULT 3
) RETURNS TABLE(
  message_id UUID,
  stream_id UUID,
  -- 202: the partition the ledger row of a new stream is recorded under, for a caller that defers the ledger.
  partition_number INTEGER
) AS $$
#variable_conflict use_column
DECLARE
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  -- 1121 (#2958): in map mode, whether the claimer owns every partition, read from the ownership table in four index
  -- probes. Then every window row is in its partitions (a partition handing over makes this FALSE), so the set of them
  -- is not read and the membership tests below are planned away, as v_map plans the legacy arm away.
  v_all_mine BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map() AND __SCHEMA__._wh_i_own_every_partition(p_instance_id);
  -- 1121 (#2958, C6): in map mode, while the safety sweep runs (wh_lapsed_lease_sweep_is_fresh, 1140), the expired-lease
  -- window reads only the claimer's own lapsed leases. Only a partition's owner may take its rows, so another holder's lapsed
  -- lease there is a release that failed or has not run yet, and the sweep releases it within two of its graces. Without a
  -- fresh sweep (an older maintainer, or none) and in the legacy mode every holder's lapsed lease is read, as before.
  v_own_lapsed_only BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map() AND __SCHEMA__.wh_lapsed_lease_sweep_is_fresh();
  -- 1121 (#2958, C7): whether this queue's split intake indexes (owner-led and no-intake, built concurrently after the
  -- migrations) are valid. Until they are, the window reads its one arrival range as before C7, through the arrival index
  -- they replace, which stays until both are built: the owner range has no index to stop at before then, so reading it
  -- would walk every other owner's backlog. A constant at plan time under claim_work's force_custom_plan.
  v_intake BOOLEAN := __SCHEMA__._wh_intake_indexes_ready(0::SMALLINT);
  v_run INTEGER := GREATEST(COALESCE(p_run_length, 1), 1);
  -- LEAST ignores a NULL, so a NULL head cap falls back to the row bound, and a NULL row bound (an
  -- untaught caller) stays unlimited exactly as before.
  v_heads INTEGER := LEAST(p_max_heads, p_max_rows);
  -- 194: how many of the oldest claimable rows this call examines, per lane: eight times the heads it
  -- chooses (the window only chooses heads; each head's run is walked separately below, priced by its
  -- share). A constant against the backlog, as 159 made it for the inbox. A NULL head bound (an
  -- untaught caller) keeps the window unlimited, exactly as before. A variable rather than a subquery,
  -- so the planner sees the number: with a LIMIT it cannot read it estimates the whole table, and a
  -- plan built for the whole table joins the window back to wh_outbox by hashing wh_outbox.
  v_window BIGINT := CASE WHEN v_heads IS NULL THEN NULL
                          ELSE GREATEST(LEAST(v_heads, 1000000), 1)::BIGINT * 8 END;
  -- 1340 (#2845): the candidate heads read, oldest first: the overfetch times the heads, within the window. In map mode
  -- only a partition's owner claims its rows, so no peer competes for a head and the heads are read as before.
  v_candidates BIGINT := CASE WHEN v_heads IS NULL THEN NULL
                              WHEN __SCHEMA__.wh_partition_ownership_by_map() THEN v_heads
                              ELSE LEAST(v_heads::BIGINT * GREATEST(COALESCE(p_head_overfetch, 3), 1),
                                         GREATEST(LEAST(v_heads, 1000000), 1)::BIGINT * 8) END;
  -- 1690 (#2995): the most rows one stream's walk can read, whatever its share: a run, or every head when they are all its
  -- own. NULL (an untaught caller) is unlimited, as the heads are.
  v_walk BIGINT := CASE WHEN v_heads IS NULL THEN NULL ELSE GREATEST(v_run, v_heads) END;
  -- 1340 (#2845): the stream token's namespace: this schema's outbox claim (the schema unquoted, so both drivers' forms
  -- agree, README rule 14).
  v_token_prefix TEXT := 'wh_outbox_claim:' || replace('__SCHEMA__', '"', '') || ':';
BEGIN
  RETURN QUERY
  -- Bound ACQUISITION: see claim_orphaned_inbox (mig 025) for the full rationale. Unbounded, this
  -- statement leases every eligible row at once and charges an attempt to each, so the caller's
  -- claim limit governs only what comes back out, never how much gets taken. LIMIT NULL is
  -- unlimited in Postgres, so the default preserves the previous behavior for untaught callers.
  WITH
  -- 566 (#2555): in map mode, the partitions this instance owns, read once per call through wh_partitions_i_own (the set
  -- form of wh_i_own: the same rule over the same table) and tested by hash membership, as the rank was tested by
  -- arithmetic. A per-row probe over the window would cost one index probe per row the window reads. Empty when off.
  mine_partitions AS MATERIALIZED (
    SELECT mp.partition_number
    FROM __SCHEMA__.wh_partitions_i_own(p_instance_id) AS mp(partition_number)
    WHERE v_map
      AND NOT v_all_mine  -- 1121: every partition is the claimer's
  ),
  -- 1690: every other registered instance, judged once per call by the one liveness rule (317, #2027; p_stale_cutoff is
  -- kept in the signature and no longer read). Not read in map mode.
  peers AS MATERIALIZED (
    SELECT si.instance_id AS peer_instance_id,
           __SCHEMA__.wh_instance_liveness(si, si.instance_id IN (SELECT h.instance_id FROM __SCHEMA__.wh_direct_alive_lock_holders() h)) AS peer_live
    FROM __SCHEMA__.wh_service_instances si
    WHERE si.instance_id <> p_instance_id
      AND NOT v_map
  ),
  -- 194: ownership is a property of the STREAM, so it is decided once per call against the two small
  -- sets below and tested by hash membership (145's shape for the inbox). "Live" keeps 025's meaning:
  -- a heartbeat within p_stale_cutoff OR a registered LISTEN connection in pg_stat_activity.
  others_live AS MATERIALIZED (
    SELECT DISTINCT ast.stream_id
    FROM __SCHEMA__.wh_active_streams ast
    -- 1690: from the peers' one reading, which held_elsewhere below shares.
    JOIN peers p ON p.peer_instance_id = ast.assigned_instance_id
    WHERE p.peer_live
      AND ast.lease_expiry > p_now
      -- 566 (#2555): a stored owner holds nothing in map mode.
      AND NOT v_map
  ),
  -- 1690 (#2995): the streams a peer that is not live still leases a row of, each with the first such row. Nothing from
  -- that row on can move until the lease lapses or is released, so those rows choose no stream below: a vanished
  -- instance's streams would otherwise fill the heads with streams that cannot move. Read through
  -- idx_outbox_outstanding_by_instance for the peers that are not live only, so it is priced by what a vanished instance
  -- left leased and reads nothing while every peer is live. Not read in map mode, where only a partition's owner may lease
  -- its rows. It is a reading for choosing, so it goes by arrival, which the window's covering indexes carry (reading the
  -- emission position would take every window row from the heap); what a stream may lease is decided by its walk.
  held_elsewhere AS MATERIALIZED (
    SELECT DISTINCT ON (o.stream_id)
           o.stream_id AS held_stream_id, o.created_at AS held_created_at, o.message_id AS held_message_id
    FROM peers p
    JOIN __SCHEMA__.wh_outbox o ON o.instance_id = p.peer_instance_id
    WHERE NOT p.peer_live
      AND NOT v_map
      AND o.processed_at IS NULL
      AND o.published_at IS NULL
      AND o.coalesce_group IS NULL
      AND o.lease_expiry > p_now
      AND o.stream_id IS NOT NULL
    ORDER BY o.stream_id, o.created_at, o.message_id
  ),
  mine_owned AS MATERIALIZED (
    SELECT ast.stream_id
    FROM __SCHEMA__.wh_active_streams ast
    WHERE ast.assigned_instance_id = p_instance_id
      AND ast.lease_expiry > p_now
      AND NOT v_map
  ),
  -- 194: the rows this call looks at, read once, each lane in an order an index carries and stopped
  -- at the window. Before this the heads were chosen by walking every pending row in arrival order
  -- and testing each for ownership until a batch was found. Under a load the oldest pending rows are
  -- the unleased tails of streams a live peer owns (it leases a run at a time), so every other
  -- instance walked all of them on every poll and found nothing: a measured call returned 13 rows
  -- after visiting 79,590,235 shared buffers, almost all cache hits. The bound has to be on rows
  -- examined, not on rows found, or a call that cannot reach its LIMIT runs to the end of the table.
  --   unowned rows by arrival, through idx_outbox_pending_arrival (157);
  --   expired leases by expiry, through idx_outbox_lease_expiry (158), so a lease that lapsed on a
  --   vanished instance is reclaimed wherever it sits in arrival order.
  -- A row deferred into the future is not claimable and does not take a place in the window, as in
  -- the inbox: a parked row (scheduled_for = infinity) must never be able to fill it.
  scanned AS MATERIALIZED (
    -- 1121 (#2958, C7): the unowned rows in two ranges, the claimer's own intake (map mode) and the rows of no recorded
    -- owner (legacy mode, an older writer, a re-queue), each by arrival, so another owner's older backlog never fills the
    -- claimer's window.
    (SELECT o.message_id AS s_message_id, o.stream_id AS s_stream_id, o.created_at AS s_created_at,
            o.partition_number AS s_partition_number
     FROM __SCHEMA__.wh_outbox o
     WHERE o.processed_at IS NULL
       AND o.coalesce_group IS NULL
       AND o.instance_id IS NULL
       AND v_map AND v_intake AND o.intake_owner = p_instance_id
       AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now)
     ORDER BY o.created_at, o.message_id
     LIMIT v_window)
    UNION ALL
    (SELECT o.message_id, o.stream_id, o.created_at, o.partition_number
     FROM __SCHEMA__.wh_outbox o
     WHERE o.processed_at IS NULL
       AND o.coalesce_group IS NULL
       AND o.instance_id IS NULL
       AND (NOT v_intake OR o.intake_owner IS NULL)
       AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now)
     ORDER BY o.created_at, o.message_id
     LIMIT v_window)
    UNION ALL
    (SELECT o.message_id, o.stream_id, o.created_at, o.partition_number
     FROM __SCHEMA__.wh_outbox o
     WHERE o.processed_at IS NULL
       AND o.coalesce_group IS NULL
       AND o.instance_id IS NOT NULL
       AND o.lease_expiry < p_now
       -- 1121 (C6): the claimer's own lapsed leases only while the sweep runs; a constant at plan time, so the lane is then
       -- a read of the holder's own leases (idx_outbox_outstanding_by_instance) and no other holder's entry is visited.
       AND (NOT v_own_lapsed_only OR o.instance_id = p_instance_id)
       AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now)
     ORDER BY o.lease_expiry, o.created_at, o.message_id
     LIMIT v_window)
  ),
  -- The ownership rules, unchanged from 148, applied to the window only.
  eligible AS MATERIALIZED (
    -- 1340: with its stream, so the candidates below read no row again.
    SELECT s.s_message_id AS e_message_id, s.s_created_at AS e_created_at, s.s_stream_id AS e_stream_id
    FROM scanned s
    WHERE (
        EXISTS (SELECT 1 FROM mine_owned m WHERE m.stream_id = s.s_stream_id)
        OR (
          (s.s_partition_number IS NULL
           OR CASE WHEN v_map THEN (v_all_mine OR (s.s_partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(s.s_partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END)
          AND NOT EXISTS (SELECT 1 FROM others_live ol WHERE ol.stream_id = s.s_stream_id)
        )
      )
      -- 1690 (#2995): nor a row behind one a vanished instance still leases (held_elsewhere).
      AND NOT EXISTS (
        SELECT 1 FROM held_elsewhere he
        WHERE he.held_stream_id = s.s_stream_id
          AND (he.held_created_at, he.held_message_id) < (s.s_created_at, s.s_message_id))
  ),
  -- 1340 (#2845): the CANDIDATE heads, read and not locked: the oldest claimable rows of the window, the overfetch times
  -- the heads this call may take. The heads were locked here, in arrival order, ahead of a second pass over the runs;
  -- SKIP LOCKED can still wait (lock_seq says when), so a claim then held a head while it waited on a row that sorts
  -- before it, which a completion, taking the one order, could hold while it waited on the head: a deadlock. Read from
  -- the window itself, which holds every predicate the head needs under this statement's snapshot: the join back to
  -- wh_outbox that re-asserted them was the lock's, and the lock is now lock_seq's. The stream-ordering rule is tested
  -- in arrival order and stops at the candidates (OFFSET 0 keeps it above the sort), so it probes only the rows it takes.
  candidates_read AS MATERIALIZED (
    SELECT w.e_message_id AS cr_message_id, w.e_stream_id AS cr_stream_id, w.e_created_at AS cr_created_at
    FROM (SELECT e.* FROM eligible e ORDER BY e.e_created_at, e.e_message_id OFFSET 0) w
    -- The stream-ordering rule from 148: an earlier row deferred into the future blocks the later ones.
    WHERE NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_outbox earlier
        WHERE earlier.stream_id = w.e_stream_id
          AND earlier.created_at < w.e_created_at
          AND earlier.scheduled_for IS NOT NULL
          AND earlier.scheduled_for > p_now
          AND earlier.processed_at IS NULL
          -- 897 (#2786): only a deferred RETRY blocks (the Failed bit process_outbox_failures sets). A row merely
          -- scheduled for later (a timer days ahead) is not part of its stream's order until it comes due, so it holds
          -- back nothing emitted after it. Read on the tuple this probe already fetches for scheduled_for.
          AND (earlier.status & 32768) <> 0
          -- 1690: and only one that will be retried. A row parked for good (Failed, scheduled for 'infinity': an
          -- at-most-once occurrence that failed, process_outbox_failures) never comes due, so nothing waits for it.
          AND earlier.scheduled_for < 'infinity'::TIMESTAMPTZ
          -- #668 H3: a coalesce-pending row parks with scheduled_for = created + MaxDelay,
          -- which made it an 'earlier scheduled row' that blocked EVERY later row on the
          -- same stream from claiming for the whole window: re-armed by each new coalesce
          -- row, i.e. permanently under sustained ingest. Coalesce rows are not deferred
          -- deliveries; they are parked for folding and must not gate their stream.
          AND earlier.coalesce_group IS NULL
      )
    LIMIT v_candidates
  ),
  -- 1340 (#2845): the HEADS, which choose the streams that move this call: the candidates oldest first, each stream's
  -- taken by winning its token, a transaction-scoped advisory try-lock on the stream (it never waits and writes nothing),
  -- up to the heads this call may take. A stream whose token a concurrent claim holds is that claim's: this one moves on
  -- to the next candidate rather than coming back short, and never touches the stream's rows. A row with no stream (a
  -- singleton) needs no token: its row lock settles it. In map mode no token is taken: no peer reads these partitions,
  -- so a token would settle nothing and only fill the server's lock table (a claim may take a thousand heads). The
  -- volatile filter is evaluated row by row above the sort, and the LIMIT stops it at the last head taken, so a claim
  -- holds a token only for a stream it took. OFFSET 0 keeps the filter above the sort: without it the planner pushes the
  -- filter into the subquery, below the sort, and tries every candidate's token, holding streams it never takes.
  candidates AS MATERIALIZED (
    SELECT c.cr_message_id AS cand_message_id, c.cr_stream_id AS cand_stream_id, c.cr_created_at AS cand_created_at
    FROM (SELECT cr.* FROM candidates_read cr ORDER BY cr.cr_created_at, cr.cr_message_id OFFSET 0) c
    WHERE v_map
       OR c.cr_stream_id IS NULL
       OR c.cr_stream_id = __EMPTY_UUID__::uuid
       OR pg_try_advisory_xact_lock(hashtextextended(v_token_prefix || c.cr_stream_id::text, 0))
    LIMIT v_heads
  ),
  -- 171: the streams the heads chose, each walked below. A NULL or empty stream id is a singleton (the drain looks it up
  -- by message id), so it has no run. 1690 (#2995): walked at every run length, 1 included, because what the call may lease
  -- of a stream is a prefix of this walk and never a head on its own: a head was leased whatever stood before it, so a
  -- stream's later row was leased while its earlier row was held by another session or leased by another instance. With how
  -- many heads the stream has, so a stream still moves by all of them when they are more than its share.
  run_streams AS (
    SELECT c.cand_stream_id AS run_stream_id, count(*) AS head_count
    FROM candidates c
    WHERE c.cand_stream_id IS NOT NULL
      AND c.cand_stream_id <> __EMPTY_UUID__::uuid
    GROUP BY c.cand_stream_id
  ),
  -- Each stream's share of the row bound: the run length, or an even split of the bound when the
  -- chosen streams cannot all have a full run. Walking only the share is what keeps the walk priced
  -- by the batch: streams x share is about the row bound, never streams x run length.
  run_share AS (
    SELECT CASE
             WHEN p_max_rows IS NULL THEN v_run
             ELSE LEAST(v_run, GREATEST(1, CEIL(p_max_rows::NUMERIC / GREATEST(count(*), 1))::INTEGER))
           END AS share
    FROM run_streams
  ),
  run_walk AS (
    SELECT w.w_message_id, w.w_stream_id, w.w_created_at, w.w_takeable, w.w_pos
    FROM run_streams rs
    CROSS JOIN LATERAL (
      -- The stream's pending rows from its first entry, in its own order, skipping the ones this
      -- instance already holds under a live lease (they are its own run already, in flight). One
      -- range scan on idx_outbox_stream_emission: Index Cond stream_id = rs.run_stream_id, the ORDER BY
      -- is the index order, and the LIMIT stops the scan at the share (1690: or at the stream's heads, when more).
      --
      -- 1690: two bounds, the inner one a number the planner can read. The outer one is what the walk takes; it depends on
      -- the streams chosen, so the planner cannot see it, estimates a tenth of the stream, and on a deep backlog prices
      -- the whole statement into JIT compilation, which costs more than the claim.
      SELECT b.w_message_id, b.w_stream_id, b.w_created_at, b.w_takeable, b.w_pos
      FROM (
        SELECT o.message_id AS w_message_id,
               o.stream_id AS w_stream_id,
               o.created_at AS w_created_at,
               o.emission_position AS w_position,
               -- COALESCEd because bool_and below skips a NULL, which would read as "not blocking".
               COALESCE((o.instance_id IS NULL OR o.lease_expiry < p_now)
                 AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now), FALSE) AS w_takeable,
               -- 579 (#2551): the run is the stream's next rows in emission order, never by id.
               ROW_NUMBER() OVER (ORDER BY o.emission_position) AS w_pos
        FROM __SCHEMA__.wh_outbox o
        WHERE o.stream_id = rs.run_stream_id
          AND o.processed_at IS NULL
          AND o.published_at IS NULL
          AND o.coalesce_group IS NULL
          AND (o.instance_id IS DISTINCT FROM p_instance_id
               OR o.lease_expiry IS NULL
               OR o.lease_expiry <= p_now)
          -- 897 (#2786): a row scheduled for later and never failed is skipped, so it is neither a gap nor a place in
          -- the share; it takes its place when it comes due. A deferred retry (Failed bit) stays, and ends the run below.
          -- 1690: a row parked for good (Failed, scheduled for 'infinity') is skipped too: it never comes due.
          AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now
               OR ((o.status & 32768) <> 0 AND o.scheduled_for < 'infinity'::TIMESTAMPTZ))
        ORDER BY o.emission_position
        LIMIT v_walk
      ) b
      ORDER BY b.w_position
      LIMIT GREATEST((SELECT share FROM run_share), rs.head_count)
    ) w
  ),
  -- A run is a prefix: it ends at the first row this instance may not take -- a row another
  -- instance holds under a live lease, or a retry deferred into the future (897: a row merely
  -- scheduled for later is not in the walk at all). Taking a row beyond it
  -- would publish past a row that has not been published.
  run_open AS (
    SELECT rw.*, bool_and(rw.w_takeable) OVER (PARTITION BY rw.w_stream_id ORDER BY rw.w_pos) AS w_open
    FROM run_walk rw
  ),
  -- 1340 (#2845): what this call may lease, by stream: its first row in the one order (the GATE) and the rest behind it.
  -- 1690 (#2995): of the stream's open walk alone, not of its heads, as in the continuation. The gate is the walk's first
  -- row, unless a row emitted later carries an earlier arrival time; the rows leased are a prefix either way (run_first_gap).
  -- A singleton row is its own unit, with nothing behind it.
  unit_gate AS MATERIALIZED (
    (SELECT DISTINCT ON (ro.w_stream_id)
            ro.w_message_id AS gate_message_id, ro.w_stream_id AS gate_stream_id,
            ro.w_created_at AS gate_created_at
     FROM run_open ro
     WHERE ro.w_open
     ORDER BY ro.w_stream_id, ro.w_created_at, ro.w_message_id)
    UNION ALL
    SELECT c.cand_message_id, c.cand_stream_id, c.cand_created_at
    FROM candidates c
    WHERE c.cand_stream_id IS NULL
       OR c.cand_stream_id = __EMPTY_UUID__::uuid
  ),
  -- The ids are collected here and the lock probes them by key: an IN over the walk cannot be estimated (its LIMIT is a
  -- subquery), and hashed each stream's whole backlog.
  unit_rest AS (
    SELECT g.gate_stream_id AS rest_stream_id, array_agg(ro.w_message_id) AS rest_ids
    FROM unit_gate g
    JOIN run_open ro ON ro.w_stream_id = g.gate_stream_id
    WHERE ro.w_open
      AND (ro.w_created_at, ro.w_message_id) > (g.gate_created_at, g.gate_message_id)
    GROUP BY g.gate_stream_id
  ),
  -- 1340 (#2845): THE lock sequence, the only place this call locks outbox rows. The units are driven in the one order
  -- every writer of the outbox uses, (stream_id, created_at, message_id); for each, the gate is locked, and only when the
  -- gate is obtained is the rest locked, sorted in the same order. So the statement's locks run in the one order, and a
  -- stream whose gate another session holds (a completion, a failure release, the drain's continuation) is skipped whole:
  -- none of its rows is left locked by this claim, where it would block every other session until the claim committed
  -- without ever being leased.
  --
  -- SKIP LOCKED is not a promise never to wait: when a row's updater commits between the lock's visibility check and its
  -- conditional wait, PostgreSQL 17 follows the update chain (heap_lock_updated_tuple_rec) and waits on the newer
  -- version's locker unconditionally. Taken in the one order, that wait is on a row that sorts after every row this
  -- statement holds, as any ordered waiting statement's is, so it cannot close a cycle with the completion, the failure
  -- release, the renewal or a release. The stream tokens are only ever tried, never waited on, so they are in no cycle.
  --
  -- 172: each lock re-asserts that the row is still takeable. The walk above read the rows under the statement's
  -- snapshot; a row another session leased and committed since then passes a lock that tests only its id, and this
  -- statement then held it until claim_work committed while never updating it. With the predicate the lock's recheck
  -- drops it, and it ends the run as a gap does. 1340: coalesce_group too, which the UPDATE below re-asserts, so a row
  -- coalesced since the snapshot ends the run rather than leaving a hole in it.
  lock_seq AS MATERIALIZED (
    SELECT gl.gate_locked AS seq_gate, rl.rest_locked AS seq_rest
    FROM (
      SELECT g.gate_message_id, g.gate_stream_id, g.gate_created_at, ur.rest_ids
      FROM unit_gate g
      LEFT JOIN unit_rest ur ON ur.rest_stream_id = g.gate_stream_id
      ORDER BY g.gate_stream_id, g.gate_created_at, g.gate_message_id
    ) d
    CROSS JOIN LATERAL (
      SELECT o.message_id AS gate_locked
      FROM __SCHEMA__.wh_outbox o
      WHERE o.message_id = d.gate_message_id
        AND (o.instance_id IS NULL OR o.lease_expiry < p_now)
        AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now)
        AND o.processed_at IS NULL
        AND o.coalesce_group IS NULL
      FOR UPDATE OF o SKIP LOCKED
    ) gl
    CROSS JOIN LATERAL (
      SELECT array_agg(l.message_id) AS rest_locked
      FROM (
        SELECT o.message_id
        FROM __SCHEMA__.wh_outbox o
        WHERE o.message_id = ANY(d.rest_ids)
          -- Reads the gate's lock, so this step runs after it and only for a gate obtained.
          AND gl.gate_locked IS NOT NULL
          AND (o.instance_id IS NULL OR o.lease_expiry < p_now)
          AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now)
          AND o.processed_at IS NULL
          AND o.coalesce_group IS NULL
        ORDER BY o.stream_id, o.created_at, o.message_id
        FOR UPDATE OF o SKIP LOCKED
      ) l
    ) rl
  ),
  locked_ids AS MATERIALIZED (
    SELECT ls.seq_gate AS locked_message_id FROM lock_seq ls
    UNION ALL
    SELECT unnest(ls.seq_rest) FROM lock_seq ls
  ),
  -- The singletons the sequence took, each on its own.
  singles AS (
    SELECT c.cand_message_id, c.cand_created_at
    FROM candidates c
    WHERE (c.cand_stream_id IS NULL OR c.cand_stream_id = __EMPTY_UUID__::uuid)
      AND EXISTS (SELECT 1 FROM locked_ids li WHERE li.locked_message_id = c.cand_message_id)
  ),
  -- ...and a run ends at the first row another session holds locked, for the same reason: a lock
  -- skipped in the middle of a run would leave a gap in it. 1690: a stream whose gate was not obtained has none of its
  -- rows here, so its gap is its first row and it does not move.
  run_first_gap AS (
    SELECT ro.w_stream_id AS gap_stream_id, MIN(ro.w_pos) AS gap_pos
    FROM run_open ro
    WHERE ro.w_open
      AND NOT EXISTS (SELECT 1 FROM locked_ids li WHERE li.locked_message_id = ro.w_message_id)
    GROUP BY ro.w_stream_id
  ),
  run_rows AS (
    SELECT ro.w_message_id, ro.w_pos, ro.w_created_at
    FROM run_open ro
    LEFT JOIN run_first_gap g ON g.gap_stream_id = ro.w_stream_id
    WHERE ro.w_open
      AND (g.gap_pos IS NULL OR ro.w_pos < g.gap_pos)
  ),
  -- Round-robin by position (the singletons and every stream's first row, then every stream's 2nd row before any
  -- stream's 3rd), cut at the row bound. Cutting by position keeps each stream's rows a prefix.
  chosen AS (
    SELECT u.chosen_message_id
    FROM (
      SELECT s.cand_message_id AS chosen_message_id, 1::BIGINT AS chosen_pos, s.cand_created_at AS chosen_created_at
      FROM singles s
      UNION ALL
      SELECT r.w_message_id, r.w_pos, r.w_created_at
      FROM run_rows r
    ) u
    ORDER BY u.chosen_pos, u.chosen_created_at, u.chosen_message_id
    LIMIT p_max_rows
  ),
  claimed AS (
    UPDATE __SCHEMA__.wh_outbox o
    SET instance_id = p_instance_id,
        lease_expiry = p_lease_expiry,
        -- Phase H step 8 slice D: see claim_orphaned_inbox (mig 025). Single-source
        -- attempt counting; first claim → 1, every re-claim bumps; failures don't bump.
        attempts = o.attempts + 1
    FROM chosen c
    WHERE o.message_id = c.chosen_message_id
      AND (o.instance_id IS NULL OR o.lease_expiry < p_now)
      AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now)
      AND o.processed_at IS NULL
      AND o.coalesce_group IS NULL  -- 115: coalesce-pending singles are never leased by the pump
    -- Ownership, partition routing and the stream-ordering check were all resolved in `candidates`
    -- above, every row here is one lock_seq locked, and a run shares its head's stream and so its ownership. Only the
    -- cheap invariants are re-asserted here, against a lease that lapsed between selection and write.
    --
    --   OWNER PATH: a stream's live owner always claims its messages, partition modulo ignored,
    --   which prevents the rank-churn wedge described in migration 025.
    --   UNOWNED / ABANDONED PATH: partition-based load balancing for streams with no live owner;
    --   "live" means a fresh heartbeat OR a registered LISTEN connection in pg_stat_activity.
    --   STREAM ORDERING: an earlier message in the same stream awaiting a future retry blocks the
    --   later ones, so per-stream order survives a scheduled retry. A message scheduled for later
    --   and never attempted does not (897).
    RETURNING o.message_id AS c_message_id, o.stream_id AS c_stream_id, o.partition_number AS c_partition_number
  ),
  -- The stream ledger: one row per stream this call leased rows on. PR #227 split its maintenance
  -- into a REFRESH (a plain UPDATE of the streams this instance already owns under a live lease, so
  -- the steady state never takes the INSERT path) and a PIN for the rest; 172 put each path's rows in
  -- stream_id order.
  --
  -- 200 (#1238): each path in order was not enough, because the refreshes all ran before the pins, so
  -- the statement took its ledger rows in two ascending runs. A claim that refreshes s3 and pins s2
  -- and a claim that refreshes s2 and pins s3 then wait on each other. A claim pins a stream another
  -- instance owns when it sees that owner as not live, which is every stream when the whole fleet's
  -- heartbeats are stale at once.
  --
  -- So every existing ledger row of the claimed streams is locked here, whoever owns it, in the one
  -- order every waiting writer of wh_active_streams uses (172's rule 2). This is the only place this
  -- statement waits for an existing ledger row. The refresh and the takeover below update rows it
  -- already holds and cannot wait, and the insert of a new stream comes after it, in the same order.
  -- The rows locked are the ones the two paths locked before; only their order changes.
  ledger_locked AS (
    SELECT ast.stream_id AS locked_stream_id,
           ast.assigned_instance_id AS locked_owner,
           ast.lease_expiry AS locked_lease_expiry
    -- 202: nothing to lock when the caller writes the ledger itself.
    FROM (SELECT DISTINCT c.c_stream_id FROM claimed c WHERE c.c_stream_id IS NOT NULL AND NOT p_ledger_deferred) cs
    JOIN __SCHEMA__.wh_active_streams ast ON ast.stream_id = cs.c_stream_id
    ORDER BY ast.stream_id
    FOR UPDATE OF ast
  ),
  -- REFRESH: the streams this instance owns under a live lease, judged on the row as locked. Same
  -- write as before: last_activity_at and the lease move, the owner does not.
  refreshed AS (
    UPDATE __SCHEMA__.wh_active_streams ast
    SET last_activity_at = p_now,
        lease_expiry = p_lease_expiry
    FROM ledger_locked ll
    WHERE ast.stream_id = ll.locked_stream_id
      AND ll.locked_owner = p_instance_id
      AND ll.locked_lease_expiry > p_now
    RETURNING ast.stream_id AS refreshed_stream_id
  ),
  -- TAKEOVER: every other locked row, under the ownership rules the pin's ON CONFLICT branch applied
  -- (148), unchanged. Whoever the CASE leaves as owner holds the lease: a stream with no owner, one
  -- whose owner is no longer registered, or one already this instance's under a lapsed lease is
  -- leased to p_lease_expiry; a stream another registered instance owns keeps its owner and its lease.
  taken_over AS (
    UPDATE __SCHEMA__.wh_active_streams ast
    SET last_activity_at = p_now,
        assigned_instance_id = CASE
          -- 566 (#2555): in map mode the partition's owner claimed the stream, so the ledger names it.
          WHEN v_map THEN p_instance_id
          WHEN ast.assigned_instance_id IS NULL THEN p_instance_id
          WHEN NOT EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_service_instances si
            WHERE si.instance_id = ast.assigned_instance_id
          ) THEN p_instance_id
          ELSE ast.assigned_instance_id
        END,
        lease_expiry = CASE
          WHEN v_map THEN p_lease_expiry
          WHEN ast.assigned_instance_id IS NULL THEN p_lease_expiry
          WHEN ast.assigned_instance_id = p_instance_id THEN p_lease_expiry
          WHEN NOT EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_service_instances si
            WHERE si.instance_id = ast.assigned_instance_id
          ) THEN p_lease_expiry
          ELSE ast.lease_expiry
        END
    FROM ledger_locked ll
    WHERE ast.stream_id = ll.locked_stream_id
      -- Exactly the rows the refresh does not take. COALESCEd because a NULL owner or lease makes the
      -- refresh's test NULL, and NOT NULL would leave the row to neither path.
      AND NOT COALESCE(ll.locked_owner = p_instance_id AND ll.locked_lease_expiry > p_now, FALSE)
    RETURNING ast.stream_id AS taken_stream_id
  ),
  -- PIN: the streams with no ledger row, inserted after the lock pass and in stream_id order. The
  -- sort consumes the whole anti-join before the first insert, and a stream that is not in
  -- ledger_locked reads it to the end, so every row lock above is taken before any insert. An insert
  -- waits only for another claim's uncommitted insert of the same stream, which that claim also makes
  -- after its own lock pass and in the same order. A row that another session created and committed
  -- since this statement's snapshot is left to it (DO NOTHING) rather than locked here, out of order.
  pinned AS (
    INSERT INTO __SCHEMA__.wh_active_streams AS ast
      (stream_id, partition_number, assigned_instance_id, last_activity_at, lease_expiry)
    SELECT DISTINCT ON (sub.stream_id) sub.stream_id, sub.partition_number, p_instance_id, p_now, p_lease_expiry
    FROM (
      SELECT c.c_stream_id AS stream_id, COALESCE(c.c_partition_number, 0) AS partition_number
      FROM claimed c
      WHERE c.c_stream_id IS NOT NULL
        AND NOT p_ledger_deferred
        AND NOT EXISTS (
          SELECT 1 FROM ledger_locked ll WHERE ll.locked_stream_id = c.c_stream_id
        )
    ) sub
    ORDER BY sub.stream_id
    ON CONFLICT (stream_id) DO NOTHING
    RETURNING ast.stream_id AS pinned_stream_id
  )
  SELECT c.c_message_id AS message_id, c.c_stream_id AS stream_id, c.c_partition_number AS partition_number FROM claimed c;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.claim_orphaned_outbox(UUID, INTEGER, INTEGER, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, TIMESTAMPTZ, INTEGER, INTEGER, INTEGER, BOOLEAN, SMALLINT[], INTEGER) IS
  '1690 (#2995): what a call leases of a stream is a prefix of its pending rows, whichever of them were heads. '
  '1121 (#2958, C7): the unowned window reads the claimer''s own intake (intake_owner, map mode) and rows of no recorded owner, never another owner''s. '
  '1121 (#2958): in map mode a claimer that owns every partition (_wh_i_own_every_partition) reads no ownership set, and '
  'while the safety sweep runs (wh_lapsed_lease_sweep_is_fresh) its expired-lease window reads only its own lapsed leases. '
  'Acquires unowned/abandoned pending outbox rows for an instance (see 024 for the ownership rationale, 115 for the '
  'coalesce-aware selection, 148 for the stream lease). 171: the oldest claimable rows (at most p_max_heads) choose '
  'the streams that move, and each leases up to p_run_length of its next consecutive rows as a prefix, within '
  'p_max_rows in total; a run of 1 is the previous behavior. 172: a run row another session leased since the snapshot '
  'is not locked. 194: the heads are chosen from a window of eight times as many oldest claimable rows per lane '
  '(unowned by arrival, expired leases by expiry), so a poll costs a multiple of its batch whatever the backlog holds. '
  '200: the stream ledger rows of the claimed streams are locked in one stream_id pass, whoever owns them, before they '
  'are refreshed or taken over, and streams with no row are inserted after that pass in the same order. 202: '
  'p_ledger_deferred leaves the ledger to the caller (claim_work writes it once for all its acquisitions), and each '
  'row carries its partition number for that write. 566 (#2554, #2555): with the service''s switch on (wh_partition_ownership_by_map), decided through wh_i_own alone. '
  '897 (#2786): a row scheduled for later and never failed is skipped by the stream''s order (neither a gap nor a blocker) '
  'and takes its place when it comes due; a deferred retry (the Failed bit) still holds the rows after it.'
  ' 1340 (#2845): reads p_head_overfetch times the heads as candidates, oldest first, and takes each stream by a transaction-scoped advisory try-lock on it (none in map mode), so a stream a concurrent claim took is replaced by the next; then locks in one sequence driven in (stream_id, created_at, message_id) order: each stream''s first head, and only when it is obtained the rest of its rows, so a stream whose head another session holds leaves no row locked.';
