-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 2004_ARenamedMessagesNameIsKept.sql (#3375), reversible: the registration goes back to 008's, and the
-- table of learned names is dropped with its function. A name is learned again from the next message under it.
-- Objects: register_message_associations, wh_keep_learned_message_names, wh_learned_message_names
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('register_message_associations');
-- <docs>fundamentals/events/message-contract-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/MigrationReversalTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.register_message_associations(
  p_associations JSONB,
  p_service_name VARCHAR(500)
)
RETURNS TABLE (
  inserted_count INT,
  updated_count INT,
  deleted_count INT
) AS $$
DECLARE
  v_inserted_count INT := 0;
  v_updated_count INT := 0;
  v_deleted_count INT := 0;
BEGIN
  -- Create temporary table for incoming associations
  DROP TABLE IF EXISTS temp_associations;

  CREATE TEMP TABLE temp_associations (
    message_type VARCHAR(500),
    association_type VARCHAR(50),
    target_name VARCHAR(500),
    service_name VARCHAR(500)
  ) ON COMMIT DROP;

  -- Parse JSONB array into temp table
  INSERT INTO temp_associations (message_type, association_type, target_name, service_name)
  SELECT
    assoc->>'MessageType',
    assoc->>'AssociationType',
    assoc->>'TargetName',
    assoc->>'ServiceName'
  FROM jsonb_array_elements(p_associations) AS assoc;

  -- Insert new associations or update updated_at on conflict
  -- First count how many associations already exist (will be updated)
  SELECT COUNT(*) INTO v_updated_count
  FROM __SCHEMA__.wh_message_associations wma
  INNER JOIN temp_associations ta
    ON wma.message_type = ta.message_type
    AND wma.association_type = ta.association_type
    AND wma.target_name = ta.target_name
    AND wma.service_name = ta.service_name;

  -- Now perform the upsert (including pre-computed normalized_message_type for index-friendly JOINs)
  INSERT INTO __SCHEMA__.wh_message_associations (message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
  SELECT
    message_type,
    association_type,
    target_name,
    service_name,
    __SCHEMA__.normalize_event_type(message_type),
    NOW(),
    NOW()
  FROM temp_associations
  ON CONFLICT (message_type, association_type, target_name, service_name)
  DO UPDATE SET
    updated_at = NOW(),
    normalized_message_type = __SCHEMA__.normalize_event_type(EXCLUDED.message_type);

  -- Calculate inserted count (total - updated)
  SELECT COUNT(*) - v_updated_count INTO v_inserted_count FROM temp_associations;

  -- Capture-and-delete orphans scoped to p_service_name. Filtering by service_name is
  -- defense-in-depth: callers always pass their own service, but without this filter a shared
  -- schema would have each service wipe the others on its own startup. The CTE retains the
  -- deleted rows so we can cascade-clean the perspective-events work queue below.
  DROP TABLE IF EXISTS temp_deleted_associations;
  CREATE TEMP TABLE temp_deleted_associations (
    message_type VARCHAR(500),
    association_type VARCHAR(50),
    target_name VARCHAR(500),
    service_name VARCHAR(500),
    normalized_message_type VARCHAR(500)
  ) ON COMMIT DROP;

  WITH delete_result AS (
    DELETE FROM __SCHEMA__.wh_message_associations wma
    WHERE wma.service_name = p_service_name
      AND NOT EXISTS (
        SELECT 1
        FROM temp_associations ta
        WHERE ta.message_type = wma.message_type
          AND ta.association_type = wma.association_type
          AND ta.target_name = wma.target_name
          AND ta.service_name = wma.service_name
      )
    RETURNING wma.message_type, wma.association_type, wma.target_name, wma.service_name, wma.normalized_message_type
  )
  INSERT INTO temp_deleted_associations
  SELECT * FROM delete_result;

  SELECT COUNT(*) INTO v_deleted_count FROM temp_deleted_associations;

  -- Cascade: delete pending (status=0) wh_perspective_events rows whose (perspective, event_type)
  -- is no longer associated. status != 0 rows (in-progress, completed, failed) are preserved so
  -- audit/debug state is not disturbed. Joins through wh_event_store.event_type which is already
  -- stored in normalized form (see process_work_batch Phase 4.5).
  DELETE FROM __SCHEMA__.wh_perspective_events pe
  USING __SCHEMA__.wh_event_store es, temp_deleted_associations tda
  WHERE pe.event_id = es.event_id
    AND pe.status = 0
    AND tda.association_type = __CATEGORY_PERSPECTIVE__
    AND pe.perspective_name = tda.target_name
    AND es.event_type = tda.normalized_message_type;

  -- Return reconciliation statistics
  RETURN QUERY SELECT v_inserted_count, v_updated_count, v_deleted_count;
END;
$$ LANGUAGE plpgsql;

DROP FUNCTION IF EXISTS __SCHEMA__.wh_keep_learned_message_names(TEXT[], TEXT[], TEXT[]);
DROP TABLE IF EXISTS __SCHEMA__.wh_learned_message_names;

-- A name that waited to be asked for is taken for an expansion by an earlier release, which asks for its events.
DELETE FROM __SCHEMA__.wh_consumed_types WHERE backfill_status = 3;
COMMENT ON COLUMN __SCHEMA__.wh_consumed_types.backfill_status IS
'0 Baseline (first-boot registration, no backfill) / 1 Pending (expansion detected, not yet requested) / 2 Requested (broadcast re-delivery request sent).';
