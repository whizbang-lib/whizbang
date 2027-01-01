-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1354_ACollectiveModelIsRegisteredWhenItsHostStarts.sql
-- Date: 2026-12-15
-- Description: Each collective model is registered when its host starts (#3028, owner decision 2026-12-15), so an
--              eviction records an absence only for a model a collective handler names. Until now a model entered
--              wh_collective_models on its first apply, so an eviction recorded an absence for every evicted record of
--              every model, and a record that never woke kept its row: unbounded for a model no collective covers.
--
--                wh_collective_models.retired_at   (new column) when a host that folds the model started with no
--                                 handler for it; null while one names it. The row stays, since its key names the
--                                 model's stamps and is never reused
--                wh_register_collective_models(declared, served)   (new) registers each declared model (a handler
--                                 names it) and brings back a retired one; retires a registered model the host folds
--                                 (served, its perspective's model name, nested types dotted) and declares no handler
--                                 for. Idempotent; concurrent starts take turns on one transaction lock
--                _wh_evict_perspective_row_companions   (redefined whole, 1353's) records the departure only of a
--                                 record whose model is registered and not retired
--
--              A model whose handlers are all removed: its absences stay until the stamp prune takes them, and its
--              evictions record no new one. A handler declared again brings it back with its key.
--
-- Reversal: reversible (the down file drops the function and the column and restores the eviction companions as 1353
--           left them)
-- Dependencies: 1352 (wh_collective_models), 1353 (_wh_evict_perspective_row_companions, _wh_collective_depart)
-- Objects: wh_collective_models.retired_at, wh_register_collective_models, _wh_evict_perspective_row_companions
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_collective_models
  ADD COLUMN IF NOT EXISTS retired_at TIMESTAMPTZ;

COMMENT ON TABLE __SCHEMA__.wh_collective_models IS
  'Issue #3028: the key a collective stamp names its perspective model by, one row per model CLR name, registered when '
  'a host whose collective handlers name the model starts (wh_register_collective_models), or on the model''s first '
  'stamped apply. Never the table, so a rebuild into a new table folds the same stamps. An eviction records an absence '
  'only for a registered model that is not retired.';

COMMENT ON COLUMN __SCHEMA__.wh_collective_models.retired_at IS
  'Issue #3028: when a host that folds the model started with no collective handler for it; null while one names it. '
  'A retired model keeps its key and its absences; its evictions record no new absence.';

SELECT __SCHEMA__.drop_all_overloads('wh_register_collective_models');

-- The collective models of a host, registered when it starts (the CollectiveModels startup step, from the generated
-- collective registry). p_declared: each model a [CollectiveApplyFor] handler names, by CLR name. p_served: each model
-- the host's perspectives fold, nested types dotted as the perspective registry names them; a registered model among
-- them that no handler names is retired. Returns how many were registered or brought back, and how many retired.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveModelRegistrationSqlTests.cs:Registration_IsIdempotent_AcrossRestarts_AndKeepsEveryKeyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveModelRegistrationSqlTests.cs:AModelWhoseHandlersAreAllRemoved_KeepsItsAbsences_AndRecordsNoNewOnes_UntilAHandlerReturnsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveModelRegistrationStartupStepTests.cs:ARestart_RegistersNothingNew_AndKeepsEveryKeyAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_register_collective_models(p_declared TEXT[], p_served TEXT[])
RETURNS TABLE (registered INTEGER, retired INTEGER) AS $$
DECLARE
  v_declared TEXT[] := COALESCE(p_declared, '{}');
  v_inserted INTEGER := 0;
  v_back INTEGER := 0;
  v_retired INTEGER := 0;
BEGIN
  -- Hosts starting together on the schema take turns, so their inserts and updates never lock rows in crossing orders.
  -- Held only for this statement's transaction; an apply's own registration (wh_collective_model_key) never takes it.
  PERFORM pg_advisory_xact_lock(hashtextextended('wh_register_collective_models:' || replace('__SCHEMA__', '"', ''), 0));

  INSERT INTO __SCHEMA__.wh_collective_models (model_name)
  SELECT d.name FROM (SELECT DISTINCT unnest(v_declared) AS name) d
   WHERE d.name IS NOT NULL
   ORDER BY d.name
  ON CONFLICT (model_name) DO NOTHING;
  GET DIAGNOSTICS v_inserted = ROW_COUNT;

  UPDATE __SCHEMA__.wh_collective_models m
     SET retired_at = NULL
   WHERE m.retired_at IS NOT NULL AND m.model_name = ANY(v_declared);
  GET DIAGNOSTICS v_back = ROW_COUNT;

  UPDATE __SCHEMA__.wh_collective_models m
     SET retired_at = NOW()
   WHERE m.retired_at IS NULL
     AND m.model_name <> ALL(v_declared)
     AND replace(m.model_name, '+', '.') = ANY(COALESCE(p_served, '{}'));
  GET DIAGNOSTICS v_retired = ROW_COUNT;

  RETURN QUERY SELECT v_inserted + v_back, v_retired;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_register_collective_models(TEXT[], TEXT[]) IS
  'Issue #3028: registers, when a host starts, each collective model its handlers name (p_declared) and brings back a '
  'retired one; retires a registered model the host folds (p_served) that no handler names. Idempotent. Returns the '
  'models registered or brought back, and the models retired.';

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
