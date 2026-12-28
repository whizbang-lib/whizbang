-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1780_AKeptPerspectiveTableHasATimeLimit.sql
-- Date: 2026-12-27
-- Description: What a blue-green swap kept, and until when (#3358).
--
--              A blue-green rebuild keeps the table it replaced, renamed with the suffix _bg_old, as the way back. Only the
--              next rebuild of the same perspective removed it, so a perspective not rebuilt again kept a full copy of its
--              old table for good, and nothing said so. Each kept table is recorded here, by the swap in its own
--              transaction, and maintenance drops it once its retention has passed
--              (Whizbang:Workers:Maintenance:KeptPerspectiveTableRetention).
--
--                table_oid     the table's identity: a record speaks of that table only, never of another that took its name.
--                kept_at       when its swap kept it; for a table no swap recorded (from before this migration, or from an
--                              instance still on the release before), when maintenance first found it.
--                recorded_by   swap, or maintenance for a table found.
--                proven        the swap made it: recorded by the swap, or found with the names only the swap gives. Only a
--                              proven table is ever dropped.
--                note          why it is not proven.
--                drop_after    kept_at and the retention in force, for a reader; NULL for one never dropped.
--
--              Rolling deploys: an instance of an earlier release neither reads nor writes the table. A swap it makes is
--              found by maintenance, as one from before is.
--
--              Cost: one row per swap, and one read of pg_class per maintenance cycle.
--
-- Reversal: reversible (the down file drops the table; the kept tables themselves stay)
-- Dependencies: none
-- Objects: wh_kept_perspective_tables
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_kept_perspective_tables (
  table_name  TEXT        NOT NULL PRIMARY KEY,
  table_oid   OID         NOT NULL,
  live_table  TEXT,
  kept_at     TIMESTAMPTZ NOT NULL,
  recorded_by TEXT        NOT NULL,
  proven      BOOLEAN     NOT NULL,
  note        TEXT,
  drop_after  TIMESTAMPTZ
);

COMMENT ON TABLE __SCHEMA__.wh_kept_perspective_tables IS
  '1780 (#3358): the tables blue-green rebuilds replaced and kept, each by its identity (table_oid), since when, and until '
  'when (drop_after). Maintenance drops a proven one past its retention; one not proven to be a swap''s own is never dropped.';
