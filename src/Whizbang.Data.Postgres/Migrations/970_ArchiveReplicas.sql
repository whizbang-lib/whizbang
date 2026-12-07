-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 970_ArchiveReplicas.sql
-- Date: 2026-12-06
-- Description: An archive can be written to several locations as replicas of each other (#2870). Every archived
--              object's copy is recorded per location, so reads, restores, deletes and the repair step know where an
--              object is held, and a replica added after archiving has run is registered and filled.
--
--                wh_archive_object_copies     new: one row per object per location that holds it, with the checksum
--                                 the copy was checked against and when it was last verified. verified_at NULL marks
--                                 a copy that failed its check (missing or altered), which the repair step re-copies.
--                                 The rows go with their manifest row (ON DELETE CASCADE).
--                wh_archive_locations         backfilling (a replica still being filled: never counted toward the
--                                 quorum and never read from until it holds every object), backfill_paused (an
--                                 operator paused its filling) and replica_state_changed_at.
--                _wh_record_archive_home_copies  statement trigger on wh_archive_manifest: every row written records
--                                 its home location's copy. A release that knows nothing of replicas writes only the
--                                 manifest row, so an instance of the previous release writing during a rolling
--                                 deploy leaves records this release reads.
--                _wh_move_archive_home_copy   row trigger on wh_archive_manifest: when a row's location or path
--                                 changes (a hand repair, 353's backfill of a legacy row, a merge), its home copy follows,
--                                 and a row with no location has no home copy, so the record alone decides where its home is.
--                _wh_queue_archive_copy_deletions  statement trigger on wh_archive_object_copies: a copy removed
--                                 with its object (a restore, a delete, a purge by cascade) queues its deletion in
--                                 its own location. A copy removed while its object is still named is never queued:
--                                 a merge drops the second copy of an object that is now one location's.
--                wh_backfill_archive_object_copies  every existing manifest row becomes its home location's copy,
--                                 verified when it was archived. No object moves.
--                _wh_merge_archive_location   353's definition copied: copies follow the merged location too, one
--                                 copy kept of an object held in both, and the survivor is backfilling only when both were.
--                wh_register_archive_replica  finds a configured replica's location, or creates it: backfilling when
--                                 the archive already holds objects, in sync when it holds none.
--                wh_finish_archive_replica_backfill  marks a backfilling replica in sync once every object has a
--                                 verified copy there, after every write holding the location (FOR SHARE) committed.
--
--              Cost: one copy row per archived object per location (archived objects are chunks of up to 10,000
--              events by default), written by the archive write and the repair step only. Not on the store, receive,
--              claim or drain path.
--
--              Number 970: above every number in use on develop and on open branches.
--
-- Reversal: reversible (the down file drops the copies, the triggers, the replica columns and functions, and restores
--           353's _wh_merge_archive_location; manifest rows and queued deletions are untouched)
-- Dependencies: 268 (wh_archive_manifest), 269 (wh_archive_object_deletions), 353 (wh_archive_locations,
--               _wh_merge_archive_location), 553 (wh_archive_location_id normalizes)
-- Objects: wh_archive_object_copies, idx_archive_object_copies_location, wh_archive_locations,
--          _wh_record_archive_home_copies, wh_archive_manifest_records_home_copy_trg, _wh_move_archive_home_copy,
--          wh_archive_manifest_moves_home_copy_trg, _wh_queue_archive_copy_deletions,
--          wh_archive_object_copies_queue_deletions_trg, wh_backfill_archive_object_copies, _wh_merge_archive_location,
--          wh_register_archive_replica, wh_finish_archive_replica_backfill
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_archive_object_copies (
  stream_id     UUID NOT NULL,
  first_version BIGINT NOT NULL,
  location_id   BIGINT NOT NULL
    CONSTRAINT fk_archive_object_copies_location REFERENCES __SCHEMA__.wh_archive_locations (location_id),
  relative_path TEXT NOT NULL,
  sha256        TEXT NOT NULL,
  copied_at     TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  verified_at   TIMESTAMPTZ NULL DEFAULT NOW(),
  PRIMARY KEY (stream_id, first_version, location_id),
  CONSTRAINT fk_archive_object_copies_object FOREIGN KEY (stream_id, first_version)
    REFERENCES __SCHEMA__.wh_archive_manifest (stream_id, first_version) ON DELETE CASCADE
);

-- A merge moves, and the progress report counts, every copy of one location: found by this index.
CREATE INDEX IF NOT EXISTS idx_archive_object_copies_location ON __SCHEMA__.wh_archive_object_copies (location_id);

COMMENT ON TABLE __SCHEMA__.wh_archive_object_copies IS
  '970 (#2870): one row per archived object per location that holds a copy of it, with the checksum it was checked '
  'against and when it was last verified (NULL: the copy failed a check and the repair step re-copies it). An object''s '
  'home copy is recorded by a trigger on wh_archive_manifest; the rows go with the manifest row.';

ALTER TABLE __SCHEMA__.wh_archive_locations ADD COLUMN IF NOT EXISTS backfilling BOOLEAN NOT NULL DEFAULT false;
ALTER TABLE __SCHEMA__.wh_archive_locations ADD COLUMN IF NOT EXISTS backfill_paused BOOLEAN NOT NULL DEFAULT false;
ALTER TABLE __SCHEMA__.wh_archive_locations ADD COLUMN IF NOT EXISTS replica_state_changed_at TIMESTAMPTZ NULL;

COMMENT ON COLUMN __SCHEMA__.wh_archive_locations.backfilling IS
  '970 (#2870): a replica still being filled with the objects archived before it was added: never counted toward the '
  'quorum and never read from until it holds every object.';
COMMENT ON COLUMN __SCHEMA__.wh_archive_locations.backfill_paused IS
  '970 (#2870): the repair step skips this location until an operator starts it again.';

-- <docs>fundamentals/events/archive-store#archive-replicas</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchiveReplicaSqlTests.cs:OlderInstanceWrite_AManifestRowWithALocation_RecordsItsHomeCopy_VerifiedAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchiveReplicaSqlTests.cs:OlderInstanceWrite_ALocatorOnlyRow_RecordsItsHomeCopyAtItsContainersLegacyLocationAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_record_archive_home_copies() RETURNS TRIGGER AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_archive_object_copies (stream_id, first_version, location_id, relative_path, sha256)
  SELECT a.stream_id, a.first_version, a.location_id, a.relative_path, a.sha256 FROM added a
  WHERE a.location_id IS NOT NULL AND a.relative_path IS NOT NULL
  ON CONFLICT DO NOTHING;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_record_archive_home_copies() IS
'970 (#2870): statement trigger on wh_archive_manifest: records every written object''s copy in its home location, verified, so a row written by a release that knows nothing of replicas is recorded too.';

DROP TRIGGER IF EXISTS wh_archive_manifest_records_home_copy_trg ON __SCHEMA__.wh_archive_manifest;
CREATE TRIGGER wh_archive_manifest_records_home_copy_trg
  AFTER INSERT ON __SCHEMA__.wh_archive_manifest
  REFERENCING NEW TABLE AS added
  FOR EACH STATEMENT EXECUTE FUNCTION __SCHEMA__._wh_record_archive_home_copies();

-- <docs>fundamentals/events/archive-store#replica-records</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchiveReplicaSqlTests.cs:AnObjectWhoseHomeChanges_MovesItsHomeCopy_AndHasNoneWithoutALocation_QueuingNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_move_archive_home_copy() RETURNS TRIGGER AS $$
BEGIN
  -- The object is still listed, so removing its old home copy queues no deletion.
  IF OLD.location_id IS NOT NULL THEN
    DELETE FROM __SCHEMA__.wh_archive_object_copies
    WHERE stream_id = OLD.stream_id AND first_version = OLD.first_version AND location_id = OLD.location_id;
  END IF;
  IF NEW.location_id IS NOT NULL AND NEW.relative_path IS NOT NULL THEN
    INSERT INTO __SCHEMA__.wh_archive_object_copies (stream_id, first_version, location_id, relative_path, sha256)
    VALUES (NEW.stream_id, NEW.first_version, NEW.location_id, NEW.relative_path, NEW.sha256)
    ON CONFLICT DO NOTHING;
  END IF;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_move_archive_home_copy() IS
'970 (#2870): row trigger on wh_archive_manifest: a row whose location or path changes has its home copy moved to the new location, or removed when it has none. Queues no deletion; the object is still listed.';

DROP TRIGGER IF EXISTS wh_archive_manifest_moves_home_copy_trg ON __SCHEMA__.wh_archive_manifest;
CREATE TRIGGER wh_archive_manifest_moves_home_copy_trg
  AFTER UPDATE OF location_id, relative_path ON __SCHEMA__.wh_archive_manifest
  FOR EACH ROW WHEN (OLD.location_id IS DISTINCT FROM NEW.location_id OR OLD.relative_path IS DISTINCT FROM NEW.relative_path)
  EXECUTE FUNCTION __SCHEMA__._wh_move_archive_home_copy();

-- <docs>fundamentals/events/archive-store#archive-replicas</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchiveReplicaSqlTests.cs:RemovingAnObject_QueuesItsDeletionInEveryLocationThatHoldsACopy_InTheSameTransactionAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchiveReplicaSqlTests.cs:Purge_QueuesEveryReplicasCopy_ByTheCascadeFromTheLifecycleRowAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchiveReplicaSqlTests.cs:Merge_MovesEveryCopy_KeepsOneOfAnObjectHeldInBoth_QueuesNothing_AndTheSurvivorIsInSyncUnlessBothBackfillAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_queue_archive_copy_deletions() RETURNS TRIGGER AS $$
BEGIN
  -- Only copies whose object is no longer named: a copy dropped while its object is still listed is the same object
  -- in what is now the same location, and deleting it would delete the live copy.
  INSERT INTO __SCHEMA__.wh_archive_object_deletions (stream_id, location_id, relative_path)
  SELECT g.stream_id, g.location_id, g.relative_path FROM gone g
  WHERE NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_archive_manifest m WHERE m.stream_id = g.stream_id AND m.first_version = g.first_version)
  ON CONFLICT DO NOTHING;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_queue_archive_copy_deletions() IS
'970 (#2870): statement trigger on wh_archive_object_copies: queues the deletion of every removed copy whose object is no longer named (a restore, a delete, a purge by cascade) in its own location, in the removing transaction.';

DROP TRIGGER IF EXISTS wh_archive_object_copies_queue_deletions_trg ON __SCHEMA__.wh_archive_object_copies;
CREATE TRIGGER wh_archive_object_copies_queue_deletions_trg
  AFTER DELETE ON __SCHEMA__.wh_archive_object_copies
  REFERENCING OLD TABLE AS gone
  FOR EACH STATEMENT EXECUTE FUNCTION __SCHEMA__._wh_queue_archive_copy_deletions();

-- <docs>fundamentals/events/archive-store#archive-replicas</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchiveReplicaSqlTests.cs:Backfill_RecordsEveryExistingObjectsHomeCopy_FromItsArchiveTime_AndRunsOnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_backfill_archive_object_copies() RETURNS BIGINT AS $$
DECLARE
  v_rows BIGINT;
BEGIN
  INSERT INTO __SCHEMA__.wh_archive_object_copies
    (stream_id, first_version, location_id, relative_path, sha256, copied_at, verified_at)
  SELECT m.stream_id, m.first_version, m.location_id, m.relative_path, m.sha256, m.archived_at, m.archived_at
  FROM __SCHEMA__.wh_archive_manifest m
  WHERE m.location_id IS NOT NULL AND m.relative_path IS NOT NULL
  ON CONFLICT DO NOTHING;
  GET DIAGNOSTICS v_rows = ROW_COUNT;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_backfill_archive_object_copies() IS
'970 (#2870): records every archived object''s copy in its home location, verified when it was archived. Returns the copies recorded; a re-run records none. Moves no object.';

SELECT __SCHEMA__.wh_backfill_archive_object_copies();

-- <docs>fundamentals/events/archive-store#repointing-an-environment</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchiveReplicaSqlTests.cs:Merge_MovesEveryCopy_KeepsOneOfAnObjectHeldInBoth_QueuesNothing_AndTheSurvivorIsInSyncUnlessBothBackfillAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_merge_archive_location(p_from BIGINT, p_to BIGINT) RETURNS VOID AS $$
BEGIN
  UPDATE __SCHEMA__.wh_archive_manifest SET location_id = p_to WHERE location_id = p_from;
  -- 970: an object held in both is one copy once they are one location; its object is still named, so nothing is queued.
  DELETE FROM __SCHEMA__.wh_archive_object_copies c
  WHERE c.location_id = p_from
    AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_object_copies t
                WHERE t.location_id = p_to AND t.stream_id = c.stream_id AND t.first_version = c.first_version);
  UPDATE __SCHEMA__.wh_archive_object_copies SET location_id = p_to WHERE location_id = p_from;
  -- An object queued in both locations is one object once they are one location: keep one row.
  DELETE FROM __SCHEMA__.wh_archive_object_deletions q
  WHERE q.location_id = p_from
    AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_object_deletions t WHERE t.location_id = p_to AND t.relative_path = q.relative_path);
  UPDATE __SCHEMA__.wh_archive_object_deletions SET location_id = p_to WHERE location_id = p_from;
  -- 970: the survivor holds what either held, so it is still being filled only when both were.
  UPDATE __SCHEMA__.wh_archive_locations t
  SET backfilling = false, replica_state_changed_at = NOW()
  WHERE t.location_id = p_to AND t.backfilling
    AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_locations f WHERE f.location_id = p_from AND NOT f.backfilling);
  DELETE FROM __SCHEMA__.wh_archive_locations WHERE location_id = p_from;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_merge_archive_location(BIGINT, BIGINT) IS
'353 (#2137): moves every manifest row and queued deletion of one archive location into another and removes the first. Moves no object. 970 (#2870): copies follow, one kept of an object held in both, and the survivor is backfilling only when both were.';

-- <docs>fundamentals/events/archive-store#backfilling-a-replica-added-later</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchiveReplicaSqlTests.cs:Register_ANewReplica_IsBackfillingWhenTheArchiveHoldsObjects_InSyncWhenItHoldsNone_AndIsFoundAgainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_register_archive_replica(
  p_provider TEXT,
  p_account_endpoint TEXT,
  p_connection_name TEXT,
  p_container TEXT
) RETURNS TABLE(replica_location_id BIGINT, is_backfilling BOOLEAN, is_paused BOOLEAN, was_created BOOLEAN) AS $$
DECLARE
  v_id BIGINT;
  v_created BOOLEAN := false;
BEGIN
  v_id := __SCHEMA__.wh_archive_location_id(p_provider, p_account_endpoint, p_connection_name, p_container, false);
  IF v_id IS NULL THEN
    v_id := __SCHEMA__.wh_archive_location_id(p_provider, p_account_endpoint, p_connection_name, p_container, true);
    v_created := true;
    -- A replica the archive has no records for holds none of the objects archived before it: it is filled first.
    UPDATE __SCHEMA__.wh_archive_locations l
    SET backfilling = EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_manifest m WHERE m.location_id IS NOT NULL),
        replica_state_changed_at = NOW()
    WHERE l.location_id = v_id
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_object_copies c WHERE c.location_id = v_id);
  END IF;
  RETURN QUERY
  SELECT l.location_id, l.backfilling, l.backfill_paused, v_created
  FROM __SCHEMA__.wh_archive_locations l WHERE l.location_id = v_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_register_archive_replica(TEXT, TEXT, TEXT, TEXT) IS
'970 (#2870): the location of a configured archive replica, found by its normalized form, or created: backfilling when the archive already holds objects, in sync when it holds none. Returns its id, whether it is backfilling or paused, and whether this call created it.';

-- <docs>fundamentals/events/archive-store#backfilling-a-replica-added-later</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchiveReplicaSqlTests.cs:FinishBackfill_OnlyOnceEveryObjectHasAVerifiedCopy_AndAfterAWriteHoldingTheLocationCommitsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_finish_archive_replica_backfill(p_location_id BIGINT) RETURNS BOOLEAN AS $$
BEGIN
  -- Waits for every write that holds the location (FOR SHARE) to commit, and keeps new ones out until this commits.
  -- The check below is a new statement, so it sees what those writes committed.
  PERFORM 1 FROM __SCHEMA__.wh_archive_locations WHERE location_id = p_location_id AND backfilling FOR UPDATE;
  IF NOT FOUND THEN
    RETURN false;
  END IF;
  IF EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_archive_manifest m
      WHERE m.location_id IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_object_copies c
                        WHERE c.stream_id = m.stream_id AND c.first_version = m.first_version
                          AND c.location_id = p_location_id AND c.verified_at IS NOT NULL)) THEN
    RETURN false;
  END IF;
  UPDATE __SCHEMA__.wh_archive_locations SET backfilling = false, replica_state_changed_at = NOW()
  WHERE location_id = p_location_id;
  RETURN true;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_finish_archive_replica_backfill(BIGINT) IS
'970 (#2870): marks a backfilling archive replica in sync once every archived object has a verified copy there, after every write holding the location has committed. Returns whether it changed the state.';
