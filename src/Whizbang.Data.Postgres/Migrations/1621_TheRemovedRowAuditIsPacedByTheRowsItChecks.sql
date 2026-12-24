-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1621_TheRemovedRowAuditIsPacedByTheRowsItChecks.sql
-- Date: 2026-12-23
-- Description: The walk that checks every group once for a removed count with no event behind it visits only the groups
--              a removed row or a recorded event names, and each pass is bounded by the rows it checks, not by a small
--              number of groups; it says how many groups it has left (#3237).
--
--              1319's walk (wh_check_removed_row_groups) took the next (lane, tenant, type) group of any digest bucket or
--              removed row, in that order, p_limit groups per call, and the maintenance step passed four. Almost every
--              group of a large store is a group of live buckets that never carried, so almost every group the walk
--              checked had nothing to report, and each check still read the group's buckets. The local lane sorts
--              first, so on a consumer with many local groups the walk spent days there before it reached a received
--              lane, and its findings arrived weeks after the walk began.
--
--                the groups     a group can hold a finding only when it has something removed to explain: a removed
--                               row (wh_digest_epoch_removed) or an event the bucket repair recorded
--                               (wh_unreturned_removed_events). With neither, its removed count and its recorded count
--                               are both zero; a carried part no removal stands behind is a damaged bucket, which the
--                               doubled-bucket walk (1520) finds from its own index. Each next group is one probe of
--                               each table's primary key past the cursor, so a group with nothing removed costs nothing.
--                the pace       p_limit is now the pass's budget in rows: the removed rows and recorded events of the
--                               groups it checked (one count of each group's key range, read beside the check). A pass
--                               checks at least one group, whole, however large, and stops before the next group once
--                               its budget is spent. The driver passes
--                               DoubledDigestBucketRepair:RemovedRowCheckRowsPerCycle (default 10,000).
--                the progress   the walk also answers rows_checked and groups_left (0 once done; NULL when another
--                               caller holds the cursor): the groups past the cursor that a removed row or a recorded
--                               event names, a read of both tables' keys past the cursor. The driver logs each pass and
--                               gauges what is left (whizbang.stream_integrity.removed_row_check_groups_left).
--
--              The cursor, the done flag and the findings mean what they did, so a walk the upgrade started goes on
--              from where it is, over the groups that matter.
--
--              Cost: per pass, the groups it checks (as before, each a read of the group's buckets and of the events of
--              its streams that carried), one key-range count of each group's removed rows and recorded events, and
--              the count of what is left. Never on the emit, claim, inbox or apply path; only the maintenance step
--              calls it.
--
--              Rolling deploys: the signature is unchanged and the new columns are read by name. An instance of the
--              previous release passes its group count (four) as the budget, so it checks at least one group per pass
--              where this release's instances check thousands; the walk is shared through its cursor either way.
--
-- Reversal: reversible (the down file restores 1319's wh_check_removed_row_groups verbatim)
-- Dependencies: 1319 (wh_check_removed_row_groups, wh_check_removed_row_group, the walk's settings), 460
--               (wh_digest_epoch_removed), 1312 (wh_unreturned_removed_events)
-- Objects: wh_check_removed_row_groups
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_check_removed_row_groups');
-- ── wh_check_removed_row_groups: last word 1319, whole, with 1621's groups, pace and progress ──
-- The walk: from its cursor, in (lane, tenant, type) order, the groups a removed row or a recorded event names, until the
-- rows of the groups it checked reach p_limit (at least one group). visited 0 when the walk is done, -1 when another
-- caller holds the cursor; rows_checked the removed rows and recorded events of the groups checked; groups_left the groups
-- past the cursor (0 once done, NULL while another caller holds the cursor).
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowStep.cs:TheStep_ChecksEveryGroupOnce_GivesBackRebuildsAndReportsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:ManyLocalGroupsWithNothingRemoved_DoNotHoldBackAReceivedGroupsFinding_PastOnePassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:ALargeStore_IsWalkedInPassesSetByTheRowsItChecks_AndEachPassReportsWhatIsLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:AGroupLargerThanTheBudget_IsCheckedWholeInOnePass_AndTheNextPassTakesTheNextAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:AGroupKnownOnlyByItsRecordedEvents_IsCheckedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkDriver.cs:AWalkAnotherInstanceHolds_ChecksNothing_AndLeavesTheGaugeUnknownAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_check_removed_row_groups(p_limit INTEGER, p_now TIMESTAMPTZ)
RETURNS TABLE(visited INTEGER, found INTEGER, rows_checked BIGINT, groups_left BIGINT) AS $$
#variable_conflict use_column
DECLARE
  c_version_key CONSTANT TEXT := 'removed_row_check_version';
  c_cursor_key CONSTANT TEXT := 'removed_row_check_cursor';
  v_cursor JSONB;
  v_o UUID;
  v_t TEXT;
  v_ty TEXT;
  v_next RECORD;
  v_visited INTEGER := 0;
  v_found INTEGER := 0;
  v_shape TEXT;
  v_rows BIGINT := 0;    -- 1621 (#3237): the removed rows and recorded events of the groups checked so far
  v_done BOOLEAN := FALSE;
  v_left BIGINT := 0;
BEGIN
  IF COALESCE((SELECT s.setting_value::INTEGER FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_version_key), 0) >= 1 THEN
    RETURN QUERY SELECT 0, 0, 0::BIGINT, 0::BIGINT;
    RETURN;
  END IF;
  SELECT s.setting_value::jsonb INTO v_cursor
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_cursor_key
  FOR UPDATE SKIP LOCKED;
  IF NOT FOUND THEN
    IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_cursor_key) THEN
      RETURN QUERY SELECT -1, 0, 0::BIGINT, NULL::BIGINT;
      RETURN;
    END IF;
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES (c_cursor_key, '[]', 'string',
            'The last group the removed-row walk checked, as a JSON array [lane, tenant, type] (#3074, migration 1319).',
            NOW(), 'wh_check_removed_row_groups')
    ON CONFLICT (setting_key) DO NOTHING;
    v_cursor := '[]'::jsonb;
  END IF;
  IF jsonb_array_length(v_cursor) = 3 THEN
    v_o := (v_cursor ->> 0)::uuid;
    v_t := v_cursor ->> 1;
    v_ty := v_cursor ->> 2;
  ELSE
    v_o := __EMPTY_UUID__::uuid;
    v_t := '';
    v_ty := '';
  END IF;

  LOOP
    -- 1621 (#3237): only the groups something removed names, each found through its table's primary key.
    SELECT g.o, g.t, g.ty INTO v_next
    FROM (
      (SELECT r.origin_service_id AS o, r.scope_tenant AS t, r.event_type AS ty
       FROM __SCHEMA__.wh_digest_epoch_removed r
       WHERE (r.origin_service_id, r.scope_tenant, r.event_type) > (v_o, v_t, v_ty)
       ORDER BY r.origin_service_id, r.scope_tenant, r.event_type
       LIMIT 1)
      UNION ALL
      (SELECT u.origin_service_id, u.scope_tenant, u.event_type
       FROM __SCHEMA__.wh_unreturned_removed_events u
       WHERE (u.origin_service_id, u.scope_tenant, u.event_type) > (v_o, v_t, v_ty)
       ORDER BY u.origin_service_id, u.scope_tenant, u.event_type
       LIMIT 1)
    ) g
    ORDER BY g.o, g.t, g.ty
    LIMIT 1;
    IF NOT FOUND THEN
      v_done := TRUE;
      EXIT;
    END IF;
    -- 1621 (#3237): a pass checks at least one group, whole, and stops before the next once its budget is spent.
    EXIT WHEN v_visited > 0 AND v_rows >= GREATEST(p_limit, 1);
    v_o := v_next.o;
    v_t := v_next.t;
    v_ty := v_next.ty;
    v_visited := v_visited + 1;
    v_rows := v_rows
      + (SELECT COUNT(*) FROM __SCHEMA__.wh_digest_epoch_removed r
         WHERE r.origin_service_id = v_o AND r.scope_tenant = v_t AND r.event_type = v_ty)
      + (SELECT COUNT(*) FROM __SCHEMA__.wh_unreturned_removed_events u
         WHERE u.origin_service_id = v_o AND u.scope_tenant = v_t AND u.event_type = v_ty);
    SELECT c.shape INTO v_shape FROM __SCHEMA__.wh_check_removed_row_group(v_o, v_t, v_ty, p_now) c;
    IF v_shape <> 'none' THEN
      v_found := v_found + 1;
    END IF;
  END LOOP;

  UPDATE __SCHEMA__.wh_settings
  SET setting_value = jsonb_build_array(v_o, v_t, v_ty)::text, updated_at = NOW(), updated_by = 'wh_check_removed_row_groups'
  WHERE setting_key = c_cursor_key AND v_visited > 0;

  IF v_done THEN
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES (c_version_key, '1', 'integer',
            'Gates the walk that checks every group''s removed rows against its carried parts once (#3074). 0 = to do, 1 = done.',
            NOW(), 'wh_check_removed_row_groups')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = '1', updated_at = NOW(), updated_by = 'wh_check_removed_row_groups';
  ELSE
    SELECT COUNT(*) INTO v_left
    FROM (
      SELECT r.origin_service_id, r.scope_tenant, r.event_type
      FROM __SCHEMA__.wh_digest_epoch_removed r
      WHERE (r.origin_service_id, r.scope_tenant, r.event_type) > (v_o, v_t, v_ty)
      UNION
      SELECT u.origin_service_id, u.scope_tenant, u.event_type
      FROM __SCHEMA__.wh_unreturned_removed_events u
      WHERE (u.origin_service_id, u.scope_tenant, u.event_type) > (v_o, v_t, v_ty)
    ) g;
  END IF;

  RETURN QUERY SELECT v_visited, v_found, v_rows, v_left;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_check_removed_row_groups(INTEGER, TIMESTAMPTZ) IS
  '1319 (#3074), 1621 (#3237): one slice of the walk that checks every (lane, tenant, type) group a removed row or a recorded event names once for a removed count with no event behind it (wh_check_removed_row_group), from its cursor, until the removed rows and recorded events of the groups checked reach p_limit (at least one group). Returns visited (0 when done, -1 when another caller holds the cursor), found, rows_checked and groups_left (0 once done, NULL while another caller holds the cursor).';
