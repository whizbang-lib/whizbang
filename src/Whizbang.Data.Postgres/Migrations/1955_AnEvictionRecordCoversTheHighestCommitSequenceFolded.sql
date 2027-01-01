-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1955_AnEvictionRecordCoversTheHighestCommitSequenceFolded.sql
-- Date: 2026-12-31
-- Description: The record an eviction leaves covers every event the evicted row had folded (#3444).
--
--              The coverage audit reads a (stream, perspective) pair with a record as covered while no event the
--              perspective folds has a commit sequence past the record's folded_through (854, #2726). The record held the
--              commit sequence of the cursor's last event, which is the last by version. Commit sequences follow the
--              order events are stored in, versions the origin's order, so an event that arrived late can hold the
--              stream's highest commit sequence at a low version. The record of such a stream never covered it: every
--              audit reported the evicted row, the catch-up rebuilt it, and retention evicted it again.
--
--                _wh_evict_perspective_row_companions   (1354's, redefined whole) records the highest commit sequence
--                                 among the events the perspective folds up to the cursor's last event
--                _wh_record_journaled_evictions         (854's, redefined whole) already recorded a highest commit
--                                 sequence; it now counts the same events: of the types the perspective folds, not queued
--                wh_perspective_evictions.position_rule (new column) 1 on a record written by this rule, NULL on one an
--                                 earlier release wrote, which 1956 corrects when an audit reads it
--
--              An event the row had not folded (a later version, or one still queued for the perspective) can hold a
--              lower commit sequence than a folded one. The record then stops just below it, so the pair stays owed.
--
--              These two functions are the only writers of the table; every eviction path (the expiry and cap sweeps, the
--              stamped expiry, the stream-group cascade, the follower reconcile, an archived or deleted stream's rows)
--              calls the first. They live in the database, so during a rolling deploy an instance of an earlier release
--              writes by the new rule too.
--
--              Cost: one statement as before. It reads the evicted streams' own events through idx_event_store_stream,
--              and the queued work through its unique key; no index and no write is added.
--
-- Reversal: reversible (the down file restores 1354's and 854's definitions and drops the column; positions stay)
-- Dependencies: 854 (wh_perspective_evictions, _wh_record_journaled_evictions), 1354 (_wh_evict_perspective_row_companions)
-- Objects: wh_perspective_evictions.position_rule, _wh_evict_perspective_row_companions, _wh_record_journaled_evictions
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_perspective_evictions
  ADD COLUMN IF NOT EXISTS position_rule SMALLINT;

COMMENT ON TABLE __SCHEMA__.wh_perspective_evictions IS
  'Issue #2726: one row per (stream, perspective) whose row retention evicted, with the highest commit sequence the row '
  'had folded through (#3444). The coverage-gap query treats the pair as covered while no event it folds lies past it.';

COMMENT ON COLUMN __SCHEMA__.wh_perspective_evictions.position_rule IS
  'Issue #3444: 1 when folded_through is the highest commit sequence folded; null on a record an earlier release wrote, '
  'which holds the commit sequence of the last event by version.';

-- _wh_evict_perspective_row_companions: 1354's, whole, with the eviction record at the highest commit sequence folded
-- (1955). It records the departure only of a record whose model a collective
-- handler names: registered when its host started (or by its first apply) and not retired. A model no collective covers
-- records nothing, so the absences of records that never wake stay bounded. Every eviction path calls it after deleting
-- the records, in the same transaction, so the record's row lock is held while the departure reads Option C's mark.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveModelRegistrationSqlTests.cs:AnEvictedRecord_OfAModelNoCollectiveCovers_RecordsNoAbsenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveModelRegistrationSqlTests.cs:AnEvictedRecord_OfAModelRegisteredBeforeItsFirstApply_RecordsItsAbsenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H38_EvictedRowWokenByAnEvent_CaughtUpBeforeTheWakingEvent_OrNotAsync</tests>
-- <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.CommitOrder.cs:AStreamWhoseFirstVersionHasTheHighestCommitSequence_IsNoGapOnceEvicted_UntilAnEventArrivesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.CommitOrder.cs:AnEviction_ReadsOnlyTheEvictedStreamsEvents_WhateverTheStoreHoldsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEvictionRecordTests.cs:AnEviction_RecordsTheHighestCommitSequenceFolded_NotTheLastVersionsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_evict_perspective_row_companions(
  p_table_name TEXT,
  p_row_ids UUID[])
RETURNS INTEGER AS $$
DECLARE
  v_names     TEXT[];
  v_cursors   INTEGER := 0;
  v_snapshots INTEGER := 0;
BEGIN
  IF COALESCE(cardinality(p_row_ids), 0) = 0 THEN
    RETURN 0;
  END IF;

  SELECT array_agg(DISTINCT n.perspective_name)
    INTO v_names
    FROM __SCHEMA__.wh_perspective_registry r
    CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
   WHERE r.table_name = p_table_name;

  IF v_names IS NULL THEN
    RETURN 0;
  END IF;

  -- 1353 (#3028 addendum A.7): the departure of each evicted record, before its cursors go. 1354: of a model a collective
  -- handler names (registered, and not retired), so a model no collective covers records nothing.
  PERFORM __SCHEMA__._wh_collective_depart(
            reg.clr_type_name, ids.row_id, COALESCE(lf.life_id, fe.event_id, ids.row_id), 4::SMALLINT,
            le.scope ->> 't', le.event_id, le.commit_sequence, NULL)
     FROM unnest(p_row_ids) AS ids(row_id)
     CROSS JOIN (
       SELECT DISTINCT r.clr_type_name
         FROM __SCHEMA__.wh_perspective_registry r
         JOIN __SCHEMA__.wh_collective_models m ON m.model_name = r.clr_type_name AND m.retired_at IS NULL
        WHERE r.table_name = p_table_name) reg
     LEFT JOIN LATERAL (
       SELECT x.event_id, x.commit_sequence, x.scope
         FROM (
           SELECT e.event_id, e.commit_sequence, e.scope, 0 AS pick
             FROM __SCHEMA__.wh_perspective_cursors c
             JOIN __SCHEMA__.wh_event_store e ON e.event_id = c.last_event_id
            WHERE c.stream_id = ids.row_id AND c.perspective_name = ANY(v_names)
           UNION ALL
           (SELECT e.event_id, e.commit_sequence, e.scope, 1
              FROM __SCHEMA__.wh_event_store e
             WHERE e.stream_id = ids.row_id
             ORDER BY e.version DESC LIMIT 1)) x
        ORDER BY x.pick, x.commit_sequence DESC NULLS LAST
        LIMIT 1) le ON TRUE
     LEFT JOIN LATERAL (
       SELECT s.life_id
         FROM __SCHEMA__.wh_collective_stamps s
         JOIN __SCHEMA__.wh_collective_models m ON m.model_key = s.model_key
        WHERE m.model_name = reg.clr_type_name AND s.row_id = ids.row_id
        ORDER BY s.seq DESC LIMIT 1) lf ON TRUE
     LEFT JOIN LATERAL (
       SELECT e.event_id FROM __SCHEMA__.wh_event_store e
        WHERE e.stream_id = ids.row_id ORDER BY e.version LIMIT 1) fe ON TRUE;

  -- 854 (#2726): the removed cursors' positions become the eviction record, in the same statement.
  -- 1955 (#3444): the position is the highest commit sequence the row had folded, kept below any event it had not. Each
  -- stream's events are read once per removed cursor, through idx_event_store_stream.
  WITH removed AS (
    DELETE FROM __SCHEMA__.wh_perspective_cursors c
     WHERE c.stream_id = ANY(p_row_ids)
       AND c.perspective_name = ANY(v_names)
    RETURNING c.stream_id, c.perspective_name, c.last_event_id
  ), folds AS MATERIALIZED (
    SELECT ma.target_name::text AS perspective_name, array_agg(DISTINCT ma.normalized_message_type::text) AS types
      FROM __SCHEMA__.wh_message_associations ma
     WHERE ma.association_type = __CATEGORY_PERSPECTIVE__ AND ma.target_name = ANY(v_names)
     GROUP BY ma.target_name
  ), recorded AS (
    INSERT INTO __SCHEMA__.wh_perspective_evictions (stream_id, perspective_name, folded_through, evicted_at, position_rule)
    SELECT r.stream_id, r.perspective_name, p.folded_through, NOW(), 1
      FROM removed r
      JOIN __SCHEMA__.wh_event_store le ON le.event_id = r.last_event_id AND le.commit_sequence IS NOT NULL
      LEFT JOIN folds f ON f.perspective_name = r.perspective_name
      CROSS JOIN LATERAL (
        SELECT LEAST(
                 MAX(e.commit_sequence) FILTER (WHERE e.event_id = le.event_id
                                                   OR (e.is_folded_type AND NOT e.is_queued AND e.version <= le.version)),
                 -- the audit owes a perspective no ephemeral event
                 MIN(e.commit_sequence) FILTER (WHERE e.is_folded_type AND e.is_durable
                                                  AND (e.is_queued OR e.version > le.version)) - 1) AS folded_through
          FROM (
            SELECT es.event_id, es.version, es.commit_sequence, pe.event_id IS NOT NULL AS is_queued,
                   COALESCE(es.flags, 0) & 8 = 0 AS is_durable, COALESCE(es.event_type = ANY(f.types), FALSE) AS is_folded_type
              FROM __SCHEMA__.wh_event_store es
              LEFT JOIN __SCHEMA__.wh_perspective_events pe
                ON pe.stream_id = es.stream_id AND pe.perspective_name = r.perspective_name AND pe.event_id = es.event_id
               AND pe.processed_at IS NULL
             WHERE es.stream_id = r.stream_id AND es.commit_sequence IS NOT NULL) e) p
    ON CONFLICT (stream_id, perspective_name) DO UPDATE
      SET folded_through = EXCLUDED.folded_through, evicted_at = EXCLUDED.evicted_at, position_rule = EXCLUDED.position_rule
  )
  SELECT count(*) INTO v_cursors FROM removed;

  DELETE FROM __SCHEMA__.wh_perspective_snapshots s
   USING (
     SELECT sn.stream_id, sn.perspective_name, sn.snapshot_event_id,
            ROW_NUMBER() OVER (
              -- 620 (#2463): the latest floor and the latest tip are kept apart, so a tip never costs the row its floor.
              PARTITION BY sn.stream_id, sn.perspective_name, sn.is_tip
              ORDER BY sn.snapshot_version DESC NULLS LAST, sn.sequence_number DESC) AS rn
       FROM __SCHEMA__.wh_perspective_snapshots sn
      WHERE sn.stream_id = ANY(p_row_ids)
        AND sn.perspective_name = ANY(v_names)) ranked
   WHERE ranked.rn > 1
     AND s.stream_id = ranked.stream_id
     AND s.perspective_name = ranked.perspective_name
     AND s.snapshot_event_id = ranked.snapshot_event_id;
  GET DIAGNOSTICS v_snapshots = ROW_COUNT;

  RETURN v_cursors + v_snapshots;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__._wh_evict_perspective_row_companions(TEXT, UUID[]) IS
  'Issue #1483: for rows just evicted from a perspective table, removes each folding perspective''s '
  'cursor and all but its latest snapshot for those streams. Called by every eviction path. 620 (#2463): the latest '
  'floor and the latest tip snapshot are each kept. 854 (#2726): each removed cursor leaves an eviction record. '
  '1353 (#3028): each evicted record of a model a collective has reached records its departure (an absence, kind 4). '
  '1354 (#3028): only a model a collective handler names records one: registered when its host starts, and not retired. '
  '1955 (#3444): the eviction record names the highest commit sequence folded, not the last version''s.';

-- _wh_record_journaled_evictions: 854's, whole, counting the events the eviction counts (1955).
-- For each drained journal row (table, row id, when it was evicted): a record for every perspective of the table that
-- has no cursor on the stream, covered through the highest commit sequence of the events it folds that were stored
-- on the stream before the eviction and are not still queued for it. An eviction the companion cleanup already recorded
-- keeps its exact position. A stream with no such event gets no record. Returns the records written.
-- <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs:AnEvictionOnlyTheJournalRemembers_IsRecordedWhenTheJournalIsDrainedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.CommitOrder.cs:AJournaledEviction_RecordsTheHighestCommitSequenceOfTheEventsThePerspectiveFoldsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEvictionRecordTests.cs:ADrainedJournalRow_RecordsTheHighestCommitSequenceFoldedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_record_journaled_evictions(
  p_table_names TEXT[],
  p_row_ids UUID[],
  p_evicted_at TIMESTAMPTZ[])
RETURNS INTEGER AS $$
DECLARE
  v_recorded INTEGER := 0;
BEGIN
  IF COALESCE(cardinality(p_row_ids), 0) = 0 THEN
    RETURN 0;
  END IF;

  INSERT INTO __SCHEMA__.wh_perspective_evictions (stream_id, perspective_name, folded_through, evicted_at, position_rule)
  SELECT DISTINCT ON (j.row_id, n.perspective_name) j.row_id, n.perspective_name,
         LEAST(f.folded_through, f.first_queued - 1), j.evicted_at, 1
    FROM unnest(p_table_names, p_row_ids, p_evicted_at) AS j(table_name, row_id, evicted_at)
    JOIN __SCHEMA__.wh_perspective_registry r ON r.table_name = j.table_name
    CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
    -- 1955 (#3444): the types the perspective folds; an event of another type is no part of what the row had folded.
    CROSS JOIN LATERAL (
      SELECT array_agg(DISTINCT ma.normalized_message_type::text) AS types
        FROM __SCHEMA__.wh_message_associations ma
       WHERE ma.association_type = __CATEGORY_PERSPECTIVE__ AND ma.target_name = n.perspective_name) t
    CROSS JOIN LATERAL (
      SELECT MAX(es.commit_sequence) FILTER (WHERE pe.event_id IS NULL) AS folded_through,
             MIN(es.commit_sequence) FILTER (WHERE pe.event_id IS NOT NULL AND COALESCE(es.flags, 0) & 8 = 0) AS first_queued
        FROM __SCHEMA__.wh_event_store es
        LEFT JOIN __SCHEMA__.wh_perspective_events pe
          ON pe.stream_id = es.stream_id AND pe.perspective_name = n.perspective_name AND pe.event_id = es.event_id
         AND pe.processed_at IS NULL
       WHERE es.stream_id = j.row_id
         AND es.commit_sequence IS NOT NULL
         AND es.event_type = ANY(t.types)
         AND es.created_at <= j.evicted_at) f
   WHERE f.folded_through IS NOT NULL
     AND NOT EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_perspective_cursors c
        WHERE c.stream_id = j.row_id AND c.perspective_name = n.perspective_name)
   ORDER BY j.row_id, n.perspective_name, j.evicted_at DESC
  ON CONFLICT (stream_id, perspective_name) DO NOTHING;
  GET DIAGNOSTICS v_recorded = ROW_COUNT;

  RETURN v_recorded;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_record_journaled_evictions(TEXT[], UUID[], TIMESTAMPTZ[]) IS
  'Issue #2726: records the evictions a journal drain takes, for each perspective of the table with no cursor on the '
  'stream, covered through the events stored before the eviction. 1955 (#3444): '
  'only the events the perspective folds count, and none still queued for it.';
