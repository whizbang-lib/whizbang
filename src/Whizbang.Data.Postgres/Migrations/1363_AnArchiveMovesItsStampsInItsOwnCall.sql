-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1363_AnArchiveMovesItsStampsInItsOwnCall.sql
-- Date: 2026-12-15
-- Description: The archive moves its stamps itself (#3028 D4). wh_archive_stream calls _wh_archive_collective_stamps (the
--              hook 1361 added) once it has archived a prefix or a whole stream, in the archive's own transaction, so
--              every caller of the function moves the stamps anchored in the history it archived, and each archive moves
--              them exactly once. The two archive stores no longer call the hook themselves.
--
--                wh_archive_stream   (last word 1353, copied whole) calls the hook after the archive, before the snapshots
--                                 it covers are marked
--
--              Cost: the hook's move, by the stamps' primary-key range of the stream, in the archive's transaction; the
--              stores' separate statement goes, so an archive costs one round trip fewer.
--
-- Reversal: reversible (the down file puts wh_archive_stream back to 1353, which leaves the move to its callers; a
--           release before this one calls the hook from the stores).
-- Dependencies: 1353 (wh_archive_stream), 1361 (_wh_archive_collective_stamps, wh_collective_stamps_archive)
-- Objects: wh_archive_stream (last word 1353)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- wh_archive_stream: last word 1353, copied whole, calling the stamp hook.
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
         flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint)
      SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type,
             eb.event_data, eb.metadata, es.scope, es.version, es.created_at,
             es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.insert_order,
             es.origin_stream_version, es.derivation_fingerprint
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
       flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint)
    SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type,
           eb.event_data, eb.metadata, es.scope, es.version, es.created_at,
           es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.insert_order,
             es.origin_stream_version, es.derivation_fingerprint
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
  '(_wh_archive_collective_stamps), in its own transaction.';
