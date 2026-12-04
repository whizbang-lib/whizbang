-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 900_ARestoredStreamWaitsForItsReplay.sql (#2802): every function it redefined goes back to its earlier
-- definition, whole (wh_truncate_stream_prefix and wh_archive_stream as 460 left them, the two readiness functions as 297
-- did, _wh_complete_archive_restore as 271 did, wh_reclaim_closed_saga_run as 890 did), and the rule, the trigger and
-- the two dead-letter columns are dropped, as is the loop guard. A dead letter keeps its row; its failure count and last failure time go.

DROP TRIGGER IF EXISTS trg_wh_dead_letters_fold_awaiting_restore ON __SCHEMA__.wh_dead_letters;
SELECT __SCHEMA__.drop_all_overloads('_wh_fold_awaiting_restore_dead_letter');

-- ── wh_truncate_stream_prefix: 460's definition, whole ──
-- <docs>fundamentals/events/superseding-events#what-a-rebuild-keeps</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartedAtSqlTests.cs:Truncate_ThroughTheFirstEvent_RecordsItsBusinessTimeOnTheLedgerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/RebuildCreatedAtIntegrationTests.cs:RebuildBlueGreen_AfterAPrefixTruncate_DatesTheRowAtTheStreamsStartAsync</tests>
-- <docs>fundamentals/events/event-streams#truncating-a-stream-prefix</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:TruncateStreamPrefix_AfterMigration_IsTheOnlyNameTheTruncateGoesByAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:TruncateStreamPrefix_TheLastMigrationNamingCloseStream_AlsoDefinesTheNewNameAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:CloseStream_ConsumptionGate_BlocksThenTruncatesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:CloseStream_NoCarryForward_RefusesTotalTruncationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:CloseStream_DebugMode_SkippedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:CloseStream_ActiveDestructionHoldInsideTheRange_IsRefused_ALapsedOneIsRemovedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:CloseStream_CursorBehindABoundaryEventItsPerspectiveStillOwes_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:CloseStream_CursorOfAPerspectiveWithNothingLeftToConsume_IsReanchoredOntoTheBoundaryEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:CloseStream_RemovesEverySnapshotThatNeedsATruncatedEvent_KeepsTheExactFloorsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:CloseStream_RemovesProcessedWorkRowsOfTruncatedEvents_KeepsTheirDeduplicationEntriesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:CloseStream_Archive_MovesDetailToColdStorage_RetrievableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTableSqlTests.cs:CloseStream_TruncatingAnAtMostOnceEvent_SubtractsOnlyWhatWasFoldedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTableSqlTests.cs:CloseStream_SubtractsTruncatedRows_SurvivorDigestRemainsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTableSqlTests.cs:TruncateStreamPrefix_APrefixOfOnlyAnAuditRecord_IsNotAMutationOfFoldedHistoryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTableSqlTests.cs:TruncateStreamPrefix_APrefixHoldingAnAuditRecord_LeavesTheDigestEqualToAFreshFoldAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamCloseCompanionTests.cs:TruncateStreamPrefix_OnADapperMigratedDatabase_ReplacesCloseStreamAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamCloseCompanionTests.cs:CloseStream_OnADapperMigratedDatabase_ReanchorsTheCursor_RemovesStrandedSnapshotsAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestWritersTests.cs:TruncateStreamPrefix_SubtractsEveryLaneOfTheTruncatedEventsAsync</tests>
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Truncate_CarriesWhatItRemoves_TheDigestStaysAndNothingIsRefoldedOrBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Truncate_WritesTheStreamsFloorAsync</tests>
-- <docs>resilience/stream-integrity#a-cut-waits-for-the-seal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Truncate_OfHistoryAboveTheSeal_WaitsForIt_WhenTheGateIsOn_AndProceedsWhenItIsOffAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_truncate_stream_prefix(
  p_stream_id UUID, p_through_version BIGINT, p_archive BOOLEAN DEFAULT FALSE)
RETURNS TABLE(truncate_status TEXT, events_truncated BIGINT) AS $$
DECLARE
  v_debug BOOLEAN;
  v_blocked BIGINT;
  v_carry BIGINT;
  v_held BIGINT;
  v_boundary UUID;
  v_behind BIGINT;
  v_deleted BIGINT;
BEGIN
  -- debug_mode retains forensic history; a prefix truncate destroys detail, so skip it entirely (like the reaper).
  SELECT (setting_value = 'true') INTO v_debug FROM __SCHEMA__.wh_settings WHERE setting_key = 'debug_mode';
  IF COALESCE(v_debug, FALSE) THEN
    RETURN QUERY SELECT 'debug_skipped'::TEXT, 0::BIGINT;
    RETURN;
  END IF;

  -- (1) Consumption gate: any perspective work item for an event in this stream at/below the close point that
  -- is still UNPROCESSED blocks the close.
  SELECT count(*) INTO v_blocked
  FROM __SCHEMA__.wh_perspective_events pe
  JOIN __SCHEMA__.wh_event_store es ON es.event_id = pe.event_id
  WHERE es.stream_id = p_stream_id
    AND es.version <= p_through_version
    AND pe.processed_at IS NULL;

  IF v_blocked > 0 THEN
    RETURN QUERY SELECT 'blocked'::TEXT, 0::BIGINT;
    RETURN;
  END IF;

  -- (2) Carry-forward guard: refuse to discard a stream's entire history; there must be a surviving event
  -- above the close point (the domain's closing event / new origin).
  SELECT count(*) INTO v_carry
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id AND es.version > p_through_version;

  IF v_carry = 0 THEN
    RETURN QUERY SELECT 'no_carry_forward'::TEXT, 0::BIGINT;
    RETURN;
  END IF;

  -- Migration 212 (#1486), (3) Hold guard: an active destruction hold on an event in the range is a recorded
  -- PreDestruction decision to keep that event (Cancel, or Defer until a time not yet reached).
  SELECT count(*) INTO v_held
  FROM __SCHEMA__.wh_event_destruction_hold h
  JOIN __SCHEMA__.wh_event_store es ON es.event_id = h.event_id
  WHERE es.stream_id = p_stream_id
    AND es.version <= p_through_version
    AND h.hold_until > NOW();

  IF v_held > 0 THEN
    RETURN QUERY SELECT 'held'::TEXT, 0::BIGINT;
    RETURN;
  END IF;

  -- Migration 212 (#1486), (4) Cursor guard: a cursor inside the range moves onto the boundary event (the
  -- first survivor above the close point). The cursor is the read position (the next apply reads events with
  -- an id above it), so moving it onto a boundary event its perspective still owes would skip that event.
  -- Refuse until the perspective has consumed it.
  SELECT es.event_id INTO v_boundary
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id AND es.version > p_through_version
  ORDER BY es.version
  LIMIT 1;

  SELECT count(*) INTO v_behind
  FROM __SCHEMA__.wh_perspective_cursors c
  JOIN __SCHEMA__.wh_event_store es ON es.event_id = c.last_event_id
  JOIN __SCHEMA__.wh_perspective_events pe
    ON pe.stream_id = c.stream_id
   AND pe.perspective_name = c.perspective_name
   AND pe.event_id = v_boundary
  WHERE c.stream_id = p_stream_id
    AND es.stream_id = p_stream_id
    AND es.version <= p_through_version
    AND pe.processed_at IS NULL;

  IF v_behind > 0 THEN
    RETURN QUERY SELECT 'cursor_behind'::TEXT, 0::BIGINT;
    RETURN;
  END IF;

  -- 460 (#2363), (5) Seal gate: a cut removes only history this service has sealed (_wh_cut_awaits_seal). Asked
  -- for above the seal, it removes nothing and the caller asks again later.
  IF __SCHEMA__._wh_cut_awaits_seal(ARRAY[p_stream_id], p_through_version) THEN
    RETURN QUERY SELECT 'awaiting_seal'::TEXT, 0::BIGINT;
    RETURN;
  END IF;

  -- Archive BEFORE truncate. Same transaction as the DELETEs below => atomic: a failure here rolls back the
  -- whole close, so the detail is never lost (stays hot) nor left half-archived. Body columns come from
  -- wh_event_body (post-split every body lives there); LEFT JOIN tolerates an already-reaped body defensively.
  IF p_archive THEN
    INSERT INTO __SCHEMA__.wh_event_archive
      (event_id, stream_id, aggregate_id, aggregate_type, event_type, event_data, metadata, scope, version, created_at)
    SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type,
           eb.event_data, eb.metadata, es.scope, es.version, es.created_at
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = p_stream_id AND es.version <= p_through_version
    ON CONFLICT (event_id) DO NOTHING;
  END IF;

  -- 460 (#2363): the counted events about to go are carried, not subtracted: their contribution moves into the
  -- stream bucket's carried part and their epochs' removed rows, so the bucket's digest, every seal and the origin
  -- generation stay as they were (before 460: unfold, drop emptied buckets, refold the covering epochs, bump).
  PERFORM __SCHEMA__._wh_carry_cut(ARRAY[p_stream_id], p_through_version, NOW());

  -- Migration 212 (#1486): snapshots a rewind could restore and then not replay. Kept: a snapshot at or
  -- above the close point, and, for a perspective whose cursor is inside the range, one at or after that
  -- cursor's event (the perspective applied nothing after it). Removed: every other versioned snapshot below
  -- that floor, and a versionless snapshot on a truncated event. Runs before the re-anchor below, which moves
  -- the cursor this floor is read from.
  DELETE FROM __SCHEMA__.wh_perspective_snapshots sn
  WHERE sn.stream_id = p_stream_id
    AND (
      (sn.snapshot_version IS NULL
       AND EXISTS (
         SELECT 1 FROM __SCHEMA__.wh_event_store es
         WHERE es.event_id = sn.snapshot_event_id
           AND es.stream_id = p_stream_id
           AND es.version <= p_through_version))
      OR sn.snapshot_version < COALESCE(
        (SELECT es.version
         FROM __SCHEMA__.wh_perspective_cursors c
         JOIN __SCHEMA__.wh_event_store es ON es.event_id = c.last_event_id
         WHERE c.stream_id = p_stream_id
           AND c.perspective_name = sn.perspective_name
           AND es.stream_id = p_stream_id
           AND es.version <= p_through_version),
        p_through_version));

  -- Migration 212 (#1486): re-anchor the cursors inside the range onto the boundary event. The cursor guard
  -- above proved none of their perspectives still owes it. fk_perspective_cursors_event is ON DELETE
  -- RESTRICT on the EF Core schema, so this has to happen before the events go.
  UPDATE __SCHEMA__.wh_perspective_cursors c
  SET last_event_id = v_boundary
  FROM __SCHEMA__.wh_event_store es
  WHERE c.stream_id = p_stream_id
    AND es.event_id = c.last_event_id
    AND es.stream_id = p_stream_id
    AND es.version <= p_through_version;

  -- Migration 212 (#1486): finished work rows and lapsed destruction holds of the truncated events. The
  -- gates above proved no unprocessed work row and no active hold remains in the range.
  DELETE FROM __SCHEMA__.wh_perspective_events pe
  USING __SCHEMA__.wh_event_store es
  WHERE pe.event_id = es.event_id
    AND pe.stream_id = p_stream_id
    AND pe.processed_at IS NOT NULL
    AND es.stream_id = p_stream_id
    AND es.version <= p_through_version;

  DELETE FROM __SCHEMA__.wh_event_destruction_hold h
  USING __SCHEMA__.wh_event_store es
  WHERE h.event_id = es.event_id
    AND es.stream_id = p_stream_id
    AND es.version <= p_through_version;

  -- 358 (#2152): a prefix holding the stream's first event (version 0 or 1) leaves that event's business time on the
  -- stream's ledger row, so a rebuild that writes the stream's row afresh still dates it at the stream's start. Written
  -- once, never over a value already recorded.
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET first_event_at = f.business_time
  FROM (
    SELECT COALESCE(__SCHEMA__._wh_event_business_time(eb.metadata), es.created_at) AS business_time
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = p_stream_id AND es.version <= LEAST(p_through_version, 1)
    ORDER BY es.version
    LIMIT 1
  ) f
  WHERE l.stream_id = p_stream_id AND l.first_event_at IS NULL;

  -- Truncate the detail at/below the close point: bodies first, then pointers. Cursors were re-anchored
  -- above, so fk_perspective_cursors_event (EF Core schema) no longer references anything removed here.
  DELETE FROM __SCHEMA__.wh_event_body eb
  USING __SCHEMA__.wh_event_store es
  WHERE eb.event_id = es.event_id
    AND es.stream_id = p_stream_id
    AND es.version <= p_through_version;

  DELETE FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id AND es.version <= p_through_version;
  GET DIAGNOSTICS v_deleted = ROW_COUNT;

  -- 460 (#2363): the stream's floor: nothing at or below it is held here any more, so no repair asks below it
  -- and none is stored below it. Only moves forward, as the end-of-life cut's record does (297).
  PERFORM __SCHEMA__.wh_set_stream_truncated_through(p_stream_id, p_through_version);

  RETURN QUERY SELECT 'truncated'::TEXT, v_deleted;  -- 240 (#1731): was 'closed'
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_truncate_stream_prefix(UUID, BIGINT, BOOLEAN) IS
'Gated prefix truncate of one stream through a version (close_stream until 240, #1731). Refuses with debug_skipped, blocked (unprocessed work in the range), no_carry_forward (no event above the truncate point), held (an active destruction hold in the range) or cursor_behind (a cursor in the range whose perspective still owes the boundary event). On truncated it re-anchors cursors in the range onto the boundary event, removes snapshots a rewind could no longer replay from, removes processed work rows and lapsed holds of the truncated events, and keeps their deduplication entries (#1486). At-most-once events (flags & 32), never folded, are never subtracted (214), nor are the digest-exempt types (the audit records, 216), so a prefix of only those refolds nothing and leaves the origin generation alone (263, #1891). 358: records the business time of the stream''s first event, when the prefix holds it, on the stream''s ledger row (first_event_at, #2152). 460 (#2363): carries the removed events'' digest (the bucket''s carried part, the epochs'' removed rows) instead of subtracting, refolding and bumping; returns awaiting_seal when the cut reaches history not sealed here (_wh_cut_awaits_seal); records the stream''s floor (truncated_through_version).';

-- ── wh_archive_stream: 460's definition, whole ──
SELECT __SCHEMA__.drop_all_overloads('wh_archive_stream');

-- <docs>fundamentals/events/archive-store#writing-an-archive</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Write_ThenRead_ReturnsTheEventsByteIdenticalInVersionOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Write_AFailureBetweenCopyAndTruncate_LeavesTheStreamFullyHotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Write_ARefusedPrefix_KeepsTheTruncatesStatus_AndCopiesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Write_WholeStream_LeavesATombstone_AndBumpsTheOriginGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Write_WholeStream_UnprocessedWorkOrAnActiveHold_RefusesAndMovesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Write_NothingHot_ReportsNothingToArchive_AndBumpsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Write_DebugMode_KeepsEverythingHotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Write_WholeStream_WithNoLedgerRowYet_BuildsTheTombstoneFromTheEventsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:ApproxBytes_ArchiveSubtractsWhatLeft_RestoreAddsItBackAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Write_WaitsForTheStreamsAppendLock_SoNothingIsAppendedWhileItMovesAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchiveStoreTests.cs:WholeStream_OnADapperMigratedDatabase_ArchivesAndRestoresAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRulesSqlTests.cs:Prefix_ThroughAVersionBelowOne_IsRefused_ThroughOneIsArchivedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRulesSqlTests.cs:Prefix_ReachingAPerspectivesNewestSnapshot_IsRefused_StoppingBelowItIsArchivedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRulesSqlTests.cs:Prefix_MarksTheSnapshotsAtOrBelowItsCut_AndLeavesTheNewestUnmarkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRulesSqlTests.cs:WholeStream_MarksEverySnapshotWithItsLastVersionAsync</tests>
-- <docs>fundamentals/events/archive-store#perspective-rows</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:Drop_RemovesTheRow_ItsParkedCursors_AndAllButTheLatestSnapshot_AndLeavesAnotherModelAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:Archive_MovesTheRowBesideTheEvents_AndARestoreBringsItBackExactlyAsync</tests>

-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:APrefixArchive_LeavesTheRowWhereItIs_WhateverThePolicyAsync</tests>
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:ArchiveWhole_KeepsTheBucketCarried_AndARestoreTakesItBack_NothingBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Heal_ABucketWhoseWholeStreamWasCut_IsKept_NotReportedAsAPhantomAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_archive_stream(
  p_stream_id UUID, p_through_version BIGINT, p_locator TEXT)
RETURNS TABLE(archive_status TEXT, events_archived BIGINT, last_version BIGINT, origin_generation BIGINT) AS $$
DECLARE
  v_debug BOOLEAN;
  v_last BIGINT;
  v_status TEXT;
  v_count BIGINT := 0;
  v_blocked BIGINT;
  v_held BIGINT;
  v_generation BIGINT;
  v_type TEXT;
  v_tenant TEXT;
  v_first_at TIMESTAMPTZ;
  v_bucket TIMESTAMPTZ;
  v_bytes BIGINT;
  v_kept_bytes BIGINT;
  c_flag_ephemeral CONSTANT INTEGER := 8;      -- EventFlags.Ephemeral (1 << 3), never in a sealed epoch
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), never in a sealed epoch (214)
  c_flags_off_the_ledger CONSTANT INTEGER := 24;  -- ephemeral (8) or a compaction origin (16): no ledger row (260)
BEGIN
  SELECT (s.setting_value)::bigint INTO v_generation
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_generation';

  -- 271 (#1738): a prefix always removes at least version 1, so an archived stream always shows a gap at its start
  -- (a stream's first version is 0 or 1), and a read from the start sees it without asking the archive.
  IF p_through_version IS NOT NULL AND p_through_version < 1 THEN
    RETURN QUERY SELECT 'not_past_first_version'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
    RETURN;
  END IF;

  -- debug_mode retains forensic history; an archive removes hot detail, so it is skipped like the truncate.
  SELECT (s.setting_value = 'true') INTO v_debug FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'debug_mode';
  IF COALESCE(v_debug, FALSE) THEN
    RETURN QUERY SELECT 'debug_skipped'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
    RETURN;
  END IF;

  -- The emit chains' and the direct append's per-stream key: nothing is appended to the stream while it moves.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));

  SELECT MAX(es.version) INTO v_last FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id;
  IF v_last IS NULL
     OR (p_through_version IS NOT NULL AND NOT EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_event_store es
       WHERE es.stream_id = p_stream_id AND es.version <= p_through_version)) THEN
    RETURN QUERY SELECT 'nothing_to_archive'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
    RETURN;
  END IF;

  -- 271 (#1738): a prefix never takes the newest snapshot any perspective holds for the stream, so the snapshot's event
  -- and everything after it stay hot and a rewind to it never reads the archive. Refused rather than shortened: the
  -- caller gets exactly the archive it asked for or none, and chooses a cut below the snapshot itself. A snapshot that
  -- records no version cannot be placed in the stream and is not counted.
  IF p_through_version IS NOT NULL AND EXISTS (
    SELECT 1
    FROM (
      SELECT MAX(sn.snapshot_version) AS newest
      FROM __SCHEMA__.wh_perspective_snapshots sn
      WHERE sn.stream_id = p_stream_id
        AND sn.snapshot_version IS NOT NULL
      GROUP BY sn.perspective_name
    ) latest
    WHERE latest.newest <= p_through_version) THEN
    RETURN QUERY SELECT 'snapshot_in_range'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
    RETURN;
  END IF;

  -- The stream's ledger identity by 260's rules, read while every event is still hot, for a stream the ledger has no row
  -- for yet (the backfill has not reached it): the first event's type, tenant and time, the UTC hour of the newest event.
  -- The first event that counts for the ledger, or else the first event at all, so a stream of only ephemeral events
  -- still gets a tombstone that refuses reuse of its versions.
  SELECT es.aggregate_type, es.scope ->> 't', es.created_at INTO v_type, v_tenant, v_first_at
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id
  ORDER BY (COALESCE(es.flags, 0) & c_flags_off_the_ledger <> 0), es.version
  LIMIT 1;
  SELECT date_trunc('hour', MAX(es.created_at), 'UTC') INTO v_bucket
  FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id;

  -- The body bytes the ledger counts (events on the ledger, as stored), split into what this archive moves and what
  -- stays hot, so approx_bytes keeps measuring the hot store.
  SELECT COALESCE(SUM(b.sz) FILTER (WHERE p_through_version IS NULL OR b.version <= p_through_version), 0),
         COALESCE(SUM(b.sz) FILTER (WHERE p_through_version IS NOT NULL AND b.version > p_through_version), 0)
  INTO v_bytes, v_kept_bytes
  FROM (
    SELECT es.version, COALESCE(pg_column_size(eb.event_data), 0) + COALESCE(pg_column_size(eb.metadata), 0) AS sz
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = p_stream_id AND COALESCE(es.flags, 0) & c_flags_off_the_ledger = 0
  ) b;

  IF p_through_version IS NOT NULL THEN
    -- A prefix: copy, then the gated truncate. A refusal raises WHA00 so the subtransaction undoes the copy.
    BEGIN
      INSERT INTO __SCHEMA__.wh_event_archive
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, event_data, metadata, scope, version, created_at,
         flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order)
      SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type,
             eb.event_data, eb.metadata, es.scope, es.version, es.created_at,
             es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.insert_order
      FROM __SCHEMA__.wh_event_store es
      LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
      WHERE es.stream_id = p_stream_id AND es.version <= p_through_version
      ON CONFLICT (event_id) DO NOTHING;

      SELECT t.truncate_status, t.events_truncated INTO v_status, v_count
      FROM __SCHEMA__.wh_truncate_stream_prefix(p_stream_id, p_through_version, FALSE) t;
      IF v_status <> 'truncated' THEN
        RAISE EXCEPTION USING ERRCODE = 'WHA00', MESSAGE = v_status;
      END IF;
    EXCEPTION WHEN SQLSTATE 'WHA00' THEN
      RETURN QUERY SELECT v_status, 0::BIGINT, NULL::BIGINT, v_generation;
      RETURN;
    END;
  ELSE
    -- The whole stream. Consumption gate: no perspective may still owe any of its events.
    SELECT count(*) INTO v_blocked
    FROM __SCHEMA__.wh_perspective_events pe
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = pe.event_id
    WHERE es.stream_id = p_stream_id AND pe.processed_at IS NULL;
    IF v_blocked > 0 THEN
      RETURN QUERY SELECT 'blocked'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
      RETURN;
    END IF;

    -- Hold guard: an active destruction hold is a recorded decision to keep that event hot.
    SELECT count(*) INTO v_held
    FROM __SCHEMA__.wh_event_destruction_hold h
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = h.event_id
    WHERE es.stream_id = p_stream_id AND h.hold_until > NOW();
    IF v_held > 0 THEN
      RETURN QUERY SELECT 'held'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
      RETURN;
    END IF;

    -- 460 (#2363): seal gate. A whole-stream archive removes only history this service has sealed; asked for above
    -- the seal it moves nothing and the caller asks again later. A prefix waits inside the truncate.
    IF __SCHEMA__._wh_cut_awaits_seal(ARRAY[p_stream_id], NULL) THEN
      RETURN QUERY SELECT 'awaiting_seal'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
      RETURN;
    END IF;

    INSERT INTO __SCHEMA__.wh_event_archive
      (event_id, stream_id, aggregate_id, aggregate_type, event_type, event_data, metadata, scope, version, created_at,
       flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order)
    SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type,
           eb.event_data, eb.metadata, es.scope, es.version, es.created_at,
           es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.insert_order
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = p_stream_id
    ON CONFLICT (event_id) DO NOTHING;

    -- Park the cursors: nothing hot is left for them to point at, and a restore puts them back as they were.
    INSERT INTO __SCHEMA__.wh_event_archive_cursors (stream_id, perspective_name, cursor_row)
    SELECT c.stream_id, c.perspective_name, to_jsonb(c)
    FROM __SCHEMA__.wh_perspective_cursors c
    WHERE c.stream_id = p_stream_id
    ON CONFLICT (stream_id, perspective_name) DO UPDATE SET cursor_row = EXCLUDED.cursor_row, archived_at = NOW();
    DELETE FROM __SCHEMA__.wh_perspective_cursors c WHERE c.stream_id = p_stream_id;

    -- 460 (#2363): every counted event of the stream is carried, not removed from the digest: the stream's buckets keep
    -- their digest with all of it carried, and the epochs record it as removed. Nothing is refolded (before 460: the
    -- buckets were deleted, the covering epochs refolded and the generation bumped).
    PERFORM __SCHEMA__._wh_carry_cut(ARRAY[p_stream_id], NULL, NOW());

    -- Finished work rows and lapsed holds of the stream's events; the guards above proved nothing else is left.
    DELETE FROM __SCHEMA__.wh_perspective_events pe
    WHERE pe.stream_id = p_stream_id AND pe.processed_at IS NOT NULL;

    DELETE FROM __SCHEMA__.wh_event_destruction_hold h
    USING __SCHEMA__.wh_event_store es
    WHERE h.event_id = es.event_id AND es.stream_id = p_stream_id;

    DELETE FROM __SCHEMA__.wh_event_body eb
    USING __SCHEMA__.wh_event_store es
    WHERE eb.event_id = es.event_id AND es.stream_id = p_stream_id;

    DELETE FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id;
    GET DIAGNOSTICS v_count = ROW_COUNT;
  END IF;

  -- 460 (#2363): an archive carries what it moves, so it rewrites nothing a consumer verified and bumps nothing (before
  -- 460 every archive bumped the generation). The generation it returns is the current one.
  SELECT (s.setting_value)::bigint INTO v_generation
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_generation';

  IF p_through_version IS NULL THEN
    -- The tombstone: the stream is archived through v_last, and no append may reuse a version at or below it. Nothing
    -- of it is hot, so it counts no bytes.
    INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
      (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes, state,
       archive_locator, origin_generation)
    VALUES (p_stream_id, v_type, v_tenant, v_first_at, v_bucket, v_last, 0, 'Archived', p_locator, v_generation)
    ON CONFLICT (stream_id) DO UPDATE SET
      state = 'Archived',
      last_version = GREATEST(l.last_version, EXCLUDED.last_version),
      approx_bytes = 0,
      archive_locator = EXCLUDED.archive_locator,
      origin_generation = EXCLUDED.origin_generation;

    -- 299 (#1739): the stream's rows of the perspectives whose policy is Drop or Archive leave with it, after the
    -- tombstone, which an archived row references.
    PERFORM __SCHEMA__._wh_dispose_archived_stream_rows(p_stream_id);
  ELSE
    -- A prefix: the stream stays as it was; its row records where the prefix went and stops counting its bytes.
    INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
      (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes, state,
       archive_locator, origin_generation)
    VALUES (p_stream_id, v_type, v_tenant, v_first_at, v_bucket, v_last, v_kept_bytes, 'Active', p_locator, v_generation)
    ON CONFLICT (stream_id) DO UPDATE SET
      approx_bytes = GREATEST(l.approx_bytes - v_bytes, 0),
      archive_locator = EXCLUDED.archive_locator,
      origin_generation = EXCLUDED.origin_generation;
  END IF;

  -- 271 (#1738): the snapshots the archive covers record how far it reaches, so a rewind from one of them, or a full
  -- rebuild, reads through the archive: a prefix marks those at or below its cut, a whole stream marks them all.
  UPDATE __SCHEMA__.wh_perspective_snapshots sn
  SET archived_through_version = GREATEST(COALESCE(sn.archived_through_version, 0), COALESCE(p_through_version, v_last))
  WHERE sn.stream_id = p_stream_id
    AND (p_through_version IS NULL OR sn.snapshot_version <= p_through_version);

  RETURN QUERY SELECT 'archived'::TEXT, v_count, CASE WHEN p_through_version IS NULL THEN v_last END, v_generation;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_archive_stream(UUID, BIGINT, TEXT) IS
'Archives a stream into wh_event_archive and removes it from the hot store in one transaction (#1736). A prefix (p_through_version given) runs wh_truncate_stream_prefix with all its guards and returns its refusal unchanged; the whole stream (NULL) refuses with blocked or held, parks its cursors in wh_event_archive_cursors and leaves a tombstone (wh_stream_lifecycle state Archived, last_version, archive_locator). Every archive bumps the origin generation. Returns nothing_to_archive when the batch names no hot event, debug_skipped under debug_mode. 271: refuses a prefix through a version below 1 (not_past_first_version) and one that reaches the newest snapshot any perspective holds for the stream (snapshot_in_range), and marks the snapshots an archive covers with how far it reaches (archived_through_version) (#1738). 299: a whole-stream archive drops or archives the stream''s perspective rows by each perspective''s policy (_wh_dispose_archived_stream_rows, #1739). 460 (#2363): carries what it moves instead of deleting the buckets, refolding and bumping, so no archive bumps the generation any more; a whole stream returns awaiting_seal above the seal.';

-- ── wh_stream_disposition_readiness: 297's definition, whole ──
SELECT __SCHEMA__.drop_all_overloads('wh_stream_disposition_readiness');

-- Whether each of p_stream_ids can go now, as StreamDispositionReadiness numbers it: 1 (Blocked) while a perspective owes
-- one of its events, 2 (Held) while an active destruction hold covers one, else 0 (Ready). The gates a due stream's
-- readiness reads (280), for the streams an end-of-life policy picked.
-- <docs>fundamentals/events/stream-end-of-life#policies</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:GetReadiness_ReadsTheConsumptionGateAndTheHolds_PerStreamAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_stream_disposition_readiness(p_stream_ids UUID[])
RETURNS TABLE(ready_stream_id UUID, readiness INTEGER) AS $$
BEGIN
  RETURN QUERY
  SELECT s.stream_id,
         CASE
           WHEN EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
             WHERE pe.stream_id = s.stream_id AND pe.processed_at IS NULL) THEN 1
           WHEN EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h
             JOIN __SCHEMA__.wh_event_store es ON es.event_id = h.event_id
             WHERE es.stream_id = s.stream_id AND h.hold_until > NOW()) THEN 2
           ELSE 0
         END
  FROM unnest(p_stream_ids) AS s(stream_id);
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_stream_disposition_readiness(UUID[]) IS
  'Whether each stream can go now (#1740): 0 Ready, 1 Blocked (a perspective owes an event), 2 Held (an active destruction '
  'hold). Reads only.';

-- ── wh_due_stream_dispositions: 297's definition, whole ──
SELECT __SCHEMA__.drop_all_overloads('wh_due_stream_dispositions');

-- The streams whose disposition is due at p_now, oldest first, from idx_stream_lifecycle_due, each with whether it can go,
-- as StreamDispositionReadiness numbers it: 3 (Done) when it is no longer Sealed (archived already), 1 (Blocked) while a
-- perspective owes one of its events, 2 (Held) while an active destruction hold covers one, else 0 (Ready), and with its
-- type. The same gates a whole-stream archive applies, read first so the final snapshot is taken only once every
-- perspective has consumed the stream.
-- <docs>fundamentals/events/stream-end-of-life#scheduled-disposition</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDispositionSqlTests.cs:GetDue_ReturnsTheDueStreamsOldestFirst_WithWhetherEachCanGo_AndOnlyUpToItsLimitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDispositionSqlTests.cs:Step_ArchivesASealedStreamWhole_OnceItsGraceHasPassed_AndNotBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:GetDue_CarriesEachStreamsType_SoItsDispositionIsTheTypesActionAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_due_stream_dispositions(p_now TIMESTAMPTZ, p_limit INTEGER)
RETURNS TABLE(due_stream_id UUID, readiness INTEGER, due_stream_type TEXT) AS $$
BEGIN
  RETURN QUERY
  SELECT d.stream_id,
         CASE
           WHEN d.state <> 'Sealed' THEN 3
           WHEN EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
             WHERE pe.stream_id = d.stream_id AND pe.processed_at IS NULL) THEN 1
           WHEN EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h
             JOIN __SCHEMA__.wh_event_store es ON es.event_id = h.event_id
             WHERE es.stream_id = d.stream_id AND h.hold_until > NOW()) THEN 2
           ELSE 0
         END,
         d.stream_type
  FROM (
    SELECT l.stream_id, l.state, l.disposition_due_at, l.stream_type
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.disposition_due_at <= p_now
    ORDER BY l.disposition_due_at, l.stream_id
    LIMIT p_limit
  ) d
  ORDER BY d.disposition_due_at, d.stream_id;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_due_stream_dispositions(TIMESTAMPTZ, INTEGER) IS
  'The streams whose disposition is due, oldest first, each 0 Ready, 1 Blocked (a perspective owes an event), 2 Held (an '
  'active destruction hold) or 3 Done (no longer Sealed) (#1734), with its type (#1740). Reads only.';

-- ── _wh_complete_archive_restore: 271's definition, whole ──
SELECT __SCHEMA__.drop_all_overloads('_wh_complete_archive_restore');

-- Called by every restore of a stream (wh_restore_archived_stream), whoever asked for it: the stream's request is
-- Restored, its AwaitingRestore dead letters are made due for the dead-letter recovery worker (recovery_status Pending,
-- operator_disposition None, next_recovery_at now), and its snapshots' archive marks are cleared.
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRestoreRequestSqlTests.cs:Restore_MarksTheRequestRestored_AndMakesItsDeadLettersDueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRulesSqlTests.cs:Restore_ClearsEverySnapshotsArchiveMarkAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_complete_archive_restore(p_stream_id UUID)
RETURNS VOID AS $$
DECLARE
  c_reason_awaiting CONSTANT INTEGER := 27;   -- MessageFailureReason.AwaitingRestore
BEGIN
  UPDATE __SCHEMA__.wh_archive_restore_requests r
  SET state = 'Restored', updated_at = NOW(), error = NULL
  WHERE r.stream_id = p_stream_id
    AND r.state <> 'Restored';

  UPDATE __SCHEMA__.wh_dead_letters dl
  SET recovery_status = 0,          -- Pending
      operator_disposition = 0,     -- None
      next_recovery_at = NOW()
  WHERE dl.stream_id = p_stream_id
    AND dl.failure_reason = c_reason_awaiting
    AND dl.recovered_at IS NULL
    AND dl.recovery_status = 2      -- held, as the refusal left it
    AND dl.operator_disposition IN (0, 2);

  UPDATE __SCHEMA__.wh_perspective_snapshots sn
  SET archived_through_version = NULL
  WHERE sn.stream_id = p_stream_id
    AND sn.archived_through_version IS NOT NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_complete_archive_restore(UUID) IS
  'Completes a restore of a stream (#1738): its restore request Restored, its AwaitingRestore dead letters due for the '
  'recovery worker, its snapshots'' archive marks cleared. Called by wh_restore_archived_stream.';

-- ── wh_reclaim_closed_saga_run: 890's definition, whole ──
-- <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_RunNotFinalized_IsNeverCleanedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_FinalButNotClosed_IsNeverCleanedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_ClosedInsideTheGrace_IsNeverCleanedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_GraceMeasuredOnTheDatabaseClock_NotTheHostsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_ClaimRowLockedByTheCheck_CannotBeRemovedBeforeTheDeleteCommitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_PerItemStreams_PurgesEveryItemStreamAndKeepsTheClosingEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_GeneratedSaga_TruncatesTheSagaStreamToTheClosingEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_PendingPerspectiveWork_DefersAndRetriesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_DestructionHold_DefersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_Redelivered_IsANoOpAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_Archive_SealsTheItemStreamsAndArchivesThePrefixAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_LateItemEventOnAPurgedStream_IsSkippedNotRecreatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_DebugMode_RemovesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_NoClosingEvent_RemovesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_ItemBatchWithoutTheRunStream_PurgesOnlyTheItemsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Reclaim_UnknownDisposition_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClosedRunReclaimTests.cs:Reclaim_PerItemStreams_PurgesEveryItemStreamAndKeepsTheClosingEventAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClosedRunReclaimTests.cs:Reclaim_ClaimRowLockedByTheCheck_CannotBeRemovedBeforeTheDeleteCommitsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reclaim_closed_saga_run(
  p_closed_claim_key TEXT,
  p_grace INTERVAL,
  p_saga_stream_id UUID,
  p_closing_event_type TEXT,
  p_item_stream_ids UUID[],
  p_disposition TEXT,
  p_batch_index INTEGER
) RETURNS TABLE(reclaim_status TEXT, eligible_at TIMESTAMPTZ, item_streams BIGINT, events_truncated BIGINT) AS $$
DECLARE
  v_claimed_at TIMESTAMPTZ;
  v_eligible_at TIMESTAMPTZ;
  v_debug BOOLEAN;
  v_archive BOOLEAN;
  v_items UUID[];
  v_closing_version BIGINT;
  v_truncate_status TEXT;
  v_truncated BIGINT := 0;
  v_acted BIGINT := 0;
  v_id UUID;
  v_seal TEXT;
BEGIN
  IF p_disposition IS NULL OR p_disposition NOT IN ('Delete', 'Archive') THEN
    RAISE EXCEPTION USING
      ERRCODE = 'invalid_parameter_value',
      MESSAGE = format('wh_reclaim_closed_saga_run: disposition %L is neither Delete nor Archive', p_disposition);
  END IF;
  v_archive := p_disposition = 'Archive';

  -- (1) The gate: the run's closed claim, locked so it cannot be released or pruned before this transaction commits.
  SELECT c.claimed_at INTO v_claimed_at
  FROM __SCHEMA__.wh_unique_emission_claims c
  WHERE c.claim_key = p_closed_claim_key
  FOR SHARE;

  IF NOT FOUND THEN
    RETURN QUERY SELECT 'not_eligible'::TEXT, NULL::TIMESTAMPTZ, 0::BIGINT, 0::BIGINT;
    RETURN;
  END IF;

  v_eligible_at := v_claimed_at + p_grace;
  IF v_eligible_at > NOW() THEN
    RETURN QUERY SELECT 'not_eligible'::TEXT, v_eligible_at, 0::BIGINT, 0::BIGINT;
    RETURN;
  END IF;

  -- (2) debug_mode retains forensic history: nothing is removed or moved while it is on.
  SELECT (s.setting_value = 'true') INTO v_debug FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'debug_mode';
  IF COALESCE(v_debug, FALSE) THEN
    RETURN QUERY SELECT 'debug_skipped'::TEXT, v_eligible_at, 0::BIGINT, 0::BIGINT;
    RETURN;
  END IF;

  -- The batch's item streams: distinct, never the empty stream id or the run stream, and for Delete not those already
  -- purged, so a repeated call purges nothing twice.
  SELECT COALESCE(array_agg(DISTINCT s), ARRAY[]::uuid[]) INTO v_items
  FROM unnest(COALESCE(p_item_stream_ids, ARRAY[]::uuid[])) s
  WHERE s <> __EMPTY_UUID__::uuid
    AND s IS DISTINCT FROM p_saga_stream_id
    AND (v_archive OR NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_stream_purge_markers m WHERE m.stream_id = s AND m.perspective_name = '*'));

  -- (3) Delete removes the item streams whole, so their events take the guards the truncate applies to its range:
  -- unprocessed perspective work, and an active destruction hold. Checked before anything changes.
  IF NOT v_archive AND cardinality(v_items) > 0 THEN
    IF EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.stream_id = ANY(v_items) AND pe.processed_at IS NULL) THEN
      RETURN QUERY SELECT 'blocked'::TEXT, v_eligible_at, 0::BIGINT, 0::BIGINT;
      RETURN;
    END IF;
    IF EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h
        JOIN __SCHEMA__.wh_event_store es ON es.event_id = h.event_id
        WHERE es.stream_id = ANY(v_items) AND h.hold_until > NOW()) THEN
      RETURN QUERY SELECT 'held'::TEXT, v_eligible_at, 0::BIGINT, 0::BIGINT;
      RETURN;
    END IF;
  END IF;

  -- (4) The run stream's prefix before its closing event. The truncate refuses before it changes anything, so a refusal
  -- here leaves the whole batch as it was.
  IF p_saga_stream_id IS NOT NULL THEN
    SELECT es.version INTO v_closing_version
    FROM __SCHEMA__.wh_event_store es
    WHERE es.stream_id = p_saga_stream_id AND es.event_type = p_closing_event_type
    ORDER BY es.version DESC
    LIMIT 1;

    IF v_closing_version IS NULL THEN
      RETURN QUERY SELECT 'no_closing_event'::TEXT, v_eligible_at, 0::BIGINT, 0::BIGINT;
      RETURN;
    END IF;

    SELECT t.truncate_status, t.events_truncated INTO v_truncate_status, v_truncated
    FROM __SCHEMA__.wh_truncate_stream_prefix(p_saga_stream_id, v_closing_version - 1, v_archive) t;

    IF v_truncate_status <> 'truncated' THEN
      RETURN QUERY SELECT v_truncate_status, v_eligible_at, 0::BIGINT, 0::BIGINT;
      RETURN;
    END IF;
  END IF;

  -- (5) The item streams: purged whole and marked purged, or sealed.
  IF cardinality(v_items) > 0 THEN
    IF v_archive THEN
      FOREACH v_id IN ARRAY v_items LOOP
        SELECT f.finalize_status INTO v_seal
        FROM __SCHEMA__.wh_finalize_stream(v_id, 'saga run closed: ' || p_closed_claim_key, NOW()) f;
        IF v_seal = 'sealed' THEN
          v_acted := v_acted + 1;
        END IF;
      END LOOP;
    ELSE
      PERFORM 1 FROM __SCHEMA__.wh_purge_streams(
        v_items, FALSE, md5(p_closed_claim_key)::uuid, p_batch_index,
        'whizbang:sagas', 'closed saga run reclaimed: ' || p_closed_claim_key);
      v_acted := cardinality(v_items);
    END IF;
  END IF;

  RETURN QUERY SELECT 'reclaimed'::TEXT, v_eligible_at, v_acted, COALESCE(v_truncated, 0);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_reclaim_closed_saga_run(TEXT, INTERVAL, UUID, TEXT, UUID[], TEXT, INTEGER) IS
'Reclaims one batch of a closed saga run''s progress only when its bookkeeping proves it (#2695): locks the run''s closed claim FOR SHARE and returns not_eligible (with the time the grace ends, or NULL with no claim) unless the claim is at least p_grace old by now(); debug_skipped under debug_mode. Delete: refuses with blocked or held when an item stream has unprocessed perspective work or an active destruction hold, truncates the run stream''s prefix before its closing event (wh_truncate_stream_prefix; its refusal is returned with nothing changed; no_closing_event when the stream has none) and purges the item streams (wh_purge_streams, skipping those already purged). Archive: archives the prefix and seals the item streams. Returns reclaimed with the item streams acted on and the events truncated; a repeated call changes nothing.';

SELECT __SCHEMA__.drop_all_overloads('_wh_stream_awaits_replay');
SELECT __SCHEMA__.drop_all_overloads('wh_hold_looping_restore_requests');

-- RECLAIM: not required: the two columns are an integer with a constant default and a nullable timestamp, a few bytes
--          per dead letter, on a table whose rows the retention purge removes.
ALTER TABLE __SCHEMA__.wh_dead_letters DROP COLUMN IF EXISTS last_failed_at;
-- RECLAIM: not required, as above.
ALTER TABLE __SCHEMA__.wh_dead_letters DROP COLUMN IF EXISTS failure_count;
