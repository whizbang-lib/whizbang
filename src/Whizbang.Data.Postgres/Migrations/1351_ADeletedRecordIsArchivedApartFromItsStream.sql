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
--              Cost: nothing on a write path. The mover runs once a maintenance cycle, only for tables kept under
--              ArchiveSeparately; the archive is read by a stream's own key.
--
-- Reversal: reversible (the down file puts every archived deleted record back in its table, where the release before
--           keeps it until the stream is archived, then drops the function and the table).
-- Dependencies: 1350 (perspective lives), 111 (wh_perspective_row_hold)
-- Objects: wh_perspective_archived_lives, wh_archive_deleted_lives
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

SELECT __SCHEMA__.drop_all_overloads('wh_archive_deleted_lives');

-- Moves at most p_limit deleted records of p_table (a perspective store in this schema) whose deleted_at is older than
-- p_older_than into wh_perspective_archived_lives, and returns how many moved. A table with no life columns, or none at
-- all, moves nothing. One statement: a record is either in its table or in the archive, never both and never neither; a
-- copy already archived (a record a crash left in both) is kept and the table's copy goes.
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

  EXECUTE format(
    'WITH due AS (
       SELECT t.id, t.deleted_id FROM %I.%I t
       WHERE t.deleted_id <> %L::uuid
         AND t.deleted_at < NOW() - $1
         AND NOT EXISTS (
           SELECT 1 FROM %I.wh_perspective_row_hold h
           WHERE h.table_name = %L AND h.row_id = t.id AND h.hold_until > NOW())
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
    v_schema, p_table, __EMPTY_UUID__, v_schema, p_table, v_schema, p_table, v_schema, p_table)
  INTO v_moved
  USING p_older_than, p_limit;

  RETURN v_moved;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_archive_deleted_lives(TEXT, INTERVAL, INTEGER) IS
  'Issue #3063: moves at most p_limit deleted records of a perspective table, deleted longer ago than p_older_than, into '
  'wh_perspective_archived_lives in one statement; never a live record, never one under an active row hold. Returns the '
  'records moved.';
