-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1712_APerspectiveClaimLocksItsRowsInOnePass.sql
-- Date: 2026-12-26
-- Description: The perspective claim takes its rows in one ordered pass (#3003), and a stream's perspective leases them only
--              up to the first one another session holds (#3325).
--
--              The claim's ordering probes hold back an event behind an earlier one that is leased or scheduled. They read
--              the committed state, so an earlier event another session holds locked, being leased or completed or failed at
--              that moment, blocked nothing: the lock pass skipped it and the events behind it were leased. Two instances
--              then held one stream and perspective at once. The second applied the later events first, and the cursor had to
--              be rewound for the earlier one: the read model was put right by a replay, not kept in order.
--
--                claim_orphaned_perspective_events  copied from its last word (1461), with the delta, in both its queries
--                                       (with the stream-order indexes built, and without them):
--                                       - the batch is cut by read, then locked in (stream_id, perspective_name, event_id)
--                                         order, SKIP LOCKED, before it is written;
--                                       - a stream's perspective leases only the rows before its first one the pass did not
--                                         take. Its other perspectives are unaffected;
--                                       - a failed row scheduled for 'infinity' holds nothing back, as in the outbox (1692)
--                                         and the inbox (1711). A row merely scheduled for later still does, as before
--                                         (923): a replay scheduled at a stream's head is meant to go first.
--
--              The perspective worker's own read (get_stream_events_with_origin_order) still leases whatever is claimable on
--              the streams it is handed. A stream is handed to it by this claim, and if it does pass over a held event, the
--              completion finds that event pending below the cursor and flags the rewind.
--
--              Lock order: that of every waiting writer of wh_perspective_events (1710).
--
--              Cost: no write, statement or round trip added; the lock pass finds each row by its key, as before.
--
-- Reversal: reversible (the down file restores 1461's definition verbatim)
-- Dependencies: 1461 (claim_orphaned_perspective_events), 923 (the stream's order), 1692 (the parked row), 1710
-- Objects: claim_orphaned_perspective_events
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- claim_orphaned_perspective_events: copied from its last word (1461), with the 1712 delta: the batch is cut by read
-- and locked in one pass, and a stream's perspective leases only a prefix of it.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('claim_orphaned_perspective_events');

-- <docs>fundamentals/work-coordinator/claim-loop</docs>
-- <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveClaimStreamOrderSqlTests.cs</tests>
-- <docs>operations/infrastructure/migrations#indexes-built-after-the-migrations</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Performance/ClaimPollPerCallCostScenarioTests.cs:ClaimPollPerCallCost_WithoutTheStreamOrderIndexes_FollowsDepthLinearlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Performance/ClaimPollPerCallCostScenarioTests.cs:ClaimPollPerCallCost_DoesNotFollowStreamDepth_ReportAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveClaimStreamOrderSqlTests.cs:WithoutTheProbeIndex_AnEventBehindALeasedEarlierVersion_IsNotClaimed_ThoughItsIdSortsFirstAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveClaimStreamOrderSqlTests.cs:TheQueryTheIndexedClaimRuns_Is1231sStreamOrderQuery_TokenForTokenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveClaimStreamOrderSqlTests.cs:WithTheIndexesBuilt_TheClaimReadsWhat1231Read_AndRaisesNoNoticeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveClaimIndexNoticesTests.cs:AClaimWithoutTheIndexes_IsCountedEachTime_AndWarnedOnceAsync</tests>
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
-- <docs>fundamentals/work-coordinator/claim-loop#an-owner-renews-the-leases-it-let-run-out</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimOrphanedAttemptsIncrementSqlTests.cs:ClaimOrphanedPerspectiveEvents_ItsOwnLapsedLease_IsRetakenWithoutAnotherAttemptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimOrphanedAttemptsIncrementSqlTests.cs:ClaimOrphanedPerspectiveEvents_LeaseExpiredOnOtherInstance_BumpsAttemptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimMapModeExpiredLeaseSqlTests.cs:WhileTheSweepRuns_TheClaimersOwnLapsedLease_IsStillTaken_ChargedAndStampedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:ClaimOrphanedPerspectiveEvents_LocksItsBatchInOneCanonicalPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:ClaimOrphanedPerspectiveEvents_BeforeItsIndexesAreBuilt_LocksItsBatchInOneCanonicalPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:ClaimWork_ThePerspectiveAcquisition_LocksInOneCanonicalPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:ClaimOrphanedPerspectiveEvents_OnADeepStream_TheLockPassProbesThePrimaryKey_NotTheBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:Claim_ARowAnotherSessionHolds_IsSkippedNotWaitedOnNotReplaced_AndTakenOnALaterClaimAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:Claim_APairWhoseEarlierEventAnotherSessionHolds_LeasesNothingPastItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:TwoInstances_WhileOneHoldsAPairsFirstEvent_TheOtherIsLeasedNothingBehindItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:Claim_AHeldEventOfOnePerspective_DoesNotStopTheStreamsOtherPerspectiveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:Claim_AHeldEarlierEvent_OnceReleased_ThePairMovesFromIt_InOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:TwoClaimsInFlight_NeverLeaseARowTwice_AndNothingIsStrandedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveClaimStreamOrderSqlTests.cs:AnAppliedEarlierRow_DoesNotBlock_EvenWithItsLeaseStillLiveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveClaimStreamOrderSqlTests.cs:ARowParkedForGood_HoldsBackNothing_AndARetryOnItsWayHoldsItsStreamAsync</tests>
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
  -- 923 (#2800): the stream-order query is served by two indexes built concurrently after the migrations
  -- (ConcurrentIndexBuild). 1430 (#3155): it runs whether or not they are valid, so a stream's work is claimed in one
  -- order, always. Until 1430 a missing or invalid index switched the claim to 566's query, which ordered a stream by id:
  -- a build that failed reverted claims to id order, and a derived-id event (#2274) at a later version was claimed ahead
  -- of the one before it. 1461 (#3155): without the indexes the same order is decided by a query of its own (the ELSE
  -- branch), which reads each examined stream once instead of probing it per row; 1430's single query, run without them,
  -- probed the perspective's rows on the stream for every row it walked, at the depth times the rows walked. It is
  -- reported: the claim raises a notice the coordinator counts on every such claim and warns about the first time
  -- (whizbang.perspective_claim_unindexed). The check is two catalog lookups, kept per session once both are valid, as
  -- before.
  IF NOT v_ordered THEN
    RAISE NOTICE 'whizbang.perspective_claim_unindexed=true';
  END IF;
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
              -- 1712: a row parked for good (Failed, scheduled for 'infinity') never comes due, so nothing waits for it.
              OR (earlier.scheduled_for > p_now AND NOT ((earlier.status & 32768) <> 0 AND earlier.scheduled_for = 'infinity'::TIMESTAMPTZ))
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
      SELECT c.event_work_id, ss.stream_id AS c_stream_id, c.c_perspective_name, c.walk_version, c.event_id
      FROM selected_streams ss
      CROSS JOIN LATERAL (
        SELECT pe.event_work_id, pe.perspective_name AS c_perspective_name, COALESCE(pe.stream_version, -1) AS walk_version, pe.event_id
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
                OR (earlier.scheduled_for > p_now AND NOT ((earlier.status & 32768) <> 0 AND earlier.scheduled_for = 'infinity'::TIMESTAMPTZ))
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
             ce.c_stream_id, ce.c_perspective_name, ce.walk_version, ce.event_id
      FROM candidate_events ce
    ),
    -- Oldest first across the selected streams, and stop at the row bound. 923 (#2800): the bound is applied to the
    -- candidates in candidate_order's rank, so a stream is captured from its head and never with a hole; ordering by
    -- the id itself took a later event of a cascade before an earlier one whenever its derived id sorted first. A stream
    -- deeper than the bound is captured over consecutive polls, which is what the inbox has done since 145; the drain is
    -- per stream with an unbounded channel and the re-offer hands the stream back each poll, so the remainder is picked up
    -- rather than stranded. Full-stream capture in one lease was never a correctness property, only the previous cost of
    -- not bounding this.
    -- 1712 (#3003): the batch is cut by READ, and then locked.
    cut AS MATERIALIZED (
      SELECT co.event_work_id, co.c_stream_id, co.c_perspective_name, co.walk_version, co.event_id
      FROM candidate_order co
      ORDER BY co.reached, co.c_stream_id, co.walk_version, co.event_id
      LIMIT COALESCE(p_max_rows, 2147483647)
    ),
    -- 1712 (#3003): THE lock pass, in (stream_id, perspective_name, event_id) order, the one order every waiting writer of
    -- wh_perspective_events locks in. It took its rows in whatever order they were found by key, so a claim that waited
    -- (SKIP LOCKED can: 1340 says when) was half of a cycle with any of them; in the one order such a wait closes none. A
    -- candidate another session holds is skipped and not replaced; the next poll takes it.
    -- 536: the candidates' rows by their key, one probe a row, never a join the planner may turn into a pass over the
    -- queue; the keys to sort on are the candidates' own.
    lock_keys AS MATERIALIZED (
      SELECT array_agg(c.event_work_id) AS ids, array_agg(c.c_stream_id) AS streams,
             array_agg(c.c_perspective_name) AS names, array_agg(c.event_id) AS events
      FROM cut c
    ),
    acquired AS MATERIALIZED (
      SELECT pe.event_work_id AS acquired_event_work_id
      -- The arrays are read by subquery, not joined in: FOR UPDATE keeps a copy of every joined relation's row beside each row
      -- it locks, and a copy of the arrays with every row is the batch squared.
      FROM unnest((SELECT k.ids FROM lock_keys k), (SELECT k.streams FROM lock_keys k), (SELECT k.names FROM lock_keys k),
                  (SELECT k.events FROM lock_keys k)) AS u(event_work_id, stream_id, perspective_name, event_id)
      JOIN __SCHEMA__.wh_perspective_events pe ON pe.event_work_id = u.event_work_id
      WHERE (pe.instance_id IS NULL OR pe.lease_expiry < p_now)
        AND pe.processed_at IS NULL
      ORDER BY u.stream_id, u.perspective_name, u.event_id
      FOR UPDATE OF pe SKIP LOCKED
    ),
    -- 1712 (#3325): a stream's perspective ends at its first row the pass did not take. That row is in another session's
    -- hands: the rows behind it were leased all the same, so two instances held one stream and perspective at once, and the
    -- later events were applied first and the cursor rewound for the earlier one. A row locked here and not leased is held
    -- until the claim commits and never written.
    -- The membership test is a hashed subquery, never a join: before the queue has statistics the planner takes both sides
    -- for a handful of rows and joins them row by row, the batch squared.
    locked AS MATERIALIZED (
      SELECT g.event_work_id
      FROM (
        SELECT t.event_work_id,
               bool_and(t.taken) OVER (
                 PARTITION BY t.c_stream_id, t.c_perspective_name ORDER BY t.walk_version, t.event_id
                 ROWS UNBOUNDED PRECEDING) AS prefix_taken
        FROM (
          SELECT c.*, c.event_work_id IN (SELECT a.acquired_event_work_id FROM acquired a) AS taken
          FROM cut c
        ) t
      ) g
      WHERE g.prefix_taken
    ),
    -- Claim the locked events for the selected streams, oldest first, up to the row bound (160).
    claimed AS (
      UPDATE __SCHEMA__.wh_perspective_events pe
      SET instance_id = p_instance_id,
          lease_expiry = p_lease_expiry,
          -- Phase H step 8 slice D: see claim_orphaned_inbox (mig 025). Single-source
          -- attempt counting; first claim → 1, every re-claim bumps; failures don't bump.
          -- 1231 (#3008, F5, the owner's decision of 2026-12-09): a row the claimer itself still holds (its own lease
          -- that lapsed while the row waited behind its batch) is re-taken without another attempt. The lapse was the
          -- holder's, not the row's: charging it bumped attempts on rows that never failed (attempts 5 to 9 with failures
          -- 0). A lapse never dead-letters (#700); a row another holder or no holder leased is charged as before. Read
          -- from the row this UPDATE already writes: no read and no write added.
          attempts = pe.attempts + CASE WHEN pe.instance_id = p_instance_id THEN 0 ELSE 1 END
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
    -- 1461 (#3155): the same order, with each blocker decided once per (stream, perspective) and each selected stream read
    -- once, so its cost follows the depth of the streams it examines linearly. The notice above says the indexes are
    -- missing, as 1430's does.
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
    -- 1461 (#3155): without the stream-order indexes, whether an earlier event of a window row's perspective blocks it is
    -- decided once per (stream, perspective) of the window, not once per row: the pair's earliest pending event, in the
    -- stream's order, that is leased under a live lease or scheduled later. One read of the pair's pending rows (by the
    -- stream and perspective prefix of uq_perspective_event), where the per-row probe read them once for every window row.
    window_pairs AS MATERIALIZED (
      SELECT DISTINCT h.stream_id AS w_stream_id, h.perspective_name AS w_perspective_name FROM head h
    ),
    window_blockers AS MATERIALIZED (
      SELECT wp.w_stream_id, wp.w_perspective_name, b.blocker_version, b.blocker_id
      FROM window_pairs wp
      CROSS JOIN LATERAL (
        SELECT COALESCE(e.stream_version, -1) AS blocker_version, e.event_id AS blocker_id
        FROM __SCHEMA__.wh_perspective_events e
        WHERE e.stream_id = wp.w_stream_id
          AND e.perspective_name = wp.w_perspective_name
          AND e.processed_at IS NULL
          AND (
            (e.instance_id IS NOT NULL AND e.lease_expiry > p_now)
            -- 1712: a row parked for good (Failed, scheduled for 'infinity') never comes due, so nothing waits for it.
            OR (e.scheduled_for > p_now AND NOT ((e.status & 32768) <> 0 AND e.scheduled_for = 'infinity'::TIMESTAMPTZ))
          )
        ORDER BY COALESCE(e.stream_version, -1), e.event_id
        LIMIT 1
      ) b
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
        -- 1461 (#3155): the pair's blocker, decided once above, comes before this row in the stream's order.
        AND NOT EXISTS (
          SELECT 1 FROM window_blockers wb
          WHERE wb.w_stream_id = pe.stream_id
            AND wb.w_perspective_name = pe.perspective_name
            AND (wb.blocker_version, wb.blocker_id) < (COALESCE(pe.stream_version, -1), pe.event_id)
        )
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
    -- 1461 (#3155): without the stream-order indexes, each selected stream's pending rows are read once (the stream_id prefix
    -- of an index on the stream), and the walk is decided over them in memory: a row is a candidate when it is takeable and
    -- no blocker of its perspective (the earliest pending event of the perspective on the stream, in the stream's order,
    -- leased under a live lease or scheduled later) comes before it, and the bound takes each stream's first candidates in
    -- the stream's order. The same candidates as the per-row walk, which read the perspective's rows on the stream again for
    -- every row it walked.
    selected_rows AS MATERIALIZED (
      SELECT sr.event_work_id, ss.stream_id AS s_stream_id, sr.perspective_name AS s_perspective_name,
             COALESCE(sr.stream_version, -1) AS walk_version, sr.event_id,
             ((sr.instance_id IS NOT NULL AND sr.lease_expiry > p_now) 
               OR (sr.scheduled_for > p_now AND NOT ((sr.status & 32768) <> 0 AND sr.scheduled_for = 'infinity'::TIMESTAMPTZ))) IS TRUE AS blocking,
             ((sr.instance_id IS NULL OR sr.lease_expiry < p_now) AND (sr.scheduled_for IS NULL OR sr.scheduled_for <= p_now))
               IS TRUE AS takeable
      FROM selected_streams ss
      CROSS JOIN LATERAL (
        SELECT pe.event_work_id, pe.perspective_name, pe.stream_version, pe.event_id, pe.instance_id, pe.lease_expiry,
               pe.scheduled_for, pe.status
        FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.stream_id = ss.stream_id
          AND pe.processed_at IS NULL
        OFFSET 0
      ) sr
    ),
    stream_blockers AS (
      SELECT DISTINCT ON (r.s_stream_id, r.s_perspective_name)
             r.s_stream_id, r.s_perspective_name, r.walk_version AS blocker_version, r.event_id AS blocker_id
      FROM selected_rows r
      WHERE r.blocking
      ORDER BY r.s_stream_id, r.s_perspective_name, r.walk_version, r.event_id
    ),
    candidate_events AS (
      SELECT w.event_work_id, w.c_stream_id, w.c_perspective_name, w.walk_version, w.event_id
      FROM (
        SELECT r.event_work_id, r.s_stream_id AS c_stream_id, r.s_perspective_name AS c_perspective_name, r.walk_version, r.event_id,
               row_number() OVER (PARTITION BY r.s_stream_id ORDER BY r.walk_version, r.event_id) AS walked
        FROM selected_rows r
        LEFT JOIN stream_blockers sb
          ON sb.s_stream_id = r.s_stream_id AND sb.s_perspective_name = r.s_perspective_name
        WHERE r.takeable
          AND (sb.s_stream_id IS NULL OR (r.walk_version, r.event_id) < (sb.blocker_version, sb.blocker_id))
      ) w
      WHERE w.walked <= COALESCE(p_max_rows, 2147483647)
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
             ce.c_stream_id, ce.c_perspective_name, ce.walk_version, ce.event_id
      FROM candidate_events ce
    ),
    -- Oldest first across the selected streams, and stop at the row bound. 923 (#2800): the bound is applied to the
    -- candidates in candidate_order's rank, so a stream is captured from its head and never with a hole; ordering by
    -- the id itself took a later event of a cascade before an earlier one whenever its derived id sorted first. A stream
    -- deeper than the bound is captured over consecutive polls, which is what the inbox has done since 145; the drain is
    -- per stream with an unbounded channel and the re-offer hands the stream back each poll, so the remainder is picked up
    -- rather than stranded. Full-stream capture in one lease was never a correctness property, only the previous cost of
    -- not bounding this.
    -- 1712 (#3003): the batch is cut by READ, and then locked.
    cut AS MATERIALIZED (
      SELECT co.event_work_id, co.c_stream_id, co.c_perspective_name, co.walk_version, co.event_id
      FROM candidate_order co
      ORDER BY co.reached, co.c_stream_id, co.walk_version, co.event_id
      LIMIT COALESCE(p_max_rows, 2147483647)
    ),
    -- 1712 (#3003): THE lock pass, in (stream_id, perspective_name, event_id) order, the one order every waiting writer of
    -- wh_perspective_events locks in. It took its rows in whatever order they were found by key, so a claim that waited
    -- (SKIP LOCKED can: 1340 says when) was half of a cycle with any of them; in the one order such a wait closes none. A
    -- candidate another session holds is skipped and not replaced; the next poll takes it.
    -- 536: the candidates' rows by their key, one probe a row, never a join the planner may turn into a pass over the
    -- queue; the keys to sort on are the candidates' own.
    lock_keys AS MATERIALIZED (
      SELECT array_agg(c.event_work_id) AS ids, array_agg(c.c_stream_id) AS streams,
             array_agg(c.c_perspective_name) AS names, array_agg(c.event_id) AS events
      FROM cut c
    ),
    acquired AS MATERIALIZED (
      SELECT pe.event_work_id AS acquired_event_work_id
      -- The arrays are read by subquery, not joined in: FOR UPDATE keeps a copy of every joined relation's row beside each row
      -- it locks, and a copy of the arrays with every row is the batch squared.
      FROM unnest((SELECT k.ids FROM lock_keys k), (SELECT k.streams FROM lock_keys k), (SELECT k.names FROM lock_keys k),
                  (SELECT k.events FROM lock_keys k)) AS u(event_work_id, stream_id, perspective_name, event_id)
      JOIN __SCHEMA__.wh_perspective_events pe ON pe.event_work_id = u.event_work_id
      WHERE (pe.instance_id IS NULL OR pe.lease_expiry < p_now)
        AND pe.processed_at IS NULL
      ORDER BY u.stream_id, u.perspective_name, u.event_id
      FOR UPDATE OF pe SKIP LOCKED
    ),
    -- 1712 (#3325): a stream's perspective ends at its first row the pass did not take. That row is in another session's
    -- hands: the rows behind it were leased all the same, so two instances held one stream and perspective at once, and the
    -- later events were applied first and the cursor rewound for the earlier one. A row locked here and not leased is held
    -- until the claim commits and never written.
    -- The membership test is a hashed subquery, never a join: before the queue has statistics the planner takes both sides
    -- for a handful of rows and joins them row by row, the batch squared.
    locked AS MATERIALIZED (
      SELECT g.event_work_id
      FROM (
        SELECT t.event_work_id,
               bool_and(t.taken) OVER (
                 PARTITION BY t.c_stream_id, t.c_perspective_name ORDER BY t.walk_version, t.event_id
                 ROWS UNBOUNDED PRECEDING) AS prefix_taken
        FROM (
          SELECT c.*, c.event_work_id IN (SELECT a.acquired_event_work_id FROM acquired a) AS taken
          FROM cut c
        ) t
      ) g
      WHERE g.prefix_taken
    ),
    -- Claim the locked events for the selected streams, oldest first, up to the row bound (160).
    claimed AS (
      UPDATE __SCHEMA__.wh_perspective_events pe
      SET instance_id = p_instance_id,
          lease_expiry = p_lease_expiry,
          -- Phase H step 8 slice D: see claim_orphaned_inbox (mig 025). Single-source
          -- attempt counting; first claim → 1, every re-claim bumps; failures don't bump.
          -- 1231 (#3008, F5, the owner's decision of 2026-12-09): a row the claimer itself still holds (its own lease
          -- that lapsed while the row waited behind its batch) is re-taken without another attempt. The lapse was the
          -- holder's, not the row's: charging it bumped attempts on rows that never failed (attempts 5 to 9 with failures
          -- 0). A lapse never dead-letters (#700); a row another holder or no holder leased is charged as before. Read
          -- from the row this UPDATE already writes: no read and no write added.
          attempts = pe.attempts + CASE WHEN pe.instance_id = p_instance_id THEN 0 ELSE 1 END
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
  '1712 (#3003, #3325): the batch is locked in one (stream_id, perspective_name, event_id) pass, and a stream''s perspective leases it only up to the first row another session holds; a row parked for good holds nothing back. '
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
  'last tie-break, and the row bound takes a prefix of each stream, served by idx_perspective_stream_order and '
  'idx_perspective_stream_probe once they are built. 1231 (#3008): a row the claimer itself still holds '
  '(its own lapsed lease) is re-taken without another attempt; any other re-take is charged as before. 1430 (#3155): '
  'one order whatever the indexes, and the claim raises the notice whizbang.perspective_claim_unindexed=true without '
  'them. 1461 (#3155): with the indexes valid, 1231''s stream-order query, unchanged; without them, the same order by a '
  'query that decides each blocker once per (stream, perspective) and reads each selected stream once, so its cost '
  'follows the depth of the streams it examines linearly, never the depth times the rows walked.';
