-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1600_StorageChangesAreCheckpointedAndDeduplicated.sql
-- Date: 2026-12-20
-- Description: The storage change reader keeps each source's position and the provider ids of the changes it dispatched
--              in the service's database (#3241), so a restart, or another instance taking the source over, resumes where
--              the last reader left, and a change a provider delivers again is not dispatched again.
--
--                wh_storage_change_cursors      new: one row per source, its saved position.
--                wh_storage_change_dispatched   new: one row per dispatched change, by source and provider id, kept for
--                                 the deduplication window and then forgotten.
--                wh_read_storage_change_cursor, wh_save_storage_change_cursor, wh_find_dispatched_storage_changes,
--                wh_mark_storage_change_dispatched, wh_forget_dispatched_storage_changes  new: the ledger's reads and
--                                 writes, one statement each.
--
--              Cost: written by the one instance that holds a source's reader lock, one row per dispatched change and one
--              position per read; never on the claim, inbox or commit path. A lookup is by primary key; the forget is by
--              wh_storage_change_dispatched_age_idx, at most once an hour per source.
--
--              Rolling deploys: new tables and functions; an instance on an earlier release reads no storage changes and
--              never touches them.
--
--              Number 1600: the range above the one reserved for the parallel round (1550 to 1569).
--
-- Reversal: reversible (the down file drops the functions and the tables, and with them the saved positions: each
--           source is then read again from its beginning)
-- Dependencies: 000 (drop_all_overloads)
-- Objects: wh_storage_change_cursors, wh_storage_change_dispatched, wh_storage_change_dispatched_age_idx,
--          wh_read_storage_change_cursor, wh_save_storage_change_cursor, wh_find_dispatched_storage_changes,
--          wh_mark_storage_change_dispatched, wh_forget_dispatched_storage_changes
-- Constants: none.

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_storage_change_cursors (
  source_name TEXT PRIMARY KEY,
  position TEXT NOT NULL,
  saved_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

COMMENT ON TABLE __SCHEMA__.wh_storage_change_cursors IS
'1600 (#3241): the position each storage change source is read from next, saved by the instance that holds its reader lock after each read, so a restart or a takeover resumes there.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_storage_change_dispatched (
  source_name TEXT NOT NULL,
  provider_event_id TEXT NOT NULL,
  dispatched_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (source_name, provider_event_id)
);

COMMENT ON TABLE __SCHEMA__.wh_storage_change_dispatched IS
'1600 (#3241): the provider ids of the storage changes dispatched from each source, so a change delivered again is not dispatched again; forgotten once older than the deduplication window.';

CREATE INDEX IF NOT EXISTS wh_storage_change_dispatched_age_idx
  ON __SCHEMA__.wh_storage_change_dispatched (source_name, dispatched_at);

-- <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs:Cursor_IsSavedPerSource_AndReplacedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_read_storage_change_cursor(p_source TEXT)
RETURNS TEXT AS $$
  SELECT c.position FROM __SCHEMA__.wh_storage_change_cursors c WHERE c.source_name = p_source;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_read_storage_change_cursor(TEXT) IS
'1600 (#3241): the saved position of a storage change source, or NULL when none was saved.';

-- <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs:Cursor_IsSavedPerSource_AndReplacedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_save_storage_change_cursor(p_source TEXT, p_position TEXT)
RETURNS VOID AS $$
  INSERT INTO __SCHEMA__.wh_storage_change_cursors (source_name, position, saved_at)
  VALUES (p_source, p_position, now())
  ON CONFLICT (source_name) DO UPDATE SET position = EXCLUDED.position, saved_at = EXCLUDED.saved_at;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_save_storage_change_cursor(TEXT, TEXT) IS
'1600 (#3241): saves a storage change source''s position, replacing the one saved.';

-- <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs:Dispatched_IsFoundPerSource_AndForgottenBeforeTheCutoffAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_find_dispatched_storage_changes(p_source TEXT, p_provider_event_ids TEXT[])
RETURNS SETOF TEXT AS $$
  SELECT d.provider_event_id
  FROM __SCHEMA__.wh_storage_change_dispatched d
  WHERE d.source_name = p_source AND d.provider_event_id = ANY(p_provider_event_ids);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_find_dispatched_storage_changes(TEXT, TEXT[]) IS
'1600 (#3241): which of the given provider ids were dispatched from a storage change source and are still remembered.';

-- <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs:Dispatched_IsFoundPerSource_AndForgottenBeforeTheCutoffAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_mark_storage_change_dispatched(p_source TEXT, p_provider_event_id TEXT, p_dispatched_at TIMESTAMPTZ)
RETURNS VOID AS $$
  INSERT INTO __SCHEMA__.wh_storage_change_dispatched (source_name, provider_event_id, dispatched_at)
  VALUES (p_source, p_provider_event_id, p_dispatched_at)
  ON CONFLICT (source_name, provider_event_id) DO UPDATE SET dispatched_at = EXCLUDED.dispatched_at;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_mark_storage_change_dispatched(TEXT, TEXT, TIMESTAMPTZ) IS
'1600 (#3241): records that a storage change was dispatched from a source; marking it again moves its time.';

-- <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs:Dispatched_IsFoundPerSource_AndForgottenBeforeTheCutoffAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_forget_dispatched_storage_changes(p_source TEXT, p_before TIMESTAMPTZ)
RETURNS INTEGER AS $$
  WITH forgotten AS (
    DELETE FROM __SCHEMA__.wh_storage_change_dispatched d
    WHERE d.source_name = p_source AND d.dispatched_at < p_before
    RETURNING 1
  )
  SELECT count(*)::integer FROM forgotten;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_forget_dispatched_storage_changes(TEXT, TIMESTAMPTZ) IS
'1600 (#3241): forgets the storage changes of a source dispatched before the cutoff (the deduplication window), and returns how many.';
