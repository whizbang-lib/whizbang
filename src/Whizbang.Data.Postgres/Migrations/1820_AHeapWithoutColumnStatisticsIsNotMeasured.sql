-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1820_AHeapWithoutColumnStatisticsIsNotMeasured.sql
-- Date: 2026-12-27
-- Description: A heap whose column statistics are missing is not measured for bloat, and is measured once they exist
--              (#3363).
--
--              The failure. The estimate (wh_estimate_table_bloat, 430) divides the heap's bytes by its rows times the
--              expected row size (wh_expected_row_bytes): the pg_stats widths of its columns plus 28 bytes of overhead.
--              VACUUM sets the row count and ANALYZE the widths, so a table vacuumed before it was first analyzed had
--              rows and no widths, and its expected row was the 28 bytes alone. A healthy table then read several times
--              bloated, past the threshold of 3, and was rewritten for nothing.
--
--              Now a heap without column statistics has no ratio (NULL), as a TOAST relation whose chunk count is unknown
--              has none (430).
--                wh_expected_row_bytes          NULL when no column has statistics.
--                wh_estimate_table_bloat        divides by it as it is. GREATEST(NULL, 1) is 1, so the old guard would
--                                               have read the missing size as one byte.
--                                               An empty TOAST relation, which every table with a text column has, is
--                                               no measure either: it read as 0 and would have answered for the heap.
--                wh_measure_table_bloat_approx  the same, for the pgstattuple_approx measurement.
--
--              What reads a NULL ratio. wh_tables_needing_rewrite and the held-back count of
--              wh_table_rewrite_queue_status compare it with the threshold, so the table is neither offered nor counted.
--              A request stays in pending_table_rewrites, which only a completed rewrite clears, so it is deferred.
--              wh_tables_owed_fillfactor_rewrite already reads a missing ratio as 0, so that rewrite is still owed. The
--              outer GREATEST skips a NULL, so a table's TOAST ratio counts whether or not its heap is measured.
--
--              pg_stats shows a role only the columns it may read. A role without SELECT on a table therefore never
--              measures its heap, where it used to read the table as bloated for good.
--
--              Rolling deploys. No signature or return type changes, so an instance of either version reads either.
--
--              Number 1820: 1716, 1720 to 1790 and 1800 to 1819 are held by open changes.
--
-- Dependencies: 430 (wh_expected_row_bytes, wh_toast_bloat_ratio, wh_estimate_table_bloat, wh_measure_table_bloat_approx)
-- Objects: wh_expected_row_bytes, wh_estimate_table_bloat, wh_measure_table_bloat_approx
-- Reversal: reversible (the down file restores 430's definitions; nothing is written)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ToastAwareBloatEstimateSqlTests.cs:AMostlyNullWideColumn_DoesNotHideHeapBloatAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ToastAwareBloatEstimateSqlTests.cs:AnUntoastedTableWithoutNulls_ReadsAsTheHeapOnlyEstimateDidAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnmeasuredHeapBloatSqlTests.cs:AHealthyTable_WithARowCountAndNoColumnStatistics_IsNotOffered_AndIsMeasuredOnceAnalyzedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnmeasuredHeapBloatSqlTests.cs:ARoleThatMayReadTheTable_MeasuresIt_AndOneThatMayNot_DoesNotAsync</tests>
-- The bytes a live row of a table in this schema is expected to occupy: each column's pg_stats width weighed by how
-- often it is present, plus 28 bytes of tuple header and item pointer. NULL when no column has statistics (1820): the
-- table was never analyzed, or the calling role may read none of its columns, which pg_stats then hides.
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_expected_row_bytes(p_table TEXT)
RETURNS NUMERIC
LANGUAGE sql
STABLE
AS $$
  -- 1820 (#3363): no COALESCE, so a table with no column statistics has no expected row size.
  SELECT sum(s.avg_width::NUMERIC * (1 - s.null_frac::NUMERIC)) + 28
  FROM pg_stats s
  WHERE s.schemaname = replace('__SCHEMA__', '"', '') AND s.tablename = p_table;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_expected_row_bytes(TEXT) IS
'The bytes a live row is expected to occupy: the sum of pg_stats avg_width * (1 - null_frac) over the table''s columns, plus 28 bytes of tuple header and item pointer. NULL when the table has no column statistics (1820, #3363).';

-- <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ToastAwareBloatEstimateSqlTests.cs:AMostlyDeadToast_UnderALeanHeap_IsACandidateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ToastAwareBloatEstimateSqlTests.cs:AHealthyToastedTable_IsNotACandidate_AndItsEstimateReadsLeanAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloatMeasurementSqlTests.cs:Approx_IsTheSameScaleAsTheEstimate_OnATableWhoseStatisticsAreCurrentAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnmeasuredHeapBloatSqlTests.cs:AHealthyTable_WithARowCountAndNoColumnStatistics_IsNotOffered_AndIsMeasuredOnceAnalyzedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnmeasuredHeapBloatSqlTests.cs:AMostlyDeadToast_StillOffersTheTable_WhenOnlyItsHeapIsUnmeasuredAsync</tests>
-- A table's catalog bloat estimate, in this schema: the worse of its heap ratio and its TOAST relation's ratio,
-- rounded to two places. NULL when the table is not there, or has neither a measurable heap (rows, and
-- column statistics to size them by, 1820) nor a measurable TOAST relation.
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_estimate_table_bloat(p_table TEXT)
RETURNS NUMERIC
LANGUAGE sql
STABLE
AS $$
  SELECT round(GREATEST(
           (pg_relation_size(c.oid)::NUMERIC / NULLIF(GREATEST(c.reltuples, 0)::NUMERIC, 0))
             -- 1820 (#3363): at least 28, or NULL for a heap that cannot be measured. Never GREATEST(.., 1), which reads
             -- a NULL as one byte; the outer GREATEST skips the NULL, so the TOAST ratio still counts.
             / __SCHEMA__.wh_expected_row_bytes(c.relname::TEXT),
           -- 1820: an empty TOAST relation is no measure, so it does not answer 0 for a heap that has none.
           __SCHEMA__.wh_toast_bloat_ratio(NULLIF(pg_relation_size(t.oid), 0)::NUMERIC, t.reltuples::NUMERIC)), 2)
  FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace
  LEFT JOIN pg_class t ON t.oid = c.reltoastrelid
  WHERE n.nspname = replace('__SCHEMA__', '"', '') AND c.relname = p_table AND c.relkind = 'r';
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_estimate_table_bloat(TEXT) IS
'A table''s catalog bloat estimate: the worse of its heap bytes over rows times the expected row bytes, and its TOAST relation''s bytes over live chunks times a quarter page. A heap without column statistics is not measured (1820, #3363). The one estimate the rewrite scan, its queues and the post-rewrite re-measure read.';

-- <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ToastAwareBloatEstimateSqlTests.cs:Approx_MeasuresTheToastRelationToo_SoItConfirmsTheEstimateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloatMeasurementSqlTests.cs:Approx_OnAGenuinelyBloatedTable_ConfirmsTheEstimateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloatMeasurementSqlTests.cs:Approx_OnAStaleEstimate_MeasuresTheTableLeanAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloatMeasurementSqlTests.cs:Approx_WithoutTheExtension_FailsRatherThanAnsweringAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnmeasuredHeapBloatSqlTests.cs:TheApproximateMeasurement_HasNoAnswerForAnUnmeasuredHeap_AndOneOnceAnalyzedAsync</tests>
-- A framework table's bloat ratio measured with pgstattuple_approx, on the scale of the catalog estimate: the worse of
-- the heap (bytes over live rows times the expected row bytes) and the TOAST relation (bytes over live chunks times a
-- quarter page), each counted by pgstattuple_approx rather than estimated.
--
-- The extension's functions are called in whichever schema it was created in, read from pg_extension, so the call
-- does not depend on the caller's search_path. A missing extension raises rather than answering NULL: the caller asks
-- only while the capability reads Ready, so its absence is a fault to report. NULL when the table does not exist in
-- this schema or holds nothing to measure, which a heap without column statistics is (1820).
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_measure_table_bloat_approx(p_table TEXT)
RETURNS NUMERIC
LANGUAGE plpgsql
AS $$
DECLARE
  v_extension_schema TEXT;
  v_table REGCLASS;
  v_toast REGCLASS;
  v_heap NUMERIC;
  v_toast_bytes NUMERIC;
  v_toast_chunks NUMERIC;
  v_toast_ratio NUMERIC;
BEGIN
  SELECT n.nspname INTO v_extension_schema
  FROM pg_catalog.pg_extension e
  JOIN pg_catalog.pg_namespace n ON n.oid = e.extnamespace
  WHERE e.extname = 'pgstattuple';

  IF v_extension_schema IS NULL THEN
    RAISE EXCEPTION 'pgstattuple is not installed in this database, so % cannot be measured', p_table
      USING ERRCODE = 'undefined_function';
  END IF;

  v_table := to_regclass('__SCHEMA__.' || quote_ident(p_table));
  IF v_table IS NULL THEN
    RETURN NULL;
  END IF;

  -- 1820 (#3363): the expected row size is at least 28, or NULL without column statistics, and the heap ratio with it.
  EXECUTE format(
    'SELECT (a.table_len::NUMERIC / NULLIF(a.approx_tuple_count::NUMERIC, 0)) / $2
     FROM %I.pgstattuple_approx($1) a', v_extension_schema)
    INTO v_heap
    USING v_table, __SCHEMA__.wh_expected_row_bytes(p_table);

  SELECT NULLIF(c.reltoastrelid, 0)::REGCLASS INTO v_toast FROM pg_catalog.pg_class c WHERE c.oid = v_table;
  IF v_toast IS NOT NULL THEN
    EXECUTE format('SELECT a.table_len::NUMERIC, a.approx_tuple_count::NUMERIC FROM %I.pgstattuple_approx($1) a', v_extension_schema)
      INTO v_toast_bytes, v_toast_chunks
      USING v_toast;
    -- 1820: an empty TOAST relation is no measure, so it does not answer 0 for a heap that has none.
    v_toast_ratio := __SCHEMA__.wh_toast_bloat_ratio(NULLIF(v_toast_bytes, 0), v_toast_chunks);
  END IF;

  RETURN round(GREATEST(v_heap, v_toast_ratio), 2);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_measure_table_bloat_approx(TEXT) IS
'A framework table''s bloat ratio measured with pgstattuple_approx: the worse of heap bytes over live rows times the expected row bytes and TOAST bytes over live chunks times a quarter page, the catalog estimate''s scale with the rows and chunks counted rather than estimated. The heap is not measured without column statistics (1820, #3363). Raises when pgstattuple is not installed.';
