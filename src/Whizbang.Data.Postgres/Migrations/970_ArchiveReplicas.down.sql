-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 970_ArchiveReplicas.sql (#2870): the per-location copy records, their triggers, the replica state
-- columns and the replica functions go, and _wh_merge_archive_location returns to its definition in 353. Manifest rows
-- and queued deletions are untouched, so the archive reads from each object's home location as before; copies written
-- to other locations stay in storage, recorded nowhere.
-- Objects: wh_archive_object_copies, wh_archive_locations, _wh_merge_archive_location

DROP TRIGGER IF EXISTS wh_archive_manifest_records_home_copy_trg ON __SCHEMA__.wh_archive_manifest;
DROP TRIGGER IF EXISTS wh_archive_object_copies_queue_deletions_trg ON __SCHEMA__.wh_archive_object_copies;
DROP TRIGGER IF EXISTS wh_archive_manifest_moves_home_copy_trg ON __SCHEMA__.wh_archive_manifest;
DROP FUNCTION IF EXISTS __SCHEMA__._wh_move_archive_home_copy();
DROP FUNCTION IF EXISTS __SCHEMA__._wh_record_archive_home_copies();
DROP FUNCTION IF EXISTS __SCHEMA__._wh_queue_archive_copy_deletions();
DROP FUNCTION IF EXISTS __SCHEMA__.wh_backfill_archive_object_copies();
DROP FUNCTION IF EXISTS __SCHEMA__.wh_register_archive_replica(TEXT, TEXT, TEXT, TEXT);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_finish_archive_replica_backfill(BIGINT);
-- RECLAIM: not required: one row per archived object per location, on a table that holds no event bodies.
DROP TABLE IF EXISTS __SCHEMA__.wh_archive_object_copies;
-- RECLAIM: not required: two booleans and a timestamp per archive location, a table of a handful of rows.
ALTER TABLE __SCHEMA__.wh_archive_locations DROP COLUMN IF EXISTS backfilling;
-- RECLAIM: not required: see above.
ALTER TABLE __SCHEMA__.wh_archive_locations DROP COLUMN IF EXISTS backfill_paused;
-- RECLAIM: not required: see above.
ALTER TABLE __SCHEMA__.wh_archive_locations DROP COLUMN IF EXISTS replica_state_changed_at;

-- <docs>fundamentals/events/archive-store#repointing-an-environment</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveLocationSqlTests.cs:LocationId_ALegacyLocationBesideTheConfiguredOne_IsMergedIntoItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveLocationSqlTests.cs:Repoint_UpdatesTheOneRow_OrMergesItIntoTheConfiguredLocationAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_merge_archive_location(p_from BIGINT, p_to BIGINT) RETURNS VOID AS $$
BEGIN
  UPDATE __SCHEMA__.wh_archive_manifest SET location_id = p_to WHERE location_id = p_from;
  -- An object queued in both locations is one object once they are one location: keep one row.
  DELETE FROM __SCHEMA__.wh_archive_object_deletions q
  WHERE q.location_id = p_from
    AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_object_deletions t WHERE t.location_id = p_to AND t.relative_path = q.relative_path);
  UPDATE __SCHEMA__.wh_archive_object_deletions SET location_id = p_to WHERE location_id = p_from;
  DELETE FROM __SCHEMA__.wh_archive_locations WHERE location_id = p_from;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_merge_archive_location(BIGINT, BIGINT) IS
'353 (#2137): moves every manifest row and queued deletion of one archive location into another and removes the first. Moves no object.';
