-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1470_PgPartmanSplitsDefaultPartitionBeforeCreateParent.sql (#3208):
-- restores 246's wh_partition_partman definition verbatim.
-- Objects: wh_partition_partman
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_partition_partman');

-- <docs>operations/infrastructure/partitioned-ledgers#pg-partman</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:TheFirstPass_RegistersTheTableOnce_FromTheFirstUncoveredInterval_AndMaintainsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:AUuidKey_IsRegisteredWithTheVersion7EncoderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:RetentionSetOnTheTable_IsTurnedBackOff_SoTheBuiltInDropCarriesSignalsFirstAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:AConvertedTablesOldestPartition_IsReboundedFromTheSmallestKey_InThreeStepsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:WithoutPgPartman_ThePassRaisesNamingTheSettingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:APlainTable_IsSkippedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/PgPartmanPartitionSqlTests.cs:ANegativeAhead_IsRejectedAsync</tests>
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
  'Issue #1752: one table''s pg_partman pass: re-bounds a MINVALUE partition first (_wh_partition_rebound), registers '
  'the table with create_parent once (premake p_ahead, no default table, automatic maintenance off), keeps premake, '
  'clock-made partitions and retention off in part_config, then calls run_maintenance for it. wh_partition_maintain '
  'still drops expired partitions, carrying unconsumed signals first. Never waits for a lock of its own.';
