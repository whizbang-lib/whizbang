-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1600_StorageChangesAreCheckpointedAndDeduplicated.sql (#3241): drops the storage change ledger's
-- functions and tables. Each source is read again from its beginning on the next start, and a change dispatched before is
-- dispatched again.
-- Objects: wh_storage_change_cursors, wh_storage_change_dispatched, wh_storage_change_dispatched_age_idx,
--          wh_read_storage_change_cursor, wh_save_storage_change_cursor, wh_find_dispatched_storage_changes,
--          wh_mark_storage_change_dispatched, wh_forget_dispatched_storage_changes

SELECT __SCHEMA__.drop_all_overloads('wh_read_storage_change_cursor');
SELECT __SCHEMA__.drop_all_overloads('wh_save_storage_change_cursor');
SELECT __SCHEMA__.drop_all_overloads('wh_find_dispatched_storage_changes');
SELECT __SCHEMA__.drop_all_overloads('wh_mark_storage_change_dispatched');
SELECT __SCHEMA__.drop_all_overloads('wh_forget_dispatched_storage_changes');
DROP TABLE IF EXISTS __SCHEMA__.wh_storage_change_dispatched;
DROP TABLE IF EXISTS __SCHEMA__.wh_storage_change_cursors;
