-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1982_ARemovedCursorPutsItsPairBackInTheCoverageAudit.sql (#3496): a removed cursor lists nothing.
-- Objects: _wh_list_coverage_of_removed_cursors, _wh_recheck_coverage_of_cleared_cursors, wh_perspective_cursors_list_removed_trg, wh_perspective_cursors_cleared_trg

DROP TRIGGER IF EXISTS wh_perspective_cursors_list_removed_trg ON __SCHEMA__.wh_perspective_cursors;
DROP TRIGGER IF EXISTS wh_perspective_cursors_cleared_trg ON __SCHEMA__.wh_perspective_cursors;
SELECT __SCHEMA__.drop_all_overloads('_wh_list_coverage_of_removed_cursors');
SELECT __SCHEMA__.drop_all_overloads('_wh_recheck_coverage_of_cleared_cursors');
