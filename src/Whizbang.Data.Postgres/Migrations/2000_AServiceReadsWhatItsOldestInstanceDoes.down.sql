-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 2000_AServiceReadsWhatItsOldestInstanceDoes.sql: wh_build_service_keep_set as 931 defined it, whole.
-- Date: 2027-01-01
-- Description: Restores 931's wh_build_service_keep_set, which lists only what the instances registered.


-- ---------------------------------------------------------------------------------------------
-- wh_build_service_keep_set: rebuilds the service's own set from its live instances (union), keeps a member no live
-- instance keeps until the dwell passes, moves the generation when the set changed (a service's first set is generation
-- 1; an empty set before any is no change), and returns the set, whether THIS call moved the generation, and when the
-- next pending shrink is due (NULL when none is pending). The row lock orders concurrent rebuilds.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Build_IsTheUnionOfLiveInstances_WithTheMinimumProtocolLevelAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Build_TypeLeavesOnlyAfterDwell_OnTheDatabaseClockAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperConsumerDirectoryStoreTests.cs:TheStore_KeepsTheDirectory_OnTheDapperSchemaAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_build_service_keep_set(
  p_service_name TEXT,
  p_dwell INTERVAL
) RETURNS TABLE (generation BIGINT, changed BOOLEAN, protocol_level INTEGER, types TEXT[], namespaces TEXT[], shrink_due_in INTERVAL)
LANGUAGE plpgsql
AS $$
DECLARE
  v_now TIMESTAMPTZ := now();
  v_generation BIGINT;
  v_fingerprint TEXT;
  v_types TEXT[];
  v_namespaces TEXT[];
  v_level INTEGER;
  v_new_fingerprint TEXT;
  v_changed BOOLEAN := FALSE;
  v_shrink_due_in INTERVAL;
BEGIN
  INSERT INTO __SCHEMA__.wh_service_keep_sets (service_name) VALUES (p_service_name)
  ON CONFLICT (service_name) DO NOTHING;

  -- One rebuild at a time per service: the row lock orders them, so exactly one sees each change.
  SELECT s.generation, s.fingerprint INTO v_generation, v_fingerprint
  FROM __SCHEMA__.wh_service_keep_sets s
  WHERE s.service_name = p_service_name
  FOR UPDATE;

  -- Instances gone from the registry leave no keep set behind.
  DELETE FROM __SCHEMA__.wh_instance_keep_sets k
  WHERE k.service_name = p_service_name
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_service_instances i WHERE i.instance_id = k.instance_id);

  INSERT INTO __SCHEMA__.wh_keep_set_members (service_name, kind, name, last_kept_at)
  SELECT DISTINCT p_service_name, m.kind, m.name, v_now
  FROM __SCHEMA__.wh_instance_keep_sets k
  JOIN __SCHEMA__.wh_keep_sets s ON s.fingerprint = k.fingerprint
  CROSS JOIN LATERAL (
    SELECT 'type'::TEXT AS kind, t AS name FROM unnest(s.types) t
    UNION ALL
    SELECT 'namespace'::TEXT, n FROM unnest(s.namespaces) n
  ) m
  WHERE k.service_name = p_service_name
    AND k.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
  ON CONFLICT (service_name, kind, name) DO UPDATE SET last_kept_at = EXCLUDED.last_kept_at;

  DELETE FROM __SCHEMA__.wh_keep_set_members m
  WHERE m.service_name = p_service_name AND m.last_kept_at < v_now AND m.last_kept_at <= v_now - p_dwell;

  SELECT
    coalesce(array_agg(m.name ORDER BY m.name COLLATE "C") FILTER (WHERE m.kind = 'type'), ARRAY[]::TEXT[]),
    coalesce(array_agg(m.name ORDER BY m.name COLLATE "C") FILTER (WHERE m.kind = 'namespace'), ARRAY[]::TEXT[]),
    min(m.last_kept_at) FILTER (WHERE m.last_kept_at < v_now) + p_dwell - v_now
  INTO v_types, v_namespaces, v_shrink_due_in
  FROM __SCHEMA__.wh_keep_set_members m
  WHERE m.service_name = p_service_name;

  SELECT coalesce(min(k.protocol_level), 0) INTO v_level
  FROM __SCHEMA__.wh_instance_keep_sets k
  WHERE k.service_name = p_service_name
    AND k.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l);

  v_new_fingerprint := md5(array_to_string(v_types, E'\n') || E'\n--\n' || array_to_string(v_namespaces, E'\n'));
  IF v_new_fingerprint IS DISTINCT FROM v_fingerprint
     AND (cardinality(v_types) + cardinality(v_namespaces) > 0 OR v_generation > 0) THEN
    v_generation := v_generation + 1;
    v_changed := TRUE;
  END IF;

  UPDATE __SCHEMA__.wh_service_keep_sets s
  SET built_at = v_now, generation = v_generation,
      fingerprint = CASE WHEN v_changed THEN v_new_fingerprint ELSE s.fingerprint END
  WHERE s.service_name = p_service_name;

  -- Keep sets no instance holds any more are not kept.
  DELETE FROM __SCHEMA__.wh_keep_sets s
  WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_instance_keep_sets k WHERE k.fingerprint = s.fingerprint);

  RETURN QUERY SELECT v_generation, v_changed, v_level, v_types, v_namespaces, v_shrink_due_in;
END;
$$;
