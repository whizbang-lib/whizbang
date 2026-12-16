-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1319_ARestoredEventsRemovalIsGivenBackWhereItsCutPutIt.sql (#3074): drops the give-back, the
-- check and its walk, the group sums, the findings and the rebuild queue, and the walk's settings. Rows it gave back stay
-- given back: each is what its group's carried parts name.
-- Objects: wh_removed_row_findings, wh_removed_rebuilds, _wh_removed_group_parts, wh_check_removed_row_group,
--          wh_check_removed_row_groups, wh_give_back_unreturned_removed; wh_settings rows removed_row_check_version and
--          removed_row_check_cursor
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_give_back_unreturned_removed');
SELECT __SCHEMA__.drop_all_overloads('wh_check_removed_row_groups');
SELECT __SCHEMA__.drop_all_overloads('wh_check_removed_row_group');
SELECT __SCHEMA__.drop_all_overloads('_wh_removed_group_parts');
DROP TABLE IF EXISTS __SCHEMA__.wh_removed_rebuilds;
DROP TABLE IF EXISTS __SCHEMA__.wh_removed_row_findings;
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key IN ('removed_row_check_version', 'removed_row_check_cursor');
