-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 770_ASharedVectorFieldStoresEachExactVectorOnce.sql
-- Date: 2026-11-28
-- Description: A read-model vector field declared [VectorField(Shared = true)] stores each exact vector once (#2629,
--              V6 of the vector storage plan, #2333).
--
--              The shape, per shared field of a perspective table t with the field's column c:
--                the vector table   <t>__<c>_vectors (vector_hash bytea PRIMARY KEY, vector vector(N) NOT NULL),
--                                   keyed by the SHA-256 of the vector's big-endian binary32 bits (pgvector's binary
--                                   send form without its four header bytes), so the key is the exact bits: -0 and 0
--                                   are different vectors, and two rows with the same bits share one vector row.
--                                   A declared vector index ([Indexed]) is built on it, not on t.
--                the reference      c_hash bytea on t, with a foreign key to the vector table (ON DELETE RESTRICT,
--                                   NOT VALID: the column is added empty, so there is nothing to validate, and every
--                                   row written from then on is checked). The column c stays, and is always empty
--                                   once a write has been made: a SQL null costs one bit.
--                the trigger        BEFORE INSERT OR UPDATE on t, one function per table: a write that puts a vector
--                                   in c takes a key-share lock on it in the vector table, or, when it is not there,
--                                   inserts it (ON CONFLICT DO NOTHING, retried should another session's insert or the
--                                   sweep's delete win), then writes its hash to c_hash and clears c. The lock is
--                                   what stops the reclaim sweep (771) deleting the vector between the insert and the commit of the row that references it. Every writer of either
--                                   driver writes c, so none can bypass the sharing: the set-based writer, the
--                                   per-stream upserts, the change tracker, COPY into a rebuild's shadow table.
--                                   A write that leaves c out (a version bump, a fill) keeps the reference. A write
--                                   that writes c as null and c_hash as null clears it. Every writer names both
--                                   columns, because the runner's physical values carry c_hash as a null beside the
--                                   vector: in an upsert that meets its row, EXCLUDED holds what the insert trigger
--                                   computed, so the conflict path copies the new hash from EXCLUDED.c_hash.
--                the read view      <t>__read (the name the generator gives, recorded here): every column of t in
--                                   order, with c read as the row's own value or else the vector c_hash names (a scalar
--                                   subquery: a query that does not read c never runs it, and a conversion part done
--                                   reads either place). One FROM item, so the view is automatically updatable for a
--                                   delete; an insert or an update through it is forwarded to t by an INSTEAD OF
--                                   trigger, where t's own trigger shares the vector. The EF Core model maps the row to
--                                   the view (EF Core 10 cannot read a JSON complex property of a row mapped to a table
--                                   and a view at once), and records t as the table the framework's own SQL addresses,
--                                   so a lens query, the hydrators and the vector search read the vector unchanged. The
--                                   view is redefined only when its definition or the table under it changes (a
--                                   whizbang:<md5> comment over both), so a column added to t later is read through it,
--                                   and a table swapped in under t's name is the one it reads.
--                the record         one wh_shared_vector_fields row per shared field, read by the trigger and the view
--                                   definers, the table swapper (a rebuild's shadow table gets the foreign keys and the
--                                   trigger; the view follows the swapped table) and the reclaim sweep.
--
--              Everything vector-typed is created by wh_share_vector_field at schema time, through dynamic SQL, because
--              this migration runs on databases without pgvector. The pgvector schema is read from pg_extension, so the
--              trigger names vector_send qualified.
--
--              Hot paths: none. Claim, inbox, outbox and emit statements are unchanged. A table without a shared field
--              gets no trigger, no view and no column.
--
--              Number 770: reserved for the shared vector slices (770 to 789).
--
-- Reversal: reversible (the down file drops the functions and the record; a wired table keeps its columns, trigger and
--           view, which a build of this release recreates)
-- Dependencies: none
-- Objects: wh_shared_vector_fields, _wh_shared_vector_schema, _wh_vector_extension_schema, _wh_shared_vector_trigger_name,
--          wh_define_shared_vector_trigger, wh_define_shared_vector_view, wh_drop_shared_vector_view,
--          wh_attach_shared_vectors, wh_share_vector_field, wh_shared_vector_field_state_seq,
--          _wh_number_shared_vector_field_state, wh_shared_vector_field_states
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('_wh_shared_vector_schema');
SELECT __SCHEMA__.drop_all_overloads('_wh_vector_extension_schema');
SELECT __SCHEMA__.drop_all_overloads('_wh_shared_vector_trigger_name');
SELECT __SCHEMA__.drop_all_overloads('wh_define_shared_vector_trigger');
SELECT __SCHEMA__.drop_all_overloads('wh_define_shared_vector_view');
SELECT __SCHEMA__.drop_all_overloads('wh_drop_shared_vector_view');
SELECT __SCHEMA__.drop_all_overloads('wh_attach_shared_vectors');
SELECT __SCHEMA__.drop_all_overloads('wh_share_vector_field');
SELECT __SCHEMA__.drop_all_overloads('wh_shared_vector_field_states');

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_shared_vector_fields (
  table_name TEXT NOT NULL,
  column_name TEXT NOT NULL,
  vector_table TEXT NOT NULL,
  view_name TEXT NOT NULL,
  dimensions INTEGER NOT NULL,
  state TEXT NOT NULL DEFAULT 'shared' CHECK (state IN ('shared', 'converting_in', 'converting_out', 'converted_out')),
  registered_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  state_sequence BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (table_name, column_name)
);

-- Every state a field enters is numbered, from one sequence, so an instance can say which states it has read (the
-- largest number it read rides its heartbeat), and a field turned off has its objects dropped only once every live
-- instance has read that it settled (772).
CREATE SEQUENCE IF NOT EXISTS __SCHEMA__.wh_shared_vector_field_state_seq;

-- Numbers the state a field enters.
-- <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:EveryStateAFieldEnters_IsNumberedInOrder_AndEveryInstanceReadsThemAllAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_number_shared_vector_field_state()
RETURNS trigger AS $$
BEGIN
  IF TG_OP = 'INSERT' OR NEW.state IS DISTINCT FROM OLD.state THEN
    NEW.state_sequence := nextval('__SCHEMA__.wh_shared_vector_field_state_seq');
  END IF;
  RETURN NEW;
END;
$$ LANGUAGE plpgsql;

CREATE OR REPLACE TRIGGER wh_number_state BEFORE INSERT OR UPDATE ON __SCHEMA__.wh_shared_vector_fields
  FOR EACH ROW EXECUTE FUNCTION __SCHEMA__._wh_number_shared_vector_field_state();

-- What every instance reads of the fields' states, on each heartbeat and at start: the framework chooses each field's
-- read path from it (an index-driven search only over a settled field; the read view while a field converts out).
-- <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionSqlTests.cs:EveryStateAFieldEnters_IsNumberedInOrder_AndEveryInstanceReadsThemAllAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_shared_vector_field_states()
RETURNS JSONB AS $$
  SELECT COALESCE(jsonb_agg(jsonb_build_array(f.table_name, f.column_name, f.state, f.view_name, f.state_sequence)
                            ORDER BY f.table_name, f.column_name), '[]'::jsonb)
  FROM __SCHEMA__.wh_shared_vector_fields f;
$$ LANGUAGE sql STABLE;

COMMENT ON TABLE __SCHEMA__.wh_shared_vector_fields IS
  'Issue #2629: one row per [VectorField(Shared = true)] field: the perspective table, the field''s column, its vector '
  'table (keyed by the SHA-256 of the vector''s bits), the read view, the dimensions and the field''s stored-form state.';

-- The schema this migration was applied to, unquoted (README rule 14).
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:TwoRowsWithTheSameVector_StoreOneVectorRow_AndEachReadsItBackBitExactAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_shared_vector_schema()
RETURNS TEXT AS $$
  SELECT replace('__SCHEMA__', '"', '');
$$ LANGUAGE sql IMMUTABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_shared_vector_schema() IS
  'Issue #2629: the schema the shared vector functions act in, unquoted.';

-- The schema pgvector is installed in, so generated SQL names its functions qualified; raises when it is not installed.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:TwoRowsWithTheSameVector_StoreOneVectorRow_AndEachReadsItBackBitExactAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_vector_extension_schema()
RETURNS TEXT AS $$
DECLARE
  v_schema TEXT;
BEGIN
  SELECT n.nspname INTO v_schema FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector';
  IF v_schema IS NULL THEN
    RAISE EXCEPTION 'Whizbang: a shared vector field needs the pgvector extension (vector), which is not installed.';
  END IF;
  RETURN v_schema;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_vector_extension_schema() IS
  'Issue #2629: the schema pgvector is installed in; raises when it is not installed.';

-- The name of a table's sharing trigger function: one per table, unique by the table's name.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:Wiring_IsIdempotent_AndAColumnAddedLater_IsReadThroughTheViewAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_shared_vector_trigger_name(p_table TEXT)
RETURNS TEXT AS $$
  SELECT 'wh_share_vectors_' || md5(p_table);
$$ LANGUAGE sql IMMUTABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_shared_vector_trigger_name(TEXT) IS
  'Issue #2629: the name of the trigger function that moves a table''s shared vectors into their vector tables.';

-- (Re)defines the trigger function that moves the vectors of p_table's shared fields into their vector tables, and
-- attaches it to p_on (p_table itself, or a rebuild's shadow table of the same columns). A field turned off keeps the
-- trigger until its objects are dropped: a write leaves the vector inline and clears the reference. With no field left to share, the trigger and its function are dropped from p_table.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:TwoRowsWithTheSameVector_StoreOneVectorRow_AndEachReadsItBackBitExactAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:AnUpsertThatReplacesTheVector_ReferencesTheNewOne_AndOneThatClearsIt_ClearsTheReferenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:AnUpdateThatLeavesTheVectorOut_KeepsTheReference_AndOneThatSetsIt_MovesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_define_shared_vector_trigger(p_table TEXT, p_on TEXT DEFAULT NULL)
RETURNS VOID AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_function TEXT := __SCHEMA__._wh_shared_vector_trigger_name(p_table);
  v_on TEXT := COALESCE(p_on, p_table);
  v_body TEXT := '';
  v_field RECORD;
BEGIN
  FOR v_field IN
    SELECT f.column_name, f.vector_table, f.state FROM __SCHEMA__.wh_shared_vector_fields f
    WHERE f.table_name = p_table ORDER BY f.column_name
  LOOP
    IF v_field.state IN ('converting_out', 'converted_out') THEN
      -- Turned off: a write keeps its vector inline and drops the reference, so no new one is made while the rows are
      -- moved back, and the read view reads the row's own value first.
      v_body := v_body || format($body$
  IF NEW.%1$I IS NOT NULL THEN
    NEW.%2$I := NULL;
  END IF;$body$, v_field.column_name, v_field.column_name || '_hash');
      CONTINUE;
    END IF;
    v_body := v_body || format($body$
  IF NEW.%1$I IS NOT NULL THEN
    v_hash := sha256(substring(%3$I.vector_send(NEW.%1$I) FROM 5));
    -- The lock first: most writes repeat a vector already stored, which then costs one probe of the key. Only a new
    -- vector is inserted, and the row this transaction inserted needs no lock (no other session can see it).
    LOOP
      PERFORM 1 FROM %4$I.%2$I WHERE vector_hash = v_hash FOR KEY SHARE;
      EXIT WHEN FOUND;
      INSERT INTO %4$I.%2$I (vector_hash, vector) VALUES (v_hash, NEW.%1$I) ON CONFLICT DO NOTHING;
      EXIT WHEN FOUND;
    END LOOP;
    NEW.%5$I := v_hash;
    NEW.%1$I := NULL;
  END IF;$body$,
      v_field.column_name, v_field.vector_table, __SCHEMA__._wh_vector_extension_schema(), v_schema,
      v_field.column_name || '_hash');
  END LOOP;

  IF v_body = '' THEN
    EXECUTE format('DROP TRIGGER IF EXISTS wh_share_vectors ON %I.%I', v_schema, v_on);
    IF p_on IS NULL THEN
      -- CASCADE: a rebuild's kept previous table carries the same trigger, which goes with the function.
      EXECUTE format('DROP FUNCTION IF EXISTS %I.%I() CASCADE', v_schema, v_function);
    END IF;
    RETURN;
  END IF;

  EXECUTE format($fn$CREATE OR REPLACE FUNCTION %I.%I() RETURNS trigger LANGUAGE plpgsql AS $wb$
DECLARE
  v_hash BYTEA;
BEGIN%s
  RETURN NEW;
END $wb$ $fn$, v_schema, v_function, v_body);
  EXECUTE format('CREATE OR REPLACE TRIGGER wh_share_vectors BEFORE INSERT OR UPDATE ON %I.%I FOR EACH ROW EXECUTE FUNCTION %I.%I()',
    v_schema, v_on, v_schema, v_function);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_define_shared_vector_trigger(TEXT, TEXT) IS
  'Issue #2629: (re)defines the trigger that moves a table''s shared vectors into their vector tables under a key-share lock.';

-- (Re)defines p_table's read view: every column of the table in order, each shared field's column read as the row's own
-- value or, when it holds none, the vector its reference names (a scalar subquery, so the view has one FROM item and
-- stays automatically updatable for a delete; an insert or update through it is forwarded to the table by an INSTEAD OF
-- trigger). Redefined only when the definition or the table under it changed.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:Wiring_IsIdempotent_AndAColumnAddedLater_IsReadThroughTheViewAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:TwoRowsWithTheSameVector_StoreOneVectorRow_AndEachReadsItBackBitExactAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:WritesThroughTheView_ReachTheTable_AndShareTheirVectorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_define_shared_vector_view(p_table TEXT)
RETURNS VOID AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_view TEXT;
  v_columns TEXT;
  v_names TEXT;
  v_values TEXT;
  v_sql TEXT;
  v_tag TEXT;
BEGIN
  SELECT min(f.view_name) INTO v_view FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.table_name = p_table;
  IF v_view IS NULL THEN
    RETURN;
  END IF;

  SELECT string_agg(
           CASE WHEN f.column_name IS NULL THEN format('t.%I', a.attname)
                ELSE format('COALESCE(t.%I, (SELECT v.vector FROM %I.%I v WHERE v.vector_hash = t.%I)) AS %I',
                       a.attname, v_schema, f.vector_table, a.attname || '_hash', a.attname) END,
           ', ' ORDER BY a.attnum),
         string_agg(format('%I', a.attname), ', ' ORDER BY a.attnum),
         string_agg(format('NEW.%I', a.attname), ', ' ORDER BY a.attnum)
    INTO v_columns, v_names, v_values
  FROM pg_attribute a
  LEFT JOIN __SCHEMA__.wh_shared_vector_fields f ON f.table_name = p_table AND f.column_name = a.attname
  WHERE a.attrelid = format('%I.%I', v_schema, p_table)::regclass AND a.attnum > 0 AND NOT a.attisdropped;

  v_sql := format('SELECT %s FROM %I.%I t', v_columns, v_schema, p_table);
  -- The table's oid is part of the tag: a table swapped in under the same name (a column-copy migration renames the old
  -- one away, and the view would follow it) gets the view defined over it.
  v_tag := 'whizbang:' || md5(v_sql || ':' || format('%I.%I', v_schema, p_table)::regclass::oid::text);
  IF to_regclass(format('%I.%I', v_schema, v_view)) IS NOT NULL
     AND obj_description(format('%I.%I', v_schema, v_view)::regclass, 'pg_class') = v_tag THEN
    RETURN;
  END IF;
  EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_view);
  EXECUTE format('CREATE VIEW %I.%I AS %s', v_schema, v_view, v_sql);
  EXECUTE format('COMMENT ON VIEW %I.%I IS %L', v_schema, v_view, v_tag);
  -- An insert or update through the view (Entity Framework's change tracker, which maps the row to it) is written to the
  -- table, whose own trigger shares the vector; a delete needs nothing, the view being automatically updatable for it.
  EXECUTE format($fn$CREATE OR REPLACE FUNCTION %I.%I() RETURNS trigger LANGUAGE plpgsql AS $wb$
BEGIN
  IF TG_OP = 'INSERT' THEN
    INSERT INTO %I.%I (%s) VALUES (%s);
  ELSE
    UPDATE %I.%I SET (%s) = ROW(%s) WHERE id = OLD.id;
  END IF;
  RETURN NEW;
END $wb$ $fn$, v_schema, __SCHEMA__._wh_shared_vector_trigger_name(p_table) || '_v',
    v_schema, p_table, v_names, v_values, v_schema, p_table, v_names, v_values);
  EXECUTE format('CREATE TRIGGER wh_write_through INSTEAD OF INSERT OR UPDATE ON %I.%I FOR EACH ROW EXECUTE FUNCTION %I.%I()',
    v_schema, v_view, v_schema, __SCHEMA__._wh_shared_vector_trigger_name(p_table) || '_v');
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_define_shared_vector_view(TEXT) IS
  'Issue #2629: (re)defines a table''s read view, which reads each shared field''s vector where it is, and writes through.';

-- Drops p_table's read view, before a rebuild's swap drops or renames the table it reads; the swap defines it again.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors-and-rebuilds</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorTableSwapTests.cs:Swap_KeepsEveryReferenceValid_AndTheViewReadsTheRebuiltTableAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_drop_shared_vector_view(p_table TEXT)
RETURNS VOID AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_view TEXT;
BEGIN
  SELECT min(f.view_name) INTO v_view FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.table_name = p_table;
  IF v_view IS NOT NULL THEN
    EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_view);
    EXECUTE format('DROP FUNCTION IF EXISTS %I.%I()', v_schema, __SCHEMA__._wh_shared_vector_trigger_name(p_table) || '_v');
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_drop_shared_vector_view(TEXT) IS
  'Issue #2629: drops a table''s read view before a rebuild swaps the table; the swap defines it again.';

-- Gives a rebuild's shadow table (created LIKE the live table, which copies neither) the live table's foreign keys to
-- its vector tables and its sharing trigger, so a replay into the shadow shares its vectors as the live table does.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors-and-rebuilds</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorTableSwapTests.cs:Swap_KeepsEveryReferenceValid_AndTheViewReadsTheRebuiltTableAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_attach_shared_vectors(p_live TEXT, p_shadow TEXT)
RETURNS VOID AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_field RECORD;
BEGIN
  FOR v_field IN
    SELECT f.column_name, f.vector_table FROM __SCHEMA__.wh_shared_vector_fields f
    WHERE f.table_name = p_live ORDER BY f.column_name
  LOOP
    EXECUTE format('ALTER TABLE %I.%I ADD CONSTRAINT %I FOREIGN KEY (%I) REFERENCES %I.%I (vector_hash) ON DELETE RESTRICT NOT VALID',
      v_schema, p_shadow, 'fk_' || md5(p_shadow || '.' || v_field.column_name), v_field.column_name || '_hash',
      v_schema, v_field.vector_table);
  END LOOP;
  IF FOUND THEN
    PERFORM __SCHEMA__.wh_define_shared_vector_trigger(p_live, p_shadow);
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_attach_shared_vectors(TEXT, TEXT) IS
  'Issue #2629: gives a rebuild''s shadow table the live table''s shared vector foreign keys and sharing trigger.';

-- Wires one shared field: the vector table and its declared index, the hash column and its foreign key, the record,
-- the trigger and the view. Idempotent: the schema pass calls it on every start that applies the table's DDL.
-- p_index_name and p_index_using (USING <method> (vector <opclass>) [WITH (...)]) are the declared vector index, or null.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:TwoRowsWithTheSameVector_StoreOneVectorRow_AndEachReadsItBackBitExactAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:Wiring_IsIdempotent_AndAColumnAddedLater_IsReadThroughTheViewAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:AHashColumnOfAnotherType_IsRefused_NamingTheColumnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:ADeclaredIndex_IsBuiltOnTheVectorTable_NotOnTheRowsAsync</tests>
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
