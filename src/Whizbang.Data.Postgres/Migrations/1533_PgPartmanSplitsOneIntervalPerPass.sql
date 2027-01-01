-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1533_PgPartmanSplitsOneIntervalPerPass.sql
-- Date: 2026-12-19
-- Description: 1470 (#3208) moves the rows a DEFAULT partition caught out into range partitions before registering the
--              table with pg_partman, which runs on existing databases too (one stuck on #3208, or one switching to the
--              pg_partman strategy). It did every conflicting interval, create_parent and run_maintenance in one
--              statement, so once its NOWAIT lock on _default was granted, ACCESS EXCLUSIVE on _default was held through
--              every move, every ATTACH, create_parent and run_maintenance, and on a large _default (wh_receptor_handled)
--              inserts were blocked that whole time (#3220).
--
--              wh_partition_partman (redefined) splits one interval per pass and returns 'split' without calling
--              pg_partman; the pass is its own statement, so the split commits and releases _default, and the
--              maintenance cycle runs the pass again (PartitionMaintenance repeats it while it splits). create_parent
--              and run_maintenance run only in a pass that split nothing. The new partition carries its bounds as a
--              CHECK constraint while it is attached, so ATTACH does not scan it; the constraint is dropped once the
--              partition constraint says the same. The interval steps use interval arithmetic, not epoch seconds.
--
--              What remains under the lock is PostgreSQL's own: attaching or creating any partition while a default
--              partition exists takes ACCESS EXCLUSIVE on the default partition and scans it for rows of the new range
--              (unless a valid CHECK constraint on it excludes them, which a catch-all default cannot carry), both for
--              this split and for the partitions pg_partman creates. It is now held for one interval at a time.
--
-- Reversal: reversible (the down file restores 1470's definition verbatim; partitions made stay).
-- Dependencies: 1470 (wh_partition_partman), 226 (_wh_partition_start), 233 (_wh_partition_bound, _wh_partition_bound_at),
--               237 (_wh_partition_storage)
-- Objects: wh_partition_partman
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('wh_partition_partman');

-- One table's pg_partman pass: re-bounds a MINVALUE partition first (_wh_partition_rebound); while an existing DEFAULT
-- partition holds rows of the intervals pg_partman will attach, splits one interval per pass ('split', committed by the
-- caller's statement, which runs the pass again) (#3220); then registers with create_parent once, keeps premake,
-- clock-made partitions and retention off in part_config, and calls run_maintenance. Never waits for a lock.
-- <docs>operations/infrastructure/partitioned-ledgers#pg-partman</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:TheFirstPass_RegistersTheTableOnce_FromTheFirstUncoveredInterval_AndMaintainsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:AUuidKey_IsRegisteredWithTheVersion7EncoderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:RetentionSetOnTheTable_IsTurnedBackOff_SoTheBuiltInDropCarriesSignalsFirstAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:AConvertedTablesOldestPartition_IsReboundedFromTheSmallestKey_InThreeStepsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:WithoutPgPartman_ThePassRaisesNamingTheSettingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:APlainTable_IsSkippedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:ANegativeAhead_IsRejectedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:AFreshTableWithDefaultHoldingTodaysRows_SucceedsOnFirstPass_AndMovesRowsIntoRangePartitionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:AFreshUuidTableWithDefaultHoldingTodaysRows_SucceedsOnFirstPass_AndMovesRowsIntoRangePartitionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:AFreshTableWithDefaultHoldingRows_WhileDefaultIsInUse_IsDeferred_WithoutCallingCreateParentAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:AFreshTableWithDefaultHoldingAheadRows_SucceedsOnFirstPass_AndMovesAllConflictingRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:AFreshTableWithEmptyOrHistoricalOnlyDefault_DoesNotSplitBeforeCreateParentAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:ASplit_CommitsOnItsOwn_AndCreateParentRunsInALaterPass_WithTheDefaultUnlockedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:AMonthInterval_IsRefusedBeforeAnyRowMovesAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PgPartmanPartitionMaintenanceTests.cs:FirstPass_WhenPartmanSplitsDefaultAndMaintains_LogsZeroWarningsAndNoStackTraceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_partition_partman(
  p_table TEXT,
  p_interval INTERVAL,
  p_ahead INTEGER,
  p_partman_schema TEXT DEFAULT NULL,
  p_now TIMESTAMPTZ DEFAULT NOW()
) RETURNS TABLE(
  action TEXT,
  partition_name TEXT
) AS $$
DECLARE
  v_partman TEXT;
  v_nsp OID;
  v_schema TEXT;
  v_parent OID;
  v_key TEXT;
  v_type REGTYPE;
  v_rebound TEXT;
  v_parent_name TEXT;
  v_registered BOOLEAN;
  v_start TIMESTAMPTZ;
  v_default OID;
  v_has_default_rows BOOLEAN;
  v_lo TIMESTAMPTZ;
  v_hi TIMESTAMPTZ;
  v_storage TEXT[];
  v_with TEXT;
  v_name TEXT;
  v_encoding TEXT := '';
  v_changed INTEGER;
BEGIN
  IF p_ahead IS NULL OR p_ahead < 0 THEN
    RAISE EXCEPTION 'p_ahead must be zero or greater (was %)', p_ahead USING ERRCODE = 'invalid_parameter_value';
  END IF;
  v_partman := COALESCE(p_partman_schema,
    (SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'pg_partman'));
  IF v_partman IS NULL THEN
    RAISE EXCEPTION 'pg_partman is not installed in this database, and Whizbang:Workers:Maintenance:Partitioning:Strategy uses it'
      USING ERRCODE = 'undefined_object',
            HINT = 'Install pg_partman, or set Whizbang:Workers:Maintenance:Partitioning:Strategy to Auto or BuiltIn.';
  END IF;

  -- The table is looked up in the schema wh_settings lives in, never the caller's search_path (README rule 14).
  SELECT c.relnamespace INTO v_nsp FROM pg_class c WHERE c.oid = '__SCHEMA__.wh_settings'::regclass;
  SELECT n.nspname INTO v_schema FROM pg_namespace n WHERE n.oid = v_nsp;
  SELECT c.oid INTO v_parent FROM pg_class c WHERE c.relnamespace = v_nsp AND c.relname = p_table AND c.relkind = 'p';
  IF v_parent IS NULL
     OR NOT pg_try_advisory_xact_lock(hashtextextended('wh_partition:' || v_schema || '.' || p_table, 0)) THEN
    RETURN QUERY SELECT 'skipped'::TEXT, p_table;
    RETURN;
  END IF;

  v_rebound := __SCHEMA__._wh_partition_rebound(p_table);
  IF v_rebound <> 'none' THEN
    RETURN QUERY SELECT v_rebound, p_table;
    IF v_rebound <> 'rebounded' THEN
      RETURN;
    END IF;
  END IF;

  SELECT a.attname, a.atttypid::REGTYPE INTO v_key, v_type
  FROM pg_partitioned_table pt
  JOIN pg_attribute a ON a.attrelid = pt.partrelid AND a.attnum = pt.partattrs[0]
  WHERE pt.partrelid = v_parent;
  v_parent_name := v_schema || '.' || p_table;
  EXECUTE format('SELECT EXISTS (SELECT 1 FROM %I.part_config WHERE parent_table = %L)', v_partman, v_parent_name)
    INTO v_registered;

  IF NOT v_registered THEN
    -- pg_partman starts at the first interval no partition covers yet: a converted table's oldest partition holds the
    -- interval it was converted in, and the built-in manager may already have created some ahead.
    v_start := __SCHEMA__._wh_partition_start(p_now, p_interval);
    WHILE EXISTS (
      SELECT 1 FROM pg_inherits i
      JOIN pg_class c ON c.oid = i.inhrelid
      CROSS JOIN LATERAL regexp_match(pg_get_expr(c.relpartbound, c.oid), '^FOR VALUES FROM \((.+)\) TO \((.+)\)$') m
      WHERE i.inhparent = v_parent
        AND __SCHEMA__._wh_partition_bound_at(m[1], v_type) < v_start + p_interval
        AND __SCHEMA__._wh_partition_bound_at(m[2], v_type) > v_start) LOOP
      v_start := v_start + p_interval;
    END LOOP;

    -- #3208, 1533 (#3220): a table created with only a DEFAULT partition (wh_event_metadata_staging,
    -- wh_receptor_handled) catches rows in _default before the first maintenance cycle runs, and create_parent /
    -- run_maintenance cannot attach a range that _default holds rows of. While _default holds rows anywhere in
    -- [v_start, v_start + (p_ahead + 2) intervals), this pass splits only the interval at v_start (moving the rows it
    -- holds, if any) and returns 'split' without calling pg_partman: the statement commits, releasing _default, and the
    -- caller runs the pass again, which starts one interval later. So _default is held for one interval's move and
    -- attach at a time, never through another interval's or through create_parent and run_maintenance.
    SELECT i.inhrelid INTO v_default
    FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid
    WHERE i.inhparent = v_parent AND pg_get_expr(c.relpartbound, c.oid) = 'DEFAULT';
    IF v_default IS NOT NULL THEN
      -- Interval arithmetic, never epoch seconds: the steps are the interval's own.
      EXECUTE format('SELECT EXISTS (SELECT 1 FROM %s WHERE %I >= %L::%s AND %I < %L::%s)',
        v_default::regclass, v_key, __SCHEMA__._wh_partition_bound(v_start, v_type), v_type,
        v_key, __SCHEMA__._wh_partition_bound(v_start + p_interval * (p_ahead + 2), v_type), v_type)
        INTO v_has_default_rows;
      IF v_has_default_rows THEN
        v_lo := v_start;
        v_hi := v_start + p_interval;
        v_storage := __SCHEMA__._wh_partition_storage(p_table);
        v_with := CASE WHEN v_storage IS NULL THEN '' ELSE ' WITH (' || array_to_string(v_storage, ', ') || ')' END;
        v_name := p_table || '_p' || to_char(v_lo,
          CASE WHEN date_trunc('day', p_interval) = p_interval THEN 'YYYYMMDD' ELSE 'YYYYMMDD"_"HH24MI' END);
        BEGIN
          -- The new partition, with its bounds as a CHECK constraint, so ATTACH proves them without scanning it.
          EXECUTE format('CREATE TABLE %I.%I (LIKE %I.%I INCLUDING DEFAULTS INCLUDING CONSTRAINTS INCLUDING STORAGE)%s',
            v_schema, v_name, v_schema, p_table, v_with);
          EXECUTE format('ALTER TABLE %I.%I ADD CONSTRAINT %I CHECK (%I IS NOT NULL AND %I >= %L::%s AND %I < %L::%s)',
            v_schema, v_name, v_name || '_bounds', v_key,
            v_key, __SCHEMA__._wh_partition_bound(v_lo, v_type), v_type,
            v_key, __SCHEMA__._wh_partition_bound(v_hi, v_type), v_type);
          EXECUTE format('LOCK TABLE ONLY %I.%I IN SHARE UPDATE EXCLUSIVE MODE NOWAIT', v_schema, p_table);
          EXECUTE format('LOCK TABLE %s IN ACCESS EXCLUSIVE MODE NOWAIT', v_default::regclass);
          EXECUTE format('WITH moved AS (DELETE FROM %s WHERE %I >= %L::%s AND %I < %L::%s RETURNING *) INSERT INTO %I.%I SELECT * FROM moved',
            v_default::regclass, v_key, __SCHEMA__._wh_partition_bound(v_lo, v_type), v_type,
            v_key, __SCHEMA__._wh_partition_bound(v_hi, v_type), v_type, v_schema, v_name);
          EXECUTE format('ALTER TABLE %I.%I ATTACH PARTITION %I.%I FOR VALUES FROM (%L) TO (%L)',
            v_schema, p_table, v_schema, v_name, __SCHEMA__._wh_partition_bound(v_lo, v_type), __SCHEMA__._wh_partition_bound(v_hi, v_type));
          -- The partition constraint now says the same.
          EXECUTE format('ALTER TABLE %I.%I DROP CONSTRAINT %I', v_schema, v_name, v_name || '_bounds');
          RETURN QUERY SELECT 'split'::TEXT, v_name;
        EXCEPTION WHEN lock_not_available THEN
          RETURN QUERY SELECT 'deferred'::TEXT, v_name;
        END;
        RETURN;
      END IF;
    END IF;

    IF v_type = 'uuid'::REGTYPE THEN
      v_encoding := format(', p_time_encoder := %L, p_time_decoder := %L',
        quote_ident(v_partman) || '.uuid7_time_encoder', quote_ident(v_partman) || '.uuid7_time_decoder');
    END IF;
    -- No default table (the manager keeps its own) and no automatic maintenance (this pass is the maintenance, run by
    -- the instance holding the maintainer duty).
    EXECUTE format('SELECT %I.create_parent(p_parent_table := %L, p_control := %L, p_interval := %L, p_premake := %s, '
      'p_start_partition := %L, p_default_table := false, p_automatic_maintenance := %L, p_jobmon := false%s)',
      v_partman, v_parent_name, v_key, p_interval::TEXT, p_ahead, v_start::TEXT, 'off', v_encoding);
    RETURN QUERY SELECT 'registered'::TEXT, p_table;
  END IF;

  -- Every cycle: premake follows the create-ahead option, partitions are made from the clock even while no row has
  -- reached the newest one, and retention stays off (the built-in drop carries unconsumed signals first).
  EXECUTE format('UPDATE %I.part_config SET premake = %s, infinite_time_partitions = true, retention = NULL '
    'WHERE parent_table = %L AND (premake IS DISTINCT FROM %s OR infinite_time_partitions IS DISTINCT FROM true '
    'OR retention IS NOT NULL)', v_partman, p_ahead, v_parent_name, p_ahead);
  GET DIAGNOSTICS v_changed = ROW_COUNT;
  IF v_changed > 0 AND v_registered THEN
    RETURN QUERY SELECT 'configured'::TEXT, p_table;
  END IF;

  EXECUTE format('SELECT %I.run_maintenance(p_parent_table := %L, p_jobmon := false)', v_partman, v_parent_name);
  RETURN QUERY SELECT 'maintained'::TEXT, p_table;
END;
$$ LANGUAGE plpgsql SET timezone = 'UTC';

COMMENT ON FUNCTION __SCHEMA__.wh_partition_partman(TEXT, INTERVAL, INTEGER, TEXT, TIMESTAMPTZ) IS
  'Issue #1752 / #3208 / #3220: one table''s pg_partman pass: re-bounds a MINVALUE partition first (_wh_partition_rebound); '
  'while an existing DEFAULT partition holds rows of the intervals pg_partman will attach, splits one interval per pass '
  'and returns split (the caller runs the pass again), so the default partition is held for one interval''s move at a '
  'time and never while pg_partman runs; then registers the table with create_parent once (premake p_ahead, no default '
  'table, automatic maintenance off), keeps premake, clock-made partitions and retention off in part_config, and calls '
  'run_maintenance for it. wh_partition_maintain still drops expired partitions, carrying unconsumed signals first. '
  'Never waits for a lock of its own.';
