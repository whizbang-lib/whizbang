-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1820_AHeapWithoutColumnStatisticsIsNotMeasured.sql (#3363): restores 430's three definitions, which
-- expect 28 bytes per row of a table with no column statistics. Nothing was written.
-- Objects: wh_expected_row_bytes, wh_estimate_table_bloat, wh_measure_table_bloat_approx
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ToastAwareBloatEstimateSqlTests.cs:AMostlyNullWideColumn_DoesNotHideHeapBloatAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ToastAwareBloatEstimateSqlTests.cs:AnUntoastedTableWithoutNulls_ReadsAsTheHeapOnlyEstimateDidAsync</tests>
-- The bytes a live row of a table in this schema is expected to occupy: each column's pg_stats width weighed by how
-- often it is present, plus 28 bytes of tuple header and item pointer. NULL-free columns read exactly as before.
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_expected_row_bytes(p_table TEXT)
RETURNS NUMERIC
LANGUAGE sql
STABLE
AS $$
  SELECT COALESCE(sum(s.avg_width::NUMERIC * (1 - s.null_frac::NUMERIC)), 0) + 28
  FROM pg_stats s
  WHERE s.schemaname = replace('__SCHEMA__', '"', '') AND s.tablename = p_table;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_expected_row_bytes(TEXT) IS
'The bytes a live row is expected to occupy: the sum of pg_stats avg_width * (1 - null_frac) over the table''s columns, plus 28 bytes of tuple header and item pointer.';

-- <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ToastAwareBloatEstimateSqlTests.cs:AMostlyDeadToast_UnderALeanHeap_IsACandidateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ToastAwareBloatEstimateSqlTests.cs:AHealthyToastedTable_IsNotACandidate_AndItsEstimateReadsLeanAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloatMeasurementSqlTests.cs:Approx_IsTheSameScaleAsTheEstimate_OnATableWhoseStatisticsAreCurrentAsync</tests>
-- A table's catalog bloat estimate, in this schema: the worse of its heap ratio and its TOAST relation's ratio,
-- rounded to two places. NULL when the table is not there, or has neither rows nor a measurable TOAST relation.
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_estimate_table_bloat(p_table TEXT)
RETURNS NUMERIC
LANGUAGE sql
STABLE
AS $$
  SELECT round(GREATEST(
           (pg_relation_size(c.oid)::NUMERIC / NULLIF(GREATEST(c.reltuples, 0)::NUMERIC, 0))
             / GREATEST(__SCHEMA__.wh_expected_row_bytes(c.relname::TEXT), 1),
           __SCHEMA__.wh_toast_bloat_ratio(pg_relation_size(t.oid)::NUMERIC, t.reltuples::NUMERIC)), 2)
  FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace
  LEFT JOIN pg_class t ON t.oid = c.reltoastrelid
  WHERE n.nspname = replace('__SCHEMA__', '"', '') AND c.relname = p_table AND c.relkind = 'r';
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_estimate_table_bloat(TEXT) IS
'A table''s catalog bloat estimate: the worse of its heap bytes over rows times the expected row bytes, and its TOAST relation''s bytes over live chunks times a quarter page. The one estimate the rewrite scan, its queues and the post-rewrite re-measure read.';

-- <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ToastAwareBloatEstimateSqlTests.cs:Approx_MeasuresTheToastRelationToo_SoItConfirmsTheEstimateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloatMeasurementSqlTests.cs:Approx_OnAGenuinelyBloatedTable_ConfirmsTheEstimateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloatMeasurementSqlTests.cs:Approx_OnAStaleEstimate_MeasuresTheTableLeanAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloatMeasurementSqlTests.cs:Approx_WithoutTheExtension_FailsRatherThanAnsweringAsync</tests>
-- A framework table's bloat ratio measured with pgstattuple_approx, on the scale of the catalog estimate: the worse of
-- the heap (bytes over live rows times the expected row bytes) and the TOAST relation (bytes over live chunks times a
-- quarter page), each counted by pgstattuple_approx rather than estimated.
--
-- The extension's functions are called in whichever schema it was created in, read from pg_extension, so the call
-- does not depend on the caller's search_path. A missing extension raises rather than answering NULL: the caller asks
-- only while the capability reads Ready, so its absence is a fault to report. NULL when the table does not exist in
-- this schema or holds nothing to measure.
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

  EXECUTE format(
    'SELECT (a.table_len::NUMERIC / NULLIF(a.approx_tuple_count::NUMERIC, 0)) / GREATEST($2, 1)
     FROM %I.pgstattuple_approx($1) a', v_extension_schema)
    INTO v_heap
    USING v_table, __SCHEMA__.wh_expected_row_bytes(p_table);

  SELECT NULLIF(c.reltoastrelid, 0)::REGCLASS INTO v_toast FROM pg_catalog.pg_class c WHERE c.oid = v_table;
  IF v_toast IS NOT NULL THEN
    EXECUTE format('SELECT a.table_len::NUMERIC, a.approx_tuple_count::NUMERIC FROM %I.pgstattuple_approx($1) a', v_extension_schema)
      INTO v_toast_bytes, v_toast_chunks
      USING v_toast;
    v_toast_ratio := __SCHEMA__.wh_toast_bloat_ratio(v_toast_bytes, v_toast_chunks);
  END IF;

  RETURN round(GREATEST(v_heap, v_toast_ratio), 2);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_measure_table_bloat_approx(TEXT) IS
'A framework table''s bloat ratio measured with pgstattuple_approx: the worse of heap bytes over live rows times the expected row bytes and TOAST bytes over live chunks times a quarter page, the catalog estimate''s scale with the rows and chunks counted rather than estimated. Raises when pgstattuple is not installed.';
