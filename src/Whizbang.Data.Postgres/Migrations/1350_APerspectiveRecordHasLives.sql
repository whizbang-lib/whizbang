-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1350_APerspectiveRecordHasLives.sql
-- Date: 2026-12-12
-- Description: A perspective record has lives (#3063): soft delete is the framework's. A stream's records are keyed by the
--              stream and deleted_id, the id of the event whose Apply deleted the record; the live record holds
--              __EMPTY_UUID__. The perspective tables are the consumer's and are changed by the schema pass and the
--              stepped key migration, not here; this file adds what those steps record and read.
--
--                wh_perspective_life_keys   (new) each perspective table's key migration: the stage it reached
--                                 (1 columns added, 2 unique index on (id, deleted_id) built, 3 checks validated,
--                                 4 primary key swapped onto the index), when each was reached, and the last attempt
--                wh_soft_delete_backfills   (new) the tables whose model's [SoftDeleteMarker] has been backfilled, so the
--                                 one-time backfill never runs again
--                the marker       each heartbeat of this release writes perspective_lives_level 1 in the instance's
--                                 registry metadata (HeartbeatRequest.PERSPECTIVE_LIVES_LEVEL); a release before it
--                                 writes none
--                wh_open_perspective_lives_gate   latches wh_settings perspective_lives = 1 once at least one instance
--                                 is live (wh_live_instance_ids) and every live instance records level 1 or higher.
--                                 One-way. Until then a write that moves a record between lives is held, because an
--                                 earlier release would update a deleted record as if it were live, and no table's
--                                 primary key is swapped, because an earlier release's upsert names ON CONFLICT (id)
--                _wh_perspective_lives_in_force   the latch, one primary-key probe of wh_settings
--                the fresh database   a database no instance has registered in yet starts with the gate open
--                _wh_dispose_archived_stream_rows, _wh_restore_archived_stream_rows   last word 299, copied whole: a
--                                 stream archived whole takes every life of its records (they are kept until the stream is
--                                 archived), one record stored as the object it always was and several as an array of
--                                 them, and the restore puts back either form
--
--                the read contract   wh_define_read_contract (last word 898): a store with the life columns is read
--                                 through its contract as its live records, and <contract>__lives
--                                 (_wh_read_contract_lives_view) reads every record, read-only; wh_drop_read_contract
--                                 drops the lives view too; _wh_define_write_through_view (898) shows the live record,
--                                 inserts without the life columns and updates by (id, deleted_id)
--
--              Cost: nothing on a write path. A store reads the latch on a write that moves a record between lives until
--              it is open, then never again; the fleet is read once a maintenance cycle, by the gate.
--
-- Reversal: lossy (the down file deletes every deleted record and keys each perspective table by id again, so a release
--           before #3063 can write it; drops the functions, the two tables and the latch). Once lives are in force, the
--           ledger row _wh_record_perspective_lives writes makes a release before #3063 stand down at startup, as 1207
--           does for stream order rule 2, until it is started once with its lossy rollback allowed.
-- Dependencies: 316 (wh_live_instance_ids), 105 (wh_settings), 898 (the read contract)
-- Objects: wh_perspective_life_keys, wh_soft_delete_backfills, _wh_perspective_lives_in_force, wh_open_perspective_lives_gate,
--          _wh_dispose_archived_stream_rows, _wh_restore_archived_stream_rows, _wh_read_contract_lives_view,
--          _wh_define_write_through_view, wh_define_read_contract, wh_drop_read_contract, _wh_record_perspective_lives,
--          reap_perspective_row_caps
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_perspective_life_keys (
  table_name TEXT PRIMARY KEY,
  stage SMALLINT NOT NULL DEFAULT 0,
  columns_added_at TIMESTAMPTZ,
  index_built_at TIMESTAMPTZ,
  validated_at TIMESTAMPTZ,
  swapped_at TIMESTAMPTZ,
  attempts INTEGER NOT NULL DEFAULT 0,
  last_attempt_at TIMESTAMPTZ,
  last_error TEXT
);

COMMENT ON TABLE __SCHEMA__.wh_perspective_life_keys IS
  'Issue #3063: the key migration of each perspective table to (id, deleted_id): stage 1 columns added, 2 unique index '
  'built, 3 checks validated, 4 primary key swapped. Written by the perspective-life-keys maintenance step, one bounded '
  'step per table per cycle; it reads the catalog first, so a lost row only repeats a step that is already done.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_soft_delete_backfills (
  table_name TEXT PRIMARY KEY,
  marker TEXT NOT NULL,
  records BIGINT NOT NULL,
  backfilled_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

COMMENT ON TABLE __SCHEMA__.wh_soft_delete_backfills IS
  'Issue #3063: the perspective tables whose model''s [SoftDeleteMarker] was backfilled once: every live record whose '
  'marker said deleted moved aside as a deleted record. A table listed here is never backfilled again.';

-- A database no instance has registered in yet is one this release creates: no earlier release can be live in it, so
-- its gate starts open. A database an earlier release ran has its instances' rows, and the gate step opens it once none
-- of them is live. Re-running this file never latches a database that has instances.
INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
SELECT 'perspective_lives', '1', 'integer',
       'Migration 1350 (#3063): the database had no registered instance when it was migrated, so no earlier release can '
       'be live in it. One-way.',
       NOW(), '1350_APerspectiveRecordHasLives'
WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_service_instances)
ON CONFLICT (setting_key) DO NOTHING;

SELECT __SCHEMA__.drop_all_overloads('_wh_perspective_lives_in_force');
SELECT __SCHEMA__.drop_all_overloads('wh_open_perspective_lives_gate');

-- Whether every live instance keeps perspective lives: the latch wh_open_perspective_lives_gate writes.
-- <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:BeforeTheGateOpens_ADelete_IsHeld_AndLandsOnceItOpensAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_perspective_lives_in_force()
RETURNS BOOLEAN AS $$
  SELECT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_settings s
    WHERE s.setting_key = 'perspective_lives' AND s.setting_value = '1');
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_perspective_lives_in_force() IS
  'Issue #3063: whether every live instance keeps perspective lives (wh_settings perspective_lives = 1), so a record can '
  'move between lives and a table''s primary key can be swapped to (id, deleted_id).';

SELECT __SCHEMA__.drop_all_overloads('_wh_record_perspective_lives');

-- ── _wh_record_perspective_lives: lives as a change in the migration ledger (as 1207 records stream order rule 2) ──
-- One row of wh_schema_migrations, recorded as applied by the release that applied 1350, marked lossy, with a reverse
-- script that clears the latch. An instance of a release before #3063 sees a change a newer version applied that it
-- cannot make, so its startup gate stands it down, naming the row, instead of starting and failing its writes part way
-- (its upserts name ON CONFLICT (id), which no swapped table answers). With the platform's lossy rollback allowed, that
-- release reverses the row and 1350, whose reverse script deletes every deleted record and keys each perspective table
-- by id again, and serves. The name holds the latch's own time, so the row is written once whichever call records it.
-- Nothing is written when the ledger is missing (a pass run without tracking) or records no 1350.
-- <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLivesStandDownTests.cs:OnceLivesAreInForce_TheReleaseBeforeThem_StandsDown_NamingItself_TheReleaseThatKeepsThem_AndTheWaysOutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLivesStandDownTests.cs:TheGate_RecordsLivesOnce_WhicheverCallFindsThemInForceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_record_perspective_lives()
RETURNS BOOLEAN AS $$
DECLARE
  v_version INTEGER;
  v_since TIMESTAMPTZ;
  v_name TEXT;
BEGIN
  IF to_regclass('__SCHEMA__.wh_schema_migrations') IS NULL THEN
    RETURN FALSE;
  END IF;
  SELECT COALESCE(m.applied_version_id, m.version_id) INTO v_version
  FROM __SCHEMA__.wh_schema_migrations m
  WHERE m.file_name LIKE '1350\_%'
  ORDER BY m.file_name
  LIMIT 1;
  SELECT s.updated_at INTO v_since FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'perspective_lives';
  IF v_version IS NULL OR v_since IS NULL THEN
    RETURN FALSE;
  END IF;

  -- At most 200 characters (the ledger's name column). The '0000_' prefix sorts it first among the changes a release
  -- before it names, so its message always shows it; the gate appends who applied it.
  v_name := '0000_perspective records keep lives since ' || to_char(v_since AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI"Z"')
    || ': deploy the release that keeps them or newer, or start this image once with '
    || 'Whizbang:Startup:Platform:AllowLossyRollback=true';
  INSERT INTO __SCHEMA__.wh_schema_migrations
    (file_name, content_hash, version_id, applied_version_id, status, status_description, reversal, down_sql)
  VALUES (v_name, md5(v_name), v_version, v_version, 1,
          'Migration 1350 (#3063): perspective records keep lives; a release before them stands down at startup',
          'lossy',
          'DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = ''perspective_lives'';')
  ON CONFLICT (file_name) DO NOTHING;
  RETURN FOUND;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_record_perspective_lives() IS
  'Issue #3063: records perspective lives in wh_schema_migrations as a lossy change applied by the release that applied '
  '1350, whose name tells an operator what to do and whose reverse script clears the latch, so an instance of a release '
  'before it stands down at startup. Called by wh_open_perspective_lives_gate while lives are in force and unrecorded.';

-- Opens the gate once every live instance keeps perspective lives: at least one instance is live, and each live
-- instance's registry row says perspective_lives_level 1 or higher in its metadata (an earlier release writes none).
-- One-way. Returns 'opened' (this call), 'open' (already), 'open (n live instance(s) of an earlier release ...)' when an
-- earlier release started after the switch, or 'closed (n of m live instances keep perspective lives)'.
-- <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:AnEarlierReleasesTable_IsSteppedToTheLivesKey_WhileThatReleaseKeepsWritingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:BeforeTheGateOpens_ADelete_IsHeld_AndLandsOnceItOpensAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_open_perspective_lives_gate()
RETURNS TEXT AS $$
DECLARE
  v_live BIGINT;
  v_ready BIGINT;
  v_opened BOOLEAN;
BEGIN
  SELECT count(*),
         count(*) FILTER (WHERE jsonb_typeof(si.metadata -> 'perspective_lives_level') = 'number'
                            AND (si.metadata ->> 'perspective_lives_level')::NUMERIC >= 1)
    INTO v_live, v_ready
  FROM __SCHEMA__.wh_service_instances si
  WHERE si.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l);

  IF __SCHEMA__._wh_perspective_lives_in_force() THEN
    -- Recorded the first time lives are found in force, by the call that latched them or, for a database that started with
    -- them in force (1350), by the next call: one probe of the ledger while unrecorded, none after.
    IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_schema_migrations m
                   WHERE m.file_name LIKE '0000\_perspective records keep lives%') THEN
      PERFORM __SCHEMA__._wh_record_perspective_lives();
    END IF;
    RETURN CASE WHEN v_ready < v_live
                THEN 'open (' || (v_live - v_ready) || ' live instance(s) of an earlier release do not keep perspective lives)'
                ELSE 'open' END;
  END IF;

  IF v_live = 0 OR v_ready < v_live THEN
    RETURN 'closed (' || v_ready || ' of ' || v_live || ' live instances keep perspective lives)';
  END IF;

  WITH latched AS (
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES ('perspective_lives', '1', 'integer',
            'Migration 1350 (#3063): every live instance kept perspective lives when this was written, so a record can '
            'move between lives and a perspective table''s primary key can be swapped to (id, deleted_id). One-way.',
            NOW(), 'wh_open_perspective_lives_gate')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = '1', updated_at = NOW(), updated_by = EXCLUDED.updated_by
    WHERE __SCHEMA__.wh_settings.setting_value IS DISTINCT FROM '1'
    RETURNING 1
  )
  SELECT EXISTS (SELECT 1 FROM latched) INTO v_opened;

  -- Recorded in the same transaction as the latch, so neither is ever seen alone.
  IF v_opened THEN
    PERFORM __SCHEMA__._wh_record_perspective_lives();
  END IF;

  RETURN CASE WHEN v_opened THEN 'opened' ELSE 'open' END;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_open_perspective_lives_gate() IS
  'Issue #3063: latches wh_settings perspective_lives = 1 (one-way) once at least one instance is live and every live '
  'instance''s registry metadata says perspective_lives_level >= 1. Returns opened, open, open (n live instance(s) of an '
  'earlier release ...) or closed (n of m live instances keep perspective lives). Called by the perspective-lives-gate '
  'maintenance step.';

-- ===========================================================================================
-- A stream archived whole takes every life of its records
-- ===========================================================================================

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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs:ArchivingAStream_TakesEveryLife_AndARestoreBringsThemAllBackAsync</tests>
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
      -- 1350 (#3063): a stream's records are its lives (the live record and its deleted ones). One record is archived as
      -- the object it always was; several as an array of them, which the restore reads either way.
      EXECUTE format(
        'WITH moved AS (
           DELETE FROM %I.%I t
           WHERE t.id = $1
             AND NOT EXISTS (
               SELECT 1 FROM %I.wh_perspective_row_hold h
               WHERE h.table_name = %L AND h.row_id = t.id AND h.hold_until > NOW())
           RETURNING to_jsonb(t) AS row_data),
         stored AS (
           INSERT INTO %I.wh_event_archive_rows (stream_id, table_name, row_data)
           SELECT $1, %L, CASE WHEN count(*) = 1 THEN (array_agg(m.row_data))[1] ELSE jsonb_agg(m.row_data) END
           FROM moved m
           HAVING count(*) > 0
           ON CONFLICT (stream_id, table_name) DO UPDATE SET row_data = EXCLUDED.row_data, archived_at = NOW())
         SELECT count(*)::integer FROM moved',
        v_schema, v_table.table_name, v_schema, v_table.table_name, v_schema, v_table.table_name)
      INTO v_rows
      USING p_stream_id;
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
    -- 1350 (#3063): an array holds a stream's lives, each put back as it was.
    EXECUTE format(
      'INSERT INTO %I.%I SELECT (jsonb_populate_record(NULL::%I.%I, r.value)).* '
      'FROM jsonb_array_elements(CASE WHEN jsonb_typeof($1) = ''array'' THEN $1 ELSE jsonb_build_array($1) END) AS r(value) '
      'ON CONFLICT DO NOTHING',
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

-- ---------------------------------------------------------------------------------------------------------------------
-- The read contract shows the live record (#3063). A consumer reads a read model through its contract (898), and a stream
-- with deleted records holds several records in the store; the contract shows its live record only, the record a
-- lens reads by default. <contract>__lives reads every record of the store, live and deleted, and refuses writes: it is
-- the documented way to read deleted records in SQL (a lens reads them with IncludeDeleted or OnlyDeleted). A store with
-- no life columns has no lives view, and its contract reads every row as before.
--
-- An earlier release writes through the contract while the window is open (898): a view with a WHERE clause is still
-- automatically updatable, an insert that names no life column takes the live record's key from the column default,
-- and an update or delete through it reaches the live record only. Its write-through read view (a shared vector
-- model's alias) shows the live record, inserts without the life columns, and updates by (id, deleted_id), so it never
-- writes a deleted record or a record of every life of the stream.
-- ---------------------------------------------------------------------------------------------------------------------

SELECT __SCHEMA__.drop_all_overloads('_wh_read_contract_lives_view');

-- The name of a read contract's lives view: <contract>__lives, shortened with a digest within 63 bytes as the store's
-- name is.
-- <docs>fundamentals/perspectives/read-contract#deleted-records</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractLivesSqlTests.cs:TheContract_ReadsTheLiveRecordOnly_AndTheLivesView_ReadsEveryRecordAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_read_contract_lives_view(p_contract TEXT)
RETURNS TEXT
LANGUAGE sql IMMUTABLE AS $$
  SELECT CASE WHEN octet_length(p_contract) + 7 <= 63 THEN p_contract || '__lives'
              ELSE left(p_contract, 63 - 7 - 8 - 1) || '_' || left(encode(sha256(convert_to(p_contract, 'UTF8')), 'hex'), 8) || '__lives'
         END
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_read_contract_lives_view(TEXT) IS
  'Issue #3063: the name of a read contract''s lives view, which reads every record of the store, live and deleted.';

SELECT __SCHEMA__.drop_all_overloads('_wh_define_write_through_view');

-- (Re)defines a write-through view of a store (898), live records only once the store keeps lives: the view reads the
-- live record, an insert names no life column (so it is the live record), and an update finds its record by
-- (id, deleted_id), never every record of the stream.
-- <docs>fundamentals/perspectives/read-contract#deleted-records</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractLivesSqlTests.cs:AnEarlierReleaseWritingThroughItsReadView_WritesTheLiveRecord_AndNeverADeletedOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_define_write_through_view(p_store TEXT, p_view TEXT, p_function TEXT)
RETURNS VOID AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_store_oid OID := format('%I.%I', v_schema, p_store)::regclass::oid;
  v_lives BOOLEAN;
  v_columns TEXT;
  v_names TEXT;
  v_values TEXT;
  v_sql TEXT;
  v_tag TEXT;
BEGIN
  v_lives := EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = v_store_oid AND a.attname = 'deleted_id' AND NOT a.attisdropped);
  SELECT string_agg(
           CASE WHEN f.column_name IS NULL THEN format('t.%I', a.attname)
                ELSE format('COALESCE(t.%I, (SELECT v.vector FROM %I.%I v WHERE v.vector_hash = t.%I)) AS %I',
                       a.attname, v_schema, f.vector_table, a.attname || '_hash', a.attname) END,
           ', ' ORDER BY a.attnum),
         string_agg(format('%I', a.attname), ', ' ORDER BY a.attnum) FILTER (WHERE a.attname NOT IN ('deleted_id', 'deleted_at')),
         string_agg(format('NEW.%I', a.attname), ', ' ORDER BY a.attnum) FILTER (WHERE a.attname NOT IN ('deleted_id', 'deleted_at'))
    INTO v_columns, v_names, v_values
  FROM pg_attribute a
  LEFT JOIN __SCHEMA__.wh_shared_vector_fields f ON f.table_name = p_store AND f.column_name = a.attname
  WHERE a.attrelid = v_store_oid AND a.attnum > 0 AND NOT a.attisdropped;

  v_sql := format('SELECT %s FROM %I.%I t', v_columns, v_schema, p_store)
    || CASE WHEN v_lives THEN format(' WHERE t.deleted_id = %L::uuid', __EMPTY_UUID__) ELSE '' END;
  v_tag := 'whizbang:' || md5(v_sql || ':' || v_store_oid::text);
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
    UPDATE %I.%I SET (%s) = ROW(%s) WHERE id = OLD.id%s;
  END IF;
  RETURN NEW;
END $wb$ $fn$, v_schema, p_function, v_schema, p_store, v_names, v_values, v_schema, p_store, v_names, v_values,
    CASE WHEN v_lives THEN ' AND deleted_id = OLD.deleted_id' ELSE '' END);
  EXECUTE format('CREATE TRIGGER wh_write_through INSTEAD OF INSERT OR UPDATE ON %I.%I FOR EACH ROW EXECUTE FUNCTION %I.%I()',
    v_schema, p_view, v_schema, p_function);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_define_write_through_view(TEXT, TEXT, TEXT) IS
  'Issues #2773, #3063: (re)defines a write-through view of a store, live records only, reading each shared vector where it is.';

SELECT __SCHEMA__.drop_all_overloads('wh_define_read_contract');

-- (Re)defines the read contract of p_store and its alias (898), the contract reading the live record of each stream once
-- the store keeps lives, and the store's lives view (<contract>__lives, every record, read-only) beside it.
-- <docs>fundamentals/perspectives/read-contract#deleted-records</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractLivesSqlTests.cs:TheContract_ReadsTheLiveRecordOnly_AndTheLivesView_ReadsEveryRecordAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractLivesSqlTests.cs:TheLivesView_RefusesWrites_NamingItself_InEitherWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractLivesSqlTests.cs:AnEarlierReleaseWritingThroughTheOpenContract_WritesTheLiveRecord_AndNeverADeletedOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractLivesSqlTests.cs:AStoreWithoutLifeColumns_HasNoLivesView_AndItsContractReadsEveryRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractSqlTests.cs:AColumnAddedToTheStore_IsReadThroughTheContract_AndAnUnchangedOneIsNotRecreatedAsync</tests>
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
  v_lives_view TEXT;
  v_store_oid OID;
  v_kind "char";
  v_lives BOOLEAN;
  v_columns TEXT;
  v_joins TEXT;
  v_from TEXT;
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
  v_lives := EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = v_store_oid AND a.attname = 'deleted_id' AND NOT a.attisdropped);
  v_lives_view := __SCHEMA__._wh_read_contract_lives_view(v_contract);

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

  v_from := format('SELECT %s FROM %I.%I s%s', v_columns, v_schema, p_store, COALESCE(v_joins, ''));
  v_sql := v_from || CASE WHEN v_lives THEN format(' WHERE s.deleted_id = %L::uuid', __EMPTY_UUID__) ELSE '' END;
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

  -- The lives view: every record of the store, read-only in either window (no release before it writes it).
  IF NOT v_lives THEN
    EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_lives_view);
  ELSE
    v_tag := 'whizbang:' || md5(v_from || ':' || v_store_oid::text || ':lives');
    IF obj_description(to_regclass(format('%I.%I', v_schema, v_lives_view)), 'pg_class') IS DISTINCT FROM v_tag THEN
      EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, v_lives_view);
      EXECUTE format('CREATE VIEW %I.%I AS %s', v_schema, v_lives_view, v_from);
      EXECUTE format('COMMENT ON VIEW %I.%I IS %L', v_schema, v_lives_view, v_tag);
      EXECUTE format('CREATE TRIGGER wh_read_only INSTEAD OF INSERT OR UPDATE OR DELETE ON %I.%I '
        'FOR EACH ROW EXECUTE FUNCTION %I._wh_refuse_read_contract_write()', v_schema, v_lives_view, v_schema);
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
  'Issues #2773, #3063: (re)defines a read model''s contract (its live records), its lives view and its alias over its store.';

SELECT __SCHEMA__.drop_all_overloads('wh_drop_read_contract');

-- Drops the read contract of p_store, its lives view and its alias, before a rebuild's swap drops or renames the store;
-- the swap defines them again (wh_define_read_contract).
-- <docs>fundamentals/perspectives/read-contract#rebuilds</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractLivesSqlTests.cs:DroppingTheContract_DropsTheLivesView_AndDefiningItAgain_RestoresItAsync</tests>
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
  IF v_contract IS NOT NULL THEN
    EXECUTE format('DROP VIEW IF EXISTS %I.%I', v_schema, __SCHEMA__._wh_read_contract_lives_view(v_contract));
  END IF;
  IF v_contract IS NOT NULL
     AND (SELECT c.relkind FROM pg_class c WHERE c.oid = to_regclass(format('%I.%I', v_schema, v_contract))) = 'v' THEN
    EXECUTE format('DROP VIEW %I.%I', v_schema, v_contract);
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_drop_read_contract(TEXT) IS
  'Issues #2773, #3063: drops a read model''s contract view, its lives view and its alias before a rebuild swaps its store.';

SELECT __SCHEMA__.drop_all_overloads('reap_perspective_row_caps');

-- ---------------------------------------------------------------------------------------------------------------------
-- A row cap counts streams (#3063): reap_perspective_row_caps, last word 445, copied whole. A stream ranks once by its
-- live record (or its newest deleted one), so an old deleted record never evicts the stream whose live record is the
-- newest, and a stream evicted goes with every life.
-- <docs>fundamentals/perspectives/row-retention#deleted-records</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:CapReap_CountsStreams_ByTheirLiveRecord_AndEvictsEveryLifeOfAStreamItEvictsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:CapReap_RemovesTheEvictedRowsCursors_KeepsItsLatestSnapshot_LeavesTheRestAsync</tests>
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR REPLACE FUNCTION __SCHEMA__.reap_perspective_row_caps(p_batch_size INTEGER DEFAULT 5000)
RETURNS TABLE(task TEXT, rows_affected INTEGER, duration_ms DOUBLE PRECISION, status TEXT) AS $$
DECLARE
  v_ranked TEXT;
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
    -- 1350 (#3063): a cap counts streams. A table that keeps lives ranks one record per stream, its live record or, with
    -- none, its newest deleted one; a stream evicted goes with every life (DELETE ... WHERE id IN), as a wake folds them
    -- all again.
    v_ranked := CASE WHEN EXISTS (
                        SELECT 1 FROM pg_attribute a
                        WHERE a.attrelid = format('%I.%I', replace('__SCHEMA__', '"', ''), v_reg.table_name)::regclass
                          AND a.attname = 'deleted_id' AND NOT a.attisdropped)
                  THEN format('(SELECT DISTINCT ON (id) * FROM %I.%I ORDER BY id, (deleted_id = %L::uuid) DESC, updated_at DESC) s',
                         replace('__SCHEMA__', '"', ''), v_reg.table_name, __EMPTY_UUID__)
                  ELSE format('%I.%I', replace('__SCHEMA__', '"', ''), v_reg.table_name) END;

    EXECUTE format(
      'WITH del AS (
         DELETE FROM %I.%I WHERE id IN (
           SELECT id FROM (
             SELECT id, ROW_NUMBER() OVER (PARTITION BY %s ORDER BY updated_at DESC) AS rn
             FROM %s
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
      replace('__SCHEMA__', '"', ''), v_reg.table_name, v_partition, v_ranked,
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
