-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 772_TurningSharedOnOrOffConvertsTheRows.sql
-- Date: 2026-11-28
-- Description: Turning [VectorField(Shared = true)] on or off for a field whose table has rows is a journaled
--              stored-form conversion, readable in both places until it finishes (#2631, V8 of the vector storage plan,
--              #2333).
--
--              The states of a wh_shared_vector_fields row:
--                converting_in    the field was declared shared over rows that hold their vectors inline. The trigger
--                                 shares every write already; wh_convert_shared_vectors moves the rows written before,
--                                 in id order from a cursor (convert_after), each batch in a transaction of its own, by
--                                 rewriting the column onto itself, which the trigger moves. The read view (770) reads
--                                 a row's own column when it holds one, so every row reads its exact vector throughout;
--                                 once the walk finds no inline row the state is shared.
--                shared           every row holds a reference.
--                converting_out   the field is no longer declared shared (the perspective registry the schema pass
--                                 wrote lists no reference column for it). The trigger stays, and stops sharing it: a
--                                 write keeps its vector inline and clears the reference. The maintenance walk writes
--                                 each referenced vector back into its row and clears the reference; the view reads
--                                 either place, and every instance of the build that no longer shares the field reads
--                                 the table through it while the state is open. Start is never held for it.
--                converted_out    every row holds its vector again. Once every live instance's heartbeat says it read
--                                 this state, wh_drop_settled_shared_vector_fields drops the view, the reference
--                                 column with its foreign key and (once no table references it) the vector table, and
--                                 the record with them: the table is the unshared field's again.
--              Every state a field enters is numbered (770's state_sequence), and every instance reads the states on
--              each heartbeat and reports the largest number it read.
--              Each conversion is a row in wh_stored_form_migrations named '<table>.<column>:shared-vectors' or
--              '<table>.<column>:inline-vectors', with the library and application versions that started it, so the
--              rollback gate stands an older build down across it. A conversion interrupted at any point resumes from
--              its cursor on the next call: the cursor and the converted count are written in the batch's transaction.
--
--              Hot paths: none. The walk is a maintenance and schema-pass call.
--
--              Number 772: the conversion slice of the shared vector range (770 to 789).
--
-- Reversal: reversible (the down file drops the conversion functions and the cursor column and restores 770's
--           wh_share_vector_field; a conversion left part done keeps reading in both places through its view)
-- Dependencies: 770 (wh_shared_vector_fields, wh_share_vector_field, the trigger and view definers), 176 and 385
--               (wh_stored_form_migrations)
-- Objects: wh_shared_vector_fields, _wh_shared_vector_journal_name, wh_share_vector_field, wh_unshare_vector_field,
--          wh_unshare_undeclared_vector_fields, wh_convert_shared_vectors, wh_record_shared_vector_conversions,
--          wh_drop_settled_shared_vector_fields
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_shared_vector_journal_name');
SELECT __SCHEMA__.drop_all_overloads('wh_share_vector_field');
SELECT __SCHEMA__.drop_all_overloads('wh_unshare_vector_field');
SELECT __SCHEMA__.drop_all_overloads('wh_unshare_undeclared_vector_fields');
SELECT __SCHEMA__.drop_all_overloads('wh_convert_shared_vectors');
SELECT __SCHEMA__.drop_all_overloads('wh_record_shared_vector_conversions');
SELECT __SCHEMA__.drop_all_overloads('wh_drop_settled_shared_vector_fields');

ALTER TABLE __SCHEMA__.wh_shared_vector_fields ADD COLUMN IF NOT EXISTS convert_after UUID NULL;

COMMENT ON COLUMN __SCHEMA__.wh_shared_vector_fields.convert_after IS
  'Issue #2631: the last row id a conversion between the inline and the shared form converted, or null.';

-- The journal name of a shared vector field's conversion in the direction its state names.
-- <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:TurningSharedOn_OverInlineRows_ReadsBothPlacesMidway_ResumesAfterOneBatch_AndSettlesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_shared_vector_journal_name(p_table TEXT, p_column TEXT, p_state TEXT)
RETURNS TEXT AS $$
  SELECT p_table || '.' || p_column || CASE WHEN p_state IN ('converting_out', 'converted_out') THEN ':inline-vectors' ELSE ':shared-vectors' END;
$$ LANGUAGE sql IMMUTABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_shared_vector_journal_name(TEXT, TEXT, TEXT) IS
  'Issue #2631: the stored-form journal name of a shared vector field''s conversion.';

-- Wires one shared field (770), and starts its conversion when its table holds vectors inline: a field newly declared
-- shared over rows, or one declared shared again while it was converting back out. Idempotent.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:TwoRowsWithTheSameVector_StoreOneVectorRow_AndEachReadsItBackBitExactAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:Wiring_IsIdempotent_AndAColumnAddedLater_IsReadThroughTheViewAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:AHashColumnOfAnotherType_IsRefused_NamingTheColumnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:ADeclaredIndex_IsBuiltOnTheVectorTable_NotOnTheRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:TurningSharedOn_OverInlineRows_ReadsBothPlacesMidway_ResumesAfterOneBatch_AndSettlesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:TurningSharedOnAgain_WhileConvertingOut_ConvertsBackInAsync</tests>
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
  v_state TEXT;
  v_inline BOOLEAN;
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

  SELECT f.state INTO v_state FROM __SCHEMA__.wh_shared_vector_fields f
  WHERE f.table_name = p_table AND f.column_name = p_column;
  IF v_state IS NULL OR v_state IN ('converting_out', 'converted_out') THEN
    EXECUTE format('SELECT EXISTS (SELECT 1 FROM %I.%I WHERE %I IS NOT NULL)', v_schema, p_table, p_column) INTO v_inline;
  END IF;

  INSERT INTO __SCHEMA__.wh_shared_vector_fields (table_name, column_name, vector_table, view_name, dimensions, state)
  VALUES (p_table, p_column, p_vector_table, p_view, p_dimensions, CASE WHEN v_inline THEN 'converting_in' ELSE 'shared' END)
  ON CONFLICT (table_name, column_name) DO UPDATE
    SET vector_table = EXCLUDED.vector_table, view_name = EXCLUDED.view_name, dimensions = EXCLUDED.dimensions,
        state = CASE WHEN __SCHEMA__.wh_shared_vector_fields.state IN ('converting_out', 'converted_out')
                     THEN EXCLUDED.state ELSE __SCHEMA__.wh_shared_vector_fields.state END,
        convert_after = CASE WHEN __SCHEMA__.wh_shared_vector_fields.state IN ('converting_out', 'converted_out')
                             THEN NULL ELSE __SCHEMA__.wh_shared_vector_fields.convert_after END;

  IF v_inline THEN
    INSERT INTO __SCHEMA__.wh_stored_form_migrations (name, table_name, kind, declared_at, first_applied_at, last_applied_at)
    VALUES (__SCHEMA__._wh_shared_vector_journal_name(p_table, p_column, 'converting_in'), p_table, __CATEGORY_PERSPECTIVE__, NOW(), NOW(), NOW())
    ON CONFLICT (name) DO UPDATE SET settled_at = NULL, last_applied_at = NOW();
  END IF;

  PERFORM __SCHEMA__.wh_define_shared_vector_trigger(p_table);
  PERFORM __SCHEMA__.wh_define_shared_vector_view(p_table);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_share_vector_field(TEXT, TEXT, TEXT, INTEGER, TEXT, TEXT, TEXT) IS
  'Issue #2629, #2631: wires a shared vector field, and starts converting the rows that hold their vectors inline.';

-- Starts converting a field that is no longer declared shared back to its inline form: the trigger stops sharing it,
-- the view reads either place, and the conversion is journaled. Does nothing for a field that is not recorded shared.
-- <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:TurningSharedOff_RestoresTheInlineColumnWithTheExactVectors_ThenDropsTheSharedObjectsOnceSeenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unshare_vector_field(p_table TEXT, p_column TEXT)
RETURNS VOID AS $$
BEGIN
  UPDATE __SCHEMA__.wh_shared_vector_fields f SET state = 'converting_out', convert_after = NULL
  WHERE f.table_name = p_table AND f.column_name = p_column AND f.state NOT IN ('converting_out', 'converted_out');
  IF NOT FOUND THEN
    RETURN;
  END IF;
  INSERT INTO __SCHEMA__.wh_stored_form_migrations (name, table_name, kind, declared_at, first_applied_at, last_applied_at)
  VALUES (__SCHEMA__._wh_shared_vector_journal_name(p_table, p_column, 'converting_out'), p_table, __CATEGORY_PERSPECTIVE__, NOW(), NOW(), NOW())
  ON CONFLICT (name) DO UPDATE SET settled_at = NULL, last_applied_at = NOW();
  PERFORM __SCHEMA__.wh_define_shared_vector_trigger(p_table);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_unshare_vector_field(TEXT, TEXT) IS
  'Issue #2631: starts converting a field no longer declared shared back to its inline form.';

-- Starts converting back every shared field whose table the perspective registry describes without the field's
-- reference column: the build that wrote the registry no longer declares it shared. Keeps the view of every table with a
-- field converting out over the table's current columns. Returns how many it started. Moves no row: the start that
-- calls it is never held by a conversion.
-- <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:AFieldTheRegistryNoLongerDescribesShared_IsConvertedOut_AndOneItDoes_IsLeftAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unshare_undeclared_vector_fields()
RETURNS INTEGER AS $$
DECLARE
  v_field RECORD;
  v_started INTEGER := 0;
BEGIN
  FOR v_field IN
    SELECT f.table_name, f.column_name FROM __SCHEMA__.wh_shared_vector_fields f
    WHERE f.state NOT IN ('converting_out', 'converted_out')
      AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_registry r WHERE r.table_name = f.table_name)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_registry r
        CROSS JOIN LATERAL jsonb_array_elements(COALESCE(r.schema_json -> 'columns', '[]'::jsonb)) c(col)
        WHERE r.table_name = f.table_name AND c.col ->> 'name' = f.column_name || '_hash')
    ORDER BY f.table_name, f.column_name
  LOOP
    PERFORM __SCHEMA__.wh_unshare_vector_field(v_field.table_name, v_field.column_name);
    v_started := v_started + 1;
  END LOOP;
  -- The build that turned the fields off reads their tables through the view until they settle, so the view is kept
  -- over the columns its schema pass gave the table (redefined only when they changed).
  FOR v_field IN
    SELECT DISTINCT f.table_name FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.state = 'converting_out' ORDER BY 1
  LOOP
    PERFORM __SCHEMA__.wh_define_shared_vector_view(v_field.table_name);
  END LOOP;
  RETURN v_started;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_unshare_undeclared_vector_fields() IS
  'Issue #2631: starts converting back every shared field the perspective registry no longer describes as shared.';

-- One batch of a field's conversion, in its state's direction: the next p_batch rows after the cursor, in id order.
-- In: each row's inline vector is rewritten onto itself, which the trigger moves. Out: each referenced vector is
-- written back into its row and the reference cleared. A walk that reaches the end with nothing left in the old place
-- settles the conversion; one that finds rows written there meanwhile starts again from the beginning.
-- <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:TurningSharedOn_OverInlineRows_ReadsBothPlacesMidway_ResumesAfterOneBatch_AndSettlesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:TurningSharedOff_RestoresTheInlineColumnWithTheExactVectors_ThenDropsTheSharedObjectsOnceSeenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:AFieldThatIsNotConverting_ConvertsNothing_AndIsFinishedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_convert_shared_vectors(p_table TEXT, p_column TEXT, p_batch INTEGER)
RETURNS TABLE(rows_converted BIGINT, finished BOOLEAN) AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_field RECORD;
  v_hash TEXT := p_column || '_hash';
  v_ids UUID[];
  v_converted BIGINT := 0;
  v_left BOOLEAN;
  v_name TEXT;
BEGIN
  SELECT f.state, f.vector_table, f.convert_after INTO v_field
  FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.table_name = p_table AND f.column_name = p_column
  FOR UPDATE;
  IF NOT FOUND OR v_field.state IN ('shared', 'converted_out') THEN
    RETURN QUERY SELECT 0::BIGINT, TRUE;
    RETURN;
  END IF;
  v_name := __SCHEMA__._wh_shared_vector_journal_name(p_table, p_column, v_field.state);

  EXECUTE format('SELECT array_agg(w.id ORDER BY w.id) FROM (SELECT t.id FROM %I.%I t WHERE ($1 IS NULL OR t.id > $1) '
    || 'AND t.%I IS NOT NULL ORDER BY t.id LIMIT $2) w',
    v_schema, p_table, CASE WHEN v_field.state = 'converting_in' THEN p_column ELSE v_hash END)
    INTO v_ids USING v_field.convert_after, p_batch;

  IF v_ids IS NOT NULL THEN
    IF v_field.state = 'converting_in' THEN
      EXECUTE format('UPDATE %I.%I t SET %I = t.%I WHERE t.id = ANY($1) AND t.%I IS NOT NULL',
        v_schema, p_table, p_column, p_column, p_column) USING v_ids;
    ELSE
      EXECUTE format('UPDATE %I.%I t SET %I = v.vector, %I = NULL FROM %I.%I v '
        || 'WHERE t.id = ANY($1) AND v.vector_hash = t.%I',
        v_schema, p_table, p_column, v_hash, v_schema, v_field.vector_table, v_hash) USING v_ids;
    END IF;
    GET DIAGNOSTICS v_converted = ROW_COUNT;
    UPDATE __SCHEMA__.wh_shared_vector_fields f SET convert_after = v_ids[cardinality(v_ids)]
    WHERE f.table_name = p_table AND f.column_name = p_column;
    UPDATE __SCHEMA__.wh_stored_form_migrations j
    SET rows_converted = j.rows_converted + v_converted, last_applied_at = NOW() WHERE j.name = v_name;
    IF cardinality(v_ids) = p_batch THEN
      RETURN QUERY SELECT v_converted, FALSE;
      RETURN;
    END IF;
  END IF;

  -- The walk reached the end: settle, unless a row was written in the old place behind the cursor meanwhile.
  EXECUTE format('SELECT EXISTS (SELECT 1 FROM %I.%I t WHERE t.%I IS NOT NULL)',
    v_schema, p_table, CASE WHEN v_field.state = 'converting_in' THEN p_column ELSE v_hash END) INTO v_left;
  IF v_left THEN
    UPDATE __SCHEMA__.wh_shared_vector_fields f SET convert_after = NULL
    WHERE f.table_name = p_table AND f.column_name = p_column;
    RETURN QUERY SELECT v_converted, FALSE;
    RETURN;
  END IF;

  UPDATE __SCHEMA__.wh_stored_form_migrations j SET settled_at = NOW() WHERE j.name = v_name;
  IF v_field.state = 'converting_in' THEN
    UPDATE __SCHEMA__.wh_shared_vector_fields f SET state = 'shared', convert_after = NULL
    WHERE f.table_name = p_table AND f.column_name = p_column;
  ELSE
    -- Every row holds its vector again. The view, the trigger and the vector table stay until every live instance has
    -- read that the field settled (wh_drop_settled_shared_vector_fields): an instance still reading through the view
    -- would otherwise fail.
    UPDATE __SCHEMA__.wh_shared_vector_fields f SET state = 'converted_out', convert_after = NULL
    WHERE f.table_name = p_table AND f.column_name = p_column;
  END IF;
  RETURN QUERY SELECT v_converted, TRUE;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_convert_shared_vectors(TEXT, TEXT, INTEGER) IS
  'Issue #2631: one batch of a shared vector field''s conversion between its inline and its shared form.';

-- Drops the objects of every field turned off whose rows all hold their vectors again (converted_out), once every live
-- instance's heartbeat says it has read that state (shared_vector_fields_observed at least the state's number): no
-- instance reads through the view any more, and none of them declares the field shared (such an instance never reports
-- a number past the state of a field it declares shared). The view goes, then the record, the reference column with its
-- foreign key and, once no table references it, the vector table; the trigger and the view are redefined for the
-- table's other shared fields, or dropped with the last. An instance whose heartbeat carries no number is a build from
-- before shared vectors, which never reads through a view. Returns how many fields it dropped.
-- <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:ATurnedOffField_IsDroppedOnlyOnceEveryLiveInstanceHasReadThatItSettledAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_drop_settled_shared_vector_fields()
RETURNS INTEGER AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_field RECORD;
  v_dropped INTEGER := 0;
BEGIN
  FOR v_field IN
    SELECT f.table_name, f.column_name, f.vector_table FROM __SCHEMA__.wh_shared_vector_fields f
    WHERE f.state = 'converted_out'
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_service_instances si
        WHERE si.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
          AND jsonb_typeof(si.metadata -> 'shared_vector_fields_observed') = 'number'
          AND (si.metadata ->> 'shared_vector_fields_observed')::NUMERIC < f.state_sequence)
    ORDER BY f.table_name, f.column_name
    FOR UPDATE OF f SKIP LOCKED
  LOOP
    PERFORM __SCHEMA__.wh_drop_shared_vector_view(v_field.table_name);
    DELETE FROM __SCHEMA__.wh_shared_vector_fields f
    WHERE f.table_name = v_field.table_name AND f.column_name = v_field.column_name;
    EXECUTE format('ALTER TABLE %I.%I DROP COLUMN IF EXISTS %I', v_schema, v_field.table_name, v_field.column_name || '_hash');
    IF to_regclass(format('%I.%I', v_schema, v_field.vector_table)) IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.contype = 'f'
                       AND c.confrelid = format('%I.%I', v_schema, v_field.vector_table)::regclass) THEN
      EXECUTE format('DROP TABLE %I.%I', v_schema, v_field.vector_table);
    END IF;
    PERFORM __SCHEMA__.wh_define_shared_vector_trigger(v_field.table_name);
    PERFORM __SCHEMA__.wh_define_shared_vector_view(v_field.table_name);
    v_dropped := v_dropped + 1;
  END LOOP;
  RETURN v_dropped;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_drop_settled_shared_vector_fields() IS
  'Issue #2631: drops the objects of each field turned off once every live instance has read that its rows settled.';

-- Records the library and application versions on every shared vector conversion that has not recorded who started
-- it, so the rollback gate stands an older build down across it (#2131). Returns how many it recorded.
-- <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:TheJournal_RecordsTheVersionsThatStartedTheConversion_AndARollbackAcrossItStandsDownAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_shared_vector_conversions(p_library_version TEXT, p_application_version TEXT)
RETURNS INTEGER AS $$
DECLARE
  v_recorded INTEGER;
BEGIN
  UPDATE __SCHEMA__.wh_stored_form_migrations j
  SET applied_library_version = p_library_version, applied_application_version = p_application_version
  WHERE (j.name LIKE '%:shared-vectors' OR j.name LIKE '%:inline-vectors') AND j.applied_library_version IS NULL
    AND p_library_version IS NOT NULL;
  GET DIAGNOSTICS v_recorded = ROW_COUNT;
  RETURN v_recorded;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_shared_vector_conversions(TEXT, TEXT) IS
  'Issue #2631: records who started each shared vector conversion that has not recorded it, for the rollback gate.';
