-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1621_TheRemovedRowAuditIsPacedByTheRowsItChecks.sql (#3237): restores 1319's
-- wh_check_removed_row_groups verbatim, which takes p_limit groups of any digest bucket or removed row per call. The walk's
-- cursor and done flag mean the same in both, so a walk in progress goes on from where it is.
-- Objects: wh_check_removed_row_groups

SELECT __SCHEMA__.drop_all_overloads('wh_check_removed_row_groups');
-- The walk: the next p_limit groups after its cursor, in (lane, tenant, type) order, from the groups any bucket that ever
-- carried or any removed row names. visited 0 when the walk is done, -1 when another caller holds the cursor.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowStep.cs:TheStep_ChecksEveryGroupOnce_GivesBackRebuildsAndReportsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_check_removed_row_groups(p_limit INTEGER, p_now TIMESTAMPTZ)
RETURNS TABLE(visited INTEGER, found INTEGER) AS $$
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
BEGIN
  IF COALESCE((SELECT s.setting_value::INTEGER FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_version_key), 0) >= 1 THEN
    RETURN QUERY SELECT 0, 0;
    RETURN;
  END IF;
  SELECT s.setting_value::jsonb INTO v_cursor
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_cursor_key
  FOR UPDATE SKIP LOCKED;
  IF NOT FOUND THEN
    IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_cursor_key) THEN
      RETURN QUERY SELECT -1, 0;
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
    EXIT WHEN v_visited >= GREATEST(p_limit, 1);
    SELECT g.o, g.t, g.ty INTO v_next
    FROM (
      (SELECT d.origin_service_id AS o, d.scope_tenant AS t, d.event_type AS ty
       FROM __SCHEMA__.wh_stream_digests d
       WHERE (d.origin_service_id, d.scope_tenant, d.event_type) > (v_o, v_t, v_ty)
       ORDER BY d.origin_service_id, d.scope_tenant, d.event_type
       LIMIT 1)
      UNION ALL
      (SELECT r.origin_service_id, r.scope_tenant, r.event_type
       FROM __SCHEMA__.wh_digest_epoch_removed r
       WHERE (r.origin_service_id, r.scope_tenant, r.event_type) > (v_o, v_t, v_ty)
       ORDER BY r.origin_service_id, r.scope_tenant, r.event_type
       LIMIT 1)
    ) g
    ORDER BY g.o, g.t, g.ty
    LIMIT 1;
    EXIT WHEN NOT FOUND;
    v_o := v_next.o;
    v_t := v_next.t;
    v_ty := v_next.ty;
    v_visited := v_visited + 1;
    SELECT c.shape INTO v_shape FROM __SCHEMA__.wh_check_removed_row_group(v_o, v_t, v_ty, p_now) c;
    IF v_shape <> 'none' THEN
      v_found := v_found + 1;
    END IF;
  END LOOP;

  UPDATE __SCHEMA__.wh_settings
  SET setting_value = jsonb_build_array(v_o, v_t, v_ty)::text, updated_at = NOW(), updated_by = 'wh_check_removed_row_groups'
  WHERE setting_key = c_cursor_key AND v_visited > 0;

  IF v_visited < GREATEST(p_limit, 1) THEN
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES (c_version_key, '1', 'integer',
            'Gates the walk that checks every group''s removed rows against its carried parts once (#3074). 0 = to do, 1 = done.',
            NOW(), 'wh_check_removed_row_groups')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = '1', updated_at = NOW(), updated_by = 'wh_check_removed_row_groups';
  END IF;

  RETURN QUERY SELECT v_visited, v_found;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_check_removed_row_groups(INTEGER, TIMESTAMPTZ) IS
  '1319 (#3074): one bounded slice of the walk that checks every (lane, tenant, type) group once for a removed count with no event behind it (wh_check_removed_row_group), from its cursor. Returns visited (0 when done, -1 when another caller holds the cursor) and found.';
