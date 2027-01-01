-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 994_AnEmptiedArchiveLocationIsRefilled.sql
-- Date: 2026-12-07
-- Description: An archive location whose container was emptied or replaced while the database kept its records is
--              refilled (#2899). The common case is a disaster-recovery restore: the database is restored to a point in
--              time and a replica's container is emptied, so the restored copy rows (970) say the replica holds objects
--              it no longer has, and the repair step, which copies only what a location is recorded as lacking, never
--              puts them back.
--
--              The coordinator notices the container has lost its owner marker (#2367) and, before it writes the
--              marker again, calls this function: every verified copy recorded at the location becomes unverified, so
--              reads prefer another location and the repair step copies every object back from a verified copy; a
--              replica also goes back to backfilling, so it is not read or counted toward the quorum until it holds
--              every object again, and then returns to in sync on its own (970's wh_finish_archive_replica_backfill).
--
--                wh_reset_emptied_archive_location  the reset, returning how many copies it marked unverified. A
--                                 location this database never recorded is not created and resets nothing. It takes
--                                 the location's row first (FOR NO KEY UPDATE), so it waits for every archive write
--                                 holding the row (FOR SHARE) to commit, and keeps new ones out until it commits; a
--                                 repair copy's foreign-key check (FOR KEY SHARE) does not wait on it.
--
--              Cost: called only when a container's owner marker is missing (a first claim, or an emptied container);
--              one UPDATE of the location's copy rows by 970's index. Not on the store, receive, claim or drain path.
--
--              Number 994: above every number in use on develop.
--
-- Reversal: reversible (the down file drops the function; no table or row changes shape)
-- Dependencies: 553 (_wh_normalize_archive_name, _wh_normalize_archive_endpoint), 970 (wh_archive_object_copies,
--               wh_archive_locations.backfilling)
-- Objects: wh_reset_emptied_archive_location

-- <docs>operations/deployment/restoring-an-environment-with-an-archive#one-database-per-container</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.Emptied.cs:AReplicaEmptiedByARestore_GoesBackToBackfilling_IsRefilledWithEveryChecksumVerified_ThenIsInSyncAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.Emptied.cs:APrimaryEmptiedByARestore_IsRefilledFromTheReplica_AndReadsUseTheReplicaMeanwhileAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.Emptied.cs:TwoInstancesFindingTheSameEmptiedReplica_ResetItOnce_AndEveryCopyEndsVerifiedAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.Emptied.cs:AContainerStillHoldingItsMarker_IsNotEmptied_AndANewLocationIsAPlainFirstClaimAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reset_emptied_archive_location(
  p_provider TEXT,
  p_account_endpoint TEXT,
  p_connection_name TEXT,
  p_container TEXT,
  p_backfill BOOLEAN
) RETURNS BIGINT AS $$
DECLARE
  v_id BIGINT;
  v_reset BIGINT;
BEGIN
  -- A plain lookup by the normalized form, never wh_archive_location_id: that one takes a legacy row FOR UPDATE, which
  -- an archive write calling this from inside its own transaction may already hold.
  SELECT l.location_id INTO v_id FROM __SCHEMA__.wh_archive_locations l
  WHERE l.provider = __SCHEMA__._wh_normalize_archive_name(p_provider)
    AND l.account_endpoint = __SCHEMA__._wh_normalize_archive_endpoint(p_account_endpoint)
    AND l.connection_name = __SCHEMA__._wh_normalize_archive_name(p_connection_name)
    AND l.container = __SCHEMA__._wh_normalize_archive_name(p_container)
  FOR NO KEY UPDATE;
  IF v_id IS NULL THEN
    RETURN 0;
  END IF;
  UPDATE __SCHEMA__.wh_archive_object_copies SET verified_at = NULL
  WHERE location_id = v_id AND verified_at IS NOT NULL;
  GET DIAGNOSTICS v_reset = ROW_COUNT;
  -- Only a location that lost copies is backfilled again: one recorded as holding nothing is a plain first claim.
  IF v_reset > 0 AND p_backfill THEN
    UPDATE __SCHEMA__.wh_archive_locations SET backfilling = true, replica_state_changed_at = NOW()
    WHERE location_id = v_id AND NOT backfilling;
  END IF;
  RETURN v_reset;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_reset_emptied_archive_location(TEXT, TEXT, TEXT, TEXT, BOOLEAN) IS
'994 (#2899): an archive location whose container lost its owner marker while the database records verified copies there (emptied or replaced, as by a restore): every verified copy there becomes unverified, and a replica (p_backfill) goes back to backfilling. Returns the copies reset; a location never recorded is not created and resets nothing.';
