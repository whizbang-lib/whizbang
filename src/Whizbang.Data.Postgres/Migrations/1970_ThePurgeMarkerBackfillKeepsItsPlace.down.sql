-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1970_ThePurgeMarkerBackfillKeepsItsPlace.sql (#3396): the page function and the place it kept go. Markers
-- already written stay.
-- Objects: wh_backfill_purge_markers_page

SELECT __SCHEMA__.drop_all_overloads('wh_backfill_purge_markers_page');
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'purge_marker_backfill';
