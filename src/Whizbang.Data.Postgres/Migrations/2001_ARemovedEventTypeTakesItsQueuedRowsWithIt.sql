-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 2001_ARemovedEventTypeTakesItsQueuedRowsWithIt.sql
-- Date: 2027-01-01
-- Description: An event type a perspective no longer reads takes its queued rows with it (#3478).
--
--              register_message_associations runs at startup when a service's associations changed. It deletes the ones the
--              service no longer has and, for each removed (perspective, event type), the pair's queued rows. It looked for
--              rows with status 0; the store queues every row with status 1 (Stored), so none was ever deleted. The rows
--              were leased again and again with no perspective to apply them and no failure to bound them.
--
--                register_message_associations  (redefined whole, 008's) the cleanup takes the pair's unfinished rows
--                                 (processed_at IS NULL) whatever their status, a failed one included: nothing would
--                                 retry it. Rows a remaining association names, finished rows and the collective sink's
--                                 rows stay.
--
--              A cursor flagged for a rewind whose row goes is taken up by the carry of flags with no queued work (916).
--
--              Cost: none when no association is removed; else the removed perspectives' queued rows are read once.
--
-- Reversal: reversible (the down file restores 008's function; the rows it deleted are not restored, since nothing
--           applied them)
-- Dependencies: 008 (register_message_associations), 1710 (the lock order)
-- Objects: register_message_associations
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>operations/workers/perspective-worker#event-types-a-perspective-no-longer-reads</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/MessageAssociationRegistryTests.cs:RegisterMessageAssociations_ATypeAPerspectiveNoLongerReads_TakesItsQueuedRowsWithItAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/MessageAssociationRegistryTests.cs:RegisterMessageAssociations_ATypeAnotherServiceStillNamesForThePerspective_KeepsItsQueuedRowsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/MessageAssociationRegistryTests.cs:RegisterMessageAssociations_DeletesRemovedAssociations_CorrectlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:RegisterMessageAssociations_LocksTheRowsOfARemovedTypeInCanonicalOrderAsync</tests>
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

  -- Cascade: the queued rows of a removed (perspective, event type) pair go with it, so they are not leased again and
  -- again with nothing to apply them. 2001 (#3478): queued is processed_at IS NULL, whatever the status; 008 looked for
  -- status 0, and every row the store queues has status 1 (Stored). A finished row kept by debug retention stays. So does
  -- a row another service's association still names, and the collective sink's: the store queues those from the event's
  -- flags as well, and the sink finishes its own. wh_event_store.event_type is stored normalized.
  -- The rows are locked in (stream_id, perspective_name, event_id) order and deleted by key, as 1710 gave every writer
  -- of wh_perspective_events that can wait.
  WITH locked AS MATERIALIZED (
    SELECT l.event_work_id
    FROM temp_deleted_associations tda
    JOIN __SCHEMA__.wh_perspective_events l ON l.perspective_name = tda.target_name
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = l.event_id AND es.event_type = tda.normalized_message_type
    WHERE tda.association_type = __CATEGORY_PERSPECTIVE__
      AND tda.target_name <> '__collective__'
      AND l.processed_at IS NULL
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_message_associations ma
        WHERE ma.target_name = tda.target_name
          AND ma.association_type = tda.association_type
          AND ma.normalized_message_type = tda.normalized_message_type)
    ORDER BY l.stream_id, l.perspective_name, l.event_id
    FOR UPDATE OF l
  )
  DELETE FROM __SCHEMA__.wh_perspective_events pe
  WHERE pe.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l));

  -- Return reconciliation statistics
  RETURN QUERY SELECT v_inserted_count, v_updated_count, v_deleted_count;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.register_message_associations(JSONB, VARCHAR) IS
'2001 (#3478, from 008): makes p_service_name''s associations the ones given: inserts or refreshes them, deletes the ones it no longer has, and deletes the unfinished queued rows of each (perspective, event type) no association names any more. Returns how many associations were inserted, updated and deleted.';
