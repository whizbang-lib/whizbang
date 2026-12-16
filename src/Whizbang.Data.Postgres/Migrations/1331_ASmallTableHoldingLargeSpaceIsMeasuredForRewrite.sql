-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1331_ASmallTableHoldingLargeSpaceIsMeasuredForRewrite.sql
-- Date: 2026-12-12
-- Description: A framework table of few rows that holds a large relation (heap, TOAST and indexes) is measured for
--              rewrite whatever its row count (#3085).
--
--              The failure. The rewrite scan (_wh_table_rewrite_scan, 430) measured only tables holding at least
--              table_rewrite_min_rows rows (default 1,000): with fewer, a heap's per-row average is page overhead. The
--              dead-letter store keeps whole envelopes, stored out of line, so a purge of large ones leaves a TOAST
--              relation of many megabytes under a few hundred live rows. The estimate reads that TOAST relation as
--              bloated (its chunk count is floored at the same minimum, 430), but the table never reached the scan, so
--              nothing returned the space: one service held 134 MB for 223 rows.
--
--              Now a table is measured when it holds at least table_rewrite_min_rows rows, or when its whole relation
--              (pg_total_relation_size: heap, TOAST and indexes) is at least table_rewrite_min_bytes (default 64 MiB,
--              published from Whizbang:Workers:Maintenance:TableRewriteMinBytes on every start). Below that size a table
--              of so few rows costs nothing worth a rewrite. The estimate, the threshold and the regrowth floor are
--              unchanged, so a lean small table is still never offered.
--
--                _wh_table_rewrite_scan   430's definition, with the size admission beside the row floor.
--
--              Cost. A catalog read per framework table (pg_total_relation_size) on the maintenance cycle's rewrite scan;
--              nothing scans a table and nothing is written.
--
--              Rolling deploys. The signature and columns are unchanged. An instance before this version does not
--              publish table_rewrite_min_bytes, and the scan reads the default.
--
--              Number 1331: 1306 to 1329 are taken by the round's other branches, 1330 by #3082.
--
-- Dependencies: 430 (_wh_table_rewrite_scan, wh_estimate_table_bloat), 411 (wh_table_rewrite_history)
-- Objects: _wh_table_rewrite_scan
-- Reversal: reversible (the down file restores 430's definition; nothing is written)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- ── _wh_table_rewrite_scan: last word 430, copied whole; 1331 measures a small table holding large space ──
-- <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableRewriteDetectionSqlTests.cs:ADeadLetterTableWhosePurgedEnvelopesLeftToast_IsACandidateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableRewriteDetectionSqlTests.cs:ASmallTableBelowTheByteFloor_IsStillNotMeasuredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteRegrowthFloorSqlTests.cs:ARewrittenTable_BelowItsRegrowthFloor_IsHeldBackAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ToastAwareBloatEstimateSqlTests.cs:AMostlyDeadToast_UnderALeanHeap_IsACandidateAsync</tests>
-- Every framework table in this schema with at least table_rewrite_min_rows rows, or whose whole relation is at least
-- table_rewrite_min_bytes: its estimate, whether it is queued, and the floor its latest recorded rewrite set
-- (bloat_after * table_rewrite_regrowth_factor), NULL with no history.
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_table_rewrite_scan()
RETURNS TABLE (table_name TEXT, bloat_ratio NUMERIC, requested BOOLEAN, regrowth_floor NUMERIC)
LANGUAGE sql
STABLE
AS $$
  WITH s AS (
    SELECT COALESCE((SELECT setting_value FROM __SCHEMA__.wh_settings WHERE setting_key = 'table_rewrite_min_rows'), '1000')::BIGINT AS min_rows,
           COALESCE((SELECT setting_value FROM __SCHEMA__.wh_settings WHERE setting_key = 'table_rewrite_min_bytes'), '67108864')::BIGINT AS min_bytes,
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
    -- 1331 (#3085): or a table of few rows whose heap, TOAST and indexes hold at least min_bytes.
    AND (c.reltuples >= s.min_rows OR pg_total_relation_size(c.oid) >= s.min_bytes);
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_table_rewrite_scan() IS
'Every framework table with at least table_rewrite_min_rows rows, or whose whole relation (heap, TOAST, indexes) is at least table_rewrite_min_bytes (1331, #3085): its bloat estimate, whether it is queued, and the floor its latest rewrite set (bloat_after times table_rewrite_regrowth_factor; NULL without history). Read by wh_tables_needing_rewrite and wh_table_rewrite_queue_status.';
