-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1350_APerspectiveRecordHasLives.sql (#3063): drops the perspective lives gate, its latch and the two
-- tables. A perspective table already swapped to (id, deleted_id) keeps its key; an earlier release cannot write it.
-- Objects: wh_perspective_life_keys, wh_soft_delete_backfills, _wh_perspective_lives_in_force, wh_open_perspective_lives_gate,
--          _wh_dispose_archived_stream_rows, _wh_restore_archived_stream_rows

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
