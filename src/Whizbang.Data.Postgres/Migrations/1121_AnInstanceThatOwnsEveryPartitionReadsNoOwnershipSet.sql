-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1121_AnInstanceThatOwnsEveryPartitionReadsNoOwnershipSet.sql
-- Date: 2026-12-08
-- Description: An instance that owns every partition does not read the ownership table to learn which ones, and in map
--              mode, while the safety sweep runs, a claim leaves another holder's lapsed lease to the sweep (#2958).
--
--              In map mode each acquisition reads the partitions its claimer owns through wh_partitions_i_own (566) into
--              a materialized set and tests every window row against it by hash. On a service with one instance that set
--              is all 10,000 partitions, read once per acquisition, up to three times a claim (measured 4.5 to 7.4 ms a
--              read on a development fleet, where 15 of 17 services run one instance), to learn that every row is the
--              claimer's.
--
--                idx_partition_ownership_not_active  the partitions not active (handing over, 571), a partial index that
--                                       is empty but for a handover; written only by a publish and a flip, off the hot path.
--                _wh_i_own_every_partition  whether the claimer owns every partition: it owns an active one, no active one
--                                       is anyone else's (two range probes of idx_partition_ownership_active_owner, below and
--                                       above its id), and none is handing over. A publish writes all 10,000 partitions in
--                                       one statement (565, 610) and nothing deletes one, so these four probes are the same
--                                       answer as "wh_partitions_i_own returns every partition", read from the same table
--                                       without reading it whole. Plans kept; writes nothing.
--                claim_orphaned_outbox (897), claim_orphaned_inbox (740), claim_orphaned_perspective_events (923)
--                                       copied from their last words, with one delta each: in map mode, when the claimer
--                                       owns every partition, the ownership set is not read and every membership test is
--                                       TRUE. With claim_work's plan_cache_mode = force_custom_plan the flag is a constant
--                                       at plan time, so the set and its tests are planned away. A partition handing over
--                                       makes the flag FALSE, and the claim reads the set as before.
--
--              And (C6) in map mode, while the safety sweep runs (wh_lapsed_lease_sweep_is_fresh, 1140), each acquisition's
--              expired-lease window reads only the claimer's own lapsed leases: the outbox's expired lane, the inbox's two
--              expired lanes and the perspective window's expired branch. Only a partition's owner may take its rows, so
--              another holder's lapsed lease there is a release that failed or has not run yet, and the sweep releases it
--              within two of its graces (attempts kept, the inbox stamped LeaseExpired, the owner rung). The claimer's own
--              lapsed leases are still taken, charged and stamped as before (the sweep leaves a holder's lapsed lease on a
--              partition it owns). Without a fresh sweep mark (an older maintainer, or none) and in the legacy mode every
--              holder's lapsed lease is read per poll, as before. The flag is a constant at plan time, so the narrowed outbox
--              lane reads the holder's own leases (idx_outbox_outstanding_by_instance).
--
--              And (Q10, the owner's ruling of 2026-12-08) the perspective acquisition takes the idle band only when the
--              claim admits it (p_idle_admitted, a new last parameter defaulting to TRUE, the behavior before): it leased
--              withheld idle events, which the re-offer then skipped, as 170 forbids for the inbox.
--
--              And (D5) the inbox acquisition does not charge a row the store holds back for its stream's head or its
--              predecessor (failure_reason 30 or 32 while unstored, 551 and 853): acquired again after a release or a
--              lapse, it keeps its attempts and its marker, which is not overwritten with LeaseExpired. It has not run; its
--              wait is the store's to end. In the UPDATE the claim already makes.
--
--              And (C7, option A, the owner's rulings of 2026-12-08) the inbox acquisition's window reads only the claimer's
--              own intake and the rows of no recorded owner, never another owner's: in map mode a peer's older backlog in its
--              own partitions filled the window and hid the claimer's due row, which no other instance may take
--              (MapModeStarvationSqlTests). 1141 records each new row's intake owner (the owner of its partition when it was
--              stored, rewritten by a flip, re-stamped by the maintainer after one). The three arrival lanes (standard,
--              background and idle events) each read two ranges, intake_owner = the claimer (map mode only) and
--              intake_owner IS NULL, each bounded by the window, through the owner-led replacements of their arrival indexes
--              (built after the migrations); the interactive and command lanes already read their whole class every call (a
--              priority range, the pending commands) and take the intake owner as a filter. NULL is legacy mode, an older
--              writer, a row without a partition, a renumbered row: read by every claimer, as before. Ownership is still
--              decided through wh_i_own on what the window reads (a row whose recorded owner is stale is the maintainer's to
--              re-stamp).
--
--              The outbox and perspective acquisitions read the same way (the owner extended C7 to all three queues; 1143
--              records their intake owner). The outbox's unowned window reads two ranges by arrival, the claimer's own intake
--              and the rows of no recorded owner, through idx_outbox_intake_arrival (built after the migrations, replacing
--              idx_outbox_pending_arrival); its expired lane is unchanged. The perspective window, which read unowned and
--              lapsed events through one urgency index in (priority, event id) order, reads three lanes: the claimer's own
--              intake and the events of no recorded owner, each in urgency order through idx_perspective_event_intake_urgency
--              (built after the migrations, replacing idx_perspective_event_urgency_versioned), and the lapsed leases by
--              expiry (idx_perspective_lease_expiry; the claimer's own by its holder index while the sweep runs, C6). Every
--              lane is a bounded read of its own, so none is an inner scan repeated per row of another read
--              (ClaimIntakeIndexSqlTests). Each lane keeps the window's bound, so the window is at most two (outbox, three
--              lanes in all) or three (perspective) bounds wide, as the inbox's lanes are.
--
--              Cost: four index probes of a 10,000-row table per acquisition instead of reading all of it, and two key reads
--              of wh_settings for the sweep's mark; no write added. A peer that joins is seen on the next claim (the flag is
--              read on every call).
--
-- Reversal: reversible (the down file restores 897's, 740's and 923's acquisitions verbatim, then drops the helper and
--           the index)
-- Dependencies: 565 (wh_partition_ownership), 566 (idx_partition_ownership_active_owner, wh_partitions_i_own), 571
--               (handing_over), 610 (the publish), 740, 897, 923 (the acquisitions' last words), 1141 (wh_inbox_state.intake_owner, read
--               at run time), 1143 (wh_outbox.intake_owner and wh_perspective_events.intake_owner, read at run time), 1140
--               (wh_lapsed_lease_sweep_is_fresh, read at run time: a later number, resolved when the claim runs)
-- Objects: idx_partition_ownership_not_active, _wh_i_own_every_partition, claim_orphaned_outbox, claim_orphaned_inbox,
--          claim_orphaned_perspective_events

CREATE INDEX IF NOT EXISTS idx_partition_ownership_not_active
  ON __SCHEMA__.wh_partition_ownership (partition_number)
  WHERE state <> 'active';

COMMENT ON INDEX __SCHEMA__.idx_partition_ownership_not_active IS
  '1121 (#2958): the partitions not active (handing over, 571); empty but for a handover. _wh_i_own_every_partition asks '
  'whether there is one. Written only by a publish and a flip.';

-- ── _wh_i_own_every_partition: whether the claimer owns every partition, none of them handing over ──
SELECT __SCHEMA__.drop_all_overloads('_wh_i_own_every_partition');

-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SoleOwnerClaimSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ClaimPathsDecideThroughTheOwnershipTableGuardTests.SoleOwner.cs:TheSoleOwnerFact_IsReadFromTheOwnershipTableAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_i_own_every_partition(
  p_instance_id UUID
) RETURNS BOOLEAN AS $$
BEGIN
  -- wh_i_own's rule over the same table, for every partition at once. A publish writes all 10,000 rows in one statement
  -- and nothing deletes one, so "an active one is mine, no active one is another's, none is handing over" is "every
  -- partition is mine and active". The two probes for another owner are ranges of idx_partition_ownership_active_owner on
  -- either side of the claimer's id, each stopping at its first entry.
  RETURN EXISTS (SELECT 1 FROM __SCHEMA__.wh_partition_ownership o
                 WHERE o.owner_instance_id = p_instance_id AND o.state = 'active' LIMIT 1)
     AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_partition_ownership o
                     WHERE o.owner_instance_id < p_instance_id AND o.state = 'active' LIMIT 1)
     AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_partition_ownership o
                     WHERE o.owner_instance_id > p_instance_id AND o.state = 'active' LIMIT 1)
     AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_partition_ownership o WHERE o.state <> 'active' LIMIT 1);
END;
$$ LANGUAGE plpgsql STABLE SET plan_cache_mode = auto;

COMMENT ON FUNCTION __SCHEMA__._wh_i_own_every_partition(UUID) IS
  '1121 (#2958): whether p_instance_id owns every partition by the ownership table and none is handing over: an active '
  'partition is its, none active is another''s, none is not active. Four index probes; plans kept. A claim that is TRUE '
  'reads no ownership set (wh_partitions_i_own): every partition is wh_i_own''s answer for it.';

-- ---------------------------------------------------------------------------------------------
-- claim_orphaned_outbox: copied from its last word (897), with the 1121 delta: a claimer that owns every partition
-- reads no ownership set (_wh_i_own_every_partition).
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
  p_partition_owners SMALLINT[] DEFAULT NULL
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
  -- 194: ownership is a property of the STREAM, so it is decided once per call against the two small
  -- sets below and tested by hash membership (145's shape for the inbox). "Live" keeps 025's meaning:
  -- a heartbeat within p_stale_cutoff OR a registered LISTEN connection in pg_stat_activity.
  others_live AS MATERIALIZED (
    SELECT DISTINCT ast.stream_id
    FROM __SCHEMA__.wh_active_streams ast
    JOIN __SCHEMA__.wh_service_instances si ON si.instance_id = ast.assigned_instance_id
    WHERE ast.assigned_instance_id <> p_instance_id
      AND ast.lease_expiry > p_now
      -- 566 (#2555): a stored owner holds nothing in map mode.
      AND NOT v_map
      -- 317 (#2027): the one liveness rule. p_stale_cutoff is kept in the signature and no longer read.
      AND __SCHEMA__.wh_instance_liveness(si, si.instance_id IN (SELECT h.instance_id FROM __SCHEMA__.wh_direct_alive_lock_holders() h))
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
    SELECT s.s_message_id AS e_message_id, s.s_created_at AS e_created_at
    FROM scanned s
    WHERE (
        EXISTS (SELECT 1 FROM mine_owned m WHERE m.stream_id = s.s_stream_id)
        OR (
          (s.s_partition_number IS NULL
           OR CASE WHEN v_map THEN (v_all_mine OR (s.s_partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(s.s_partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END)
          AND NOT EXISTS (SELECT 1 FROM others_live ol WHERE ol.stream_id = s.s_stream_id)
        )
      )
  ),
  candidates AS (
    -- The HEADS: the oldest claimable rows of the window, which choose the streams that move this
    -- call. Locked here, re-asserting the takeability the window read under the statement's
    -- snapshot (172's rule 4), so a row another session took since then is skipped, not held. Driven
    -- from the window and ordered by its column, so the plan sorts the window and probes the primary
    -- key per row; ordered by the table's column, a planner walks the arrival index instead and the
    -- window bounds nothing.
    SELECT o.message_id AS cand_message_id, o.stream_id AS cand_stream_id, o.created_at AS cand_created_at
    FROM eligible e
    JOIN __SCHEMA__.wh_outbox o ON o.message_id = e.e_message_id
    WHERE (o.instance_id IS NULL OR o.lease_expiry < p_now)
      AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now)
      AND o.processed_at IS NULL
      AND o.coalesce_group IS NULL
      -- The stream-ordering rule from 148: an earlier row deferred into the future blocks the later
      -- ones. Evaluated here rather than over the whole window, so it runs only for the rows the walk
      -- reaches before it has its heads.
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_outbox earlier
        WHERE earlier.stream_id = o.stream_id
          AND earlier.created_at < o.created_at
          AND earlier.scheduled_for IS NOT NULL
          AND earlier.scheduled_for > p_now
          AND earlier.processed_at IS NULL
          -- 897 (#2786): only a deferred RETRY blocks (the Failed bit process_outbox_failures sets). A row merely
          -- scheduled for later (a timer days ahead) is not part of its stream's order until it comes due, so it holds
          -- back nothing emitted after it. Read on the tuple this probe already fetches for scheduled_for.
          AND (earlier.status & 32768) <> 0
          -- #668 H3: a coalesce-pending row parks with scheduled_for = created + MaxDelay,
          -- which made it an 'earlier scheduled row' that blocked EVERY later row on the
          -- same stream from claiming for the whole window: re-armed by each new coalesce
          -- row, i.e. permanently under sustained ingest. Coalesce rows are not deferred
          -- deliveries; they are parked for folding and must not gate their stream.
          AND earlier.coalesce_group IS NULL
      )
    ORDER BY e.e_created_at, e.e_message_id
    LIMIT v_heads
    FOR UPDATE OF o SKIP LOCKED
  ),
  -- 171: the streams whose runs extend past their heads. A NULL or empty stream id is a singleton
  -- (the drain looks it up by message id), so it has no run to extend. With a run of 1 there is
  -- nothing to extend either, and the walk below never executes.
  run_streams AS (
    SELECT DISTINCT c.cand_stream_id AS run_stream_id
    FROM candidates c
    WHERE v_run > 1
      AND c.cand_stream_id IS NOT NULL
      AND c.cand_stream_id <> __EMPTY_UUID__::uuid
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
      -- range scan on idx_outbox_stream_run: Index Cond stream_id = rs.run_stream_id, the ORDER BY
      -- is the index order, the lease test is an index filter on INCLUDEd columns, and the LIMIT
      -- stops the scan at the share.
      SELECT o.message_id AS w_message_id,
             o.stream_id AS w_stream_id,
             o.created_at AS w_created_at,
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
        AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now OR (o.status & 32768) <> 0)
      ORDER BY o.emission_position
      LIMIT (SELECT share FROM run_share)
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
  -- 172: the lock re-asserts that the row is still takeable. The walk above read the rows under
  -- the statement's snapshot; a row another session leased and committed since then (the drain's
  -- continuation, a sibling's claim) passes a lock that tests only its id, and this statement then
  -- held it until claim_work committed while never updating it, so that session's completion of
  -- the row waited for the whole poll. With the predicate the lock's recheck drops it, and it ends
  -- the run as a gap does.
  run_locked AS (
    SELECT o.message_id AS locked_message_id
    FROM __SCHEMA__.wh_outbox o
    WHERE o.message_id IN (SELECT ro.w_message_id FROM run_open ro WHERE ro.w_open)
      AND (o.instance_id IS NULL OR o.lease_expiry < p_now)
      AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now)
      AND o.processed_at IS NULL
    FOR UPDATE OF o SKIP LOCKED
  ),
  -- ...and at the first row another session holds locked, for the same reason: a lock skipped in
  -- the middle of a run would leave a gap in it.
  run_first_gap AS (
    SELECT ro.w_stream_id AS gap_stream_id, MIN(ro.w_pos) AS gap_pos
    FROM run_open ro
    WHERE ro.w_open
      AND NOT EXISTS (SELECT 1 FROM run_locked rl WHERE rl.locked_message_id = ro.w_message_id)
    GROUP BY ro.w_stream_id
  ),
  run_rows AS (
    SELECT ro.w_message_id, ro.w_pos, ro.w_created_at
    FROM run_open ro
    LEFT JOIN run_first_gap g ON g.gap_stream_id = ro.w_stream_id
    WHERE ro.w_open
      AND (g.gap_pos IS NULL OR ro.w_pos < g.gap_pos)
  ),
  -- The heads always, then run rows round-robin by position (every stream's 2nd row before any
  -- stream's 3rd), cut at the row bound. Cutting by position keeps each stream's rows a prefix.
  chosen AS (
    SELECT u.chosen_message_id
    FROM (
      SELECT a.chosen_message_id, MIN(a.chosen_pos) AS chosen_pos, MIN(a.chosen_created_at) AS chosen_created_at
      FROM (
        SELECT c.cand_message_id AS chosen_message_id, 0::BIGINT AS chosen_pos, c.cand_created_at AS chosen_created_at
        FROM candidates c
        UNION ALL
        SELECT r.w_message_id, r.w_pos, r.w_created_at
        FROM run_rows r
      ) a
      GROUP BY a.chosen_message_id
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
    -- above, under a row lock, and a run shares its head's stream and so its ownership. Only the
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
COMMENT ON FUNCTION __SCHEMA__.claim_orphaned_outbox(UUID, INTEGER, INTEGER, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, TIMESTAMPTZ, INTEGER, INTEGER, INTEGER, BOOLEAN, SMALLINT[]) IS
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
  'and takes its place when it comes due; a deferred retry (the Failed bit) still holds the rows after it.';

-- ---------------------------------------------------------------------------------------------
-- claim_orphaned_inbox: copied from its last word (740), with the 1121 delta: a claimer that owns every partition
-- reads no ownership set (_wh_i_own_every_partition).
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('claim_orphaned_inbox');

-- <docs>fundamentals/work-coordinator/claim-loop</docs>
-- <docs>fundamentals/identity/whizbang-ids#a-receptor-invoked-locally</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimDerivationSchemeSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BucketAwareClaimSqlTests.cs:ClaimOrphanedInbox_AnInteractiveStream_IsClaimedAheadOfOlderStandardStreamsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BucketAwareClaimSqlTests.cs:ClaimOrphanedInbox_AStreamWithAnInteractiveRowBehindStandardRows_IsPulledForward_InOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimOrphanedAcquisitionBoundSqlTests.cs:ClaimOrphanedInbox_HonorsTheRowLimitItIsGivenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimOrphanedAcquisitionBoundSqlTests.cs:ClaimOrphanedInbox_ChargesAnAttemptOnlyToRowsItActuallyClaimsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ActiveStreamLeaseExpirySqlTests.cs:ClaimOrphanedInbox_LeasesTheStream_WithTheRowLeaseExpiryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimLedgerLockOrderSqlTests.cs:ClaimOrphanedInbox_RefreshesTheStreamLedgerInStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimLedgerLockOrderSqlTests.cs:ClaimOrphanedInbox_RefreshedAndPinnedStreams_TakesTheirLedgerRowsInOneStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimLedgerLockOrderSqlTests.cs:ClaimOrphanedInbox_AStreamWithNoLedgerRow_IsPinnedToTheClaimerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimLedgerLockOrderSqlTests.cs:ConcurrentInboxClaims_WithNoInstanceEverRegistered_NeverDeadlockAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ListenLivenessSqlTests.cs:ClaimOrphanedOutbox_DirectOwnerHoldingItsAliveLock_LeasesNotReclaimedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ListenLivenessSqlTests.cs:ClaimOrphanedOutbox_StaleHeartbeat_WithOnlyAConnectionNamedForIt_LeasesReclaimableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ListenLivenessSqlTests.cs:ClaimOrphanedInbox_StaleHeartbeat_WithOnlyAConnectionNamedForIt_LeasesReclaimableAsync</tests>
-- <docs>fundamentals/work-coordinator/claim-loop#a-held-back-stream-is-claimed-whole</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldBackStreamsClaimSqlTests.cs:Claim_AnInteractiveEventBehindBackgroundPredecessorsOutsideTheWindow_TakesThePredecessorsWithItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldBackStreamsClaimSqlTests.cs:Claim_AStreamWithNoEarlierPendingEvent_IsClaimedAsBeforeAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:Inbox_TheMapMovesThePartition_TheNewOwnerClaimsTheStream_AndTheStoredOwnerNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:Inbox_StealingNeverTakesAPartitionThisInstanceDoesNotOwnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ClaimPathsDecideThroughTheOwnershipTableGuardTests.cs:EveryClaimFunction_DecidesThroughWhIOwn_AndRanksOnlyInTheLegacyBranchAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionMapClaimSqlTests.cs:ClaimWork_Inbox_WithAMap_TakesThePartitionsTheMapGivesIt_NotItsResidueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SoleOwnerClaimSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimDrainStoresSqlTests.cs:AHeldBackRow_AcquiredAgain_IsNotChargedAndKeepsItsMarkerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MapModeStarvationSqlTests.cs:APeerBacklogOlderThanTheWindow_DoesNotHideTheClaimersDueRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.claim_orphaned_inbox(
  p_instance_id UUID,
  p_instance_rank INTEGER,
  p_active_instance_count INTEGER,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER,
  p_stale_cutoff TIMESTAMPTZ,
  p_max_rows INTEGER DEFAULT NULL,
  p_allow_steal BOOLEAN DEFAULT FALSE,
  -- 167: how much of the idle band may be ACQUIRED on this call. Zero withholds it, NULL admits it
  -- at full width, and a positive number is a trickle slice. One parameter rather than a flag,
  -- because admission and size are one decision: a trickle that is admitted but unbounded leases
  -- the whole band and merely re-emits a slice of it, which holds the rows against every peer and
  -- spends the outstanding budget on work this poll has already decided not to do.
  --
  -- Defaulted to zero: a caller that has not been taught about the band must never lease work it
  -- will then withhold.
  p_idle_max_rows INTEGER DEFAULT 0,
  -- 202 (#1256): TRUE leaves the stream ledger to the caller. claim_work passes it so its acquisitions
  -- write no ledger row of their own; it writes every claimed stream's row once, in one stream_id pass,
  -- after the last acquisition (wh_lease_claimed_streams). A direct caller keeps the default and gets
  -- the same one-pass write here, inside this statement.
  p_ledger_deferred BOOLEAN DEFAULT FALSE,
  -- 566 (#2558): the published partition map, when the caller's assignment carries one: entry p + 1 is the index in
  -- the assignment's members of the member partition p belongs to. NULL ranks by modulo, as before. Every legacy-mode
  -- partition test in this function reads it through wh_partition_in_share.
  p_partition_owners SMALLINT[] DEFAULT NULL,
  -- 740 (#2633): the derivation scheme of the calling build, stamped on a row this call claims for the first time.
  -- NULL stamps nothing: a build before 740 passes none, so a row it claims first records none and reads as the
  -- shared scheme (0) on every later claim.
  p_derivation_scheme SMALLINT DEFAULT NULL
) RETURNS TABLE(
  message_id UUID,
  stream_id UUID,
  -- 202: the partition the ledger row of a new stream is recorded under, for a caller that defers the ledger.
  partition_number INTEGER
) AS $$
#variable_conflict use_column
DECLARE
  -- 150: the bands (Whizbang.Core.Priority.WorkPriority) and the scheduling constants. The wait target and the
  -- floor are the framework's defaults for this release; a host's batch hook adjusts a stream's number in memory.
  c_interactive_band_end CONSTANT INTEGER := 99;
  c_standard_band_end CONSTANT INTEGER := 199;
  c_background_wait_target_seconds CONSTANT INTEGER := 300;
  c_background_floor_share CONSTANT NUMERIC := 0.1;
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
  v_intake BOOLEAN := __SCHEMA__._wh_intake_indexes_ready(1::SMALLINT);
BEGIN
  RETURN QUERY
  -- Bound ACQUISITION, not just re-emission. Without a limit here this statement leases every
  -- eligible row in one shot and charges an attempt to each, so an instance restarting onto a large
  -- backlog claims the whole thing instantly. The rows it cannot dispatch inside the lease expire
  -- un-dispatched, get re-claimed here, spend another attempt, and eventually dead-letter as
  -- MaxAttemptsExceeded having never reached a receptor - the error branch below is this statement
  -- stamping its own casualties.
  --
  -- The caller's claim limit previously reached claim_orphaned_perspective_events but not this
  -- function, so both the adaptive claim window and the outstanding budget were throttling a valve
  -- downstream of the flood: p_max_streams bounds only the RE-EMISSION of work already held
  -- (claim_work's eligible_inbox filters on instance_id = p_instance_id). That is why narrowing the
  -- window changed the rate of lease saturation without ever converging.
  --
  -- LIMIT NULL is unlimited in Postgres, so the default preserves the old behavior for any caller
  -- that has not been taught to pass a bound.
  WITH params AS (
    -- BIGINT: the unbounded default is INT max and max_rows + 1 below must not overflow.
    SELECT COALESCE(p_max_rows, 2147483647)::BIGINT AS max_rows,
           -- 150: a background stream that has waited past the background wait target competes as standard.
           p_now - (c_background_wait_target_seconds * INTERVAL '1 second') AS background_promote_before,
           -- 150: the share of a batch the background bucket always receives while it has pending streams.
           GREATEST(1, CEIL(LEAST(COALESCE(p_max_rows, 2147483647), 1000000) * c_background_floor_share))::BIGINT AS background_floor,
           -- 159: rows of one band and one ownership class the acquisition will look at. A multiple
           -- of the batch, and a constant against the backlog, which is the whole point: the window
           -- is what makes a poll cost the same whether the queue holds a thousand rows or a
           -- million. It cannot cost the acquisition its throughput, only its breadth: the lanes
           -- claim p_max_rows rows either way, and a narrower window means a lane meets fewer
           -- distinct streams and takes more rows from each (the few-mode branch below), which is
           -- the same batch drawn less widely. The window is over the OLDEST claimable rows and
           -- those are what the poll claims, so it advances every poll rather than re-reading one
           -- set forever.
           GREATEST(LEAST(COALESCE(p_max_rows, 1000), 1000000), 1)::BIGINT * 8 AS claim_window
  ),
  -- 145: ownership is a per-STREAM property. The two sets below are built ONCE per call from the small
  -- ledger tables and tested by hash membership. 138 evaluated the same predicate as correlated
  -- EXISTS probes on every pending inbox row, which is one of the two reasons the acquisition scan
  -- grew with the backlog instead of the batch (#714). "Live" keeps 025's meaning: a heartbeat within
  -- p_stale_cutoff OR a registered LISTEN connection in pg_stat_activity.
  -- 566 (#2555): in map mode, the partitions this instance owns, read once per call through wh_partitions_i_own (the set
  -- form of wh_i_own: the same rule over the same table) and tested by hash membership, as the rank was tested by
  -- arithmetic. A per-row probe over the window would cost one index probe per row the window reads. Empty when off.
  mine_partitions AS MATERIALIZED (
    SELECT mp.partition_number
    FROM __SCHEMA__.wh_partitions_i_own(p_instance_id) AS mp(partition_number)
    WHERE v_map
      AND NOT v_all_mine  -- 1121: every partition is the claimer's
  ),
  others_live AS MATERIALIZED (
    SELECT DISTINCT ast.stream_id
    FROM __SCHEMA__.wh_active_streams ast
    JOIN __SCHEMA__.wh_service_instances si ON si.instance_id = ast.assigned_instance_id
    WHERE ast.assigned_instance_id <> p_instance_id
      AND ast.lease_expiry > p_now
      -- 317 (#2027): the one liveness rule. p_stale_cutoff is kept in the signature and no longer read.
      AND __SCHEMA__.wh_instance_liveness(si, si.instance_id IN (SELECT h.instance_id FROM __SCHEMA__.wh_direct_alive_lock_holders() h))
      -- 566 (#2555): a stored owner holds nothing in map mode.
      AND NOT v_map
  ),
  mine_owned AS MATERIALIZED (
    SELECT DISTINCT ast.stream_id
    FROM __SCHEMA__.wh_active_streams ast
    WHERE ast.assigned_instance_id = p_instance_id
      AND ast.lease_expiry > p_now
      AND NOT v_map
  ),
  -- 159: the rows this call may take, read once, in an order an index carries. Every lane below
  -- selects from here instead of from wh_inbox_state, and each had re-derived the same predicate for
  -- itself:
  --
  --   WHERE processed_at IS NULL AND (instance_id IS NULL OR lease_expiry < p_now)
  --
  -- A disjunction has no index order, so each of the five walked the whole pending inbox and threw
  -- away what a live peer holds -- one plan removed 4,716 rows of 4,800 by filter to yield seven
  -- streams -- and fetched a heap page per row doing it, because the stream-ordered index carries
  -- neither is_event nor priority and a queue table under load is never all-visible, so nothing on
  -- it is ever really index-only. Five passes over the backlog per poll, several polls a second,
  -- every instance. Doubling the backlog doubled the poll.
  --
  -- Split in two, each half is a partial predicate a planner can prove, so 159's indexes carry the
  -- order: unowned rows by arrival, leased rows by lease expiry so the longest-expired come first.
  -- One walk per band per class, each stopped at the window, each covered by its index. The bucket
  -- is the leading key so a band draws from its own range: a large background backlog can never
  -- crowd an interactive row out of the window, and the background floor below still finds the
  -- background band populated. Rows of one stream keep their arrival order, which is what per-stream
  -- FIFO rests on, and the lanes' own band, kind, ownership and partition filters are unchanged --
  -- this narrows what they read, never what they choose.
  --
  -- The window is a bound the LIMITs below could not provide on their own. A lane stops at its
  -- LIMIT only when it can reach it, and during an import most pending rows belong to a peer or to
  -- another rank, so a lane that wants eleven streams and can see seven never stops early and runs
  -- to the end of the table. The bound has to be on rows examined, not on rows found.
  --
  -- The scheduled_for predicate rides along: a row that is not due yet is not claimable now, and
  -- every lane applied it.
  -- Each lane names its band as a LITERAL, and the reason is the only reason: a partial index is
  -- considered only when Postgres can prove the query's predicate implies the index's, and that
  -- proof is textual. The previous shape selected a band by comparing a CASE expression to a bucket
  -- column joined in from a VALUES list, which is not provable against ANY band predicate because
  -- the bucket is a join column and not a constant. Every band index was therefore unusable, and
  -- the lanes fell back to reading the whole pending set once per bucket -- O(backlog) on the
  -- hottest path in the system, while the three indexes they were meant to read went on charging
  -- every claim write for nothing. Measured on 300k pending rows with the held-lane index in
  -- place, which is the comparison that is actually fair: 11,102 buffers and 5,249ms against
  -- 5 buffers and under 20ms. The old shape DID reach an index -- the held-lane one -- but it
  -- leads with instance_id, so for the unowned set it reads the whole backlog per bucket and
  -- top-N sorts, because received_at sits late in its key. The band indexes are keyed on
  -- (received_at, message_id), which is the ORDER BY, so they stop at the LIMIT.
  --
  -- A plpgsql constant would reintroduce the same defect. c_interactive_band_end is a PARAMETER at
  -- plan time, and the generic plan plpgsql settles into after a few executions cannot fold it, so
  -- the bounds are written here as the same literals the index predicates carry. That agreement is
  -- held by PriorityLaneIndexUsabilityTests against WorkPriority, not by hope.
  --
  -- The four lanes partition the pending set with no overlap: interactive takes the whole band
  -- regardless of kind (its index has no is_event predicate), the two event lanes take their bands,
  -- and commands take everything else that is not an event. Each keeps its own claim_window, so a
  -- deep background band cannot consume the budget an interactive row needs.
  claimable AS MATERIALIZED (
    (SELECT i.message_id, i.stream_id, i.received_at, i.is_event, i.priority, i.partition_number
     FROM __SCHEMA__.wh_inbox_state i
     WHERE i.processed_at IS NULL AND i.instance_id IS NULL
       -- 1121 (#2958, C7): the claimer's own intake and the rows of no recorded owner; never another owner's.
       AND (i.intake_owner IS NULL OR (v_map AND i.intake_owner = p_instance_id))
       AND i.priority <= 99
       AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
     ORDER BY i.received_at, i.message_id
     LIMIT (SELECT claim_window FROM params))
    UNION ALL
    (SELECT i.message_id, i.stream_id, i.received_at, i.is_event, i.priority, i.partition_number
     FROM __SCHEMA__.wh_inbox_state i
     -- 1121 (#2958, C7): the claimer's own intake, the first range of the lane's owner-led index (map mode only).
     WHERE i.processed_at IS NULL AND i.instance_id IS NULL
       AND v_map AND v_intake AND i.intake_owner = p_instance_id
       AND i.is_event = TRUE
       AND i.priority >= 99 + 1
       AND i.priority <= 199
       AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
     ORDER BY i.received_at, i.message_id
     LIMIT (SELECT claim_window FROM params))
    UNION ALL
    (SELECT i.message_id, i.stream_id, i.received_at, i.is_event, i.priority, i.partition_number
     FROM __SCHEMA__.wh_inbox_state i
     -- 1121 (#2958, C7): the rows of no recorded owner (legacy mode, an older writer, no partition, renumbered).
     WHERE i.processed_at IS NULL AND i.instance_id IS NULL
       AND (NOT v_intake OR i.intake_owner IS NULL)
       AND i.is_event = TRUE
       AND i.priority >= 99 + 1
       AND i.priority <= 199
       AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
     ORDER BY i.received_at, i.message_id
     LIMIT (SELECT claim_window FROM params))
    UNION ALL
    (SELECT i.message_id, i.stream_id, i.received_at, i.is_event, i.priority, i.partition_number
     FROM __SCHEMA__.wh_inbox_state i
     -- 1121 (#2958, C7): the claimer's own intake, the first range of the lane's owner-led index (map mode only).
     WHERE i.processed_at IS NULL AND i.instance_id IS NULL
       AND v_map AND v_intake AND i.intake_owner = p_instance_id
       AND i.is_event = TRUE
       -- 167: bounded above, so the background lane stops at 399 and idle rows are not acquired
       -- as background. The literal matches the lane index's own literal, which is what lets the
       -- planner prove the index applies.
       AND i.priority > 199
       AND i.priority <= 399
       AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
     ORDER BY i.received_at, i.message_id
     LIMIT (SELECT claim_window FROM params))
    UNION ALL
    (SELECT i.message_id, i.stream_id, i.received_at, i.is_event, i.priority, i.partition_number
     FROM __SCHEMA__.wh_inbox_state i
     -- 1121 (#2958, C7): the rows of no recorded owner (legacy mode, an older writer, no partition, renumbered).
     WHERE i.processed_at IS NULL AND i.instance_id IS NULL
       AND (NOT v_intake OR i.intake_owner IS NULL)
       AND i.is_event = TRUE
       -- 167: bounded above, so the background lane stops at 399 and idle rows are not acquired
       -- as background. The literal matches the lane index's own literal, which is what lets the
       -- planner prove the index applies.
       AND i.priority > 199
       AND i.priority <= 399
       AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
     ORDER BY i.received_at, i.message_id
     LIMIT (SELECT claim_window FROM params))
    UNION ALL
    -- 167: the idle band. Acquired only when the caller says the band is admitted this poll --
    -- settled, past the trickle age, or past the forced-drain floor. The guard is a parameter and
    -- not a time test here because admission is decided once per poll in claim_work; deciding it
    -- again per branch would let the two disagree.
    --
    -- The bound is a literal so it matches the idle lane's own literal predicate. A computed or
    -- joined bound cannot be proved against a partial index, which is how the band lanes came to be
    -- unreachable before 150.
    (SELECT i.message_id, i.stream_id, i.received_at, i.is_event, i.priority, i.partition_number
     FROM __SCHEMA__.wh_inbox_state i
     -- 1121 (#2958, C7): the claimer's own intake, the first range of the lane's owner-led index (map mode only).
     WHERE i.processed_at IS NULL AND i.instance_id IS NULL
       AND v_map AND v_intake AND i.intake_owner = p_instance_id
       AND i.is_event = TRUE
       AND i.priority > 399
       AND (p_idle_max_rows IS NULL OR p_idle_max_rows > 0)
       AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
     ORDER BY i.received_at, i.message_id
     -- Bounded by the slice when there is one, by the ordinary window when the band is admitted
     -- at full width. This is where "a trickle is bounded by its slice" is actually enforced.
     LIMIT LEAST(
       (SELECT claim_window FROM params),
       COALESCE(p_idle_max_rows, (SELECT claim_window FROM params))))
    UNION ALL
    -- 167: the idle band. Acquired only when the caller says the band is admitted this poll --
    -- settled, past the trickle age, or past the forced-drain floor. The guard is a parameter and
    -- not a time test here because admission is decided once per poll in claim_work; deciding it
    -- again per branch would let the two disagree.
    --
    -- The bound is a literal so it matches the idle lane's own literal predicate. A computed or
    -- joined bound cannot be proved against a partial index, which is how the band lanes came to be
    -- unreachable before 150.
    (SELECT i.message_id, i.stream_id, i.received_at, i.is_event, i.priority, i.partition_number
     FROM __SCHEMA__.wh_inbox_state i
     -- 1121 (#2958, C7): the rows of no recorded owner (legacy mode, an older writer, no partition, renumbered).
     WHERE i.processed_at IS NULL AND i.instance_id IS NULL
       AND (NOT v_intake OR i.intake_owner IS NULL)
       AND i.is_event = TRUE
       AND i.priority > 399
       AND (p_idle_max_rows IS NULL OR p_idle_max_rows > 0)
       AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
     ORDER BY i.received_at, i.message_id
     -- Bounded by the slice when there is one, by the ordinary window when the band is admitted
     -- at full width. This is where "a trickle is bounded by its slice" is actually enforced.
     LIMIT LEAST(
       (SELECT claim_window FROM params),
       COALESCE(p_idle_max_rows, (SELECT claim_window FROM params))))
    UNION ALL
    (SELECT i.message_id, i.stream_id, i.received_at, i.is_event, i.priority, i.partition_number
     FROM __SCHEMA__.wh_inbox_state i
     WHERE i.processed_at IS NULL AND i.instance_id IS NULL
       -- 1121 (#2958, C7): the claimer's own intake and the rows of no recorded owner; never another owner's.
       AND (i.intake_owner IS NULL OR (v_map AND i.intake_owner = p_instance_id))
       AND i.is_event = FALSE
       AND i.priority > 99
       AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
     ORDER BY i.received_at, i.message_id
     LIMIT (SELECT claim_window FROM params))
    UNION ALL
    (SELECT i.message_id, i.stream_id, i.received_at, i.is_event, i.priority, i.partition_number
     FROM __SCHEMA__.wh_inbox_state i
     WHERE i.processed_at IS NULL AND i.instance_id IS NOT NULL AND i.lease_expiry < p_now
       AND (NOT v_own_lapsed_only OR i.instance_id = p_instance_id)  -- 1121 (C6): see v_own_lapsed_only
       AND i.priority <= 99
       AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
     ORDER BY i.lease_expiry, i.received_at, i.message_id
     LIMIT (SELECT claim_window FROM params))
    UNION ALL
    (SELECT i.message_id, i.stream_id, i.received_at, i.is_event, i.priority, i.partition_number
     FROM __SCHEMA__.wh_inbox_state i
     WHERE i.processed_at IS NULL AND i.instance_id IS NOT NULL AND i.lease_expiry < p_now
       AND (NOT v_own_lapsed_only OR i.instance_id = p_instance_id)  -- 1121 (C6): see v_own_lapsed_only
       AND i.priority > 99
       AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
     ORDER BY i.lease_expiry, i.received_at, i.message_id
     LIMIT (SELECT claim_window FROM params))
  ),
  -- 150 BUCKET LANES (priority step 3). Every row carries an effective priority (149); the claim schedules by the
  -- bucket the number falls in: interactive (1 to 99), standard (100 to 199), background (200 and up). Lane 0 is
  -- every stream with a pending interactive row anywhere in it: the fold is over all of a stream's pending rows,
  -- so an interactive row queued behind bulk rows on its own stream pulls the whole stream forward while the
  -- stream's rows are still taken in order (its predecessors are prerequisites). That set is small by nature and
  -- served by idx_inbox_pending_interactive, so ranking it is bounded by the pending interactive rows, not the
  -- backlog. Lanes 1 and 2 keep 145's breadth-first selection with an early stop, run once per band over the
  -- band's own arrival-order index, so each lane's cost still follows the batch. Background streams keep a floor
  -- of every batch (never starved by a steady standard flow), and a background stream that has waited past the
  -- background wait target competes as standard. Inside a lane a command keeps its place ahead of events (145's
  -- command lane, #721). Priority reorders streams, never rows within a stream.
  urgent_streams AS MATERIALIZED (
    SELECT DISTINCT i.stream_id
    FROM claimable i
    WHERE TRUE
      AND i.priority <= c_interactive_band_end
      AND (
        i.stream_id IN (SELECT stream_id FROM mine_owned)
        OR (
          (i.partition_number IS NULL
           OR CASE WHEN v_map THEN (v_all_mine OR (i.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(i.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
           OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 -- 145 (#725): never steal from a stream another live instance is mid-drain on; taking its next
                 -- row would interleave one stream across two instances and break per-stream order.
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = i.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
          AND i.stream_id NOT IN (SELECT stream_id FROM others_live)
        )
      )
    LIMIT (SELECT max_rows FROM params)
  ),
  pick_urgent AS (
    SELECT i.message_id AS cand_message_id,
           0 AS lane,
           CASE WHEN i.is_event THEN 1 ELSE 0 END AS kind,
           ROW_NUMBER() OVER (PARTITION BY i.stream_id ORDER BY i.received_at, i.message_id) AS stream_seq,
           i.received_at AS cand_received_at
    FROM claimable i
    JOIN urgent_streams us ON us.stream_id = i.stream_id
    WHERE TRUE
      AND (
        i.stream_id IN (SELECT stream_id FROM mine_owned)
        OR (
          (i.partition_number IS NULL
           OR CASE WHEN v_map THEN (v_all_mine OR (i.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(i.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
           OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 -- 145 (#725): never steal from a stream another live instance is mid-drain on; taking its next
                 -- row would interleave one stream across two instances and break per-stream order.
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = i.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
          AND i.stream_id NOT IN (SELECT stream_id FROM others_live)
        )
      )
  ),
  urgent_taken AS (
    SELECT LEAST((SELECT count(*) FROM pick_urgent), (SELECT max_rows FROM params))::BIGINT AS n
  ),
  -- Commands outside the urgent streams: a request someone is waiting on keeps its lane ahead of events, inside
  -- the band its number puts it in. Served by idx_inbox_pending_commands; the set is small by nature.
  pick_commands AS (
    SELECT i.message_id AS cand_message_id,
           CASE WHEN (i.priority > c_standard_band_end AND i.received_at >= (SELECT background_promote_before FROM params)) THEN 2 ELSE 1 END AS lane,
           0 AS kind,
           ROW_NUMBER() OVER (PARTITION BY i.stream_id ORDER BY i.received_at, i.message_id) AS stream_seq,
           i.received_at AS cand_received_at
    FROM claimable i
    WHERE TRUE
      AND i.is_event = FALSE
      AND i.stream_id NOT IN (SELECT stream_id FROM urgent_streams)
      AND (
        i.stream_id IN (SELECT stream_id FROM mine_owned)
        OR (
          (i.partition_number IS NULL
           OR CASE WHEN v_map THEN (v_all_mine OR (i.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(i.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
           OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 -- 145 (#725): never steal from a stream another live instance is mid-drain on; taking its next
                 -- row would interleave one stream across two instances and break per-stream order.
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = i.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
          AND i.stream_id NOT IN (SELECT stream_id FROM others_live)
        )
      )
  ),
  commands_taken AS (
    SELECT LEAST((SELECT count(*) FROM pick_commands),
                 GREATEST((SELECT max_rows FROM params) - (SELECT n FROM urgent_taken), 0))::BIGINT AS n
  ),
  budget AS (
    SELECT GREATEST((SELECT max_rows FROM params) - (SELECT n FROM urgent_taken) - (SELECT n FROM commands_taken), 0) AS remaining_total
  ),
  -- The background reservation: as many rows as the floor, bounded by what is actually pending (a bounded probe)
  -- and by what the batch has left after the urgent rows and the commands.
  background_reserved AS (
    SELECT LEAST((SELECT background_floor FROM params),
                 (SELECT count(*) FROM (
                    SELECT 1 FROM claimable i
                    WHERE TRUE
                      AND i.is_event = TRUE
                      AND (i.priority > c_standard_band_end AND i.received_at >= (SELECT background_promote_before FROM params))
                      AND i.stream_id NOT IN (SELECT stream_id FROM urgent_streams)
                      AND (
        i.stream_id IN (SELECT stream_id FROM mine_owned)
        OR (
          (i.partition_number IS NULL
           OR CASE WHEN v_map THEN (v_all_mine OR (i.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(i.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
           OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 -- 145 (#725): never steal from a stream another live instance is mid-drain on; taking its next
                 -- row would interleave one stream across two instances and break per-stream order.
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = i.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
          AND i.stream_id NOT IN (SELECT stream_id FROM others_live)
        )
      )
                    LIMIT (SELECT background_floor FROM params)) probe),
                 (SELECT remaining_total FROM budget))::BIGINT AS n
  ),
  -- LANE 1: standard rows, plus background rows promoted past the wait target; breadth-first, early stop.
  eligible_event_streams_std AS MATERIALIZED (
    SELECT DISTINCT i.stream_id
    FROM claimable i
    WHERE TRUE
      AND i.is_event = TRUE
      AND (i.priority BETWEEN c_interactive_band_end + 1 AND c_standard_band_end OR (i.priority > c_standard_band_end AND i.received_at < (SELECT background_promote_before FROM params)))
      AND i.stream_id NOT IN (SELECT stream_id FROM urgent_streams)
      AND (
        i.stream_id IN (SELECT stream_id FROM mine_owned)
        OR (
          (i.partition_number IS NULL
           OR CASE WHEN v_map THEN (v_all_mine OR (i.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(i.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
           OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 -- 145 (#725): never steal from a stream another live instance is mid-drain on; taking its next
                 -- row would interleave one stream across two instances and break per-stream order.
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = i.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
          AND i.stream_id NOT IN (SELECT stream_id FROM others_live)
        )
      )
    LIMIT (SELECT max_rows + 1 FROM params)
  ),
  mode_std AS (
    SELECT (SELECT count(*) FROM eligible_event_streams_std) AS n_streams,
           GREATEST((SELECT remaining_total FROM budget) - (SELECT n FROM background_reserved), 0) AS remaining
  ),
  event_heads_std AS (
    SELECT i.message_id AS cand_message_id,
           1 AS lane,
           1 AS kind,
           1::BIGINT AS stream_seq,
           i.received_at AS cand_received_at
    FROM claimable i
    WHERE (SELECT n_streams > remaining FROM mode_std)
      AND i.is_event = TRUE
      AND (i.priority BETWEEN c_interactive_band_end + 1 AND c_standard_band_end OR (i.priority > c_standard_band_end AND i.received_at < (SELECT background_promote_before FROM params)))
      AND i.stream_id NOT IN (SELECT stream_id FROM urgent_streams)
      AND (
        i.stream_id IN (SELECT stream_id FROM mine_owned)
        OR (
          (i.partition_number IS NULL
           OR CASE WHEN v_map THEN (v_all_mine OR (i.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(i.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
           OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 -- 145 (#725): never steal from a stream another live instance is mid-drain on; taking its next
                 -- row would interleave one stream across two instances and break per-stream order.
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = i.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
          AND i.stream_id NOT IN (SELECT stream_id FROM others_live)
        )
      )
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_inbox_state j
        WHERE j.stream_id = i.stream_id
          AND j.processed_at IS NULL
          AND j.is_event = TRUE
          AND (j.received_at, j.message_id) < (i.received_at, i.message_id)
          AND (j.instance_id IS NULL OR j.lease_expiry < p_now)
          AND (j.scheduled_for IS NULL OR j.scheduled_for <= p_now)
          AND (j.partition_number IS NULL
               OR CASE WHEN v_map THEN (v_all_mine OR (j.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(j.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
               OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = j.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
      )
    ORDER BY i.received_at, i.message_id
    LIMIT (SELECT remaining FROM mode_std)
  ),
  kk_std AS (
    SELECT GREATEST(1, CEIL(remaining::NUMERIC / GREATEST(n_streams, 1)))::INTEGER AS k FROM mode_std
  ),
  event_few_std AS (
    SELECT h.message_id AS cand_message_id,
           1 AS lane,
           1 AS kind,
           h.rn AS stream_seq,
           h.received_at AS cand_received_at
    FROM eligible_event_streams_std s
    CROSS JOIN kk_std
    CROSS JOIN LATERAL (
      SELECT i.message_id, i.received_at,
             ROW_NUMBER() OVER (ORDER BY i.received_at, i.message_id) AS rn
      FROM claimable i
      WHERE i.stream_id = s.stream_id
        AND i.is_event = TRUE
        AND (i.partition_number IS NULL
             OR CASE WHEN v_map THEN (v_all_mine OR (i.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(i.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
             OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = i.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
      ORDER BY i.received_at, i.message_id
      LIMIT kk_std.k
    ) h
    WHERE (SELECT n_streams <= remaining FROM mode_std)
  ),
  standard_taken AS (
    SELECT ((SELECT count(*) FROM event_heads_std) + (SELECT count(*) FROM event_few_std))::BIGINT AS n
  ),
  -- LANE 2: background rows inside the wait target; whatever the standard lane left, never less than the floor.
  eligible_event_streams_bg AS MATERIALIZED (
    SELECT DISTINCT i.stream_id
    FROM claimable i
    WHERE TRUE
      AND i.is_event = TRUE
      AND (i.priority > c_standard_band_end AND i.received_at >= (SELECT background_promote_before FROM params))
      AND i.stream_id NOT IN (SELECT stream_id FROM urgent_streams)
      AND (
        i.stream_id IN (SELECT stream_id FROM mine_owned)
        OR (
          (i.partition_number IS NULL
           OR CASE WHEN v_map THEN (v_all_mine OR (i.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(i.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
           OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 -- 145 (#725): never steal from a stream another live instance is mid-drain on; taking its next
                 -- row would interleave one stream across two instances and break per-stream order.
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = i.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
          AND i.stream_id NOT IN (SELECT stream_id FROM others_live)
        )
      )
    LIMIT (SELECT max_rows + 1 FROM params)
  ),
  mode_bg AS (
    SELECT (SELECT count(*) FROM eligible_event_streams_bg) AS n_streams,
           GREATEST((SELECT remaining_total FROM budget) - (SELECT n FROM standard_taken), 0) AS remaining
  ),
  event_heads_bg AS (
    SELECT i.message_id AS cand_message_id,
           2 AS lane,
           1 AS kind,
           1::BIGINT AS stream_seq,
           i.received_at AS cand_received_at
    FROM claimable i
    WHERE (SELECT n_streams > remaining FROM mode_bg)
      AND i.is_event = TRUE
      AND (i.priority > c_standard_band_end AND i.received_at >= (SELECT background_promote_before FROM params))
      AND i.stream_id NOT IN (SELECT stream_id FROM urgent_streams)
      AND (
        i.stream_id IN (SELECT stream_id FROM mine_owned)
        OR (
          (i.partition_number IS NULL
           OR CASE WHEN v_map THEN (v_all_mine OR (i.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(i.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
           OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 -- 145 (#725): never steal from a stream another live instance is mid-drain on; taking its next
                 -- row would interleave one stream across two instances and break per-stream order.
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = i.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
          AND i.stream_id NOT IN (SELECT stream_id FROM others_live)
        )
      )
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_inbox_state j
        WHERE j.stream_id = i.stream_id
          AND j.processed_at IS NULL
          AND j.is_event = TRUE
          AND (j.received_at, j.message_id) < (i.received_at, i.message_id)
          AND (j.instance_id IS NULL OR j.lease_expiry < p_now)
          AND (j.scheduled_for IS NULL OR j.scheduled_for <= p_now)
          AND (j.partition_number IS NULL
               OR CASE WHEN v_map THEN (v_all_mine OR (j.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(j.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
               OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = j.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
      )
    ORDER BY i.received_at, i.message_id
    LIMIT (SELECT remaining FROM mode_bg)
  ),
  kk_bg AS (
    SELECT GREATEST(1, CEIL(remaining::NUMERIC / GREATEST(n_streams, 1)))::INTEGER AS k FROM mode_bg
  ),
  event_few_bg AS (
    SELECT h.message_id AS cand_message_id,
           2 AS lane,
           1 AS kind,
           h.rn AS stream_seq,
           h.received_at AS cand_received_at
    FROM eligible_event_streams_bg s
    CROSS JOIN kk_bg
    CROSS JOIN LATERAL (
      SELECT i.message_id, i.received_at,
             ROW_NUMBER() OVER (ORDER BY i.received_at, i.message_id) AS rn
      FROM claimable i
      WHERE i.stream_id = s.stream_id
        AND i.is_event = TRUE
        AND (i.partition_number IS NULL
             OR CASE WHEN v_map THEN (v_all_mine OR (i.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(i.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
             OR (p_allow_steal AND NOT v_map AND NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_inbox_state l
                 WHERE l.stream_id = i.stream_id AND l.processed_at IS NULL
                   AND l.instance_id IS NOT NULL AND l.instance_id <> p_instance_id AND l.lease_expiry > p_now)))
      ORDER BY i.received_at, i.message_id
      LIMIT kk_bg.k
    ) h
    WHERE (SELECT n_streams <= remaining FROM mode_bg)
  ),
  pick AS (
    -- A stream with rows in two bands is picked by both lanes (each takes the stream's heads in order); keep
    -- the more urgent lane's row so no message is a candidate twice.
    SELECT DISTINCT ON (u.cand_message_id) u.cand_message_id, u.lane, u.kind, u.stream_seq, u.cand_received_at
    FROM (
      SELECT cand_message_id, lane, kind, stream_seq, cand_received_at FROM pick_urgent
      UNION ALL
      SELECT cand_message_id, lane, kind, stream_seq, cand_received_at FROM pick_commands
      UNION ALL
      SELECT cand_message_id, lane, kind, stream_seq, cand_received_at FROM event_heads_std
      UNION ALL
      SELECT cand_message_id, lane, kind, stream_seq, cand_received_at FROM event_few_std
      UNION ALL
      SELECT cand_message_id, lane, kind, stream_seq, cand_received_at FROM event_heads_bg
      UNION ALL
      SELECT cand_message_id, lane, kind, stream_seq, cand_received_at FROM event_few_bg
    ) u
    ORDER BY u.cand_message_id, u.lane
  ),
  -- 159: the batch is cut before the row lookup, not after it. The lanes together offer several
  -- times the batch, every one of them was fetched by primary key to be ordered and then discarded,
  -- and the whole ordering key (lane, kind, stream order, arrival, id) is already carried here --
  -- nothing the lookup returns takes part in it. A few batches of headroom is kept so SKIP LOCKED
  -- below still has rows to fall through to when a peer holds the head of the order; past that a
  -- contended poll returns a short batch and the next poll takes the rest, which is what SKIP LOCKED
  -- means everywhere else in this function.
  pick_ordered AS (
    SELECT u.cand_message_id, u.lane, u.kind, u.stream_seq, u.cand_received_at
    FROM pick u
    ORDER BY u.lane, u.kind, u.stream_seq, u.cand_received_at, u.cand_message_id
    LIMIT (SELECT max_rows * 4 FROM params)
  ),
  -- 411 (#2120): a picked stream's earlier pending events go with it, whatever their priority. The store pass holds an
  -- event back while an earlier pending event of its stream is not held by this instance (230), and the lanes read each
  -- band through a window of its oldest rows, so an interactive event behind background events outside the background
  -- window was claimed and held back on every lease while its predecessors were never claimed. For each stream the
  -- batch picked, the events received before its first picked row that no live lease holds are taken ahead of it, at
  -- most as many as the stream's picked rows, through idx_inbox_state_stream_order. A stream with none (the common case)
  -- costs one empty index probe. They share the stream's lane and come first in it, since they are what the stream's
  -- picked rows wait for; the batch bound below still holds.
  pick_streams AS MATERIALIZED (
    SELECT c.stream_id,
           MIN(po.lane) AS lane,
           COUNT(*) AS picked,
           (array_agg(c.received_at ORDER BY c.received_at, c.message_id))[1] AS first_received_at,
           (array_agg(c.message_id ORDER BY c.received_at, c.message_id))[1] AS first_message_id
    FROM pick_ordered po
    JOIN claimable c ON c.message_id = po.cand_message_id
    WHERE c.stream_id IS NOT NULL
    GROUP BY c.stream_id
  ),
  predecessors AS (
    SELECT pr.message_id AS cand_message_id,
           s.lane,
           0 AS kind,
           0::BIGINT AS stream_seq,
           pr.received_at AS cand_received_at
    FROM pick_streams s
    CROSS JOIN LATERAL (
      SELECT i.message_id, i.received_at
      FROM __SCHEMA__.wh_inbox_state i
      WHERE i.stream_id = s.stream_id
        AND i.processed_at IS NULL
        AND i.is_event = TRUE
        AND (i.instance_id IS NULL OR i.lease_expiry < p_now)
        AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
        AND (i.received_at, i.message_id) < (s.first_received_at, s.first_message_id)
      ORDER BY i.received_at, i.message_id
      LIMIT s.picked
    ) pr
  ),
  pick_final AS (
    SELECT p.cand_message_id, p.lane, p.kind, p.stream_seq, p.cand_received_at FROM pick_ordered p
    UNION ALL
    -- Received before the stream's first picked row, so never one of the picked rows themselves.
    SELECT d.cand_message_id, d.lane, d.kind, d.stream_seq, d.cand_received_at FROM predecessors d
  ),
  candidates AS (
    -- Lock under lane order. SKIP LOCKED skips rows a concurrent claimer holds, and the volatile predicates
    -- re-check under the lock - a row leased between pick and here is filtered exactly as before.
    SELECT i.message_id AS cand_message_id,
           pick.lane AS cand_lane,
           pick.kind AS cand_kind,
           pick.stream_seq AS cand_stream_seq,
           pick.cand_received_at
    FROM __SCHEMA__.wh_inbox_state i
    JOIN pick_final pick ON pick.cand_message_id = i.message_id
    WHERE (i.instance_id IS NULL OR i.lease_expiry < p_now)
      AND i.processed_at IS NULL
    ORDER BY pick.lane, pick.kind, pick.stream_seq, pick.cand_received_at, pick.cand_message_id
    LIMIT (SELECT max_rows FROM params)
    FOR UPDATE OF i SKIP LOCKED
  ),
  claimed AS (
    UPDATE __SCHEMA__.wh_inbox_state i
    SET instance_id = p_instance_id,
        lease_expiry = p_lease_expiry,
        -- Phase H step 8 slice D: claim_orphaned is the SOLE source of attempt counting.
        -- Bumps unconditionally on every claim (fresh or re-claim) so attempts = 1 means
        -- "first attempt has started" (one-based). process_inbox_failures records error and
        -- releases the lease but does NOT bump - the next claim's bump captures attempt N+1.
        -- Single-source removes the double-counting that two bumps per failed cycle would cause.
        -- Without this, hung handlers (no exception thrown, lease eventually expires) looked
        -- identical to fresh messages in a consumer's production environment - an extended stuck-message backlog with
        -- attempts=0 across thousands of rows (production audit).
        -- 1121 (#2958, D5): except a row the store holds back for its stream's head or its predecessor (failure_reason 30
        -- or 32, 551 and 853, while it is unstored). It has not run: it is waiting, and its wait is the store's to end. A
        -- release and a re-acquisition, or another instance taking it over after a lapse, must not spend its attempts.
        attempts = i.attempts + CASE WHEN i.failure_reason IN (30, 32) AND i.chain_emitted_at IS NULL THEN 0 ELSE 1 END,
        -- 740 (#2633): a row's first claim (attempts 0 before this bump, nothing recorded) records the scheme the
        -- calling build runs its handling under, and every later claim keeps it, so a retry on any build derives the
        -- ids the first run derived. In the update the claim already makes: no write of its own.
        derivation_scheme = CASE
          WHEN i.attempts = 0 AND i.derivation_scheme IS NULL THEN p_derivation_scheme
          ELSE i.derivation_scheme
        END,
        -- Attribute the attempt this claim is REPLACING. process_inbox_failures records
        -- error/failure_reason only when dispatch reported a failure; when the process is killed
        -- mid-dispatch (SIGKILL from a failed liveness probe, container replaced, handler hung past
        -- its lease) nothing reports anything - the lease just expires and the bump above spends
        -- another attempt in silence. The budget then runs out and the row dead-letters as
        -- "MaxAttemptsExceeded: attempts=N > max=M", which describes the counter and not the cause.
        --
        -- Observed in production as ~54k inbox rows averaging 11 attempts, every one with
        -- error IS NULL and failure_reason = 99 (Unknown) - no way to tell a crash-looping host
        -- from a genuinely failing handler. Stamp the abandonment so the row carries its own
        -- history: an expired lease still held by an instance (instance_id IS NOT NULL) means the
        -- previous attempt ended without ever reporting. Guarded on error IS NULL so a real
        -- recorded failure is never papered over - that error is the better diagnostic.
        -- 1121 (#2958, D5): a held-back row keeps its marker (30 or 32): its lapse is a wait, not an attempt that ended.
        failure_reason = CASE
          WHEN i.instance_id IS NOT NULL AND i.lease_expiry < p_now AND i.error IS NULL
               AND NOT (i.failure_reason IN (30, 32) AND i.chain_emitted_at IS NULL)
          THEN 6  -- MessageFailureReason.LeaseExpired
          ELSE i.failure_reason
        END,
        error = CASE
          WHEN i.instance_id IS NOT NULL AND i.lease_expiry < p_now AND i.error IS NULL
               AND NOT (i.failure_reason IN (30, 32) AND i.chain_emitted_at IS NULL)
          THEN 'Attempt ' || i.attempts || ' ended without a reported outcome: lease held by instance '
               || i.instance_id::text || ' expired at ' || i.lease_expiry::text
               || ' (process terminated mid-dispatch, or the handler outran its lease). '
               || 'No dispatch failure was recorded for that attempt.'
          ELSE i.error
        END
    -- Ownership and partition routing were resolved in `candidates` above, under a row lock. Only
    -- the two cheap invariants are re-asserted here, as defense against a lease that lapsed between
    -- selection and write:
    --
    --   OWNER PATH - a stream's live owner always claims its messages, ignoring partition modulo,
    --   which preserves per-stream FIFO and prevents the rank-churn wedge seen in production: when
    --   active_instance_count changes, modulo routing for a partition can shift to a different rank
    --   than the stream's existing owner. Without that branch the modulo-matched instance is blocked
    --   by the ownership NOT EXISTS and the owner is blocked by the modulo filter - neither claims.
    --
    --   UNOWNED / ABANDONED PATH - no live owner, so partition-based load balancing decides the rank.
    --   NULL partition_number (no stream binding) stays claimable by any rank. "Live" means a
    --   heartbeat within p_stale_cutoff OR a registered LISTEN connection in pg_stat_activity; an
    --   instance killed by SIGKILL holds no meaningful ownership, and without the recency clause its
    --   dead lease would block cross-instance claims for the full lease duration (300 s default).
    --   See 011 (cleanup_stale_instances) for the eventual DELETE - this claim-time check is what
    --   makes recovery happen at the stale threshold rather than at lease expiry.
    FROM candidates c
    WHERE i.message_id = c.cand_message_id
      AND i.processed_at IS NULL
      AND (i.instance_id IS NULL OR i.lease_expiry < p_now)
    RETURNING i.message_id AS c_message_id, i.stream_id AS c_stream_id, i.partition_number AS c_partition_number,
              c.cand_lane AS c_lane, c.cand_kind AS c_kind, c.cand_stream_seq AS c_stream_seq, c.cand_received_at AS c_received_at
  ),
  -- The stream ledger: one row per stream this call leased rows on. 202 (#1256): written in migration 200's
  -- one-pass shape (#1238), which this function lacked. Its refresh was a bare UPDATE ... FROM claimed, locking
  -- in whatever order the join produced, and the pin ran after it, so the statement took its ledger rows in two
  -- runs, the first not even sorted. Two claims that each refresh a stream the other pins then wait on each
  -- other, which a claim that sees no live peer (every heartbeat stale, no whizbang-<id> application name)
  -- reaches by taking over its peers' streams.
  --
  -- Every existing ledger row of the claimed streams is locked here first, whoever owns it, in stream_id order
  -- (172's rule 2). The refresh and the takeover then update rows this statement already holds and cannot wait,
  -- and streams with no row are inserted after the pass, in the same order. When the caller defers the ledger
  -- (claim_work), none of this runs and the caller writes it once for all its acquisitions.
  ledger_locked AS (
    SELECT ast.stream_id AS locked_stream_id,
           ast.assigned_instance_id AS locked_owner,
           ast.lease_expiry AS locked_lease_expiry
    FROM (SELECT DISTINCT c.c_stream_id FROM claimed c WHERE c.c_stream_id IS NOT NULL AND NOT p_ledger_deferred) cs
    JOIN __SCHEMA__.wh_active_streams ast ON ast.stream_id = cs.c_stream_id
    ORDER BY ast.stream_id
    FOR UPDATE OF ast
  ),
  -- REFRESH: the streams this instance owns under a live lease, judged on the row as locked. Same write as
  -- before: last_activity_at and the lease move, the owner does not.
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
  -- TAKEOVER: every other locked row, under the ownership rules the pin's ON CONFLICT branch applied (148),
  -- unchanged. Whoever the CASE leaves as owner holds the lease.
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
  -- PIN: the streams with no ledger row, inserted after the lock pass and in stream_id order, ON CONFLICT DO
  -- NOTHING. A row another session created since this statement's snapshot is left to it rather than locked
  -- here, out of order.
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
  -- 150: the result carries the pick order (bucket lane, commands before events, then breadth-first). UPDATE ... RETURNING
  -- alone promises no order, and a caller that consumes the rows in order relies on the lane.
  SELECT c.c_message_id AS message_id, c.c_stream_id AS stream_id, c.c_partition_number AS partition_number FROM claimed c
  ORDER BY c.c_lane, c.c_kind, c.c_stream_seq, c.c_received_at, c.c_message_id;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.claim_orphaned_inbox(UUID, INTEGER, INTEGER, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, TIMESTAMPTZ, INTEGER, BOOLEAN, INTEGER, BOOLEAN, SMALLINT[], SMALLINT) IS
  '1121 (#2958, C7): the window reads the claimer''s own intake (intake_owner, map mode) and rows of no recorded owner, never another owner''s. '
  '1121 (#2958, D5): a row held back for its head or predecessor (failure_reason 30 or 32, unstored) is acquired without an attempt and keeps its marker. '
  '1121 (#2958): in map mode a claimer that owns every partition (_wh_i_own_every_partition) reads no ownership set, and '
  'while the safety sweep runs (wh_lapsed_lease_sweep_is_fresh) its expired-lease window reads only its own lapsed leases. '
  '411 (#2120): a picked stream''s earlier pending events that no live lease holds are taken ahead of its picked rows, '
  'whatever their priority, at most as many as the stream''s picked rows, so an event is not held back behind '
  'predecessors outside its band''s window. '
  'Acquires unowned/abandoned pending inbox rows for an instance, bounded by p_max_rows (025 ownership, 145 bounded '
  'acquisition, 148 stream leases, 150 bucket lanes, 159 claim window, 167 idle band). 202: the stream ledger rows of '
  'the claimed streams are locked in one stream_id pass, whoever owns them, before they are refreshed or taken over, '
  'and streams with no row are inserted after that pass in the same order; p_ledger_deferred leaves the ledger to the '
  'caller (claim_work), and each row carries its partition number for that write. 566 (#2554, #2555): with the service''s switch on (wh_partition_ownership_by_map), decided through wh_i_own alone. 740 (#2633): a row''s first claim (attempts 0, nothing recorded) records p_derivation_scheme, the calling build''s derivation scheme; NULL records nothing.';

-- ---------------------------------------------------------------------------------------------
-- claim_orphaned_perspective_events: copied from its last word (923), with the 1121 delta: a claimer that owns every partition
-- reads no ownership set (_wh_i_own_every_partition).
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('claim_orphaned_perspective_events');

-- <docs>fundamentals/work-coordinator/claim-loop</docs>
-- <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveClaimStreamOrderSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MapModeStarvationSqlTests.cs:Perspective_APeerBacklogAheadOfTheWindow_DoesNotHideTheClaimersEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MapModeStarvationSqlTests.cs:OutboxAndPerspective_ARowOfNoRecordedOwner_IsStillTakenByThePartitionsOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimIntakeIndexSqlTests.cs:OutboxAndPerspectiveWindows_ReadEachOwnerRangeOnce_AndNoPeerRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/StreamOrderNeverByIdGuardTests.cs:NoStoreReceiveOrReplayFunction_OrdersAStreamById_InItsLatestDefinitionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ActiveStreamLeaseExpirySqlTests.cs:ClaimOrphanedPerspectiveEvents_LeasesTheStream_WithTheRowLeaseExpiryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimLedgerLockOrderSqlTests.cs:ClaimOrphanedPerspectiveEvents_RefreshedAndPinnedStreams_TakesTheirLedgerRowsInOneStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ListenLivenessSqlTests.cs:ClaimOrphanedPerspectiveEvents_AStaleOwnerRowTheRuleCallsDead_LeasesReclaimableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ListenLivenessSqlTests.cs:ClaimOrphanedPerspectiveEvents_DeadInstanceRow_WithOnlyAConnectionNamedForIt_LeasesReclaimableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkQueueBacklogCostSqlTests.cs:AcquireOrphanedPerspectiveWork_ReadsWhatItLeases_NotTheBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Performance/ClaimPollPerCallCostScenarioTests.cs:ClaimPollPerCallCost_DoesNotFollowStreamDepth_ReportAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:Perspective_TheMapMovesThePartition_TheNewOwnerClaimsTheStream_AndTheStoredOwnerNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:APartitionHandingOver_IsClaimedByNeitherSideAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ClaimPathsDecideThroughTheOwnershipTableGuardTests.cs:EveryClaimFunction_DecidesThroughWhIOwn_AndRanksOnlyInTheLegacyBranchAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionMapClaimSqlTests.cs:ClaimWork_Perspective_WithAMap_TakesThePartitionsTheMapGivesIt_NotItsResidueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SoleOwnerClaimSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimDueAwarenessSqlTests.cs:WithTheIdleBandWithheld_ThePerspectiveAcquisition_LeasesNoIdleEvent_AndTheClaimEndsAtItsShortCircuitAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.claim_orphaned_perspective_events(
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_max_streams INTEGER DEFAULT 500,
  p_instance_rank INTEGER DEFAULT 0,
  p_active_instance_count INTEGER DEFAULT 1,
  -- 160: rows this call may lease, as p_max_streams bounds the streams it may take. Without it the
  -- claim selected a batch of STREAMS and then leased every pending event of each, so a poll cost
  -- what a consumer's streams happened to hold: 3,730 blocks a call over streams twelve events
  -- deep and 54,914 over streams two hundred deep, for the same batch. NULL keeps the old
  -- unbounded behavior for a caller that has not been taught to pass one; claim_work passes its own
  -- row budget. 145 (#714) is the warning against the other mistake, handing a STREAM count to an
  -- acquisition as a row cap and turning a fat stream into one row per cycle -- hence a multiple of
  -- the batch rather than the batch itself.
  p_max_rows INTEGER DEFAULT NULL,
  -- 202 (#1256): TRUE leaves the stream ledger to the caller. claim_work passes it so its acquisitions
  -- write no ledger row of their own; it writes every claimed stream's row once, in one stream_id pass,
  -- after the last acquisition (wh_lease_claimed_streams). A direct caller keeps the default and gets
  -- the same one-pass write here, inside this statement.
  p_ledger_deferred BOOLEAN DEFAULT FALSE,
  -- 566 (#2558): the published partition map, when the caller's assignment carries one: entry p + 1 is the index in
  -- the assignment's members of the member partition p belongs to. NULL ranks by modulo, as before. Every legacy-mode
  -- partition test in this function reads it through wh_partition_in_share.
  p_partition_owners SMALLINT[] DEFAULT NULL,
  -- 1121 (#2958, Q10): whether the idle band (priority above 399) may be acquired on this call, as claim_work decides it
  -- for the inbox (167). FALSE leaves idle-band events unleased: the perspective re-offer skips the idle bucket while the
  -- band is withheld, so a leased one would sit unoffered until its lease lapsed (170's rule for the inbox). TRUE, the
  -- default, acquires them as before, for a caller that has not been taught about the band.
  p_idle_admitted BOOLEAN DEFAULT TRUE
) RETURNS TABLE(
  event_work_id UUID,
  stream_id UUID,
  perspective_name VARCHAR(200),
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
  v_intake BOOLEAN := __SCHEMA__._wh_intake_indexes_ready(2::SMALLINT);
  -- 923 (#2800): whether the walk's and the probe's indexes are built and valid (see below). The two names are resolved
  -- on every call (a cached relation lookup each, well under a microsecond), so a dropped index is never trusted. Their
  -- validity is read from the catalog once per session and kept as the pair of index ids in a session setting: a valid
  -- index stays valid until something drops it, and one rebuilt under its name is a new id, which is checked afresh. A
  -- pair not yet valid is not kept, so the next call sees the build finish. The setting is per server session, so a
  -- pooled connection shares it only with sessions of the same database, where the same ids mean the same indexes.
  v_order REGCLASS := to_regclass('__SCHEMA__.idx_perspective_stream_order');
  v_probe REGCLASS := to_regclass('__SCHEMA__.idx_perspective_stream_probe');
  v_ready_key TEXT := '|' || v_order::OID::TEXT || ':' || v_probe::OID::TEXT || '|';
  v_ordered BOOLEAN := strpos(COALESCE(current_setting('whizbang.claim_stream_order_ready', TRUE), ''), v_ready_key) > 0;
BEGIN
  IF v_ready_key IS NOT NULL AND NOT COALESCE(v_ordered, FALSE) THEN
    v_ordered := (
      SELECT count(*) = 2
      FROM pg_catalog.pg_index i
      WHERE i.indexrelid IN (v_order, v_probe)
        AND i.indisvalid AND i.indisready);
    IF v_ordered THEN
      PERFORM set_config('whizbang.claim_stream_order_ready',
        COALESCE(current_setting('whizbang.claim_stream_order_ready', TRUE), '') || v_ready_key, FALSE);
    END IF;
  END IF;
  v_ordered := COALESCE(v_ordered, FALSE);
  -- 923 (#2800): the stream-order shape needs its two indexes, which are built concurrently after the migrations
  -- (ConcurrentIndexBuild). Without them its walk would read and sort each selected stream whole and each ordering probe
  -- would read every row of its perspective on the stream: the cost of the depth, which a deep queue (a bulk load, when
  -- maintenance may wait) cannot afford. Until both are valid the claim keeps 566's shape below, unchanged; the check is
  -- two catalog lookups.
  IF v_ordered THEN
    RETURN QUERY
    -- 157: the window this poll chooses streams from, bounded by the batch. The most urgent
    -- claimable-looking events in (priority, event_id) order, walked from idx_perspective_event_urgency
    -- with an early stop, so the cost of choosing streams follows the batch and never the backlog.
    -- Aggregating every claimable event per poll, on every instance, was most of a saturated database's
    -- CPU under a bulk load. A stream whose head lies beyond the window is by definition less urgent
    -- than every stream selected from it, and a later poll sees it. Ownership and per-stream ordering
    -- are decided on the window below, and a selected stream is still captured in full.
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
    head AS (
      (-- 1121 (#2958, C7): the claimer's own intake (map mode), the first range of its owner-led urgency index.
      SELECT
         pe.event_work_id,
         pe.stream_id,
         pe.perspective_name,
         pe.event_id,
         pe.partition_number,
         pe.priority,
         -- 923 (#2800): the window row's place in its stream, for the ordering probe below.
         pe.stream_version
       FROM __SCHEMA__.wh_perspective_events pe
       WHERE pe.instance_id IS NULL AND v_map AND v_intake AND pe.intake_owner = p_instance_id
         AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
         AND pe.processed_at IS NULL
         -- 1121 (Q10): the idle band only when admitted; a constant at plan time, so the window then stops at priority 399.
         AND (p_idle_admitted OR pe.priority <= 399)
       ORDER BY pe.priority, pe.event_id
       LIMIT GREATEST(p_max_streams, 1) * 8)
      UNION ALL
      (-- 1121 (C7): the events of no recorded owner (legacy mode, an older writer, a re-queue).
      SELECT
         pe.event_work_id,
         pe.stream_id,
         pe.perspective_name,
         pe.event_id,
         pe.partition_number,
         pe.priority,
         -- 923 (#2800): the window row's place in its stream, for the ordering probe below.
         pe.stream_version
       FROM __SCHEMA__.wh_perspective_events pe
       WHERE pe.instance_id IS NULL AND (NOT v_intake OR pe.intake_owner IS NULL)
         AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
         AND pe.processed_at IS NULL
         -- 1121 (Q10): the idle band only when admitted; a constant at plan time, so the window then stops at priority 399.
         AND (p_idle_admitted OR pe.priority <= 399)
       ORDER BY pe.priority, pe.event_id
       LIMIT GREATEST(p_max_streams, 1) * 8)
      UNION ALL
      (-- 1121 (C7): the lapsed leases, earliest first (the lease-expiry index; the claimer's own, by its holder
       -- index, while the sweep runs, C6), as the inbox's and the outbox's expired lanes are read.
      SELECT
         pe.event_work_id,
         pe.stream_id,
         pe.perspective_name,
         pe.event_id,
         pe.partition_number,
         pe.priority,
         -- 923 (#2800): the window row's place in its stream, for the ordering probe below.
         pe.stream_version
       FROM __SCHEMA__.wh_perspective_events pe
       WHERE pe.instance_id IS NOT NULL AND pe.lease_expiry < p_now
         AND (NOT v_own_lapsed_only OR pe.instance_id = p_instance_id)
         AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
         AND pe.processed_at IS NULL
         -- 1121 (Q10): the idle band only when admitted; a constant at plan time, so the window then stops at priority 399.
         AND (p_idle_admitted OR pe.priority <= 399)
       ORDER BY pe.lease_expiry
       LIMIT GREATEST(p_max_streams, 1) * 8)
    ),
    claimable_events AS (
      -- The events of the window this instance may claim (orphaned or unleased, owned or unowned).
      SELECT
        pe.event_work_id,
        pe.stream_id,
        pe.perspective_name,
        pe.event_id,
        pe.partition_number,
        pe.priority
      FROM head pe
      -- 536 (#2286): the stream's ledger row, one probe by its key (stream_id is the ledger's primary key, so this is
      -- the row both paths below read). Two EXISTS over the ledger were planned as a hashed pass over the whole ledger
      -- once a poll's window was large, so every claim of orphaned work read every stream the ledger held.
      LEFT JOIN LATERAL (
        SELECT ast.assigned_instance_id
        FROM __SCHEMA__.wh_active_streams ast
        WHERE ast.stream_id = pe.stream_id
          -- 566: the stored owner decides nothing in map mode, so the ledger is not read.
          AND NOT v_map
        LIMIT 1
      ) owner ON TRUE
      WHERE TRUE
        -- Phase H step 6 slice 2: stream ownership now combines wh_active_streams pinning
        -- (OWNER PATH: always wins) with partition-modulo load balancing for unowned streams
        -- (UNOWNED PATH: symmetric with claim_orphaned_outbox / _inbox).
        AND (
          -- OWNER PATH: wh_active_streams says this instance owns the stream. Always claim.
          -- 566 (#2555): legacy mode only. In map mode the stored owner wins nothing; the partition's owner claims.
          (NOT v_map AND owner.assigned_instance_id IS NOT DISTINCT FROM p_instance_id)
          OR
          -- UNOWNED / ABANDONED PATH: partition-modulo selection for streams with no live owner.
          (
            CASE WHEN v_map THEN (v_all_mine OR (pe.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(pe.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
            AND (v_map OR NOT COALESCE(
              owner.assigned_instance_id != p_instance_id
              -- 317 (#2027): the owner counts while the one liveness rule calls it live.
              AND owner.assigned_instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l),
              FALSE))
          )
        )
        -- Ensure ordering - no earlier uncompleted events in same perspective
        -- 536: a scalar probe per row of the window (a NOT EXISTS here was planned as an anti join over every pending
        -- row of the queue).
        -- 923 (#2800): "earlier" is the stream's order: the stream version, a row without one (queued by an older
        -- instance) before every versioned row, and the id only between rows of one version. Ids derived inside a cascade
        -- sort by a hash, so an id never decides it alone. The pair is one range of idx_perspective_stream_probe (built
        -- after the migrations), whose key holds the version as COALESCE(stream_version, -1): versions start at 0.
        AND (
          SELECT 1 FROM __SCHEMA__.wh_perspective_events earlier
          WHERE earlier.stream_id = pe.stream_id
            AND (COALESCE(earlier.stream_version, -1), earlier.event_id) < (COALESCE(pe.stream_version, -1), pe.event_id)
            AND earlier.perspective_name = pe.perspective_name
            AND earlier.processed_at IS NULL
            AND (
              (earlier.instance_id IS NOT NULL AND earlier.lease_expiry > p_now)
              OR (earlier.scheduled_for > p_now)
            )
          LIMIT 1
        ) IS NULL
    ),
    -- Select up to p_max_streams distinct streams from claimable events
    -- 150: the most urgent streams first (the fold is the stream's most urgent claimable event), then the oldest.
    selected_streams AS (
      SELECT ce.stream_id
      FROM claimable_events ce
      GROUP BY ce.stream_id
      ORDER BY MIN(ce.priority), MIN(ce.event_id::TEXT)   -- no min(uuid); a v7 id orders chronologically as text
      LIMIT p_max_streams
    ),
    -- 140: lock the selected streams' rows with SKIP LOCKED before leasing them (issue #699), the
    -- shape claim_orphaned_inbox and claim_orphaned_outbox already use. A row another session holds
    -- is a row being completed or leased; waiting for it stalled the whole claim tick behind one
    -- commit batch. The lock is scoped to the selected streams, never the full eligible backlog.
    -- 157: full-stream capture reads the selected streams' rows through idx_perspective_event_order,
    -- not the window, so a stream still drains in one lease as before; the same ordering predicate
    -- keeps an event behind a leased or scheduled earlier one out of the claim.
    -- 160: the row bound has to be reached BEFORE the per-row work, not after it. Bounding only the
    -- final result still sorted every claimable row of every selected stream and ran the ordering
    -- probe below on each one, so leasing fell to a handful of rows a call while the poll still cost
    -- what the streams held: 8,352 blocks a call at depth against 1,523 shallow, for 6.7 rows leased.
    -- Each stream is walked separately instead, oldest first through idx_perspective_event_order,
    -- and stops at the bound on its own. Work is then bounded by the batch times the bound rather
    -- than by the depth of whatever streams the batch happened to select, and a deep stream can still
    -- contribute the whole bound rather than being rationed to one row a cycle (145, #714).
    candidate_events AS (
      SELECT c.event_work_id, ss.stream_id AS c_stream_id, c.walk_version, c.event_id
      FROM selected_streams ss
      CROSS JOIN LATERAL (
        SELECT pe.event_work_id, COALESCE(pe.stream_version, -1) AS walk_version, pe.event_id
        FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.stream_id = ss.stream_id
          AND (pe.instance_id IS NULL OR pe.lease_expiry < p_now)
          AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
          AND pe.processed_at IS NULL
          -- 536: the ordering probe as a scalar subquery, one index probe per row, as in the window above.
          -- 557 (#2523): written as COALESCE((SELECT FALSE ...), TRUE) rather than (SELECT 1 ...) IS NULL. The results
          -- are the same (true exactly when no earlier event blocks this one), but the planner prices them differently:
          -- an IS NULL test on a subquery is estimated to pass one row in two hundred, so the walk below looked as if it
          -- would never reach its row bound early, and for a stream it judged short (25 to 100 pending events here) it
          -- read the stream's whole pending tail, sorted it, and ran this probe on every row of it, each probe reading
          -- every earlier event: a cost of the depth squared, 8,561 blocks a claim at depth 50 against 1,428 at 200. A
          -- boolean expression is estimated to pass one row in two, so the bound is expected to stop the walk early and
          -- the walk is the ordered index scan of idx_perspective_stream_pending this CTE was written for, at every
          -- depth: the probe runs on the rows the bound takes and on the blocked rows before them, nothing more.
          -- 923 (#2800): the stream's order, as in the window's probe above.
          AND COALESCE((
            SELECT FALSE FROM __SCHEMA__.wh_perspective_events earlier
            WHERE earlier.stream_id = pe.stream_id
              AND (COALESCE(earlier.stream_version, -1), earlier.event_id) < (COALESCE(pe.stream_version, -1), pe.event_id)
              AND earlier.perspective_name = pe.perspective_name
              AND earlier.processed_at IS NULL
              AND (
                (earlier.instance_id IS NOT NULL AND earlier.lease_expiry > p_now)
                OR (earlier.scheduled_for > p_now)
              )
            LIMIT 1
          ), TRUE)
        -- 923 (#2800): walked in the stream's order, the ordered scan of idx_perspective_stream_order; each probe is a
        -- range of idx_perspective_stream_probe.
        ORDER BY COALESCE(pe.stream_version, -1), pe.event_id
        LIMIT COALESCE(p_max_rows, 2147483647)
      ) c
    ),
    -- 923 (#2800): the order the row bound cuts the candidates in. Each candidate is ranked by the newest id its stream's
    -- walk has reached up to and including it, so a stream's candidates rank in its own order (the rank never falls along
    -- the walk) and the bound takes a prefix of each stream, never a later event without an earlier one. Across streams it
    -- is still oldest first, as the cut by id was, because a v7 id records when the work was written. Computed over the
    -- candidates alone, which the bound already limits.
    candidate_order AS (
      SELECT ce.event_work_id,
             -- A v7 id's text sorts as the id does; byte order ("C") is enough for it, and cheaper than the database's.
             MAX(ce.event_id::TEXT COLLATE "C") OVER (
               PARTITION BY ce.c_stream_id ORDER BY ce.walk_version, ce.event_id ROWS UNBOUNDED PRECEDING) AS reached,
             ce.c_stream_id, ce.walk_version, ce.event_id
      FROM candidate_events ce
    ),
    locked AS (
      -- Oldest first across the selected streams, and stop at the row bound. 923 (#2800): the bound is applied to the
      -- candidates in candidate_order's rank, so a stream is captured from its head and never with a hole; ordering by
      -- the id itself took a later event of a cascade before an earlier one whenever its derived id sorted first. The cut
      -- is made before the lock, so the rows are still reached by key (a join to the ranked candidates was planned, as a
      -- generic plan, as a nested loop over both, the batch squared); a candidate another session holds is skipped and
      -- not replaced, and the next poll takes it. A stream deeper than the bound is captured over consecutive polls, which is what the
      -- inbox has done since 145; the drain is per stream with an unbounded channel and the re-offer
      -- hands the stream back each poll, so the remainder is picked up rather than stranded.
      -- Full-stream capture in one lease was never a correctness property, only the previous cost of
      -- not bounding this.
      -- 536: the candidates' rows by their key (the candidates as an index condition, never a join the planner may
      -- turn into a pass over the queue); a candidate's event_id is its row's.
      SELECT pe.event_work_id
      FROM __SCHEMA__.wh_perspective_events pe
      WHERE pe.event_work_id = ANY(ARRAY(
          SELECT co.event_work_id FROM candidate_order co
          ORDER BY co.reached, co.c_stream_id, co.walk_version, co.event_id
          LIMIT COALESCE(p_max_rows, 2147483647)))
        AND (pe.instance_id IS NULL OR pe.lease_expiry < p_now)
        AND pe.processed_at IS NULL
      FOR UPDATE OF pe SKIP LOCKED
    ),
    -- Claim the locked events for the selected streams, oldest first, up to the row bound (160).
    claimed AS (
      UPDATE __SCHEMA__.wh_perspective_events pe
      SET instance_id = p_instance_id,
          lease_expiry = p_lease_expiry,
          -- Phase H step 8 slice D: see claim_orphaned_inbox (mig 025). Single-source
          -- attempt counting; first claim → 1, every re-claim bumps; failures don't bump.
          attempts = pe.attempts + 1
      -- 536: by key, the locked rows as an index condition (an UPDATE ... FROM was planned as a pass over the queue).
      WHERE pe.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l))
      RETURNING pe.event_work_id AS c_event_work_id, pe.stream_id AS c_stream_id, pe.perspective_name AS c_perspective_name, pe.partition_number AS c_partition_number
    ),
    -- The stream ledger: one row per stream this call leased rows on. 202 (#1256): written in migration 200's
    -- one-pass shape (#1238), which this function lacked as the inbox did. Its refresh was a bare UPDATE ... FROM claimed, locking
    -- in whatever order the join produced, and the pin ran after it, so the statement took its ledger rows in two
    -- runs, the first not even sorted. Two claims that each refresh a stream the other pins then wait on each
    -- other, which a claim that sees no live peer (every heartbeat stale, no whizbang-<id> application name)
    -- reaches by taking over its peers' streams.
    --
    -- Every existing ledger row of the claimed streams is locked here first, whoever owns it, in stream_id order
    -- (172's rule 2). The refresh and the takeover then update rows this statement already holds and cannot wait,
    -- and streams with no row are inserted after the pass, in the same order. When the caller defers the ledger
    -- (claim_work), none of this runs and the caller writes it once for all its acquisitions.
    ledger_locked AS (
      SELECT ast.stream_id AS locked_stream_id,
             ast.assigned_instance_id AS locked_owner,
             ast.lease_expiry AS locked_lease_expiry
      -- 536: the claimed streams as an index condition on the ledger's key, never a join over the ledger.
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = ANY(ARRAY(
        SELECT DISTINCT c.c_stream_id FROM claimed c WHERE c.c_stream_id IS NOT NULL AND NOT p_ledger_deferred))
      ORDER BY ast.stream_id
      FOR UPDATE OF ast
    ),
    -- REFRESH: the streams this instance owns under a live lease, judged on the row as locked. Same write as
    -- before: last_activity_at and the lease move, the owner does not.
    refreshed AS (
      UPDATE __SCHEMA__.wh_active_streams ast
      SET last_activity_at = p_now,
          lease_expiry = p_lease_expiry
      -- 536: by key, as the lock pass found them.
      WHERE ast.stream_id = ANY(ARRAY(
        SELECT ll.locked_stream_id FROM ledger_locked ll
        WHERE ll.locked_owner = p_instance_id
          AND ll.locked_lease_expiry > p_now))
      RETURNING ast.stream_id AS refreshed_stream_id
    ),
    -- TAKEOVER: every other locked row, under the ownership rules the pin's ON CONFLICT branch applied (148),
    -- unchanged. Whoever the CASE leaves as owner holds the lease.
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
      -- 536: by key, as the lock pass found them.
      WHERE ast.stream_id = ANY(ARRAY(
        SELECT ll.locked_stream_id FROM ledger_locked ll
        -- Exactly the rows the refresh does not take. COALESCEd because a NULL owner or lease makes the
        -- refresh's test NULL, and NOT NULL would leave the row to neither path.
        WHERE NOT COALESCE(ll.locked_owner = p_instance_id AND ll.locked_lease_expiry > p_now, FALSE)))
      RETURNING ast.stream_id AS taken_stream_id
    ),
    -- PIN: the streams with no ledger row, inserted after the lock pass and in stream_id order, ON CONFLICT DO
    -- NOTHING. A row another session created since this statement's snapshot is left to it rather than locked
    -- here, out of order.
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
    SELECT c.c_event_work_id AS event_work_id, c.c_stream_id AS stream_id, c.c_perspective_name AS perspective_name,
           c.c_partition_number AS partition_number
    FROM claimed c;
  ELSE
  -- 923 (#2800): 566's query, unchanged, for the time between this migration and the build of the indexes above.
  RETURN QUERY
  -- 157: the window this poll chooses streams from, bounded by the batch. The most urgent
  -- claimable-looking events in (priority, event_id) order, walked from idx_perspective_event_urgency
  -- with an early stop, so the cost of choosing streams follows the batch and never the backlog.
  -- Aggregating every claimable event per poll, on every instance, was most of a saturated database's
  -- CPU under a bulk load. A stream whose head lies beyond the window is by definition less urgent
  -- than every stream selected from it, and a later poll sees it. Ownership and per-stream ordering
  -- are decided on the window below, and a selected stream is still captured in full.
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
  head AS (
    (-- 1121 (#2958, C7): the claimer's own intake (map mode), the first range of its owner-led urgency index.
    SELECT
       pe.event_work_id,
       pe.stream_id,
       pe.perspective_name,
       pe.event_id,
       pe.partition_number,
       pe.priority
     FROM __SCHEMA__.wh_perspective_events pe
     WHERE pe.instance_id IS NULL AND v_map AND v_intake AND pe.intake_owner = p_instance_id
       AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
       AND pe.processed_at IS NULL
       AND (p_idle_admitted OR pe.priority <= 399)  -- 1121 (Q10): see the ordered branch
     ORDER BY pe.priority, pe.event_id
     LIMIT GREATEST(p_max_streams, 1) * 8)
    UNION ALL
    (-- 1121 (C7): the events of no recorded owner (legacy mode, an older writer, a re-queue).
    SELECT
       pe.event_work_id,
       pe.stream_id,
       pe.perspective_name,
       pe.event_id,
       pe.partition_number,
       pe.priority
     FROM __SCHEMA__.wh_perspective_events pe
     WHERE pe.instance_id IS NULL AND (NOT v_intake OR pe.intake_owner IS NULL)
       AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
       AND pe.processed_at IS NULL
       AND (p_idle_admitted OR pe.priority <= 399)  -- 1121 (Q10): see the ordered branch
     ORDER BY pe.priority, pe.event_id
     LIMIT GREATEST(p_max_streams, 1) * 8)
    UNION ALL
    (-- 1121 (C7): the lapsed leases, earliest first (the lease-expiry index; the claimer's own, by its holder
     -- index, while the sweep runs, C6), as the inbox's and the outbox's expired lanes are read.
    SELECT
       pe.event_work_id,
       pe.stream_id,
       pe.perspective_name,
       pe.event_id,
       pe.partition_number,
       pe.priority
     FROM __SCHEMA__.wh_perspective_events pe
     WHERE pe.instance_id IS NOT NULL AND pe.lease_expiry < p_now
       AND (NOT v_own_lapsed_only OR pe.instance_id = p_instance_id)
       AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
       AND pe.processed_at IS NULL
       AND (p_idle_admitted OR pe.priority <= 399)  -- 1121 (Q10): see the ordered branch
     ORDER BY pe.lease_expiry
     LIMIT GREATEST(p_max_streams, 1) * 8)
  ),
  claimable_events AS (
    -- The events of the window this instance may claim (orphaned or unleased, owned or unowned).
    SELECT
      pe.event_work_id,
      pe.stream_id,
      pe.perspective_name,
      pe.event_id,
      pe.partition_number,
      pe.priority
    FROM head pe
    -- 536 (#2286): the stream's ledger row, one probe by its key (stream_id is the ledger's primary key, so this is
    -- the row both paths below read). Two EXISTS over the ledger were planned as a hashed pass over the whole ledger
    -- once a poll's window was large, so every claim of orphaned work read every stream the ledger held.
    LEFT JOIN LATERAL (
      SELECT ast.assigned_instance_id
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = pe.stream_id
        -- 566: the stored owner decides nothing in map mode, so the ledger is not read.
        AND NOT v_map
      LIMIT 1
    ) owner ON TRUE
    WHERE TRUE
      -- Phase H step 6 slice 2: stream ownership now combines wh_active_streams pinning
      -- (OWNER PATH: always wins) with partition-modulo load balancing for unowned streams
      -- (UNOWNED PATH: symmetric with claim_orphaned_outbox / _inbox).
      AND (
        -- OWNER PATH: wh_active_streams says this instance owns the stream. Always claim.
        -- 566 (#2555): legacy mode only. In map mode the stored owner wins nothing; the partition's owner claims.
        (NOT v_map AND owner.assigned_instance_id IS NOT DISTINCT FROM p_instance_id)
        OR
        -- UNOWNED / ABANDONED PATH: partition-modulo selection for streams with no live owner.
        (
          CASE WHEN v_map THEN (v_all_mine OR (pe.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp)) ELSE __SCHEMA__.wh_partition_in_share(pe.partition_number, p_instance_rank, p_active_instance_count, p_partition_owners) END
          AND (v_map OR NOT COALESCE(
            owner.assigned_instance_id != p_instance_id
            -- 317 (#2027): the owner counts while the one liveness rule calls it live.
            AND owner.assigned_instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l),
            FALSE))
        )
      )
      -- Ensure ordering - no earlier uncompleted events in same perspective
      -- 536: a scalar probe per row of the window (a NOT EXISTS here was planned as an anti join over every pending
      -- row of the queue).
      AND (
        SELECT 1 FROM __SCHEMA__.wh_perspective_events earlier
        WHERE earlier.stream_id = pe.stream_id
          AND earlier.perspective_name = pe.perspective_name
          AND earlier.event_id < pe.event_id
          AND (
            (earlier.instance_id IS NOT NULL AND earlier.lease_expiry > p_now)
            OR (earlier.scheduled_for > p_now)
          )
        LIMIT 1
      ) IS NULL
  ),
  -- Select up to p_max_streams distinct streams from claimable events
  -- 150: the most urgent streams first (the fold is the stream's most urgent claimable event), then the oldest.
  selected_streams AS (
    SELECT ce.stream_id
    FROM claimable_events ce
    GROUP BY ce.stream_id
    ORDER BY MIN(ce.priority), MIN(ce.event_id::TEXT)   -- no min(uuid); a v7 id orders chronologically as text
    LIMIT p_max_streams
  ),
  -- 140: lock the selected streams' rows with SKIP LOCKED before leasing them (issue #699), the
  -- shape claim_orphaned_inbox and claim_orphaned_outbox already use. A row another session holds
  -- is a row being completed or leased; waiting for it stalled the whole claim tick behind one
  -- commit batch. The lock is scoped to the selected streams, never the full eligible backlog.
  -- 157: full-stream capture reads the selected streams' rows through idx_perspective_event_order,
  -- not the window, so a stream still drains in one lease as before; the same ordering predicate
  -- keeps an event behind a leased or scheduled earlier one out of the claim.
  -- 160: the row bound has to be reached BEFORE the per-row work, not after it. Bounding only the
  -- final result still sorted every claimable row of every selected stream and ran the ordering
  -- probe below on each one, so leasing fell to a handful of rows a call while the poll still cost
  -- what the streams held: 8,352 blocks a call at depth against 1,523 shallow, for 6.7 rows leased.
  -- Each stream is walked separately instead, oldest first through idx_perspective_event_order,
  -- and stops at the bound on its own. Work is then bounded by the batch times the bound rather
  -- than by the depth of whatever streams the batch happened to select, and a deep stream can still
  -- contribute the whole bound rather than being rationed to one row a cycle (145, #714).
  candidate_events AS (
    SELECT c.event_work_id, c.event_id
    FROM selected_streams ss
    CROSS JOIN LATERAL (
      SELECT pe.event_work_id, pe.event_id
      FROM __SCHEMA__.wh_perspective_events pe
      WHERE pe.stream_id = ss.stream_id
        AND (pe.instance_id IS NULL OR pe.lease_expiry < p_now)
        AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
        AND pe.processed_at IS NULL
        -- 536: the ordering probe as a scalar subquery, one index probe per row, as in the window above.
        -- 557 (#2523): written as COALESCE((SELECT FALSE ...), TRUE) rather than (SELECT 1 ...) IS NULL. The results
        -- are the same (true exactly when no earlier event blocks this one), but the planner prices them differently:
        -- an IS NULL test on a subquery is estimated to pass one row in two hundred, so the walk below looked as if it
        -- would never reach its row bound early, and for a stream it judged short (25 to 100 pending events here) it
        -- read the stream's whole pending tail, sorted it, and ran this probe on every row of it, each probe reading
        -- every earlier event: a cost of the depth squared, 8,561 blocks a claim at depth 50 against 1,428 at 200. A
        -- boolean expression is estimated to pass one row in two, so the bound is expected to stop the walk early and
        -- the walk is the ordered index scan of idx_perspective_stream_pending this CTE was written for, at every
        -- depth: the probe runs on the rows the bound takes and on the blocked rows before them, nothing more.
        AND COALESCE((
          SELECT FALSE FROM __SCHEMA__.wh_perspective_events earlier
          WHERE earlier.stream_id = pe.stream_id
            AND earlier.perspective_name = pe.perspective_name
            AND earlier.event_id < pe.event_id
            AND (
              (earlier.instance_id IS NOT NULL AND earlier.lease_expiry > p_now)
              OR (earlier.scheduled_for > p_now)
            )
          LIMIT 1
        ), TRUE)
      ORDER BY pe.event_id
      LIMIT COALESCE(p_max_rows, 2147483647)
    ) c
  ),
  locked AS (
    -- Oldest first across the selected streams, and stop at the row bound. event_id is a v7 id, so
    -- this is arrival order, and per-stream order falls out of it: an event is only reached after
    -- every earlier event of its own stream, so a stream is captured from its head and never with a
    -- hole. A stream deeper than the bound is captured over consecutive polls, which is what the
    -- inbox has done since 145; the drain is per stream with an unbounded channel and the re-offer
    -- hands the stream back each poll, so the remainder is picked up rather than stranded.
    -- Full-stream capture in one lease was never a correctness property, only the previous cost of
    -- not bounding this.
    -- 536: the candidates' rows by their key (the candidates as an index condition, never a join the planner may
    -- turn into a pass over the queue); a candidate's event_id is its row's.
    SELECT pe.event_work_id
    FROM __SCHEMA__.wh_perspective_events pe
    WHERE pe.event_work_id = ANY(ARRAY(SELECT ce.event_work_id FROM candidate_events ce))
      AND (pe.instance_id IS NULL OR pe.lease_expiry < p_now)
      AND pe.processed_at IS NULL
    ORDER BY pe.event_id
    LIMIT COALESCE(p_max_rows, 2147483647)
    FOR UPDATE OF pe SKIP LOCKED
  ),
  -- Claim the locked events for the selected streams, oldest first, up to the row bound (160).
  claimed AS (
    UPDATE __SCHEMA__.wh_perspective_events pe
    SET instance_id = p_instance_id,
        lease_expiry = p_lease_expiry,
        -- Phase H step 8 slice D: see claim_orphaned_inbox (mig 025). Single-source
        -- attempt counting; first claim → 1, every re-claim bumps; failures don't bump.
        attempts = pe.attempts + 1
    -- 536: by key, the locked rows as an index condition (an UPDATE ... FROM was planned as a pass over the queue).
    WHERE pe.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l))
    RETURNING pe.event_work_id AS c_event_work_id, pe.stream_id AS c_stream_id, pe.perspective_name AS c_perspective_name, pe.partition_number AS c_partition_number
  ),
  -- The stream ledger: one row per stream this call leased rows on. 202 (#1256): written in migration 200's
  -- one-pass shape (#1238), which this function lacked as the inbox did. Its refresh was a bare UPDATE ... FROM claimed, locking
  -- in whatever order the join produced, and the pin ran after it, so the statement took its ledger rows in two
  -- runs, the first not even sorted. Two claims that each refresh a stream the other pins then wait on each
  -- other, which a claim that sees no live peer (every heartbeat stale, no whizbang-<id> application name)
  -- reaches by taking over its peers' streams.
  --
  -- Every existing ledger row of the claimed streams is locked here first, whoever owns it, in stream_id order
  -- (172's rule 2). The refresh and the takeover then update rows this statement already holds and cannot wait,
  -- and streams with no row are inserted after the pass, in the same order. When the caller defers the ledger
  -- (claim_work), none of this runs and the caller writes it once for all its acquisitions.
  ledger_locked AS (
    SELECT ast.stream_id AS locked_stream_id,
           ast.assigned_instance_id AS locked_owner,
           ast.lease_expiry AS locked_lease_expiry
    -- 536: the claimed streams as an index condition on the ledger's key, never a join over the ledger.
    FROM __SCHEMA__.wh_active_streams ast
    WHERE ast.stream_id = ANY(ARRAY(
      SELECT DISTINCT c.c_stream_id FROM claimed c WHERE c.c_stream_id IS NOT NULL AND NOT p_ledger_deferred))
    ORDER BY ast.stream_id
    FOR UPDATE OF ast
  ),
  -- REFRESH: the streams this instance owns under a live lease, judged on the row as locked. Same write as
  -- before: last_activity_at and the lease move, the owner does not.
  refreshed AS (
    UPDATE __SCHEMA__.wh_active_streams ast
    SET last_activity_at = p_now,
        lease_expiry = p_lease_expiry
    -- 536: by key, as the lock pass found them.
    WHERE ast.stream_id = ANY(ARRAY(
      SELECT ll.locked_stream_id FROM ledger_locked ll
      WHERE ll.locked_owner = p_instance_id
        AND ll.locked_lease_expiry > p_now))
    RETURNING ast.stream_id AS refreshed_stream_id
  ),
  -- TAKEOVER: every other locked row, under the ownership rules the pin's ON CONFLICT branch applied (148),
  -- unchanged. Whoever the CASE leaves as owner holds the lease.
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
    -- 536: by key, as the lock pass found them.
    WHERE ast.stream_id = ANY(ARRAY(
      SELECT ll.locked_stream_id FROM ledger_locked ll
      -- Exactly the rows the refresh does not take. COALESCEd because a NULL owner or lease makes the
      -- refresh's test NULL, and NOT NULL would leave the row to neither path.
      WHERE NOT COALESCE(ll.locked_owner = p_instance_id AND ll.locked_lease_expiry > p_now, FALSE)))
    RETURNING ast.stream_id AS taken_stream_id
  ),
  -- PIN: the streams with no ledger row, inserted after the lock pass and in stream_id order, ON CONFLICT DO
  -- NOTHING. A row another session created since this statement's snapshot is left to it rather than locked
  -- here, out of order.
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
  SELECT c.c_event_work_id AS event_work_id, c.c_stream_id AS stream_id, c.c_perspective_name AS perspective_name,
         c.c_partition_number AS partition_number
  FROM claimed c;
  END IF;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.claim_orphaned_perspective_events(UUID, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, INTEGER, INTEGER, INTEGER, BOOLEAN, SMALLINT[], BOOLEAN) IS
  '1121 (#2958, C7): the window reads the claimer''s own intake (intake_owner, map mode) and events of no recorded owner, never another owner''s, each in urgency order, and the lapsed leases by expiry. '
  '1121 (#2958, Q10): p_idle_admitted = FALSE acquires no idle-band event (priority above 399), as the inbox withholds the band (167, 170). '
  '1121 (#2958): in map mode a claimer that owns every partition (_wh_i_own_every_partition) reads no ownership set, and '
  'while the safety sweep runs (wh_lapsed_lease_sweep_is_fresh) its expired-lease window reads only its own lapsed leases. '
  'Acquires unowned/abandoned pending perspective events for an instance, by stream (027 ownership, 140 per-stream gate, 148 stream leases). 150: the streams with the most urgent claimable event are selected first, oldest first within a priority. 160: bounded by ROWS as well as by streams -- it used to take a batch of streams and lease every pending event of each, so one call cost whatever a consumer''s streams happened to hold; a stream deeper than the bound is now captured from its head over consecutive polls. 202: the stream ledger is '
  'written in one stream_id pass (lock every existing row first, then refresh, take over, and insert new streams), and '
  'p_ledger_deferred leaves it to the caller (claim_work), each row carrying its partition number for that write. '
  '536 (#2286): the window''s ownership and ordering tests are one probe per window row, and the lock, the lease and the '
  'ledger pass reach their rows by key, so an acquisition reads in proportion to what it leases, never the queue or '
  'the ledger. 557 (#2523): the per-stream walk''s ordering probe is a boolean the planner expects to pass, so each '
  'selected stream is walked in event order and stops at the row bound at every depth, never read whole and sorted. 566 (#2554, #2555): with the service''s switch on (wh_partition_ownership_by_map), decided through wh_i_own alone. '
  '923 (#2800): a stream''s work is ordered and blocked by its stream version (a row without one first), the id only as the '
  'last tie-break, and the row bound takes a prefix of each stream; until idx_perspective_stream_order and '
  'idx_perspective_stream_probe are valid, 566''s query runs unchanged.';
