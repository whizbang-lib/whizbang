-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 2001_RowsNoLiveInstanceReadsAreRemoved.sql
-- Date: 2027-01-01
-- Description: The queued rows of an event type a perspective no longer reads are removed, once no live instance of the
--              service could read them (#3478).
--
--              register_message_associations was meant to delete them at startup, for each (perspective, event type) pair
--              the service no longer has. It looked for rows with status 0, and the store queues every row with status 1
--              (Stored), so none was ever deleted: they were leased again and again with no perspective to apply them and
--              no failure to bound them. Deleting them there would be worse. In a rolling deploy a restarted pod of the
--              older release registers its own set again, and would delete the rows of a type only the newer release reads.
--
--                register_message_associations  (redefined whole, 008's) no longer touches the queue.
--                wh_remove_unread_perspective_rows  new, called by the unregistered-perspective maintenance step with the
--                                 calling instance's own pairs, which are compiled in and do not depend on who registered
--                                 last. It removes at most p_batch unfinished rows older than p_min_age, of an event type
--                                 the caller does not read for a perspective it runs, or of a perspective it does not run
--                                 and no association row names (660's cleanup reaches such a perspective only through its
--                                 cursors, so rows never applied stayed), and only when
--                                   every live instance of the service announces the caller's digest of pairs in its
--                                   heartbeat (metadata perspective_reads), so none reads anything the caller does not.
--                                   An instance of a release before this one announces none, and holds the removal back:
--                                   so old pods that still read a type the newer release dropped keep its rows; and
--                                   no association row names the pair, and no two services name the perspective, whose
--                                   instances announce digests of their own.
--                                 It covers the rows earlier builds left: it goes by what is read, not by what was removed.
--
--              The age covers what a heartbeat cannot say: a newer release that registered its pairs and whose pods are all
--              down for a moment.
--
--              Locks: the rows in (stream_id, perspective_name, event_id) order (1710), skipping any another session holds.
--              Cost: the gate reads the instance registry; only when it opens is the queue read, once per maintenance
--              cycle, and only its rows older than p_min_age reach the event store. No claim, drain or completion changes.
--              A flagged cursor whose row goes is taken up by the carry of flags with no queued work (916).
--
-- Reversal: reversible (the down file restores 008's function and drops the new one; removed rows are not restored, since
--           nothing applied them)
-- Dependencies: 008 (register_message_associations), 316 (wh_live_instance_ids), 1710 (the lock order)
-- Objects: register_message_associations, wh_remove_unread_perspective_rows
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>fundamentals/perspectives/rewind#event-types-no-longer-read</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/MessageAssociationRegistryTests.cs:RegisterMessageAssociations_ATypeAPerspectiveNoLongerReads_LeavesItsQueuedRowsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/MessageAssociationRegistryTests.cs:RegisterMessageAssociations_DeletesRemovedAssociations_CorrectlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.OlderPodRegistersAgain.cs:AnOlderPodThatRegistersItsOwnSetAgain_LeavesTheNewerReleasesRows_AndTheyAreAppliedAsync</tests>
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

  -- Delete orphans scoped to p_service_name. Filtering by service_name is
  -- defense-in-depth: callers always pass their own service, but without this filter a shared
  -- schema would have each service wipe the others on its own startup.
  DELETE FROM __SCHEMA__.wh_message_associations wma
  WHERE wma.service_name = p_service_name
    AND NOT EXISTS (
      SELECT 1
      FROM temp_associations ta
      WHERE ta.message_type = wma.message_type
        AND ta.association_type = wma.association_type
        AND ta.target_name = wma.target_name
        AND ta.service_name = wma.service_name
    );
  GET DIAGNOSTICS v_deleted_count = ROW_COUNT;

  -- 2001 (#3478): the queued rows of a removed pair stay. A pod of an older release that restarts during a rolling deploy
  -- registers its own set again, and the rows it does not read are the newer release's to apply. Rows nobody reads are
  -- removed by wh_remove_unread_perspective_rows, once no live instance could read them.

  -- Return reconciliation statistics
  RETURN QUERY SELECT v_inserted_count, v_updated_count, v_deleted_count;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.register_message_associations(JSONB, VARCHAR) IS
'2001 (#3478, from 008): makes p_service_name''s associations the ones given: inserts or refreshes them and deletes the ones it no longer has. Queued perspective rows are left alone (wh_remove_unread_perspective_rows). Returns how many associations were inserted, updated and deleted.';

SELECT __SCHEMA__.drop_all_overloads('wh_remove_unread_perspective_rows');
-- <docs>fundamentals/perspectives/rewind#event-types-no-longer-read</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnregisteredPerspectiveCleanupStepTests.UnreadRows.cs:Clean_RemovesTheRowsOfATypeNoLiveInstanceReads_AndLeavesTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnregisteredPerspectiveCleanupStepTests.UnreadRows.cs:Clean_WhileAnotherReleaseIsLive_LeavesTheRows_AndRemovesThemOnceItIsGoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:RemoveUnreadPerspectiveRows_LocksItsRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_remove_unread_perspective_rows(
  p_service_name TEXT,
  p_reads_digest TEXT,
  p_perspectives TEXT[],  -- the caller's pairs, beside p_event_types
  p_event_types TEXT[],
  p_min_age INTERVAL,
  p_batch INTEGER
) RETURNS TABLE(perspective_name TEXT, rows_removed INTEGER) AS $$
DECLARE
  v_live BIGINT;
  v_same BIGINT;
  v_names TEXT[];
BEGIN
  SELECT count(*), count(*) FILTER (WHERE si.metadata ->> 'perspective_reads' = p_reads_digest)
  INTO v_live, v_same
  FROM __SCHEMA__.wh_service_instances si
  WHERE si.service_name = p_service_name
    AND si.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l);
  IF v_live = 0 OR v_same < v_live THEN
    RETURN;
  END IF;

  SELECT array_agg(DISTINCT u.pname) INTO v_names
  FROM unnest(p_perspectives) AS u(pname)
  WHERE (SELECT count(DISTINCT ma.service_name) FROM __SCHEMA__.wh_message_associations ma
         WHERE ma.target_name = u.pname AND ma.association_type = __CATEGORY_PERSPECTIVE__) <= 1;

  RETURN QUERY
  WITH locked AS MATERIALIZED (
    SELECT l.event_work_id
    FROM __SCHEMA__.wh_perspective_events l
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = l.event_id
    WHERE l.processed_at IS NULL
      AND l.created_at < NOW() - p_min_age
      AND l.perspective_name <> '__collective__'  -- the sink finishes its own
      AND (l.perspective_name = ANY(v_names)
           OR (NOT l.perspective_name = ANY(p_perspectives)
               AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_message_associations n WHERE n.target_name = l.perspective_name)))
      AND NOT EXISTS (
        SELECT 1 FROM unnest(p_perspectives, p_event_types) AS r(pname, etype)
        WHERE r.pname = l.perspective_name AND r.etype = es.event_type)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_message_associations ma
        WHERE ma.target_name = l.perspective_name
          AND ma.association_type = __CATEGORY_PERSPECTIVE__
          AND ma.normalized_message_type = es.event_type)
    ORDER BY l.stream_id, l.perspective_name, l.event_id
    LIMIT p_batch
    FOR UPDATE OF l SKIP LOCKED
  ),
  gone AS (
    DELETE FROM __SCHEMA__.wh_perspective_events pe
    WHERE pe.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l))
    RETURNING pe.perspective_name::TEXT AS pname
  )
  SELECT g.pname, count(*)::INTEGER FROM gone g GROUP BY g.pname ORDER BY g.pname;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_remove_unread_perspective_rows(TEXT, TEXT, TEXT[], TEXT[], INTERVAL, INTEGER) IS
'2001 (#3478): removes up to p_batch unfinished queued rows older than p_min_age whose event type the caller''s perspective does not read (p_perspectives beside p_event_types, normalized), or whose perspective the caller does not run and no association row names, when every live instance of p_service_name announces p_reads_digest in its heartbeat (metadata perspective_reads), no association row names the pair and no two services name the perspective. Returns the rows removed per perspective; none when the fleet does not agree or nothing is left.';
