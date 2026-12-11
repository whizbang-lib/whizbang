-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1262_AStuckInboxRowIsPurgedWithItsDeduplicationRow.sql
-- Date: 2026-12-10
-- Description: The maintenance purge of stuck inbox rows removes their deduplication rows with them, so a message it
--              purged unprocessed is accepted when it is delivered again (#3044).
--
--              A message's deduplication row is written with its inbox row, in one transaction. An inbox row no claim
--              took for stuck_inbox_retention_days (7 by default) is purged by the maintenance cycle, unprocessed: an
--              event of it was never stored. Its deduplication row stayed for dedup_retention_days (30), so for the
--              rest of that time every redelivery of the event was a duplicate to the inbox. A repair of it was
--              restored state only, as an event whose reactions had their chance, which they never had; and repair
--              asked while the row still waited was dropped as a duplicate of a row that never ran, spending the
--              bucket's attempts. A deployed consumer held exactly that: a deduplication row eight days old, no stored
--              event, no inbox row, no dead letter, no exclusion.
--
--                wh_perform_maintenance  620's body copied whole, with one delta in Task 5 (stuck inbox purge): the
--                                        batch of stuck rows is read once, their deduplication rows are deleted, then
--                                        the rows. Deduplication first, as store_inbox_messages takes the two (its upsert,
--                                        then the inbox insert), so a redelivery racing the purge waits instead of
--                                        deadlocking. A message delivered again after the purge is a first observation:
--                                        stored as new work, so its reactions run once, as they never did.
--
--              Cost: one primary-key delete of wh_message_deduplication per purged stuck row, in the maintenance cycle
--              only; a cycle with no stuck row reads and writes what it did before.
--
--              Number 1262: the third of the range reserved for #3044 and #3045 (1260 to 1269).
--
-- Reversal: reversible (the down file restores 620's wh_perform_maintenance)
-- Dependencies: 620 (last word of wh_perform_maintenance)
-- Objects: wh_perform_maintenance
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ===========================================================================================
-- wh_perform_maintenance: 620's body copied whole; 1262 purges a stuck inbox row's deduplication row with it (#3044)
-- ===========================================================================================

-- <docs>operations/infrastructure/maintenance</docs>
-- <docs>operations/infrastructure/maintenance#a-stuck-inbox-row-takes-its-deduplication-row</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_PurgesAStuckInboxRowsDeduplicationRow_SoARedeliveryIsStoredAsNewAsync</tests>
-- <docs>resilience/integrity-convergence-harness#the-scenario-set</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceScenarioTests.cs:Scenario_RunToItsFixedPoint_ReachesTheVerdictItRecordsAsync</tests>
-- <docs>operations/infrastructure/maintenance#completed-inbox-purge-is-bounded</docs>
-- <docs>operations/infrastructure/maintenance#every-purge-is-bounded</docs>
-- <docs>operations/infrastructure/maintenance#a-failed-task-does-not-stop-the-cycle</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_ATaskThatFails_IsReportedByName_AndTheTasksBeforeAndAfterItStillCommitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_TheDeduplicationTaskFailing_LeavesTheDeadLetterPurgeItsRetentionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_ABoundedPurge_DeletesAtMostItsBatch_AndTheRestOnTheNextCycleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_ABoundedPurgeSetBelowOne_StillDeletesOneRowPerCycleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_ABoundedPurgeWithNoSetting_DeletesUpToTheDefaultAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:Migration_SeedsEachPurgeBatchDefaultAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_PurgesAtMostTheBatchOfCompletedInboxRows_AndTheRestOnTheNextCycleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_ABatchSetBelowOne_StillPurgesOneRowPerCycleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_WithNoBatchSetting_PurgesUpToTheDefaultAsync</tests>
-- <docs>fundamentals/events/ephemeral-events#a-purged-row-covers-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedRowEphemeralHistorySqlTests.cs:Reap_TheBodiesOfAPurgedRow_AreReapedWithoutASnapshotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedRowEphemeralHistorySqlTests.cs:Reap_AnOperatorPurgeOfEveryPerspective_DoesNotCoverTheBodyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedRowEphemeralHistorySqlTests.cs:Reap_AStaleMarkerOnAResurrectedRow_CoversOnlyTheBodiesAtOrBeforeThePurgeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedRowEphemeralHistorySqlTests.cs:Reap_AMarkerThatNamesNoPurgeEvent_CoversNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedRowEphemeralHistorySqlTests.cs:Maintenance_ReportsHowManyCompanionsItRemovedAsync</tests>
-- <docs>fundamentals/events/ephemeral-events#snapshots-follow-what-a-read-model-consumes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralOnlyReadModelReapSqlTests.cs:Reap_TheBodyOfAReadModelThatKeepsNoFloor_IsReapedWithoutASnapshotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralOnlyReadModelReapSqlTests.cs:Reap_ABodyAnotherConsumerStillNeedsCoveredFor_IsHeldAsync</tests>
-- <docs>fundamentals/events/ephemeral-events#reap-deletes-what-the-hook-saw</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralReapSeenSetTests.cs:Delete_ABodyThatBecomesEligibleWhileTheHookRuns_IsNotReapedUnseen_AndIsOfferedNextCycleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralReapSeenSetTests.cs:Compact_ABodyThatBecomesEligibleWhileTheHandlerRuns_IsNotReapedUncompacted_AndIsCompactedNextCycleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralReapSeenSetTests.cs:Reap_GivenIds_DeletesOnlyThose_AnEmptyListNothing_AndNullEveryEligibleBodyAsync</tests>
-- <docs>fundamentals/events/superseding-events#the-reaper</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingEventReaperSqlTests.cs:Reap_SupersededAndConsumed_IsDeletedWithItsBodyAndItsDigestContribution_TheNewestIsKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/TtlReapDrivesFromRegistryTests.cs:TheRowExpiryReap_SelectsItsTablesFromTheRegistry_NotTheCatalogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:StampedExpiryReap_RemovesTheEvictedRowsCursors_KeepsItsLatestSnapshot_LeavesTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/CollectiveOrderingHeadSqlTests.cs:Maintenance_PrunesOnlyHeadsIdlePastTheRetentionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_PurgesStuckInboxMessages_OlderThanRetentionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_PreservesRecentStuckInboxMessages_WithinRetentionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_PreservesLeasedInboxMessages_EvenIfOldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MaintenanceTests.cs:PerformMaintenance_PreservesClaimedInboxMessages_EvenIfOldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/WorkTablesAreLockedInOneOrderTests.cs:NoFunctionLocksTheWorkTablesOutOfCanonicalOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralBodyReaperSqlTests.cs:Reap_SnapshotEarlierInTheStream_DoesNotCoverTheBodyAsync</tests>
-- <docs>fundamentals/events/ephemeral-events#the-reap-boundary-snapshot</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapBoundaryFloorSqlTests.cs:Reap_BodiesBelowASnapshotWhoseEventIsStillInItsGrace_AreHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapBoundaryFloorSqlTests.cs:Reap_OnceTheSnapshotsEventIsPastItsGrace_TheBodiesBelowItAreReapedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapBoundaryFloorSqlTests.cs:Reap_ASnapshotWhoseEventTheStoreNoLongerHolds_StillCoversAsync</tests>
-- <docs>fundamentals/events/ephemeral-events#the-tip-snapshot</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TipSnapshotSqlTests.cs:Reap_BodiesBelowATipWhoseEventIsPastItsGrace_AreHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/NamedSchemaMigrationReplayTests.cs:MaintenanceReapsTheContextsOwnExpiredRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:Log_OlderThanTheWindow_IsRemoved_YoungerIsKeptAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_perform_maintenance(p_ephemeral_reap_event_ids UUID[])
RETURNS TABLE(
  task_name TEXT,
  rows_affected BIGINT,
  duration_ms DOUBLE PRECISION,
  status TEXT
) AS $$
DECLARE
  v_start TIMESTAMPTZ;
  v_rows BIGINT;
  v_dedup_retention_days INTEGER;
  v_stuck_inbox_retention_days INTEGER;
  v_debug_mode BOOLEAN;
  v_abandoned_stream_hours INTEGER;
  v_ephemeral_grace_seconds INTEGER;
  v_per_table TEXT;
  v_per_deleted BIGINT;
  v_per_victims UUID[];
  v_instance_eviction_retention_hours INTEGER;
  v_dead_letter_retention_days INTEGER;
  v_orphan_grace_hours INTEGER;
  v_ordering_head_retention_days INTEGER;
  v_completed_inbox_purge_batch INTEGER;
  -- 421 (#2173): the other purges' batches, each read from its own wh_settings row.
  v_completed_outbox_purge_batch INTEGER;
  v_stuck_inbox_purge_batch INTEGER;
  v_stuck_ids UUID[];               -- 1262 (#3044): the stuck rows one purge takes, with their deduplication rows
  v_completed_perspective_event_purge_batch INTEGER;
  v_deduplication_purge_batch INTEGER;
BEGIN
  -- Read debug_mode flag once for the cycle. When true, the complete_* functions
  -- retain rows for forensics with processed_at stamped, this maintenance pass
  -- MUST skip purging those rows or the debug-mode design breaks.
  SELECT COALESCE(
    (SELECT setting_value::BOOLEAN FROM __SCHEMA__.wh_settings WHERE setting_key = 'debug_mode'),
    FALSE
  ) INTO v_debug_mode;

  -- Grace period before an owner-less active-stream row is purged (Task 6). Configurable via
  -- wh_settings; default 1 hour preserves the transient-NULL race window between
  -- cleanup_stale_instances nulling the owner and the next claim cycle re-assigning it.
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'abandoned_stream_hours'),
    1
  ) INTO v_abandoned_stream_hours;

  -- Rewind grace window (seconds): an ephemeral body is retained this long AFTER consumption so an
  -- out-of-order straggler can still rewind through it (events arrive out of order in a short window).
  -- Configurable via wh_settings; default 300s. A per-type [Ephemeral(RewindGrace)] override lands later.
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'ephemeral_rewind_grace_seconds'),
    300
  ) INTO v_ephemeral_grace_seconds;

  -- Retention for wh_instance_evictions tombstones (Task 10, migration 106/107). The tombstone only
  -- needs to outlive a paused instance's resumption window, not the fleet's lifetime. Default 24
  -- hours is generous against any realistic pause while still bounding the table.
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'instance_eviction_retention_hours'),
    24
  ) INTO v_instance_eviction_retention_hours;

  -- ========================================
  -- Task 1: Purge completed outbox messages
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    v_start := clock_timestamp();
    IF v_debug_mode THEN
      v_rows := 0;
    ELSE
      -- 421 (#2173): at most a batch per call, as the completed-inbox purge (366), so the call fits its command budget
      -- however large the backlog is; the rest goes on later cycles. Never below 1: a batch of zero would stop the purge.
      SELECT GREATEST(COALESCE(
        (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'completed_outbox_purge_batch_size'),
        50000
      ), 1) INTO v_completed_outbox_purge_batch;
      DELETE FROM __SCHEMA__.wh_outbox o
      USING (
        SELECT ob.message_id
        FROM __SCHEMA__.wh_outbox ob
        WHERE ob.processed_at IS NOT NULL
        LIMIT v_completed_outbox_purge_batch
      ) done
      WHERE o.message_id = done.message_id;
      GET DIAGNOSTICS v_rows = ROW_COUNT;
    END IF;
    RETURN QUERY SELECT
      'purge_completed_outbox'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'purge_completed_outbox'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 2: Purge completed inbox messages
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    v_start := clock_timestamp();
    IF v_debug_mode THEN
      v_rows := 0;
    ELSE
      -- 366: at most a batch per call, so the call fits its command budget however large the backlog is;
      -- the rest goes on later cycles. Never below 1: a batch of zero would stop the purge for good.
      SELECT GREATEST(COALESCE(
        (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'completed_inbox_purge_batch_size'),
        50000
      ), 1) INTO v_completed_inbox_purge_batch;

      -- 162: processed_at is work state. The DELETE stays on wh_inbox because that is the row being
      -- removed, and the state row goes with it through ON DELETE CASCADE; the predicate reads the
      -- state table. USING keeps this one statement so the GET DIAGNOSTICS below still measures it.
      -- 366: the batch is picked without an order; which completed row goes first does not matter.
      DELETE FROM __SCHEMA__.wh_inbox i
      USING (
        SELECT ist.message_id
        FROM __SCHEMA__.wh_inbox_state ist
        WHERE ist.processed_at IS NOT NULL
        LIMIT v_completed_inbox_purge_batch
      ) done
      WHERE i.message_id = done.message_id;
      GET DIAGNOSTICS v_rows = ROW_COUNT;
    END IF;
    RETURN QUERY SELECT
      'purge_completed_inbox'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'purge_completed_inbox'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 5: Purge ancient stuck inbox messages
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- POSITION: this sweep sits beside Task 2 because both DELETE from wh_inbox, and a transaction
    -- that locks a table, moves on, and comes back to it can deadlock against a sibling that took
    -- the two tables the other way round. Every pod runs this function on the same tick, so the
    -- sibling here is another copy of this very function: one holds a wh_perspective_events row and
    -- wants wh_active_streams, the other holds wh_active_streams and wants wh_perspective_events.
    -- Each table is therefore visited exactly once, in the canonical order wh_outbox, wh_inbox,
    -- wh_inbox_state, wh_perspective_events, wh_active_streams. The report is looked up by task
    -- name everywhere it is read, never by position, so moving a block is free.
    SELECT COALESCE(
      (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'stuck_inbox_retention_days'),
      7
    ) INTO v_stuck_inbox_retention_days;

    -- 421 (#2173): at most a batch per call, like the completed purge above.
    SELECT GREATEST(COALESCE(
      (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'stuck_inbox_purge_batch_size'),
      50000
    ), 1) INTO v_stuck_inbox_purge_batch;

    v_start := clock_timestamp();
    -- 162: same shape as the purge above. Every term of this predicate is on the state table,
    -- received_at as a write-once copy, so the sweep never reads the wide message row to decide.
    -- 1262 (#3044): the batch is read once; its deduplication rows go first, then the rows. A stuck row was never
    -- processed (no event of it was stored), so a redelivery of its message must be accepted as a first observation,
    -- never dropped as a duplicate of a row that never ran. Deduplication before the inbox, the order the store takes
    -- them in, so a redelivery racing this purge waits instead of deadlocking.
    SELECT COALESCE(array_agg(stuck.message_id), ARRAY[]::UUID[]) INTO v_stuck_ids
    FROM (
      SELECT ist.message_id
      FROM __SCHEMA__.wh_inbox_state ist
      WHERE ist.processed_at IS NULL
        AND ist.lease_expiry IS NULL
        AND ist.instance_id IS NULL
        AND ist.received_at < NOW() - (v_stuck_inbox_retention_days || ' days')::INTERVAL
      LIMIT v_stuck_inbox_purge_batch
    ) stuck;
    DELETE FROM __SCHEMA__.wh_message_deduplication d WHERE d.message_id = ANY(v_stuck_ids);
    DELETE FROM __SCHEMA__.wh_inbox i WHERE i.message_id = ANY(v_stuck_ids);
    GET DIAGNOSTICS v_rows = ROW_COUNT;
    RETURN QUERY SELECT
      'purge_stuck_inbox'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      'ok'::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'purge_stuck_inbox'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 3: Purge completed perspective events
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    v_start := clock_timestamp();
    IF v_debug_mode THEN
      v_rows := 0;
    ELSE
      -- 421 (#2173): at most a batch per call, like the completed inbox and outbox purges.
      SELECT GREATEST(COALESCE(
        (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings
         WHERE setting_key = 'completed_perspective_event_purge_batch_size'),
        50000
      ), 1) INTO v_completed_perspective_event_purge_batch;
      DELETE FROM __SCHEMA__.wh_perspective_events pe
      USING (
        SELECT pd.event_work_id
        FROM __SCHEMA__.wh_perspective_events pd
        WHERE pd.processed_at IS NOT NULL
        LIMIT v_completed_perspective_event_purge_batch
      ) done
      WHERE pe.event_work_id = done.event_work_id;
      GET DIAGNOSTICS v_rows = ROW_COUNT;
    END IF;
    RETURN QUERY SELECT
      'purge_completed_perspective_events'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'purge_completed_perspective_events'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 12: Reap orphaned perspective-event rows (issue #687)
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- POSITION: beside Task 3 for the same reason Task 5 sits beside Task 2 -- both DELETE from
    -- wh_perspective_events, and this one used to run after the wh_active_streams purge, which put
    -- the two tables in both orders inside one transaction. Nothing here depends on the blocks it
    -- moved past: the grace hours are read from wh_settings by this block itself, the predicate
    -- reads wh_event_store which this function never writes, and Task 13 still runs after it and
    -- still sees v_orphan_grace_hours set.
    -- A wh_perspective_events row whose source event no longer exists in wh_event_store is
    -- UNPROJECTABLE forever: the drainer's inner join (get_stream_events) returns nothing, so the
    -- row is re-claimed every cycle with attempts climbing and no error, livelocking the pipeline
    -- (root cause of #679). These arise when an event is reaped/purged after its perspective work
    -- was created. Deleting is correct: the event is gone, so there is nothing to project and the
    -- projection cursor never advanced past the row. Age-bounded on created_at so a row whose event
    -- write has simply not committed yet (a legitimate in-flight window) is never reaped out from
    -- under itself. Not gated on debug_mode: this is unprojectable garbage, not forensic evidence,
    -- and leaving it keeps the pipeline wedged.
    v_start := clock_timestamp();
    SELECT COALESCE(
      (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'orphan_perspective_grace_hours'),
      1
    ) INTO v_orphan_grace_hours;
    DELETE FROM __SCHEMA__.wh_perspective_events pe
    WHERE pe.processed_at IS NULL
      AND pe.created_at < NOW() - (v_orphan_grace_hours * INTERVAL '1 hour')
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = pe.event_id
      );
    GET DIAGNOSTICS v_rows = ROW_COUNT;
    RETURN QUERY SELECT
      'reap_orphaned_perspective_events'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      'ok'::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'reap_orphaned_perspective_events'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 4: Purge old deduplication entries
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    SELECT COALESCE(
      (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'dedup_retention_days'),
      30
    ) INTO v_dedup_retention_days;

    -- 421 (#2173): at most a batch per call. The table holds one row per message received within the window, so it is
    -- the largest the purges read; idx_message_dedup_first_seen finds the oldest rows without reading the rest.
    SELECT GREATEST(COALESCE(
      (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'deduplication_purge_batch_size'),
      50000
    ), 1) INTO v_deduplication_purge_batch;

    v_start := clock_timestamp();
    DELETE FROM __SCHEMA__.wh_message_deduplication d
    USING (
      SELECT dd.message_id
      FROM __SCHEMA__.wh_message_deduplication dd
      WHERE dd.first_seen_at < NOW() - (v_dedup_retention_days || ' days')::INTERVAL
      LIMIT v_deduplication_purge_batch
    ) aged
    WHERE d.message_id = aged.message_id;
    GET DIAGNOSTICS v_rows = ROW_COUNT;
    RETURN QUERY SELECT
      'purge_old_deduplication'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      'ok'::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'purge_old_deduplication'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 6: Purge abandoned active-stream rows
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- Two branches, both safe because UUIDv7 IDs never repeat (a missing
    -- wh_service_instances row means the instance is fully gone):
    --
    --   (a) Rows whose assigned_instance_id is non-NULL but points at a
    --       wh_service_instances row that no longer exists. After the
    --       heartbeat-recency liveness check in claim_orphaned_inbox /
    --       claim_orphaned_outbox (migrations 024/025) these are already
    --       non-blocking; the cleanup just bounds accumulation. No age guard.
    --
    --   (b) Rows whose assigned_instance_id IS NULL AND whose last_activity_at
    --       is older than the grace period. cleanup_stale_instances nulls the
    --       assigned_instance_id in the same tick where it deletes the dead
    --       wh_service_instances row, so without this branch every dead
    --       instance leaves its streams in the table forever (production forensic:
    --       tens of thousands of rows accumulated, 99% with NULL owner). The age
    --       guard preserves the legitimate transient-NULL race window between
    --       cleanup_stale_instances nulling the field and the next
    --       claim_orphaned_* cycle re-assigning via INSERT ON CONFLICT.
    v_start := clock_timestamp();
    DELETE FROM __SCHEMA__.wh_active_streams
    WHERE (
        assigned_instance_id IS NOT NULL
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_service_instances si
          WHERE si.instance_id = __SCHEMA__.wh_active_streams.assigned_instance_id
        )
      )
      OR (
        assigned_instance_id IS NULL
        AND last_activity_at < NOW() - (v_abandoned_stream_hours * INTERVAL '1 hour')
      );
    GET DIAGNOSTICS v_rows = ROW_COUNT;
    RETURN QUERY SELECT
      'purge_abandoned_active_streams'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      'ok'::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'purge_abandoned_active_streams'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 7: Refresh wh_dead_letter_summary
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- Slice 6 of release/v0.645.0-alpha.1 (outbox-DLQ + dual-hash analysis).
    -- Two-step pipeline inside aggregate_dead_letters:
    --   (1) Version-aware backfill, re-hashes raw wh_dead_letters rows with
    --       stale error_fingerprint_version; current-version rows are skipped.
    --   (2) GROUP BY upsert into wh_dead_letter_summary.
    -- The summary table is the operator/AI-facing rollup view: ~dozens of
    -- distinct fingerprint clusters instead of tens of thousands of raw rows.
    -- Cluster-count metric is the rows_affected for this task (post-aggregation).
    v_start := clock_timestamp();
    PERFORM __SCHEMA__.aggregate_dead_letters();
    SELECT COUNT(*) FROM __SCHEMA__.wh_dead_letter_summary INTO v_rows;
    RETURN QUERY SELECT
      'aggregate_dead_letters'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      'ok'::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'aggregate_dead_letters'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 8: Reap consumed ephemeral event bodies (E1 #13b2, + E2-4c TTL floor)
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- wh_event_body holds ONLY ephemeral bodies (offloaded by the emit chain, migration 072). A body is
    -- reapable once every perspective that consumes its event has processed it, i.e. no unprocessed
    -- wh_perspective_events work item still references the event_id. The emit chain writes the body and
    -- its perspective work items in one transaction, so a body with consumers always has a matching
    -- gating work item (no premature-reap window); an ephemeral event with no consuming perspective has
    -- no work item and is reapable at once. The wh_event_store pointer is left in place, a
    -- pointer-present / body-NULL row is the deterministic rebuild-guard signal (#13d), not a lost event.
    -- Skipped under debug_mode so retained forensic bodies survive with the retained work items.
    -- Grace window: a consumed body is also kept until it is OLDER than v_ephemeral_grace_seconds, so an
    -- out-of-order straggler can still rewind through it (rewind uses the surviving bodies + a snapshot floor).
    -- TTL floor (E2-4c): an AfterTtl event carries its own absolute expiry in body metadata
    -- ('ephemeral_expires_at', stamped at dispatch). It EXTENDS retention, the consumed body is kept until it
    -- is ALSO past that expiry. An event with no key (Sourced / WhenConsumed) is unaffected: the gate is
    -- vacuously true, and it reaps as soon as consumed+aged.
    v_start := clock_timestamp();
    IF v_debug_mode THEN
      v_rows := 0;
    ELSE
      DELETE FROM __SCHEMA__.wh_event_body eb
      USING __SCHEMA__.wh_event_store es
      LEFT JOIN __SCHEMA__.wh_ephemeral_type_grace g ON g.event_type = es.event_type
      WHERE es.event_id = eb.event_id
        -- #13b4 safety gate: the reap is scoped to EPHEMERAL events explicitly. Pre-split this was
        -- guaranteed "by construction" (wh_event_body held only ephemeral bodies); once SOURCED bodies
        -- move into the body table (full split), this gate is what keeps the durable log un-reapable.
        AND (es.flags & 8) = 8
        -- 310 (#1999): the bodies the destruction hook and the compaction handler were given, and no others. The worker
        -- reads that batch before this runs, in another statement, so a body that became eligible in between (its grace
        -- or TTL passed, its perspective work finished, a snapshot came to cover it) would otherwise be deleted with no
        -- hook or handler ever seeing it. NULL: no hook or handler ran, so no batch was read, and every eligible body goes.
        AND (p_ephemeral_reap_event_ids IS NULL OR eb.event_id = ANY(p_ephemeral_reap_event_ids))
        -- E2-3 destruction hold: a PreDestruction hook may Cancel (hold far-future) or Defer(until) a body;
        -- while a hold is active the reap skips it, so the hook's decision is honored.
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h
          WHERE h.event_id = eb.event_id AND h.hold_until > NOW()
        )
        AND es.created_at < NOW() - (COALESCE(g.grace_seconds, v_ephemeral_grace_seconds) * INTERVAL '1 second')
        -- E2-4c TTL retention floor: an AfterTtl body carries an absolute 'ephemeral_expires_at' in its
        -- metadata; it is kept until past that instant. No key (Sourced / WhenConsumed) => vacuously true.
        AND (
          eb.metadata ->> 'ephemeral_expires_at' IS NULL
          OR (eb.metadata ->> 'ephemeral_expires_at')::timestamptz < NOW()
        )
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
          WHERE pe.event_id = eb.event_id
            AND pe.processed_at IS NULL
        )
        -- Snapshot-coverage gate: the reap must never outrun the rewind floor. Reap only once EVERY consuming
        -- perspective has a snapshot at or past this event IN THE STREAM, i.e. there is no association whose
        -- perspective lacks a covering snapshot for the stream. The reap-driven step (MaintenanceWorker) drives
        -- those snapshots just before this runs, so coverage is normally satisfied; an event with no consuming
        -- perspective is vacuously covered.
        --
        -- 209: compared by version, not by commit sequence. Commit sequence is assignment order, and a row
        -- stamped after the fact carries a sequence far below rows written long before it, so a snapshot that
        -- sits EARLIER in the stream than the event could still compare "at or past" it and let the body go.
        -- The body is the only thing a rewind past that point can replay, so losing it leaves the perspective
        -- permanently short with nothing pending to repair it. Version is the stream's own counter, unique per
        -- stream by index, and cannot invert.
        --
        -- Both NULL cases hold the body rather than reap it, which is the recoverable direction: an event not
        -- yet placed in a stream, and a snapshot written before 209 that records no version, each compare NULL
        -- and so never count as covering.
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_message_associations ma
          WHERE ma.normalized_message_type = es.event_type
            AND ma.association_type = __CATEGORY_PERSPECTIVE__
            -- 403 (#2295): a perspective that keeps no rewind floor (it applies only ephemeral events and is not marked
            -- [KeepEphemeralRewindFloor]) never takes the snapshot this gate waits for, and needs none: its snapshot would
            -- only be the floor of a rewind the grace window has already closed. The startup associations step registers
            -- a marker for it; without the marker (another driver, an older instance) the gate stays, which holds bodies
            -- rather than losing them.
            AND NOT EXISTS (
              SELECT 1 FROM __SCHEMA__.wh_message_associations nf
              WHERE nf.association_type = __ASSOCIATION_NO_REWIND_FLOOR__
                AND nf.target_name = ma.target_name
            )
            AND NOT EXISTS (
              SELECT 1 FROM __SCHEMA__.wh_perspective_snapshots s
              WHERE s.stream_id = es.stream_id
                AND s.perspective_name = ma.target_name
                AND s.snapshot_version >= es.version
                -- 620 (#2463): a tip snapshot is never a floor. A perspective that applies ephemeral and durable events
                -- keeps one beside its reap-boundary floor, near its cursor, and its cadence replaces it as the cursor
                -- moves; reaping the bodies below one would leave a late event between it and the floor with nothing to
                -- rewind from once the tip moved on. Only a floor covers.
                AND NOT s.is_tip
                -- 534 (#2456): a snapshot is a floor for the bodies below it only once its own event is past the grace
                -- window. A snapshot at the tip, taken by the live apply or a rewind, sits above bodies still inside the
                -- window, where a late event may yet land; reaping the bodies below it left that late event with no floor.
                -- Such a snapshot covers nothing until its event ages out, and the reap-driven bootstrap writes the floor
                -- at the reap boundary instead. A snapshot whose event the store no longer holds is long past the window.
                AND NOT EXISTS (
                  SELECT 1 FROM __SCHEMA__.wh_event_store sv
                  LEFT JOIN __SCHEMA__.wh_ephemeral_type_grace sg ON sg.event_type = sv.event_type
                  WHERE sv.event_id = s.snapshot_event_id
                    AND sv.created_at >= NOW() - (COALESCE(sg.grace_seconds, v_ephemeral_grace_seconds) * INTERVAL '1 second')
                )
            )
            -- 403 (#2294): a row the perspective purged covers the bodies of its stream AT OR BEFORE the purge event: they
            -- built state the purge removed, which no rewind of a later, resurrected row can need. Bodies after the purge
            -- stay gated, because the marker can outlive the purge: the runner clears it only after it writes a resurrected
            -- row, so a crash leaves it on a live row, and those bodies feed that row (a mixed read model replays them from
            -- the start). A marker that names no purge event, or one the stream does not hold, has no position to compare,
            -- so it covers nothing. Only the perspective's own marker counts: an operator purge ('*') can stand beside a
            -- row a later Apply resurrected, because a resurrect clears only its own marker.
            AND NOT EXISTS (
              SELECT 1 FROM __SCHEMA__.wh_stream_purge_markers pm
              JOIN __SCHEMA__.wh_event_store pv
                ON pv.event_id = pm.purge_event_id AND pv.stream_id = pm.stream_id
              WHERE pm.stream_id = es.stream_id
                AND pm.perspective_name = ma.target_name
                AND es.version <= pv.version
            )
        );
      GET DIAGNOSTICS v_rows = ROW_COUNT;

      -- Keep the hold table bounded: drop holds whose body is already gone (a Defer whose window lapsed and
      -- was then reaped, or any body reaped by another path). A permanent Cancel keeps body + hold together.
      DELETE FROM __SCHEMA__.wh_event_destruction_hold h
      WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = h.event_id);
    END IF;
    RETURN QUERY SELECT
      'reap_consumed_ephemeral_bodies'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'reap_consumed_ephemeral_bodies'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 8b: Remove the cursors and snapshots of rows their perspective purged (403, #2294)
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- A purge removes state; the cursor and snapshots describe that state, so they go too. Unlike an eviction (211),
    -- which keeps the latest snapshot because the row is rebuilt from it on the next event, a purged row stays purged:
    -- there is nothing to rebuild, and a later event that resurrects it starts a new row. Skipped under debug_mode.
    v_start := clock_timestamp();
    IF v_debug_mode THEN
      v_rows := 0;
    ELSE
      v_rows := __SCHEMA__._wh_remove_purged_row_companions(5000);
    END IF;
    RETURN QUERY SELECT
      'remove_purged_row_companions'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'remove_purged_row_companions'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 9: Reap expired TtlRow perspective rows (E2-4d)
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- TransientStorage.TtlRow perspective rows carry an expires_at (stamped on upsert = now + ttl). Once past,
    -- a row is logically expired (already hidden from lens reads) and is physically deleted here.
    --
    -- 165: driven by the REGISTRY, not the catalog. This enumerated every wh_per_* table carrying an expires_at
    -- column, reasoning that a perspective declaring no lifetime never stamps it so its rows cannot match. True,
    -- and irrelevant to cost: expires_at comes from the shared table template, so EVERY perspective table has
    -- the column, and each took an unindexed DELETE that matched nothing. Measured on a deployed service: 120
    -- tables scanned for the 3 that declare a lifetime, 14,758 ms to delete zero rows -- 98 percent of the whole
    -- maintenance cycle, which itself was the heaviest statement on that database. Another service scanned 81
    -- tables for one declaring perspective. The registry already records the declaration, and
    -- reap_enrolled_perspective_rows (112), reap_perspective_row_caps (113) and
    -- collect_perspective_row_reap_targets (113) all read it; this task was the one place left on the old shape.
    --
    -- row_ttl_seconds rather than row_retention_enrolled: expires_at is stamped by the perspective's own write
    -- path from its TtlRow declaration, so it is live whether or not an operator has acknowledged the retention
    -- program. Gating on the acknowledgement would stop reaping rows that are still being stamped today.
    -- Skipped under debug_mode, like the body reaper.
    v_start := clock_timestamp();
    v_rows := 0;
    IF NOT v_debug_mode THEN
      -- The schema is this function's own, from the substitution baked into its body, never current_schema(): that
      -- is the CALLER's search_path, which on the EF Core driver's (and a pooled) connection is public whatever
      -- schema the service owns. replace() strips the quotes the EF Core driver substitutes (Dapper substitutes
      -- the bare name), so the value compares equal to information_schema.table_schema on both drivers.
      FOR v_per_table IN
        SELECT r.table_name
        FROM __SCHEMA__.wh_perspective_registry r
        WHERE r.row_ttl_seconds IS NOT NULL
          AND EXISTS (
            SELECT 1 FROM information_schema.tables t
            WHERE t.table_schema = replace('__SCHEMA__', '"', '')
              AND t.table_name = r.table_name)
      LOOP
        EXECUTE format(
          'WITH del AS (
             DELETE FROM %I.%I WHERE expires_at IS NOT NULL AND expires_at < NOW()
             RETURNING id)
           SELECT ARRAY(SELECT id FROM del)',
          replace('__SCHEMA__', '"', ''), v_per_table)
          INTO v_per_victims;
        v_per_deleted := cardinality(v_per_victims);
        v_rows := v_rows + v_per_deleted;
        -- Issue #1483: an eviction reclaims storage only. The expired rows' cursors and all but their
        -- latest snapshots go with them (the helper above), so the next event on the stream rebuilds the row.
        PERFORM __SCHEMA__._wh_evict_perspective_row_companions(v_per_table, v_per_victims);
      END LOOP;
    END IF;
    RETURN QUERY SELECT
      'reap_expired_perspective_rows'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'reap_expired_perspective_rows'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 10: Purge expired instance-eviction tombstones (migration 106)
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- The tombstone in wh_instance_evictions only needs to survive long enough for a genuinely
    -- paused instance to resume and be correctly refused. Once it is older than the retention
    -- window, either the instance is long dead for real, or, since instance ids are generated
    -- per PROCESS, not per deployment slot, anything still calling with that id is not the same
    -- process that was reaped. Keeping the row past that point only grows the table. Not gated on
    -- debug_mode: this is instance-identity bookkeeping, not forensic message data (same treatment
    -- as Task 6's abandoned-active-stream purge).
    v_start := clock_timestamp();
    DELETE FROM __SCHEMA__.wh_instance_evictions
    WHERE evicted_at < NOW() - (v_instance_eviction_retention_hours * INTERVAL '1 hour');
    GET DIAGNOSTICS v_rows = ROW_COUNT;
    RETURN QUERY SELECT
      'purge_instance_evictions'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      'ok'::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'purge_instance_evictions'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 11: Purge settled dead letters
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- Recovered(3) means the message was successfully re-driven, so the row is a receipt rather than
    -- work. Every other status is either unresolved or a deliberate human hold, and none of those may
    -- be discarded on age alone. Skipped under debug_mode, where the operator asked to keep evidence.
    -- 422 (#2174): its retention is read here, inside this task, not in Task 4, so a failure there cannot leave it unset.
    SELECT COALESCE(
      (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'dead_letter_retention_days'),
      7
    ) INTO v_dead_letter_retention_days;

    v_start := clock_timestamp();
    IF v_debug_mode THEN
      v_rows := 0;
    ELSE
      -- Retention keys on when the row SETTLED (#682): a backlog older than the window would
      -- otherwise have its receipts deleted within one maintenance cycle of recovering ,
      -- recovered counts went BACKWARDS while a drain made real progress. recovered_at is
      -- NULL only on legacy rows settled before it was stamped; those fall back to the
      -- original failure time rather than living forever.
      -- A row referenced by an UNRESOLVED campaign's probe_ids is evidence, not clutter:
      -- deleting it resolves the campaign on an empty evidence set (see 127's evaluate).
      DELETE FROM __SCHEMA__.wh_dead_letters d
      WHERE d.recovery_status = 3
        AND COALESCE(d.recovered_at, d.dead_lettered_at) < NOW() - (v_dead_letter_retention_days || ' days')::INTERVAL
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_dlq_probe_campaigns c
          WHERE c.verdict = 0 AND d.dead_letter_id = ANY(c.probe_ids)
        );
      GET DIAGNOSTICS v_rows = ROW_COUNT;
    END IF;
    RETURN QUERY SELECT
      'purge_recovered_dead_letters'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'purge_recovered_dead_letters'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 13: Settle orphaned perspective-event DEAD LETTERS (issue #687)
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- Task 12 reaps orphans still in wh_perspective_events. A row that was dead-lettered before
    -- its event vanished sits in wh_dead_letters instead, held forever: recovery would re-drive
    -- it into an empty join, and generation replay excludes held rows by design. When the row's
    -- ENTIRE source stream is absent from wh_event_store, every event of it is gone, so the
    -- perspective work is unrecoverable, settle it (Recovered + note, same disposition as the
    -- disabled-subsystem discard) so the ledger records the disposal and retention ages it out.
    -- The whole-stream predicate needs no per-event lookup and has no false positives: a stream
    -- with any surviving event is left for review (a genuine apply failure, not an orphan). Age-
    -- gated on dead_lettered_at by the same grace window so a stream still being written is safe.
    -- Operator holds (operator_disposition 2/3) are respected.
    v_start := clock_timestamp();
    UPDATE __SCHEMA__.wh_dead_letters dl
    SET recovery_status = 3,  -- Recovered: settled, eligible for the retention purge
        recovered_at    = NOW(),
        operator_notes  = COALESCE(operator_notes || E'\n', '')
          || 'auto-settled by maintenance: orphaned perspective event, source stream absent from event store'
    WHERE dl.source_table = 'wh_perspective_events'
      AND dl.recovered_at IS NULL
      AND dl.recovery_status NOT IN (3, 4)
      AND dl.operator_disposition NOT IN (2, 3)
      AND dl.stream_id IS NOT NULL
      AND dl.dead_lettered_at < NOW() - (v_orphan_grace_hours * INTERVAL '1 hour')
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = dl.stream_id
      );
    GET DIAGNOSTICS v_rows = ROW_COUNT;
    RETURN QUERY SELECT
      'settle_orphaned_perspective_dead_letters'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      'ok'::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'settle_orphaned_perspective_dead_letters'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 14: Prune idle collective ordering heads (190)
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- A head only matters while the next collective on its key could still be published and the one it
    -- names could still be in flight to a receiver. A key idle for the retention window (wh_settings
    -- 'collective_ordering_head_retention_days', default 7) is forgotten: its next collective goes out
    -- unlinked and applies at once, which is right, because its predecessor applied days ago. Pruning by
    -- idleness bounds the table by the keys in use within the window, not by every key ever used.
    SELECT COALESCE(
      (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'collective_ordering_head_retention_days'),
      7
    ) INTO v_ordering_head_retention_days;
    v_start := clock_timestamp();
    DELETE FROM __SCHEMA__.wh_collective_ordering_heads h
    WHERE h.updated_at < NOW() - (v_ordering_head_retention_days * INTERVAL '1 day');
    GET DIAGNOSTICS v_rows = ROW_COUNT;
    RETURN QUERY SELECT
      'prune_collective_ordering_heads'::TEXT,
      v_rows,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      'ok'::TEXT;
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'prune_collective_ordering_heads'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 15: Bound the ledgers that have no other delete path (221)
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    RETURN QUERY SELECT * FROM __SCHEMA__.reap_unbounded_ledgers();
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'reap_unbounded_ledgers'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;

  -- ========================================
  -- Task 16: Reap superseded events (295, #1729)
  -- ========================================
  -- 422 (#2174): its own block. A failure rolls back this task alone and is reported as its row; the next task runs.
  v_start := clock_timestamp();
  BEGIN
    -- Last, after the purges above: it writes none of the work tables, only the event store, its bodies, the stream
    -- digests, lapsed destruction holds and its own queue, so it adds no table to the canonical lock order.
    RETURN QUERY SELECT * FROM __SCHEMA__.wh_reap_superseded_events();
  EXCEPTION WHEN OTHERS THEN
    RETURN QUERY SELECT
      'wh_reap_superseded_events'::TEXT,
      0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      ('failed: ' || SQLERRM)::TEXT;
  END;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_perform_maintenance(UUID[]) IS
  '1262 (#3044): the stuck inbox purge deletes the deduplication rows of the rows it purges, first, so a message purged '
  'unprocessed is accepted when delivered again. '
  '620 (#2463): a tip snapshot (is_tip) never covers a body for the reap; only a floor does. '
  '534 (#2456): the ephemeral reap counts a snapshot as covering the bodies at or below it only once the snapshot''s own '
  'event is past its grace window (or no longer held), so a snapshot above bodies still inside the window is no floor. '
  '422 (#2174): each task runs in its own block; one that raises is rolled back alone and reported as its own row with '
  'status ''failed: <error>'' and 0 rows, and the remaining tasks run and commit. Cancellation is not caught. '
  '421 (#2173): the completed-outbox, stuck-inbox, completed perspective-event and deduplication purges each delete at '
  'most a batch per call (wh_settings completed_outbox_purge_batch_size, stuck_inbox_purge_batch_size, '
  'completed_perspective_event_purge_batch_size, deduplication_purge_batch_size; default 50000, never below 1). '
  'The maintenance tasks (perform_maintenance''s body from 310, #1999). p_ephemeral_reap_event_ids restricts Task 8''s '
  'ephemeral body reap to the bodies the destruction hook and the compaction handler were given; every other gate still '
  'applies to them. NULL reaps every eligible body, for a cycle that ran no hook or handler. 366: the completed-inbox '
  'purge deletes at most wh_settings.completed_inbox_purge_batch_size rows per call (default 50000, never below 1). 403: '
  'a perspective''s purge marker covers its stream''s bodies at or before its purge event, Task 8b removes a purged row''s cursor and snapshots, and a '
  'perspective with a no_rewind_floor marker association holds no body back.';
