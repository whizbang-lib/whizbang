-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1351_ADeletedRecordIsArchivedApartFromItsStream.sql
-- Date: 2026-12-12
-- Description: A deleted record is archived apart from its stream (#3063). A perspective kept under
--              DeletedLivesRetention.ArchiveSeparately moves a soft-deleted record out of its table once it has been
--              deleted for the configured time, without waiting for the whole stream to be archived. The record is still
--              the stream's: a lens's IncludeDeleted no longer reads it (it is not in the table), the store reads it back
--              through its archive read, an undelete puts it back, and a purge removes it.
--
--                wh_perspective_archived_lives   (new) one row per archived deleted record, keyed by the stream, the
--                                 perspective table it left and its deleted_id; row_data is the record as it was
--                                 (to_jsonb of the row), which jsonb_populate_record puts back over the table's current
--                                 shape. No foreign key to wh_stream_lifecycle: a stream archived or purged whole is
--                                 answered by the stores, not by a cascade.
--                wh_archive_deleted_lives   moves at most p_limit deleted records of one table whose deleted_at is older
--                                 than p_older_than into the archive, in one statement (DELETE ... RETURNING feeding
--                                 INSERT ... ON CONFLICT DO NOTHING). Never a live record; a record under an active row
--                                 hold stays. The perspective-deleted-lives maintenance step calls it per table whose
--                                 model resolves to ArchiveSeparately, within a budget per cycle.
--
--                the stream's paths   a deleted record archived apart is still its stream's, so it follows the stream:
--                                 wh_purge_streams (last word 1175, copied whole) removes it with the stream's records
--                                 and counts it (purged_table wh_perspective_archived_lives); a whole-stream archive
--                                 (_wh_dispose_archived_stream_rows, last word 1350, copied whole) drops it under Drop,
--                                 under the same row hold, and under Archive takes it beside the stream's archived rows,
--                                 in wh_event_archive_rows.archived_lives (new, the archive's own rows as a JSON array), so
--                                 deleting the archive (wh_delete_stream_archive) or purging the stream (the cascade from
--                                 wh_stream_lifecycle) removes it with them; a restore or a new generation
--                                 (_wh_restore_archived_stream_rows, last word 1350, copied whole) puts it back where it
--                                 was, archived apart, never into the perspective table. A stream whose only records are
--                                 archived apart is archived with an empty array of rows.
--                _wh_archive_deleted_lives_statement   the mover's one statement, as text, so its plan can be read
--                                 (EXPLAIN): the scan of due records reads, oldest deletion first, the table's partial
--                                 index of its deleted records (<table>_deleted_at, (deleted_at) WHERE deleted_id is not
--                                 the live key), which the maintenance step builds concurrently before it scans a table,
--                                 so the scan never reads the live records however many the table holds.
--
--              Cost: nothing on a write path. The mover runs once a maintenance cycle, only for tables kept under
--              ArchiveSeparately; the archive is read by a stream's own key.
--
-- Reversal: reversible (the down file puts every archived deleted record back in its table, where the release before
--           keeps it until the stream is archived, and each one an archived stream took into its archived rows, beside
--           them as the release before keeps them; restores 1350's disposal and restore and 1175's purge; then drops the
--           functions, the column and the table).
-- Dependencies: 1350 (perspective lives, _wh_dispose_archived_stream_rows, _wh_restore_archived_stream_rows), 111
--               (wh_perspective_row_hold), 299 (wh_event_archive_rows), 1175 (wh_purge_streams)
-- Objects: wh_perspective_archived_lives, wh_archive_deleted_lives, _wh_archive_deleted_lives_statement,
--          wh_event_archive_rows.archived_lives, wh_purge_streams, _wh_dispose_archived_stream_rows,
--          _wh_restore_archived_stream_rows
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_perspective_archived_lives (
  stream_id UUID NOT NULL,
  table_name TEXT NOT NULL,
  deleted_id UUID NOT NULL,
  deleted_at TIMESTAMPTZ NOT NULL,
  row_data JSONB NOT NULL,
  archived_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  PRIMARY KEY (stream_id, table_name, deleted_id)
);

COMMENT ON TABLE __SCHEMA__.wh_perspective_archived_lives IS
  'Issue #3063: soft-deleted perspective records moved out of their table under DeletedLivesRetention.ArchiveSeparately. '
  'Keyed by the stream, the table and deleted_id; row_data is the record as it was. Read back by the store''s archive '
  'read, put back by an undelete, removed by a purge.';

SELECT __SCHEMA__.drop_all_overloads('_wh_archive_deleted_lives_statement');

-- The one statement wh_archive_deleted_lives executes for p_table in p_schema, with the window as $1 and the limit as $2.
-- Its scan of due records names the predicate of the table's partial index of deleted records (deleted_id is not the live
-- key) and reads them oldest deletion first, so once the index is built the scan reads it and never the live records.
-- <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheStep_BuildsThePartialIndexOfDeletedRecords_AndTheMoversScanReadsIt_NeverTheLiveRecordsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheMover_MovesOnlyDeletedRecordsOlderThanTheWindow_AndNeverALiveOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_archive_deleted_lives_statement(p_schema TEXT, p_table TEXT)
RETURNS TEXT AS $$
  SELECT format(
    'WITH due AS (
       SELECT t.id, t.deleted_id FROM %I.%I t
       WHERE t.deleted_id <> %L::uuid
         AND t.deleted_at < NOW() - $1
         AND NOT EXISTS (
           SELECT 1 FROM %I.wh_perspective_row_hold h
           WHERE h.table_name = %L AND h.row_id = t.id AND h.hold_until > NOW())
       ORDER BY t.deleted_at
       LIMIT $2
       FOR UPDATE SKIP LOCKED),
     moved AS (
       DELETE FROM %I.%I t USING due d
       WHERE t.id = d.id AND t.deleted_id = d.deleted_id
       RETURNING t.id, t.deleted_id, t.deleted_at, to_jsonb(t) AS row_data),
     stored AS (
       INSERT INTO %I.wh_perspective_archived_lives (stream_id, table_name, deleted_id, deleted_at, row_data)
       SELECT m.id, %L, m.deleted_id, m.deleted_at, m.row_data FROM moved m
       ON CONFLICT (stream_id, table_name, deleted_id) DO NOTHING)
     SELECT count(*)::integer FROM moved',
    p_schema, p_table, __EMPTY_UUID__, p_schema, p_table, p_schema, p_table, p_schema, p_table);
$$ LANGUAGE sql IMMUTABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_archive_deleted_lives_statement(TEXT, TEXT) IS
  'Issue #3063: the statement wh_archive_deleted_lives executes for a table ($1 the window, $2 the limit), as text, so '
  'its plan can be read; its scan reads the table''s partial index of deleted records, oldest deletion first.';

SELECT __SCHEMA__.drop_all_overloads('wh_archive_deleted_lives');

-- Moves at most p_limit deleted records of p_table (a perspective store in this schema) whose deleted_at is older than
-- p_older_than into wh_perspective_archived_lives, and returns how many moved. A table with no life columns, or none at
-- all, moves nothing. One statement: a record is either in its table or in the archive, never both and never neither; a
-- copy already archived (a record a crash left in both) is kept and the table's copy goes. The statement is
-- _wh_archive_deleted_lives_statement's.
-- <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheMover_MovesOnlyDeletedRecordsOlderThanTheWindow_AndNeverALiveOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheMover_MovesNoMoreThanItsLimit_AndARecordUnderAHoldStaysAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheMover_OfATableWithNoLives_OrNoTable_MovesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_archive_deleted_lives(p_table TEXT, p_older_than INTERVAL, p_limit INTEGER)
RETURNS INTEGER AS $$
DECLARE
  v_schema TEXT := replace('__SCHEMA__', '"', '');
  v_moved INTEGER;
BEGIN
  IF p_limit IS NULL OR p_limit <= 0
     OR to_regclass(format('%I.%I', v_schema, p_table)) IS NULL
     OR NOT EXISTS (
       SELECT 1 FROM pg_attribute a
       WHERE a.attrelid = to_regclass(format('%I.%I', v_schema, p_table))
         AND a.attname = 'deleted_id' AND NOT a.attisdropped) THEN
    RETURN 0;
  END IF;

  -- The statement is _wh_archive_deleted_lives_statement's, whose plan the tests read.
  EXECUTE __SCHEMA__._wh_archive_deleted_lives_statement(v_schema, p_table)
  INTO v_moved
  USING p_older_than, p_limit;

  RETURN v_moved;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_archive_deleted_lives(TEXT, INTERVAL, INTEGER) IS
  'Issue #3063: moves at most p_limit deleted records of a perspective table, deleted longer ago than p_older_than, into '
  'wh_perspective_archived_lives in one statement; never a live record, never one under an active row hold. Returns the '
  'records moved.';

-- ===========================================================================================
-- A deleted record archived apart follows its stream
-- ===========================================================================================

ALTER TABLE __SCHEMA__.wh_event_archive_rows ADD COLUMN IF NOT EXISTS archived_lives JSONB;

COMMENT ON COLUMN __SCHEMA__.wh_event_archive_rows.archived_lives IS
  '1351 (#3063): the stream''s deleted records that were archived apart from it (wh_perspective_archived_lives rows, '
  'to_jsonb, as an array) when the stream was archived whole; a restore puts them back there. NULL when there were none.';

SELECT __SCHEMA__.drop_all_overloads('_wh_dispose_archived_stream_rows');

-- The stream's row in each perspective table whose perspectives declare Drop or Archive (wh_settings
-- archived_stream_rows, one name=policy per line; a line that names no policy is ignored, so a hand edit never fails an
-- archive). Per table, the least destructive declared policy wins. A row under an active wh_perspective_row_hold stays.
-- Drop deletes the row with its companions (every snapshot but the latest, and the parked cursors of the model's
-- perspectives); Archive moves it into wh_event_archive_rows. Called by wh_archive_stream after the tombstone. Returns the
-- rows dropped or moved. 1351 (#3063): the stream's deleted records archived apart from it (wh_perspective_archived_lives)
-- go with its rows: Drop drops them, Archive takes them into the archived row's archived_lives; each counts as a row.
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStreamPathsSqlTests.cs:UnderDrop_AStreamArchivedWhole_DropsItsArchivedDeletedRecords_AndAHeldStreamKeepsThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStreamPathsSqlTests.cs:UnderArchive_AStreamArchivedWhole_TakesItsArchivedDeletedRecords_AndARestoreBringsThemBackArchivedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStreamPathsSqlTests.cs:UnderKeep_AStreamArchivedWhole_LeavesItsArchivedDeletedRecordsWhereTheyAreAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperArchivedLivesTests.cs:AStreamArchivedWhole_TakesItsArchivedRecords_AndItsRestoreBringsThemBackArchived_NotIntoTheTableAsync</tests>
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
  v_apart INTEGER;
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
      -- the object it always was; several as an array of them, which the restore reads either way. 1351: the deleted
      -- records archived apart from the stream go too, beside its rows (archived_lives), under the same hold; a stream
      -- whose only records are archived apart is archived with an empty array of rows.
      EXECUTE format(
        'WITH moved AS (
           DELETE FROM %I.%I t
           WHERE t.id = $1
             AND NOT EXISTS (
               SELECT 1 FROM %I.wh_perspective_row_hold h
               WHERE h.table_name = %L AND h.row_id = t.id AND h.hold_until > NOW())
           RETURNING to_jsonb(t) AS row_data),
         apart AS (
           DELETE FROM %I.wh_perspective_archived_lives a
           WHERE a.stream_id = $1 AND a.table_name = %L
             AND NOT EXISTS (
               SELECT 1 FROM %I.wh_perspective_row_hold h
               WHERE h.table_name = %L AND h.row_id = a.stream_id AND h.hold_until > NOW())
           RETURNING to_jsonb(a) AS life),
         stored AS (
           INSERT INTO %I.wh_event_archive_rows (stream_id, table_name, row_data, archived_lives)
           SELECT $1, %L,
                  CASE WHEN (SELECT count(*) FROM moved) = 1 THEN (SELECT m.row_data FROM moved m)
                       ELSE COALESCE((SELECT jsonb_agg(m.row_data) FROM moved m), ''[]''::jsonb) END,
                  (SELECT jsonb_agg(p.life) FROM apart p)
           WHERE EXISTS (SELECT 1 FROM moved) OR EXISTS (SELECT 1 FROM apart)
           ON CONFLICT (stream_id, table_name) DO UPDATE
             SET row_data = EXCLUDED.row_data, archived_lives = EXCLUDED.archived_lives, archived_at = NOW())
         SELECT ((SELECT count(*) FROM moved) + (SELECT count(*) FROM apart))::integer',
        v_schema, v_table.table_name, v_schema, v_table.table_name, v_schema, v_table.table_name,
        v_schema, v_table.table_name, v_schema, v_table.table_name)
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
      -- 1351 (#3063): the deleted records archived apart from the stream are dropped with it, under the same hold.
      DELETE FROM __SCHEMA__.wh_perspective_archived_lives a
      WHERE a.stream_id = p_stream_id AND a.table_name = v_table.table_name
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_perspective_row_hold h
          WHERE h.table_name = v_table.table_name AND h.row_id = p_stream_id AND h.hold_until > NOW());
      GET DIAGNOSTICS v_apart = ROW_COUNT;
      v_rows := v_rows + v_apart;
    END IF;
    v_total := v_total + v_rows;
  END LOOP;

  RETURN v_total;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_dispose_archived_stream_rows(UUID) IS
  '299 (#1739): drops or archives a stream''s rows in each perspective table whose perspectives declare Drop or Archive '
  '(wh_settings archived_stream_rows; the least destructive declared policy wins per table; an active row hold keeps the '
  'row). Called by wh_archive_stream for a whole-stream archive. Returns the rows dropped or moved. 1351 (#3063): the '
  'stream''s deleted records archived apart go with its rows: dropped, or kept in the archived row''s archived_lives.';

SELECT __SCHEMA__.drop_all_overloads('_wh_restore_archived_stream_rows');

-- Puts each archived row of the stream back in its table (jsonb_populate_record over the table's current shape) and
-- removes the archived copies. A row already in the table (written since the archive) is kept; a row whose table no
-- longer exists is discarded. Called by wh_restore_archived_stream and _wh_start_new_generations. Returns the rows put
-- back. 1351 (#3063): the deleted records the archive took from wh_perspective_archived_lives go back there, archived
-- apart as they were, never into the table; each counts as a row put back.
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStreamPathsSqlTests.cs:UnderArchive_AStreamArchivedWhole_TakesItsArchivedDeletedRecords_AndARestoreBringsThemBackArchivedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStreamPathsSqlTests.cs:UnderArchive_DeletingTheArchive_DeletesTheArchivedDeletedRecordsItTookAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperArchivedLivesTests.cs:AStreamArchivedWhole_TakesItsArchivedRecords_AndItsRestoreBringsThemBackArchived_NotIntoTheTableAsync</tests>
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
    RETURNING ar.table_name, ar.row_data, ar.archived_lives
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
    -- 1351 (#3063): the deleted records archived apart from the stream go back where they were, archived apart, never
    -- into the table.
    IF v_row.archived_lives IS NOT NULL THEN
      INSERT INTO __SCHEMA__.wh_perspective_archived_lives (stream_id, table_name, deleted_id, deleted_at, row_data, archived_at)
      SELECT r.stream_id, r.table_name, r.deleted_id, r.deleted_at, r.row_data, r.archived_at
      FROM jsonb_array_elements(v_row.archived_lives) AS l(value)
      CROSS JOIN LATERAL jsonb_populate_record(NULL::__SCHEMA__.wh_perspective_archived_lives, l.value) AS r
      ON CONFLICT (stream_id, table_name, deleted_id) DO NOTHING;
      GET DIAGNOSTICS v_rows = ROW_COUNT;
      v_total := v_total + v_rows;
    END IF;
  END LOOP;

  RETURN v_total;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_restore_archived_stream_rows(UUID) IS
  '299 (#1739): puts a stream''s archived perspective rows back in their tables and removes the archived copies; a row '
  'written to the table since is kept, and a row whose table no longer exists is discarded. Returns the rows put back. '
  '1351 (#3063): the deleted records the archive took from wh_perspective_archived_lives go back there.';

-- ===========================================================================================
-- wh_purge_streams: 1175's, copied whole with the 1351 delta (the streams' records archived apart).
-- ===========================================================================================

SELECT __SCHEMA__.drop_all_overloads('wh_purge_streams');

-- 1351 (#3063): and the streams' deleted records archived apart from them (wh_perspective_archived_lives).
-- 1175 (#2967): and keeps the position of each event this service wrote that it removes (wh_purged_event_positions).
-- <docs>operations/infrastructure/purging-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStreamPathsSqlTests.cs:APurge_RemovesTheStreamsArchivedDeletedRecords_AndADryRunOnlyCountsThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStreamPathsSqlTests.cs:UnderArchive_PurgingTheArchivedStream_RemovesTheArchivedDeletedRecordsItTookAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperArchivedLivesTests.cs:AnOperatorsPurge_RemovesTheStreamsArchivedRecordsAsync</tests>
-- <docs>resilience/stream-integrity#a-purged-event-keeps-its-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_ByPolicy_KeepsEachOwnEventsPosition_SoTheOriginStillPlacesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_KeepsNoPositionForAReceivedEvent_OrOneWithoutASequenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_AsADryRun_KeepsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServicePurgedStreamPositionsTests.cs:AConsumerHoldingEventsOfAStreamTheOriginPurgedByPolicy_PlacesThemAtTheOriginsPositionsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamPurgeTests.cs:Purge_RemovesEveryRowOfTheStreams_AndLeavesOthersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamPurgeTests.cs:DryRun_CountsWhatWouldGo_AndChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Purge_AnArchivedStream_TakesItsArchiveParkedCursorsAndTombstoneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_purge_streams(
  p_stream_ids UUID[],
  p_dry_run BOOLEAN,
  p_purge_id UUID,
  p_batch_index INTEGER,
  p_requested_by TEXT,
  p_reason TEXT
) RETURNS TABLE(purged_table TEXT, purged_rows BIGINT) AS $$
DECLARE
  v_ids UUID[];
  v_event_ids UUID[];
  v_message_ids UUID[];
  v_schema TEXT;
  v_table TEXT;
  v_n BIGINT;
  v_counts JSONB := '{}'::jsonb;
BEGIN
  -- The empty stream id is "no stream": purging it would reach every streamless row.
  IF __EMPTY_UUID__::uuid = ANY(p_stream_ids) THEN
    RAISE EXCEPTION 'wh_purge_streams: the empty stream id cannot be purged';
  END IF;

  SELECT COALESCE(array_agg(DISTINCT s), ARRAY[]::uuid[]) INTO v_ids FROM unnest(p_stream_ids) s;

  -- Ids the indirect tables are keyed by, read before anything is deleted.
  SELECT COALESCE(array_agg(es.event_id), ARRAY[]::uuid[]) INTO v_event_ids
  FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = ANY(v_ids);
  SELECT v_event_ids || COALESCE(array_agg(i.message_id), ARRAY[]::uuid[]) INTO v_message_ids
  FROM __SCHEMA__.wh_inbox i WHERE i.stream_id = ANY(v_ids);

  -- Work tables, in the canonical lock order.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_outbox o WHERE o.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_outbox o WHERE o.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_outbox'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Counted before the inbox delete that removes them by cascade.
  SELECT count(*) INTO v_n
  FROM __SCHEMA__.wh_inbox_state st
  JOIN __SCHEMA__.wh_inbox i ON i.message_id = st.message_id
  WHERE i.stream_id = ANY(v_ids);
  purged_table := 'wh_inbox_state'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_inbox i WHERE i.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_inbox i WHERE i.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_inbox'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_events pe WHERE pe.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_events pe WHERE pe.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_events'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_active_streams a WHERE a.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_active_streams a WHERE a.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_active_streams'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Deduplication entries of the stream's messages: its events and its inbox messages.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_message_deduplication d WHERE d.message_id = ANY(v_message_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_message_deduplication d WHERE d.message_id = ANY(v_message_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_message_deduplication'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Before the events: fk_perspective_cursors_event is ON DELETE RESTRICT.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_cursors c WHERE c.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_cursors c WHERE c.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_cursors'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_snapshots sn WHERE sn.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_snapshots sn WHERE sn.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_snapshots'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_applied pa WHERE pa.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_applied pa WHERE pa.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_applied'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Every perspective's row for the streams. The registry names the tables; one it names that does not
  -- exist yet is skipped. Going through regclass resolves this function's own schema whichever way the
  -- runner substituted it (see 105).
  SELECT n.nspname INTO v_schema
  FROM pg_catalog.pg_class c
  JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
  WHERE c.oid = '__SCHEMA__.wh_event_store'::regclass;

  FOR v_table IN
    SELECT DISTINCT r.table_name FROM __SCHEMA__.wh_perspective_registry r ORDER BY r.table_name
  LOOP
    CONTINUE WHEN to_regclass(format('%I.%I', v_schema, v_table)) IS NULL;
    IF p_dry_run THEN
      EXECUTE format('SELECT count(*) FROM %I.%I WHERE id = ANY($1)', v_schema, v_table) INTO v_n USING v_ids;
    ELSE
      EXECUTE format('DELETE FROM %I.%I WHERE id = ANY($1)', v_schema, v_table) USING v_ids;
      GET DIAGNOSTICS v_n = ROW_COUNT;
    END IF;
    purged_table := v_table; purged_rows := v_n; RETURN NEXT;
    v_counts := v_counts || jsonb_build_object(purged_table, v_n);
  END LOOP;

  -- 1351 (#3063): the streams' deleted records archived apart from them go with the records in their tables.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_archived_lives pal WHERE pal.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_archived_lives pal WHERE pal.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_archived_lives'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_row_hold h WHERE h.row_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_row_hold h WHERE h.row_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_row_hold'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_row_eviction_journal j WHERE j.row_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_row_eviction_journal j WHERE j.row_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_row_eviction_journal'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- 460 (#2363): the streams' counted events are carried, not removed from the digest: their buckets stay, carrying all
  -- of it, and the epochs record it as removed, so the service still answers what it received and the purge reads as
  -- nothing to another service. The buckets are the purged streams' tombstone, with their purge markers below; a
  -- redelivered event of a purged stream is refused at the inbox. A purge is the operator's decision, made in the
  -- operator's transaction, so it never waits for the seal. Before 460 the buckets were deleted, the covering epochs
  -- refolded and the generation bumped.
  IF NOT p_dry_run THEN
    PERFORM __SCHEMA__._wh_carry_cut(v_ids, NULL, NOW());
  END IF;
  purged_table := 'wh_stream_digests'; purged_rows := 0; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, 0);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_integrity_ledger il WHERE il.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_integrity_ledger il WHERE il.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_integrity_ledger'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = ANY(v_event_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = ANY(v_event_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_event_body'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_destruction_hold dh WHERE dh.event_id = ANY(v_event_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_event_destruction_hold dh WHERE dh.event_id = ANY(v_event_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_event_destruction_hold'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_lifecycle_completions lc WHERE lc.event_id = ANY(v_event_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_lifecycle_completions lc WHERE lc.event_id = ANY(v_event_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_lifecycle_completions'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_archive ea WHERE ea.stream_id = ANY(v_ids);
  ELSE
    -- 1175 (#2967): the delete keeps the position of each event written here that it removes.
    WITH gone AS (
      DELETE FROM __SCHEMA__.wh_event_archive ea WHERE ea.stream_id = ANY(v_ids)
      RETURNING ea.event_id, ea.stream_id, ea.commit_sequence, ea.scope, ea.event_type, ea.origin_service_id
    ),
    kept AS (
      INSERT INTO __SCHEMA__.wh_purged_event_positions (event_id, stream_id, commit_sequence, tenant_scope, event_type, purged_at)
      SELECT g.event_id, g.stream_id, g.commit_sequence, g.scope ->> 't', g.event_type::text, NOW()
      FROM gone g
      WHERE g.origin_service_id IS NULL AND g.commit_sequence IS NOT NULL
      ON CONFLICT (event_id) DO NOTHING
    )
    SELECT count(*) INTO v_n FROM gone;
  END IF;
  purged_table := 'wh_event_archive'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- 262 (#1736): the cursors a whole-stream archive parked for its restore; a purged stream is never restored.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_archive_cursors ac WHERE ac.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_event_archive_cursors ac WHERE ac.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_event_archive_cursors'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_apply_fold_watermarks fw WHERE fw.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_apply_fold_watermarks fw WHERE fw.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_apply_fold_watermarks'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = ANY(v_ids);
  ELSE
    -- 1175 (#2967): the delete keeps the position of each event written here that it removes: the stream's digest stays
    -- carried (460), so its consumers still count these events, and one that holds them without this service's position
    -- asks for it (wh_origin_positions_of answers it from here).
    WITH gone AS (
      DELETE FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = ANY(v_ids)
      RETURNING es.event_id, es.stream_id, es.commit_sequence, es.scope, es.event_type, es.origin_service_id
    ),
    kept AS (
      INSERT INTO __SCHEMA__.wh_purged_event_positions (event_id, stream_id, commit_sequence, tenant_scope, event_type, purged_at)
      SELECT g.event_id, g.stream_id, g.commit_sequence, g.scope ->> 't', g.event_type, NOW()
      FROM gone g
      WHERE g.origin_service_id IS NULL AND g.commit_sequence IS NOT NULL
      ON CONFLICT (event_id) DO NOTHING
    )
    SELECT count(*) INTO v_n FROM gone;
  END IF;
  purged_table := 'wh_event_store'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- 260 (#1732): the stream's lifecycle row goes with its events, after them, in the order the emit chain writes the
  -- two tables. A purged stream is gone, not archived: no row is left for an end-of-life sweep to act on.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_stream_lifecycle sl WHERE sl.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_stream_lifecycle sl WHERE sl.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_stream_lifecycle'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- A purged stream stays purged: mark it for every perspective, so a later event is skipped, not applied.
  v_n := COALESCE(array_length(v_ids, 1), 0);
  IF NOT p_dry_run THEN
    INSERT INTO __SCHEMA__.wh_stream_purge_markers (stream_id, perspective_name, purged_at, purge_event_id, purge_id)
    SELECT s, '*', NOW(), NULL, p_purge_id FROM unnest(v_ids) s
    ON CONFLICT (stream_id, perspective_name) DO UPDATE
      SET purged_at = EXCLUDED.purged_at, purge_event_id = NULL, purge_id = EXCLUDED.purge_id;

    INSERT INTO __SCHEMA__.wh_stream_purge_audit (purge_id, batch_index, requested_by, reason, stream_ids, row_counts)
    VALUES (p_purge_id, p_batch_index, p_requested_by, p_reason, v_ids, v_counts || jsonb_build_object('wh_stream_purge_markers', v_n))
    ON CONFLICT (purge_id, batch_index) DO NOTHING;
  END IF;
  purged_table := 'wh_stream_purge_markers'; purged_rows := v_n; RETURN NEXT;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_purge_streams IS
'1351 (#3063): and the streams'' deleted records archived apart from them (wh_perspective_archived_lives). 1175 (#2967): keeps the position of each event written here that it removes (wh_purged_event_positions). Operator stream purge (#1030): removes every row of the listed streams from this service''s store in the caller''s transaction, marks them purged for every perspective, and audits the batch. p_dry_run counts the same rows and changes nothing. Returns one row per table. 214: the refolded epoch range leaves out at-most-once events (flags & 32), which no epoch holds. 260: and the streams'' wh_stream_lifecycle rows (#1732). 262: and the cursors a whole-stream archive parked (#1736). 460 (#2363): carries the streams'' digests and keeps their buckets (reported as 0 rows), refolding and bumping nothing; never waits for the seal. 463: wh_receptor_processing is gone, so nothing of it is purged.';
