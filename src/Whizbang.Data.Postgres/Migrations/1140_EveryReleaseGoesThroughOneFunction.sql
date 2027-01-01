-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1140_EveryReleaseGoesThroughOneFunction.sql
-- Date: 2026-12-08
-- Description: Leases are released from one place, and a slow safety sweep recovers the ones a release missed (#2958,
--              round 6 C6).
--
--              * wh_release_holder_leases(holder, partitions or all, refund, stamp, expired_before, ring): 571's
--                _wh_release_partition_leases generalized, and the only statement that hands a holder's leases back.
--                Every whole-holder release calls it: the reap (cleanup_stale_instances) and the graceful
--                deregistration (deregister_instance), which keep the attempts spent; the handover acknowledgement,
--                which refunds them; and the deadline sweep, which keeps them. It keeps 571's filters and lock order on
--                every path (the outbox in stream, created, id order), and adds three things:
--                  - a refund back to no claim un-records the derivation scheme the refunded claim stamped, as 740
--                    (#2633) made release_unstarted_leases and release_unprocessed_inbox do; the acknowledgement did not;
--                  - a caller that keeps the attempt stamps 740's LeaseExpired diagnostic on an inbox row whose lease
--                    had run out, with the predicate and the words the claim's lapsed-lease branch uses, so a row
--                    released here and claimed again carries what a row reclaimed by that branch carries;
--                  - one queued doorbell ('orphan', a wake with no payload) for each live instance that may now claim
--                    what was released: the owner of each named partition (after a flip, its new owner), or for a
--                    whole holder the owner of each released row's partition (in legacy mode, the live rank a doorbell
--                    targets when the owner is not live); never the holder. The reap passes no ring: it already wakes
--                    every live instance.
--              * wh_release_lapsed_leases(grace): the safety sweep. In map mode it releases, through the one function,
--                each lease that ran out more than the grace ago on a partition its holder does not own: what a skipped
--                or failed release left behind, or a stalled holder's rows on a partition that moved. A holder's lapsed
--                lease on a partition it owns is left alone: only it may claim the row, and its own claim renews it
--                without an attempt (462). Legacy mode releases nothing: every claim still reads every lapsed lease.
--                Every call records that it ran (wh_settings 'lapsed_lease_sweep_at' and its grace), whatever it found.
--                The maintenance worker calls it on every tick of the maintainer, ahead of the idle gate, with the
--                maintenance interval as the grace.
--              * wh_lapsed_lease_sweep_is_fresh(): whether a sweep ran within two of its graces. A claim may leave other
--                holders' lapsed leases to the sweep only while this is true, so with no sweep (an older maintainer, a
--                maintainer that stopped) every lapsed lease is still reclaimed per poll, as before.
--              * record_heartbeat: 363's definition, its comment corrected: no MaintenanceWorker runs
--                cleanup_stale_instances (process_work_batch, 029, did); the heartbeat is the only reaper.
--              * _wh_release_partition_leases is dropped: its two callers call the one function.
--
--              Rolling deploy: every signature an older binary calls is unchanged; it gets the stamp, the refund rule and
--              the doorbells through them. An older driver does not ring after these calls; what they queue is rung by
--              the next ring from any instance, and the claim poll is beneath every ring. An older maintainer does not
--              sweep, so wh_lapsed_lease_sweep_is_fresh() stays false until a newer one does.
--
--              Cost: nothing on a hot path. A release adds one read of the ownership rows of what it released, to ring.
--              The sweep runs once per maintenance interval on one instance: one range read of each queue's
--              lease-expiry index up to the cutoff, and one settings upsert.
--
-- Reversal: reversible (the down file restores each function's previous last word and _wh_release_partition_leases,
--           and drops the three new functions and the settings rows)
-- Dependencies: 571 (_wh_release_partition_leases), 610 (wh_acknowledge_handover, wh_complete_expired_handovers),
--               463 (cleanup_stale_instances, deregister_instance), 363 (record_heartbeat), 740 (the stamp, the refund
--               rule), 1050 (_queue_doorbell), 565 (wh_partition_ownership, wh_partition_ownership_by_map), 316
--               (wh_live_instance_ids)
-- Objects: wh_release_holder_leases, wh_release_lapsed_leases, wh_lapsed_lease_sweep_is_fresh,
--          _wh_release_partition_leases, record_heartbeat, cleanup_stale_instances, deregister_instance,
--          wh_acknowledge_handover, wh_complete_expired_handovers
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_release_holder_leases: the one release.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_release_holder_leases');

-- <docs>fundamentals/work-coordinator/partition-assignment#releasing-a-holders-leases</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Ack_ARowRefundedBackToNoClaim_UnrecordsItsDerivationSchemeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:DeadlineSweep_AnInboxRowWhoseLeaseRanOut_IsStampedAs740sLapsedLaneStampsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Reap_AnInboxRowWhoseLeaseRanOut_IsStamped_AndOneStillLeasedIsNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Ack_RingsTheNewOwnerOnce_AndNeverTheOldOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Deregister_RingsTheLiveOwnerOfWhatItReleased_AndNotItselfAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCharacterizationSqlTests.cs:Reap_ReleasesEveryUnprocessedRowTheDeadInstanceHeld_KeepingItsAttempts_AndNothingElseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCharacterizationSqlTests.cs:Ack_ReleasesTheOldOwnersRowsOnEveryQueueInTheFlippedPartitions_WithTheAttemptRefundedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_release_holder_leases(
  p_holder UUID,
  -- The partitions to release in (numbers below 10,000); NULL releases every partition. A NULL element also releases
  -- the holder's rows that have no partition (a row without a stream), which only the safety sweep names.
  p_partitions INTEGER[],
  -- TRUE: the rows were never started, so the attempt their claim charged is given back (and a row given back to no
  -- claim un-records the derivation scheme that claim stamped, 740).
  p_refund BOOLEAN,
  -- TRUE: an inbox row whose lease had run out is stamped as the claim's lapsed-lease branch stamps it (740).
  p_stamp BOOLEAN,
  -- When set, only leases that ran out before it are released (the safety sweep); NULL releases every lease.
  p_expired_before TIMESTAMPTZ DEFAULT NULL,
  -- FALSE queues no doorbell (the reap wakes every live instance itself).
  p_ring BOOLEAN DEFAULT TRUE
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_now TIMESTAMPTZ := NOW();
  v_released INTEGER := 0;
  v_count INTEGER;
  v_all BOOLEAN := p_partitions IS NULL;
  -- Whether a row with no partition is released: always for a whole holder, and when the caller names a NULL.
  v_unpartitioned BOOLEAN := p_partitions IS NULL OR array_position(p_partitions, NULL) IS NOT NULL;
  -- The partitions the released rows were in, for the ring.
  v_touched INTEGER[] := ARRAY[]::INTEGER[];
  v_part INTEGER[];
  v_live UUID[];
  v_map BOOLEAN;
BEGIN
  IF p_holder IS NULL OR (p_partitions IS NOT NULL AND array_length(p_partitions, 1) IS NULL) THEN
    RETURN 0;
  END IF;

  -- The outbox first, its rows locked in (stream_id, created_at, message_id) order (172), the order every writer of the
  -- outbox uses; then the inbox and perspective work, then the ledger (571).
  WITH released AS (
    UPDATE __SCHEMA__.wh_outbox o
    SET attempts = CASE WHEN p_refund THEN GREATEST(o.attempts - 1, 0) ELSE o.attempts END,
        instance_id = NULL,
        lease_expiry = NULL
    FROM (
      SELECT l.message_id
      FROM __SCHEMA__.wh_outbox l
      WHERE l.instance_id = p_holder
        AND l.processed_at IS NULL
        AND l.published_at IS NULL
        AND (v_all OR l.partition_number % 10000 = ANY(p_partitions) OR (v_unpartitioned AND l.partition_number IS NULL))
        AND (p_expired_before IS NULL OR l.lease_expiry < p_expired_before)
      ORDER BY l.stream_id, l.created_at, l.message_id
      FOR UPDATE OF l
    ) locked
    WHERE o.message_id = locked.message_id
    RETURNING o.partition_number
  )
  SELECT count(*), COALESCE(array_agg(DISTINCT r.partition_number % 10000) FILTER (WHERE r.partition_number IS NOT NULL), ARRAY[]::INTEGER[])
    INTO v_count, v_part
  FROM released r;
  v_released := v_released + v_count;
  v_touched := v_touched || v_part;

  WITH released AS (
    UPDATE __SCHEMA__.wh_inbox_state s
    SET attempts = CASE WHEN p_refund THEN GREATEST(s.attempts - 1, 0) ELSE s.attempts END,
        -- 740 (#2633): a refund back to no claim at all un-records the scheme the refunded claim stamped, since that claim
        -- never ran the row: the row's first run, whichever build it is on, records its own.
        derivation_scheme = CASE WHEN p_refund AND s.attempts <= 1 THEN NULL ELSE s.derivation_scheme END,
        -- 740's stamp, word for word, and on 740's predicate: the attempt this lease belonged to ended without a reported
        -- outcome. Guarded on error IS NULL so a recorded failure, the better diagnostic, is never papered over. A lease
        -- still running is released silently, as before.
        failure_reason = CASE
          WHEN p_stamp AND s.lease_expiry < v_now AND s.error IS NULL
          THEN 6  -- MessageFailureReason.LeaseExpired
          ELSE s.failure_reason
        END,
        error = CASE
          WHEN p_stamp AND s.lease_expiry < v_now AND s.error IS NULL
          THEN 'Attempt ' || s.attempts || ' ended without a reported outcome: lease held by instance '
               || s.instance_id::text || ' expired at ' || s.lease_expiry::text
               || ' (process terminated mid-dispatch, or the handler outran its lease). '
               || 'No dispatch failure was recorded for that attempt.'
          ELSE s.error
        END,
        instance_id = NULL,
        lease_expiry = NULL
    WHERE s.instance_id = p_holder
      AND s.processed_at IS NULL
      AND (v_all OR s.partition_number % 10000 = ANY(p_partitions) OR (v_unpartitioned AND s.partition_number IS NULL))
      AND (p_expired_before IS NULL OR s.lease_expiry < p_expired_before)
    RETURNING s.partition_number
  )
  SELECT count(*), COALESCE(array_agg(DISTINCT r.partition_number % 10000) FILTER (WHERE r.partition_number IS NOT NULL), ARRAY[]::INTEGER[])
    INTO v_count, v_part
  FROM released r;
  v_released := v_released + v_count;
  v_touched := v_touched || v_part;

  WITH released AS (
    UPDATE __SCHEMA__.wh_perspective_events pe
    SET attempts = CASE WHEN p_refund THEN GREATEST(pe.attempts - 1, 0) ELSE pe.attempts END,
        instance_id = NULL,
        lease_expiry = NULL
    WHERE pe.instance_id = p_holder
      AND pe.processed_at IS NULL
      AND (v_all OR pe.partition_number % 10000 = ANY(p_partitions) OR (v_unpartitioned AND pe.partition_number IS NULL))
      AND (p_expired_before IS NULL OR pe.lease_expiry < p_expired_before)
    RETURNING pe.partition_number
  )
  SELECT count(*), COALESCE(array_agg(DISTINCT r.partition_number % 10000) FILTER (WHERE r.partition_number IS NOT NULL), ARRAY[]::INTEGER[])
    INTO v_count, v_part
  FROM released r;
  v_released := v_released + v_count;
  v_touched := v_touched || v_part;

  UPDATE __SCHEMA__.wh_active_streams ast
  SET assigned_instance_id = NULL,
      lease_expiry = NULL
  WHERE ast.assigned_instance_id = p_holder
    AND (v_all OR ast.partition_number % 10000 = ANY(p_partitions) OR (v_unpartitioned AND ast.partition_number IS NULL))
    AND (p_expired_before IS NULL OR ast.lease_expiry < p_expired_before);

  -- One lossy wake per instance that may now claim what was released (#2958): the ring is a ring, never a payload and
  -- never needed for correctness. Named partitions ring their owners whether or not anything was released, since a
  -- partition that just flipped holds work nobody could claim while it handed over.
  IF p_ring THEN
    SELECT COALESCE(array_agg(l.instance_id ORDER BY l.instance_id), ARRAY[]::UUID[]) INTO v_live
    FROM __SCHEMA__.wh_live_instance_ids() l;
    v_map := __SCHEMA__.wh_partition_ownership_by_map();
    PERFORM __SCHEMA__._queue_doorbell('wh_work_i_' || t.target::text, 'orphan')
    FROM (
      SELECT DISTINCT CASE
               WHEN o.owner_instance_id = ANY(v_live) THEN o.owner_instance_id
               -- Legacy mode: the live rank the doorbell targeting routes a partition with no live owner to (566).
               WHEN NOT v_map AND cardinality(v_live) > 0 THEN v_live[1 + (p.partition_number % cardinality(v_live))]
             END AS target
      FROM unnest(CASE WHEN v_all THEN v_touched ELSE p_partitions END) AS p(partition_number)
      LEFT JOIN __SCHEMA__.wh_partition_ownership o ON o.partition_number = p.partition_number
      WHERE p.partition_number IS NOT NULL
    ) t
    WHERE t.target IS NOT NULL
      AND t.target <> p_holder
    ORDER BY t.target;
  END IF;

  RETURN v_released;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_release_holder_leases(UUID, INTEGER[], BOOLEAN, BOOLEAN, TIMESTAMPTZ, BOOLEAN) IS
  '1140 (#2958): the one release of a holder''s leases. p_holder''s unprocessed outbox, inbox and perspective rows in '
  'p_partitions (NULL: all; a NULL element: rows with no partition too) and its ledger rows there go back unassigned, '
  'only those whose lease ran out before p_expired_before when it is set. p_refund gives back the attempt (a row given '
  'back to no claim un-records its derivation scheme, 740); p_stamp stamps 740''s LeaseExpired diagnostic on an inbox '
  'row whose lease had run out. p_ring queues one ''orphan'' doorbell for each live instance that may now claim there '
  '(the named partitions'' owners, or the released rows'' partitions'' owners; in legacy mode the live rank for a '
  'partition with no live owner), never the holder. Returns how many queue rows it released. The outbox is locked in '
  '(stream_id, created_at, message_id) order (172); every row is read through the holder indexes.';

-- ---------------------------------------------------------------------------------------------
-- wh_release_lapsed_leases: the safety sweep on the maintenance path.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_release_lapsed_leases');

-- <docs>fundamentals/work-coordinator/claim-loop#the-safety-sweep</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:TheMaintenanceSweep_ReleasesALeaseExpiredPastTheGrace_WithTheLeaseExpiredStampAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:TheMaintenanceSweep_AFlipWhoseReleaseWasSkipped_IsRecoveredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:TheMaintenanceSweep_LeavesALeaseThatRanOutWithinTheGrace_OneStillRunning_AndOneInItsHoldersOwnPartitionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:TheMaintenanceSweep_InLegacyMode_ReleasesNothing_TheClaimsStillReadEveryLapsedLeaseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:ARowReleasedByTheSweep_IsClaimedWithTheAttemptsAndStampOfTheLapsedLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:TheSweep_RecordsThatItRan_EvenInLegacyModeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_release_lapsed_leases(p_grace INTERVAL)
RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_cutoff TIMESTAMPTZ := clock_timestamp() - GREATEST(COALESCE(p_grace, INTERVAL '0'), INTERVAL '0');
  v_released INTEGER := 0;
  v_holder RECORD;
BEGIN
  -- Map mode only: there the partition's owner alone may claim a row, so a lease left on a partition its holder does not
  -- own is one a release missed, and nobody else would ever take it once the claims stop reading other holders' lapsed
  -- leases. In legacy mode every claim still reads them, so the sweep leaves them to the claims.
  IF __SCHEMA__.wh_partition_ownership_by_map() THEN
    FOR v_holder IN
      WITH lapsed AS (
        SELECT o.instance_id AS holder, o.partition_number % 10000 AS partition_number
        FROM __SCHEMA__.wh_outbox o
        WHERE o.lease_expiry < v_cutoff AND o.instance_id IS NOT NULL
          AND o.processed_at IS NULL AND o.published_at IS NULL
        UNION
        SELECT s.instance_id, s.partition_number % 10000
        FROM __SCHEMA__.wh_inbox_state s
        WHERE s.lease_expiry < v_cutoff AND s.instance_id IS NOT NULL AND s.processed_at IS NULL
        UNION
        SELECT pe.instance_id, pe.partition_number % 10000
        FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.lease_expiry < v_cutoff AND pe.instance_id IS NOT NULL AND pe.processed_at IS NULL
      )
      -- A partition its holder no longer owns (or a row with no partition, which any claimer may take). A partition
      -- the holder owns, handing over or not, is left: the acknowledgement or the deadline sweep releases it.
      SELECT l.holder, array_agg(DISTINCT l.partition_number) AS partitions
      FROM lapsed l
      LEFT JOIN __SCHEMA__.wh_partition_ownership own ON own.partition_number = l.partition_number
      WHERE l.partition_number IS NULL OR own.owner_instance_id IS DISTINCT FROM l.holder
      GROUP BY l.holder
      ORDER BY l.holder
    LOOP
      -- The holder may have started these rows, so their attempts stand and a lapsed inbox lease is stamped.
      v_released := v_released + __SCHEMA__.wh_release_holder_leases(
        v_holder.holder, v_holder.partitions, FALSE, TRUE, v_cutoff, TRUE);
    END LOOP;
  END IF;

  -- That a sweep ran, and the grace it ran with, whatever it found: a claim trusts the sweep only while this is fresh
  -- (wh_lapsed_lease_sweep_is_fresh). The maintenance path, never a hot one.
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES
    ('lapsed_lease_sweep_at', clock_timestamp()::text, 'string',
     '1140 (#2958): when the safety sweep (wh_release_lapsed_leases) last ran.', clock_timestamp(), 'wh_release_lapsed_leases'),
    ('lapsed_lease_sweep_grace_seconds', CEIL(EXTRACT(EPOCH FROM GREATEST(COALESCE(p_grace, INTERVAL '0'), INTERVAL '0')))::BIGINT::text, 'integer',
     '1140 (#2958): the grace the safety sweep last ran with: a lease that ran out longer ago than this is released.',
     clock_timestamp(), 'wh_release_lapsed_leases')
  ON CONFLICT (setting_key) DO UPDATE SET
    setting_value = EXCLUDED.setting_value,
    updated_at = EXCLUDED.updated_at,
    updated_by = EXCLUDED.updated_by;

  RETURN v_released;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_release_lapsed_leases(INTERVAL) IS
  '1140 (#2958): the safety sweep. In map mode, releases through wh_release_holder_leases (attempts kept, lapsed inbox '
  'leases stamped, owners rung) every lease that ran out more than p_grace ago on a partition its holder does not own, '
  'or on a row with no partition; a holder''s lapsed lease on a partition it owns is left to its own renewal (462). '
  'Legacy mode releases nothing. Records that it ran in wh_settings (lapsed_lease_sweep_at, '
  'lapsed_lease_sweep_grace_seconds). Returns how many queue rows it released. The maintenance worker calls it on '
  'every tick of the maintainer, ahead of the idle gate, with the maintenance interval as the grace.';

-- ---------------------------------------------------------------------------------------------
-- wh_lapsed_lease_sweep_is_fresh: whether a claim may leave other holders' lapsed leases to the sweep.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_lapsed_lease_sweep_is_fresh');

-- <docs>fundamentals/work-coordinator/claim-loop#the-safety-sweep</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:TheFreshnessRead_IsFalseBeforeAnySweep_TrueAfterOne_AndFalseOnceTwoGracesHavePassedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lapsed_lease_sweep_is_fresh()
RETURNS BOOLEAN
LANGUAGE sql
STABLE
AS $$
  -- Two primary-key reads of a small table. False with no sweep recorded, or one older than two of its graces (a
  -- missed tick is tolerated, a stopped or older maintainer is not).
  SELECT COALESCE((
    SELECT at_.setting_value::TIMESTAMPTZ
           + 2 * make_interval(secs => COALESCE(grace.setting_value::DOUBLE PRECISION, 0)) > NOW()
    FROM __SCHEMA__.wh_settings at_
    LEFT JOIN __SCHEMA__.wh_settings grace ON grace.setting_key = 'lapsed_lease_sweep_grace_seconds'
    WHERE at_.setting_key = 'lapsed_lease_sweep_at'), FALSE)
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lapsed_lease_sweep_is_fresh() IS
  '1140 (#2958): true while the safety sweep (wh_release_lapsed_leases) last ran less than two of its graces ago. '
  'A claim in map mode may leave other holders'' lapsed leases to the sweep only while this is true; otherwise it '
  'reclaims them per poll, as before, so no lapsed lease is unrecoverable while a maintainer does not sweep.';

-- ---------------------------------------------------------------------------------------------
-- record_heartbeat: copied from its last word (363), with the 1140 delta: its comment says who reaps.
-- ---------------------------------------------------------------------------------------------
-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('record_heartbeat');
-- <docs>operations/startup/startup-status#registration-writes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InstanceExitRecordSqlTests.cs:APeersReap_RecordsTheReaper_AndTheHeartbeatAndWindowItJudgedAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperInstanceExitTests.cs:APeersReap_RecordsTheReaper_AndTheHeartbeatAndWindowItJudgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InstanceLivenessRuleSqlTests.cs:Heartbeat_RecordsTheWindowAndTheApplicationVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InstanceLivenessRuleSqlTests.cs:Heartbeat_ANullWindowKeepsTheRecordedOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InstanceLivenessRuleSqlTests.cs:Heartbeat_RecordsTheApplicationVersionOnlyAsARegistrationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkRegistrationSqlTests.cs:ClaimWork_HeldOpen_AHeartbeatThatFindsAStalePeerDoesNotWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimWorkRegistrationSqlTests.cs:ClaimWork_HeldOpen_AHeartbeatForTheSameInstanceDoesNotWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecordHeartbeatBackfillTests.cs:PeerPastTheDerivedThreshold_IsStillReapedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecordHeartbeatBackfillTests.cs:BeatWithANewPhase_KeepsTheRecordedOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionAssignmentSqlTests.cs:Heartbeat_RecordsTheConnectionMode_AndANullKeepsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionAssignmentSqlTests.cs:Heartbeat_OfTheAssignerHoldingTheRole_RenewsTheAssignmentLeaseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionAssignmentSqlTests.cs:Heartbeat_OfADeposedAssigner_LeavesTheLeaseAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeartbeatPhaseOrderSqlTests.cs:AStaleBeat_AfterAcceptCommandsIsRecorded_KeepsThePhase_AndTheInstanceEligibleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeartbeatPhaseOrderSqlTests.cs:ABeatAheadOfTheRow_DoesNotMoveThePhase_TheStageRecordIsItsOnlyWriterAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeartbeatPhaseOrderSqlTests.cs:APhaseOffTheLadder_OnABeat_IsNotWritten_EitherWayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeartbeatPhaseOrderSqlTests.cs:ABeatOnARowThatRecordsNoPhaseOrVersion_FillsThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeartbeatPhaseOrderSqlTests.cs:ABeat_NeverOverwritesARecordedVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeartbeatPhaseOrderSqlTests.cs:ANewProcessUnderTheSameInstanceId_RecordsItsVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeartbeatPhaseOrderSqlTests.cs:ARestartUnderTheSameInstanceId_StartsBehindTheOldProcess_AndIsNotEligibleAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperHeartbeatPhaseOrderTests.cs:ABeat_NeverMovesTheRecordedPhase_EitherWayAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperHeartbeatPhaseOrderTests.cs:ARestartUnderTheSameInstanceId_FromAnotherHost_RecordsItsEarlierPhaseAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.record_heartbeat(
  p_instance_id UUID,
  p_service_name TEXT,
  p_host_name TEXT,
  p_process_id INTEGER,
  p_metadata JSONB DEFAULT '{}'::JSONB,
  p_lifecycle_phase TEXT DEFAULT NULL,
  p_library_version TEXT DEFAULT NULL,
  p_stale_threshold_seconds INTEGER DEFAULT NULL,
  -- 203 (#1254): 'direct' or 'pooled', how this instance reaches the database. NULL keeps what is recorded.
  p_connection_mode TEXT DEFAULT NULL,
  -- 316 (#2027): the application version, recorded at registration like the library version. NULL keeps it.
  p_application_version TEXT DEFAULT NULL
) RETURNS BOOLEAN AS $$
BEGIN
  -- An evicted instance must never rejoin silently. Reaping already released its leases
  -- to other instances; a heartbeat that quietly re-inserted the row would let the
  -- returning process believe it was still an ordinary fleet member. Refuse instead, and
  -- tell the caller (this is the fence reaping was missing, migration 106).
  IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_instance_evictions WHERE instance_id = p_instance_id) THEN
    RETURN FALSE;
  END IF;

  INSERT INTO __SCHEMA__.wh_service_instances
    (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata, lifecycle_phase, library_version,
     connection_mode, liveness_window_seconds, application_version)
  VALUES
    (p_instance_id, p_service_name, p_host_name, p_process_id, NOW(), NOW(), p_metadata, p_lifecycle_phase, p_library_version,
     p_connection_mode, p_stale_threshold_seconds, p_application_version)
  ON CONFLICT (instance_id) DO UPDATE SET
    last_heartbeat_at = NOW(),
    metadata = EXCLUDED.metadata,
    -- 278 (#1636): the stage record is the only writer of a recorded phase. A beat records one only as a
    -- registration: where the row records none, or for a new process under the same instance id (another host or
    -- process id), which starts at the bottom of the ladder. A NULL on the beat keeps what is recorded.
    lifecycle_phase = CASE
      WHEN EXCLUDED.lifecycle_phase IS NOT NULL
           AND (__SCHEMA__.wh_service_instances.lifecycle_phase IS NULL
             OR __SCHEMA__.wh_service_instances.host_name IS DISTINCT FROM EXCLUDED.host_name
             OR __SCHEMA__.wh_service_instances.process_id IS DISTINCT FROM EXCLUDED.process_id)
        THEN EXCLUDED.lifecycle_phase
      ELSE __SCHEMA__.wh_service_instances.lifecycle_phase
    END,
    -- 278 (#1636): the version is recorded at registration, the same way: one process runs one version.
    library_version = CASE
      WHEN EXCLUDED.library_version IS NOT NULL
           AND (__SCHEMA__.wh_service_instances.library_version IS NULL
             OR __SCHEMA__.wh_service_instances.host_name IS DISTINCT FROM EXCLUDED.host_name
             OR __SCHEMA__.wh_service_instances.process_id IS DISTINCT FROM EXCLUDED.process_id)
        THEN EXCLUDED.library_version
      ELSE __SCHEMA__.wh_service_instances.library_version
    END,
    -- 316 (#2027): the application version, recorded the same way as the library version.
    application_version = CASE
      WHEN EXCLUDED.application_version IS NOT NULL
           AND (__SCHEMA__.wh_service_instances.application_version IS NULL
             OR __SCHEMA__.wh_service_instances.host_name IS DISTINCT FROM EXCLUDED.host_name
             OR __SCHEMA__.wh_service_instances.process_id IS DISTINCT FROM EXCLUDED.process_id)
        THEN EXCLUDED.application_version
      ELSE __SCHEMA__.wh_service_instances.application_version
    END,
    -- 316 (#2027): the window this instance declares for the one liveness rule (wh_instance_liveness), derived from its
    -- own cadence; a NULL keeps what was recorded.
    liveness_window_seconds = COALESCE(EXCLUDED.liveness_window_seconds, __SCHEMA__.wh_service_instances.liveness_window_seconds),
    -- 203: the registration records the connection mode; a NULL keeps what was recorded.
    connection_mode = COALESCE(EXCLUDED.connection_mode, __SCHEMA__.wh_service_instances.connection_mode);

  -- 203 (#1254): the heartbeat is the assigner's liveness where it has no alive-lock (and the fallback where it
  -- has one), so it renews the partition assignment this instance published while it still holds the role. One
  -- primary-key probe of a one-row table; nothing happens for any other instance.
  UPDATE __SCHEMA__.wh_published_partition_assignment pa
  SET lease_expires_at = clock_timestamp() + pa.lease
  WHERE pa.singleton
    AND pa.assigner_instance_id = p_instance_id
    AND EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_role_assignments r
      WHERE r.role = pa.role AND r.holder_instance_id = p_instance_id AND r.epoch = pa.epoch);

  -- Opportunistic stale-peer cleanup (Phase H step 6 slice 1). When a peer has gone
  -- silent past the stale cutoff, delete its row and release its leases so live
  -- instances can claim on the next claim_work tick. Cheap pre-check on the indexed
  -- last_heartbeat_at means the heavyweight DELETE+lease-null block only fires when
  -- there's actually a stale peer; most heartbeats no-op past the EXISTS check.
  -- 1140 (#2958): this is the only reaper. No MaintenanceWorker runs cleanup_stale_instances (process_work_batch, 029,
  -- did); a lease a reap or any other release missed is recovered by the maintainer's safety sweep
  -- (wh_release_lapsed_leases).
  -- 316 (#2027): the pre-check asks the one rule whether any peer is past its own window by its heartbeat alone (no
  -- lock is read here); the reap then removes exactly the peers the rule says are not live.
  IF EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_service_instances si
    WHERE NOT __SCHEMA__.wh_instance_liveness(si, FALSE)
      AND si.instance_id != p_instance_id
    LIMIT 1
  ) THEN
    -- 199: a heartbeat never waits for the reap. Its lease releases wait on rows a claim may hold, so
    -- the reap runs in a subtransaction under a short lock timeout and is rolled back when a lock is
    -- not available; the next heartbeat tries again. The timeout is set inside the
    -- subtransaction, so the rollback restores the caller's value with it.
    BEGIN
      PERFORM set_config('lock_timeout', '100ms', true);
      -- 363 (#2126): the reap records on each tombstone which instance evicted the peer. Local to the subtransaction, so
      -- nothing else this transaction runs reads it.
      PERFORM set_config('whizbang.reaper_instance_id', p_instance_id::text, true);
      PERFORM __SCHEMA__.cleanup_stale_instances(NULL, NULL);
    EXCEPTION WHEN lock_not_available OR deadlock_detected THEN
      NULL;
    END;
  END IF;

  RETURN TRUE;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.record_heartbeat(UUID, TEXT, TEXT, INTEGER, JSONB, TEXT, TEXT, INTEGER, TEXT, TEXT) IS
'Decoupled heartbeat UPSERT. Inserts a new wh_service_instances row on first call, updates last_heartbeat_at on subsequent calls. Called by the C# HeartbeatWorker on its own timer, independent of polling cadence, and by ClaimWorker to register when a claim reports its row missing or stale (196). Opportunistically cleans up stale peers when detected (cheap pre-check guard); since 199 that cleanup steps aside under a 100 ms lock timeout instead of waiting for rows a claim holds. Migration 106: returns FALSE and does nothing when the calling instance_id has been tombstoned in wh_instance_evictions (this instance was reaped and must not rejoin); returns TRUE otherwise. Migration 147: p_stale_threshold_seconds lets the caller derive the peer-reap threshold from its own cadence instead of the 30 s constant. Migration 203: p_connection_mode records how the instance reaches the database '
'(direct or pooled; null keeps the recorded value), and the beat of the partition assigner renews the lease of the '
'assignment it published while it still holds the role. Migration 278 (#1636): the stage record '
'(wh_record_instance_transition) is the only writer of a recorded phase; a beat records p_lifecycle_phase and '
'p_library_version only as a registration: on the row it inserts, where the row records none, and for a new process '
'under the same instance id. Every other beat leaves them as recorded. Migration 316 (#2027): p_stale_threshold_seconds '
'is recorded as the instance''s liveness window (NULL keeps it), the one rule (wh_instance_liveness) judges every peer, and '
'p_application_version is recorded like p_library_version. Migration 363 (#2126): the reap it runs records this instance '
'as the evicting peer on each tombstone.';



-- ---------------------------------------------------------------------------------------------
-- cleanup_stale_instances: copied from its last word (463), with the 1140 delta: the one release function.
-- ---------------------------------------------------------------------------------------------
-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('cleanup_stale_instances');

-- <docs>fundamentals/workers/instance-liveness</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InstanceExitRecordSqlTests.cs:APeersReap_RecordsTheReaper_AndTheHeartbeatAndWindowItJudgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InstanceExitRecordSqlTests.cs:AReapByAnyOtherCaller_RecordsNoReaperAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CleanupStaleInstancesOrphanNotifySqlTests.cs:CleanupStaleInstances_OneStaleOneLive_EmitsOrphanOnLiveChannelAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InstanceLivenessRuleSqlTests.cs:Reap_RemovesExactlyTheInstancesTheRuleSaysAreNotLive_WhateverCutoffTheCallerPassesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InstanceLivenessRuleSqlTests.cs:Reap_ADirectInstanceHoldingItsLockPastTheDefinitiveCutoff_IsRemovedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InstanceLivenessRuleSqlTests.cs:Reap_WakesOnlyLiveInstancesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCharacterizationSqlTests.cs:Reap_ReleasesEveryUnprocessedRowTheDeadInstanceHeld_KeepingItsAttempts_AndNothingElseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCharacterizationSqlTests.cs:Reap_WakesEveryLiveInstanceItself_AndQueuesNoDoorbellAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Reap_AnInboxRowWhoseLeaseRanOut_IsStamped_AndOneStillLeasedIsNotAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.cleanup_stale_instances(
  p_stale_cutoff TIMESTAMPTZ,
  p_definitive_dead_cutoff TIMESTAMPTZ DEFAULT NULL
) RETURNS TABLE(deleted_instance_id UUID) AS $$
DECLARE
  v_deleted_ids UUID[];
BEGIN

  -- 316 (#2027): the one liveness rule decides. A row is reaped when wh_instance_liveness says it is not live: past its
  -- own window by its heartbeat, and not a direct instance holding its alive-lock inside the definitive-dead cutoff.
  -- p_stale_cutoff and p_definitive_dead_cutoff are kept for the callers of older releases and no longer read: the
  -- window is each instance's own, recorded on its row.
  WITH deleted AS (
    DELETE FROM __SCHEMA__.wh_service_instances si
    WHERE si.instance_id NOT IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
    RETURNING si.instance_id, si.last_heartbeat_at, si.liveness_window_seconds
  ),
  -- Tombstone every reaped instance so a paused process that resumes and calls
  -- record_heartbeat again is refused rather than silently rejoining. See migration 106.
  -- ON CONFLICT is defensive only: an instance_id cannot be re-deleted once gone, so a
  -- collision here would mean a caller reused an id, which this must not paper over by
  -- discarding the earlier eviction's timestamp.
  -- 363 (#2126): the tombstone records what the rule judged the instance by (its last heartbeat and its window) and the
  -- peer whose heartbeat ran the reap (record_heartbeat sets whizbang.reaper_instance_id; NULL for any other caller), so
  -- the evicted instance's exit can say when, by whom and why.
  tombstoned AS (
    INSERT INTO __SCHEMA__.wh_instance_evictions
      (instance_id, evicted_at, reason, evicted_by, last_heartbeat_at, liveness_window_seconds)
    SELECT d.instance_id, NOW(), 'not live (wh_instance_liveness)',
           NULLIF(current_setting('whizbang.reaper_instance_id', true), '')::UUID,
           d.last_heartbeat_at, d.liveness_window_seconds
    FROM deleted d
    ON CONFLICT (instance_id) DO NOTHING
  )
  SELECT ARRAY_AGG(instance_id) INTO v_deleted_ids
  FROM deleted;

  -- Release all work from deleted instances
  IF v_deleted_ids IS NOT NULL THEN
    -- 1140 (#2958): through the one release function, a dead instance at a time in id order: every unprocessed row it
    -- held on the three queues and its ledger rows, attempts kept (it may have started them), an inbox row whose lease
    -- had run out stamped as the claim's lapsed-lease branch would have stamped it. No ring of its own: the reap wakes
    -- every live instance below.
    PERFORM __SCHEMA__.wh_release_holder_leases(d.id, NULL, FALSE, TRUE, NULL, FALSE)
    FROM unnest(v_deleted_ids) AS d(id)
    ORDER BY d.id;

    -- Log stale instance removal to wh_log for audit trail
    INSERT INTO __SCHEMA__.wh_log (log_level, source, message_id, error_message, metadata)
    SELECT
      2,  -- Warning
      'stale_cleanup',
      unnest(v_deleted_ids),
      'Stale instance removed, all leases released',
      jsonb_build_object(
        'deleted_instance_count', array_length(v_deleted_ids, 1),
        'rule', 'wh_instance_liveness'
      );

    -- v0.502 slice B.3: orphan-redistribution NOTIFY.
    -- After releasing leases owned by the dead instances, wake every LIVE instance so it
    -- runs a catch-up claim_orphaned_* over the newly-unowned rows. Without this, live
    -- instances only discover the released work on their next poll tick, which under the
    -- new v0.502 NotifyHealthyPollingIntervalMilliseconds=30000 default could be up to
    -- 30 seconds away. Emitting a NOTIFY here turns orphan recovery from polling-bound to
    -- NOTIFY-bound, the architectural goal of v0.502.
    --
    -- 330 (#2046): a doorbell on the signal bus, never recorded. The instance's channel, wh_work_i_{instance_id}, is the
    -- one the bus's transport (and an older release's listener) LISTENs on; the payload "orphan" is the bus's
    -- WorkOrphanedSignal, which sends the claim worker to claim_orphaned_*.
    PERFORM __SCHEMA__.wh_publish_signal('wh_work_i_' || l.instance_id::text, 'orphan')
    FROM __SCHEMA__.wh_live_instance_ids() l;  -- 316: live instances only, by the one rule
  END IF;

  -- Return deleted IDs for orchestrator logging
  RETURN QUERY
  SELECT UNNEST(COALESCE(v_deleted_ids, ARRAY[]::UUID[]));
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.cleanup_stale_instances(TIMESTAMPTZ, TIMESTAMPTZ) IS
  'Reaps every instance the one liveness rule (wh_instance_liveness) says is not live, tombstones it in wh_instance_evictions, releases its leases and wakes the live instances. 363 (#2126): each tombstone records the reaper (the instance whose record_heartbeat ran the reap; NULL for any other caller) and the last heartbeat and liveness window the rule judged the instance by. 1140 (#2958): '
  'each reaped instance''s leases are released through wh_release_holder_leases (attempts kept, a lapsed inbox lease '
  'stamped as the claim''s lapsed-lease branch stamps it).';

-- ---------------------------------------------------------------------------------------------
-- deregister_instance: copied from its last word (463), with the 1140 delta: the one release function.
-- ---------------------------------------------------------------------------------------------

-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('deregister_instance');

-- <docs>messaging/work-coordinator</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorDeepPathTests.cs:DeregisterInstanceAsync_RegisteredInstanceWithLease_ReleasesLeaseAndRemovesInstanceRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCharacterizationSqlTests.cs:Deregister_ReleasesEveryUnprocessedRowTheInstanceHeld_KeepingItsAttempts_AndNothingElseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Deregister_RingsTheLiveOwnerOfWhatItReleased_AndNotItselfAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperWorkCoordinatorBroadTests.cs:DeregisterInstanceAsync_RemovesRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.deregister_instance(
  p_instance_id UUID,
  p_service_name TEXT DEFAULT NULL,
  p_host_name TEXT DEFAULT NULL
) RETURNS VOID AS $$
BEGIN
  -- 1140 (#2958): through the one release function: every unprocessed row this instance holds on the three queues and its
  -- ledger rows, attempts kept, an inbox row whose lease had run out stamped, and a doorbell queued for each live owner
  -- of what it released.
  PERFORM __SCHEMA__.wh_release_holder_leases(p_instance_id, NULL, FALSE, TRUE, NULL, TRUE);

  -- Log shutdown to wh_log for audit trail (guaranteed persistence)
  INSERT INTO __SCHEMA__.wh_log (log_level, source, message_id, error_message, metadata)
  VALUES (
    1,  -- Information
    'shutdown',
    p_instance_id,
    'Instance deregistered during graceful shutdown',
    jsonb_build_object(
      'service_name', COALESCE(p_service_name, 'unknown'),
      'host_name', COALESCE(p_host_name, 'unknown')
    )
  );

  -- Remove the instance registration
  DELETE FROM __SCHEMA__.wh_service_instances WHERE instance_id = p_instance_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.deregister_instance(UUID, TEXT, TEXT) IS
  'A graceful exit: releases every unprocessed row the instance holds on the three queues and its ledger rows, logs the '
  'shutdown and removes the registration. 1140 (#2958): the release goes through wh_release_holder_leases (attempts '
  'kept, a lapsed inbox lease stamped, a doorbell queued for each live owner of what it released).';

-- ---------------------------------------------------------------------------------------------
-- wh_acknowledge_handover: copied from its last word (610), with the 1140 delta: the one release function.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_acknowledge_handover');

-- <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Ack_FlipsToTheNextOwnerAtEpochPlusOne_AndReleasesTheOldOwnersUnstartedRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Ack_UnderAStaleEpoch_OrByAnInstanceThatIsNotTheOwner_FlipsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Ack_OfAnActivePartition_FlipsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Order_TheNewOwnerTakesTheStreamAfterTheOldOwnersCompletedEvent_AndNotBeforeAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#write-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FlipLockOrderSqlTests.cs:AnAcknowledgement_AgainstAWriterHoldingTheEarlierPartition_FlipsTheOtherWithoutWaiting_AndTheHeldOneWhenReAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStreamWriteOrderSqlTests.cs:Acknowledgement_AgainstACallerHoldingItsPartitionsOutOfOrder_NeverDeadlocks_AndFlipsWhatIsFreeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionEpochKeySqlTests.cs:AWriterOnThePreviousRelease_HoldingForShare_IsNeverFlippedUnder_AndItsPartitionMovesOnceItCommitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCharacterizationSqlTests.cs:Ack_ReleasesTheOldOwnersRowsOnEveryQueueInTheFlippedPartitions_WithTheAttemptRefundedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Ack_ARowRefundedBackToNoClaim_UnrecordsItsDerivationSchemeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Ack_RingsTheNewOwnerOnce_AndNeverTheOldOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Ack_WithNothingHeld_StillRingsTheNewOwner_ForWhatArrivedWhileNobodyCouldClaimAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_acknowledge_handover(
  p_instance_id UUID,
  p_partitions INTEGER[],
  p_epochs BIGINT[]
) RETURNS TABLE(partition_number INTEGER, epoch BIGINT, owner_instance_id UUID)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
#variable_conflict use_column
DECLARE
  v_partitions INTEGER[];
  v_epochs BIGINT[];
  v_owners UUID[];
  -- 610 (#2577): the partitions this call could lock, and so flips.
  v_free INTEGER[];
BEGIN
  -- 581 (#2557): the rows are locked in partition order first. 610 (#2577): FOR UPDATE SKIP LOCKED, so the flip never
  -- waits while it holds a partition: one a writer holds (FOR KEY SHARE, held until its transaction ends, in whatever
  -- order a caller's own transaction writes) is skipped and stays handing over, and the old owner's handover worker asks
  -- again on its next pass. A writer can wait for this flip, but this flip waits for nothing, so no cycle can form.
  SELECT array_agg(f.partition_number ORDER BY f.partition_number) INTO v_free
  FROM (
    SELECT o.partition_number
    FROM __SCHEMA__.wh_partition_ownership o
    JOIN unnest(p_partitions, p_epochs) AS a(p, e) ON o.partition_number = a.p
    WHERE o.epoch = a.e
      AND o.owner_instance_id = p_instance_id
      AND o.state = 'handing_over'
    ORDER BY o.partition_number
    FOR UPDATE OF o SKIP LOCKED
  ) f;

  IF v_free IS NULL THEN
    RETURN;
  END IF;

  -- The flip, fenced on the old epoch and the caller's ownership: only a partition this instance still owns, handing
  -- over at exactly the epoch it names, moves. The ownership rows are written first, then the work rows, the order the
  -- expiry uses too.
  WITH flipped AS (
    UPDATE __SCHEMA__.wh_partition_ownership o
    SET owner_instance_id = o.next_owner_instance_id,
        epoch = o.epoch + 1,
        state = 'active',
        next_owner_instance_id = NULL,
        handover_deadline = NULL
    FROM unnest(p_partitions, p_epochs) AS a(p, e)
    WHERE o.partition_number = a.p
      AND o.partition_number = ANY(v_free)
      AND o.epoch = a.e
      AND o.owner_instance_id = p_instance_id
      AND o.state = 'handing_over'
    RETURNING o.partition_number, o.epoch, o.owner_instance_id
  )
  SELECT array_agg(f.partition_number ORDER BY f.partition_number), array_agg(f.epoch ORDER BY f.partition_number),
         array_agg(f.owner_instance_id ORDER BY f.partition_number)
    INTO v_partitions, v_epochs, v_owners
  FROM flipped f;

  -- What the old owner still holds there was never started (it finished its in-flight batch before acknowledging), so
  -- it goes back with its attempt refunded, to be claimed by the new owner.
  -- 1140 (#2958): through the one release function (a row refunded back to no claim un-records its derivation scheme),
  -- which queues a doorbell for the new owner of each flipped partition. Only when something flipped: the function reads
  -- no partitions as all of them.
  IF v_partitions IS NOT NULL THEN
    PERFORM __SCHEMA__.wh_release_holder_leases(p_instance_id, v_partitions, TRUE, FALSE, NULL, TRUE);
  END IF;

  RETURN QUERY
  SELECT u.p, u.e, u.o FROM unnest(v_partitions, v_epochs, v_owners) AS u(p, e, o);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_acknowledge_handover(UUID, INTEGER[], BIGINT[]) IS
  '571 (#2557): the old owner acknowledges the handover of the partitions it has finished: each one it owns, handing '
  'over at the epoch named for it, flips to its next owner at epoch + 1, and the caller''s unstarted rows there are '
  'released (attempt refunded). Returns the partitions flipped with their new epoch and owner; anything else flips nothing. 610 (#2577): '
  'flips only what no writer holds (FOR UPDATE SKIP LOCKED) and never waits; the rest stays handing over for the next ask. '
  '1140 (#2958): releases through wh_release_holder_leases (a row refunded back to no claim un-records its derivation '
  'scheme) and queues a doorbell for the new owner of each partition it flipped.';

-- ---------------------------------------------------------------------------------------------
-- wh_complete_expired_handovers: copied from its last word (610), with the 1140 delta: the one release function.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_complete_expired_handovers');

-- <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:ExpiredHandover_PastTheDeadline_TheAssignerFlips_AndReleasesTheOldOwnersRowsWithoutRefundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:ExpiredHandover_BeforeTheDeadline_FlipsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:ExpiredHandover_ByADeposedAssigner_IsRefusedAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#write-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionEpochKeySqlTests.cs:TheDeadlineSweep_AgainstAWriterHoldingOnePartition_FlipsTheOtherWithoutWaiting_AndTheHeldOneOnTheNextTickAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStreamWriteOrderSqlTests.cs:DeadlineSweep_AgainstACallerHoldingItsPartitionsOutOfOrder_NeverDeadlocks_AndFlipsWhatIsFreeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Publish_InMapMode_AMovedPartitionWhoseOwnerIsNotLive_HandsOverWithAnImmediateDeadline_AndTheSweepFlipsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCharacterizationSqlTests.cs:DeadlineSweep_ReleasesTheOldOwnersRowsOnEveryQueueInTheFlippedPartitions_KeepingTheAttemptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:DeadlineSweep_AnInboxRowWhoseLeaseRanOut_IsStampedAs740sLapsedLaneStampsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:DeadlineSweep_RingsTheNewOwnerOnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_complete_expired_handovers(
  p_role TEXT,
  p_instance_id UUID,
  p_epoch BIGINT
) RETURNS INTEGER
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_flipped INTEGER := 0;
  v_old RECORD;
BEGIN
  -- Only the current holder of the role, at the epoch it was granted, completes a handover (WHF01 otherwise).
  PERFORM __SCHEMA__.wh_assert_role_epoch(p_role, p_instance_id, p_epoch);

  FOR v_old IN
    -- 610 (#2577): SKIP LOCKED, so the sweep never waits while it holds a partition: one a writer holds (FOR KEY SHARE,
    -- held until its transaction ends) is skipped and flipped on a later tick. MATERIALIZED, so the rows are locked once,
    -- before the update.
    WITH expired AS MATERIALIZED (
      SELECT x.partition_number, x.owner_instance_id AS old_owner
      FROM __SCHEMA__.wh_partition_ownership x
      WHERE x.state = 'handing_over'
        AND x.handover_deadline <= clock_timestamp()
      ORDER BY x.partition_number
      FOR UPDATE OF x SKIP LOCKED
    ), flipped AS (
      UPDATE __SCHEMA__.wh_partition_ownership o
      SET owner_instance_id = o.next_owner_instance_id,
          epoch = o.epoch + 1,
          state = 'active',
          next_owner_instance_id = NULL,
          handover_deadline = NULL
      FROM expired e
      WHERE o.partition_number = e.partition_number
      RETURNING e.partition_number, e.old_owner
    )
    SELECT f.old_owner, array_agg(f.partition_number ORDER BY f.partition_number) AS partitions
    FROM flipped f
    GROUP BY f.old_owner
    ORDER BY f.old_owner
  LOOP
    -- The old owner may have started these rows, so their attempts stand; its held models are dropped on its side.
    -- 1140 (#2958): through the one release function, which stamps an inbox row whose lease had run out and queues a
    -- doorbell for the new owner of each flipped partition.
    PERFORM __SCHEMA__.wh_release_holder_leases(v_old.old_owner, v_old.partitions, FALSE, TRUE, NULL, TRUE);
    v_flipped := v_flipped + cardinality(v_old.partitions);
  END LOOP;

  RETURN v_flipped;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_complete_expired_handovers(TEXT, UUID, BIGINT) IS
  '571 (#2557): the partition assigner, fenced by its role epoch, flips every partition whose handover deadline has '
  'passed on the database''s clock to its next owner at epoch + 1 and releases what the old owner held there (attempts '
  'kept). Returns how many partitions it flipped. 610 (#2577): flips '
  'only what no writer holds (FOR UPDATE SKIP LOCKED) and never waits; the rest is flipped on a later tick. 1140 (#2958): '
  'releases through wh_release_holder_leases (a lapsed inbox lease stamped) and queues a doorbell for the new owner of '
  'each partition it flipped.';


-- ---------------------------------------------------------------------------------------------
-- _wh_release_partition_leases: replaced by wh_release_holder_leases, which both its callers above now call.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('_wh_release_partition_leases');
