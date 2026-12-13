-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1350_APerspectiveRecordHasLives.sql (#3063), lossy: deletes every deleted record and keys each
-- perspective table by id again, so a release before #3063 can write it; drops the perspective lives gate, its latch, its
-- ledger record and the two tables, and defines each read contract as 898 did. A stream archived whole as an array of
-- lives is flattened to its live record, the form the earlier release restores; one with no live record keeps none.
-- Objects: wh_perspective_life_keys, wh_soft_delete_backfills, _wh_perspective_lives_in_force, wh_open_perspective_lives_gate,
--          _wh_dispose_archived_stream_rows, _wh_restore_archived_stream_rows, _wh_read_contract_lives_view,
--          _wh_define_write_through_view, wh_define_read_contract, wh_drop_read_contract

-- Every perspective table keyed by (id, deleted_id) is keyed by id again, as a release before #3063 writes it (its upserts
-- name ON CONFLICT (id)). Lossy: each deleted record goes first, so a table holds one record per stream. The life columns
-- stay, holding the live key, and an earlier release names neither. A perspective table is one keyed by id and
-- deleted_id both; a framework table whose key holds a deleted_id of its own (1351's archive) is not one. The deleted
-- records 1351 archived apart from their stream go with the rest, those a stream archived whole took among its archived
-- rows (wh_event_archive_rows.archived_lives) too.
DO $$
BEGIN
  IF to_regclass(format('%I.%I', replace('__SCHEMA__', '"', ''), 'wh_perspective_archived_lives')) IS NOT NULL THEN
    EXECUTE format('DELETE FROM %I.%I', replace('__SCHEMA__', '"', ''), 'wh_perspective_archived_lives');
  END IF;
  IF EXISTS (SELECT 1 FROM pg_attribute a
             WHERE a.attrelid = to_regclass(format('%I.%I', replace('__SCHEMA__', '"', ''), 'wh_event_archive_rows'))
               AND a.attname = 'archived_lives' AND NOT a.attisdropped) THEN
    EXECUTE format('UPDATE %I.wh_event_archive_rows SET archived_lives = NULL WHERE archived_lives IS NOT NULL',
      replace('__SCHEMA__', '"', ''));
  END IF;
END $$;

DO $$
DECLARE
  v_schema TEXT := replace('__SCHEMA__', '"', '');
  v_table RECORD;
BEGIN
  FOR v_table IN
    SELECT c.oid, c.relname, con.conname
    FROM pg_class c
    JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = v_schema
    JOIN pg_constraint con ON con.conrelid = c.oid AND con.contype = 'p'
    WHERE c.relkind IN ('r', 'p') AND NOT c.relispartition
      AND EXISTS (SELECT 1 FROM pg_attribute a
                  WHERE a.attrelid = c.oid AND a.attname = 'deleted_id' AND NOT a.attisdropped AND a.attnum = ANY(con.conkey))
      AND EXISTS (SELECT 1 FROM pg_attribute a
                  WHERE a.attrelid = c.oid AND a.attname = 'id' AND NOT a.attisdropped AND a.attnum = ANY(con.conkey))
    ORDER BY c.relname
  LOOP
    EXECUTE format('DELETE FROM %I.%I WHERE deleted_id <> %L::uuid', v_schema, v_table.relname, __EMPTY_UUID__);
    EXECUTE format('ALTER TABLE %I.%I DROP CONSTRAINT %I, ADD CONSTRAINT %I PRIMARY KEY (id)',
      v_schema, v_table.relname, v_table.conname, v_table.conname);
  END LOOP;
END $$;

-- A stream archived whole while lives were kept holds its records as an array, or a lone deleted record as an object.
-- A release before #3063 reads one record per stream and table, as an object: each array becomes its live record, and an
-- entry with no live record goes, as the tables keep only the live record. In batches of 1000, so no statement holds the
-- whole archive at once; each batch leaves its rows in the earlier form, so the loop ends.
DO $$
DECLARE
  v_changed BIGINT;
BEGIN
  LOOP
    WITH batch AS (
      SELECT r.stream_id, r.table_name, r.row_data
      FROM __SCHEMA__.wh_event_archive_rows r
      WHERE jsonb_typeof(r.row_data) = 'array'
         OR COALESCE(r.row_data ->> 'deleted_id', __EMPTY_UUID__) <> __EMPTY_UUID__
      ORDER BY r.stream_id, r.table_name
      LIMIT 1000
      FOR UPDATE
    ), flattened AS (
      SELECT b.stream_id, b.table_name,
             (SELECT e FROM jsonb_array_elements(
                        CASE WHEN jsonb_typeof(b.row_data) = 'array' THEN b.row_data ELSE jsonb_build_array(b.row_data) END) e
              WHERE COALESCE(e ->> 'deleted_id', __EMPTY_UUID__) = __EMPTY_UUID__
              LIMIT 1) AS live
      FROM batch b
    ), kept AS (
      UPDATE __SCHEMA__.wh_event_archive_rows r SET row_data = f.live
      FROM flattened f
      WHERE r.stream_id = f.stream_id AND r.table_name = f.table_name AND f.live IS NOT NULL
      RETURNING 1
    ), dropped AS (
      DELETE FROM __SCHEMA__.wh_event_archive_rows r
      USING flattened f
      WHERE r.stream_id = f.stream_id AND r.table_name = f.table_name AND f.live IS NULL
      RETURNING 1
    )
    SELECT (SELECT count(*) FROM kept) + (SELECT count(*) FROM dropped) INTO v_changed;
    EXIT WHEN v_changed = 0;
  END LOOP;
END $$;

SELECT __SCHEMA__.drop_all_overloads('_wh_record_perspective_lives');
SELECT __SCHEMA__.drop_all_overloads('wh_open_perspective_lives_gate');
SELECT __SCHEMA__.drop_all_overloads('_wh_perspective_lives_in_force');
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'perspective_lives';
DROP TABLE IF EXISTS __SCHEMA__.wh_soft_delete_backfills;
DROP TABLE IF EXISTS __SCHEMA__.wh_perspective_life_keys;

-- The archive's row disposal and restore as 299 defined them: one record per stream and table.
SELECT __SCHEMA__.drop_all_overloads('_wh_dispose_archived_stream_rows');

-- The stream's row in each perspective table whose perspectives declare Drop or Archive (wh_settings
-- archived_stream_rows, one name=policy per line; a line that names no policy is ignored, so a hand edit never fails an
-- archive). Per table, the least destructive declared policy wins. A row under an active wh_perspective_row_hold stays.
-- Drop deletes the row with its companions (every snapshot but the latest, and the parked cursors of the model's
-- perspectives); Archive moves it into wh_event_archive_rows. Called by wh_archive_stream after the tombstone. Returns the
-- rows dropped or moved.
-- <docs>fundamentals/events/archive-store#perspective-rows</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:Drop_RemovesTheRow_ItsParkedCursors_AndAllButTheLatestSnapshot_AndLeavesAnotherModelAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:Archive_MovesTheRowBesideTheEvents_AndARestoreBringsItBackExactlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:PerspectivesOfOneModelThatDisagree_TheLeastDestructiveWinsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:AHandEditedSetting_ThatNamesNoPolicy_KeepsTheRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:AnActiveRowHold_KeepsTheRowInItsTable_AndALapsedOneDoesNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:Keep_TheRowStaysInItsTable_WithItsCursorsAndSnapshotsParkedAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchivedStreamRowsTests.cs:Drop_OnADapperMigratedDatabase_RemovesTheRowAndItsParkedCursorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_dispose_archived_stream_rows(p_stream_id UUID)
RETURNS INTEGER AS $$
DECLARE
  v_schema TEXT := replace('__SCHEMA__', '"', '');
  v_table RECORD;
  v_rows INTEGER;
  v_total INTEGER := 0;
BEGIN
  FOR v_table IN
    WITH declared AS (
      SELECT split_part(d.line, '=', 1) AS perspective_name, split_part(d.line, '=', 2) AS policy
      FROM __SCHEMA__.wh_settings s
      CROSS JOIN LATERAL unnest(string_to_array(s.setting_value, E'\n')) AS d(line)
      WHERE s.setting_key = 'archived_stream_rows'
        AND split_part(d.line, '=', 2) IN ('Keep', 'Drop', 'Archive')
    ), per_table AS (
      SELECT r.table_name,
             CASE WHEN bool_or(dp.policy = 'Keep') THEN 'Keep'
                  WHEN bool_or(dp.policy = 'Archive') THEN 'Archive'
                  ELSE 'Drop' END AS policy
      FROM __SCHEMA__.wh_perspective_registry r
      CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
      JOIN declared dp ON dp.perspective_name = n.perspective_name
      GROUP BY r.table_name
    )
    SELECT pt.table_name, pt.policy,
           (SELECT array_agg(DISTINCT m.perspective_name)
            FROM __SCHEMA__.wh_perspective_registry r2
            CROSS JOIN LATERAL unnest(r2.perspective_names) AS m(perspective_name)
            WHERE r2.table_name = pt.table_name) AS perspective_names
    FROM per_table pt
    WHERE pt.policy <> 'Keep'
    ORDER BY pt.table_name
  LOOP
    CONTINUE WHEN to_regclass(format('%I.%I', v_schema, v_table.table_name)) IS NULL;

    IF v_table.policy = 'Archive' THEN
      EXECUTE format(
        'WITH moved AS (
           DELETE FROM %I.%I t
           WHERE t.id = $1
             AND NOT EXISTS (
               SELECT 1 FROM %I.wh_perspective_row_hold h
               WHERE h.table_name = %L AND h.row_id = t.id AND h.hold_until > NOW())
           RETURNING to_jsonb(t) AS row_data)
         INSERT INTO %I.wh_event_archive_rows (stream_id, table_name, row_data)
         SELECT $1, %L, m.row_data FROM moved m
         ON CONFLICT (stream_id, table_name) DO UPDATE SET row_data = EXCLUDED.row_data, archived_at = NOW()',
        v_schema, v_table.table_name, v_schema, v_table.table_name, v_schema, v_table.table_name)
      USING p_stream_id;
      GET DIAGNOSTICS v_rows = ROW_COUNT;
    ELSE
      EXECUTE format(
        'DELETE FROM %I.%I t
         WHERE t.id = $1
           AND NOT EXISTS (
             SELECT 1 FROM %I.wh_perspective_row_hold h
             WHERE h.table_name = %L AND h.row_id = t.id AND h.hold_until > NOW())',
        v_schema, v_table.table_name, v_schema, v_table.table_name)
      USING p_stream_id;
      GET DIAGNOSTICS v_rows = ROW_COUNT;
      IF v_rows > 0 THEN
        -- The companions a row eviction removes; the live cursors are already parked, so their parked rows go too.
        PERFORM __SCHEMA__._wh_evict_perspective_row_companions(v_table.table_name, ARRAY[p_stream_id]);
        DELETE FROM __SCHEMA__.wh_event_archive_cursors pc
        WHERE pc.stream_id = p_stream_id
          AND pc.perspective_name = ANY(v_table.perspective_names);
      END IF;
    END IF;
    v_total := v_total + v_rows;
  END LOOP;

  RETURN v_total;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_dispose_archived_stream_rows(UUID) IS
  '299 (#1739): drops or archives a stream''s rows in each perspective table whose perspectives declare Drop or Archive '
  '(wh_settings archived_stream_rows; the least destructive declared policy wins per table; an active row hold keeps the '
  'row). Called by wh_archive_stream for a whole-stream archive. Returns the rows dropped or moved.';

SELECT __SCHEMA__.drop_all_overloads('_wh_restore_archived_stream_rows');

-- Puts each archived row of the stream back in its table (jsonb_populate_record over the table's current shape) and
-- removes the archived copies. A row already in the table (written since the archive) is kept; a row whose table no
-- longer exists is discarded. Called by wh_restore_archived_stream and _wh_start_new_generations. Returns the rows put
-- back.
-- <docs>fundamentals/events/archive-store#perspective-rows</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:Archive_MovesTheRowBesideTheEvents_AndARestoreBringsItBackExactlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:Archive_ARowWrittenSinceTheArchive_IsKeptByTheRestore_AndTheArchivedCopyGoesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:Archive_ARowWhoseTableIsGoneByTheRestore_IsDiscarded_AndTheRestoreStillRunsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:Archive_ANewGeneration_BringsTheArchivedRowBackAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchivedStreamRowsTests.cs:Archive_OnADapperMigratedDatabase_MovesTheRow_AndARestoreBringsItBackAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_restore_archived_stream_rows(p_stream_id UUID)
RETURNS INTEGER AS $$
DECLARE
  v_schema TEXT := replace('__SCHEMA__', '"', '');
  v_row RECORD;
  v_rows INTEGER;
  v_total INTEGER := 0;
BEGIN
  FOR v_row IN
    DELETE FROM __SCHEMA__.wh_event_archive_rows ar
    WHERE ar.stream_id = p_stream_id
    RETURNING ar.table_name, ar.row_data
  LOOP
    CONTINUE WHEN to_regclass(format('%I.%I', v_schema, v_row.table_name)) IS NULL;
    EXECUTE format(
      'INSERT INTO %I.%I SELECT (jsonb_populate_record(NULL::%I.%I, $1)).* ON CONFLICT DO NOTHING',
      v_schema, v_row.table_name, v_schema, v_row.table_name)
    USING v_row.row_data;
    GET DIAGNOSTICS v_rows = ROW_COUNT;
    v_total := v_total + v_rows;
  END LOOP;

  RETURN v_total;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_restore_archived_stream_rows(UUID) IS
  '299 (#1739): puts a stream''s archived perspective rows back in their tables and removes the archived copies; a row '
  'written to the table since is kept, and a row whose table no longer exists is discarded. Returns the rows put back.';

-- The read contracts as 898 defined them: every row of the store, no lives view. The lives views go first, then each
-- contract is defined again in its earlier form.
DO $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_contract RECORD;
BEGIN
  FOR v_contract IN SELECT rc.contract_name FROM __SCHEMA__.wh_read_contracts rc LOOP
    EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, __SCHEMA__._wh_read_contract_lives_view(v_contract.contract_name));
  END LOOP;
END $$;
SELECT __SCHEMA__.drop_all_overloads('_wh_read_contract_lives_view');

SELECT __SCHEMA__.drop_all_overloads('_wh_define_write_through_view');

-- The write-through read view as 898 defined it: every record of the store, written by id.
-- <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorSqlTests.cs:WritesThroughTheView_ReachTheTable_AndShareTheirVectorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLivesStandDownTests.cs:WithItsLossyRollbackAllowed_TheReleaseBeforeLives_Rolls1350Back_KeysEachTableByIdAgain_AndServesAsync</tests>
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


SELECT __SCHEMA__.drop_all_overloads('wh_define_read_contract');

-- The read contract as 898 defined it: every row of the store, no lives view.
-- <docs>fundamentals/perspectives/read-contract</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:AColumnAddedToTheStore_IsReadThroughTheContract_AndAnUnchangedOneIsNotRecreatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLivesStandDownTests.cs:WithItsLossyRollbackAllowed_TheReleaseBeforeLives_Rolls1350Back_KeysEachTableByIdAgain_AndServesAsync</tests>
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


SELECT __SCHEMA__.drop_all_overloads('wh_drop_read_contract');

-- The contract's drop as 898 defined it: the contract and its alias, with no lives view to drop.
-- <docs>fundamentals/perspectives/read-contract#rebuilds</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:AnEarlierReleasesSwapOfTheContractName_IsRefused_AndASwapOfTheStore_KeepsTheContractAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLivesStandDownTests.cs:WithItsLossyRollbackAllowed_TheReleaseBeforeLives_Rolls1350Back_KeysEachTableByIdAgain_AndServesAsync</tests>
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


SELECT __SCHEMA__.wh_define_read_contract(rc.store_name) FROM __SCHEMA__.wh_read_contracts rc ORDER BY rc.store_name;

SELECT __SCHEMA__.drop_all_overloads('reap_perspective_row_caps');

-- The row cap reap as 445 defined it: every record ranked.
-- <docs>fundamentals/perspectives/row-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowCapSqlTests.cs:Cap_KeepsNewestPerScope_AndEvictsTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLivesStandDownTests.cs:WithItsLossyRollbackAllowed_TheReleaseBeforeLives_Rolls1350Back_KeysEachTableByIdAgain_AndServesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.reap_perspective_row_caps(p_batch_size INTEGER DEFAULT 5000)
RETURNS TABLE(task TEXT, rows_affected INTEGER, duration_ms DOUBLE PRECISION, status TEXT) AS $$
DECLARE
  v_start      TIMESTAMPTZ := clock_timestamp();
  v_rows       INTEGER := 0;
  v_deleted    INTEGER := 0;
  v_debug_mode BOOLEAN := FALSE;
  v_reg        RECORD;
  v_partition  TEXT;
  v_pending    INTEGER := 0;
  v_victims    UUID[];
BEGIN
  SELECT COALESCE(
    (SELECT setting_value::BOOLEAN FROM __SCHEMA__.wh_settings WHERE setting_key = 'debug_mode'), FALSE)
    INTO v_debug_mode;

  IF v_debug_mode THEN
    RETURN QUERY SELECT
      'reap_perspective_row_caps'::TEXT, 0,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
      'skipped (debug_mode=true)'::TEXT;
    RETURN;
  END IF;

  FOR v_reg IN
    SELECT table_name, row_cap_per_scope, row_cap_scope_key
    FROM __SCHEMA__.wh_perspective_registry
    WHERE row_retention_enrolled AND retention_enforcement_acknowledged AND row_cap_per_scope IS NOT NULL
  LOOP
    CONTINUE WHEN NOT EXISTS (
      SELECT 1 FROM information_schema.tables
      WHERE table_schema = replace('__SCHEMA__', '"', '') AND table_name = v_reg.table_name);

    -- 445 (#2330): the partition through the one helper, so a per-property cap partitions by the model property.
    v_partition := __SCHEMA__._wh_row_cap_partition(v_reg.row_cap_scope_key);

    EXECUTE format(
      'WITH del AS (
         DELETE FROM %I.%I WHERE id IN (
           SELECT id FROM (
             SELECT id, ROW_NUMBER() OVER (PARTITION BY %s ORDER BY updated_at DESC) AS rn
             FROM %I.%I
           ) ranked WHERE ranked.rn > $1
           LIMIT $2)
         AND NOT EXISTS (
           SELECT 1 FROM %I.wh_perspective_row_hold h
           WHERE h.table_name = %L AND h.row_id = id AND h.hold_until > NOW())
         RETURNING id),
       journaled AS (
         INSERT INTO %I.wh_row_eviction_journal (table_name, row_id)
         SELECT %L, id FROM del
         ON CONFLICT (table_name, row_id) DO NOTHING)
       SELECT ARRAY(SELECT id FROM del)',
      replace('__SCHEMA__', '"', ''), v_reg.table_name, v_partition, replace('__SCHEMA__', '"', ''), v_reg.table_name,
      replace('__SCHEMA__', '"', ''), v_reg.table_name,
      replace('__SCHEMA__', '"', ''), v_reg.table_name)
    INTO v_victims
    USING v_reg.row_cap_per_scope, p_batch_size;

    -- 1483: counted from the rows deleted, and their cursors and all but their latest
    -- snapshots go with them.
    v_deleted := cardinality(v_victims);
    v_rows := v_rows + v_deleted;
    PERFORM __SCHEMA__._wh_evict_perspective_row_companions(v_reg.table_name, v_victims);
    IF v_deleted >= p_batch_size THEN
      v_pending := v_pending + 1;
    END IF;
  END LOOP;

  RETURN QUERY SELECT
    'reap_perspective_row_caps'::TEXT,
    v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE WHEN v_pending > 0
      THEN format('ok (draining: %s perspective(s) hit the batch bound)', v_pending)
      ELSE 'ok' END::TEXT;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.reap_perspective_row_caps(INTEGER) IS
  'Evicts rows ranked beyond a perspective''s per-scope cap, ordered by business time. Gated on '
  'retention_enforcement_acknowledged (a declared cap REPORTS before it removes) and batched so a '
  'first sweep over a large backlog drains across cycles. Holds honored; victims journaled; their '
  'cursors and all but their latest snapshots removed with them. '
  'Issue #2330: partitions through _wh_row_cap_partition, so a cap can be per model property.';

COMMENT ON FUNCTION __SCHEMA__.reap_perspective_row_caps(INTEGER) IS
  'Evicts rows ranked beyond a perspective''s per-scope cap, ordered by business time. Gated on '
  'retention_enforcement_acknowledged (a declared cap REPORTS before it removes) and batched so a '
  'first sweep over a large backlog drains across cycles. Holds honored; victims journaled; their '
  'cursors and all but their latest snapshots removed with them. '
  'Issue #2330: partitions through _wh_row_cap_partition, so a cap can be per model property.';
