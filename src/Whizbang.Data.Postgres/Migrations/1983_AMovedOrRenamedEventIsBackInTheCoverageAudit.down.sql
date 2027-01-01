-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1983_AMovedOrRenamedEventIsBackInTheCoverageAudit.sql (#3496): a moved or renamed event lists nothing.
-- Objects: _wh_list_coverage_of_moved_event, _wh_recheck_coverage_of_renamed_events, wh_event_store_lists_moved_coverage_trg, wh_event_store_rechecks_renamed_coverage_trg

DROP TRIGGER IF EXISTS wh_event_store_lists_moved_coverage_trg ON __SCHEMA__.wh_event_store;
DROP TRIGGER IF EXISTS wh_event_store_rechecks_renamed_coverage_trg ON __SCHEMA__.wh_event_store;
SELECT __SCHEMA__.drop_all_overloads('_wh_list_coverage_of_moved_event');
SELECT __SCHEMA__.drop_all_overloads('_wh_recheck_coverage_of_renamed_events');
