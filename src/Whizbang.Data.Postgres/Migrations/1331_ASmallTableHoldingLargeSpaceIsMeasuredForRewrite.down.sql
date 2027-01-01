-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1331_ASmallTableHoldingLargeSpaceIsMeasuredForRewrite.sql (#3085): restores 430's
-- _wh_table_rewrite_scan, which measures only tables of at least table_rewrite_min_rows rows. Nothing was written.
-- Objects: _wh_table_rewrite_scan
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>operations/infrastructure/storage-maintenance#post-rewrite-floor</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteRegrowthFloorSqlTests.cs:ARewrittenTable_BelowItsRegrowthFloor_IsHeldBackAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_table_rewrite_scan()
RETURNS TABLE (table_name TEXT, bloat_ratio NUMERIC, requested BOOLEAN, regrowth_floor NUMERIC)
LANGUAGE sql
STABLE
AS $$
  WITH s AS (
    SELECT COALESCE((SELECT setting_value FROM __SCHEMA__.wh_settings WHERE setting_key = 'table_rewrite_min_rows'), '1000')::BIGINT AS min_rows,
           COALESCE((SELECT setting_value FROM __SCHEMA__.wh_settings WHERE setting_key = 'table_rewrite_regrowth_factor'), '1.5')::NUMERIC AS factor,
           string_to_array(NULLIF(COALESCE((SELECT setting_value FROM __SCHEMA__.wh_settings WHERE setting_key = 'pending_table_rewrites'), ''), ''), ',') AS queued
  ), h AS (
    SELECT DISTINCT ON (r.table_name) r.table_name, r.bloat_after
    FROM __SCHEMA__.wh_table_rewrite_history r
    WHERE r.bloat_after IS NOT NULL
    ORDER BY r.table_name, r.id DESC
  )
  SELECT c.relname::TEXT,
         __SCHEMA__.wh_estimate_table_bloat(c.relname::TEXT),
         (s.queued IS NOT NULL AND c.relname = ANY(s.queued)),
         h.bloat_after * s.factor
  FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace
  CROSS JOIN s
  LEFT JOIN h ON h.table_name = c.relname
  WHERE n.nspname = replace('__SCHEMA__', '"', '')
    AND c.relkind = 'r'
    AND c.relname LIKE 'wh\_%'
    AND c.reltuples >= s.min_rows;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_table_rewrite_scan() IS
'Every framework table with at least table_rewrite_min_rows rows: its bloat estimate, whether it is queued, and the floor its latest rewrite set (bloat_after times table_rewrite_regrowth_factor; NULL without history). Read by wh_tables_needing_rewrite and wh_table_rewrite_queue_status.';
