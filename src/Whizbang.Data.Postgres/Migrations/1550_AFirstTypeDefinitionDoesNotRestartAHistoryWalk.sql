-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1550_AFirstTypeDefinitionDoesNotRestartAHistoryWalk.sql
-- Date: 2026-12-21
-- Description: A type history walk (380) walks its type again when the type-definition registry holds a newer
--              definition than the walk started under. A walk that started before the type had any definition started
--              under watermark 0, so the type's FIRST definition counted as newer and walked the whole history again,
--              although a first definition records the type and changes nothing about it.
--
--              That happens to every type a package cataloged without fingerprints and then fingerprints. Whizbang.Sagas
--              kept its catalog by hand, with empty definition hashes, so the reconciler stored no definition for its
--              types; its catalog is now generated and carries them (#3248). On a deployment that ran the ephemeral
--              history reclassify (Whizbang:Ephemeral:ReconcileHistoricalOnStartup) over the framework's ephemeral
--              cancel answer, the upgrade would have walked that type's history again for nothing.
--
--              wh_type_history_begin now adopts a first definition: a walk at watermark 0 takes the newest definition
--              as its watermark and keeps its cursor, counts and completion. A definition newer than the one a walk
--              recorded still walks the type again, as before. Same signature and result columns: a previous release's
--              instance calls it as before, and an instance of this release reads a walk row either release wrote.
--
--              Cost: one more comparison per call, and a one-column update the first time a walk meets a definition.
--
--              Number 1550: after 1545, the highest on develop, leaving room for numbers in flight.
--
-- Reversal: reversible (1550_AFirstTypeDefinitionDoesNotRestartAHistoryWalk.down.sql restores 380's function)
-- Dependencies: 380 (wh_type_history_begin, wh_type_history_walks), 075 (wh_type_definitions), 006 (normalize_event_type)
-- Objects: wh_type_history_begin
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>fundamentals/events/superseding-events#history-stored-before-the-declaration</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeHistoryWalkSqlTests.cs:Reconcile_CostTracksTheTypesOwnEvents_NotTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeHistoryWalkSqlTests.cs:TheWalk_ReadsTheTypeThroughItsIndex_NeverTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeHistoryWalkSqlTests.cs:Begin_AWalkPastTheEnd_WaitsForUnstampedEvents_ThenFinishesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingHistoryReconcileSqlTests.cs:Reconcile_WhileAnotherInstanceHoldsTheType_SkipsWithoutWaiting_AndDoesNoWorkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingHistoryReconcileSqlTests.cs:Reconcile_ANewerDefinitionOfTheType_WalksItAgainFromTheStartAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingHistoryReconcileSqlTests.cs:Reconcile_RunsInBoundedBatches_AndResumesFromItsCursor_AfterACrashAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FirstFingerprintUpgradeTests.cs:AWalkThatRanBeforeTheTypeWasFingerprinted_IsNotRestartedByItsFirstDefinitionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FirstFingerprintUpgradeTests.cs:ANewerDefinitionThanTheFirst_StillRestartsTheWalkAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_type_history_begin(
  p_operation TEXT,
  p_event_type TEXT,
  p_definition_name TEXT,
  p_scan_size INTEGER DEFAULT 5000
)
RETURNS TABLE(
  status TEXT,
  after_sequence BIGINT,
  through_sequence BIGINT,
  rows_scanned BIGINT,
  events_total BIGINT,
  events_matched BIGINT,
  events_changed BIGINT,
  events_queued BIGINT
)
LANGUAGE plpgsql
SET plan_cache_mode = force_custom_plan
AS $$
DECLARE
  v_scan INTEGER := GREATEST(COALESCE(p_scan_size, 1), 1);
  v_type TEXT := __SCHEMA__.normalize_event_type(p_event_type);
  v_definition INTEGER;
  v_row __SCHEMA__.wh_type_history_walks%ROWTYPE;
  v_through BIGINT;
  v_scanned BIGINT;
  v_waiting BOOLEAN;
BEGIN
  -- The newest definition the registry holds for the type: a walk started under an older one walks again.
  SELECT COALESCE(MAX(d.definition_id), 0) INTO v_definition
  FROM __SCHEMA__.wh_type_definitions d
  WHERE d.event_type = __SCHEMA__.normalize_event_type(p_definition_name);

  -- One instance per type: a row another instance holds means it is walking the type, and this call leaves it to it.
  -- A type with no row has not been ensured (wh_type_history_ensure), and nothing is walked.
  SELECT * INTO v_row
  FROM __SCHEMA__.wh_type_history_walks h
  WHERE h.operation = p_operation AND h.event_type = v_type
  FOR UPDATE SKIP LOCKED;
  IF NOT FOUND THEN
    RETURN QUERY SELECT
      CASE WHEN EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_type_history_walks h WHERE h.operation = p_operation AND h.event_type = v_type)
           THEN 'skipped (another instance is reconciling)'
           ELSE 'skipped (no walk; wh_type_history_ensure starts one)' END::TEXT,
      NULL::BIGINT, NULL::BIGINT, 0::BIGINT, 0::BIGINT, 0::BIGINT, 0::BIGINT, 0::BIGINT;
    RETURN;
  END IF;

  -- A walk that started before the type had any definition (watermark 0) adopts the type's first one without walking
  -- again: a first definition records the type, it does not change it (#3248). A package that cataloged a type without
  -- fingerprinting it, and then started to, registers the type's first definition long after the walk ran.
  IF v_row.definition_watermark = 0 AND v_definition > 0 THEN
    UPDATE __SCHEMA__.wh_type_history_walks h SET definition_watermark = v_definition, updated_at = NOW()
    WHERE h.operation = p_operation AND h.event_type = v_type
    RETURNING * INTO v_row;
  END IF;

  IF v_definition > v_row.definition_watermark THEN
    UPDATE __SCHEMA__.wh_type_history_walks h SET
      definition_watermark = v_definition,
      last_commit_sequence = NULL,
      events_total = (SELECT count(*) FROM __SCHEMA__.wh_event_store es WHERE es.event_type = v_type),
      events_matched = 0,
      events_changed = 0,
      events_queued = 0,
      events_blocked = 0,
      started_at = NOW(),
      completed_at = NULL,
      updated_at = NOW()
    WHERE h.operation = p_operation AND h.event_type = v_type
    RETURNING * INTO v_row;
  END IF;

  IF v_row.completed_at IS NOT NULL THEN
    RETURN QUERY SELECT 'complete'::TEXT, v_row.last_commit_sequence, v_row.last_commit_sequence, 0::BIGINT,
      v_row.events_total, v_row.events_matched, v_row.events_changed, v_row.events_queued;
    RETURN;
  END IF;

  -- The window: the type's next stamped events past the cursor, in commit order, read in the type's index
  -- (idx_event_store_type_commit_sequence, or idx_event_store_type_tenant until that one is valid).
  SELECT count(*), max(w.commit_sequence)
  INTO v_scanned, v_through
  FROM (
    SELECT es.commit_sequence
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_type = v_type
      AND es.commit_sequence IS NOT NULL
      AND es.commit_sequence > COALESCE(v_row.last_commit_sequence, -1)
    ORDER BY es.commit_sequence
    LIMIT v_scan
  ) w;

  IF v_scanned = 0 THEN
    -- Past the type's newest stamped event. Complete only when none of its events is still waiting for its number.
    v_waiting := EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_type = v_type AND es.commit_sequence IS NULL);
    IF v_waiting THEN
      RETURN QUERY SELECT 'waiting (events of the type are not stamped yet)'::TEXT, v_row.last_commit_sequence,
        v_row.last_commit_sequence, 0::BIGINT, v_row.events_total, v_row.events_matched, v_row.events_changed,
        v_row.events_queued;
      RETURN;
    END IF;
    UPDATE __SCHEMA__.wh_type_history_walks h SET completed_at = NOW(), updated_at = NOW()
    WHERE h.operation = p_operation AND h.event_type = v_type
    RETURNING * INTO v_row;
    RETURN QUERY SELECT 'finished'::TEXT, v_row.last_commit_sequence, v_row.last_commit_sequence, 0::BIGINT,
      v_row.events_total, v_row.events_matched, v_row.events_changed, v_row.events_queued;
    RETURN;
  END IF;

  RETURN QUERY SELECT 'ok'::TEXT, v_row.last_commit_sequence, v_through, v_scanned,
    v_row.events_total, v_row.events_matched, v_row.events_changed, v_row.events_queued;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_type_history_begin(TEXT, TEXT, TEXT, INTEGER) IS
  'Issue #2205: takes an operation''s history walk of a type (SKIP LOCKED), restarts it when the type-definition '
  'registry holds a newer definition than the walk started under (a walk started before the type had any adopts its '
  'first definition without restarting, #3248), and returns the next window: up to p_scan_size of the '
  'type''s stamped events past the cursor, in commit order, read in the type''s index. Status ok, complete, finished '
  '(read to the end now), waiting (read to the end, but events of the type are not stamped yet) or skipped.';
