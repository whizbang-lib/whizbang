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
--              Cost: nothing on a write path. A store reads the latch on a write that moves a record between lives until
--              it is open, then never again; the fleet is read once a maintenance cycle, by the gate.
--
-- Reversal: reversible (the down file drops the functions, the two tables and the latch)
-- Dependencies: 316 (wh_live_instance_ids), 105 (wh_settings)
-- Objects: wh_perspective_life_keys, wh_soft_delete_backfills, _wh_perspective_lives_in_force, wh_open_perspective_lives_gate,
--          _wh_dispose_archived_stream_rows, _wh_restore_archived_stream_rows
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
