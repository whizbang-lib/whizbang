-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 908_ReceivedEventsArchivedToAnObjectStoreWithoutAPositionArePlaced.sql (#2727): the record function,
-- the staged candidates, the walk's index and the manifest's carried flag go, and 800's walk index comes back. What was
-- recorded into wh_unplaced_carried_events stays and keeps being placed; an object not read yet is no longer read for its
-- carried events, which count in the open window as before.

SELECT __SCHEMA__.drop_all_overloads('wh_record_archived_carried_events');
SELECT __SCHEMA__.drop_all_overloads('_wh_mark_objects_without_carried_events');
DROP TABLE IF EXISTS __SCHEMA__.wh_archived_carried_candidates;

CREATE INDEX IF NOT EXISTS idx_archive_manifest_positions_unindexed
  ON __SCHEMA__.wh_archive_manifest (location_id, stream_id, first_version) WHERE NOT positions_indexed;
DROP INDEX IF EXISTS __SCHEMA__.idx_archive_manifest_unindexed;

-- RECLAIM: not required: the dropped column is one boolean per archived object (a manifest row per chunk of
--          events), a byte per row on a table that holds no event bodies.
ALTER TABLE __SCHEMA__.wh_archive_manifest DROP COLUMN IF EXISTS carried_indexed;
