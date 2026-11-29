-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration: 772_TurningSharedOnOrOffConvertsTheRows.down.sql
-- Drops the conversion functions and their cursor and restores wh_share_vector_field to 770's definition. A conversion
-- left part done keeps reading in both places through its view; the journal keeps its rows.
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_drop_settled_shared_vector_fields');
SELECT __SCHEMA__.drop_all_overloads('wh_record_shared_vector_conversions');
SELECT __SCHEMA__.drop_all_overloads('wh_convert_shared_vectors');
SELECT __SCHEMA__.drop_all_overloads('wh_unshare_undeclared_vector_fields');
SELECT __SCHEMA__.drop_all_overloads('wh_unshare_vector_field');
SELECT __SCHEMA__.drop_all_overloads('_wh_shared_vector_journal_name');
-- RECLAIM: not required: wh_shared_vector_fields holds one small row per shared vector field.
ALTER TABLE IF EXISTS __SCHEMA__.wh_shared_vector_fields DROP COLUMN IF EXISTS convert_after;
SELECT __SCHEMA__.drop_all_overloads('wh_share_vector_field');

-- 770's definition, which wires a field without starting a conversion.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:TwoRowsWithTheSameVector_StoreOneVectorRow_AndEachReadsItBackBitExactAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_share_vector_field(
  p_table TEXT,
  p_column TEXT,
  p_vector_table TEXT,
  p_dimensions INTEGER,
  p_view TEXT,
  p_index_name TEXT,
  p_index_using TEXT
)
RETURNS VOID AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_extension TEXT := __SCHEMA__._wh_vector_extension_schema();
  v_hash TEXT := p_column || '_hash';
  v_type TEXT;
BEGIN
  EXECUTE format('CREATE TABLE IF NOT EXISTS %I.%I (vector_hash BYTEA PRIMARY KEY, vector %I.vector(%s) NOT NULL)',
    v_schema, p_vector_table, v_extension, p_dimensions);
  IF p_index_name IS NOT NULL THEN
    EXECUTE format('CREATE INDEX IF NOT EXISTS %I ON %I.%I %s', p_index_name, v_schema, p_vector_table, p_index_using);
  END IF;

  SELECT format_type(a.atttypid, a.atttypmod) INTO v_type FROM pg_attribute a
  WHERE a.attrelid = format('%I.%I', v_schema, p_table)::regclass AND a.attname = v_hash AND NOT a.attisdropped;
  IF v_type IS NOT NULL AND v_type <> 'bytea' THEN
    RAISE EXCEPTION 'Whizbang: %.% holds the reference of the shared vector field %, and must be bytea; it is %.',
      p_table, v_hash, p_column, v_type;
  END IF;
  EXECUTE format('ALTER TABLE %I.%I ADD COLUMN IF NOT EXISTS %I BYTEA', v_schema, p_table, v_hash);
  IF NOT EXISTS (
    SELECT 1 FROM pg_constraint c
    WHERE c.conrelid = format('%I.%I', v_schema, p_table)::regclass AND c.contype = 'f'
      AND c.confrelid = format('%I.%I', v_schema, p_vector_table)::regclass) THEN
    EXECUTE format('ALTER TABLE %I.%I ADD CONSTRAINT %I FOREIGN KEY (%I) REFERENCES %I.%I (vector_hash) ON DELETE RESTRICT NOT VALID',
      v_schema, p_table, 'fk_' || md5(p_table || '.' || p_column), v_hash, v_schema, p_vector_table);
  END IF;

  INSERT INTO __SCHEMA__.wh_shared_vector_fields (table_name, column_name, vector_table, view_name, dimensions)
  VALUES (p_table, p_column, p_vector_table, p_view, p_dimensions)
  ON CONFLICT (table_name, column_name) DO UPDATE
    SET vector_table = EXCLUDED.vector_table, view_name = EXCLUDED.view_name, dimensions = EXCLUDED.dimensions;

  PERFORM __SCHEMA__.wh_define_shared_vector_trigger(p_table);
  PERFORM __SCHEMA__.wh_define_shared_vector_view(p_table);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_share_vector_field(TEXT, TEXT, TEXT, INTEGER, TEXT, TEXT, TEXT) IS
  'Issue #2629: wires a [VectorField(Shared = true)] field: vector table, index, hash column, foreign key, trigger, view.';
