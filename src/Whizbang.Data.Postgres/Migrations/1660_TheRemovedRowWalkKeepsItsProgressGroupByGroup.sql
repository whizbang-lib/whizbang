-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1660_TheRemovedRowWalkKeepsItsProgressGroupByGroup.sql
-- Date: 2026-12-25
-- Description: The walk that checks every group once for a removed count with no event behind it checks one group per
--              statement, so the progress of every group is saved as it is made, and a group whose check does not finish
--              in time is set aside and reported instead of holding the walk (#3312).
--
--              1621's walk (wh_check_removed_row_groups) checked groups in one statement until their removed rows reached
--              the pass's budget, and saved its cursor at the statement's end. What a group costs is not its removed rows
--              but its buckets and the events of its streams that carried, so on a store with few removed rows and costly
--              groups the budget never stopped the loop: one statement tried every group left, ran into the client's
--              command timeout, lost everything it had done, and the next pass did the same.
--
--                wh_check_next_removed_row_group   (new) checks the one group after the cursor and moves the cursor past
--                                 it, in one short transaction. The driver calls it until the pass's budget of rows
--                                 or of time is spent (DoubledDigestBucketRepair:RemovedRowCheckRowsPerCycle and
--                                 RemovedRowCheckMaxDuration).
--                wh_set_aside_removed_row_group    (new) moves the cursor past the group after it without checking it and
--                                 records the group in wh_removed_row_findings with the shape 'unchecked', which the
--                                 driver reports once by name. The driver calls it when that group's check ran out of time
--                                 as the first of a pass. It does nothing unless the cursor still stands where the caller
--                                 saw it, so an instance never sets aside a group another one has walked past.
--                wh_next_unchecked_removed_row_group   (new) the retry of the groups set aside. The walk visits a group
--                                 once and is then done, so nothing else would reach them again. Once it is done, this
--                                 answers the next group still recorded as unchecked, in the walk's order, behind a
--                                 cursor of its own (wh_settings removed_row_retry_cursor), and moves that cursor past
--                                 it before the driver checks the group: each lap over the unchecked groups tries each
--                                 one once, whatever becomes of the try. No row at the end of a lap, which the next
--                                 pass starts again. A try that runs out of time leaves the finding as it was,
--                                 reported once; one that finishes replaces or removes it.
--                wh_removed_row_groups_left        (new) the groups the walk has still to check, read once per pass
--                                 instead of once per group.
--                _wh_next_removed_row_group, _wh_lock_removed_row_cursor, _wh_move_removed_row_cursor,
--                _wh_finish_removed_row_walk, _wh_removed_row_walk_done   (new) the parts the functions above share, each
--                                 as 1621 wrote it inline.
--                wh_check_removed_row_groups       the previous release's call, kept for a rolling deploy: the same
--                                 answer from the same parts, and it starts no further group five seconds in, well inside
--                                 the default command timeout.
--
--              The cursor, the done flag and the other findings mean what they did, so a walk in progress goes on from where
--              it is. A finding of shape 'unchecked' is replaced, or removed, by any later check of its group.
--
--              Cost: per group, the check as before, two primary-key probes for the next group and two for whether one
--              follows, and one update of the cursor's setting row; per pass, one count of the groups left. Once
--              the walk is done, a pass reads the findings, and per retry moves the retry cursor and checks one group. Never on the
--              emit, claim, inbox or apply path; only the maintenance step calls it.
--
--              Rolling deploys: an instance of the previous release calls wh_check_removed_row_groups with the signature
--              and the columns it knows. Both walk through the one cursor.
--
-- Reversal: reversible (the down file restores 1621's wh_check_removed_row_groups verbatim and drops the new functions)
-- Dependencies: 1621 (wh_check_removed_row_groups), 1442 (wh_check_removed_row_group), 1319 (the walk's settings,
--               wh_removed_row_findings), 460 (wh_digest_epoch_removed), 1312 (wh_unreturned_removed_events)
-- Objects: _wh_next_removed_row_group, _wh_lock_removed_row_cursor, _wh_move_removed_row_cursor,
--          _wh_finish_removed_row_walk, _wh_removed_row_walk_done, wh_check_next_removed_row_group, wh_set_aside_removed_row_group, wh_removed_row_groups_left,
--          wh_next_unchecked_removed_row_group, wh_check_removed_row_groups
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_next_removed_row_group');
-- The first group after the one named, in (lane, tenant, type) order, that a removed row or a recorded event names; no
-- row past the last. One probe of each table's primary key.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:ALargeStore_IsWalkedInPassesSetByTheRowsItChecks_AndEachPassReportsWhatIsLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:AGroupKnownOnlyByItsRecordedEvents_IsCheckedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_next_removed_row_group(p_origin UUID, p_tenant TEXT, p_type TEXT)
RETURNS TABLE(origin_service_id UUID, scope_tenant TEXT, event_type TEXT) AS $$
  SELECT g.o, g.t, g.ty
  FROM (
    (SELECT r.origin_service_id AS o, r.scope_tenant AS t, r.event_type AS ty
     FROM __SCHEMA__.wh_digest_epoch_removed r
     WHERE (r.origin_service_id, r.scope_tenant, r.event_type) > (p_origin, p_tenant, p_type)
     ORDER BY r.origin_service_id, r.scope_tenant, r.event_type
     LIMIT 1)
    UNION ALL
    (SELECT u.origin_service_id, u.scope_tenant, u.event_type
     FROM __SCHEMA__.wh_unreturned_removed_events u
     WHERE (u.origin_service_id, u.scope_tenant, u.event_type) > (p_origin, p_tenant, p_type)
     ORDER BY u.origin_service_id, u.scope_tenant, u.event_type
     LIMIT 1)
  ) g
  ORDER BY g.o, g.t, g.ty
  LIMIT 1;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_next_removed_row_group(UUID, TEXT, TEXT) IS
  '1660 (#3312): the first (lane, tenant, type) group after the one named that a removed row or a recorded event names; no row past the last.';

SELECT __SCHEMA__.drop_all_overloads('_wh_lock_removed_row_cursor');
-- Takes a cursor of the audit (the walk's, or the retry lap's) for the caller's transaction and answers it; NULL when another
-- caller holds it. A cursor row that is not there is written at the start, which is safe because a check is idempotent.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkDriver.cs:AWalkAnotherInstanceHolds_ChecksNothing_AndLeavesTheGaugeUnknownAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:TheWalk_StartsAgain_WhenItsCursorRowIsGoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkRetry.cs:ALapAnotherInstanceIsOn_IsLeftToItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_removed_row_cursor(p_key TEXT) RETURNS TEXT AS $$
DECLARE
  v_cursor TEXT;
BEGIN
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  SELECT p_key, '[]', 'string',
         'The last group the removed-row walk (or its retry lap) reached, as a JSON array [lane, tenant, type] (#3074, #3312).',
         NOW(), '_wh_lock_removed_row_cursor'
  WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = p_key)
  ON CONFLICT (setting_key) DO NOTHING;

  SELECT s.setting_value INTO v_cursor
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = p_key
  FOR UPDATE SKIP LOCKED;
  RETURN v_cursor;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_removed_row_cursor(TEXT) IS
  '1660 (#3312): takes a cursor of the removed-row audit (removed_row_check_cursor or removed_row_retry_cursor) for the caller''s transaction and answers it, a JSON array [lane, tenant, type] or [] at the start; NULL when another caller holds it.';

SELECT __SCHEMA__.drop_all_overloads('_wh_move_removed_row_cursor');
-- Moves the walk's cursor, which the caller holds, to the group named, and records the walk as done when no group follows.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:AGroupThatRunsOutOfTime_LosesNoProgress_AndCannotHoldTheWalkInPlaceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:AGroupLargerThanTheBudget_IsCheckedWholeInOnePass_AndTheNextPassTakesTheNextAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_move_removed_row_cursor(p_origin UUID, p_tenant TEXT, p_type TEXT) RETURNS VOID AS $$
BEGIN
  UPDATE __SCHEMA__.wh_settings
  SET setting_value = jsonb_build_array(p_origin, p_tenant, p_type)::text, updated_at = NOW(), updated_by = '_wh_move_removed_row_cursor'
  WHERE setting_key = 'removed_row_check_cursor';

  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__._wh_next_removed_row_group(p_origin, p_tenant, p_type)) THEN
    PERFORM __SCHEMA__._wh_finish_removed_row_walk();
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_move_removed_row_cursor(UUID, TEXT, TEXT) IS
  '1660 (#3312): moves the removed-row walk''s cursor, which the caller holds, to the group named, and records the walk as done when no group follows it.';

SELECT __SCHEMA__.drop_all_overloads('_wh_finish_removed_row_walk');
-- Records the walk as done.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:AGroupLargerThanTheBudget_IsCheckedWholeInOnePass_AndTheNextPassTakesTheNextAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:AStoreWithNothingRemoved_FinishesTheWalkAtOnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_finish_removed_row_walk() RETURNS VOID AS $$
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('removed_row_check_version', '1', 'integer',
          'Gates the walk that checks every group''s removed rows against its carried parts once (#3074). 0 = to do, 1 = done.',
          NOW(), '_wh_finish_removed_row_walk')
  ON CONFLICT (setting_key) DO UPDATE SET setting_value = '1', updated_at = NOW(), updated_by = '_wh_finish_removed_row_walk';
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__._wh_finish_removed_row_walk() IS
  '1660 (#3312): records the removed-row walk as done (removed_row_check_version = 1).';

SELECT __SCHEMA__.drop_all_overloads('_wh_removed_row_walk_done');
-- Whether the walk is done.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:AGroupLargerThanTheBudget_IsCheckedWholeInOnePass_AndTheNextPassTakesTheNextAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_removed_row_walk_done() RETURNS BOOLEAN AS $$
  SELECT COALESCE((SELECT s.setting_value::INTEGER FROM __SCHEMA__.wh_settings s
                   WHERE s.setting_key = 'removed_row_check_version'), 0) >= 1;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_removed_row_walk_done() IS
  '1660 (#3312): whether the removed-row walk has checked every group (removed_row_check_version >= 1).';

SELECT __SCHEMA__.drop_all_overloads('wh_check_next_removed_row_group');
-- One group of the walk: checks the group after the cursor (wh_check_removed_row_group) and moves the cursor past it.
-- visited 1 when it checked a group, 0 when the walk is done, -1 when another caller holds the cursor; shape what the check
-- found ('none' when the group balances); rows_checked the group's removed rows and recorded events.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:AGroupThatRunsOutOfTime_LosesNoProgress_AndCannotHoldTheWalkInPlaceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:APass_StartsNoFurtherGroup_OnceItHasRunForItsTimeBound_AndTheNextGoesOnFromThereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:ALargeStore_IsWalkedInPassesSetByTheRowsItChecks_AndEachPassReportsWhatIsLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkDriver.cs:AWalkAnotherInstanceHolds_ChecksNothing_AndLeavesTheGaugeUnknownAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_check_next_removed_row_group(p_now TIMESTAMPTZ)
RETURNS TABLE(visited INTEGER, shape TEXT, rows_checked BIGINT) AS $$
DECLARE
  v_cursor JSONB;
  v_group RECORD;
  v_shape TEXT;
  v_rows BIGINT;
BEGIN
  IF __SCHEMA__._wh_removed_row_walk_done() THEN
    RETURN QUERY SELECT 0, 'none'::text, 0::BIGINT;
    RETURN;
  END IF;
  v_cursor := __SCHEMA__._wh_lock_removed_row_cursor('removed_row_check_cursor')::jsonb;
  IF v_cursor IS NULL THEN
    RETURN QUERY SELECT -1, 'none'::text, 0::BIGINT;
    RETURN;
  END IF;

  SELECT n.origin_service_id AS o, n.scope_tenant AS t, n.event_type AS ty INTO v_group
  FROM __SCHEMA__._wh_next_removed_row_group(
    COALESCE((v_cursor ->> 0)::uuid, __EMPTY_UUID__::uuid), COALESCE(v_cursor ->> 1, ''), COALESCE(v_cursor ->> 2, '')) n;
  IF NOT FOUND THEN
    PERFORM __SCHEMA__._wh_finish_removed_row_walk();
    RETURN QUERY SELECT 0, 'none'::text, 0::BIGINT;
    RETURN;
  END IF;

  SELECT c.shape INTO v_shape FROM __SCHEMA__.wh_check_removed_row_group(v_group.o, v_group.t, v_group.ty, p_now) c;
  v_rows := (SELECT COUNT(*) FROM __SCHEMA__.wh_digest_epoch_removed r
             WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty)
          + (SELECT COUNT(*) FROM __SCHEMA__.wh_unreturned_removed_events u
             WHERE u.origin_service_id = v_group.o AND u.scope_tenant = v_group.t AND u.event_type = v_group.ty);
  PERFORM __SCHEMA__._wh_move_removed_row_cursor(v_group.o, v_group.t, v_group.ty);
  RETURN QUERY SELECT 1, v_shape, v_rows;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_check_next_removed_row_group(TIMESTAMPTZ) IS
  '1660 (#3312): one group of the walk that checks every (lane, tenant, type) group a removed row or a recorded event names once for a removed count with no event behind it: checks the group after the cursor (wh_check_removed_row_group) and moves the cursor past it, so each group''s progress is saved with it. Returns visited (1, 0 when the walk is done, -1 when another caller holds the cursor), the shape found and the rows checked.';

SELECT __SCHEMA__.drop_all_overloads('wh_set_aside_removed_row_group');
-- Moves the walk past the group after p_cursor without checking it, and records it as a finding of shape 'unchecked'
-- (one row naming it). No row, and nothing written, when the walk is done, another caller holds the cursor, or the cursor no
-- longer stands at p_cursor. A group already recorded as unchecked keeps its finding as reported.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:AGroupThatRunsOutOfTime_LosesNoProgress_AndCannotHoldTheWalkInPlaceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:AGroupIsSetAside_OnlyWhileTheWalkStandsWhereTheCallerSawItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_set_aside_removed_row_group(p_cursor TEXT, p_now TIMESTAMPTZ)
RETURNS TABLE(origin_service_id UUID, scope_tenant TEXT, event_type TEXT) AS $$
#variable_conflict use_column
DECLARE
  v_cursor JSONB;
  v_group RECORD;
BEGIN
  IF __SCHEMA__._wh_removed_row_walk_done() THEN
    RETURN;
  END IF;
  v_cursor := __SCHEMA__._wh_lock_removed_row_cursor('removed_row_check_cursor')::jsonb;
  IF v_cursor IS DISTINCT FROM p_cursor::jsonb THEN
    RETURN;
  END IF;

  FOR v_group IN
    SELECT n.origin_service_id AS o, n.scope_tenant AS t, n.event_type AS ty
    FROM __SCHEMA__._wh_next_removed_row_group(
      COALESCE((v_cursor ->> 0)::uuid, __EMPTY_UUID__::uuid), COALESCE(v_cursor ->> 1, ''), COALESCE(v_cursor ->> 2, '')) n
  LOOP
    INSERT INTO __SCHEMA__.wh_removed_row_findings AS f
      (origin_service_id, scope_tenant, event_type, shape, events, streams, candidate_epochs, unrecorded, found_at, updated_at)
    VALUES (v_group.o, v_group.t, v_group.ty, 'unchecked', 0, 0, ARRAY[]::BIGINT[], ARRAY[]::INTEGER[], p_now, p_now)
    ON CONFLICT (origin_service_id, scope_tenant, event_type) DO UPDATE SET
      reported = f.reported AND f.shape = EXCLUDED.shape, shape = EXCLUDED.shape, events = EXCLUDED.events, streams = EXCLUDED.streams,
      candidate_epochs = EXCLUDED.candidate_epochs, unrecorded = EXCLUDED.unrecorded, updated_at = EXCLUDED.updated_at;
    PERFORM __SCHEMA__._wh_move_removed_row_cursor(v_group.o, v_group.t, v_group.ty);
    RETURN QUERY SELECT v_group.o, v_group.t, v_group.ty;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_set_aside_removed_row_group(TEXT, TIMESTAMPTZ) IS
  '1660 (#3312): moves the removed-row walk past the group after p_cursor without checking it and records the group in wh_removed_row_findings with the shape unchecked; for a group whose check ran out of time with a pass to itself. Returns the group, or no row, with nothing written, when the walk is done, another caller holds the cursor or the cursor has moved from p_cursor.';

SELECT __SCHEMA__.drop_all_overloads('wh_next_unchecked_removed_row_group');
-- The next group of the retry lap: once the walk is done, the first group after the lap's cursor whose finding says it was not
-- checked. The cursor moves past the group here, before anything checks it, so a lap tries each group once. No row, at the
-- end of a lap (the cursor returns to the start, for the next pass), while another caller holds the cursor, while the walk is
-- not done, and when no group is unchecked, which costs two reads and writes nothing.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkRetry.cs:AGroupSetAside_IsCheckedOnTheNextLap_OnceItsCheckFinishesInTimeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkRetry.cs:AGroupThatStaysTooSlow_IsTriedOncePerLap_WithoutAnotherWarning_OrAFailedStepAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkRetry.cs:ALapAnotherInstanceIsOn_IsLeftToItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_next_unchecked_removed_row_group()
RETURNS TABLE(origin_service_id UUID, scope_tenant TEXT, event_type TEXT) AS $$
#variable_conflict use_column
DECLARE
  c_cursor_key CONSTANT TEXT := 'removed_row_retry_cursor';
  v_cursor JSONB;
  v_group RECORD;
BEGIN
  IF NOT __SCHEMA__._wh_removed_row_walk_done()
     OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_removed_row_findings f WHERE f.shape = 'unchecked') THEN
    RETURN;
  END IF;
  v_cursor := __SCHEMA__._wh_lock_removed_row_cursor(c_cursor_key)::jsonb;
  IF v_cursor IS NULL THEN
    RETURN;
  END IF;

  FOR v_group IN
    SELECT f.origin_service_id AS o, f.scope_tenant AS t, f.event_type AS ty
    FROM __SCHEMA__.wh_removed_row_findings f
    WHERE f.shape = 'unchecked'
      AND (f.origin_service_id, f.scope_tenant, f.event_type)
        > (COALESCE((v_cursor ->> 0)::uuid, __EMPTY_UUID__::uuid), COALESCE(v_cursor ->> 1, ''), COALESCE(v_cursor ->> 2, ''))
    ORDER BY f.origin_service_id, f.scope_tenant, f.event_type
    LIMIT 1
  LOOP
    UPDATE __SCHEMA__.wh_settings
    SET setting_value = jsonb_build_array(v_group.o, v_group.t, v_group.ty)::text, updated_at = NOW(),
        updated_by = 'wh_next_unchecked_removed_row_group'
    WHERE setting_key = c_cursor_key;
    RETURN QUERY SELECT v_group.o, v_group.t, v_group.ty;
    RETURN;
  END LOOP;

  -- The lap is over: the next call starts the next one.
  UPDATE __SCHEMA__.wh_settings
  SET setting_value = '[]', updated_at = NOW(), updated_by = 'wh_next_unchecked_removed_row_group'
  WHERE setting_key = c_cursor_key;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_next_unchecked_removed_row_group() IS
  '1660 (#3312): once the removed-row walk is done, the next group its findings record as unchecked, behind a cursor of its own (removed_row_retry_cursor) that moves past the group before it is checked, so each lap over the unchecked groups tries each one once. No row at the end of a lap, while another caller holds the cursor, while the walk is not done, or when no group is unchecked.';

SELECT __SCHEMA__.drop_all_overloads('wh_removed_row_groups_left');
-- The groups the walk has still to check: those a removed row or a recorded event names past its cursor; 0 once it is done.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:ALargeStore_IsWalkedInPassesSetByTheRowsItChecks_AndEachPassReportsWhatIsLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:APass_StartsNoFurtherGroup_OnceItHasRunForItsTimeBound_AndTheNextGoesOnFromThereAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_removed_row_groups_left() RETURNS BIGINT AS $$
DECLARE
  v_cursor JSONB;
  v_o UUID;
  v_t TEXT;
  v_ty TEXT;
BEGIN
  IF __SCHEMA__._wh_removed_row_walk_done() THEN
    RETURN 0;
  END IF;
  SELECT s.setting_value::jsonb INTO v_cursor FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'removed_row_check_cursor';
  v_o := COALESCE((v_cursor ->> 0)::uuid, __EMPTY_UUID__::uuid);
  v_t := COALESCE(v_cursor ->> 1, '');
  v_ty := COALESCE(v_cursor ->> 2, '');
  RETURN (
    SELECT COUNT(*)
    FROM (
      SELECT r.origin_service_id, r.scope_tenant, r.event_type
      FROM __SCHEMA__.wh_digest_epoch_removed r
      WHERE (r.origin_service_id, r.scope_tenant, r.event_type) > (v_o, v_t, v_ty)
      UNION
      SELECT u.origin_service_id, u.scope_tenant, u.event_type
      FROM __SCHEMA__.wh_unreturned_removed_events u
      WHERE (u.origin_service_id, u.scope_tenant, u.event_type) > (v_o, v_t, v_ty)
    ) g);
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_removed_row_groups_left() IS
  '1660 (#3312): the (lane, tenant, type) groups the removed-row walk has still to check: those a removed row or a recorded event names past its cursor; 0 once the walk is done.';

SELECT __SCHEMA__.drop_all_overloads('wh_check_removed_row_groups');
-- ── wh_check_removed_row_groups: last word 1621, for an instance of the previous release during a rolling deploy ──
-- 1621's answer, one group at a time through wh_check_next_removed_row_group. It also starts no further group five seconds
-- in: its caller passes no time bound and waits for the default command timeout of 30 seconds.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:AGroupLargerThanTheBudget_IsCheckedWholeInOnePass_AndTheNextPassTakesTheNextAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:AGroupKnownOnlyByItsRecordedEvents_IsCheckedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:ThePreviousReleasesCall_KeepsTheWalksMeaningAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_check_removed_row_groups(p_limit INTEGER, p_now TIMESTAMPTZ)
RETURNS TABLE(visited INTEGER, found INTEGER, rows_checked BIGINT, groups_left BIGINT) AS $$
DECLARE
  v_started CONSTANT TIMESTAMPTZ := clock_timestamp();
  v_next RECORD;
  v_visited INTEGER := 0;
  v_found INTEGER := 0;
  v_rows BIGINT := 0;
BEGIN
  LOOP
    SELECT * INTO v_next FROM __SCHEMA__.wh_check_next_removed_row_group(p_now);
    IF v_next.visited < 0 THEN
      RETURN QUERY SELECT -1, 0, 0::BIGINT, NULL::BIGINT;
      RETURN;
    END IF;
    EXIT WHEN v_next.visited = 0;
    v_visited := v_visited + 1;
    v_found := v_found + (v_next.shape <> 'none')::int;
    v_rows := v_rows + v_next.rows_checked;
    EXIT WHEN v_rows >= p_limit OR clock_timestamp() - v_started >= INTERVAL '5 seconds';
  END LOOP;
  RETURN QUERY SELECT v_visited, v_found, v_rows, __SCHEMA__.wh_removed_row_groups_left();
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_check_removed_row_groups(INTEGER, TIMESTAMPTZ) IS
  '1660 (#3312): the previous release''s call of the removed-row walk (1319 #3074, 1621 #3237), kept for a rolling deploy: checks groups through wh_check_next_removed_row_group until their removed rows and recorded events reach p_limit or five seconds have passed (at least one group). Returns visited (0 when done, -1 when another caller holds the cursor), found, rows_checked and groups_left (0 once done, NULL while another caller holds the cursor).';

COMMENT ON TABLE __SCHEMA__.wh_removed_row_findings IS
  '1319 (#3074): the groups whose removed counts have no event behind them: held-live (a carried part on a wholly live stream) or unbalanced (the removed rows do not sum to the carried parts and the recorded events). 1660 (#3312): or unchecked, a group the walk set aside because its check did not finish in time, tried again once on each lap over the unchecked groups. A row stays until a check finds the group balanced; reported once.';
