-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1140_EveryReleaseGoesThroughOneFunction.sql (#2958): restores 571's _wh_release_partition_leases,
-- 610's wh_acknowledge_handover and wh_complete_expired_handovers, 463's cleanup_stale_instances and deregister_instance,
-- and 363's record_heartbeat, then drops the one release function, the safety sweep, its freshness read and the two
-- settings rows the sweep wrote. A claim that trusted the sweep reads no fresh sweep afterwards and reclaims every lapsed
-- lease per poll, as before.
-- Objects: wh_release_holder_leases, wh_release_lapsed_leases, wh_lapsed_lease_sweep_is_fresh,
--          _wh_release_partition_leases, record_heartbeat, cleanup_stale_instances, deregister_instance,
--          wh_acknowledge_handover, wh_complete_expired_handovers

-- ---------------------------------------------------------------------------------------------
-- _wh_release_partition_leases: what a holder held in the given partitions goes back unassigned.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('_wh_release_partition_leases');

-- <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Ack_FlipsToTheNextOwnerAtEpochPlusOne_AndReleasesTheOldOwnersUnstartedRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:ExpiredHandover_PastTheDeadline_TheAssignerFlips_AndReleasesTheOldOwnersRowsWithoutRefundAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_release_partition_leases(
  p_holder UUID,
  p_partitions INTEGER[],
  p_refund BOOLEAN
) RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
  IF p_holder IS NULL OR p_partitions IS NULL OR array_length(p_partitions, 1) IS NULL THEN
    RETURN;
  END IF;

  -- The outbox first, its rows locked in (stream_id, created_at, message_id) order (172), the order every writer of the
  -- outbox uses; then the inbox and perspective work, then the ledger.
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
      AND l.partition_number % 10000 = ANY(p_partitions)
    ORDER BY l.stream_id, l.created_at, l.message_id
    FOR UPDATE OF l
  ) locked
  WHERE o.message_id = locked.message_id;

  UPDATE __SCHEMA__.wh_inbox_state s
  SET attempts = CASE WHEN p_refund THEN GREATEST(s.attempts - 1, 0) ELSE s.attempts END,
      instance_id = NULL,
      lease_expiry = NULL
  WHERE s.instance_id = p_holder
    AND s.processed_at IS NULL
    AND s.partition_number % 10000 = ANY(p_partitions);

  UPDATE __SCHEMA__.wh_perspective_events pe
  SET attempts = CASE WHEN p_refund THEN GREATEST(pe.attempts - 1, 0) ELSE pe.attempts END,
      instance_id = NULL,
      lease_expiry = NULL
  WHERE pe.instance_id = p_holder
    AND pe.processed_at IS NULL
    AND pe.partition_number % 10000 = ANY(p_partitions);

  UPDATE __SCHEMA__.wh_active_streams ast
  SET assigned_instance_id = NULL,
      lease_expiry = NULL
  WHERE ast.assigned_instance_id = p_holder
    AND ast.partition_number % 10000 = ANY(p_partitions);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_release_partition_leases(UUID, INTEGER[], BOOLEAN) IS
  '571 (#2557): p_holder''s unprocessed outbox, inbox and perspective rows in the given partitions, and its ledger rows '
  'there, go back unassigned (lease and owner cleared; the attempt refunded when p_refund, for rows that were never '
  'started). Read through the holder indexes.';

-- ---------------------------------------------------------------------------------------------
-- record_heartbeat: 316's definition, naming itself as the reaper of the reap it runs.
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
  -- Backstop: MaintenanceWorker also runs cleanup_stale_instances every IntervalMinutes.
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
    -- not available; the backstop and the next heartbeat try again. The timeout is set inside the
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
-- cleanup_stale_instances: copied from its last word (363), without wh_receptor_processing.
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
    -- Release outbox messages
    UPDATE __SCHEMA__.wh_outbox
    SET instance_id = NULL,
        lease_expiry = NULL
    WHERE instance_id = ANY(v_deleted_ids);

    -- Release inbox messages
    -- 162: the inbox's claim state lives in wh_inbox_state, so releasing a dead instance's inbox
    -- leases no longer rewrites the message rows. This is the reclaim path that runs most often on
    -- a fleet losing pods, and it was the one paying the most per row released.
    UPDATE __SCHEMA__.wh_inbox_state
    SET instance_id = NULL,
        lease_expiry = NULL
    WHERE instance_id = ANY(v_deleted_ids);

    -- Release perspective events
    UPDATE __SCHEMA__.wh_perspective_events
    SET instance_id = NULL,
        lease_expiry = NULL
    WHERE instance_id = ANY(v_deleted_ids);

    -- Release active stream assignments from deleted instances
    UPDATE __SCHEMA__.wh_active_streams
    SET assigned_instance_id = NULL,
        lease_expiry = NULL
    WHERE assigned_instance_id = ANY(v_deleted_ids);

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
  'Reaps every instance the one liveness rule (wh_instance_liveness) says is not live, tombstones it in wh_instance_evictions, releases its leases and wakes the live instances. 363 (#2126): each tombstone records the reaper (the instance whose record_heartbeat ran the reap; NULL for any other caller) and the last heartbeat and liveness window the rule judged the instance by.';

-- ---------------------------------------------------------------------------------------------
-- deregister_instance: copied from its last word (162), without wh_receptor_processing.
-- ---------------------------------------------------------------------------------------------

-- <docs>messaging/work-coordinator</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorDeepPathTests.cs:DeregisterInstanceAsync_RegisteredInstanceWithLease_ReleasesLeaseAndRemovesInstanceRowAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperWorkCoordinatorBroadTests.cs:DeregisterInstanceAsync_RemovesRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.deregister_instance(
  p_instance_id UUID,
  p_service_name TEXT DEFAULT NULL,
  p_host_name TEXT DEFAULT NULL
) RETURNS VOID AS $$
BEGIN
  -- Release all outbox leases held by this instance
  UPDATE __SCHEMA__.wh_outbox SET instance_id = NULL, lease_expiry = NULL
  WHERE instance_id = p_instance_id AND processed_at IS NULL;

  -- Release all inbox leases held by this instance. 162: claim state only, so the lease table.
  UPDATE __SCHEMA__.wh_inbox_state SET instance_id = NULL, lease_expiry = NULL
  WHERE instance_id = p_instance_id AND processed_at IS NULL;

  -- Release all perspective event leases held by this instance
  UPDATE __SCHEMA__.wh_perspective_events SET instance_id = NULL, lease_expiry = NULL
  WHERE instance_id = p_instance_id AND processed_at IS NULL;

  -- Release all active stream assignments held by this instance
  UPDATE __SCHEMA__.wh_active_streams SET assigned_instance_id = NULL, lease_expiry = NULL
  WHERE assigned_instance_id = p_instance_id;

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

-- ---------------------------------------------------------------------------------------------

-- ---------------------------------------------------------------------------------------------
-- wh_acknowledge_handover: copied from its last word (581), with the 610 delta: skip what a writer holds.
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
  PERFORM __SCHEMA__._wh_release_partition_leases(p_instance_id, v_partitions, TRUE);

  RETURN QUERY
  SELECT u.p, u.e, u.o FROM unnest(v_partitions, v_epochs, v_owners) AS u(p, e, o);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_acknowledge_handover(UUID, INTEGER[], BIGINT[]) IS
  '571 (#2557): the old owner acknowledges the handover of the partitions it has finished: each one it owns, handing '
  'over at the epoch named for it, flips to its next owner at epoch + 1, and the caller''s unstarted rows there are '
  'released (attempt refunded). Returns the partitions flipped with their new epoch and owner; anything else flips nothing. 610 (#2577): '
  'flips only what no writer holds (FOR UPDATE SKIP LOCKED) and never waits; the rest stays handing over for the next ask.';

-- ---------------------------------------------------------------------------------------------
-- wh_complete_expired_handovers: copied from its last word (571), with the 610 delta: skip what a writer holds.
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
    PERFORM __SCHEMA__._wh_release_partition_leases(v_old.old_owner, v_old.partitions, FALSE);
    v_flipped := v_flipped + cardinality(v_old.partitions);
  END LOOP;

  RETURN v_flipped;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_complete_expired_handovers(TEXT, UUID, BIGINT) IS
  '571 (#2557): the partition assigner, fenced by its role epoch, flips every partition whose handover deadline has '
  'passed on the database''s clock to its next owner at epoch + 1 and releases what the old owner held there (attempts '
  'kept). Returns how many partitions it flipped. 610 (#2577): flips '
  'only what no writer holds (FOR UPDATE SKIP LOCKED) and never waits; the rest is flipped on a later tick.';


SELECT __SCHEMA__.drop_all_overloads('wh_release_lapsed_leases');
SELECT __SCHEMA__.drop_all_overloads('wh_lapsed_lease_sweep_is_fresh');
SELECT __SCHEMA__.drop_all_overloads('wh_release_holder_leases');
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key IN ('lapsed_lease_sweep_at', 'lapsed_lease_sweep_grace_seconds');
