-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1277_APrefixTruncateArchivesEachEventsPlace.sql
-- Date: 2026-12-11
-- Description: A prefix truncate with archive archives each event with the origin, origin position and flags the
--              whole-stream archive records (#3054).
--
--              wh_truncate_stream_prefix(..., p_archive => true) copied an event's identity, body and version into
--              wh_event_archive and nothing of its place: no flags, no commit sequence, no origin, no origin position,
--              no insert order, no origin stream version, no derivation fingerprint. wh_archive_stream has kept all of them
--              since 262, 921 and 929. A received event's row therefore read as one this service wrote, with no position on
--              any lane, and everything that reads the archive by origin or position could not place it: the windows that
--              count archived history (1221, 1256, 1257, 1259, and the consumer's chunk fold), repair read-through (#2970)
--              and a restore (which put the event back as an unstamped local one). The path is taken by
--              IWorkCoordinator.TruncateStreamPrefixAsync with archive, by an archiving IStreamPrefixTruncator with no
--              archive store registered, and by a closed saga run's reclaim in its Archive mode.
--
--                the truncate   wh_truncate_stream_prefix: 900's definition copied whole; the archive copy writes the
--                               seven columns wh_archive_stream writes, from the same store row.
--                the backfill   _wh_backfill_prefix_archive_places: an archive row with neither an origin nor a commit
--                               sequence whose event a cut recorded as carried without its origin position
--                               (wh_unplaced_carried_events, 801) takes that record's origin, and the origin's position
--                               once the fill placed it (placed_position). That record is the only copy of a truncated
--                               event's place this service still holds. Run once, gated by the wh_settings marker
--                               prefix_archive_places_backfill_version; idempotent (it fills only rows that still have
--                               neither), bounded by the record (one primary-key probe of the archive per recorded event).
--                what stays     every other archive row with neither an origin nor a commit sequence stays as it is: its
--                               place lived only on the store row the truncate removed. The carried digest keeps an XOR
--                               fold per bucket and per epoch, not a list; the origin-position tables are written only by
--                               an object archive (800) and a purge (1175); a hop names the writing service, never its
--                               sequence. These are an event this service wrote itself, a received event that held its
--                               origin position when it was cut, and a received event cut without one before 801 recorded
--                               such cuts. Their count is recorded once in prefix_archive_places_unplaceable. The origin's
--                               windowed folds leave them out (their position is unknown), and its position answer for one
--                               is unknown (wh_origin_positions_of), which the asker records. A consumer's chunk fold names
--                               a stream whose archive holds one unfoldable (EFCoreWorkCoordinator, same change), so
--                               neither side compares that stream at stream level instead of reading a deficit no repair
--                               can fill.
--
--              Cost: seven columns more on rows the truncate already copies. The backfill reads wh_unplaced_carried_events
--              once. Nothing on the store, receive, claim or drain path.
--
--              Rolling deploys: the signature is unchanged. An instance of an earlier release keeps truncating as before
--              until it is replaced, and its rows are the ones the backfill and the unfoldable rule describe.
--
--              Number 1277: 1277 to 1279 are reserved for this change.
--
-- Reversal: reversible (the down file restores 900's definition of wh_truncate_stream_prefix and drops the backfill and its
--           two settings; the places it filled stay, which is correct)
-- Dependencies: 262, 921, 929 (the archive's place columns), 801 (wh_unplaced_carried_events), 900 (last word of
--               wh_truncate_stream_prefix)
-- Objects: wh_truncate_stream_prefix, _wh_backfill_prefix_archive_places
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ── wh_truncate_stream_prefix: last word 900, copied whole; 1277 archives each event's place ──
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
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AnArchiveOrACut_OfAStreamWhoseRestoreRequestIsOpen_IsRefusedAwaitingReplayAsync</tests>
-- <docs>fundamentals/events/event-streams#a-truncates-archive-keeps-each-events-place</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixTruncateArchiveSqlTests.cs:ATruncateWithArchive_KeepsEachEventsOriginPositionAndFlags_AsAWholeStreamArchiveDoesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceScenarioTests.cs:Scenario_RunToItsFixedPoint_ReachesTheVerdictItRecordsAsync</tests>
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

  -- 900 (#2802), (3a) Restore wait: a stream restored for the appends waiting on it stays whole until they are replayed
  -- (_wh_stream_awaits_replay, the one rule every archive, cut and end of life reads).
  IF __SCHEMA__._wh_stream_awaits_replay(p_stream_id) THEN
    RETURN QUERY SELECT 'awaiting_replay'::TEXT, 0::BIGINT;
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
  -- 1277 (#3054): each event keeps its place as wh_archive_stream (929) records it: its flags, its position on its lane
  -- (its own commit sequence, or its origin and the origin's), its insert order, the version its origin appended it at
  -- and the fingerprint its id was derived from. Before 1277 only identity, body and version were kept, so a received
  -- event read as one this service wrote, and nothing that reads the archive by origin or position could place it.
  IF p_archive THEN
    INSERT INTO __SCHEMA__.wh_event_archive
      (event_id, stream_id, aggregate_id, aggregate_type, event_type, event_data, metadata, scope, version, created_at,
       flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint)
    SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type,
           eb.event_data, eb.metadata, es.scope, es.version, es.created_at,
           es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.insert_order,
           es.origin_stream_version, es.derivation_fingerprint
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
'Gated prefix truncate of one stream through a version (close_stream until 240, #1731). Refuses with debug_skipped, blocked (unprocessed work in the range), no_carry_forward (no event above the truncate point), held (an active destruction hold in the range) or cursor_behind (a cursor in the range whose perspective still owes the boundary event). On truncated it re-anchors cursors in the range onto the boundary event, removes snapshots a rewind could no longer replay from, removes processed work rows and lapsed holds of the truncated events, and keeps their deduplication entries (#1486). At-most-once events (flags & 32), never folded, are never subtracted (214), nor are the digest-exempt types (the audit records, 216), so a prefix of only those refolds nothing and leaves the origin generation alone (263, #1891). 358: records the business time of the stream''s first event, when the prefix holds it, on the stream''s ledger row (first_event_at, #2152). 460 (#2363): carries the removed events'' digest (the bucket''s carried part, the epochs'' removed rows) instead of subtracting, refolding and bumping; returns awaiting_seal when the cut reaches history not sealed here (_wh_cut_awaits_seal); records the stream''s floor (truncated_through_version). 900 (#2802): returns awaiting_replay while the stream waits for the replay of appends it was restored for (_wh_stream_awaits_replay).'
  ' 1277 (#3054): an archiving truncate keeps each event''s flags, position on its lane, origin, insert order, origin stream version and derivation fingerprint, as wh_archive_stream does.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The places a cut's own record still holds, for archive rows an earlier truncate wrote without them.
SELECT __SCHEMA__.drop_all_overloads('_wh_backfill_prefix_archive_places');
-- <docs>fundamentals/events/event-streams#a-truncates-archive-keeps-each-events-place</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixTruncateArchiveSqlTests.cs:TheBackfill_FillsAnArchivedEventsOriginAndPlace_FromTheRecordItsCutKept_AndLeavesTheRestAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_backfill_prefix_archive_places()
RETURNS TABLE (filled BIGINT, unplaceable BIGINT)
LANGUAGE plpgsql
AS $$
DECLARE
  v_filled BIGINT;
BEGIN
  UPDATE __SCHEMA__.wh_event_archive a
  SET origin_service_id = u.origin_service_id,
      origin_commit_sequence = u.placed_position
  FROM __SCHEMA__.wh_unplaced_carried_events u
  WHERE a.event_id = u.event_id
    AND a.origin_service_id IS NULL
    AND a.commit_sequence IS NULL;
  GET DIAGNOSTICS v_filled = ROW_COUNT;

  RETURN QUERY
  SELECT v_filled, COUNT(*)::BIGINT
  FROM __SCHEMA__.wh_event_archive a
  WHERE a.origin_service_id IS NULL AND a.commit_sequence IS NULL;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_backfill_prefix_archive_places() IS
  '1277 (#3054): an archive row with neither an origin nor a commit sequence (a prefix truncate''s archive before 1277) whose event its cut recorded as carried without its origin position (wh_unplaced_carried_events) takes that record''s origin, and its placed position once placed. Answers the rows filled and the rows left with neither, whose place no record holds. Idempotent.';

DO $$
DECLARE
  v_filled BIGINT;
  v_unplaceable BIGINT;
BEGIN
  IF COALESCE((SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings
               WHERE setting_key = 'prefix_archive_places_backfill_version'), 0) >= 1 THEN
    RETURN;
  END IF;
  SELECT b.filled, b.unplaceable INTO v_filled, v_unplaceable FROM __SCHEMA__._wh_backfill_prefix_archive_places() b;
  IF v_unplaceable > 0 THEN
    RAISE NOTICE '1277: % archived event(s) hold neither an origin nor a position, and no record holds their place; a consumer''s stream-level fold names their streams unfoldable', v_unplaceable;
  END IF;
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('prefix_archive_places_unplaceable', v_unplaceable::text, 'integer',
          'Archived events a prefix truncate wrote before 1277 without their place, which no record holds (#3054): left out of the windows that count archived history.',
          NOW(), 'migration:1277_APrefixTruncateArchivesEachEventsPlace')
  ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value, updated_at = NOW(),
    updated_by = EXCLUDED.updated_by;
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('prefix_archive_places_backfill_version', '1', 'integer',
          'Gates the one-time fill of the places a prefix truncate''s archive left out (migration 1277, #3054).',
          NOW(), 'migration:1277_APrefixTruncateArchivesEachEventsPlace')
  ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value, updated_at = NOW(),
    updated_by = EXCLUDED.updated_by;
END;
$$;
