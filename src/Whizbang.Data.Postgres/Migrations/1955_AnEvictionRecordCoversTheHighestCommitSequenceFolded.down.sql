-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1955_AnEvictionRecordCoversTheHighestCommitSequenceFolded.sql (#3444):
-- _wh_evict_perspective_row_companions goes back to its definition in 1354 and _wh_record_journaled_evictions to its
-- definition in 854, and the records' rule goes. The positions recorded stay: each is at or past the one the restored
-- functions would have written, or below an event the row had not folded.
-- Objects: _wh_evict_perspective_row_companions, _wh_record_journaled_evictions, wh_perspective_evictions.position_rule
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- _wh_evict_perspective_row_companions: 1353's, whole, recording the departure only of a record whose model a collective
-- handler names: registered when its host started (or by its first apply) and not retired. A model no collective covers
-- records nothing, so the absences of records that never wake stay bounded. Every eviction path calls it after deleting
-- the records, in the same transaction, so the record's row lock is held while the departure reads Option C's mark.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveModelRegistrationSqlTests.cs:AnEvictedRecord_OfAModelNoCollectiveCovers_RecordsNoAbsenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveModelRegistrationSqlTests.cs:AnEvictedRecord_OfAModelRegisteredBeforeItsFirstApply_RecordsItsAbsenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H38_EvictedRowWokenByAnEvent_CaughtUpBeforeTheWakingEvent_OrNotAsync</tests>
-- <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs</tests>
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
  WITH removed AS (
    DELETE FROM __SCHEMA__.wh_perspective_cursors c
     WHERE c.stream_id = ANY(p_row_ids)
       AND c.perspective_name = ANY(v_names)
    RETURNING c.stream_id, c.perspective_name, c.last_event_id
  ), recorded AS (
    INSERT INTO __SCHEMA__.wh_perspective_evictions (stream_id, perspective_name, folded_through, evicted_at)
    SELECT r.stream_id, r.perspective_name, es.commit_sequence, NOW()
      FROM removed r
      JOIN __SCHEMA__.wh_event_store es ON es.event_id = r.last_event_id
     WHERE es.commit_sequence IS NOT NULL
    ON CONFLICT (stream_id, perspective_name) DO UPDATE
      SET folded_through = EXCLUDED.folded_through, evicted_at = EXCLUDED.evicted_at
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
  '1354 (#3028): only a model a collective handler names records one: registered when its host starts, and not retired.';

-- _wh_record_journaled_evictions: back to its definition in 854.
-- For each drained journal row (table, row id, when it was evicted): a record for every perspective of the table that
-- has no cursor on the stream, covered through the highest commit sequence of the events stored on the stream before
-- the eviction. An eviction the companion cleanup already recorded keeps its exact position. A stream with no stamped
-- event before the eviction gets no record. Returns the records written.
-- <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs:AnEvictionOnlyTheJournalRemembers_IsRecordedWhenTheJournalIsDrainedAsync</tests>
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

  INSERT INTO __SCHEMA__.wh_perspective_evictions (stream_id, perspective_name, folded_through, evicted_at)
  SELECT DISTINCT ON (j.row_id, n.perspective_name) j.row_id, n.perspective_name, f.folded_through, j.evicted_at
    FROM unnest(p_table_names, p_row_ids, p_evicted_at) AS j(table_name, row_id, evicted_at)
    JOIN __SCHEMA__.wh_perspective_registry r ON r.table_name = j.table_name
    CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
    CROSS JOIN LATERAL (
      SELECT MAX(es.commit_sequence) AS folded_through
        FROM __SCHEMA__.wh_event_store es
       WHERE es.stream_id = j.row_id
         AND es.commit_sequence IS NOT NULL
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
  'stream, covered through the events stored before the eviction.';

-- RECLAIM: not required. A two-byte value on the records written since 1955, one row per evicted (stream, perspective).
ALTER TABLE __SCHEMA__.wh_perspective_evictions DROP COLUMN IF EXISTS position_rule;
