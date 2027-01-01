-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1007_TheFrameworkRemembersItsOwnVacuums.sql
-- Date: 2026-12-07
-- Description: When the framework last vacuumed each work table (#2914). Vacuum-on-acquisition leaves alone a work
--              table vacuumed within its window, and read when from pg_stat_user_tables.last_vacuum alone. Crash recovery
--              resets the cumulative statistics, last_vacuum with them, so after a crash every database on a server
--              vacuumed all its work tables again, at the same time. The framework now records each vacuum it runs here,
--              and the window is read from the later of the two, so a reset statistics view forgets nothing.
--
--              Cost: one row per work table, written once per vacuum the acquisition runs; never read or written on the
--              hot path.
--
-- Reversal: reversible (the down file drops the table; the next acquisition reads the statistics view alone again)
-- Dependencies: none
-- Objects: wh_work_table_vacuums

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_work_table_vacuums (
  table_name TEXT PRIMARY KEY,
  vacuumed_at TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_work_table_vacuums IS
'1007 (#2914): when the framework last vacuumed each work table, by table name. Vacuum-on-acquisition reads the later of '
'this and pg_stat_user_tables, so a crash that resets the statistics does not make every database vacuum its work '
'tables again.';
