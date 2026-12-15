-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1361_ACollectiveStampLeavesWithItsHistory.sql
-- Date: 2026-12-14
-- Description: Stamps are archived with their data (#3028 D4 option a, the owner's decision of 2026-12-14). Archiving a
--              stream's prefix, or the whole stream, moves the stamps anchored in the archived history beside the archive,
--              keyed as they were, so the hot stamps table holds only the stamps of hot history. A replay or rebuild that
--              reads history through the archive reads those stamps too (CollectiveStamps reads both tables), so live,
--              rewind and rebuild still agree. Deleting the archive takes the archived stamps its new floor has passed,
--              through the same gates (the D8 collective-stream gate and the absence check run first; a refusal deletes
--              nothing). The owner's decision 3 keeps the stamps' apply index (reversing D13) and gives the archived stamps
--              the same one, so every stamp-existence probe stays one index read on each table.
--
--                wh_collective_stamps_archive   (new) the stamps whose anchor is archived, the columns of
--                                 wh_collective_stamps and when they moved; same primary key, and an apply index
--                ix_collective_stamps_archive_apply   (new) the archived stamps by their apply
--                _wh_archive_collective_stamps   the HOOK the archive write calls, in the archive's transaction, once
--                                 wh_archive_stream archived the stream (both stores stage the events in wh_event_archive
--                                 first): moves the stream's stamps whose anchor is now an archived event of the stream.
--                                 Both stores call it after wh_archive_stream; wh_archive_stream may call it itself once
--                                 phase 4's redefinition of it is merged, and the stores' calls then go
--                _wh_collective_apply_holds_stamps   (last word 1360) a stamp in either table names the apply
--                wh_delete_collective_stamps_of_streams   (last word 1360) a purge takes the record's stamps from both
--                _wh_prune_collective_stamps_of_stream   (last word 1360) the floor prunes both
--                wh_delete_stream_archive   (last word 1360) the archived stamps at or below the stream's new floor go with
--                                 the archive, after the gate let the deletion through
--                wh_collective_stamp_stats   (last word 1360) the estimated total counts both tables
--
--              Not here (part 2, after the rebase onto the restore functions round 11 owns): a restore or a new generation
--              brings the archived stamps back into the hot table. Until then they stay beside the archive, and every read
--              of a record's stamps reads both tables, so a restored record still folds them.
--
--              Cost: one more index entry per stamp written (about 5% more WAL on the stamping batch and about 22 MB per 1M
--              stamps, #3028 section 5), now on both tables; an archive write moves the stream's anchored stamps in its own
--              transaction, by the stream's primary-key range.
--
-- Reversal: reversible (the down file moves every archived stamp back into wh_collective_stamps, puts the functions back
--           to 1360 and drops the table and the hook).
-- Dependencies: 1360 (the functions redefined here), 1352 (wh_collective_stamps, wh_collective_models), 262
--               (wh_event_archive)
-- Objects: wh_collective_stamps_archive, ix_collective_stamps_archive_apply, _wh_archive_collective_stamps,
--          _wh_collective_apply_holds_stamps, wh_delete_collective_stamps_of_streams,
--          _wh_prune_collective_stamps_of_stream, wh_delete_stream_archive, wh_collective_stamp_stats
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_collective_stamps_archive (
  model_key INTEGER NOT NULL,
  row_id UUID NOT NULL,
  life_id UUID NOT NULL,
  apply_id BIGINT NOT NULL,
  seq BIGINT NOT NULL,
  anchor_event_id UUID,
  anchor_commit_sequence BIGINT,
  archived_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  PRIMARY KEY (model_key, row_id, life_id, apply_id)
);

COMMENT ON TABLE __SCHEMA__.wh_collective_stamps_archive IS
  'Issue #3028 D4: the collective stamps whose anchor is archived, moved beside the archive by the archive write and keyed '
  'as in wh_collective_stamps. A replay reads them with the hot ones; deleting the archive takes those its floor has passed.';

CREATE INDEX IF NOT EXISTS ix_collective_stamps_archive_apply ON __SCHEMA__.wh_collective_stamps_archive (apply_id);

SELECT __SCHEMA__.drop_all_overloads('_wh_archive_collective_stamps');

-- ── HOOK (#3028 D4; phase 4 owns wh_archive_stream) ──────────────────────────────────────────────────────────────────
-- Moves p_stream_id's stamps whose anchor is an archived event of the stream (wh_event_archive, where both archive stores
-- stage what they archive) beside the archive. Called in the archive's transaction right after wh_archive_stream archived
-- the stream: by PostgresTableArchiveStore.WriteAsync and by PostgresObjectArchiveStore before it uploads the staged rows.
-- Returns how many stamps moved. Reached by model, so each move is a range of the stamps' primary key.
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampArchiveTests.cs:AnArchivedPrefixsStamps_MoveBesideIt_AndARebuildReadsThemThroughTheArchiveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampArchiveTests.cs:AStreamArchivedWhole_TakesEveryAnchoredStampWithIt_InEitherStoreAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_archive_collective_stamps(p_stream_id UUID)
RETURNS BIGINT AS $$
DECLARE
  v_moved BIGINT;
BEGIN
  WITH moved AS (
    DELETE FROM __SCHEMA__.wh_collective_stamps s
    USING __SCHEMA__.wh_collective_models m, __SCHEMA__.wh_event_archive a
    WHERE s.model_key = m.model_key AND s.row_id = p_stream_id
      AND a.event_id = s.anchor_event_id AND a.stream_id = p_stream_id
    RETURNING s.model_key, s.row_id, s.life_id, s.apply_id, s.seq, s.anchor_event_id, s.anchor_commit_sequence
  ), kept AS (
    INSERT INTO __SCHEMA__.wh_collective_stamps_archive
      (model_key, row_id, life_id, apply_id, seq, anchor_event_id, anchor_commit_sequence)
    SELECT mv.model_key, mv.row_id, mv.life_id, mv.apply_id, mv.seq, mv.anchor_event_id, mv.anchor_commit_sequence FROM moved mv
    ON CONFLICT (model_key, row_id, life_id, apply_id) DO NOTHING
  )
  SELECT count(*) INTO v_moved FROM moved;
  RETURN v_moved;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_archive_collective_stamps(UUID) IS
  'Issue #3028 D4 (P5): HOOK the archive write calls once a stream is archived: moves its stamps anchored in the archived '
  'history beside the archive (wh_collective_stamps_archive).';

-- _wh_collective_apply_holds_stamps: last word 1360, with the archived stamps.
SELECT __SCHEMA__.drop_all_overloads('_wh_collective_apply_holds_stamps');

-- Whether a stamp still names the apply, hot or archived: one read of each table's apply index
-- (ix_collective_stamps_apply, ix_collective_stamps_archive_apply), never a scan and never the stamps count on the apply
-- record. The gate, the apply-record sweep and the stamp gauges ask it.
-- <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampArchiveSqlTests.cs:BothStampProbes_ReadTheirApplyIndex_NeverAScanAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyRecordSweepTests.cs:ARecordWhoseStampsAreArchived_IsNotSweptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:AnApplyWhoseStampsAreArchived_HoldsItsStream_AndAPurgeTakesARecordsArchivedStampsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_apply_holds_stamps(p_apply_id BIGINT)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_collective_stamps s WHERE s.apply_id = p_apply_id)
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_collective_stamps_archive a WHERE a.apply_id = p_apply_id);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_collective_apply_holds_stamps(BIGINT) IS
  'Issue #3028 (P5): whether a stamp still names the apply, hot or archived, by each table''s apply index.';

-- wh_delete_collective_stamps_of_streams: last word 1360, with the archived stamps.
SELECT __SCHEMA__.drop_all_overloads('wh_delete_collective_stamps_of_streams');

-- The stamps of the records of p_stream_ids, every model and every life, hot or archived: a purged stream has no history
-- left for any replay to start from, so its stamps go with it (#3028 E5, E17). A dry run deletes nothing and counts them.
-- <docs>operations/infrastructure/purging-streams#collective-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:APurgeOfAStampedRecord_TakesItsStampsWithItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:AnApplyWhoseStampsAreArchived_HoldsItsStream_AndAPurgeTakesARecordsArchivedStampsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_delete_collective_stamps_of_streams(p_stream_ids UUID[], p_dry_run BOOLEAN)
RETURNS BIGINT AS $$
DECLARE
  v_hot BIGINT;
  v_archived BIGINT;
BEGIN
  IF p_dry_run THEN
    SELECT count(*) INTO v_hot
    FROM __SCHEMA__.wh_collective_models m
    JOIN __SCHEMA__.wh_collective_stamps s ON s.model_key = m.model_key AND s.row_id = ANY(p_stream_ids);
    SELECT count(*) INTO v_archived
    FROM __SCHEMA__.wh_collective_models m
    JOIN __SCHEMA__.wh_collective_stamps_archive a ON a.model_key = m.model_key AND a.row_id = ANY(p_stream_ids);
    RETURN v_hot + v_archived;
  END IF;
  DELETE FROM __SCHEMA__.wh_collective_stamps s
  USING __SCHEMA__.wh_collective_models m
  WHERE s.model_key = m.model_key AND s.row_id = ANY(p_stream_ids);
  GET DIAGNOSTICS v_hot = ROW_COUNT;
  DELETE FROM __SCHEMA__.wh_collective_stamps_archive a
  USING __SCHEMA__.wh_collective_models m
  WHERE a.model_key = m.model_key AND a.row_id = ANY(p_stream_ids);
  GET DIAGNOSTICS v_archived = ROW_COUNT;
  RETURN v_hot + v_archived;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_delete_collective_stamps_of_streams(UUID[], BOOLEAN) IS
  'Issue #3028 (P5): deletes (or counts) the stamps, hot and archived, of the records of purged streams.';

-- _wh_prune_collective_stamps_of_stream: last word 1360, with the archived stamps.
SELECT __SCHEMA__.drop_all_overloads('_wh_prune_collective_stamps_of_stream');

-- Deletes p_stream_id's stamps at or below its replay floor (_wh_collective_stamp_floor), hot first, then archived, never
-- one above it, at most p_limit of them in all (NULL: every one). Returns how many it deleted. Reached by model, so each
-- delete is a range of a stamps table's primary key.
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ThePrune_RefusesAboveTheFloor_AndStopsAtItsBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ThePrune_TakesArchivedStampsBelowTheFloor_AndRefusesThoseAboveAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_prune_collective_stamps_of_stream(p_stream_id UUID, p_limit INTEGER)
RETURNS BIGINT AS $$
DECLARE
  v_floor BIGINT;
  v_hot BIGINT := 0;
  v_archived BIGINT := 0;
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
  GET DIAGNOSTICS v_hot = ROW_COUNT;
  IF p_limit IS NOT NULL AND v_hot >= p_limit THEN
    RETURN v_hot;
  END IF;
  WITH doomed AS (
    SELECT a.model_key, a.row_id, a.life_id, a.apply_id
    FROM __SCHEMA__.wh_collective_models m
    JOIN __SCHEMA__.wh_collective_stamps_archive a ON a.model_key = m.model_key AND a.row_id = p_stream_id
    WHERE a.seq <= v_floor
    ORDER BY a.seq
    LIMIT (p_limit - v_hot)
  )
  DELETE FROM __SCHEMA__.wh_collective_stamps_archive a
  USING doomed d
  WHERE a.model_key = d.model_key AND a.row_id = d.row_id AND a.life_id = d.life_id AND a.apply_id = d.apply_id;
  GET DIAGNOSTICS v_archived = ROW_COUNT;
  RETURN v_hot + v_archived;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_prune_collective_stamps_of_stream(UUID, INTEGER) IS
  'Issue #3028 D4 (P5): deletes a stream''s stamps, hot and archived, at or below its replay floor, at most p_limit.';

-- wh_delete_stream_archive: last word 1360, copied whole, with the archived stamps.
SELECT __SCHEMA__.drop_all_overloads('wh_delete_stream_archive');

-- Deletes a stream's archived copy for good. 1360 (#3028 D8): refused while an apply of a collective stored on the stream
-- still needs its payload (wh_collective_stream_dependents): nothing is deleted and 0 is returned; the archive stores
-- name the applies. A deletion that goes ahead moves the replay floor of the stream's records (D4, E10). 1361: the
-- stamps archived with the history go with it when the new floor has passed them; one above the floor stays, beside the
-- archive, for the replays from the floor snapshot.
-- <docs>fundamentals/events/archive-store#deleting-an-archive</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Delete_RemovesTheArchivedCopy_TheTombstoneStillBlocksReuseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRebuildSqlTests.cs:Extents_TellAStreamWhoseArchiveWasDeleted_FromOneThatNeverHadAnArchiveAsync</tests>
-- <docs>fundamentals/events/archive-store#perspective-rows</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:DeletingTheArchive_DeletesTheArchivedRowWithItAsync</tests>
-- <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:AnArchiveDeletion_OfACollectiveStreamAnApplyNeeds_IsRefused_NamingTheAppliesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:AnArchiveDeletion_RemovesItsArchivedStamps_OnlyWhenTheGatesAllowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFloorTests.cs:AnArchiveDeletion_MakesTheRowsStampsPrunableAsync</tests>
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_delete_stream_archive(p_stream_id UUID)
RETURNS BIGINT AS $$
DECLARE
  v_deleted BIGINT;
  v_floor BIGINT;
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
  -- 1361 (#3028 D4): the stamps archived with the history go with it once the new floor has passed them.
  v_floor := __SCHEMA__._wh_collective_stamp_floor(p_stream_id);
  IF v_floor IS NOT NULL THEN
    DELETE FROM __SCHEMA__.wh_collective_stamps_archive a
    USING __SCHEMA__.wh_collective_models m
    WHERE a.model_key = m.model_key AND a.row_id = p_stream_id AND a.seq <= v_floor;
  END IF;
  RETURN v_deleted;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_delete_stream_archive(UUID) IS
'Deletes a stream''s archived copy for good and clears the tombstone''s locator; the tombstone itself stays, so the stream''s versions are never reused (#1736). A row that named an archive is stamped archive_deleted_at, so a rebuild can tell its lost history from a stream never archived (#1958). 299: deletes the stream''s archived perspective rows with it (#1739). Returns the archived events deleted. 1353 (#3028): closes the open absences of the stream''s archived records. 1360 (#3028 D8): refused (returns 0, deletes nothing) while an apply of a collective on the stream still needs it; a deletion that goes ahead moves the replay floor the stamp prune works to (D4). 1361: the archived stamps the new floor has passed go with the archive.';

-- wh_collective_stamp_stats: last word 1360, counting both tables.
SELECT __SCHEMA__.drop_all_overloads('wh_collective_stamp_stats');

-- The stamps' gauges (#3028 bounds rows 8 and 9): their estimated total, hot and archived (the planner's counts, kept by
-- autovacuum and ANALYZE, so reading them costs nothing whatever the tables hold), and when the oldest apply still holding
-- a stamp was applied, found by apply in creation order with one probe of each apply index per record until one holds a
-- stamp.
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:TheStep_RecordsTheStampsTotal_ThePrunableAndPruned_AndTheOldestHeldAgeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_collective_stamp_stats()
RETURNS TABLE(
  total_estimate BIGINT,
  oldest_held_applied_at TIMESTAMPTZ
) AS $$
  SELECT
    (SELECT COALESCE(sum(GREATEST(c.reltuples, 0)), 0)::BIGINT FROM pg_class c
     WHERE c.oid IN (to_regclass('__SCHEMA__.wh_collective_stamps'), to_regclass('__SCHEMA__.wh_collective_stamps_archive'))),
    (SELECT p.applied_at FROM __SCHEMA__.wh_collective_apply_progress p
     WHERE p.stamps > 0
       AND __SCHEMA__._wh_collective_apply_holds_stamps(p.apply_id)
     ORDER BY p.apply_id
     LIMIT 1);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_collective_stamp_stats() IS
  'Issue #3028 (P5): the stamps'' estimated total, hot and archived, and when the oldest apply still holding one was applied.';
