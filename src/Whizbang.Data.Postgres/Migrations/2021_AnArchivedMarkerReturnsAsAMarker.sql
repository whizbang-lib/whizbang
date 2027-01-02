-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 2021_AnArchivedMarkerReturnsAsAMarker.sql
-- Date: 2027-01-02
-- Description: An archive carries what makes a superseding copy readable, and a restore brings it back (#2435).
--
--              wh_event_archive kept an event's identity, body, flags and place, but not its superseding key, group or
--              inherited slot, and not the locator of a copy that gave up its body (2020). A restored superseding copy
--              came back flagged and without its key: nothing superseded it, its digest slot was no longer the one its
--              bucket counted, and a copy that had given up its body came back as an event with no body at all, where
--              it had been read as the newest whole copy of its key.
--
--                the archive    wh_event_archive gains supersede_key, supersede_group, supersede_slot_at,
--                               supersede_slot_type, locator_kind and locator_target, all nullable and unset for every
--                               row archived until now. No row is rewritten and a row without them stores no byte for
--                               them. The flag (EventFlags.BodyNotInline, 1024) was already carried in flags.
--                the copies     wh_archive_stream (both of its copies) and wh_truncate_stream_prefix (its archiving
--                               copy) write the six columns from the event's row and its body row, in the statement
--                               that already read both.
--                the restore    wh_restore_archived_stream puts the four superseding columns back on the event's row,
--                               and gives a copy that left without content its body row again: no content, its
--                               metadata and its locator, so it is read as the newest whole copy of its key, as before
--                               the archive. An event archived with neither content nor a locator gets no body row, as
--                               before. A restored copy whose key a hot copy of its lane still counts (a prefix cut
--                               took the older copy and left the newer, which inherited the key's place) is neither
--                               given back nor folded in: the key is counted once, where it always was.
--
--              An archive written before this migration holds none of the six, and restores exactly as it did: the
--              event's row without a key, the body row only for an event archived with its content.
--
--              Integrity: a restore gives each bucket back what its archive carried (460, 1321), which was computed from
--              the rows as they were stored, key and slot included. With the key back on the restored row, the stored
--              digest and a fold of the restored rows agree again for a superseding type. The rule-semantics version
--              does not move: no rule changes, a restored row only holds again what it held.
--
--              Cost: six columns in statements that already read the row and its body; no extra statement, no scan.
--
--              Rolling deploys: the table store's archive is written by these functions, whichever release calls them.
--              The object archive's lines carry the six values from this release on: an instance of an earlier release
--              writes its lines without them, so a stream it archives to objects restores as it did before this
--              migration (a copy that gave up its body returns as an event with no body, which every reader passes
--              over).
--
-- Reversal: lossy (the down file puts the three functions back to their last words and drops the six columns; a stream
--           archived meanwhile loses the key and the locator of its superseding copies, and restores as it did before
--           this migration)
-- Dependencies: 085 (wh_event_archive), 461 (supersede_slot_at, supersede_slot_type), 1277 (wh_truncate_stream_prefix),
--               989 (wh_carried_slots), 1363 (wh_archive_stream), 1390 (wh_restore_archived_stream),
--               2020 (locator_kind, locator_target)
-- Objects: wh_event_archive, wh_archive_stream, wh_truncate_stream_prefix, wh_restore_archived_stream
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ── The archive's columns ──
ALTER TABLE __SCHEMA__.wh_event_archive ADD COLUMN IF NOT EXISTS supersede_key TEXT;
ALTER TABLE __SCHEMA__.wh_event_archive ADD COLUMN IF NOT EXISTS supersede_group TEXT;
ALTER TABLE __SCHEMA__.wh_event_archive ADD COLUMN IF NOT EXISTS supersede_slot_at BIGINT;
ALTER TABLE __SCHEMA__.wh_event_archive ADD COLUMN IF NOT EXISTS supersede_slot_type TEXT;
ALTER TABLE __SCHEMA__.wh_event_archive ADD COLUMN IF NOT EXISTS locator_kind SMALLINT;
ALTER TABLE __SCHEMA__.wh_event_archive ADD COLUMN IF NOT EXISTS locator_target UUID;

COMMENT ON COLUMN __SCHEMA__.wh_event_archive.locator_kind IS
  'The event body locator kind the event was archived with (wh_event_body.locator_kind, 2020): NULL is Inline, 3 Superseded.';
COMMENT ON COLUMN __SCHEMA__.wh_event_archive.locator_target IS
  'The event the locator named when the event was archived (wh_event_body.locator_target, 2020).';

-- ── wh_archive_stream: last word 1363, copied whole; both copies carry the superseding columns and the locator ──
SELECT __SCHEMA__.drop_all_overloads('wh_archive_stream');
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs</tests>
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampArchiveTests.cs:TheArchiveFunctionItself_MovesTheStampsAnchoredInWhatItArchivedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampArchiveTests.cs:AnArchiveThroughEitherStore_MovesTheStampsOnce_InTheArchivesOwnCallAsync</tests>
-- <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Write_ThenRestore_KeepEachEventsDerivationFingerprintAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRowsSqlTests.cs:APrefixArchive_LeavesTheRowWhereItIs_WhateverThePolicyAsync</tests>
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:ArchiveWhole_KeepsTheBucketCarried_AndARestoreTakesItBack_NothingBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Heal_ABucketWhoseWholeStreamWasCut_IsKept_NotReportedAsAPhantomAsync</tests>
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AnArchiveOrACut_OfAStreamWhoseRestoreRequestIsOpen_IsRefusedAwaitingReplayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:ARestoredStream_IsNotArchivedAgainInTheSamePass_AndItsWaitingAppendLandsOnTheNextRecoveryAsync</tests>
-- <docs>fundamentals/events/body-locator#archive-and-restore</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersededMarkerReadTests.Archive.cs:ArchiveThenRestore_OfAStreamWithAMarker_BringsItBackAsAMarker_ReadAsTheNewestWholeCopy_WithEveryDigestAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSupersededMarkerArchiveTests.cs:ArchiveToObjects_ThenRestore_BringsTheMarkerBackAsAMarker_ReadAsTheNewestWholeCopy_WithEveryDigestAsBeforeAsync</tests>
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
         flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint,
         supersede_key, supersede_group, supersede_slot_at, supersede_slot_type, locator_kind, locator_target)
      SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type,
             eb.event_data, eb.metadata, es.scope, es.version, es.created_at,
             es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.insert_order,
             es.origin_stream_version, es.derivation_fingerprint,
             -- 2021 (#2435): a superseding copy's key, group and inherited slot, and the locator of one that gave up its body.
             es.supersede_key, es.supersede_group, es.supersede_slot_at, es.supersede_slot_type, eb.locator_kind, eb.locator_target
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

    -- 900 (#2802): restore wait. A stream restored for the appends waiting on it stays hot until they are replayed; a
    -- prefix waits inside the truncate.
    IF __SCHEMA__._wh_stream_awaits_replay(p_stream_id) THEN
      RETURN QUERY SELECT 'awaiting_replay'::TEXT, 0::BIGINT, NULL::BIGINT, v_generation;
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
       flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint,
       supersede_key, supersede_group, supersede_slot_at, supersede_slot_type, locator_kind, locator_target)
    SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type,
           eb.event_data, eb.metadata, es.scope, es.version, es.created_at,
           es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.insert_order,
             es.origin_stream_version, es.derivation_fingerprint,
           -- 2021 (#2435): a superseding copy's key, group and inherited slot, and the locator of one that gave up its body.
           es.supersede_key, es.supersede_group, es.supersede_slot_at, es.supersede_slot_type, eb.locator_kind, eb.locator_target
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
    -- 1353 (#3028 addendum A.7): each collective-covered record of the stream leaves the covered set before its row is
    -- disposed: the absence records which collectives were unfinished, so its return catches up the ones that passed it.
    PERFORM __SCHEMA__._wh_collective_depart_archived(p_stream_id, v_tenant);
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

  -- 1363 (#3028 D4): the stamps anchored in the history just archived, prefix or whole stream, leave with it, in this
  -- transaction, so the hot stamps table holds only the stamps of hot history. Both archive stores stage what they
  -- archive in wh_event_archive, so the one call here serves either.
  PERFORM __SCHEMA__._wh_archive_collective_stamps(p_stream_id);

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
'Archives a stream into wh_event_archive and removes it from the hot store in one transaction (#1736). A prefix (p_through_version given) runs wh_truncate_stream_prefix with all its guards and returns its refusal unchanged; the whole stream (NULL) refuses with blocked or held, parks its cursors in wh_event_archive_cursors and leaves a tombstone (wh_stream_lifecycle state Archived, last_version, archive_locator). Every archive bumps the origin generation. Returns nothing_to_archive when the batch names no hot event, debug_skipped under debug_mode. 271: refuses a prefix through a version below 1 (not_past_first_version) and one that reaches the newest snapshot any perspective holds for the stream (snapshot_in_range), and marks the snapshots an archive covers with how far it reaches (archived_through_version) (#1738). 299: a whole-stream archive drops or archives the stream''s perspective rows by each perspective''s policy (_wh_dispose_archived_stream_rows, #1739). 460 (#2363): carries what it moves instead of deleting the buckets, refolding and bumping, so no archive bumps the generation any more; a whole stream returns awaiting_seal above the seal. 900 (#2802): returns awaiting_replay while the stream waits for the replay of appends it was restored for (_wh_stream_awaits_replay).'
  ' 921 (#2800): each event keeps the version its origin appended it at (origin_stream_version).'
  ' 929 (#2832): and the fingerprint of the inputs its id was derived from (derivation_fingerprint).'
  ' 1353 (#3028): a whole-stream archive records the absence of each collective-covered record of the stream '
  '(_wh_collective_depart_archived) before its row is disposed.'
  ' 1363 (#3028 D4): moves the stamps anchored in the history it archived beside the archive '
  '(_wh_archive_collective_stamps), in its own transaction.'
  ' 2021 (#2435): each event keeps its superseding key, group and inherited slot, and the locator of a copy that gave up its body (locator_kind, locator_target).';

-- ── wh_truncate_stream_prefix: last word 1277, copied whole; its archive carries the superseding columns and the locator ──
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
-- <docs>fundamentals/events/body-locator#archive-and-restore</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersededMarkerReadTests.Archive.cs:APrefixArchive_ThatTakesOnlyTheMarker_ThenARestore_BringsItBackBesideTheCopyItReadsAsAsync</tests>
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
       flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint,
       supersede_key, supersede_group, supersede_slot_at, supersede_slot_type, locator_kind, locator_target)
    SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type,
           eb.event_data, eb.metadata, es.scope, es.version, es.created_at,
           es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.insert_order,
           es.origin_stream_version, es.derivation_fingerprint,
           -- 2021 (#2435): a superseding copy's key, group and inherited slot, and the locator of one that gave up its body.
           es.supersede_key, es.supersede_group, es.supersede_slot_at, es.supersede_slot_type, eb.locator_kind, eb.locator_target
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
  ' 1277 (#3054): an archiving truncate keeps each event''s flags, position on its lane, origin, insert order, origin stream version and derivation fingerprint, as wh_archive_stream does.'
  ' 2021 (#2435): an archiving truncate keeps each event''s superseding key, group and inherited slot, and the locator of a copy that gave up its body.';

-- ── wh_restore_archived_stream: last word 1390, copied whole; a superseding copy returns with its key, a marker as a marker ──
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
-- <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs:ARestoredArchivedStream_NamesItsSubjectsAgain_SoTheCascadeReachesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:ArchiveWhole_KeepsTheBucketCarried_AndARestoreTakesItBack_NothingBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Restore_OfAStreamArchivedBeforeCutsCarried_FoldsItBackAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:Restore_OfAStreamArchivedAcrossTheCarryBoundary_GivesBackTheBucketsThatCarried_AndFoldsBackOnlyTheShortOneAsync</tests>
-- <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DerivedIdCollisionCategorySqlTests.cs:ARestoredEvent_IsComparedLikeAHotOneAsync</tests>
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.cs:ArchiveRestore_OfAStreamArchivedBeforeCutsCarried_RecordsOnlyItsTypes_AboveTheSealedEndTooAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceRewriteTests.cs:RestoringAnArchivedStreamOfATypeTheConsumerDoesNotConsume_LeavesItsSealWhereItWasAsync</tests>
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampArchiveTests.cs:ARestore_ReturnsTheRecordsTheArchiveMovedOut_AndBringsTheirStampsBackHotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveStampingRetentionTests.cs:H27_RowArchivedAndRestored_UnderArchiveOrDrop_BothCatchUpAsync</tests>
-- <docs>fundamentals/events/body-locator#archive-and-restore</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersededMarkerReadTests.Archive.cs:ArchiveThenRestore_OfAStreamWithAMarker_BringsItBackAsAMarker_ReadAsTheNewestWholeCopy_WithEveryDigestAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSupersededMarkerArchiveTests.cs:ArchiveToObjects_ThenRestore_BringsTheMarkerBackAsAMarker_ReadAsTheNewestWholeCopy_WithEveryDigestAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersededMarkerReadTests.Archive.cs:ARestore_OfAnArchiveWrittenBeforeLocatorsWereCarried_ReadsAsBeforeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_restore_archived_stream(p_stream_id UUID)
RETURNS TABLE(restore_status TEXT, events_restored BIGINT, origin_generation BIGINT) AS $$
DECLARE
  v_legacy BOOLEAN;   -- 460: restoring a stream archived before cuts carried
  v_folded UUID[];    -- 1321 (#3074): the restored events whose bucket carried nothing, folded back in
  v_counted UUID[];   -- 2021 (#2435): the restored superseding copies whose key a hot copy of their lane still counts
  v_generation BIGINT;
  v_ids UUID[];
  v_lanes UUID[];
  v_mins BIGINT[];
  v_maxs BIGINT[];
  v_i INTEGER;
  v_bytes BIGINT;
  v_hot_bytes BIGINT;
  v_type TEXT;
  v_tenant TEXT;
  v_first_at TIMESTAMPTZ;
  v_bucket TIMESTAMPTZ;
  v_last BIGINT;
  v_rewritten_types TEXT[];   -- 1253 (#3046): the types the restore folds back in
  c_flag_ephemeral CONSTANT INTEGER := 8;
  c_flag_at_most_once CONSTANT INTEGER := 32;
  c_flags_off_the_ledger CONSTANT INTEGER := 24;  -- ephemeral (8) or a compaction origin (16): no ledger row (260)
BEGIN
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));
  SELECT (s.setting_value)::bigint INTO v_generation
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_generation';

  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id) THEN
    -- 271 (#1738): a stream that is not archived any more (a concurrent restore put it back first) completes its restore
    -- request too, so a second restore of one stream ends the same way as the first. A tombstone whose archive was
    -- deleted is still Archived: nothing completes, and the caller reports the request Failed.
    IF NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = p_stream_id AND l.state = 'Archived') THEN
      PERFORM __SCHEMA__._wh_complete_archive_restore(p_stream_id);
    END IF;
    RETURN QUERY SELECT 'nothing_archived'::TEXT, 0::BIGINT, v_generation;
    RETURN;
  END IF;

  -- Two events at one version would break every reader of the stream: refuse and move nothing.
  IF EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_archive a
    JOIN __SCHEMA__.wh_event_store es ON es.stream_id = a.stream_id AND es.version = a.version AND es.event_id <> a.event_id
    WHERE a.stream_id = p_stream_id) THEN
    RETURN QUERY SELECT 'version_conflict'::TEXT, 0::BIGINT, v_generation;
    RETURN;
  END IF;

  -- Active again before the events go back. 266 (#1733): Sealed instead
  -- when the stream was sealed, so a restore never reopens a stream that ended.
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET state = CASE WHEN l.state = 'Archived' THEN (CASE WHEN l.sealed_at IS NOT NULL THEN 'Sealed' ELSE 'Active' END)
                   ELSE l.state END,
      archive_locator = NULL
  WHERE l.stream_id = p_stream_id;

  -- Each event at its original version and position: a restored row with its commit sequence is not stamped again,
  -- so it is not read as new by anything that follows the lanes.
  WITH restored AS (
    INSERT INTO __SCHEMA__.wh_event_store
      (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, created_at,
       flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint,
       subject_ids, supersede_key, supersede_group, supersede_slot_at, supersede_slot_type)
    SELECT a.event_id, a.stream_id, a.aggregate_id, a.aggregate_type, a.event_type, a.scope, a.version,
           COALESCE(a.created_at, a.archived_at), COALESCE(a.flags, 0), a.commit_sequence, a.origin_service_id,
           a.origin_commit_sequence, COALESCE(a.insert_order, nextval('__SCHEMA__.wh_event_insert_order_seq')),
           a.origin_stream_version, a.derivation_fingerprint,
           -- 1176 (#2980): the subjects the event's metadata names (ds), as the write path stores them (932).
           __SCHEMA__._wh_subject_ids(a.metadata),
           -- 2021 (#2435): a superseding copy returns with the key, group and inherited slot it left with, so it is
           -- counted, superseded and read as it was. An archive written before 2021 holds none, and restores as before.
           a.supersede_key, a.supersede_group, a.supersede_slot_at, a.supersede_slot_type
    FROM __SCHEMA__.wh_event_archive a
    WHERE a.stream_id = p_stream_id
    ORDER BY a.version
    ON CONFLICT DO NOTHING
    RETURNING event_id)
  SELECT COALESCE(array_agg(r.event_id), ARRAY[]::UUID[]) INTO v_ids FROM restored r;

  -- 2021 (#2435): a copy that gave up its body returns as it left: no content, its metadata, and the locator that says
  -- where the content went. An event archived with neither content nor a locator (its body was removed before the
  -- archive) gets no body row, as before.
  INSERT INTO __SCHEMA__.wh_event_body (event_id, event_data, metadata, locator_kind, locator_target)
  SELECT a.event_id, a.event_data, a.metadata, a.locator_kind, a.locator_target
  FROM __SCHEMA__.wh_event_archive a
  WHERE a.stream_id = p_stream_id AND a.event_id = ANY(v_ids)
    AND (a.event_data IS NOT NULL OR a.locator_kind IS NOT NULL) AND a.metadata IS NOT NULL
  ON CONFLICT DO NOTHING;

  -- 460 (#2363): the restored events are taken back out of what their archive carried, so every bucket's digest and every
  -- seal stays as it was. A stream archived before 460 carried nothing: its events fold back in, its covering epochs
  -- refold and the generation is bumped below, as before.
  -- 1321 (#3074): decided per bucket: every bucket that carried its events gives them back with their removal, and only a
  -- bucket that carried nothing (a stream archived before 460) folds its events back in.
  -- 2021 (#2435): a restored superseding copy returns with its key. When a copy of that key stayed hot in its lane (a
  -- prefix cut took the older copy and left the newer), the cut handed the key's place on to the copy that stayed and
  -- carried nothing for it (461, 989: no carried-slot record), so the key is still counted there: the restored copy is
  -- neither given back nor folded in, or the key would be counted twice. It is its lane's oldest copy again, at the
  -- place the hot copy inherited from it, so every recompute agrees with the stored digest.
  SELECT COALESCE(array_agg(es.event_id), ARRAY[]::UUID[]) INTO v_counted
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(v_ids)
    AND es.supersede_key IS NOT NULL
    AND EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store h
      WHERE h.stream_id = es.stream_id
        AND COALESCE(h.supersede_group, h.event_type) = COALESCE(es.supersede_group, es.event_type)
        AND h.supersede_key = es.supersede_key
        AND h.origin_service_id IS NOT DISTINCT FROM es.origin_service_id
        AND h.event_id <> ALL(v_ids))
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_carried_slots cs
      WHERE cs.lane = COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AND cs.stream_id = es.stream_id
        AND cs.slot_group = COALESCE(es.supersede_group, es.event_type) AND cs.slot_key = es.supersede_key);

  v_folded := __SCHEMA__._wh_uncarry_restored_by_bucket(
    ARRAY(SELECT r.event_id FROM unnest(v_ids) AS r(event_id) WHERE r.event_id <> ALL(v_counted)), NOW());
  v_legacy := cardinality(v_folded) > 0;
  IF v_legacy THEN
    -- Fold the restored rows back in with the chain's own predicates.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(COALESCE(es.scope ->> 't', '')),
      array_agg(es.event_type), array_agg(es.stream_id), array_agg(es.event_id), 'fold', NOW())
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_folded)
      AND __DIGEST_ELIGIBLE_V2__(es);

    SELECT array_agg(t.lane), array_agg(t.mn), array_agg(t.mx)
    INTO v_lanes, v_mins, v_maxs
    FROM (
      SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane,
             MIN(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS mn,
             MAX(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS mx
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(v_folded)
        AND __DIGEST_ELIGIBLE_V2__(es)
      GROUP BY 1
    ) t
    WHERE t.mn IS NOT NULL;

    IF v_lanes IS NOT NULL THEN
      -- 1253 (#3046): the part above the local lane's sealed end is recorded for the types folded back in (and those
      -- sharing a superseding key with one of them, whose slot a restored copy can take), not for every type.
      SELECT __SCHEMA__._wh_rewritten_types_of(array_agg(es.event_id)) INTO v_rewritten_types
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(v_folded)
        AND __DIGEST_ELIGIBLE_V2__(es);
      FOR v_i IN 1 .. array_length(v_lanes, 1) LOOP
        PERFORM __SCHEMA__._wh_refold_epochs_covering_types(v_lanes[v_i], v_mins[v_i], v_maxs[v_i], v_rewritten_types);
      END LOOP;
    END IF;
  END IF;

  -- The parked cursors return as they were; a cursor a perspective has made since is kept.
  INSERT INTO __SCHEMA__.wh_perspective_cursors
  SELECT (jsonb_populate_record(NULL::__SCHEMA__.wh_perspective_cursors, p.cursor_row)).*
  FROM __SCHEMA__.wh_event_archive_cursors p
  WHERE p.stream_id = p_stream_id
  ON CONFLICT DO NOTHING;

  DELETE FROM __SCHEMA__.wh_event_archive_cursors p WHERE p.stream_id = p_stream_id;
  -- 1390 (#3028 A.7): a record moved out before absences existed is recorded as having left at the stamping floor.
  PERFORM __SCHEMA__._wh_collective_depart_unrecorded(p_stream_id);
  -- 299 (#1739): the perspective rows the archive moved out of their tables come back with the events.
  PERFORM __SCHEMA__._wh_restore_archived_stream_rows(p_stream_id);
  -- 1390 (#3028 A.7, D4): the records the archive moved out have returned, so what passed them while away is caught up
  -- (their cursors, back above, are flagged for it), and the stamps kept beside the archive come back with the history
  -- they are anchored in.
  PERFORM __SCHEMA__._wh_collective_return_archived(p_stream_id);
  PERFORM __SCHEMA__._wh_return_archived_collective_stamps(p_stream_id);
  DELETE FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id;

  IF v_legacy THEN
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
  SELECT (s.setting_value)::bigint INTO v_generation
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_generation';

  -- The ledger row ends Active and counts the bytes that came back. A stream with no row gets one, by 260's rules.
  SELECT COALESCE(SUM(b.sz) FILTER (WHERE b.restored), 0), COALESCE(SUM(b.sz), 0) INTO v_bytes, v_hot_bytes
  FROM (
    SELECT es.event_id = ANY(v_ids) AS restored,
           COALESCE(pg_column_size(eb.event_data), 0) + COALESCE(pg_column_size(eb.metadata), 0) AS sz
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = p_stream_id AND COALESCE(es.flags, 0) & c_flags_off_the_ledger = 0
  ) b;
  SELECT es.aggregate_type, es.scope ->> 't', es.created_at INTO v_type, v_tenant, v_first_at
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id
  ORDER BY (COALESCE(es.flags, 0) & c_flags_off_the_ledger <> 0), es.version
  LIMIT 1;
  SELECT MAX(es.version), date_trunc('hour', MAX(es.created_at), 'UTC') INTO v_last, v_bucket
  FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id;

  INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
    (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes, state,
     archive_locator, origin_generation)
  VALUES (p_stream_id, v_type, v_tenant, v_first_at, v_bucket, v_last, v_hot_bytes, 'Active', NULL, v_generation)
  ON CONFLICT (stream_id) DO UPDATE SET
    state = CASE WHEN l.state = 'Archived' THEN (CASE WHEN l.sealed_at IS NOT NULL THEN 'Sealed' ELSE 'Active' END)
                 ELSE l.state END,
    last_version = GREATEST(l.last_version, EXCLUDED.last_version),
    last_appended_bucket = GREATEST(l.last_appended_bucket, EXCLUDED.last_appended_bucket),
    approx_bytes = l.approx_bytes + v_bytes,

    archive_locator = NULL,
    origin_generation = EXCLUDED.origin_generation;

  -- 271 (#1738): whoever asked for this restore, the stream's restore request is Restored, its AwaitingRestore dead
  -- letters are due for the recovery worker, and its snapshots no longer read through an archive.
  PERFORM __SCHEMA__._wh_complete_archive_restore(p_stream_id);

  RETURN QUERY SELECT 'restored'::TEXT, cardinality(v_ids)::BIGINT, v_generation;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_restore_archived_stream(UUID) IS
'Puts a stream''s archived events back into the hot store at their original versions and commit positions, refolds their digests and sealed epochs, returns parked cursors, marks the stream Active (266: Sealed when it was sealed, #1733), deletes the archived copy and bumps the origin generation (#1736). Refuses with version_conflict when a hot event holds an archived version; nothing_archived when there is nothing to restore. 271: completes the stream''s restore request, makes its AwaitingRestore dead letters due and clears its snapshots'' archive marks, on a restore and on a nothing_archived of a stream no longer archived (#1738). 299: returns the perspective rows the archive moved out of their tables (#1739). 460 (#2363): takes the restored events back out of what their archive carried; only a stream archived before 460 folds them in, refolds and bumps. 1253 (#3046): that refold records the part above the sealed end for the types restored, not for every type. 1321 (#3074): decided per bucket: a bucket that carried its events gives them back, and only a short one folds its events back in, refolds and bumps.'
  ' 1390 (#3028): returns the records the archive moved out (_wh_collective_return_archived) and brings the stamps kept '
  'beside the archive back to the hot table (_wh_return_archived_collective_stamps).'
  ' 2021 (#2435): a superseding copy returns with its key, group and inherited slot, and a copy that gave up its body returns without content, with its locator.';
