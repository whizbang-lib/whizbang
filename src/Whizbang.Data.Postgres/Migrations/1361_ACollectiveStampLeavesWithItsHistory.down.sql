-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1361_ACollectiveStampLeavesWithItsHistory.sql (#3028 D4), reversible: every stamp kept beside the
-- archive moves back into wh_collective_stamps, the functions 1361 redefined go back to their 1360 definitions (which
-- read the hot table only), and the archived stamps' table and the archive hook go.
-- Objects: wh_collective_stamps_archive, ix_collective_stamps_archive_apply, _wh_archive_collective_stamps,
--          _wh_collective_apply_holds_stamps, wh_delete_collective_stamps_of_streams,
--          _wh_prune_collective_stamps_of_stream, wh_delete_stream_archive, wh_collective_stamp_stats
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- The archived stamps go back into the hot table, when there are any to move.
DO $$
BEGIN
  IF to_regclass('__SCHEMA__.wh_collective_stamps_archive') IS NULL THEN
    RETURN;
  END IF;
  INSERT INTO __SCHEMA__.wh_collective_stamps
    (model_key, row_id, life_id, apply_id, seq, anchor_event_id, anchor_commit_sequence)
  SELECT a.model_key, a.row_id, a.life_id, a.apply_id, a.seq, a.anchor_event_id, a.anchor_commit_sequence
  FROM __SCHEMA__.wh_collective_stamps_archive a
  ON CONFLICT (model_key, row_id, life_id, apply_id) DO NOTHING;
END $$;

-- _wh_collective_apply_holds_stamps: back to its 1360 definition.
SELECT __SCHEMA__.drop_all_overloads('_wh_collective_apply_holds_stamps');
-- <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyRecordSweepTests.cs:TheSweep_ProbesForRealStamps_NeverTrustingTheCountAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_apply_holds_stamps(p_apply_id BIGINT)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_collective_stamps s WHERE s.apply_id = p_apply_id);
$$ LANGUAGE sql STABLE;

-- wh_delete_collective_stamps_of_streams: back to its 1360 definition.
SELECT __SCHEMA__.drop_all_overloads('wh_delete_collective_stamps_of_streams');
-- <docs>operations/infrastructure/purging-streams#collective-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:APurgeOfAStampedRecord_TakesItsStampsWithItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_delete_collective_stamps_of_streams(p_stream_ids UUID[], p_dry_run BOOLEAN)
RETURNS BIGINT AS $$
DECLARE
  v_rows BIGINT;
BEGIN
  IF p_dry_run THEN
    SELECT count(*) INTO v_rows
    FROM __SCHEMA__.wh_collective_models m
    JOIN __SCHEMA__.wh_collective_stamps s ON s.model_key = m.model_key AND s.row_id = ANY(p_stream_ids);
    RETURN v_rows;
  END IF;
  DELETE FROM __SCHEMA__.wh_collective_stamps s
  USING __SCHEMA__.wh_collective_models m
  WHERE s.model_key = m.model_key AND s.row_id = ANY(p_stream_ids);
  GET DIAGNOSTICS v_rows = ROW_COUNT;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;

-- _wh_prune_collective_stamps_of_stream: back to its 1360 definition.
SELECT __SCHEMA__.drop_all_overloads('_wh_prune_collective_stamps_of_stream');
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ThePrune_RefusesAboveTheFloor_AndStopsAtItsBudgetAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_prune_collective_stamps_of_stream(p_stream_id UUID, p_limit INTEGER)
RETURNS BIGINT AS $$
DECLARE
  v_floor BIGINT;
  v_rows BIGINT := 0;
BEGIN
  v_floor := __SCHEMA__._wh_collective_stamp_floor(p_stream_id);
  IF v_floor IS NULL THEN
    RETURN 0;
  END IF;
  WITH doomed AS (
    SELECT s.model_key, s.row_id, s.life_id, s.apply_id
    FROM __SCHEMA__.wh_collective_models m
    JOIN __SCHEMA__.wh_collective_stamps s ON s.model_key = m.model_key AND s.row_id = p_stream_id
    WHERE s.seq <= v_floor
    ORDER BY s.seq
    LIMIT p_limit
  )
  DELETE FROM __SCHEMA__.wh_collective_stamps s
  USING doomed d
  WHERE s.model_key = d.model_key AND s.row_id = d.row_id AND s.life_id = d.life_id AND s.apply_id = d.apply_id;
  GET DIAGNOSTICS v_rows = ROW_COUNT;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;

-- wh_delete_stream_archive: back to its 1360 definition.
SELECT __SCHEMA__.drop_all_overloads('wh_delete_stream_archive');
-- <docs>fundamentals/events/archive-store#deleting-an-archive</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Delete_RemovesTheArchivedCopy_TheTombstoneStillBlocksReuseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRebuildSqlTests.cs:Extents_TellAStreamWhoseArchiveWasDeleted_FromOneThatNeverHadAnArchiveAsync</tests>
-- <docs>fundamentals/events/archive-store#perspective-rows</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:DeletingTheArchive_DeletesTheArchivedRowWithItAsync</tests>
-- <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:AnArchiveDeletion_OfACollectiveStreamAnApplyNeeds_IsRefused_NamingTheAppliesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFloorTests.cs:AnArchiveDeletion_MakesTheRowsStampsPrunableAsync</tests>
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_delete_stream_archive(p_stream_id UUID)
RETURNS BIGINT AS $$
DECLARE
  v_deleted BIGINT;
BEGIN
  -- 1360 (#3028 D8): a collective's stream keeps its history while an apply of it still needs the payload.
  IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_collective_stream_dependents(ARRAY[p_stream_id])) THEN
    RETURN 0;
  END IF;
  DELETE FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id;
  GET DIAGNOSTICS v_deleted = ROW_COUNT;
  DELETE FROM __SCHEMA__.wh_event_archive_cursors p WHERE p.stream_id = p_stream_id;
  -- 299 (#1739): an archived perspective row is part of the archive; nothing can bring it back without the events.
  DELETE FROM __SCHEMA__.wh_event_archive_rows ar WHERE ar.stream_id = p_stream_id;
  -- 1353 (#3028 addendum A.7): with its archive gone the stream's records can never return from it, so their open
  -- absences close: a record of the stream made later is a new one, not a return to catch up.
  DELETE FROM __SCHEMA__.wh_collective_absences a
  WHERE a.row_id = p_stream_id AND a.returned_mark IS NULL AND a.kind IN (2, 3);
  -- The tombstone stays, without a locator: the versions were seen downstream and are never reused. A row that named an
  -- archive records that its archive was deleted (#1958), so a rebuild never reads the stream as one never archived.
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET archive_locator = NULL,
      archive_deleted_at = CASE WHEN l.archive_locator IS NOT NULL THEN NOW() ELSE l.archive_deleted_at END
  WHERE l.stream_id = p_stream_id;
  RETURN v_deleted;
END;
$$ LANGUAGE plpgsql;

-- wh_collective_stamp_stats: back to its 1360 definition.
SELECT __SCHEMA__.drop_all_overloads('wh_collective_stamp_stats');
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:TheStep_RecordsTheStampsTotal_ThePrunableAndPruned_AndTheOldestHeldAgeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_collective_stamp_stats()
RETURNS TABLE(
  total_estimate BIGINT,
  oldest_held_applied_at TIMESTAMPTZ
) AS $$
  SELECT
    (SELECT GREATEST(c.reltuples, 0)::BIGINT FROM pg_class c WHERE c.oid = to_regclass('__SCHEMA__.wh_collective_stamps')),
    (SELECT p.applied_at FROM __SCHEMA__.wh_collective_apply_progress p
     WHERE p.stamps > 0
       AND __SCHEMA__._wh_collective_apply_holds_stamps(p.apply_id)
     ORDER BY p.apply_id
     LIMIT 1);
$$ LANGUAGE sql STABLE;

DROP FUNCTION IF EXISTS __SCHEMA__._wh_archive_collective_stamps(UUID);
DROP INDEX IF EXISTS __SCHEMA__.ix_collective_stamps_archive_apply;
DROP TABLE IF EXISTS __SCHEMA__.wh_collective_stamps_archive;
