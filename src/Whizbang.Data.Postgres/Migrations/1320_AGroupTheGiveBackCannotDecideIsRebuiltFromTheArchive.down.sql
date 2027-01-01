-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1320_AGroupTheGiveBackCannotDecideIsRebuiltFromTheArchive.sql (#3074): drops the rebuild, the
-- read-back's record of its lines, its tables and the manifest flag, and restores 908's walk index. Rows it rebuilt stay
-- rebuilt: each is what its group's archive holds.
-- Objects: wh_removed_rebuild_streams, wh_removed_rebuild_lines, wh_archive_manifest.removed_rebuild_owed,
--          idx_archive_manifest_unindexed, wh_record_removed_rebuild_lines, wh_rebuild_removed_rows
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_rebuild_removed_rows');
SELECT __SCHEMA__.drop_all_overloads('wh_record_removed_rebuild_lines');
DROP TABLE IF EXISTS __SCHEMA__.wh_removed_rebuild_lines;
DROP TABLE IF EXISTS __SCHEMA__.wh_removed_rebuild_streams;
DROP INDEX IF EXISTS __SCHEMA__.idx_archive_manifest_unindexed;
-- RECLAIM: a boolean per manifest row; the walk's index no longer reads it once restored below.
ALTER TABLE __SCHEMA__.wh_archive_manifest DROP COLUMN IF EXISTS removed_rebuild_owed;
CREATE INDEX IF NOT EXISTS idx_archive_manifest_unindexed
  ON __SCHEMA__.wh_archive_manifest (location_id, stream_id, first_version) WHERE NOT positions_indexed OR NOT carried_indexed;
