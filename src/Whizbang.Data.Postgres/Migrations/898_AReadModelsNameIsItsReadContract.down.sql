-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration: 898_AReadModelsNameIsItsReadContract.down.sql
-- Puts every read model back under its own name: each store is renamed back to its contract name once its views are
-- dropped, every row a framework table keys by the store's name moves back, a shared vector field's trigger and read
-- view are defined again under the table's name, and the record, the window and the new functions go. The previous last
-- word of wh_follow_perspective_table_renames (243) and of the shared vector view functions (770) is restored.
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

DO $down$
DECLARE
  v_schema TEXT := replace('__SCHEMA__', '"', '');
  v_contract RECORD;
  v_keyed RECORD;
  v_view TEXT;
BEGIN
  IF to_regclass('__SCHEMA__.wh_read_contracts') IS NULL THEN
    RETURN;
  END IF;
  FOR v_contract IN SELECT rc.contract_name, rc.store_name, rc.read_alias FROM __SCHEMA__.wh_read_contracts rc ORDER BY 1 LOOP
    IF to_regclass(format('%I.%I', v_schema, v_contract.store_name)) IS NULL THEN
      CONTINUE;
    END IF;
    IF v_contract.read_alias IS NOT NULL THEN
      EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_contract.read_alias);
    END IF;
    SELECT min(f.view_name) INTO v_view FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.table_name = v_contract.store_name;
    IF v_view IS NOT NULL THEN
      EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_view);
    END IF;
    IF (SELECT c.relkind FROM pg_class c WHERE c.oid = to_regclass(format('%I.%I', v_schema, v_contract.contract_name))) = 'v' THEN
      EXECUTE format('DROP VIEW %I.%I', v_schema, v_contract.contract_name);
    END IF;
    IF to_regclass(format('%I.%I', v_schema, v_contract.contract_name)) IS NOT NULL THEN
      CONTINUE;
    END IF;
    EXECUTE format('ALTER TABLE %I.%I RENAME TO %I', v_schema, v_contract.store_name, v_contract.contract_name);
    FOR v_keyed IN
      SELECT c.relname
      FROM pg_class c
      JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'table_name' AND NOT a.attisdropped
      WHERE c.relnamespace = (SELECT n.oid FROM pg_namespace n WHERE n.nspname = v_schema)
        AND c.relkind IN ('r', 'p') AND NOT c.relispartition
        AND c.relname LIKE 'wh\_%' AND c.relname NOT LIKE 'wh\_per\_%'
        AND a.atttypid IN ('text'::regtype, 'varchar'::regtype)
    LOOP
      EXECUTE format('UPDATE %I.%I SET table_name = $1 WHERE table_name = $2', v_schema, v_keyed.relname)
        USING v_contract.contract_name, v_contract.store_name;
    END LOOP;
    IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.table_name = v_contract.contract_name) THEN
      UPDATE __SCHEMA__.wh_shared_vector_fields f SET view_name = COALESCE(v_contract.read_alias, f.view_name)
      WHERE f.table_name = v_contract.contract_name;
      PERFORM __SCHEMA__.wh_define_shared_vector_trigger(v_contract.contract_name);
      EXECUTE format('DROP FUNCTION IF EXISTS %I.%I()', v_schema, __SCHEMA__._wh_shared_vector_trigger_name(v_contract.store_name));
      EXECUTE format('DROP FUNCTION IF EXISTS %I.%I()', v_schema, __SCHEMA__._wh_shared_vector_trigger_name(v_contract.store_name) || '_v');
      EXECUTE format('DROP FUNCTION IF EXISTS %I.%I()', v_schema, __SCHEMA__._wh_shared_vector_trigger_name(v_contract.store_name) || '_r');
    END IF;
  END LOOP;
END
$down$;

SELECT __SCHEMA__.drop_all_overloads('wh_close_read_contract_window');
SELECT __SCHEMA__.drop_all_overloads('wh_clear_read_models');
SELECT __SCHEMA__.drop_all_overloads('wh_open_read_contract');
SELECT __SCHEMA__.drop_all_overloads('wh_drop_read_contract');
SELECT __SCHEMA__.drop_all_overloads('wh_define_read_contract');
SELECT __SCHEMA__.drop_all_overloads('_wh_define_write_through_view');
SELECT __SCHEMA__.drop_all_overloads('_wh_refuse_swap_of_a_contract');
SELECT __SCHEMA__.drop_all_overloads('_wh_refuse_read_contract_write');
SELECT __SCHEMA__.drop_all_overloads('_wh_read_contract_window_closed');
SELECT __SCHEMA__.drop_all_overloads('wh_follow_perspective_table_renames');
SELECT __SCHEMA__.drop_all_overloads('wh_define_shared_vector_view');
SELECT __SCHEMA__.drop_all_overloads('wh_drop_shared_vector_view');
-- RECLAIM: not required: wh_read_contracts holds one small row per read model.
DROP TABLE IF EXISTS __SCHEMA__.wh_read_contracts;
-- RECLAIM: not required: wh_read_contract_window holds at most one row.
DROP TABLE IF EXISTS __SCHEMA__.wh_read_contract_window;

-- <docs>fundamentals/perspectives/table-naming#renaming-perspectives</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveTableRenameTests.cs:Initializer_WhenTheModelsTableNameChanges_RenamesTheExistingTableInPlaceAndKeepsItsRowsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveTableRenameTests.cs:Initializer_WhenBothTablesExist_LeavesBothAndWarnsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveTableRenameTests.cs:Initializer_WhenAReleasedBuildLeftTheTableUnderItsPerspectiveName_FollowsItWithNoRegistryRowAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveTableRenameTests.cs:Initializer_WhenTwoPerspectivesOfOneModelLeftTwoTables_RenamesTheRegisteredOneAndWarnsAboutTheOtherAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveTableRenameTests.cs:Initializer_WhenAFormerNameIsAnotherModelsTable_LeavesItToThatModelAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/PerspectiveTableRenameTests.cs:Initialize_WhenTheModelsTableNameChanged_RenamesTheTableInPlaceAndKeepsItsRowsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_follow_perspective_table_renames(
  p_perspectives JSONB,
  p_service_name VARCHAR DEFAULT NULL
)
RETURNS TABLE (
  o_action VARCHAR,
  o_clr_type_name VARCHAR,
  o_old_table_name VARCHAR,
  o_new_table_name VARCHAR
) AS $$
DECLARE
  v_entry RECORD;
  v_registered VARCHAR;
  v_targets TEXT[];
  v_sources TEXT[];
  v_old_table TEXT;
  v_old_oid OID;
  v_index RECORD;
  v_new_index TEXT;
  v_old_short TEXT;
  v_new_short TEXT;
BEGIN
  -- Every table the payload maps a model to. A former name that is one of them is that model's table now.
  v_targets := ARRAY(SELECT DISTINCT e->>'TableName' FROM jsonb_array_elements(p_perspectives) AS e);

  FOR v_entry IN
    SELECT
      a.e->>'ClrTypeName' AS clr_type_name,
      a.e->>'TableName' AS table_name,
      COALESCE(a.e->>'ServiceName', p_service_name) AS service_name,
      array_agg(a.e->>'FormerTableName' ORDER BY a.ord)
        FILTER (WHERE NULLIF(a.e->>'FormerTableName', '') IS NOT NULL) AS former_tables
    FROM jsonb_array_elements(p_perspectives) WITH ORDINALITY AS a(e, ord)
    GROUP BY 1, 2, 3
  LOOP
    v_registered := NULL;
    SELECT pr.table_name INTO v_registered
    FROM __SCHEMA__.wh_perspective_registry pr
    WHERE pr.clr_type_name = v_entry.clr_type_name
      AND pr.service_name = v_entry.service_name;

    -- The existing tables the model's rows may be under: the one its registry row names first, then each name a
    -- released build gave the table of one of its perspectives, in payload order.
    v_sources := ARRAY(
      SELECT s.name
      FROM unnest(ARRAY[v_registered]::TEXT[] || COALESCE(v_entry.former_tables, ARRAY[]::TEXT[]))
             WITH ORDINALITY AS s(name, ord)
      WHERE s.name IS NOT NULL
        AND s.name <> v_entry.table_name
        AND (s.name = v_registered OR NOT s.name = ANY(v_targets))
        AND to_regclass('__SCHEMA__.' || quote_ident(s.name)) IS NOT NULL
      GROUP BY s.name
      ORDER BY min(s.ord));

    FOREACH v_old_table IN ARRAY v_sources LOOP
      IF to_regclass('__SCHEMA__.' || quote_ident(v_entry.table_name)) IS NOT NULL THEN
        o_action := 'both_exist';
      ELSE
        v_old_oid := to_regclass('__SCHEMA__.' || quote_ident(v_old_table));
        EXECUTE format('ALTER TABLE __SCHEMA__.%I RENAME TO %I', v_old_table, v_entry.table_name);

        -- The table's own indexes, found by its oid, which the rename keeps. An index is named after the whole
        -- table (ix_wh_per_order_..., wh_per_order_pkey) or after the part past the prefix (idx_order_...).
        v_old_short := CASE WHEN v_old_table LIKE 'wh\_per\_%' THEN substr(v_old_table, 8) END;
        v_new_short := CASE WHEN v_entry.table_name LIKE 'wh\_per\_%' THEN substr(v_entry.table_name, 8) END;
        FOR v_index IN
          SELECT ic.relname AS name
          FROM pg_index i
          JOIN pg_class ic ON ic.oid = i.indexrelid
          WHERE i.indrelid = v_old_oid
        LOOP
          v_new_index := CASE
            WHEN position(v_old_table IN v_index.name) > 0 THEN
              overlay(v_index.name PLACING v_entry.table_name
                      FROM position(v_old_table IN v_index.name) FOR length(v_old_table))
            WHEN v_old_short IS NOT NULL AND v_new_short IS NOT NULL AND position(v_old_short IN v_index.name) > 0 THEN
              overlay(v_index.name PLACING v_new_short
                      FROM position(v_old_short IN v_index.name) FOR length(v_old_short))
          END;
          IF v_new_index IS NOT NULL
             AND octet_length(v_new_index) <= 63
             AND to_regclass('__SCHEMA__.' || quote_ident(v_new_index)) IS NULL THEN
            EXECUTE format('ALTER INDEX __SCHEMA__.%I RENAME TO %I', v_index.name, v_new_index);
          END IF;
        END LOOP;

        o_action := 'renamed';
      END IF;

      o_clr_type_name := v_entry.clr_type_name;
      o_old_table_name := v_old_table;
      o_new_table_name := v_entry.table_name;
      RETURN NEXT;
    END LOOP;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_follow_perspective_table_renames(JSONB, VARCHAR) IS
  'Renames a perspective table whose model now maps to a new name, before the perspective tables are created (#1719).';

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

-- Each table with a shared field reads through its read view under its own name again.
SELECT __SCHEMA__.wh_define_shared_vector_view(t.table_name)
FROM (SELECT DISTINCT f.table_name FROM __SCHEMA__.wh_shared_vector_fields f) t;
