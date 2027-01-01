-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1950_ASqueezedTablesIndexesAreChecked.sql
-- Date: 2026-12-31
-- Description: What the framework knows about the indexes of the tables it rewrites (#3442).
--
--              ADD COLUMN ... DEFAULT <constant> does not write the value into the rows already there; PostgreSQL keeps it
--              in the catalog (pg_attribute.atthasmissing). A pg_squeeze run that copies such rows as they are builds
--              their index entries with an empty value, so a lookup by the full key misses them and an upsert stores a
--              second row beside the first. The framework now makes each table safe before a squeeze, reads its indexes
--              after one, and repairs the indexes an earlier squeeze left with blank entries.
--
--              wh_index_checks: the index files found sound, by the file number PostgreSQL gives an index each time it is
--              written anew, so an index is read once after each rewrite rather than on every maintenance cycle.
--              wh_squeeze_stops: the tables a squeeze damaged although they had been made safe; the framework squeezes
--              none of them again until an operator deletes the row.
--
--              Cost: one row per rewritten index that reads such a column, written once per rewrite; normally no stops.
--              Never read or written on the hot path.
--
-- Reversal: reversible (the down file drops both tables; an earlier release reads neither)
-- Dependencies: none
-- Objects: wh_index_checks, wh_squeeze_stops

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_index_checks (
  index_name TEXT PRIMARY KEY,
  table_name TEXT NOT NULL,
  filenode BIGINT NOT NULL,
  checked_at TIMESTAMPTZ NOT NULL
);

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_squeeze_stops (
  table_name TEXT PRIMARY KEY,
  index_name TEXT NOT NULL,
  blank_entries BIGINT NOT NULL,
  stopped_at TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_index_checks IS
'1950 (#3442): the indexes found sound after a rewrite, by the file number they were found with. An index that reads a '
'column whose default PostgreSQL never wrote into the older rows is checked once for each new file.';

COMMENT ON TABLE __SCHEMA__.wh_squeeze_stops IS
'1950 (#3442): tables a pg_squeeze run left with blank index entries although they had been made safe first. The '
'framework does not squeeze them again; delete the row to allow it.';
