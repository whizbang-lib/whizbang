-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1360_ACollectiveStreamKeepsItsHistoryWhileStampsNeedIt.sql
-- Date: 2026-12-14
-- Description: Stamp retention and the collective-stream retention gates (#3028, phase 5; #3031). Stamps live until no
--              replay of their record can start below them (D4), a collective's stream keeps its history while any apply
--              of it still needs the payload (D8), and an apply record stays while a stamp names it (E30).
--
--                ix_collective_stamps_apply   (new) the stamps by their apply: every "does this apply still hold a
--                                 stamp" question is one index read, never the stamps count on the apply record, which
--                                 is an upper bound (rows selected, not rows stamped)
--                wh_collective_apply_progress.collective_stream_id   (new column, filled on insert by a trigger from the
--                                 collective's stored event, hot or archived; existing records backfilled) the stream the
--                                 collective is stored on, so a gate finds a stream's applies whichever store holds it
--                                 now, a blob archive included
--                _wh_prune_collective_absences_of_stream   the EXTENSION POINT for pruning closed, caught-up absences
--                                 below a stream's floor, in the stamp prune's batch: nothing here; phase 4 fills it
--                _wh_collective_apply_awaits_return   the EXTENSION POINT for open absences (#3028 addendum A.7): false
--                                 here; phase 4 redefines it whole to answer whether an open absence of the apply's
--                                 model may still need the apply when its record returns. The sweep and the gate ask it
--                wh_collective_stream_dependents   the applies of the collectives stored on the given streams that still
--                                 need their payload: one holding a stamp, one an open absence awaits, or a stamped one
--                                 still unfinished (it will stamp). Ordered by stream and apply
--                wh_collective_retention_losses   (new) the loss report a forced purge of a collective stream records,
--                                 one row per apply it took the payload of; the apply records payload_lost_at too
--                wh_record_collective_retention_losses   records (or, in a dry run, counts) those losses
--                wh_delete_collective_stamps_of_streams   the stamps of purged records go with their streams
--                _wh_collective_stamp_floor   the replay floor of a stream's records, as a stamp mark: NULL while the
--                                 stream keeps its history (a replay can start from its first event), else the lowest
--                                 stamp mark of the snapshots a replay can still start from (per perspective its
--                                 snapshots no archive covers, or, when it has none, the covered ones at or above the
--                                 archive's cut), and every stamp when no snapshot can start one
--                _wh_prune_collective_stamps_of_stream   deletes a stream's stamps at or below its floor, never one
--                                 above it, at most p_limit (NULL: all)
--                wh_prune_collective_stamps   one bounded batch of the stamp prune: the stream lifecycle ledger in
--                                 key order from the cursor it keeps in wh_settings (collective_stamp_prune_cursor), at
--                                 most p_limit ledger rows read and p_limit stamps deleted, pruning the streams whose
--                                 archive was deleted; a stream the budget stopped in is taken again first. The pass
--                                 wraps when it reaches the end. The ledger gains no index (its appends stay heap-only)
--                wh_collective_stamp_stats   the stamps' estimated total and when the oldest apply still holding one
--                                 was applied, for the prune step's gauges
--                wh_delete_stream_archive   (last word 1353, copied whole) refused while an apply of a collective in the
--                                 stream still needs it: deletes nothing and returns 0. A deletion that goes ahead moves
--                                 the floor of the stream's records; the prune step takes the stamps below it
--                reap_unbounded_ledgers   (last word 440, copied whole) the apply-record sweep keeps a record a stamp
--                                 still names, or that an open absence may still need
--
--              Collective streams are never purged automatically (D8): nothing in maintenance deletes an archive or purges
--              a stream. An operator's purge is refused by the purger (naming the applies) unless forced, which records
--              the loss report.
--
--              Cost: one index entry per stamp (about 22 bytes per stamp, +5% WAL on the stamping batch, #3028 section
--              5); one primary-key read per apply record created (the trigger). The prune runs in maintenance only.
--
-- Reversal: reversible (the down file puts wh_delete_stream_archive and reap_unbounded_ledgers back to 1353 and 440, and
--           drops the rest; the loss report is dropped with its table).
-- Dependencies: 1352 (wh_collective_stamps, wh_collective_models, the apply-record columns, stamp_mark), 1353
--               (wh_delete_stream_archive, wh_collective_absences), 440 (reap_unbounded_ledgers), 274 (archive_deleted_at), 271
--               (archived_through_version), 105 (wh_settings)
-- Objects: ix_collective_stamps_apply, wh_collective_apply_progress.collective_stream_id,
--          _wh_collective_apply_progress_stream, wh_collective_apply_progress_stream,
--          ix_collective_apply_progress_stream, _wh_collective_apply_holds_stamps, _wh_collective_apply_awaits_return,
--          _wh_prune_collective_absences_of_stream, wh_collective_stream_dependents,
--          wh_collective_retention_losses, wh_record_collective_retention_losses, wh_delete_collective_stamps_of_streams,
--          _wh_collective_stamp_floor, _wh_prune_collective_stamps_of_stream, wh_prune_collective_stamps,
--          wh_collective_stamp_stats, wh_delete_stream_archive (last word 1353),
--          reap_unbounded_ledgers (last word 440)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- One index read answers whether an apply still holds a stamp (#3028, the 2026-12-14 note on P1: the stamps count on the
-- apply record is an upper bound, never trusted alone).
CREATE INDEX IF NOT EXISTS ix_collective_stamps_apply ON __SCHEMA__.wh_collective_stamps (apply_id);

-- The stream a collective is stored on, recorded with its apply, so a gate finds a stream's applies wherever the
-- collective is now: hot, in the archive table, or in a blob archive the database cannot read by event.
ALTER TABLE __SCHEMA__.wh_collective_apply_progress
  ADD COLUMN IF NOT EXISTS collective_stream_id UUID;

CREATE INDEX IF NOT EXISTS ix_collective_apply_progress_stream
  ON __SCHEMA__.wh_collective_apply_progress (collective_stream_id) WHERE collective_stream_id IS NOT NULL;

UPDATE __SCHEMA__.wh_collective_apply_progress p
SET collective_stream_id = COALESCE(
  (SELECT e.stream_id FROM __SCHEMA__.wh_event_store e WHERE e.event_id = p.event_id),
  (SELECT a.stream_id FROM __SCHEMA__.wh_event_archive a WHERE a.event_id = p.event_id))
WHERE p.collective_stream_id IS NULL;

SELECT __SCHEMA__.drop_all_overloads('_wh_collective_apply_progress_stream');

-- Fills an apply record's collective_stream_id when it is created: the stream the collective is stored on, read from the
-- hot store, else the archive table. A record whose collective neither holds (a test's, or a fan-out's foreign event
-- already gone) names none.
-- <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:AnApplyRecord_NamesItsCollectivesStream_HotOrArchivedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_apply_progress_stream()
RETURNS TRIGGER AS $$
BEGIN
  IF NEW.collective_stream_id IS NULL THEN
    NEW.collective_stream_id := COALESCE(
      (SELECT e.stream_id FROM __SCHEMA__.wh_event_store e WHERE e.event_id = NEW.event_id),
      (SELECT a.stream_id FROM __SCHEMA__.wh_event_archive a WHERE a.event_id = NEW.event_id));
  END IF;
  RETURN NEW;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_collective_apply_progress_stream() IS
  'Issue #3028 (P5): fills wh_collective_apply_progress.collective_stream_id from the collective''s stored event when the '
  'record is created, so the retention gates find a stream''s applies wherever the collective is now.';

DROP TRIGGER IF EXISTS wh_collective_apply_progress_stream ON __SCHEMA__.wh_collective_apply_progress;
CREATE TRIGGER wh_collective_apply_progress_stream
  BEFORE INSERT ON __SCHEMA__.wh_collective_apply_progress
  FOR EACH ROW EXECUTE FUNCTION __SCHEMA__._wh_collective_apply_progress_stream();

SELECT __SCHEMA__.drop_all_overloads('_wh_collective_apply_awaits_return');

-- ── EXTENSION POINT (#3028 phase 4) ──────────────────────────────────────────────────────────────────────────────────
-- Whether an absence of the apply's model may still need the apply: a record that left before the apply passed it
-- catches the apply up at its return, which needs the apply's record and its collective's payload. Phase 5 knows no
-- absences, so nothing awaits a return. Phase 4 (wh_collective_absences, keyed by model name) redefines this function
-- WHOLE, with the same signature, as indexed probes of the model's absences (the name is the model_key's row of
-- wh_collective_models): one still open (returned_mark IS NULL) whose left_mark the collective (p_event_id, placed by its
-- commit sequence) was committed after, or whose unfinished list names it; or one returned and still catching up
-- (caught_up_at IS NULL) whose caught_up_through is below p_apply_id. The apply-record sweep (reap_unbounded_ledgers)
-- and the collective-stream gate (wh_collective_stream_dependents) already ask it, so nothing else changes when it does.
-- <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyRecordSweepTests.cs:ARecordWithStampsOrAnOpenAbsence_IsNotSweptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:APurge_WithLiveStampsOrOpenAbsences_IsRefusedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_apply_awaits_return(p_apply_id BIGINT, p_model_key INTEGER, p_event_id UUID)
RETURNS BOOLEAN AS $$
  SELECT FALSE;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_collective_apply_awaits_return(BIGINT, INTEGER, UUID) IS
  'Issue #3028 (P5): EXTENSION POINT. Whether an open absence of the model may still need the apply at its record''s '
  'return. False until phase 4 redefines it with the absences.';

SELECT __SCHEMA__.drop_all_overloads('_wh_collective_apply_holds_stamps');

-- Whether a stamp still names the apply: one read of the stamps' apply index (ix_collective_stamps_apply), never the
-- stamps count on the apply record, which is an upper bound. The gate (wh_collective_stream_dependents), the apply-record
-- sweep (reap_unbounded_ledgers) and the stamp gauges (wh_collective_stamp_stats) all ask it, so a later migration that
-- keeps stamps in another table too (1361, beside the archive) redefines this one function.
-- <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyRecordSweepTests.cs:TheSweep_ProbesForRealStamps_NeverTrustingTheCountAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_apply_holds_stamps(p_apply_id BIGINT)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_collective_stamps s WHERE s.apply_id = p_apply_id);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_collective_apply_holds_stamps(BIGINT) IS
  'Issue #3028 (P5): whether a stamp still names the apply, by the stamps'' apply index.';

SELECT __SCHEMA__.drop_all_overloads('wh_collective_stream_dependents');

-- The applies of the collectives stored on p_stream_ids that still need their payload (#3028 D8, #3031): one that holds a
-- stamp (an index read by its apply, never the stamps count), one an open absence awaits, or a stamped one not finished
-- (it will stamp the records it has still to reach). A stream with any is never purged and its archive never deleted.
-- <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:APurge_WithLiveStampsOrOpenAbsences_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:AStampedApplyStillRunning_HoldsItsStream_AndOneWhoseStampsAreGoneDoesNotAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_collective_stream_dependents(p_stream_ids UUID[])
RETURNS TABLE(
  stream_id UUID,
  apply_id BIGINT,
  event_id UUID,
  entry_key TEXT,
  tenant TEXT,
  holds_stamps BOOLEAN,
  awaited BOOLEAN,
  unfinished BOOLEAN
) AS $$
  SELECT d.collective_stream_id, d.apply_id, d.event_id, d.entry_key, d.tenant, d.holds_stamps, d.awaited, d.unfinished
  FROM (
    SELECT p.collective_stream_id, p.apply_id, p.event_id, p.entry_key, p.tenant,
           __SCHEMA__._wh_collective_apply_holds_stamps(p.apply_id) AS holds_stamps,
           __SCHEMA__._wh_collective_apply_awaits_return(p.apply_id, p.model_key, p.event_id) AS awaited,
           (p.stamped AND NOT p.completed) AS unfinished
    FROM __SCHEMA__.wh_collective_apply_progress p
    WHERE p.collective_stream_id = ANY(p_stream_ids)) d
  WHERE d.holds_stamps OR d.awaited OR d.unfinished
  ORDER BY d.collective_stream_id, d.apply_id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_collective_stream_dependents(UUID[]) IS
  'Issue #3028 D8 (P5): the applies of the collectives on the given streams that still need their payload: holding a '
  'stamp, awaited by an open absence, or stamped and unfinished. Such a stream is never purged or its archive deleted.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_collective_retention_losses (
  loss_id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
  recorded_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  operation TEXT NOT NULL,
  operation_id UUID,
  requested_by TEXT NOT NULL,
  reason TEXT NOT NULL,
  stream_id UUID NOT NULL,
  apply_id BIGINT NOT NULL,
  collective_id UUID NOT NULL,
  entry_key TEXT NOT NULL,
  tenant TEXT,
  held_stamps BOOLEAN NOT NULL,
  awaited BOOLEAN NOT NULL,
  unfinished BOOLEAN NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_collective_retention_losses IS
  'Issue #3028 D8 (P5): the loss report of a forced purge of a collective''s stream: one row per apply whose payload it '
  'took while the apply still needed it (holding stamps, awaited by an absence, or unfinished), with who forced it and why.';

SELECT __SCHEMA__.drop_all_overloads('wh_record_collective_retention_losses');

-- Records the loss report of a forced purge of p_stream_ids: one row per dependent apply (wh_collective_stream_dependents),
-- and payload_lost_at on its apply record. A dry run records nothing and counts the same rows. Returns the losses.
-- <docs>fundamentals/messaging/collective-events#forcing-a-purge</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:AForcedPurge_RecordsALossReport_AndPurgesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:AForcedDryRun_CountsTheLosses_AndRecordsNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_collective_retention_losses(
  p_stream_ids UUID[],
  p_operation TEXT,
  p_operation_id UUID,
  p_requested_by TEXT,
  p_reason TEXT,
  p_dry_run BOOLEAN)
RETURNS BIGINT AS $$
DECLARE
  v_losses BIGINT;
BEGIN
  IF p_dry_run THEN
    SELECT count(*) INTO v_losses FROM __SCHEMA__.wh_collective_stream_dependents(p_stream_ids);
    RETURN v_losses;
  END IF;
  WITH lost AS (
    INSERT INTO __SCHEMA__.wh_collective_retention_losses (
      operation, operation_id, requested_by, reason, stream_id, apply_id, collective_id, entry_key, tenant,
      held_stamps, awaited, unfinished)
    SELECT p_operation, p_operation_id, p_requested_by, p_reason, d.stream_id, d.apply_id, d.event_id, d.entry_key,
           d.tenant, d.holds_stamps, d.awaited, d.unfinished
    FROM __SCHEMA__.wh_collective_stream_dependents(p_stream_ids) d
    RETURNING apply_id
  ), marked AS (
    UPDATE __SCHEMA__.wh_collective_apply_progress p
    SET payload_lost_at = COALESCE(p.payload_lost_at, NOW())
    FROM lost l
    WHERE p.apply_id = l.apply_id
  )
  SELECT count(*) INTO v_losses FROM lost;
  RETURN v_losses;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_collective_retention_losses(UUID[], TEXT, UUID, TEXT, TEXT, BOOLEAN) IS
  'Issue #3028 D8 (P5): records the loss report of a forced purge of collective streams (or counts it in a dry run).';

SELECT __SCHEMA__.drop_all_overloads('wh_delete_collective_stamps_of_streams');

-- The stamps of the records of p_stream_ids, every model and every life: a purged stream has no history left for any
-- replay to start from, so its stamps go with it (#3028 E5, E17). A dry run deletes nothing and counts them. Reached by
-- model, so each delete is a range of the stamps' primary key.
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

COMMENT ON FUNCTION __SCHEMA__.wh_delete_collective_stamps_of_streams(UUID[], BOOLEAN) IS
  'Issue #3028 (P5): deletes (or counts) the stamps of the records of purged streams.';

SELECT __SCHEMA__.drop_all_overloads('_wh_collective_stamp_floor');

-- The replay floor of p_stream_id's records, as a stamp mark (#3028 D4, E10, E11): every stamp of the stream at or below
-- it is folded into every snapshot a replay can still start from, and no replay starts from the stream's first event.
-- NULL while the stream keeps its history: a replay can start from its first event and needs every stamp. Once its
-- archive was deleted, a replay starts only from a snapshot: per perspective, those no archive covers when it has any
-- (a rewind refuses a covered one once the archive is gone, and a rebuild starts from the newest), else its covered
-- snapshots at or above the archive's cut (a rebuild that reads no archived data can start there). The floor is the
-- lowest stamp mark among them; a snapshot that records no stamp mark (an earlier release's, or a model with no
-- collectives) starts no replay of stamps. When no snapshot can start a replay, every stamp is below the floor.
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:AStreamThatKeepsItsHistory_HasNoFloor_SoNoStampIsPrunedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ACoveredSnapshot_IsAFloorOnlyWhenItsPerspectiveHasNoUncoveredOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:WithNoSnapshotAReplayCanStartFrom_EveryStampOfTheStreamIsBelowTheFloorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_stamp_floor(p_stream_id UUID)
RETURNS BIGINT AS $$
  WITH starts AS (
    SELECT sn.perspective_name,
           COALESCE(
             min(sn.stamp_mark) FILTER (WHERE sn.archived_through_version IS NULL),
             min(sn.stamp_mark) FILTER (WHERE sn.snapshot_version >= sn.archived_through_version)) AS mark
    FROM __SCHEMA__.wh_perspective_snapshots sn
    WHERE sn.stream_id = p_stream_id AND sn.stamp_mark IS NOT NULL
    GROUP BY sn.perspective_name
  )
  SELECT CASE
    WHEN NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle l
      WHERE l.stream_id = p_stream_id
        AND (l.archive_deleted_at IS NOT NULL OR (l.state = 'Archived' AND l.archive_locator IS NULL)))
      THEN NULL
    ELSE COALESCE((SELECT min(s.mark) FROM starts s), 9223372036854775807)
  END;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_collective_stamp_floor(UUID) IS
  'Issue #3028 D4 (P5): the replay floor of a stream''s records as a stamp mark; NULL while the stream keeps its history.';

SELECT __SCHEMA__.drop_all_overloads('_wh_prune_collective_stamps_of_stream');

-- Deletes p_stream_id's stamps at or below its replay floor (_wh_collective_stamp_floor), never one above it, at most
-- p_limit of them (NULL: every one). Returns how many it deleted. Reached by model, so each delete is a range of the
-- stamps' primary key.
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

COMMENT ON FUNCTION __SCHEMA__._wh_prune_collective_stamps_of_stream(UUID, INTEGER) IS
  'Issue #3028 D4 (P5): deletes a stream''s stamps at or below its replay floor, never above it, at most p_limit.';

SELECT __SCHEMA__.drop_all_overloads('_wh_prune_collective_absences_of_stream');

-- ── EXTENSION POINT (#3028 phase 4) ──────────────────────────────────────────────────────────────────────────────────
-- Deletes at most p_limit absence records of p_stream_id's records that are closed and caught up (returned_mark and
-- caught_up_at set) and whose return the record's replay floor has passed: no re-decision of coverage can look below the
-- floor, so the episode no longer tells anything (#3028 addendum A.7, D4). Phase 5 knows no absences and deletes
-- nothing. Phase 4 (wh_collective_absences) redefines this function WHOLE, with the same signature; the stamp prune's
-- batch (wh_prune_collective_stamps) already calls it for every stream it examines, with the budget its stamps left, so
-- the absences are pruned in the same bounded step.
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ThePrune_AsksTheAbsencesExtensionPoint_WithTheBudgetItsStampsLeftAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_prune_collective_absences_of_stream(p_stream_id UUID, p_limit INTEGER)
RETURNS BIGINT AS $$
  SELECT 0::BIGINT;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_prune_collective_absences_of_stream(UUID, INTEGER) IS
  'Issue #3028 (P5): EXTENSION POINT. Prunes a stream''s closed, caught-up absence records below its replay floor; '
  'nothing until phase 4 redefines it with the absences.';

SELECT __SCHEMA__.drop_all_overloads('wh_prune_collective_stamps');

-- One batch of the stamp prune (#3028 D4, bounds row 8): the stream lifecycle ledger read in key order after the cursor
-- kept in wh_settings (collective_stamp_prune_cursor), each stream whose archive was deleted pruned to its floor, until
-- p_limit stamps are deleted or p_limit ledger rows read. The ledger is walked by its primary key rather than an index of
-- deleted archives, because an index naming archive_locator or archive_deleted_at would cost every append its heap-only
-- update (StreamLifecycleLedgerSqlTests); a pass is therefore as long as the ledger, at p_limit rows a batch.
-- A stream the budget stopped in, with stamps below its floor left, is the first the next batch takes. When the pass
-- reaches the last stream the cursor is cleared and the next batch starts the walk again. Each stream's closed, caught-up
-- absence records below its floor go too, within the budget its stamps left (_wh_prune_collective_absences_of_stream,
-- phase 4's to fill). Returns what it deleted, the
-- stamps below the floor left in the stream it stopped in (at most p_limit), the streams it examined and whether its pass
-- reached the end. One call is one transaction: the caller calls it once per batch.
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ThePrune_RefusesAboveTheFloor_AndStopsAtItsBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ThePrune_ExaminesAtMostItsBudgetOfStreams_AndResumesAfterThemAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_prune_collective_stamps(p_limit INTEGER)
RETURNS TABLE(
  pruned BIGINT,
  left_in_stream BIGINT,
  streams_examined INTEGER,
  done BOOLEAN,
  absences_pruned BIGINT
) AS $$
DECLARE
  v_absences BIGINT := 0;
  v_cursor UUID;
  v_resume UUID;
  v_stream UUID;
  v_ledger RECORD;
  v_floor BIGINT;
  v_pruned BIGINT := 0;
  v_left BIGINT := 0;
  v_examined INTEGER := 0;
BEGIN
  IF p_limit IS NULL OR p_limit < 1 THEN
    RAISE EXCEPTION 'wh_prune_collective_stamps: p_limit must be at least 1, was %', p_limit;
  END IF;
  SELECT NULLIF(s.setting_value, '')::UUID INTO v_cursor
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'collective_stamp_prune_cursor';
  v_resume := v_cursor;

  FOR v_ledger IN
    SELECT l.stream_id,
           (l.archive_deleted_at IS NOT NULL OR (l.state = 'Archived' AND l.archive_locator IS NULL)) AS archive_deleted
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE v_cursor IS NULL OR l.stream_id > v_cursor
    ORDER BY l.stream_id
    LIMIT p_limit
  LOOP
    v_examined := v_examined + 1;
    v_stream := v_ledger.stream_id;
    IF NOT v_ledger.archive_deleted THEN
      v_resume := v_stream;
      CONTINUE;
    END IF;
    v_pruned := v_pruned + __SCHEMA__._wh_prune_collective_stamps_of_stream(v_stream, (p_limit - v_pruned)::INTEGER);
    IF v_pruned < p_limit THEN
      v_absences := v_absences + __SCHEMA__._wh_prune_collective_absences_of_stream(v_stream, (p_limit - v_pruned)::INTEGER);
    END IF;
    IF v_pruned >= p_limit THEN
      v_floor := __SCHEMA__._wh_collective_stamp_floor(v_stream);
      SELECT count(*) INTO v_left FROM (
        SELECT 1 FROM __SCHEMA__.wh_collective_models m
        JOIN __SCHEMA__.wh_collective_stamps s ON s.model_key = m.model_key AND s.row_id = v_stream
        WHERE s.seq <= v_floor
        LIMIT p_limit) x;
      IF v_left = 0 THEN
        v_resume := v_stream;
      END IF;
      EXIT;
    END IF;
    v_resume := v_stream;
  END LOOP;

  -- The pass reached its end: every stream after the cursor was examined and none stopped the batch.
  done := v_pruned < p_limit AND v_examined < p_limit;
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('collective_stamp_prune_cursor', CASE WHEN done THEN '' ELSE COALESCE(v_resume::TEXT, '') END, 'string',
          'Issue #3028 (P5): where the stamp prune''s walk of the streams whose archive was deleted resumes; empty starts '
          'it from the first.', NOW(), 'wh_prune_collective_stamps')
  ON CONFLICT (setting_key) DO UPDATE
    SET setting_value = EXCLUDED.setting_value, updated_at = EXCLUDED.updated_at, updated_by = EXCLUDED.updated_by;

  pruned := v_pruned;
  absences_pruned := v_absences;
  left_in_stream := v_left;
  streams_examined := v_examined;
  RETURN NEXT;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_prune_collective_stamps(INTEGER) IS
  'Issue #3028 D4 (P5): one bounded batch of the stamp prune over the streams whose archive was deleted, resuming at '
  'its cursor (wh_settings collective_stamp_prune_cursor). Called once per batch by the collective-stamp-prune step.';

SELECT __SCHEMA__.drop_all_overloads('wh_collective_stamp_stats');

-- The stamps' gauges (#3028 bounds rows 8 and 9): their estimated total (the planner's count, kept by autovacuum and
-- ANALYZE, so reading it costs nothing whatever the table holds) and when the oldest apply still holding a stamp was
-- applied, found by apply in creation order with one index read per record until one holds a stamp.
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

COMMENT ON FUNCTION __SCHEMA__.wh_collective_stamp_stats() IS
  'Issue #3028 (P5): the stamps'' estimated total and when the oldest apply still holding one was applied.';

-- wh_delete_stream_archive: last word 1353, copied whole, with the collective-stream gate.
SELECT __SCHEMA__.drop_all_overloads('wh_delete_stream_archive');

-- Deletes a stream's archived copy for good. 1360 (#3028 D8): refused while an apply of a collective stored on the stream
-- still needs its payload (wh_collective_stream_dependents): nothing is deleted and 0 is returned; the archive stores
-- name the applies. A deletion that goes ahead moves the replay floor of the stream's records (D4, E10): the stamp prune
-- step then takes the stamps below it, bounded, and the deletion itself prunes nothing.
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

COMMENT ON FUNCTION __SCHEMA__.wh_delete_stream_archive(UUID) IS
'Deletes a stream''s archived copy for good and clears the tombstone''s locator; the tombstone itself stays, so the stream''s versions are never reused (#1736). A row that named an archive is stamped archive_deleted_at, so a rebuild can tell its lost history from a stream never archived (#1958). 299: deletes the stream''s archived perspective rows with it (#1739). Returns the archived events deleted. 1353 (#3028): closes the open absences of the stream''s archived records. 1360 (#3028 D8): refused (returns 0, deletes nothing) while an apply of a collective on the stream still needs it; a deletion that goes ahead moves the replay floor the stamp prune works to (D4).';

-- reap_unbounded_ledgers: last word 440, copied whole, with the apply-record sweep's E30 guard.

-- reap_unbounded_ledgers, last word 440_LedgerSweepsAreBoundedAndReturnDrainedDefaults.sql, copied whole. The change:
-- 1360 (#3028 E30) the apply-record sweep keeps a record a stamp still names, probed by the stamp's apply, and one an
-- open absence may still need (_wh_collective_apply_awaits_return).
-- <docs>fundamentals/workers/maintenance-steps#ledger-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:Log_OlderThanTheWindow_IsRemoved_YoungerIsKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:Log_ConfiguredWindow_IsHonoredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:ScheduleRuns_OlderThanTheWindow_AreRemoved_ButTheNewestRunOfEachScheduleIsKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:StreamPurgeAudit_IsKeptForeverByDefault_AndBoundedWhenConfiguredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:IntegrityLedger_IsTrimmedToTheConfiguredCount_NewestKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:DebugMode_KeepsEveryLedgerRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LogPartitionConversionTests.cs:OnceConverted_RetentionDropsPartitions_InsteadOfDeletingRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LogPartitionConversionTests.cs:AConvertedLog_WithPartitioningSwitchedOff_IsStillBoundedByTheRowDeleteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LogPartitionConversionTests.cs:OnceManaged_TheRowDeleteSweepsOnlyTheDefaultPartition_AndLeavesPartitionsToTheDropAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LogPartitionConversionTests.cs:OnceManaged_WithoutADefaultPartition_TheRowDeleteSkipsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPartitionManagerSqlTests.cs:TheLog_OnceManaged_IsSweptInItsDefaultPartitionOnlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyProgressSqlTests.cs:TheSweep_RemovesAFinishedRecordPastTheHorizon_AndKeepsAYoungerOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyProgressSqlTests.cs:TheSweep_HonorsTheConfiguredHorizonAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyProgressSqlTests.cs:TheSweep_KeepsAFinishedRecord_WhileItsWorkRowIsPendingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyProgressSqlTests.cs:TheSweep_KeepsUnfinishedAndAbandonedRecords_AndTheFinishedRecordsOfADeadLetteredCollectiveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyProgressSqlTests.cs:TheSweep_UnderDebugMode_KeepsEveryRecordAsync</tests>
-- <docs>data/event-store#retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MetadataDistillationSqlTests.cs:Retention_EachWindow_RemovesOnlyWhatIsPastItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MetadataDistillationSqlTests.cs:Retention_DebugMode_RemovesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LedgerDefaultPartitionSweepTests.cs:TheTraceSweep_IsBoundedPerCall_AndTheNextCallGoesOnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Partitioning/LedgerDefaultPartitionSweepTests.cs:ADrainedDefaultPartition_IsTruncated_AndAnotherIsLeftAloneAsync</tests>
-- <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyRecordSweepTests.cs:ARecordWithStampsOrAnOpenAbsence_IsNotSweptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyRecordSweepTests.cs:TheSweep_ProbesForRealStamps_NeverTrustingTheCountAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.reap_unbounded_ledgers(p_batch_size INTEGER DEFAULT 5000)
RETURNS TABLE(
  task_name TEXT,
  rows_affected BIGINT,
  duration_ms DOUBLE PRECISION,
  status TEXT
) AS $$
DECLARE
  v_debug_mode BOOLEAN;
  v_start TIMESTAMPTZ;
  v_rows BIGINT;
  v_batch BIGINT;
  v_log_days INTEGER;
  v_run_days INTEGER;
  v_audit_days INTEGER;
  v_ledger_max INTEGER;
  v_log_relation TEXT;
  v_log_default BOOLEAN;
  v_progress_days INTEGER;
  v_staging_days INTEGER;   -- 286
  v_trace_days INTEGER;     -- 286
  v_route_days INTEGER;     -- 286
  v_relation TEXT;          -- 286: the relation a partitioned ledger's row sweep works on
  v_max_batches INTEGER;    -- 440: batches one task deletes at most per call
  v_batches INTEGER;        -- 440
  v_capped BOOLEAN;         -- 440: the task stopped at v_max_batches with rows still past its window
  v_truncated BOOLEAN;      -- 440: a drained default partition was truncated
BEGIN
  SELECT COALESCE(
    (SELECT setting_value::BOOLEAN FROM __SCHEMA__.wh_settings WHERE setting_key = 'debug_mode'), FALSE)
    INTO v_debug_mode;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'log_retention_days'), 14)
    INTO v_log_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'schedule_run_retention_days'), 30)
    INTO v_run_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'stream_purge_audit_retention_days'), 0)
    INTO v_audit_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'integrity_ledger_max_entries'), 100000)
    INTO v_ledger_max;
  -- 286 (#1726): the staged metadata, trace and route windows.
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'metadata_staging_days'), 2)
    INTO v_staging_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'trace_retention_days'), 30)
    INTO v_trace_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'route_idle_days'), 365)
    INTO v_route_days;
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings WHERE setting_key = 'collective_apply_progress_retention_days'), 7)
    INTO v_progress_days;
  -- 440 (#2321): each task deletes at most this many batches per call, so one cycle's work is bounded however large a
  -- backlog is (a default partition holding weeks of traces was swept in one unbounded loop); the rest goes next cycle.
  SELECT GREATEST(COALESCE(
    (SELECT CASE WHEN btrim(setting_value) ~ '^[0-9]{1,9}$' THEN btrim(setting_value)::INTEGER END
     FROM __SCHEMA__.wh_settings WHERE setting_key = 'ledger_sweep_max_batches'), 20), 1)
    INTO v_max_batches;
  -- 238: the relation the wh_log row delete works on (233): wh_log itself while it is plain or partition maintenance
  -- is off; once it is partitioned and maintained, only its default partition, which holds the rows no partition
  -- covers and which no partition drop ever reaches; NULL when a maintained wh_log has no default partition.
  v_log_relation := __SCHEMA__.wh_partition_sweep_relation('wh_log');
  SELECT COALESCE((SELECT c.relispartition FROM pg_class c WHERE c.oid = to_regclass(v_log_relation)), FALSE)
    INTO v_log_default;

  -- wh_log, by logged_at (indexed, 028; a partition inherits the parent's index).
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode AND v_log_relation IS NOT NULL THEN
    LOOP
      EXECUTE format(
        'DELETE FROM %s WHERE log_id IN (SELECT l.log_id FROM %s l WHERE l.logged_at < $1 LIMIT $2)',
        v_log_relation, v_log_relation)
        USING NOW() - (v_log_days * INTERVAL '1 day'), p_batch_size;
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  -- 440 (#2321): a default partition this sweep has drained gives its space back (indexes included).
  v_truncated := FALSE;
  IF NOT v_debug_mode AND v_log_relation IS NOT NULL THEN
    v_truncated := __SCHEMA__._wh_truncate_drained_default_partition(v_log_relation);
  END IF;
  RETURN QUERY SELECT
    'purge_old_log_entries'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE
      WHEN v_debug_mode THEN 'skipped (debug_mode=true)'
      WHEN v_log_relation IS NULL THEN 'skipped (partitioned: no default partition)'
      WHEN v_log_default THEN 'ok (partitioned: the default partition only; expired partitions are dropped)'
      ELSE 'ok'
    END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;

  -- wh_schedule_runs, by fired_at, never a schedule's newest run (the (schedule_id, fired_at DESC) index, 066,
  -- answers "is there a newer run" for each candidate).
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode THEN
    LOOP
      DELETE FROM __SCHEMA__.wh_schedule_runs
      WHERE run_id IN (
        SELECT r.run_id FROM __SCHEMA__.wh_schedule_runs r
        WHERE r.fired_at < NOW() - (v_run_days * INTERVAL '1 day')
          AND EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_schedule_runs newer
            WHERE newer.schedule_id = r.schedule_id AND newer.fired_at > r.fired_at)
        LIMIT p_batch_size);
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  v_truncated := FALSE;
  RETURN QUERY SELECT
    'purge_old_schedule_runs'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;

  -- wh_stream_purge_audit, by purged_at, only when an operator set a window.
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode AND v_audit_days > 0 THEN
    DELETE FROM __SCHEMA__.wh_stream_purge_audit a
    WHERE a.purged_at < NOW() - (v_audit_days * INTERVAL '1 day');
    GET DIAGNOSTICS v_rows = ROW_COUNT;
  END IF;
  RETURN QUERY SELECT
    'purge_old_stream_purge_audit'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE
      WHEN v_debug_mode THEN 'skipped (debug_mode=true)'
      WHEN v_audit_days = 0 THEN 'kept (stream_purge_audit_retention_days=0)'
      ELSE 'ok'
    END::TEXT;

  -- wh_integrity_ledger, to its row cap, by the trim 090 shipped.
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode THEN
    v_rows := __SCHEMA__.wh_integrity_ledger_trim(v_ledger_max);
  END IF;
  RETURN QUERY SELECT
    'trim_integrity_ledger'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END::TEXT;

  -- 279: wh_collective_apply_progress, a finished record once it is past its horizon (by applied_at) and the work row
  -- of its collective is no longer pending, so a re-delivery of a pending collective still finds its finished apply.
  -- Never an abandoned record, nor a finished record of a collective that has one: those go with the dead letter.
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode THEN
    LOOP
      DELETE FROM __SCHEMA__.wh_collective_apply_progress d
      WHERE (d.event_id, d.entry_key) IN (
        SELECT p.event_id, p.entry_key FROM __SCHEMA__.wh_collective_apply_progress p
        WHERE p.completed
          AND NOT p.abandoned
          AND p.applied_at < NOW() - (v_progress_days * INTERVAL '1 day')
          -- 1360 (#3028 E30): never a record a stamp still names, probed by the stamp's apply (an index read), whatever its
          -- stamps count says; nor one an open absence of its model may still need at the row's return.
          AND NOT __SCHEMA__._wh_collective_apply_holds_stamps(p.apply_id)
          AND NOT __SCHEMA__._wh_collective_apply_awaits_return(p.apply_id, p.model_key, p.event_id)
          AND NOT EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_collective_apply_progress a
            WHERE a.event_id = p.event_id AND a.abandoned)
          AND NOT EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
            WHERE pe.event_id = p.event_id AND pe.processed_at IS NULL AND pe.perspective_name = '__collective__')
        LIMIT p_batch_size);
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  v_truncated := FALSE;
  RETURN QUERY SELECT
    'purge_collective_apply_progress'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;

  -- 286 (#1726): staged metadata maintenance has not distilled, by recorded_at, on the relation the partition manager
  -- leaves to the row sweep (the table, or its default partition once partitioned and maintained).
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  v_relation := __SCHEMA__.wh_partition_sweep_relation('wh_event_metadata_staging');
  IF NOT v_debug_mode AND v_relation IS NOT NULL THEN
    LOOP
      EXECUTE format(
        'DELETE FROM %s s WHERE (s.event_id, s.recorded_at) IN (SELECT x.event_id, x.recorded_at FROM %s x WHERE x.recorded_at < $1 LIMIT $2)',
        v_relation, v_relation)
        USING NOW() - (v_staging_days * INTERVAL '1 day'), p_batch_size;
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  -- 440 (#2321): a default partition this sweep has drained gives its space back (indexes included).
  v_truncated := FALSE;
  IF NOT v_debug_mode AND v_relation IS NOT NULL THEN
    v_truncated := __SCHEMA__._wh_truncate_drained_default_partition(v_relation);
  END IF;
  RETURN QUERY SELECT
    'purge_old_staged_metadata'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE
      WHEN v_debug_mode THEN 'skipped (debug_mode=true)'
      WHEN v_relation IS NULL THEN 'skipped (partitioned: no default partition)'
      ELSE 'ok'
    END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;

  -- 286 (#1726): traces past their window, the same way.
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  v_relation := __SCHEMA__.wh_partition_sweep_relation('wh_traces');
  IF NOT v_debug_mode AND v_relation IS NOT NULL THEN
    LOOP
      EXECUTE format(
        'DELETE FROM %s t WHERE (t.event_id, t.recorded_at) IN (SELECT x.event_id, x.recorded_at FROM %s x WHERE x.recorded_at < $1 LIMIT $2)',
        v_relation, v_relation)
        USING NOW() - (v_trace_days * INTERVAL '1 day'), p_batch_size;
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  -- 440 (#2321): a default partition this sweep has drained gives its space back (indexes included).
  v_truncated := FALSE;
  IF NOT v_debug_mode AND v_relation IS NOT NULL THEN
    v_truncated := __SCHEMA__._wh_truncate_drained_default_partition(v_relation);
  END IF;
  RETURN QUERY SELECT
    'purge_old_traces'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE
      WHEN v_debug_mode THEN 'skipped (debug_mode=true)'
      WHEN v_relation IS NULL THEN 'skipped (partitioned: no default partition)'
      ELSE 'ok'
    END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;

  -- 286 (#1726): routes not taken for route_idle_days (idx_routes_last_seen). A route still taken is never removed.
  v_start := clock_timestamp();
  v_rows := 0;
  v_batches := 0;
  v_batch := 0;
  IF NOT v_debug_mode THEN
    LOOP
      DELETE FROM __SCHEMA__.wh_routes
      WHERE route_id IN (
        SELECT r.route_id FROM __SCHEMA__.wh_routes r
        WHERE r.last_seen < NOW() - (v_route_days * INTERVAL '1 day')
        LIMIT p_batch_size);
      GET DIAGNOSTICS v_batch = ROW_COUNT;
      v_rows := v_rows + v_batch;
      v_batches := v_batches + 1;
      EXIT WHEN v_batch < p_batch_size OR v_batches >= v_max_batches;
    END LOOP;
  END IF;
  v_capped := v_batches >= v_max_batches AND v_batch = p_batch_size;
  v_truncated := FALSE;
  RETURN QUERY SELECT
    'purge_idle_routes'::TEXT, v_rows,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION,
    CASE WHEN v_debug_mode THEN 'skipped (debug_mode=true)' ELSE 'ok' END || __SCHEMA__._wh_sweep_status_note(v_capped, v_truncated)::TEXT;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.reap_unbounded_ledgers(INTEGER) IS
  'Issue #1572: bounds wh_log, wh_schedule_runs (keeping each schedule''s newest run), wh_stream_purge_audit '
  '(opt-in) and wh_integrity_ledger, in batches, from their wh_settings windows. Called by perform_maintenance. '
  'Issue #1611: skips the wh_log row delete while wh_log is partitioned and partition maintenance is enabled. '
  'Issue #1694: a partitioned and maintained wh_log is swept in its default partition only (wh_partition_sweep_relation). '
  'Issue #1969: finished collective apply records past collective_apply_progress_retention_days (default 7), once the '
  'collective''s work row is no longer pending. '
  'Issue #1726: and staged metadata past metadata_staging_days, traces past trace_retention_days (both the same '
  'way), and routes not taken for route_idle_days. '
  'Issue #2321: each task deletes at most ledger_sweep_max_batches (default 20) batches per call, saying capped when '
  'rows past its window remain, and a default partition its sweep has drained is truncated so its space returns. '
  'Issue #3028 E30 (1360): never a record a stamp still names, nor one an open absence may still need.';
