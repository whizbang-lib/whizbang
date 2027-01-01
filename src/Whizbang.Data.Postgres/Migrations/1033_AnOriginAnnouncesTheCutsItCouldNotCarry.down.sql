-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1033_AnOriginAnnouncesTheCutsItCouldNotCarry.sql (#2927): drops the announcement and backfill
-- functions, the table of uncarried cuts and the backfill's two settings. A release that announces calls the function,
-- logs the failure and announces nothing, so its consumers read the cut history as a surplus again, as before 1033.
-- Objects: wh_integrity_uncarried_cuts, wh_integrity_record_uncarried_cuts, wh_integrity_uncarried_cut_floors

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_uncarried_cut_floors');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_uncarried_cuts');
DROP TABLE IF EXISTS __SCHEMA__.wh_integrity_uncarried_cuts;
DELETE FROM __SCHEMA__.wh_settings
WHERE setting_key IN ('integrity_uncarried_cuts_backfill_version', 'integrity_uncarried_cuts_floor_unknown');
