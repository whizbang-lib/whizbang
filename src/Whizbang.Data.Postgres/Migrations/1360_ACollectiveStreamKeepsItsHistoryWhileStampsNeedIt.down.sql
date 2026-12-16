-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1360_ACollectiveStreamKeepsItsHistoryWhileStampsNeedIt.sql (#3028, phase 5), reversible:
-- wh_delete_stream_archive goes back to 1353 (no collective-stream gate, no stamp prune) and reap_unbounded_ledgers to 440
-- (the apply-record sweep no longer asks about stamps or absences); the prune's cursor setting, the functions, the
-- trigger, the column, the indexes and the loss report go.
-- Objects: ix_collective_stamps_apply, wh_collective_apply_progress.collective_stream_id,
--          _wh_collective_apply_progress_stream, wh_collective_apply_progress_stream,
--          ix_collective_apply_progress_stream, _wh_collective_apply_holds_stamps, _wh_collective_apply_awaits_return,
--          _wh_prune_collective_absences_of_stream, wh_collective_stream_dependents,
--          wh_collective_retention_losses, wh_record_collective_retention_losses, wh_delete_collective_stamps_of_streams,
--          _wh_collective_stamp_floor, _wh_prune_collective_stamps_of_stream, wh_prune_collective_stamps,
--          wh_collective_stamp_stats, wh_delete_stream_archive,
--          reap_unbounded_ledgers
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- wh_delete_stream_archive: back to its 1353 definition.
SELECT __SCHEMA__.drop_all_overloads('wh_delete_stream_archive');
-- <docs>fundamentals/events/archive-store#deleting-an-archive</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Delete_RemovesTheArchivedCopy_TheTombstoneStillBlocksReuseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRebuildSqlTests.cs:Extents_TellAStreamWhoseArchiveWasDeleted_FromOneThatNeverHadAnArchiveAsync</tests>
-- <docs>fundamentals/events/archive-store#perspective-rows</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:DeletingTheArchive_DeletesTheArchivedRowWithItAsync</tests>
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_delete_stream_archive(p_stream_id UUID)
RETURNS BIGINT AS $$
DECLARE
  v_deleted BIGINT;
BEGIN
  DELETE FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id;
  GET DIAGNOSTICS v_deleted = ROW_COUNT;
  DELETE FROM __SCHEMA__.wh_event_archive_cursors p WHERE p.stream_id = p_stream_id;
  -- 299 (#1739): an archived perspective row is part of the archive; nothing can bring it back without the events.
  DELETE FROM __SCHEMA__.wh_event_archive_rows ar WHERE ar.stream_id = p_stream_id;
  -- 1353 (#3028 addendum A.7): with its archive gone the stream's records can never return from it, so their open
  -- absences close: a record of the stream made later is a new one, not a return to catch up.
  DELETE FROM __SCHEMA__.wh_collective_absences a
  WHERE a.row_id = p_stream_id AND a.returned_mark IS NULL AND a.kind IN (2, 3);
  -- The tombstone stays, without a locator: the versions were seen downstream and are never reused. A row that named an
  -- archive records that its archive was deleted (#1958), so a rebuild never reads the stream as one never archived.
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET archive_locator = NULL,
      archive_deleted_at = CASE WHEN l.archive_locator IS NOT NULL THEN NOW() ELSE l.archive_deleted_at END
  WHERE l.stream_id = p_stream_id;
  RETURN v_deleted;
END;
$$ LANGUAGE plpgsql;

-- reap_unbounded_ledgers: back to its 440 definition.
-- <docs>fundamentals/workers/maintenance-steps#ledger-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:Log_OlderThanTheWindow_IsRemoved_YoungerIsKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:Log_ConfiguredWindow_IsHonoredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:ScheduleRuns_OlderThanTheWindow_AreRemoved_ButTheNewestRunOfEachScheduleIsKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:StreamPurgeAudit_IsKeptForeverByDefault_AndBoundedWhenConfiguredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:IntegrityLedger_IsTrimmedToTheConfiguredCount_NewestKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:DebugMode_KeepsEveryLedgerRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LogPartitionConversionTests.cs:OnceConverted_RetentionDropsPartitions_InsteadOfDeletingRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LogPartitionConversionTests.cs:AConvertedLog_WithPartitioningSwitchedOff_IsStillBoundedByTheRowDeleteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LogPartitionConversionTests.cs:OnceManaged_TheRowDeleteSweepsOnlyTheDefaultPartition_AndLeavesPartitionsToTheDropAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LogPartitionConversionTests.cs:OnceManaged_WithoutADefaultPartition_TheRowDeleteSkipsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPartitionManagerSqlTests.cs:TheLog_OnceManaged_IsSweptInItsDefaultPartitionOnlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyProgressSqlTests.cs:TheSweep_RemovesAFinishedRecordPastTheHorizon_AndKeepsAYoungerOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyProgressSqlTests.cs:TheSweep_HonorsTheConfiguredHorizonAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyProgressSqlTests.cs:TheSweep_KeepsAFinishedRecord_WhileItsWorkRowIsPendingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyProgressSqlTests.cs:TheSweep_KeepsUnfinishedAndAbandonedRecords_AndTheFinishedRecordsOfADeadLetteredCollectiveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyProgressSqlTests.cs:TheSweep_UnderDebugMode_KeepsEveryRecordAsync</tests>
-- <docs>data/event-store#retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MetadataDistillationSqlTests.cs:Retention_EachWindow_RemovesOnlyWhatIsPastItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MetadataDistillationSqlTests.cs:Retention_DebugMode_RemovesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LedgerDefaultPartitionSweepTests.cs:TheTraceSweep_IsBoundedPerCall_AndTheNextCallGoesOnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LedgerDefaultPartitionSweepTests.cs:ADrainedDefaultPartition_IsTruncated_AndAnotherIsLeftAloneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.reap_unbounded_ledgers(p_batch_size INTEGER DEFAULT 5000)
RETURNS TABLE(
  task_name TEXT,
  rows_affected BIGINT,
  duration_ms DOUBLE PRECISION,
  status TEXT
) AS $$
DECLARE
  v_debug_mode BOOLEAN;
  v_start TIMESTAMPTZ;
  v_rows BIGINT;
  v_batch BIGINT;
  v_log_days INTEGER;
  v_run_days INTEGER;
  v_audit_days INTEGER;
  v_ledger_max INTEGER;
  v_log_relation TEXT;
  v_log_default BOOLEAN;
  v_progress_days INTEGER;
  v_staging_days INTEGER;   -- 286
  v_trace_days INTEGER;     -- 286
  v_route_days INTEGER;     -- 286
  v_relation TEXT;          -- 286: the relation a partitioned ledger's row sweep works on
  v_max_batches INTEGER;    -- 440: batches one task deletes at most per call
  v_batches INTEGER;        -- 440
  v_capped BOOLEAN;         -- 440: the task stopped at v_max_batches with rows still past its window
  v_truncated BOOLEAN;      -- 440: a drained default partition was truncated
BEGIN
  SELECT COALESCE(
    (SELECT setting_value::BOOLEAN FROM __SCHEMA__.wh_settings WHERE setting_key = 'debug_mode'), FALSE)
    INTO v_debug_mode;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'log_retention_days'), 14)
    INTO v_log_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'schedule_run_retention_days'), 30)
    INTO v_run_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'stream_purge_audit_retention_days'), 0)
    INTO v_audit_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'integrity_ledger_max_entries'), 100000)
    INTO v_ledger_max;
  -- 286 (#1726): the staged metadata, trace and route windows.
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'metadata_staging_days'), 2)
    INTO v_staging_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'trace_retention_days'), 30)
    INTO v_trace_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'route_idle_days'), 365)
    INTO v_route_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'collective_apply_progress_retention_days'), 7)
    INTO v_progress_days;
  -- 440 (#2321): each task deletes at most this many batches per call, so one cycle's work is bounded however large a
  -- backlog is (a default partition holding weeks of traces was swept in one unbounded loop); the rest goes next cycle.
  SELECT GREATEST(COALESCE(
    (SELECT CASE WHEN btrim(setting_value) ~ '^[0-9]{1,9}$' THEN btrim(setting_value)::INTEGER END
     FROM __SCHEMA__.wh_settings WHERE setting_key = 'ledger_sweep_max_batches'), 20), 1)
    INTO v_max_batches;
  -- 238: the relation the wh_log row delete works on (233): wh_log itself while it is plain or partition maintenance
  -- is off; once it is partitioned and maintained, only its default partition, which holds the rows no partition
  -- covers and which no partition drop ever reaches; NULL when a maintained wh_log has no default partition.
  v_log_relation := __SCHEMA__.wh_partition_sweep_relation('wh_log');
  SELECT COALESCE((SELECT c.relispartition FROM pg_class c WHERE c.oid = to_regclass(v_log_relation)), FALSE)
    INTO v_log_default;

  -- wh_log, by logged_at (indexed, 028; a partition inherits the parent's index).
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode AND v_log_relation IS NOT NULL THEN
    LOOP
      EXECUTE format(
        'DELETE FROM %s WHERE log_id IN (SELECT l.log_id FROM %s l WHERE l.logged_at < $1 LIMIT $2)',
        v_log_relation, v_log_relation)
        USING NOW() - (v_log_days * INTERVAL '1 day'), p_batch_size;
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  -- 440 (#2321): a default partition this sweep has drained gives its space back (indexes included).
  v_truncated := FALSE;
  IF NOT v_debug_mode AND v_log_relation IS NOT NULL THEN
    v_truncated := __SCHEMA__._wh_truncate_drained_default_partition(v_log_relation);
  END IF;
  RETURN QUERY SELECT
    'purge_old_log_entries'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE
      WHEN v_debug_mode THEN 'skipped (debug_mode=true)'
      WHEN v_log_relation IS NULL THEN 'skipped (partitioned: no default partition)'
      WHEN v_log_default THEN 'ok (partitioned: the default partition only; expired partitions are dropped)'
      ELSE 'ok'
    END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;

  -- wh_schedule_runs, by fired_at, never a schedule's newest run (the (schedule_id, fired_at DESC) index, 066,
  -- answers "is there a newer run" for each candidate).
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode THEN
    LOOP
      DELETE FROM __SCHEMA__.wh_schedule_runs
      WHERE run_id IN (
        SELECT r.run_id FROM __SCHEMA__.wh_schedule_runs r
        WHERE r.fired_at < NOW() - (v_run_days * INTERVAL '1 day')
          AND EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_schedule_runs newer
            WHERE newer.schedule_id = r.schedule_id AND newer.fired_at > r.fired_at)
        LIMIT p_batch_size);
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  v_truncated := FALSE;
  RETURN QUERY SELECT
    'purge_old_schedule_runs'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;

  -- wh_stream_purge_audit, by purged_at, only when an operator set a window.
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode AND v_audit_days > 0 THEN
    DELETE FROM __SCHEMA__.wh_stream_purge_audit a
    WHERE a.purged_at < NOW() - (v_audit_days * INTERVAL '1 day');
    GET DIAGNOSTICS v_rows = ROW_COUNT;
  END IF;
  RETURN QUERY SELECT
    'purge_old_stream_purge_audit'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE
      WHEN v_debug_mode THEN 'skipped (debug_mode=true)'
      WHEN v_audit_days = 0 THEN 'kept (stream_purge_audit_retention_days=0)'
      ELSE 'ok'
    END::TEXT;

  -- wh_integrity_ledger, to its row cap, by the trim 090 shipped.
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode THEN
    v_rows := __SCHEMA__.wh_integrity_ledger_trim(v_ledger_max);
  END IF;
  RETURN QUERY SELECT
    'trim_integrity_ledger'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END::TEXT;

  -- 279: wh_collective_apply_progress, a finished record once it is past its horizon (by applied_at) and the work row
  -- of its collective is no longer pending, so a re-delivery of a pending collective still finds its finished apply.
  -- Never an abandoned record, nor a finished record of a collective that has one: those go with the dead letter.
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode THEN
    LOOP
      DELETE FROM __SCHEMA__.wh_collective_apply_progress d
      WHERE (d.event_id, d.entry_key) IN (
        SELECT p.event_id, p.entry_key FROM __SCHEMA__.wh_collective_apply_progress p
        WHERE p.completed
          AND NOT p.abandoned
          AND p.applied_at < NOW() - (v_progress_days * INTERVAL '1 day')
          AND NOT EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_collective_apply_progress a
            WHERE a.event_id = p.event_id AND a.abandoned)
          AND NOT EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
            WHERE pe.event_id = p.event_id AND pe.processed_at IS NULL AND pe.perspective_name = '__collective__')
        LIMIT p_batch_size);
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  v_truncated := FALSE;
  RETURN QUERY SELECT
    'purge_collective_apply_progress'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;

  -- 286 (#1726): staged metadata maintenance has not distilled, by recorded_at, on the relation the partition manager
  -- leaves to the row sweep (the table, or its default partition once partitioned and maintained).
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  v_relation := __SCHEMA__.wh_partition_sweep_relation('wh_event_metadata_staging');
  IF NOT v_debug_mode AND v_relation IS NOT NULL THEN
    LOOP
      EXECUTE format(
        'DELETE FROM %s s WHERE (s.event_id, s.recorded_at) IN (SELECT x.event_id, x.recorded_at FROM %s x WHERE x.recorded_at < $1 LIMIT $2)',
        v_relation, v_relation)
        USING NOW() - (v_staging_days * INTERVAL '1 day'), p_batch_size;
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  -- 440 (#2321): a default partition this sweep has drained gives its space back (indexes included).
  v_truncated := FALSE;
  IF NOT v_debug_mode AND v_relation IS NOT NULL THEN
    v_truncated := __SCHEMA__._wh_truncate_drained_default_partition(v_relation);
  END IF;
  RETURN QUERY SELECT
    'purge_old_staged_metadata'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE
      WHEN v_debug_mode THEN 'skipped (debug_mode=true)'
      WHEN v_relation IS NULL THEN 'skipped (partitioned: no default partition)'
      ELSE 'ok'
    END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;

  -- 286 (#1726): traces past their window, the same way.
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  v_relation := __SCHEMA__.wh_partition_sweep_relation('wh_traces');
  IF NOT v_debug_mode AND v_relation IS NOT NULL THEN
    LOOP
      EXECUTE format(
        'DELETE FROM %s t WHERE (t.event_id, t.recorded_at) IN (SELECT x.event_id, x.recorded_at FROM %s x WHERE x.recorded_at < $1 LIMIT $2)',
        v_relation, v_relation)
        USING NOW() - (v_trace_days * INTERVAL '1 day'), p_batch_size;
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  -- 440 (#2321): a default partition this sweep has drained gives its space back (indexes included).
  v_truncated := FALSE;
  IF NOT v_debug_mode AND v_relation IS NOT NULL THEN
    v_truncated := __SCHEMA__._wh_truncate_drained_default_partition(v_relation);
  END IF;
  RETURN QUERY SELECT
    'purge_old_traces'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE
      WHEN v_debug_mode THEN 'skipped (debug_mode=true)'
      WHEN v_relation IS NULL THEN 'skipped (partitioned: no default partition)'
      ELSE 'ok'
    END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;

  -- 286 (#1726): routes not taken for route_idle_days (idx_routes_last_seen). A route still taken is never removed.
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode THEN
    LOOP
      DELETE FROM __SCHEMA__.wh_routes
      WHERE route_id IN (
        SELECT r.route_id FROM __SCHEMA__.wh_routes r
        WHERE r.last_seen < NOW() - (v_route_days * INTERVAL '1 day')
        LIMIT p_batch_size);
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  v_truncated := FALSE;
  RETURN QUERY SELECT
    'purge_idle_routes'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;
END;
$$ LANGUAGE plpgsql;

DROP FUNCTION IF EXISTS __SCHEMA__.wh_collective_stamp_stats();
DROP FUNCTION IF EXISTS __SCHEMA__.wh_prune_collective_stamps(INTEGER);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_prune_collective_stamps_of_stream(UUID, INTEGER);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_collective_stamp_floor(UUID);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_delete_collective_stamps_of_streams(UUID[], BOOLEAN);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_record_collective_retention_losses(UUID[], TEXT, UUID, TEXT, TEXT, BOOLEAN);
DROP TABLE IF EXISTS __SCHEMA__.wh_collective_retention_losses;
DROP FUNCTION IF EXISTS __SCHEMA__.wh_collective_stream_dependents(UUID[]);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_collective_apply_holds_stamps(BIGINT);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_collective_apply_awaits_return(BIGINT, INTEGER, UUID);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_prune_collective_absences_of_stream(UUID, INTEGER);
DROP TRIGGER IF EXISTS wh_collective_apply_progress_stream ON __SCHEMA__.wh_collective_apply_progress;
DROP FUNCTION IF EXISTS __SCHEMA__._wh_collective_apply_progress_stream();
DROP INDEX IF EXISTS __SCHEMA__.ix_collective_apply_progress_stream;
-- RECLAIM: not required: wh_collective_apply_progress is small (finished records go after seven days) and is rewritten
-- by its own churn.
ALTER TABLE __SCHEMA__.wh_collective_apply_progress DROP COLUMN IF EXISTS collective_stream_id;
DROP INDEX IF EXISTS __SCHEMA__.ix_collective_stamps_apply;
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'collective_stamp_prune_cursor';
