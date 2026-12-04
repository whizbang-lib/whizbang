-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 897_AReadModelsNameIsItsReadContract.sql
-- Date: 2026-12-03
-- Description: A read model's table name is its read contract; how its rows are stored is the framework's own (#2773).
--
--              The shape, per read model with the contract name c (wh_per_<model>, or a [PerspectiveTable] name):
--                the store      <c>__store (the generated name, within 63 bytes): the table that holds the rows. Every
--                               framework statement addresses it: writes, rebuilds, maintenance, statistics, DDL. The
--                               perspective registry and every framework table keyed by a table name record the store.
--                the contract   c, a view over the store. A raw query of c (reports, BI tools, a consumer's own SQL)
--                               reads every row with every value where a reader expects it, whatever layout the
--                               framework chose: a shared vector field ([VectorField(Shared = true)]) reads its vector
--                               from the vector table by a LEFT JOIN on the reference, or from the row while it is
--                               being converted, so the rows a query finds do not change when sharing is turned on
--                               or off.
--                the alias      <c>__read, for a model that had one (#2629's read view), kept as an alias of the
--                               contract for at least one release and documented as deprecated.
--                the record     one wh_read_contracts row per read model: contract, store and alias.
--
--              The rolling deploy is two steps (owner decision D1), because a row-level INSTEAD OF trigger on a view
--              makes PostgreSQL refuse every INSERT ... ON CONFLICT through it, which is the main write path of an
--              earlier release:
--                opening        the schema pass (wh_follow_perspective_table_renames, before any table is created)
--                               renames each table to its store and puts a plain view at its name in the same
--                               statement: SELECT of every store column, one FROM item, no trigger. PostgreSQL rewrites
--                               an INSERT (ON CONFLICT included), UPDATE or DELETE through it onto the store, so
--                               an earlier release still writing c writes the store, and its writes and this release's
--                               meet on the store's primary key. Every row keyed by c in a framework table moves to
--                               the store's name, found from the catalog (every wh_ table with a table_name column).
--                               An earlier release's write-through read view (<c>__read) is defined again over the
--                               store, so its writes land too.
--                closing        once every live instance's heartbeat says it reads contracts (read_contract_level 1),
--                               wh_close_read_contract_window records the window closed and defines every contract
--                               again: a shared vector model's view joins its vector tables, the alias reads the
--                               contract, and each contract and alias gets a row-level INSTEAD OF trigger that refuses
--                               a write, naming the view. Nothing in the framework writes a contract.
--              Each view is redefined only when its definition, its window state or the store under it changes (a
--              whizbang:<md5> comment), by CREATE OR REPLACE VIEW, so a consumer's own view over a contract survives a
--              column added to the store; a definition that cannot be replaced (a column dropped or renamed) is dropped
--              and created again.
--
--              An earlier release's rebuild in flight (owner decision on D2, option c): when the table's blue-green shadow
--              exists and an instance of an earlier release is live, the opening raises before anything is renamed or
--              created, the start stops, and a later start opens the contract once that rebuild has swapped. A shadow
--              with no earlier release live (one left by a crash) holds nothing back.
--
--              Rebuilds: a swap drops the shared vector read view before it replaces the table and defines it again over
--              the table swapped in (770). Both functions now do the same for the contract and its alias, so a swap by
--              this release or by an earlier one that calls them keeps the contract over the rebuilt store. A rebuild an
--              earlier release started before the contract opened names c as its live table; dropping the views of a
--              name that is now a contract raises, and that swap rolls back instead of replacing the contract with a
--              table nothing writes.
--
--              Clearing read models (a test's reset): a TRUNCATE or DELETE of a read model's name meets its view. The
--              supported reset is wh_clear_read_models(names), which resolves each read model's name (or its store's) to
--              the store, refuses any name that is not a read model, and truncates the stores.
--
--              Hot paths: none. Reads of a plain contract are inlined by the planner. Writes address the store.
--
--              Number 897: the next free number after 896.
--
-- Reversal: reversible (the down file renames each store back to its contract name, moves the keyed rows back, drops
--           the views, the record and the window, and restores the previous last word of each function)
-- Dependencies: 243 (wh_follow_perspective_table_renames), 770 and 772 (the shared vector functions), 316
--               (wh_live_instance_ids)
-- Objects: wh_read_contracts, wh_read_contract_window, _wh_read_contract_window_closed, _wh_refuse_read_contract_write,
--          _wh_define_write_through_view, _wh_refuse_swap_of_a_contract, wh_define_read_contract, wh_drop_read_contract, wh_open_read_contract,
--          wh_close_read_contract_window, wh_clear_read_models, wh_follow_perspective_table_renames, wh_define_shared_vector_view,
--          wh_drop_shared_vector_view
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('_wh_read_contract_window_closed');
SELECT __SCHEMA__.drop_all_overloads('_wh_refuse_read_contract_write');
SELECT __SCHEMA__.drop_all_overloads('_wh_define_write_through_view');
SELECT __SCHEMA__.drop_all_overloads('_wh_refuse_swap_of_a_contract');
SELECT __SCHEMA__.drop_all_overloads('wh_define_read_contract');
SELECT __SCHEMA__.drop_all_overloads('wh_drop_read_contract');
SELECT __SCHEMA__.drop_all_overloads('wh_open_read_contract');
SELECT __SCHEMA__.drop_all_overloads('wh_close_read_contract_window');
SELECT __SCHEMA__.drop_all_overloads('wh_clear_read_models');
SELECT __SCHEMA__.drop_all_overloads('wh_follow_perspective_table_renames');
SELECT __SCHEMA__.drop_all_overloads('wh_define_shared_vector_view');
SELECT __SCHEMA__.drop_all_overloads('wh_drop_shared_vector_view');

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_read_contracts (
  contract_name TEXT PRIMARY KEY,
  store_name TEXT NOT NULL UNIQUE,
  read_alias TEXT NULL,
  opened_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

COMMENT ON TABLE __SCHEMA__.wh_read_contracts IS
  'Issue #2773: one row per read model: its read contract (the view at the read model''s name), the store that holds '
  'its rows, and its deprecated <table>__read alias, if it had one.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_read_contract_window (
  closed BOOLEAN PRIMARY KEY DEFAULT TRUE CHECK (closed),
  closed_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

COMMENT ON TABLE __SCHEMA__.wh_read_contract_window IS
  'Issue #2773: holds one row once every live instance reads the read contracts: contracts then join their side '
  'tables and refuse writes. Empty while the window an earlier release may still write through is open.';

-- Whether the window is closed: every contract is in its final form and refuses writes.
-- <docs>fundamentals/perspectives/read-contract#the-rolling-deploy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:TheWindow_StaysOpenWhileALiveInstanceDoesNotReadContracts_AndClosesOnceItDoesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_read_contract_window_closed()
RETURNS BOOLEAN AS $$
  SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_read_contract_window);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_read_contract_window_closed() IS
  'Issue #2773: whether the read contract window is closed.';

-- Refuses a write through a read contract or its alias, naming the view.
-- <docs>fundamentals/perspectives/read-contract#writes-are-refused</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:OnceClosed_EveryConsumerWriteThroughTheContract_IsRefusedNamingIt_AndTheStoreStillTakesWritesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_refuse_read_contract_write()
RETURNS trigger AS $$
BEGIN
  RAISE EXCEPTION USING
    ERRCODE = 'feature_not_supported',
    MESSAGE = format('Whizbang: %s is the read contract of a Whizbang read model, and is read-only.', TG_TABLE_NAME),
    HINT = 'Its rows are written by the read model''s perspective. Change them by dispatching the events it folds.';
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_refuse_read_contract_write() IS
  'Issue #2773: the INSTEAD OF trigger function that refuses a write through a read contract, naming it.';

-- (Re)defines p_view as a write-through view of p_store (#2629's read view): every column of the store in order, each
-- shared field's column read as the row's own value or else the vector its reference names (a scalar subquery, so the
-- view has one FROM item and a delete through it is automatic), with an insert or update forwarded to the store by an
-- INSTEAD OF trigger whose function is p_function. Redefined only when the definition or the store under it changed.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:WritesThroughTheView_ReachTheTable_AndShareTheirVectorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:AClosedSharedContract_ReadsEveryVector_TheAliasReadsTheSameRows_AndOnlyTheWriteViewWritesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_define_write_through_view(p_store TEXT, p_view TEXT, p_function TEXT)
RETURNS VOID AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_columns TEXT;
  v_names TEXT;
  v_values TEXT;
  v_sql TEXT;
  v_tag TEXT;
BEGIN
  SELECT string_agg(
           CASE WHEN f.column_name IS NULL THEN format('t.%I', a.attname)
                ELSE format('COALESCE(t.%I, (SELECT v.vector FROM %I.%I v WHERE v.vector_hash = t.%I)) AS %I',
                       a.attname, v_schema, f.vector_table, a.attname || '_hash', a.attname) END,
           ', ' ORDER BY a.attnum),
         string_agg(format('%I', a.attname), ', ' ORDER BY a.attnum),
         string_agg(format('NEW.%I', a.attname), ', ' ORDER BY a.attnum)
    INTO v_columns, v_names, v_values
  FROM pg_attribute a
  LEFT JOIN __SCHEMA__.wh_shared_vector_fields f ON f.table_name = p_store AND f.column_name = a.attname
  WHERE a.attrelid = format('%I.%I', v_schema, p_store)::regclass AND a.attnum > 0 AND NOT a.attisdropped;

  v_sql := format('SELECT %s FROM %I.%I t', v_columns, v_schema, p_store);
  v_tag := 'whizbang:' || md5(v_sql || ':' || format('%I.%I', v_schema, p_store)::regclass::oid::text);
  IF to_regclass(format('%I.%I', v_schema, p_view)) IS NOT NULL
     AND obj_description(format('%I.%I', v_schema, p_view)::regclass, 'pg_class') = v_tag THEN
    RETURN;
  END IF;
  EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, p_view);
  EXECUTE format('CREATE VIEW %I.%I AS %s', v_schema, p_view, v_sql);
  EXECUTE format('COMMENT ON VIEW %I.%I IS %L', v_schema, p_view, v_tag);
  EXECUTE format($fn$CREATE OR REPLACE FUNCTION %I.%I() RETURNS trigger LANGUAGE plpgsql AS $wb$
BEGIN
  IF TG_OP = 'INSERT' THEN
    INSERT INTO %I.%I (%s) VALUES (%s);
  ELSE
    UPDATE %I.%I SET (%s) = ROW(%s) WHERE id = OLD.id;
  END IF;
  RETURN NEW;
END $wb$ $fn$, v_schema, p_function, v_schema, p_store, v_names, v_values, v_schema, p_store, v_names, v_values);
  EXECUTE format('CREATE TRIGGER wh_write_through INSTEAD OF INSERT OR UPDATE ON %I.%I FOR EACH ROW EXECUTE FUNCTION %I.%I()',
    v_schema, p_view, v_schema, p_function);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_define_write_through_view(TEXT, TEXT, TEXT) IS
  'Issue #2773: (re)defines a write-through view of a store, which reads each shared vector where it is.';

-- (Re)defines the read contract of p_store and its alias, in the form the window says. Given p_contract, records the
-- read model first (and p_read_alias when given). Raises when the contract's name is still a table: the schema pass
-- opens it (wh_follow_perspective_table_renames) before it creates the store, and a store created beside the table
-- would take writes its readers never see.
--   window open    the contract is every store column, one FROM item, no trigger: automatically updatable, so an
--                  earlier release's writes through it reach the store. The alias is a write-through view of the store
--                  when the store has shared fields (an earlier release writes through it), else a plain one.
--   window closed  the contract reads each shared field's vector from its vector table by a LEFT JOIN on the reference
--                  (or from the row, while it is converted), the alias reads the contract, and both refuse writes.
-- <docs>fundamentals/perspectives/read-contract</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:AColumnAddedToTheStore_IsReadThroughTheContract_AndAnUnchangedOneIsNotRecreatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:AClosedSharedContract_ReadsEveryVector_TheAliasReadsTheSameRows_AndOnlyTheWriteViewWritesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:Open_IsIdempotent_AndAModelWithNoTableYet_IsOnlyRecordedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_define_read_contract(
  p_store TEXT,
  p_contract TEXT DEFAULT NULL,
  p_read_alias TEXT DEFAULT NULL
)
RETURNS VOID AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_closed BOOLEAN := __SCHEMA__._wh_read_contract_window_closed();
  v_contract TEXT;
  v_alias TEXT;
  v_store_oid OID;
  v_kind "char";
  v_columns TEXT;
  v_joins TEXT;
  v_sql TEXT;
  v_tag TEXT;
  v_contract_oid OID;
  v_alias_columns TEXT;
BEGIN
  IF p_contract IS NOT NULL THEN
    INSERT INTO __SCHEMA__.wh_read_contracts (contract_name, store_name, read_alias)
    VALUES (p_contract, p_store, p_read_alias)
    ON CONFLICT (contract_name) DO UPDATE
      SET store_name = EXCLUDED.store_name,
          read_alias = COALESCE(EXCLUDED.read_alias, __SCHEMA__.wh_read_contracts.read_alias);
  END IF;

  SELECT rc.contract_name, rc.read_alias INTO v_contract, v_alias
  FROM __SCHEMA__.wh_read_contracts rc WHERE rc.store_name = p_store;
  v_store_oid := to_regclass(format('%I.%I', v_schema, p_store));
  IF v_contract IS NULL OR v_store_oid IS NULL THEN
    RETURN;
  END IF;
  SELECT c.relkind INTO v_kind FROM pg_class c WHERE c.oid = to_regclass(format('%I.%I', v_schema, v_contract));
  IF v_kind IS NOT NULL AND v_kind <> 'v' THEN
    RAISE EXCEPTION 'Whizbang: % is still a table beside its store %; the read model''s rows would be split between them. '
      'The schema pass renames it to its store before it creates the store (wh_follow_perspective_table_renames).',
      v_contract, p_store;
  END IF;

  WITH fields AS (
    SELECT f.column_name, f.vector_table, row_number() OVER (ORDER BY f.column_name) AS n
    FROM __SCHEMA__.wh_shared_vector_fields f
    WHERE f.table_name = p_store AND v_closed
      AND to_regclass(format('%I.%I', v_schema, f.vector_table)) IS NOT NULL
      AND EXISTS (SELECT 1 FROM pg_attribute h WHERE h.attrelid = v_store_oid AND h.attname = f.column_name || '_hash'
                  AND NOT h.attisdropped)
  )
  SELECT string_agg(
           CASE WHEN f.column_name IS NULL THEN format('s.%I', a.attname)
                ELSE format('(COALESCE(s.%I, %I.vector))::%s AS %I', a.attname, 'v' || f.n,
                       format_type(a.atttypid, a.atttypmod), a.attname) END,
           ', ' ORDER BY a.attnum),
         (SELECT string_agg(format(' LEFT JOIN %I.%I %I ON %I.vector_hash = s.%I', v_schema, j.vector_table, 'v' || j.n,
                                   'v' || j.n, j.column_name || '_hash'), '' ORDER BY j.n) FROM fields j)
    INTO v_columns, v_joins
  FROM pg_attribute a
  LEFT JOIN fields f ON f.column_name = a.attname
  WHERE a.attrelid = v_store_oid AND a.attnum > 0 AND NOT a.attisdropped;

  v_sql := format('SELECT %s FROM %I.%I s%s', v_columns, v_schema, p_store, COALESCE(v_joins, ''));
  v_tag := 'whizbang:' || md5(v_sql || ':' || v_store_oid::text || ':' || v_closed::text);
  IF v_kind IS NULL
     OR obj_description(to_regclass(format('%I.%I', v_schema, v_contract)), 'pg_class') IS DISTINCT FROM v_tag THEN
    BEGIN
      EXECUTE format('CREATE OR REPLACE VIEW %I.%I AS %s', v_schema, v_contract, v_sql);
    EXCEPTION WHEN invalid_table_definition THEN
      -- A column dropped or renamed cannot be replaced in place: the alias (which reads the contract once the window
      -- is closed) and the contract go, and the contract is created again.
      IF v_alias IS NOT NULL THEN
        EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_alias);
      END IF;
      EXECUTE format('DROP VIEW %I.%I', v_schema, v_contract);
      EXECUTE format('CREATE VIEW %I.%I AS %s', v_schema, v_contract, v_sql);
    END;
    EXECUTE format('COMMENT ON VIEW %I.%I IS %L', v_schema, v_contract, v_tag);
    IF v_closed THEN
      EXECUTE format('CREATE OR REPLACE TRIGGER wh_read_only INSTEAD OF INSERT OR UPDATE OR DELETE ON %I.%I '
        'FOR EACH ROW EXECUTE FUNCTION %I._wh_refuse_read_contract_write()', v_schema, v_contract, v_schema);
    ELSE
      EXECUTE format('DROP TRIGGER IF EXISTS wh_read_only ON %I.%I', v_schema, v_contract);
    END IF;
  END IF;

  IF v_alias IS NULL THEN
    RETURN;
  END IF;
  IF NOT v_closed THEN
    IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.table_name = p_store) THEN
      -- An earlier release writes through its read view; it stays a write-through view of the store.
      PERFORM __SCHEMA__._wh_define_write_through_view(p_store, v_alias, __SCHEMA__._wh_shared_vector_trigger_name(p_store) || '_r');
    ELSE
      v_sql := format('SELECT * FROM %I.%I', v_schema, v_contract);
      v_tag := 'whizbang:' || md5(v_sql || ':' || v_store_oid::text || ':open');
      IF obj_description(to_regclass(format('%I.%I', v_schema, v_alias)), 'pg_class') IS DISTINCT FROM v_tag THEN
        EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_alias);
        EXECUTE format('CREATE VIEW %I.%I AS %s', v_schema, v_alias, v_sql);
        EXECUTE format('COMMENT ON VIEW %I.%I IS %L', v_schema, v_alias, v_tag);
      END IF;
    END IF;
    RETURN;
  END IF;

  v_contract_oid := to_regclass(format('%I.%I', v_schema, v_contract));
  SELECT string_agg(format('c.%I', a.attname), ', ' ORDER BY a.attnum) INTO v_alias_columns
  FROM pg_attribute a WHERE a.attrelid = v_contract_oid AND a.attnum > 0 AND NOT a.attisdropped;
  v_sql := format('SELECT %s FROM %I.%I c', v_alias_columns, v_schema, v_contract);
  v_tag := 'whizbang:' || md5(v_sql || ':' || v_contract_oid::text || ':closed');
  IF obj_description(to_regclass(format('%I.%I', v_schema, v_alias)), 'pg_class') IS DISTINCT FROM v_tag THEN
    EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_alias);
    EXECUTE format('DROP FUNCTION IF EXISTS %I.%I()', v_schema, __SCHEMA__._wh_shared_vector_trigger_name(p_store) || '_r');
    EXECUTE format('CREATE VIEW %I.%I AS %s', v_schema, v_alias, v_sql);
    EXECUTE format('COMMENT ON VIEW %I.%I IS %L', v_schema, v_alias, v_tag);
    EXECUTE format('CREATE TRIGGER wh_read_only INSTEAD OF INSERT OR UPDATE OR DELETE ON %I.%I '
      'FOR EACH ROW EXECUTE FUNCTION %I._wh_refuse_read_contract_write()', v_schema, v_alias, v_schema);
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_define_read_contract(TEXT, TEXT, TEXT) IS
  'Issue #2773: (re)defines a read model''s contract view and its alias over its store, in the window''s form.';

-- Drops the read contract of p_store and its alias, before a rebuild's swap drops or renames the store; the swap
-- defines them again (wh_define_read_contract).
-- <docs>fundamentals/perspectives/read-contract#rebuilds</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:AnEarlierReleasesSwapOfTheContractName_IsRefused_AndASwapOfTheStore_KeepsTheContractAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_drop_read_contract(p_store TEXT)
RETURNS VOID AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_contract TEXT;
  v_alias TEXT;
BEGIN
  SELECT rc.contract_name, rc.read_alias INTO v_contract, v_alias
  FROM __SCHEMA__.wh_read_contracts rc WHERE rc.store_name = p_store;
  IF v_alias IS NOT NULL THEN
    EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_alias);
    EXECUTE format('DROP FUNCTION IF EXISTS %I.%I()', v_schema, __SCHEMA__._wh_shared_vector_trigger_name(p_store) || '_r');
  END IF;
  IF v_contract IS NOT NULL
     AND (SELECT c.relkind FROM pg_class c WHERE c.oid = to_regclass(format('%I.%I', v_schema, v_contract))) = 'v' THEN
    EXECUTE format('DROP VIEW %I.%I', v_schema, v_contract);
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_drop_read_contract(TEXT) IS
  'Issue #2773: drops a read model''s contract view and its alias before a rebuild swaps its store.';

-- Opens one read contract: when p_contract is still a table and p_store does not exist, and no earlier release is
-- rebuilding the table (otherwise it raises, and a later start opens it), renames the table to its
-- store, moves every row a framework table keys by the old name to the store's, moves a shared vector field's trigger
-- to its new key, and defines the contract (a plain view while the window is open), all in one statement. Records the
-- read model either way. p_read_alias is the deprecated alias; when null, the read view an earlier release recorded
-- for a shared field is kept as it. Returns opened, both_exist (both are tables: nothing is moved), or null.
-- <docs>fundamentals/perspectives/read-contract#the-rolling-deploy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:Open_RenamesTheTableToItsStore_KeepsItsRows_AndPutsAPlainViewAtItsNameAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:Open_MovesEveryRowThatNamesTheTable_ToTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:Open_WhenTheStoreIsATableAlready_RenamesNothing_AndSaysBothExistAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:AnEarlierReleaseWritingThroughTheOpening_AndANewWriter_LoseNoRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:Open_WaitsForAnEarlierReleasesRebuildInFlight_AndALaterStartCompletesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:Open_AShadowNoLiveEarlierReleaseCanSwap_DoesNotHoldItBackAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_open_read_contract(p_contract TEXT, p_store TEXT, p_read_alias TEXT)
RETURNS TEXT AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_contract_kind "char";
  v_alias TEXT := p_read_alias;
  v_keyed RECORD;
  v_shadow TEXT;
BEGIN
  SELECT c.relkind INTO v_contract_kind FROM pg_class c WHERE c.oid = to_regclass(format('%I.%I', v_schema, p_contract));
  IF v_contract_kind IS NULL OR v_contract_kind NOT IN ('r', 'p') THEN
    INSERT INTO __SCHEMA__.wh_read_contracts (contract_name, store_name, read_alias)
    VALUES (p_contract, p_store, p_read_alias)
    ON CONFLICT (contract_name) DO UPDATE
      SET store_name = EXCLUDED.store_name,
          read_alias = COALESCE(EXCLUDED.read_alias, __SCHEMA__.wh_read_contracts.read_alias);
    RETURN NULL;
  END IF;
  IF to_regclass(format('%I.%I', v_schema, p_store)) IS NOT NULL THEN
    RETURN 'both_exist';
  END IF;

  -- An earlier release's blue-green rebuild of the table may be in flight (owner decision on D2, option c): its swap would
  -- rename whatever holds the table's name away and put its shadow there, which after the rename would be the contract.
  -- The rebuild's shadow is the table's name with _bg (shortened with a digest as the swapper shortens it), and only an
  -- instance of an earlier release, live and not reading contracts, can swap it. Then nothing is renamed: this start
  -- stops here, before any store is created, and a later start opens the contract once the rebuild has swapped.
  v_shadow := CASE WHEN octet_length(p_contract) + 3 <= 63 THEN p_contract || '_bg'
                   ELSE left(p_contract, 63 - 3 - 8 - 1) || '_' || left(encode(sha256(convert_to(p_contract, 'UTF8')), 'hex'), 8) || '_bg'
              END;
  IF to_regclass(format('%I.%I', v_schema, v_shadow)) IS NOT NULL
     AND EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_service_instances si
       WHERE si.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
         -- An instance with no marker is an earlier release: the comparison is null for it, so it is spelled out.
         AND NOT COALESCE(jsonb_typeof(si.metadata -> 'read_contract_level') = 'number'
                          AND (si.metadata ->> 'read_contract_level')::NUMERIC >= 1, false)) THEN
    RAISE EXCEPTION USING
      ERRCODE = 'lock_not_available',
      MESSAGE = format('Whizbang: the read contract of %s waits for a rebuild an earlier release is running (its shadow '
        'table %s); nothing was renamed, and a later start opens it once that rebuild has swapped.', p_contract, v_shadow),
      HINT = 'Let the rebuild finish, or stop the earlier release; then start this release again.';
  END IF;

  IF v_alias IS NULL THEN
    SELECT min(f.view_name) INTO v_alias FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.table_name = p_contract;
  END IF;

  EXECUTE format('ALTER TABLE %I.%I RENAME TO %I', v_schema, p_contract, p_store);

  -- Every framework table that keys a row by a table name, found from the catalog: the perspective registry, the
  -- shared vector fields, the stored-form journal, the managed objects, the statistics and every one added later.
  FOR v_keyed IN
    SELECT c.relname
    FROM pg_class c
    JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'table_name' AND NOT a.attisdropped
    WHERE c.relnamespace = (SELECT n.oid FROM pg_namespace n WHERE n.nspname = v_schema)
      AND c.relkind IN ('r', 'p') AND NOT c.relispartition
      AND c.relname LIKE 'wh\_%' AND c.relname NOT LIKE 'wh\_per\_%'
      AND a.atttypid IN ('text'::regtype, 'varchar'::regtype)
    ORDER BY c.relname
  LOOP
    EXECUTE format('UPDATE %I.%I SET table_name = $1 WHERE table_name = $2', v_schema, v_keyed.relname)
      USING p_store, p_contract;
  END LOOP;

  INSERT INTO __SCHEMA__.wh_read_contracts (contract_name, store_name, read_alias)
  VALUES (p_contract, p_store, v_alias)
  ON CONFLICT (contract_name) DO UPDATE SET store_name = EXCLUDED.store_name,
    read_alias = COALESCE(EXCLUDED.read_alias, __SCHEMA__.wh_read_contracts.read_alias);

  IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.table_name = p_store) THEN
    -- The sharing trigger's function is named after the table it was defined for: it moves to the store's name.
    PERFORM __SCHEMA__.wh_define_shared_vector_trigger(p_store);
    EXECUTE format('DROP FUNCTION IF EXISTS %I.%I()', v_schema, __SCHEMA__._wh_shared_vector_trigger_name(p_contract));
    IF v_alias IS NOT NULL THEN
      EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_alias);
      EXECUTE format('DROP FUNCTION IF EXISTS %I.%I()', v_schema, __SCHEMA__._wh_shared_vector_trigger_name(p_contract) || '_v');
    END IF;
  END IF;

  PERFORM __SCHEMA__.wh_define_read_contract(p_store);
  RETURN 'opened';
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_open_read_contract(TEXT, TEXT, TEXT) IS
  'Issue #2773: renames a read model''s table to its store and puts its read contract view at its name, atomically.';

-- Closes the window once every live instance's heartbeat says it reads contracts (read_contract_level 1 or higher),
-- as the role that migrated the schema (the application's role may have data rights only),
-- and defines every contract in its final form. With no live instance there is nothing older to wait for. One-way.
-- Returns closed (already), closed now, or open (...) with the count.
-- <docs>fundamentals/perspectives/read-contract#the-rolling-deploy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:TheWindow_StaysOpenWhileALiveInstanceDoesNotReadContracts_AndClosesOnceItDoesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:OnceClosed_EveryConsumerWriteThroughTheContract_IsRefusedNamingIt_AndTheStoreStillTakesWritesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_close_read_contract_window()
RETURNS TEXT
LANGUAGE plpgsql
-- The rights of the role that migrated the schema, which owns the read models (as 207 does): the maintenance step that
-- closes the window runs as the application's role, which has data rights only, and closing redefines views. Pinned
-- search_path: every object below is schema-qualified.
SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
  v_live BIGINT;
  v_ready BIGINT;
  v_contract RECORD;
BEGIN
  IF __SCHEMA__._wh_read_contract_window_closed() THEN
    RETURN 'closed';
  END IF;

  SELECT count(*),
         count(*) FILTER (WHERE jsonb_typeof(si.metadata -> 'read_contract_level') = 'number'
                            AND (si.metadata ->> 'read_contract_level')::NUMERIC >= 1)
    INTO v_live, v_ready
  FROM __SCHEMA__.wh_service_instances si
  WHERE si.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l);

  IF v_ready < v_live THEN
    RETURN 'open (' || v_ready || ' of ' || v_live || ' live instances read the read contracts)';
  END IF;

  INSERT INTO __SCHEMA__.wh_read_contract_window (closed) VALUES (TRUE) ON CONFLICT DO NOTHING;
  IF NOT FOUND THEN
    RETURN 'closed';
  END IF;
  FOR v_contract IN SELECT rc.store_name FROM __SCHEMA__.wh_read_contracts rc ORDER BY rc.store_name LOOP
    PERFORM __SCHEMA__.wh_define_read_contract(v_contract.store_name);
  END LOOP;
  RETURN 'closed now';
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_close_read_contract_window() IS
  'Issue #2773: closes the read contract window once every live instance reads contracts, and defines every contract '
  'in its final form, as the role that migrated the schema (SECURITY DEFINER). Called at the end of each schema pass and '
  'by the read-contract-window maintenance step.';

-- Empties the read models named (every read model of the schema when none is), a test's reset (#2773): each name is a read model's (its contract) or its store's, and
-- is resolved through wh_read_contracts to the store, which is truncated with whatever references it. A name that is not
-- a read model is refused, naming it, so a reset cannot reach a framework table. Returns how many read models it cleared.
-- <docs>fundamentals/perspectives/read-contract#tests-that-clear-read-models</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:ClearReadModels_EmptiesEachStore_NamedByItsReadModel_AndTheContractStillRefusesWritesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:ClearReadModels_RefusesANameThatIsNoReadModel_NamingItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:ClearReadModels_WithNoNames_EmptiesEveryReadModelOfTheSchemaAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_clear_read_models(p_names TEXT[] DEFAULT NULL)
RETURNS INTEGER AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_unknown TEXT;
  v_stores TEXT;
  v_count INTEGER;
BEGIN
  SELECT string_agg(n.name, ', ' ORDER BY n.name) INTO v_unknown
  FROM unnest(p_names) AS n(name)
  WHERE p_names IS NOT NULL AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_read_contracts rc
                    WHERE rc.contract_name = n.name OR rc.store_name = n.name);
  IF v_unknown IS NOT NULL THEN
    RAISE EXCEPTION USING
      ERRCODE = 'undefined_table',
      MESSAGE = format('Whizbang: %s is not a read model in schema %s; wh_clear_read_models clears read models only.',
        v_unknown, v_schema);
  END IF;

  SELECT string_agg(format('%I.%I', v_schema, s.store_name), ', ' ORDER BY s.store_name), count(*)
    INTO v_stores, v_count
  FROM (SELECT DISTINCT rc.store_name FROM __SCHEMA__.wh_read_contracts rc
        WHERE (p_names IS NULL OR rc.contract_name = ANY(p_names) OR rc.store_name = ANY(p_names))
          AND to_regclass(format('%I.%I', v_schema, rc.store_name)) IS NOT NULL) s;
  IF v_count > 0 THEN
    EXECUTE 'TRUNCATE TABLE ' || v_stores || ' CASCADE';
  END IF;
  RETURN v_count;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_clear_read_models(TEXT[]) IS
  'Issue #2773: empties the read models named (by their names or their stores''), or all of them when none is named, '
  'a test''s reset; refuses any other name.';

-- 243's definition, with each read model's contract opened first (#2773): an entry that names its ContractName has its
-- table renamed to its store (TableName) and a view put at its name before anything else follows it, and the index
-- names a followed rename carries are the contract's, which is what the generators name indexes after.
-- <docs>fundamentals/perspectives/table-naming#renaming-perspectives</docs>
-- <docs>fundamentals/perspectives/read-contract#the-rolling-deploy</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveTableRenameTests.cs:Initializer_WhenTheModelsTableNameChanges_RenamesTheExistingTableInPlaceAndKeepsItsRowsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveTableRenameTests.cs:Initializer_WhenBothTablesExist_LeavesBothAndWarnsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/PerspectiveTableRenameTests.cs:Initialize_WhenTheModelsTableNameChanged_RenamesTheTableInPlaceAndKeepsItsRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:Open_RenamesTheTableToItsStore_KeepsItsRows_AndPutsAPlainViewAtItsNameAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:Open_WhenTheStoreIsATableAlready_RenamesNothing_AndSaysBothExistAsync</tests>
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
  v_index_base TEXT;
  v_opened TEXT;
BEGIN
  -- Every table and contract the payload maps a model to. A former name that is one of them is that model's now.
  v_targets := ARRAY(
    SELECT DISTINCT n FROM jsonb_array_elements(p_perspectives) AS e
    CROSS JOIN LATERAL (VALUES (e->>'TableName'), (e->>'ContractName')) AS t(n)
    WHERE n IS NOT NULL);

  FOR v_entry IN
    SELECT
      a.e->>'ClrTypeName' AS clr_type_name,
      a.e->>'TableName' AS table_name,
      a.e->>'ContractName' AS contract_name,
      a.e->>'ReadAlias' AS read_alias,
      COALESCE(a.e->>'ServiceName', p_service_name) AS service_name,
      array_agg(a.e->>'FormerTableName' ORDER BY a.ord)
        FILTER (WHERE NULLIF(a.e->>'FormerTableName', '') IS NOT NULL) AS former_tables
    FROM jsonb_array_elements(p_perspectives) WITH ORDINALITY AS a(e, ord)
    GROUP BY 1, 2, 3, 4, 5
  LOOP
    IF v_entry.contract_name IS NOT NULL THEN
      v_opened := __SCHEMA__.wh_open_read_contract(v_entry.contract_name, v_entry.table_name, v_entry.read_alias);
      IF v_opened IS NOT NULL THEN
        o_action := CASE WHEN v_opened = 'opened' THEN 'contract_opened' ELSE v_opened END;
        o_clr_type_name := v_entry.clr_type_name;
        o_old_table_name := v_entry.contract_name;
        o_new_table_name := v_entry.table_name;
        RETURN NEXT;
        IF v_opened = 'both_exist' THEN
          CONTINUE;
        END IF;
      END IF;
    END IF;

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
        AND s.name IS DISTINCT FROM v_entry.contract_name
        AND (s.name = v_registered OR NOT s.name = ANY(v_targets))
        AND (SELECT c.relkind FROM pg_class c WHERE c.oid = to_regclass('__SCHEMA__.' || quote_ident(s.name))) IN ('r', 'p')
      GROUP BY s.name
      ORDER BY min(s.ord));

    v_index_base := COALESCE(v_entry.contract_name, v_entry.table_name);
    FOREACH v_old_table IN ARRAY v_sources LOOP
      IF to_regclass('__SCHEMA__.' || quote_ident(v_entry.table_name)) IS NOT NULL THEN
        o_action := 'both_exist';
      ELSE
        v_old_oid := to_regclass('__SCHEMA__.' || quote_ident(v_old_table));
        EXECUTE format('ALTER TABLE __SCHEMA__.%I RENAME TO %I', v_old_table, v_entry.table_name);

        -- The table's own indexes, found by its oid, which the rename keeps. An index is named after the whole
        -- table (ix_wh_per_order_..., wh_per_order_pkey) or after the part past the prefix (idx_order_...), and a
        -- read model's indexes are named after its contract.
        v_old_short := CASE WHEN v_old_table LIKE 'wh\_per\_%' THEN substr(v_old_table, 8) END;
        v_new_short := CASE WHEN v_index_base LIKE 'wh\_per\_%' THEN substr(v_index_base, 8) END;
        FOR v_index IN
          SELECT ic.relname AS name
          FROM pg_index i
          JOIN pg_class ic ON ic.oid = i.indexrelid
          WHERE i.indrelid = v_old_oid
        LOOP
          v_new_index := CASE
            WHEN position(v_old_table IN v_index.name) > 0 THEN
              overlay(v_index.name PLACING v_index_base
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
  'Opens each read model''s contract (#2773) and renames a perspective table whose model now maps to a new name, '
  'before the perspective tables are created (#1719).';

-- Raises when p_table is a read contract: a rebuild an earlier release started before the contract opened named it as
-- its live table, and its swap would put a table nothing writes in the contract's place. The swap rolls back.
-- <docs>fundamentals/perspectives/read-contract#rebuilds</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:AnEarlierReleasesSwapOfTheContractName_IsRefused_AndASwapOfTheStore_KeepsTheContractAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_refuse_swap_of_a_contract(p_table TEXT)
RETURNS VOID AS $$
DECLARE
  v_store TEXT;
BEGIN
  SELECT rc.store_name INTO v_store FROM __SCHEMA__.wh_read_contracts rc WHERE rc.contract_name = p_table;
  IF v_store IS NOT NULL
     AND (SELECT c.relkind FROM pg_class c
          WHERE c.oid = to_regclass(format('%I.%I', __SCHEMA__._wh_shared_vector_schema(), p_table))) = 'v' THEN
    RAISE EXCEPTION USING
      ERRCODE = 'object_not_in_prerequisite_state',
      MESSAGE = format('Whizbang: %s is the read contract of a read model whose rows are in %s; a rebuild started by an '
        'earlier release cannot swap it.', p_table, v_store),
      HINT = 'Rebuild the read model again once every instance runs this release.';
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_refuse_swap_of_a_contract(TEXT) IS
  'Issue #2773: refuses a rebuild swap that names a read contract as its live table.';

-- (Re)defines the views of p_table, a read model's store: the write-through view an EF Core context maps a row with a
-- shared vector field to (770's read view, under the name its record holds), then the read contract and its alias
-- (wh_define_read_contract). Raises when p_table is a read contract: a rebuild an earlier release started before the
-- contract opened named it as its live table, and its swap must not put a table in the contract's place.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
-- <docs>fundamentals/perspectives/read-contract#rebuilds</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:Wiring_IsIdempotent_AndAColumnAddedLater_IsReadThroughTheViewAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:WritesThroughTheView_ReachTheTable_AndShareTheirVectorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:AnEarlierReleasesSwapOfTheContractName_IsRefused_AndASwapOfTheStore_KeepsTheContractAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_define_shared_vector_view(p_table TEXT)
RETURNS VOID AS $$
DECLARE
  v_view TEXT;
BEGIN
  PERFORM __SCHEMA__._wh_refuse_swap_of_a_contract(p_table);
  SELECT min(f.view_name) INTO v_view FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.table_name = p_table;
  IF v_view IS NOT NULL
     AND v_view IS DISTINCT FROM (SELECT rc.read_alias FROM __SCHEMA__.wh_read_contracts rc WHERE rc.store_name = p_table) THEN
    PERFORM __SCHEMA__._wh_define_write_through_view(p_table, v_view, __SCHEMA__._wh_shared_vector_trigger_name(p_table) || '_v');
  END IF;
  PERFORM __SCHEMA__.wh_define_read_contract(p_table);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_define_shared_vector_view(TEXT) IS
  'Issue #2629, #2773: (re)defines a store''s write-through view, read contract and alias.';

-- Drops the views of p_table, a read model's store, before a rebuild's swap drops or renames it: the write-through
-- view, the read contract and its alias. The swap defines them again (wh_define_shared_vector_view). Raises when
-- p_table is a read contract (see wh_define_shared_vector_view).
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors-and-rebuilds</docs>
-- <docs>fundamentals/perspectives/read-contract#rebuilds</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorTableSwapTests.cs:Swap_KeepsEveryReferenceValid_AndTheViewReadsTheRebuiltTableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:AnEarlierReleasesSwapOfTheContractName_IsRefused_AndASwapOfTheStore_KeepsTheContractAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_drop_shared_vector_view(p_table TEXT)
RETURNS VOID AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_view TEXT;
BEGIN
  PERFORM __SCHEMA__._wh_refuse_swap_of_a_contract(p_table);
  SELECT min(f.view_name) INTO v_view FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.table_name = p_table;
  IF v_view IS NOT NULL
     AND v_view IS DISTINCT FROM (SELECT rc.read_alias FROM __SCHEMA__.wh_read_contracts rc WHERE rc.store_name = p_table) THEN
    EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_view);
    EXECUTE format('DROP FUNCTION IF EXISTS %I.%I()', v_schema, __SCHEMA__._wh_shared_vector_trigger_name(p_table) || '_v');
  END IF;
  PERFORM __SCHEMA__.wh_drop_read_contract(p_table);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_drop_shared_vector_view(TEXT) IS
  'Issue #2629, #2773: drops a store''s write-through view, read contract and alias before a rebuild swaps it.';
