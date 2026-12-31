-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1840_AnInstanceWithNoTransportClaimsOnlyWhatItCanDeliver.sql
-- Date: 2026-12-29
-- Description: An instance with no transport registered leases only the outbox rows it can deliver (#3426).
--
--              Such an instance delivers a row with no destination itself: a schedule occurrence to its own receptors,
--              and any other (an event stored for the event store only, a locally routed message) by completing it
--              (#3408). A row that has a destination needs a transport, and its claim leased those too. It could not
--              send them, an instance of the same service that has a transport could not take them while the lease
--              lived, and every claim of one charged it an attempt.
--
--              Each caller now says whether it has a transport (p_has_transport; TRUE, the default, is every caller
--              before this migration and every instance that has one). FALSE changes four things, and nothing for
--              anyone else:
--
--                claim_orphaned_outbox  copied from its last word (1690): a row that needs a transport is not read
--                                       into the window, is no row of a stream's walk, and is no retry or vanished
--                                       peer's lease to wait behind. So it is neither leased nor charged, and the
--                                       rows behind it on its stream are the stream's next ones.
--                claim_work             copied from its last word (1802): takes the fact as its last parameter and
--                                       hands it to the outbox acquisition. Its guards and its re-offer are unchanged:
--                                       the re-offer returns only streams the caller holds a row of, and such a caller
--                                       no longer comes to hold a row that needs a transport.
--                fetch_outbox_batch_in_stream_order
--                                       copied from its last word (1691): a row that needs a transport is no prefix
--                                       gate, since the caller's claim left it unleased and it is never sent there.
--                                       A row with no destination the caller does not hold still is one.
--                wh_continue_outbox_streams_in_emission_order
--                                       copied from its last word (1692): its walk skips a row that needs a transport,
--                                       as the claim's does, so a continuation leases and charges none either.
--
--              What it does not change: who may claim a stream. A row that needs a transport on a partition, or on a
--              stream, that an instance with no transport owns is left unleased and uncharged, and is taken by an
--              instance with a transport once that one comes to own it (the partition map moves, the stream's ledger
--              lease lapses, the owner stops). Order between the rows of one stream that an instance with no transport
--              delivers and the rows of that stream another instance sends is not kept: the first passes the second.
--
--              Lock order: unchanged. The rows a statement locks are a subset of the ones it locked before, taken in
--              the same one order.
--
--              Cost: no write, statement or round trip added; one bound parameter more on each of the three calls.
--              For a caller with a transport the claim and the continuation run under force_custom_plan, where the
--              parameter is a constant and every test of it is planned away, and the fetch, which keeps the session's
--              plan mode, reads its gate through the same probe of the index's own columns in its own CASE arm (the
--              plans are asserted in TransportlessClaimSqlTests). For a caller with none, each window range and each
--              walk reads the destination of the rows it visits and passes over the ones that need a transport, so
--              its poll is priced by how many such rows stand ahead of what it can take.
--
-- Reversal: reversible (the down file restores 1690's claim_orphaned_outbox, 1802's claim_work, 1691's fetch and 1692's
--           continuation verbatim)
-- Dependencies: 1690 (claim_orphaned_outbox), 1802 (claim_work), 1691 (fetch_outbox_batch_in_stream_order), 1692
--               (wh_continue_outbox_streams_in_emission_order)
-- Objects: claim_orphaned_outbox, claim_work, fetch_outbox_batch_in_stream_order,
--          wh_continue_outbox_streams_in_emission_order
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- claim_orphaned_outbox: copied from its last word (1690), with the 1840 delta: p_has_transport.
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
-- <docs>fundamentals/work-coordinator/claim-loop#an-instance-with-no-transport</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:Claim_AnInstanceWithNoTransport_LeasesOnlyTheRowsWithNoDestination_AndChargesNoOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:Claim_AnInstanceWithNoTransport_PassesTheRowsOfAStreamThatNeedATransport_InOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:Claim_AnInstanceWithNoTransport_IsNotHeldBehindARetryOrAVanishedPeersLeaseThatNeedsATransportAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:Claim_AnInstanceWithATransport_ClaimsExactlyAsACallerThatSaysNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:TwoInstances_OneWithNoTransport_TheRowThatNeedsOneIsClaimedOnlyByTheOther_AndTheOccurrenceByEitherAsync</tests>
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
  p_head_overfetch INTEGER DEFAULT 3,
  -- 1840 (#3426): FALSE from an instance with no transport registered. It can deliver only a row with no destination (a
  -- schedule occurrence, an event stored for the event store only, a locally routed message), so that is all it takes: a
  -- row that has a destination is not read into its window, is no row of a stream's walk and holds back nothing behind
  -- it, and so is neither leased nor charged an attempt here. TRUE, the default and every caller before 1840, claims as
  -- before; under claim_work's force_custom_plan the tests below are planned away for it.
  p_has_transport BOOLEAN DEFAULT TRUE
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
      -- 1840 (#3426): a row that needs a transport holds back nothing on an instance with none.
      AND (COALESCE(p_has_transport, TRUE) OR o.destination IS NULL OR o.destination = '')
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
       -- 1840 (#3426): an instance with no transport reads only the rows it can deliver, in each of the three ranges.
       AND (COALESCE(p_has_transport, TRUE) OR o.destination IS NULL OR o.destination = '')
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
       AND (COALESCE(p_has_transport, TRUE) OR o.destination IS NULL OR o.destination = '')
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
       AND (COALESCE(p_has_transport, TRUE) OR o.destination IS NULL OR o.destination = '')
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
          -- 1840 (#3426): nor a retry that needs a transport, on an instance with none: it is never sent there.
          AND (COALESCE(p_has_transport, TRUE) OR earlier.destination IS NULL OR earlier.destination = '')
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
          -- 1840 (#3426): on an instance with no transport a row that needs one is skipped too, whoever holds it: it is
          -- never sent there, so it is neither a gap nor a place in the share, and the rows behind it are the stream's next.
          AND (COALESCE(p_has_transport, TRUE) OR o.destination IS NULL OR o.destination = '')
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
COMMENT ON FUNCTION __SCHEMA__.claim_orphaned_outbox(UUID, INTEGER, INTEGER, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, TIMESTAMPTZ, INTEGER, INTEGER, INTEGER, BOOLEAN, SMALLINT[], INTEGER, BOOLEAN) IS
  '1840 (#3426): p_has_transport = FALSE (an instance with no transport) takes only rows with no destination; a row that has one is not read, walked, leased or charged, and holds back nothing behind it. '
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

-- ---------------------------------------------------------------------------------------------
-- claim_work: copied from its last word (1802), with the 1840 delta: p_has_transport, handed to the outbox acquisition.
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimDueAwarenessSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimInboxAcquiredNoticeSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimDrainStoresSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimGuardSoundnessPropertyTests.cs:AGuardThatStaysShut_NeverHidesWorkItsAcquisitionWouldTakeAsync</tests>
-- <docs>fundamentals/work-coordinator/claim-loop#fresh-and-re-taken-work</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldSetFairShareClaimSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldSetStarvationVolumeSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnerLeaseRenewalSqlTests.cs:Claim_UnderAShare_PastTheAcquisitionBound_TheRestOfItsExpiredRowsWaitForTheNextPoll_UnchargedAsync</tests>
-- <docs>fundamentals/work-coordinator/failure-and-recovery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxHeadOverfetchClaimSqlTests.cs:ACoordinatorsClaim_PassesItsOutboxHeadOverfetchAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimInFlightReofferSqlTests.cs:LeasedPerspectiveStreamInFlight_IsSkippedOnReoffer_WhileIdleHeldStreamIsReturnedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimInFlightReofferSqlTests.cs:LeasedInboxStreamInFlight_IsSkippedOnReoffer_WhileIdleHeldStreamIsReturnedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimInFlightReofferSqlTests.cs:LeasedOutboxStreamInFlight_IsSkippedOnReoffer_WhileIdleHeldStreamIsReturnedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimInFlightReofferSqlTests.cs:OmittedInFlightArrays_StillReofferAllHeldStreamsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimReofferInFlightWalkCostSqlTests.cs:PerspectiveReOffer_PassingOverDeepStreamsInFlight_ReadsOneProbePerStream_NotEveryHeldRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimReofferInFlightWalkCostSqlTests.cs:InboxReOffer_PassingOverDeepStreamsInFlight_ReadsOneProbePerStream_NotEveryHeldRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:ClaimWork_TheInboxAcquisitionAndItsRenewal_LockInOneMessageIdPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:ClaimWork_RenewsTheCallersLapsedLeases_WithoutAnAttempt_InTheAcquisitionsPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:ClaimWork_WithNothingToAcquire_StillRenewsTheCallersLapsedLeasesAsync</tests>
-- <docs>fundamentals/work-coordinator/claim-loop#the-re-offer-hands-on-only-what-the-drain-can-fetch</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxWaitingStreamsDoNotCrowdTheReOfferTests.cs:AWaitingUrgentStream_DoesNotKeepALeasedDispatchableStreamFromTheDrainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxWaitingStreamsDoNotCrowdTheReOfferTests.cs:WaitingCommands_DoNotKeepTheEventsOfTheirOwnBandFromTheDrainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxWaitingStreamsDoNotCrowdTheReOfferTests.cs:AWaitingUrgentStream_DoesNotKeepNewWorkFromBeingClaimedAndDispatchedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxWaitingStreamsDoNotCrowdTheReOfferTests.cs:WaitingRowsThatFillTheOutstandingBudget_StopNeitherLeasedNorNewWorkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxWaitingStreamsDoNotCrowdTheReOfferTests.cs:AWaitingStream_IsOfferedAgainOnceItsHeadIsDue_AndGoesOutInOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxWaitingStreamsDoNotCrowdTheReOfferTests.cs:AStreamWithARowBeforeTheOneThatWaits_IsStillOfferedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxWaitingStreamsDoNotCrowdTheReOfferTests.cs:MoreWaitingStreamsThanAWalkPassesOver_StillLeaveThePlaceToALaterLaneAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperInboxDrainPrefixTests.cs:AWaitingUrgentStream_DoesNotKeepOtherWorkFromTheDrainAsync</tests>
-- <docs>fundamentals/work-coordinator/claim-loop#an-instance-with-no-transport</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:ClaimWork_FromAnInstanceWithNoTransport_OffersOnlyTheStreamsItCanDeliver_AndChargesNoOtherRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:ClaimWork_ACallerThatSaysNothing_ClaimsEveryRow_AsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:TwoInstances_OneWithNoTransport_TheRowThatNeedsOneIsClaimedOnlyByTheOther_AndTheOccurrenceByEitherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:TwoInstances_ARowThatNeedsATransport_OnAPartitionTheInstanceWithNoneOwns_IsTakenByTheOtherOnceItOwnsThePartitionAsync</tests>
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
  p_derivation_scheme SMALLINT DEFAULT NULL,
  -- 1120 (#2958, D5): TRUE from a caller whose drain stores the inbox events it fetches (fetch_inbox_batch_stored, 1142):
  -- the claim then runs no store pass, and its re-offer offers a held stream's unstored events too, which the drain
  -- stores. FALSE, the default, is every caller before it: the claim stores as before, because its drain's fetch does not.
  p_drain_stores BOOLEAN DEFAULT FALSE,
  -- 1232 (#3007): the share of the inbox acquisition's row bound that fresh work (unowned rows) and re-taken work (rows
  -- under a lease that lapsed) are each guaranteed while both have rows; handed to claim_orphaned_inbox. The default is
  -- the framework's (ClaimWorkerOptions.MinimumWorkShare), so a build before 1232, which passes none, is shared the same way.
  p_minimum_share DOUBLE PRECISION DEFAULT 0.25,
  -- 1340 (#2845): how many candidate outbox heads the acquisition reads per head it may take
  -- (ClaimWorkerOptions.OutboxHeadOverfetch), so a claimer that loses a stream to a peer's token takes the next one. A
  -- build before 1340 passes none and gets the framework's default.
  p_outbox_head_overfetch INTEGER DEFAULT 3,
  -- 1486 (#3194): streams whose drain, rewind, or dispatch is actively in flight on this instance; skipped on re-offer.
  p_in_flight_outbox_streams UUID[] DEFAULT NULL,
  p_in_flight_inbox_streams UUID[] DEFAULT NULL,
  p_in_flight_perspective_streams UUID[] DEFAULT NULL,
  -- 1840 (#3426): whether the caller has a transport registered (ClaimWorkRequest.HasTransport, from its publish
  -- strategy). FALSE is handed to the outbox acquisition, which then takes only rows with no destination, the ones such
  -- an instance can deliver; a row that needs a transport is left unleased and uncharged for an instance that has one.
  -- TRUE, the default, is every caller before 1840 and every instance with a transport: the claim is unchanged for it.
  p_has_transport BOOLEAN DEFAULT TRUE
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
  -- 1802 (#3346): the waiting streams one re-offer walk passes over at most, as many as the default batch of streams.
  c_max_waiting_streams_passed CONSTANT INTEGER := 1000;
  v_has_any_work BOOLEAN;
  -- 167: the idle band's admission, decided once per poll in the outer block. 170: it bounds inbox
  -- ACQUISITION and the perspective lane loop; the inbox re-offer no longer reads it.
  v_idle_admitted BOOLEAN := FALSE;  -- may the idle band be claimed at all on this poll
  v_idle_capped BOOLEAN := FALSE;    -- admitted by trickle, so bounded to a slice
  -- What to hand acquisition: 0 withheld, NULL full width, N a trickle slice.
  v_idle_acquire_rows INTEGER := 0;
  v_idle_oldest INTERVAL;            -- age of the oldest idle row this instance can see
  -- 1120 (#2958): set when the short-circuit already read v_idle_oldest, so the poll does not read it twice.
  v_idle_probed BOOLEAN := FALSE;
  -- 1120 (#2958, C6): whether the guards count another holder's lapsed lease: always, but in map mode while the safety
  -- sweep runs (wh_lapsed_lease_sweep_is_fresh, 1140), when the acquisitions leave those leases to it (1121).
  v_peer_lapsed BOOLEAN := NOT (__SCHEMA__.wh_partition_ownership_by_map() AND __SCHEMA__.wh_lapsed_lease_sweep_is_fresh());
BEGIN
  -- 157: this function runs under plan_cache_mode = force_custom_plan (see its closing clause), so
  -- the plans below and in the acquisition functions it calls are made for the tables as they are
  -- at each poll, never kept from a poll that found them empty. 1016 (#2919): except its probes, which
  -- run in the _wh_claim_* helpers under their own plan_cache_mode = auto and keep their plans.
  -- Empty-call short-circuit: cheap indexed EXISTS lookups on partial indexes.
  -- Each LIMIT 1 against an existing partial index is sub-millisecond when buffer-cached.
  -- 115: coalesce-pending rows are not claim-pump work, they wait for the coalesce worker.


  -- 1016 (#2919): the probes keep their plans between polls; the claim's own statements below are planned for every call.
  -- 1120 (#2958): the short-circuit asks whether there is work this claim could act on NOW, not whether any queue holds a
  -- pending row. Any pending row kept it open: saga timers scheduled days ahead, idle-band events withheld while the
  -- service is busy (167), unowned inbox rows while the caller's working set is full (390), on every poll, and the poll
  -- then planned and ran the whole claim to take nothing. Work the claim could act on is a row the caller holds (re-offer,
  -- renewal, store pass), or a row one of its acquisitions could take, ownership aside: _wh_claimable_candidates, the one
  -- row filter the guards below and the pull sources use. The idle band is asked about only when nothing else is there,
  -- since its admission costs a probe of its own (read once: the body below reuses it).
  v_has_any_work := __SCHEMA__._wh_claim_holds_work(p_instance_id);
  IF NOT v_has_any_work THEN
    v_has_any_work := EXISTS (SELECT 1 FROM __SCHEMA__._wh_claimable_candidates(0::SMALLINT, p_instance_id, NOW(), TRUE, v_peer_lapsed, 1));
  END IF;
  IF NOT v_has_any_work AND p_acquire_inbox THEN
    v_has_any_work := EXISTS (SELECT 1 FROM __SCHEMA__._wh_claimable_candidates(1::SMALLINT, p_instance_id, NOW(), FALSE, v_peer_lapsed, 1));
  END IF;
  IF NOT v_has_any_work AND COALESCE(p_max_perspective_streams, p_max_streams) > 0 THEN
    v_has_any_work := EXISTS (SELECT 1 FROM __SCHEMA__._wh_claimable_candidates(2::SMALLINT, p_instance_id, NOW(), FALSE, v_peer_lapsed, 1));
  END IF;
  -- The idle band, of the inbox and (1121, Q10) of the perspective events, which both acquire it only once admitted.
  IF NOT v_has_any_work AND (p_acquire_inbox OR COALESCE(p_max_perspective_streams, p_max_streams) > 0) THEN
    v_idle_oldest := __SCHEMA__._wh_claim_idle_oldest(p_instance_id, NOW());
    v_idle_probed := TRUE;
    IF v_idle_oldest IS NOT NULL
       AND (p_idle_settled OR v_idle_oldest >= p_idle_force_after OR v_idle_oldest >= p_idle_trickle_after) THEN
      v_has_any_work := (p_acquire_inbox
          AND EXISTS (SELECT 1 FROM __SCHEMA__._wh_claimable_candidates(1::SMALLINT, p_instance_id, NOW(), TRUE, v_peer_lapsed, 1)))
        OR (COALESCE(p_max_perspective_streams, p_max_streams) > 0
          AND EXISTS (SELECT 1 FROM __SCHEMA__._wh_claimable_candidates(2::SMALLINT, p_instance_id, NOW(), TRUE, v_peer_lapsed, 1)));
    END IF;
  END IF;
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
    -- 1120 (#2958): the inbox rows the inbox acquisition leased on this call, for the acquired notice below.
    v_inbox_acquired INTEGER := 0;
    -- 1711 (#3002): whether this poll acquires inbox rows, and whether the caller has a lapsed lease to renew.
    v_inbox_acquire BOOLEAN := FALSE;
    v_inbox_renew BOOLEAN := FALSE;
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
    -- 1120 (#2958): unless the short-circuit already read it in this call (NOW() is the transaction's time either way).
    IF NOT v_idle_probed THEN
      v_idle_oldest := __SCHEMA__._wh_claim_idle_oldest(p_instance_id, v_now);
    END IF;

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
    -- 1120 (#2958): the guard opens only for a row the acquisition could take, ownership aside: unowned and DUE (a timer
    -- scheduled ahead no longer opens it on every poll, and the acquisition then walked every such timer to take
    -- nothing), or under a lease that ran out (any holder's, as the acquisition's expired window takes them). One row of
    -- _wh_claimable_candidates, its plans kept.
    IF EXISTS (SELECT 1 FROM __SCHEMA__._wh_claimable_candidates(0::SMALLINT, p_instance_id, v_now, TRUE, v_peer_lapsed, 1)) THEN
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
        v_owners,
        GREATEST(COALESCE(p_outbox_head_overfetch, 3), 1),  -- 1340 (#2845)
        COALESCE(p_has_transport, TRUE)  -- 1840 (#3426)
      ) a;
    END IF;

    -- Claim orphaned / unowned inbox work, same predicate shape.
    -- 158: two index probes; see the outbox guard above.
    -- 390 (#1853): not while the caller's inbox working set is at its byte budget. Its drain would hand every new row
    -- back, so leasing them is a claim, a fetch and a release on every poll for nothing. The probes are skipped too.
    -- 1120 (#2958): the guard opens only for a row the acquisition could take, ownership aside: unowned, due, and outside
    -- the idle band unless this poll admitted it (167: an idle-band event withheld while the service is busy no longer
    -- opens it on every poll), or under a lease that ran out (any holder's, as the acquisition's expired lanes take them).
    -- An idle-band COMMAND is a candidate whatever the admission: the command lane takes it (170). One row of
    -- _wh_claimable_candidates, its plans kept.
    v_inbox_acquire := p_acquire_inbox
       AND EXISTS (SELECT 1 FROM __SCHEMA__._wh_claimable_candidates(1::SMALLINT, p_instance_id, v_now, v_idle_admitted, v_peer_lapsed, 1));
    -- 462 (#2345): this instance's inbox rows whose lease ran out, on streams it still owns, are renewed and offered
    -- again by the walk below; before, the walk passed over each of them on every poll until acquisition re-leased it.
    -- Ownership is acquisition's rule without stealing: the stream's ledger lease is this instance's and live, or the
    -- row's partition falls to its rank and no live peer holds the stream (the instance count changing moves the
    -- partition, and a stream a peer drains is the peer's). Anything else is left to acquisition, as before. No
    -- attempt is charged and no failure recorded: the row waited, it did not fail. Read oldest lease first through
    -- idx_inbox_state_lease_order, a claim window at a time, so the cost follows the batch; and the streams join the one
    -- ledger pass below, so a stream whose rows this instance holds under a live lease is its stream in the ledger.
    -- 1711 (#3002): the renewal is the acquisition's (its p_renew_window), locked in the acquisition's one message_id
    -- pass. Before, it was a second SKIP LOCKED pass here, by row address, after the acquisition's rows were held; a
    -- pass that waits while it holds rows out of order is half of a lock cycle. The probe is the one that opened it.
    -- 1232 (#3007): while the claim acquires under a share, the renewal takes at most what the inbox row bound has left
    -- after the acquisition's batch, oldest lease first (p_renew_within_rows): renewing its whole window filled the
    -- outstanding budget with rows that outran their lease, and fresh work starved behind it. While it does not acquire
    -- (p_acquire_inbox FALSE: the working set is at its byte budget) the renewal keeps the leases of rows the instance
    -- already holds and leases nothing new, so it keeps its window; and a caller that asks for no share claims as before.
    v_inbox_renew := EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_inbox_state
      WHERE lease_expiry < v_now
        AND processed_at IS NULL
        AND instance_id IS NOT NULL
        AND instance_id = p_instance_id
      LIMIT 1
    );
    IF v_inbox_acquire OR v_inbox_renew THEN
      -- p_max_streams bounds ACQUISITION here, not just the re-emission below. Omitting it let this
      -- call lease the entire eligible backlog in one statement, charging an attempt to every row ,
      -- while the caller's claim window and outstanding budget bounded only what came back out of
      -- eligible_inbox. Both throttles sat downstream of the flood, so neither could ever have held.
      -- 145: acquisition has its own ROW bound. p_max_streams is a stream count; handing it to the
      -- acquisition as a row cap turned fat streams into one row per cycle (#714). The caller passes
      -- the rows it can afford; a caller that does not is bounded by the stream count as before.
      -- 202: the ledger is deferred (the last argument) and collected for the one pass below.
      -- 1120 (#2958): counted, as the outbox acquisition is (171), for the acquired notice below.
      -- 1711 (#3002): a renewed row is not an acquisition; its stream joins the ledger pass as before.
      SELECT (count(*) FILTER (WHERE NOT a.renewed))::INTEGER,
             v_ledger_streams || COALESCE(array_agg(a.stream_id), '{}'),
             v_ledger_partitions || COALESCE(array_agg(a.partition_number), '{}')
      INTO v_inbox_acquired, v_ledger_streams, v_ledger_partitions
      FROM __SCHEMA__.claim_orphaned_inbox(
        p_instance_id, v_rank, v_count, v_lease_expiry, v_now, p_partition_count, v_stale_cutoff,
        -- 1711: zero acquires nothing (a renewal alone).
        CASE WHEN v_inbox_acquire THEN COALESCE(p_max_rows, p_max_streams) ELSE 0 END, p_allow_steal,
        -- 167: the admission decided once per poll, carrying its size. 170: this is where the band
        -- is withheld; whatever is acquired is re-offered below in full, so a leased idle row can
        -- never be held unoffered.
        v_idle_acquire_rows,
        TRUE,
        v_owners,
        p_derivation_scheme,
        p_minimum_share,  -- 1232 (#3007)
        -- 1711: the renewal's window, a claim window as before, and its bound (1232).
        CASE WHEN v_inbox_renew THEN GREATEST(p_max_streams, COALESCE(p_max_rows, 0), 1) * 8 ELSE 0 END,
        CASE WHEN p_acquire_inbox AND COALESCE(p_minimum_share, 0) > 0 THEN COALESCE(p_max_rows, p_max_streams) END
      ) a;
    END IF;

    -- Claim orphaned perspective events, same predicate shape on
    -- wh_perspective_events.
    -- 158: two index probes; see the outbox guard above.
    -- 1016 (#2919): the same two probes, in _wh_claim_acquisition_open, which keeps their plans between polls.
    -- 1120 (#2958): the guard opens only for an event the acquisition could take, ownership aside: unowned and due, or
    -- under a lease that ran out, the idle band only when this poll admitted it (1121, Q10, as the acquisition). And
    -- not at all when the caller asks for no perspective stream (145, #719): the acquisition takes none then.
    IF COALESCE(p_max_perspective_streams, p_max_streams) > 0
       AND EXISTS (SELECT 1 FROM __SCHEMA__._wh_claimable_candidates(2::SMALLINT, p_instance_id, v_now, v_idle_admitted, v_peer_lapsed, 1)) THEN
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
        v_owners,
        -- 1121 (#2958, Q10): the idle band only when this poll admitted it, as the inbox (167).
        v_idle_admitted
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
    -- 1120 (#2958, D5): not when the caller's drain stores what it fetches (p_drain_stores); its pass stores these.
    IF NOT p_drain_stores AND EXISTS (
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
          AND (p_in_flight_outbox_streams IS NULL
               OR NOT ((CASE WHEN o.stream_id IS NULL OR o.stream_id = __EMPTY_UUID__::uuid
                             THEN o.message_id ELSE o.stream_id END) = ANY(p_in_flight_outbox_streams)))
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
          SELECT c.fresh_lane, v_start AS stream_id, false AS wrapped, true AS is_seed, 0 AS steps, 0 AS passed, false AS waits,
                 NULL::INTEGER AS priority, NULL::UUID AS message_id, NULL::TIMESTAMPTZ AS received_at,
                 NULL::INTEGER AS attempts, NULL::INTEGER AS partition_number, NULL::INTEGER AS status
          FROM (VALUES (true), (false)) AS c(fresh_lane)
          UNION ALL
          -- 1500 (#3218): a stream in flight on the caller's instance is stepped over, not offered, and costs no step of the
          -- batch: the walk still lands on it in one probe, and the probe after it starts past it.
          SELECT h.fresh_lane, n.stream_id, n.wrapped, false,
                 -- 1802 (#3346): nor does a stream that waits for a row this instance does not hold; those are counted apart.
                 h.steps + CASE WHEN w.waits OR (n.stream_id = ANY(p_in_flight_inbox_streams)) IS TRUE THEN 0 ELSE 1 END,
                 h.passed + CASE WHEN w.waits THEN 1 ELSE 0 END, w.waits,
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
               -- 1120 (#2958, D5): unless the caller's drain stores what it fetches (p_drain_stores), when an unstored
               -- event is exactly what the drain must be handed. A row the store holds back for its head or its
               -- predecessor (failure_reason 30 or 32, 551 and 853) is offered too: its drain pass re-tries it, on the
               -- claim's cadence, as the claim's own pass re-tried it before.
               AND (NOT i.is_event OR i.chain_emitted_at IS NOT NULL OR p_drain_stores)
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
               -- 1120 (#2958, D5): unless the caller's drain stores what it fetches (p_drain_stores), when an unstored
               -- event is exactly what the drain must be handed. A row the store holds back for its head or its
               -- predecessor (failure_reason 30 or 32, 551 and 853) is offered too: its drain pass re-tries it, on the
               -- claim's cadence, as the claim's own pass re-tried it before.
               AND (NOT i.is_event OR i.chain_emitted_at IS NOT NULL OR p_drain_stores)
               AND NOT h.wrapped
               AND i.stream_id <= v_start
             ORDER BY i.stream_id, i.received_at, i.message_id
             LIMIT 1)
            LIMIT 1
          ) n
          -- 1802 (#3346): whether the stream's rows in this lane wait: a pending row of the lane's kind stands before the
          -- first of them that this instance does not hold under a live lease (a failed row waiting for its retry, a row
          -- another instance leases, one nobody holds). The drain's fetch returns nothing at or behind such a row (1800, by
          -- the same rule), so the stream, offered, was fetched as nothing on every poll; most urgent band first, it took a
          -- narrowed claim's one place until the retry, and no other stream reached the drain (349 is the same case for an
          -- unstored event). One range of the kind's own index per stream walked, from the stream's first row to this one.
          -- A stream in flight is dropped below whatever the answer, so it is not asked about.
          CROSS JOIN LATERAL (
            SELECT CASE WHEN (n.stream_id = ANY(p_in_flight_inbox_streams)) IS TRUE OR n.stream_id = __EMPTY_UUID__::uuid THEN FALSE
                   ELSE EXISTS (
                     SELECT 1 FROM __SCHEMA__.wh_inbox_state g
                     WHERE g.stream_id = n.stream_id
                       AND g.processed_at IS NULL
                       AND g.is_event = v_is_event
                       AND (g.received_at, g.message_id) < (n.received_at, n.message_id)
                       AND (g.instance_id IS DISTINCT FROM p_instance_id OR g.lease_expiry IS NULL OR g.lease_expiry <= v_now)
                       AND (g.scheduled_for IS NULL OR g.scheduled_for <= v_now
                            OR ((g.status & 32768) <> 0 AND g.scheduled_for < 'infinity'::TIMESTAMPTZ)))
                   END AS waits
          ) w
          -- One step, one stream: each class may take the whole batch, and the interleave apportions.
          WHERE h.steps < v_remaining
            -- 1802 (#3346): a poll passes over this many waiting streams a lane and class, then goes on to the next lane. The
            -- walk starts at a random stream (598), so what one poll did not reach a later one does.
            AND h.passed < c_max_waiting_streams_passed
        ),
        inbox_candidates AS (
          -- A stream met in both classes stands as its retried row: that row is its head (126).
          SELECT DISTINCT ON (l.stream_id)
                 l.stream_id, l.priority, l.message_id, l.received_at, l.attempts,
                 l.partition_number, l.status
          FROM lanes l
          WHERE NOT l.is_seed
            AND NOT l.waits  -- 1802 (#3346): the drain can fetch nothing of it
            -- 1500 (#3218): the streams in flight are dropped here, where the walk's results are selected, never inside
            -- its probe. There the list is no index condition, so a probe that met a stream in flight read every held
            -- row of it in turn to reach the next stream, and a claim read in proportion to the in-flight backlog (1486).
            AND (l.stream_id = ANY(p_in_flight_inbox_streams)) IS NOT TRUE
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
        -- 1500 (#3218): a stream in flight is stepped over, not offered, and costs no step of the batch (see the inbox walk).
        SELECT n.stream_id, n.event_id, n.wrapped, false,
               h.steps + CASE WHEN (n.stream_id = ANY(p_in_flight_perspective_streams)) IS TRUE THEN 0 ELSE 1 END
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
        -- 1500 (#3218): the streams in flight are dropped where the walk's results are selected, never inside its probe.
        AND (l.stream_id = ANY(p_in_flight_perspective_streams)) IS NOT TRUE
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

    -- 1120 (#2958): how many inbox rows this claim ACQUIRED, raised only when it acquired any. The claim loop's "took
    -- unowned work" line read whether the claim returned inbox streams, which counts streams it merely re-offered; this
    -- count is the acquisition's own, from rows the claim already aggregates, so it costs no read or write. A notice, as
    -- the two above, so it reaches the caller in the claim's own response.
    IF v_inbox_acquired > 0 THEN
      RAISE NOTICE 'whizbang.inbox_acquired=%', v_inbox_acquired;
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
COMMENT ON FUNCTION __SCHEMA__.claim_work(UUID, TEXT, TEXT, INTEGER, INTEGER, INTEGER, INTEGER, DOUBLE PRECISION, INTEGER, BOOLEAN, INTEGER, BOOLEAN, INTERVAL, INTEGER, INTERVAL, INTEGER, INTEGER, BIGINT, BIGINT, BOOLEAN, TEXT, BOOLEAN, SMALLINT, BOOLEAN, DOUBLE PRECISION, INTEGER, UUID[], UUID[], UUID[], BOOLEAN) IS
  '1840 (#3426): p_has_transport (default TRUE) is handed to the outbox acquisition: FALSE, from an instance with no transport, leases only rows with no destination and leaves the rest unleased and uncharged. '
  '1500 (#3218): the inbox and perspective re-offer walks test the in-flight lists where their results are selected, not in '
  'their per-step probe, so a stream in flight costs one probe however many rows it holds, and costs no step of the batch. '
  '1486 (#3194): p_in_flight_outbox_streams, p_in_flight_inbox_streams, p_in_flight_perspective_streams (default NULL) skip re-offering leased streams actively draining/dispatching in flight on this instance. '
  '1340 (#2845): p_outbox_head_overfetch (default 3) is handed to the outbox acquisition: it reads that many candidate heads per head it may take and takes each stream by its token, oldest first. '
  '1232 (#3007): p_minimum_share (default 0.25) is handed to the inbox acquisition: fresh and re-taken rows each get at '
  'least that share of its row bound while both have rows; while the claim acquires inbox rows, the renewal of the '
  'caller''s own lapsed inbox leases (462) renews at most what that bound has left after the acquisition. '
  '1120 (#2958, D5): p_drain_stores = TRUE (a caller whose drain stores what it fetches) runs no store pass and re-offers held unstored events; FALSE stores as before. '
  '1120 (#2958): NOTICE whizbang.inbox_acquired=N when the inbox acquisition leased N > 0 rows. '
  '1120 (#2958, C6): in map mode, while the safety sweep runs, the short-circuit and the guards count only the caller''s own '
  'lapsed leases, as the acquisitions then read. '
  '1120 (#2958): the short-circuit and the three acquisition guards open only for work the claim could take now '
  '(_wh_claim_holds_work, then one row of _wh_claimable_candidates): a row the caller holds, or a row an acquisition '
  'could lease ownership aside, due, outside the idle band unless admitted, unowned or under a lease that ran out. '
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
  'p_derivation_scheme, the calling build''s derivation scheme, is stamped on an inbox row''s first claim. 1802 (#3346): the inbox re-offer passes over a stream whose rows in the lane all wait behind a pending row of their kind the caller does not hold under a live lease, which the drain''s fetch (1800) returns nothing of.';

-- ---------------------------------------------------------------------------------------------
-- fetch_outbox_batch_in_stream_order: copied from its last word (1691), with the 1840 delta: p_has_transport.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('fetch_outbox_batch_in_stream_order');

-- <docs>fundamentals/messaging/sequence-integrity#how-the-hold-works</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Fetch_AnUnstampedEventWithNoHold_IsPublishedAtOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Fetch_AnUnstampedEventWithinItsHold_IsHeld_AndPublishedOnceStampedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Fetch_ABoundedHoldThatRanOut_IsPublishedUnstampedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Fetch_ARowBehindAHeldEvent_IsHeldWhateverItsOwnSettingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Fetch_AHoldWithNoStoredEvent_HoldsNothingAsync</tests>
-- <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxPredecessorWireSqlTests.cs:Fetch_AnEventHeldUntilStamped_CarriesItsRecordedPredecessorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxPredecessorWireSqlTests.cs:Fetch_AnEventOfTheNormalFlow_CarriesNoPredecessorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxPredecessorWireSqlTests.cs:Fetch_AReceivedEventHeldUntilStamped_CarriesNoPredecessorAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxOriginVersionSqlTests.cs:Fetch_AnEventWrittenHere_ReturnsItsStreamVersion_StampedOrNotAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#dispatch-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxEmissionOrderTests.cs</tests>
-- <docs>fundamentals/work-coordinator/per-stream-drain</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_AFailureReleasedWhileAClaimLeasedPastTheRun_ReturnsNothingAheadOfTheRetryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_OnceTheRetryIsBackInTheInstancesHands_TheStreamDrainsInOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_AStreamWhoseEarlierRowAnotherInstanceStillLeases_ReturnsNothingOfItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_ARowMerelyScheduledForLater_HoldsBackNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_TheStreamsOfOtherInstancesAndSingletons_AreUnaffectedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_OnAHotStream_TheGateReadsAnIndex_NotTheBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_OnAGenericPlan_JoinsEachRowToItsStreamsGate_NotToEveryGateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_AStreamAskedForTwice_ReturnsItsRowsOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ConcurrentInstances_PublishEveryStreamInEmissionOrder_ThroughPublishFailuresAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_ARowParkedForever_HoldsBackNothingAsync</tests>
-- <docs>fundamentals/work-coordinator/per-stream-drain#an-instance-with-no-transport</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:Fetch_ForAnInstanceWithNoTransport_ARowThatNeedsOneHoldsBackNothing_AndForAnyOtherCallerItStillDoesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:Fetch_ForAnInstanceWithNoTransport_ARowWithNoDestinationItDoesNotHold_StillHoldsBackWhatFollowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:Fetch_ForAnInstanceWithATransport_OnAGenericPlan_NeverRunsTheGateThatReadsARowsDestinationAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.fetch_outbox_batch_in_stream_order(
  p_stream_ids UUID[],
  p_instance_id UUID,
  p_max_per_stream INTEGER DEFAULT 100,
  p_max_bytes BIGINT DEFAULT NULL,
  -- 1840 (#3426): FALSE from an instance with no transport registered. A row that needs a transport is never sent
  -- there and its claim leaves it unleased, so it is no gate: the instance's rows behind it go out past it. TRUE, the
  -- default and every caller before 1840, gates as before.
  p_has_transport BOOLEAN DEFAULT TRUE
) RETURNS TABLE(
  message_id UUID,
  stream_id UUID,
  destination VARCHAR(200),
  message_type VARCHAR(500),
  envelope_type VARCHAR(500),
  event_data TEXT,
  metadata JSONB,
  scope JSONB,
  status INTEGER,
  attempts INTEGER,
  partition_number INTEGER,
  is_event BOOLEAN,
  -- Slice 26.6b: JOINed event-store fields used by the publisher to populate envelope
  -- SourceServiceId + SourceCommitSequence before serializing to transport. NULL for
  -- non-event outbox rows; commit_sequence may be NULL if stamper hasn't caught up.
  commit_sequence BIGINT,
  origin_service_id UUID,
  origin_commit_sequence BIGINT,
  -- Slice 1 of release/v0.648.0-alpha.1: the row's existing error column (real
  -- exception text from the last process_outbox_failures cycle). The pre-publish
  -- DLQ gate uses this as errorText when promoting via move_to_dead_letters so
  -- the DLQ row's fingerprint reflects the real root cause instead of a
  -- meta-message that collapses every failure mode to one fingerprint.
  error TEXT,
  -- 151 (priority step 1 on the wire): the row's number, so the drain publishes what the producer declared.
  priority INTEGER,
  stream_position BIGINT,
  -- 851 (#1627): for an order-critical event (held until stamped) written here, the commit sequence and type of the
  -- stream's previous event that went out carrying its sequence, as the stamper recorded them (850); NULL otherwise.
  predecessor_commit_sequence BIGINT,
  predecessor_event_type TEXT,
  -- 912 (#2800): the version the origin appended the event at in its stream: this store's version for an event written
  -- here, the received event's own origin version for one forwarded from here; NULL for a command, or a forwarded event
  -- received from an origin that sent none.
  origin_stream_version BIGINT
) AS $$
BEGIN
  IF p_stream_ids IS NULL OR array_length(p_stream_ids, 1) IS NULL THEN
    RETURN;
  END IF;

  -- Ordering invariant: sort by (stream_id, commit_sequence NULLS LAST, message_id).
  -- Slice 26.9: live publish order should match the source's commit-completion order so
  -- downstream consumers see events in the same order across live + replay. For unstamped
  -- rows the tail fall-back is message_id (UUIDv7, monotonic-at-generation).
  RETURN QUERY
  -- 1691 (#3001): per real stream asked for, the emission position of its first pending row this instance does not hold
  -- under a live lease: a row another instance leases, a failed row released for its retry, a row nobody has claimed.
  -- The fetch returns only the rows before it. A claim can lease rows past the instance's in-flight run (171), and if
  -- one of those in-flight rows then fails, the failure flush releases it and the rest of the run it read, but not the
  -- rows the claim leased after it read the run (930); without this the next fetch published them ahead of the retry.
  -- A row scheduled for later and never failed is not in its stream's order until it comes due (897), so it holds
  -- nothing back; a deferred retry (the Failed bit) does. Two probes per stream, read only: a range of
  -- idx_outbox_stream_emission in emission order, past this instance's own rows to the first due row that is not, on the
  -- index's own columns (an index-only scan where the pages are all-visible), and the stream's few scheduled rows for a
  -- deferred retry, whose Failed bit needs the heap. One probe reading the status visited the heap for every one of the
  -- instance's own rows it walked.
  WITH prefix_gates AS MATERIALIZED (
    SELECT s.sid AS g_stream_id,
           LEAST(
             -- a row due now that this instance does not hold: read from the index's own columns
             -- 1840 (#3426): in two forms, so the usual one stays on the index's own columns on any plan. Only an
             -- instance with no transport runs the second, which reads each such row's destination from the heap and
             -- passes over the ones that need a transport.
             CASE WHEN COALESCE(p_has_transport, TRUE) THEN
             (SELECT f.emission_position
              FROM __SCHEMA__.wh_outbox f
              WHERE f.stream_id = s.sid
                AND f.processed_at IS NULL
                AND f.published_at IS NULL
                AND f.coalesce_group IS NULL
                AND (f.instance_id IS DISTINCT FROM p_instance_id OR f.lease_expiry IS NULL OR f.lease_expiry <= NOW())
                AND (f.scheduled_for IS NULL OR f.scheduled_for <= NOW())
              ORDER BY f.emission_position
              LIMIT 1)
             ELSE
             (SELECT f.emission_position
              FROM __SCHEMA__.wh_outbox f
              WHERE f.stream_id = s.sid
                AND f.processed_at IS NULL
                AND f.published_at IS NULL
                AND f.coalesce_group IS NULL
                AND (f.instance_id IS DISTINCT FROM p_instance_id OR f.lease_expiry IS NULL OR f.lease_expiry <= NOW())
                AND (f.scheduled_for IS NULL OR f.scheduled_for <= NOW())
                AND (f.destination IS NULL OR f.destination = '')
              ORDER BY f.emission_position
              LIMIT 1)
             END,
             -- a retry deferred into the future (the Failed bit): among the stream's few scheduled rows
             (SELECT min(f.emission_position)
              FROM __SCHEMA__.wh_outbox f
              WHERE f.stream_id = s.sid
                AND f.processed_at IS NULL
                AND f.scheduled_for IS NOT NULL
                AND f.scheduled_for > NOW()
                AND f.published_at IS NULL
                AND f.coalesce_group IS NULL
                AND (f.status & 32768) <> 0
                -- not a row parked for good (an at-most-once occurrence that failed): it never comes due
                AND f.scheduled_for < 'infinity'::TIMESTAMPTZ
                -- 1840 (#3426): nor a retry that needs a transport, on an instance with none
                AND (COALESCE(p_has_transport, TRUE) OR f.destination IS NULL OR f.destination = '')
                AND (f.instance_id IS DISTINCT FROM p_instance_id OR f.lease_expiry IS NULL OR f.lease_expiry <= NOW()))
           ) AS g_first_foreign
    -- Each stream once, however often it is asked for: a second gate row would return its rows twice. By subscript, which
    -- the planner takes for many rows on a generic plan too; it takes an unnest it cannot see into for ten, and then
    -- joined a gate to every row by a loop over all of them.
    FROM (SELECT DISTINCT p_stream_ids[i.n] AS sid FROM generate_subscripts(p_stream_ids, 1) AS i(n)) s
    WHERE s.sid IS NOT NULL
      AND s.sid <> __EMPTY_UUID__::uuid
  ),
  ranked AS (
    SELECT
      o.*,
      es.commit_sequence AS es_commit_sequence,
      es.origin_service_id AS es_origin_service_id,
      es.origin_commit_sequence AS es_origin_commit_sequence,
      -- 912 (#2800): read from the event-store row the fetch already joins by its primary key.
      CASE WHEN es.origin_service_id IS NULL THEN es.version::BIGINT ELSE es.origin_stream_version END AS es_origin_stream_version,
      -- 851 (#1627): an order-critical event's published predecessor. Only an event held until stamped (the hold with no
      -- deadline, 'infinity') and written here carries it: the normal flow puts nothing new on the wire, and a received
      -- event goes out with its origin's position, which this service's sequences do not number.
      CASE WHEN o.sequence_hold_until = 'infinity'::TIMESTAMPTZ AND es.origin_service_id IS NULL
           THEN es.predecessor_commit_sequence END AS es_predecessor_commit_sequence,
      CASE WHEN o.sequence_hold_until = 'infinity'::TIMESTAMPTZ AND es.origin_service_id IS NULL
           AND es.predecessor_commit_sequence IS NOT NULL
           THEN es.predecessor_event_type END AS es_predecessor_event_type,
      -- 559 (#2542): an event held for its commit-order stamp: it has a hold that has not run out, and its stored
      -- event has no commit sequence yet. A row with no stored event is never held, since nothing would stamp it.
      (o.sequence_hold_until IS NOT NULL AND o.sequence_hold_until > NOW()
        AND es.event_id IS NOT NULL AND es.commit_sequence IS NULL) AS sequence_held,
      ROW_NUMBER() OVER (
        PARTITION BY o.stream_id
        ORDER BY o.emission_position
      ) AS rank_in_stream
    FROM __SCHEMA__.wh_outbox o
    LEFT JOIN __SCHEMA__.wh_event_store es
      ON o.is_event AND es.event_id = o.message_id
    -- 1691 (#3001): the stream's prefix gate (none for a singleton, whose stream id is not a gate's).
    LEFT JOIN prefix_gates pg
      ON pg.g_stream_id = o.stream_id
    -- v0.658 slice 7: singleton-stream / Empty-stream rows are looked up by
    -- message_id-as-sentinel rather than stream_id. The coordinator's claim_work
    -- output emits message_id as the sentinel for rows whose stream_id is NULL
    -- (the documented singleton-stream marker) or Guid.Empty (the producer-side
    -- bug from a production forensic investigation: v0.657 slice 3's Empty→WorkId fallback). The
    -- pre-v0.658 filter `stream_id = ANY(p_stream_ids)` couldn't match either
    -- case: NULL=ANY is NULL/false, and Empty doesn't equal the message_id
    -- sentinel. The additive OR branch only fires when stream_id is non-routable,
    -- so real-stream rows still match exclusively via their stream_id.
    WHERE (
        o.stream_id = ANY(p_stream_ids)
        OR ((o.stream_id IS NULL OR o.stream_id = __EMPTY_UUID__::uuid)
            AND o.message_id = ANY(p_stream_ids))
      )
      AND o.instance_id = p_instance_id
      AND o.lease_expiry > NOW()
      AND o.processed_at IS NULL
      AND o.published_at IS NULL  -- skip debug-mode forensic rows
      AND (o.scheduled_for IS NULL OR o.scheduled_for <= NOW())
      -- 1691 (#3001): a stream goes out only as a prefix: its rows before its first pending row this instance does not
      -- hold under a live lease (prefix_gates). A stream with no such row, and a singleton, go out whole.
      AND (pg.g_first_foreign IS NULL OR o.emission_position < pg.g_first_foreign)
  ),
  -- Running byte total in the SAME order the rows are returned, so the cut is a suffix of the
  -- slice and stream-FIFO publish order is preserved. Measured on the payload columns because
  -- those are what cross the wire and land on the heap; the fixed-width columns are noise by
  -- comparison.
  budgeted AS (
    SELECT
      r.*,
      -- 559 (#2542): true from a stream's first held row on. That row and every row after it stay where they are,
      -- whatever their own setting, so a receiver never sees the stream out of order.
      bool_or(r.sequence_held)
        OVER (PARTITION BY r.stream_id
              ORDER BY r.emission_position
              ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS behind_hold,
      SUM(COALESCE(octet_length(r.event_data::TEXT), 0)
          + COALESCE(octet_length(r.metadata::TEXT), 0))
        OVER (PARTITION BY r.stream_id
              ORDER BY r.emission_position
              ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS running_bytes
    FROM ranked r
    WHERE r.rank_in_stream <= p_max_per_stream
  )
  SELECT
    b.message_id,
    b.stream_id,
    b.destination::VARCHAR(200),
    b.message_type::VARCHAR(500),
    b.envelope_type::VARCHAR(500),
    b.event_data::TEXT,
    b.metadata,
    b.scope,
    b.status,
    b.attempts,
    b.partition_number,
    b.is_event,
    b.es_commit_sequence,
    b.es_origin_service_id,
    b.es_origin_commit_sequence,
    b.error,
    b.priority,
    b.emission_position,
    b.es_predecessor_commit_sequence,
    b.es_predecessor_event_type,
    b.es_origin_stream_version
  FROM budgeted b
  WHERE NOT b.behind_hold
    AND (p_max_bytes IS NULL
     OR b.rank_in_stream = 1              -- never starve a stream on an oversized head message
     OR b.running_bytes <= p_max_bytes)
  ORDER BY b.stream_id, b.emission_position;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.fetch_outbox_batch_in_stream_order(UUID[], UUID, INTEGER, BIGINT, BOOLEAN) IS
  '1840 (#3426): p_has_transport = FALSE (an instance with no transport) does not gate a stream on a row that needs a transport: the instance''s rows behind it go out past it. '
  '579 (#2551): fetch_outbox_batch in emission order: a stream''s leased rows ranked and returned by emission position, '
  'never by id, with each row''s stream_position, the order the drain publishes the stream in. fetch_outbox_batch keeps '
  'its result for a caller built before it. 851 (#1627): an order-critical (until-stamped) event written here also returns its published predecessor''s commit sequence and type, as the stamper recorded them.'
  ' 912 (#2800): every event also returns the version its origin appended it at (origin_stream_version), stamped or not. 1691 (#3001): a stream goes out only as a prefix, up to its first pending row this instance does not hold under a live lease (a deferred retry, another instance''s lease, an unclaimed row), so a failure released while a claim had leased past the run cannot put later rows ahead of the retry.';

-- ---------------------------------------------------------------------------------------------
-- wh_continue_outbox_streams_in_emission_order: copied from its last word (1692), with the 1840 delta: p_has_transport.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_continue_outbox_streams_in_emission_order');

-- <docs>fundamentals/work-coordinator/per-stream-drain</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ContinueOutboxStreams_WhileAnotherSessionHoldsTheStreamLedger_NeverWaitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ConcurrentClaimsDrainsContinuationsCompletionsAndFailureReleases_NeverDeadlockAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunSqlTests.cs:ContinueOutboxStreams_LeasesTheNextRunAndReturnsOnlyRowsAfterTheCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunSqlTests.cs:ContinueOutboxStreams_AStreamThisInstanceDoesNotOwn_IsNotContinuedAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:Continuation_ContinuesOnlyAStreamOnAPartitionThisInstanceOwnsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ClaimPathsDecideThroughTheOwnershipTableGuardTests.cs:EveryClaimFunction_DecidesThroughWhIOwn_AndRanksOnlyInTheLegacyBranchAsync</tests>
-- <docs>fundamentals/messaging/sequence-integrity#how-the-hold-works</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Continue_StopsAStreamAtItsHeldEvent_AsTheFetchDoesAsync</tests>
-- <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxPredecessorWireSqlTests.cs:Continue_ReturnsTheRecordedPredecessor_AsTheFetchDoesAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxOriginVersionSqlTests.cs:Continue_AnEventWrittenHere_ReturnsItsStreamVersion_StampedOrNotAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#dispatch-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxEmissionOrderTests.cs</tests>
-- <docs>fundamentals/event-store/version-ordering#scheduled-messages</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduledRowStreamOrderSqlTests.cs:ContinueOutboxStreams_WalksPastARowNotYetDue_InEmissionOrderAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperScheduledRowStreamOrderTests.cs:ContinueOutboxStreamsAsync_WalksPastARowNotYetDueAsync</tests>
-- <docs>fundamentals/work-coordinator/failure-and-recovery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.OnePass.cs:ContinueOutboxStreamsInEmissionOrder_TakesItsRunsInOneCanonicalSequence_InStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.OnePass.cs:ContinueOutboxStreams_AFirstRowAnotherTransactionHolds_LeavesNoneOfItsStreamsRowsLockedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Continue_ARowParkedForever_HoldsBackNothingAsync</tests>
-- <docs>fundamentals/work-coordinator/per-stream-drain#an-instance-with-no-transport</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimSqlTests.cs:Continue_ForAnInstanceWithNoTransport_SkipsTheRowsThatNeedOne_UnleasedAndUncharged_AndForAnyOtherCallerLeasesThemAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_continue_outbox_streams_in_emission_order(
  p_instance_id UUID,
  p_stream_ids UUID[],
  -- The last message the drain PUBLISHED on each stream, position for position with p_stream_ids.
  -- Rows this instance holds at or before it are published and waiting for their completion to
  -- land; they are neither leased again nor returned.
  p_after_positions BIGINT[],
  p_run_length INTEGER DEFAULT 100,
  p_max_bytes BIGINT DEFAULT NULL,
  -- 1840 (#3426): FALSE from an instance with no transport registered. A row that needs a transport is skipped by the
  -- walk, as the claim skips it: it is neither leased nor charged here, and the run goes on behind it. TRUE, the
  -- default and every caller before 1840, continues as before.
  p_has_transport BOOLEAN DEFAULT TRUE
) RETURNS TABLE(
  message_id UUID,
  stream_id UUID,
  destination VARCHAR(200),
  message_type VARCHAR(500),
  envelope_type VARCHAR(500),
  event_data TEXT,
  metadata JSONB,
  scope JSONB,
  status INTEGER,
  attempts INTEGER,
  partition_number INTEGER,
  is_event BOOLEAN,
  commit_sequence BIGINT,
  origin_service_id UUID,
  origin_commit_sequence BIGINT,
  error TEXT,
  priority INTEGER,
  stream_position BIGINT,
  -- 851 (#1627): for an order-critical event (held until stamped) written here, the commit sequence and type of the
  -- stream's previous event that went out carrying its sequence, as the stamper recorded them (850); NULL otherwise.
  predecessor_commit_sequence BIGINT,
  predecessor_event_type TEXT,
  -- 912 (#2800): the version the origin appended the event at in its stream: this store's version for an event written
  -- here, the received event's own origin version for one forwarded from here; NULL for a command, or a forwarded event
  -- received from an origin that sent none.
  origin_stream_version BIGINT
) AS $$
#variable_conflict use_column
DECLARE
  v_now TIMESTAMPTZ := NOW();
  v_run INTEGER := GREATEST(COALESCE(p_run_length, 1), 1);
  v_run_ids UUID[];
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
BEGIN
  IF p_stream_ids IS NULL OR array_length(p_stream_ids, 1) IS NULL THEN
    RETURN;
  END IF;

  -- Lease each stream's next run. Only a stream whose lease this instance holds is continued: the
  -- claim took that lease with the stream's earlier rows, and continuing under it is what lets the
  -- drain move on without waiting for the next claim cycle while keeping the stream on one instance.
  -- The rows join the stream's lease rather than starting a new one.
  WITH asked AS (
    SELECT a.a_stream_id, a.a_after_position
    FROM unnest(p_stream_ids, p_after_positions) AS a(a_stream_id, a_after_position)
    WHERE a.a_stream_id IS NOT NULL
      AND a.a_stream_id <> __EMPTY_UUID__::uuid
  ),
  owned AS (
    SELECT DISTINCT ON (ak.a_stream_id) ak.a_stream_id AS o_stream_id, ak.a_after_position AS o_after_position,
           ast.lease_expiry AS o_lease_expiry
    FROM asked ak
    JOIN __SCHEMA__.wh_active_streams ast
      ON ast.stream_id = ak.a_stream_id
     -- 566 (#2555): in map mode a stream is continued only while this instance owns its partition (wh_i_own), so a
     -- moved partition's next run is not leased by its old owner; the stored owner is the legacy mode's test.
     AND CASE WHEN v_map THEN __SCHEMA__.wh_i_own(ast.partition_number, p_instance_id) IS NOT NULL ELSE ast.assigned_instance_id = p_instance_id END
     AND ast.lease_expiry > v_now
    ORDER BY ak.a_stream_id
  ),
  run_walk AS (
    SELECT ow.o_stream_id, ow.o_lease_expiry, w.w_message_id, w.w_created_at, w.w_mine, w.w_takeable, w.w_pos
    FROM owned ow
    CROSS JOIN LATERAL (
      -- The stream's pending rows in its own order, skipping the ones already published and waiting
      -- for their completion (held here, at or before the cursor). Rows this instance holds after
      -- the cursor are unpublished work of the run already and count toward it. Same range scan as
      -- the claim's run walk: idx_outbox_stream_run, Index Cond stream_id = $, LIMIT the run.
      SELECT o.message_id AS w_message_id,
             -- 1340 (#2845): the arrival key, for the one lock order.
             o.created_at AS w_created_at,
             COALESCE(o.instance_id = p_instance_id AND o.lease_expiry > v_now, FALSE) AS w_mine,
             -- COALESCEd because bool_and below skips a NULL, which would read as "not blocking".
             COALESCE((o.instance_id IS NULL OR o.lease_expiry < v_now)
               AND (o.scheduled_for IS NULL OR o.scheduled_for <= v_now), FALSE) AS w_takeable,
             ROW_NUMBER() OVER (ORDER BY o.emission_position) AS w_pos
      FROM __SCHEMA__.wh_outbox o
      WHERE o.stream_id = ow.o_stream_id
        AND o.processed_at IS NULL
        AND o.published_at IS NULL
        AND o.coalesce_group IS NULL
        AND NOT COALESCE(o.instance_id = p_instance_id
                         AND o.lease_expiry > v_now
                         AND o.emission_position <= ow.o_after_position, FALSE)
        -- 897 (#2786): as in the claim's walk, a row scheduled for later and never failed is skipped; a deferred retry
        -- stays and ends the run.
        -- 1692: a row parked for good (Failed, scheduled for 'infinity') is skipped too: it never comes due.
        AND (o.scheduled_for IS NULL OR o.scheduled_for <= v_now
             OR ((o.status & 32768) <> 0 AND o.scheduled_for < 'infinity'::TIMESTAMPTZ))
        -- 1840 (#3426): on an instance with no transport a row that needs one is skipped too, as in the claim's walk.
        AND (COALESCE(p_has_transport, TRUE) OR o.destination IS NULL OR o.destination = '')
      ORDER BY o.emission_position
      LIMIT v_run
    ) w
  ),
  -- A prefix, as in the claim: it ends at the first row neither held here nor takeable.
  run_open AS (
    SELECT rw.*, bool_and(rw.w_mine OR rw.w_takeable) OVER (PARTITION BY rw.o_stream_id ORDER BY rw.w_pos) AS w_open
    FROM run_walk rw
  ),
  -- 1340 (#2845): what this call may lease on each stream, as in the claim: the first row in the one order (the GATE)
  -- and the rest behind it, of the rows not already held here.
  cont_gate AS MATERIALIZED (
    SELECT DISTINCT ON (ro.o_stream_id)
           ro.o_stream_id AS gate_stream_id, ro.w_message_id AS gate_message_id, ro.w_created_at AS gate_created_at
    FROM run_open ro
    WHERE ro.w_open AND NOT ro.w_mine
    ORDER BY ro.o_stream_id, ro.w_created_at, ro.w_message_id
  ),
  cont_rest AS (
    SELECT g.gate_stream_id AS rest_stream_id, array_agg(ro.w_message_id) AS rest_ids
    FROM cont_gate g
    JOIN run_open ro ON ro.o_stream_id = g.gate_stream_id
    WHERE ro.w_open AND NOT ro.w_mine
      AND (ro.w_created_at, ro.w_message_id) > (g.gate_created_at, g.gate_message_id)
    GROUP BY g.gate_stream_id
  ),
  -- 1340 (#2845): one lock sequence, as in claim_orphaned_outbox's lock_seq: the streams driven in the one order
  -- (stream_id, created_at, message_id), each stream's gate locked, and its rest locked, sorted the same way, only when
  -- the gate is obtained. So the continuation's locks run in the one order, and a stream whose gate another session holds
  -- is skipped whole, none of its rows left locked here. SKIP LOCKED is not a promise never to wait (PostgreSQL 17 can
  -- wait on a row whose updater committed mid-lock); in the one order any such wait is on a row that sorts after every
  -- row this statement holds, so it closes no cycle.
  --
  -- 172: as in the claim, each lock re-asserts that the row is still takeable, so a row another session leased since the
  -- snapshot is neither held nor leased here; it ends the run as a gap does. 1340: coalesce_group too, which the UPDATE
  -- below re-asserts.
  cont_seq AS MATERIALIZED (
    SELECT d.gate_stream_id AS seq_stream_id, gl.gate_locked AS seq_gate, rl.rest_locked AS seq_rest
    FROM (
      SELECT g.gate_stream_id, g.gate_message_id, g.gate_created_at, cr.rest_ids
      FROM cont_gate g
      LEFT JOIN cont_rest cr ON cr.rest_stream_id = g.gate_stream_id
      ORDER BY g.gate_stream_id, g.gate_created_at, g.gate_message_id
    ) d
    CROSS JOIN LATERAL (
      SELECT o.message_id AS gate_locked
      FROM __SCHEMA__.wh_outbox o
      WHERE o.message_id = d.gate_message_id
        AND (o.instance_id IS NULL OR o.lease_expiry < v_now)
        AND (o.scheduled_for IS NULL OR o.scheduled_for <= v_now)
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
          AND (o.instance_id IS NULL OR o.lease_expiry < v_now)
          AND (o.scheduled_for IS NULL OR o.scheduled_for <= v_now)
          AND o.processed_at IS NULL
          AND o.coalesce_group IS NULL
        ORDER BY o.stream_id, o.created_at, o.message_id
        FOR UPDATE OF o SKIP LOCKED
      ) l
    ) rl
  ),
  run_locked AS MATERIALIZED (
    SELECT cs.seq_gate AS locked_message_id FROM cont_seq cs
    UNION ALL
    SELECT unnest(cs.seq_rest) FROM cont_seq cs
  ),
  run_first_gap AS (
    SELECT ro.o_stream_id AS gap_stream_id, MIN(ro.w_pos) AS gap_pos
    FROM run_open ro
    WHERE ro.w_open
      AND NOT ro.w_mine
      AND NOT EXISTS (SELECT 1 FROM run_locked rl WHERE rl.locked_message_id = ro.w_message_id)
    GROUP BY ro.o_stream_id
  ),
  run_rows AS (
    SELECT ro.w_message_id, ro.w_mine, ro.o_lease_expiry
    FROM run_open ro
    LEFT JOIN run_first_gap g ON g.gap_stream_id = ro.o_stream_id
    WHERE ro.w_open
      AND (g.gap_pos IS NULL OR ro.w_pos < g.gap_pos)
  ),
  leased AS (
    UPDATE __SCHEMA__.wh_outbox o
    SET instance_id = p_instance_id,
        lease_expiry = r.o_lease_expiry,
        -- Single-source attempt counting, as in claim_orphaned_outbox: a lease charges one.
        attempts = o.attempts + 1
    FROM run_rows r
    WHERE o.message_id = r.w_message_id
      AND NOT r.w_mine
      AND (o.instance_id IS NULL OR o.lease_expiry < v_now)
      AND (o.scheduled_for IS NULL OR o.scheduled_for <= v_now)
      AND o.processed_at IS NULL
      AND o.coalesce_group IS NULL
    RETURNING o.message_id AS leased_message_id
  ),
  -- 172: the ledger renewal skips a locked row. Its outbox locks already skip what another session
  -- holds; this is its only other write, and it used to wait. It only moves last_activity_at, and the
  -- session holding a ledger row is the claim refreshing it or the lease renewal extending it, both
  -- of which keep the stream's lease current themselves, so a locked row is skipped. Waiting here,
  -- holding the run rows it had just locked, against the claim's refresh of the same instance's
  -- ledger rows in another order, was the deadlock of #936. 1340 (#2845): 172 said a statement that
  -- waits for nothing cannot be part of a cycle, but SKIP LOCKED can still wait in a narrow race, so
  -- what keeps the continuation out of a cycle is order: its outbox rows in one ordered sequence, then
  -- its ledger rows in stream_id order, the tables in the work-table order.
  renew_locked AS (
    SELECT ast.stream_id AS locked_stream_id
    FROM owned ow
    JOIN __SCHEMA__.wh_active_streams ast ON ast.stream_id = ow.o_stream_id
    WHERE (v_map OR ast.assigned_instance_id = p_instance_id)
    ORDER BY ast.stream_id
    FOR UPDATE OF ast SKIP LOCKED
  ),
  renewed AS (
    -- The stream's activity follows its work, as the claim's refresh does. Nothing reads this CTE;
    -- a data-modifying CTE runs exactly once whether or not the statement reads it.
    UPDATE __SCHEMA__.wh_active_streams ast
    SET last_activity_at = v_now
    FROM renew_locked rl
    WHERE ast.stream_id = rl.locked_stream_id
    RETURNING ast.stream_id
  )
  SELECT array_agg(x.run_id)
  INTO v_run_ids
  FROM (
    SELECT r.w_message_id AS run_id FROM run_rows r WHERE r.w_mine
    UNION
    SELECT l.leased_message_id FROM leased l
  ) x;

  IF v_run_ids IS NULL THEN
    RETURN;
  END IF;

  -- The run's rows, as fetch_outbox_batch (151) returns them: the same columns, the same event
  -- store join, the same order, and the same byte budget that trims a slice's tail and never its
  -- head. Addressed by primary key, so this reads exactly the run.
  RETURN QUERY
  WITH ranked AS (
    SELECT
      o.*,
      es.commit_sequence AS es_commit_sequence,
      es.origin_service_id AS es_origin_service_id,
      es.origin_commit_sequence AS es_origin_commit_sequence,
      -- 912 (#2800): read from the event-store row the fetch already joins by its primary key.
      CASE WHEN es.origin_service_id IS NULL THEN es.version::BIGINT ELSE es.origin_stream_version END AS es_origin_stream_version,
      -- 851 (#1627): an order-critical event's published predecessor. Only an event held until stamped (the hold with no
      -- deadline, 'infinity') and written here carries it: the normal flow puts nothing new on the wire, and a received
      -- event goes out with its origin's position, which this service's sequences do not number.
      CASE WHEN o.sequence_hold_until = 'infinity'::TIMESTAMPTZ AND es.origin_service_id IS NULL
           THEN es.predecessor_commit_sequence END AS es_predecessor_commit_sequence,
      CASE WHEN o.sequence_hold_until = 'infinity'::TIMESTAMPTZ AND es.origin_service_id IS NULL
           AND es.predecessor_commit_sequence IS NOT NULL
           THEN es.predecessor_event_type END AS es_predecessor_event_type,
      -- 559 (#2542): an event held for its commit-order stamp: it has a hold that has not run out, and its stored
      -- event has no commit sequence yet. A row with no stored event is never held, since nothing would stamp it.
      (o.sequence_hold_until IS NOT NULL AND o.sequence_hold_until > v_now
        AND es.event_id IS NOT NULL AND es.commit_sequence IS NULL) AS sequence_held,
      ROW_NUMBER() OVER (
        PARTITION BY o.stream_id
        ORDER BY o.emission_position
      ) AS rank_in_stream
    FROM __SCHEMA__.wh_outbox o
    LEFT JOIN __SCHEMA__.wh_event_store es
      ON o.is_event AND es.event_id = o.message_id
    WHERE o.message_id = ANY(v_run_ids)
      AND o.instance_id = p_instance_id
      AND o.lease_expiry > v_now
      AND o.processed_at IS NULL
      AND o.published_at IS NULL
  ),
  budgeted AS (
    SELECT
      r.*,
      -- 559 (#2542): true from a stream's first held row on. That row and every row after it stay where they are,
      -- whatever their own setting, so a receiver never sees the stream out of order.
      bool_or(r.sequence_held)
        OVER (PARTITION BY r.stream_id
              ORDER BY r.emission_position
              ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS behind_hold,
      SUM(COALESCE(octet_length(r.event_data::TEXT), 0)
          + COALESCE(octet_length(r.metadata::TEXT), 0))
        OVER (PARTITION BY r.stream_id
              ORDER BY r.emission_position
              ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS running_bytes
    FROM ranked r
  )
  SELECT
    b.message_id,
    b.stream_id,
    b.destination::VARCHAR(200),
    b.message_type::VARCHAR(500),
    b.envelope_type::VARCHAR(500),
    b.event_data::TEXT,
    b.metadata,
    b.scope,
    b.status,
    b.attempts,
    b.partition_number,
    b.is_event,
    b.es_commit_sequence,
    b.es_origin_service_id,
    b.es_origin_commit_sequence,
    b.error,
    b.priority,
    b.emission_position,
    b.es_predecessor_commit_sequence,
    b.es_predecessor_event_type,
    b.es_origin_stream_version
  FROM budgeted b
  WHERE NOT b.behind_hold
    AND (p_max_bytes IS NULL
     OR b.rank_in_stream = 1
     OR b.running_bytes <= p_max_bytes)
  ORDER BY b.stream_id, b.emission_position;
END;
$$ LANGUAGE plpgsql SET plan_cache_mode = force_custom_plan;

COMMENT ON FUNCTION __SCHEMA__.wh_continue_outbox_streams_in_emission_order(UUID, UUID[], BIGINT[], INTEGER, BIGINT, BOOLEAN) IS
  '1840 (#3426): p_has_transport = FALSE (an instance with no transport) skips a row that needs a transport: it is not leased or charged, and the run goes on behind it. '
  '579 (#2551): wh_continue_outbox_streams in emission order: each stream''s next run after the last position the drain '
  'published (p_after_positions), walked and returned by emission position, never by id, with each row''s stream_position. '
  'wh_continue_outbox_streams keeps its id cursor for a caller built before it. 851 (#1627): an order-critical (until-stamped) event written here also returns its published predecessor''s commit sequence and type, as the stamper recorded them. '
  '897 (#2786): a row scheduled for later and never failed is skipped by the walk, as the claim skips it.'
  ' 912 (#2800): every event also returns the version its origin appended it at (origin_stream_version), stamped or not.'
  ' 1340 (#2845): the run rows are locked in one sequence driven in (stream_id, created_at, message_id) order, each stream''s first row before the rest, and a stream whose first row another session holds leaves no row locked. 1692: a row parked for good (Failed, scheduled for ''infinity'') holds back nothing.';
