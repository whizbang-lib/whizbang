-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 2004_ARenamedMessagesNameIsKept.sql
-- Date: 2027-01-01
-- Description: A message another service renamed is queued for what applies it here, though this build has the earlier name
--              (#3375).
--
--              A service deployed first sends a message under the name it gave it, which a service deployed later recognizes
--              by the message's key. The event is stored under the name it was sent with, and the emit chain queues an event
--              for the perspectives its type name is associated with, so the name needs associations of its own.
--
--                wh_learned_message_names   new: each such name, the message's key, and the stored name its type has here.
--                wh_keep_learned_message_names  new: records names and copies the associations of each type's own name to it.
--                                 Names already recorded get the associations their type has gained since.
--                register_message_associations  (last word 008) does not take the associations of a recorded name for left
--                                 over while the type's own association to the same target is registered: no build lists
--                                 the name, and an instance on an earlier release doesn't know it. Removed, the work queued
--                                 under it would go too. A target that is new to the type is associated with the name in the
--                                 same step. Its one unqualified table is qualified.
--
--              Cost: a name is kept once per process that meets it, before the first message under it is stored, and no
--              message pays for it after that. The registration reads the small table once per start.
--
--              Rolling deploys: the registration is replaced in place, so an instance on an earlier release keeps the names too.
--
-- Reversal: reversible (the down file restores 008's registration and drops the table: the names are learned again)
-- Dependencies: 008 (register_message_associations, copied whole with the change above; wh_message_associations)
-- Objects: wh_learned_message_names, wh_keep_learned_message_names, register_message_associations
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_learned_message_names (
  name         TEXT        NOT NULL PRIMARY KEY,   -- as stored: Ns.Type, Assembly
  message_key  TEXT        NOT NULL,               -- by which the message was recognized
  current_name TEXT        NOT NULL,               -- the stored name of its type here
  learned_at   TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

COMMENT ON TABLE __SCHEMA__.wh_learned_message_names IS
  '2004 (#3375): the names other services gave messages of this one, recognized by the message''s key.';

SELECT __SCHEMA__.drop_all_overloads('wh_keep_learned_message_names');
-- wh_keep_learned_message_names: new in 2004 (#3375).
-- <docs>fundamentals/events/message-contract-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LearnedMessageNamesSqlTests.cs:AKeptName_IsAssociatedWithWhatAppliesItsType_AndReadBackAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LearnedMessageNamesSqlTests.cs:AnEventUnderAKeptName_IsQueuedForThePerspectiveOfItsTypeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_keep_learned_message_names(
  p_names TEXT[],
  p_keys TEXT[],
  p_current_names TEXT[]
) RETURNS VOID AS $$
BEGIN
  -- In name order, so two instances that keep the same names take their rows in one order.
  INSERT INTO __SCHEMA__.wh_learned_message_names (name, message_key, current_name)
  SELECT n.name, n.message_key, n.current_name
  FROM unnest(p_names, p_keys, p_current_names) AS n(name, message_key, current_name)
  ORDER BY n.name
  ON CONFLICT (name) DO UPDATE SET current_name = EXCLUDED.current_name
  WHERE wh_learned_message_names.current_name <> EXCLUDED.current_name;

  INSERT INTO __SCHEMA__.wh_message_associations
    (message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
  SELECT DISTINCT n.name, own.association_type, own.target_name, own.service_name, n.name, NOW(), NOW()
  FROM unnest(p_names, p_current_names) AS n(name, current_name)
  JOIN __SCHEMA__.wh_message_associations own ON own.normalized_message_type = n.current_name
  ORDER BY n.name, own.association_type, own.target_name, own.service_name
  ON CONFLICT (message_type, association_type, target_name, service_name) DO NOTHING;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_keep_learned_message_names(TEXT[], TEXT[], TEXT[]) IS
  '2004 (#3375): records names other services gave messages of this one, and associates each with what the type''s own name '
  'is associated with. Repeating it changes nothing, except that it adds the associations the type has gained since.';

SELECT __SCHEMA__.drop_all_overloads('register_message_associations');
-- register_message_associations: last word 008, copied whole; 2004: a learned name's association stays with its type's own.
-- <docs>fundamentals/events/message-contract-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LearnedMessageNamesSqlTests.cs:ARegistrationThatDoesNotNameIt_LeavesIt_AndItsQueuedWorkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LearnedMessageNamesSqlTests.cs:APerspectiveNewToAType_IsNewToItsLearnedNames_InTheSameStepAsync</tests>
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

  -- 2004 (#3375): a perspective that is new to a type is new to each name learned for it, in the same step: whatever looks for
  -- its history next finds what is stored under those names too. Not counted: nobody gave them.
  INSERT INTO __SCHEMA__.wh_message_associations
    (message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
  SELECT DISTINCT l.name, ta.association_type, ta.target_name, ta.service_name, l.name, NOW(), NOW()
  FROM __SCHEMA__.wh_learned_message_names l
  JOIN temp_associations ta ON __SCHEMA__.normalize_event_type(ta.message_type) = l.current_name
  ORDER BY l.name, ta.association_type, ta.target_name, ta.service_name
  ON CONFLICT (message_type, association_type, target_name, service_name) DO NOTHING;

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
      -- 2004 (#3375): a name another service gave a message is in no build's associations. It goes with the type's own
      -- association to the same target, and not before.
      AND NOT EXISTS (
        SELECT 1
        FROM __SCHEMA__.wh_learned_message_names l
        JOIN temp_associations ta ON __SCHEMA__.normalize_event_type(ta.message_type) = l.current_name
        WHERE l.name = wma.message_type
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

COMMENT ON FUNCTION __SCHEMA__.register_message_associations(JSONB, VARCHAR) IS
  'Reconciles wh_message_associations with what a service registers at its start (008): adds and updates the rows given, and '
  'removes the service''s others with the pending perspective work queued under them. 2004 (#3375): a name another service '
  'gave a message (wh_learned_message_names) is not removed while the type''s own association to the same target is given, and '
  'gets each association its type is given. The counts are of what was given alone.';

COMMENT ON COLUMN __SCHEMA__.wh_consumed_types.backfill_status IS
'0 Baseline (first-boot registration, no backfill) / 1 Pending (expansion detected, not yet requested) / 2 Requested (broadcast re-delivery request sent) / 3 RenamePending (2004, #3375: a new name of a type consumed all along, whose events were not asked for yet; 0 once they are).';
