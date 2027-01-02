-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1984_ARestoreOrARegistrationIsBackInTheCoverageAudit.sql (#3496): a restore, a lifted purge marker and a
-- changed registration list nothing and ask for nothing.
-- Objects: _wh_list_coverage_of_restored_events, _wh_list_coverage_of_cleared_marker, _wh_recheck_coverage_of_added_associations, _wh_recheck_coverage_of_changed_associations, wh_event_archive_lists_restored_coverage_trg, wh_stream_purge_markers_list_cleared_coverage_trg, wh_message_associations_recheck_added_coverage_trg, wh_message_associations_recheck_changed_coverage_trg

DROP TRIGGER IF EXISTS wh_event_archive_lists_restored_coverage_trg ON __SCHEMA__.wh_event_archive;
DROP TRIGGER IF EXISTS wh_stream_purge_markers_list_cleared_coverage_trg ON __SCHEMA__.wh_stream_purge_markers;
DROP TRIGGER IF EXISTS wh_message_associations_recheck_added_coverage_trg ON __SCHEMA__.wh_message_associations;
DROP TRIGGER IF EXISTS wh_message_associations_recheck_changed_coverage_trg ON __SCHEMA__.wh_message_associations;
SELECT __SCHEMA__.drop_all_overloads('_wh_list_coverage_of_restored_events');
SELECT __SCHEMA__.drop_all_overloads('_wh_list_coverage_of_cleared_marker');
SELECT __SCHEMA__.drop_all_overloads('_wh_recheck_coverage_of_added_associations');
SELECT __SCHEMA__.drop_all_overloads('_wh_recheck_coverage_of_changed_associations');
