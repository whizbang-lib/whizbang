-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 911_ClosingTheBooksWaitsForARestoredStreamsReplay.sql
-- Date: 2026-12-04
-- Description: Closing a stream's books, and a policy's seal before a purge or compaction, wait while the stream waits for
--              the replay of appends it was restored for (#2808).
--
--              900 (#2802) made every path that archives, cuts or ends a stream read one rule, _wh_stream_awaits_replay:
--              not while the stream's restore request is open (Pending or Restoring), or while an AwaitingRestore dead
--              letter of it is due or being replayed. Closing the books seals the stream instead of removing its events,
--              so it did not read the rule. A seal landing while a restored stream's appends wait refuses them as sealed,
--              not as waiting for their restore (27), so they do not fold into the dead letter they came from and the
--              restore never settles cleanly.
--
--                wh_close_books               copied whole (315): answers awaiting_replay, before it appends anything,
--                                             while the rule holds. The closer reports BookCloseStatus.AwaitingReplay;
--                                             the stream stays open and a later cycle closes it.
--                wh_seal_stream_if_unchanged  copied whole (297): returns false while the rule holds, read under the
--                                             append lock, as it does for a stream appended since the policy picked it.
--                                             The policy path reads the rule through readiness first (900); this closes
--                                             the gap between that read and the seal.
--
--              wh_finalize_stream, the application's explicit IStreamFinalizer call, is not changed: it is the
--              application's own decision that the stream is done, as an explicit purge is the operator's. Every
--              framework path that calls it reads the rule first (closing the books, the closed saga run's reclaim).
--              RestoreWaitGuardTests now finds sealing paths too (a function that writes sealed_at, or calls one that
--              does) and names the finalizer as exempt with that reason.
--
--              Cost. One primary-key probe of wh_archive_restore_requests and one probe of wh_dead_letters_stream_idx per
--              close or policy seal, both rare maintenance-time calls; no append or claim path changes.
--
--              Rolling deploys. Both functions keep their signatures. An instance of the previous release maps the new
--              awaiting_replay answer to NothingToClose (its closer's default), changes nothing and retries on a later
--              cycle; a false seal is the answer it already handles (the stream is left open).
--
--              Number 911: 904 is the highest on develop; 905 to 910 are taken by changes in flight.
--
-- Dependencies: 297 (last word of wh_seal_stream_if_unchanged), 315 (last word of wh_close_books), 900
--               (_wh_stream_awaits_replay)
-- Objects: wh_close_books, wh_seal_stream_if_unchanged
-- Reversal: reversible (the down file restores both functions' 315 and 297 definitions)
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_close_books');

-- Closes p_predecessor's books: appends the closing summary (the p_closing_* values) at p_expected_last_version + 1,
-- seals the stream with p_reason, and appends the opening balance (the p_opening_* values) as the first event of
-- p_successor, all in the caller's transaction. Answers close_status and the closing summary's version:
--   nothing_to_close  the empty stream id, or a stream with no Sourced event;
--   archived          the stream is archived whole (restore it first);
--   already_sealed    the stream is sealed;
--   awaiting_replay   911 (#2808): the stream waits for the replay of appends it was restored for (_wh_stream_awaits_replay);
--   stream_changed    the stream's newest version is no longer p_expected_last_version;
--   closed            all three steps ran.
-- <docs>fundamentals/events/closing-the-books</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CloseBooksSqlTests.cs:CloseBooks_AppendsTheSummary_SealsTheStream_AndOpensTheSuccessorLinkedToItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CloseBooksSqlTests.cs:CloseBooks_AFailureOpeningTheSuccessor_LeavesThePredecessorUnsealed_AndStoresNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CloseBooksSqlTests.cs:CloseBooks_RefusesEachStreamItCannotClose_AndChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CloseBooksSqlTests.cs:CloseBooks_WaitsForTheStreamsAppendLockAsync</tests>
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:ClosingTheBooks_OrASealByPolicy_OfAStreamWhoseRestoreRequestIsOpen_WaitsAwaitingReplay_AndSealsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CloseBooksSqlTests.cs:CloseBooks_OfAStreamWhoseRestoredAppendsWait_ReportsAwaitingReplay_AndChangesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_close_books(
  p_predecessor_stream_id UUID,
  p_expected_last_version BIGINT,
  p_closing_event_id UUID,
  p_closing_aggregate_type TEXT,
  p_closing_event_type TEXT,
  p_closing_event_data JSONB,
  p_closing_metadata JSONB,
  p_closing_scope JSONB,
  p_closing_flags INTEGER,
  p_successor_stream_id UUID,
  p_opening_event_id UUID,
  p_opening_aggregate_type TEXT,
  p_opening_event_type TEXT,
  p_opening_event_data JSONB,
  p_opening_metadata JSONB,
  p_opening_scope JSONB,
  p_opening_flags INTEGER,
  p_reason TEXT,
  p_now TIMESTAMPTZ)
RETURNS TABLE(close_status TEXT, closing_version BIGINT) AS $$
DECLARE
  v_newest BIGINT;
  v_state TEXT;
  v_sealed_at TIMESTAMPTZ;
  v_version INTEGER;
  c_flags_off_the_ledger CONSTANT INTEGER := 24;  -- ephemeral (8) or a compaction origin (16): no ledger row (260)
BEGIN
  IF p_predecessor_stream_id IS NULL OR p_predecessor_stream_id = __EMPTY_UUID__::uuid THEN
    RETURN QUERY SELECT 'nothing_to_close'::TEXT, NULL::BIGINT;
    RETURN;
  END IF;

  -- The append lock every write path takes, so the version checked is the version the summary follows.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_predecessor_stream_id::text));

  SELECT l.state, l.sealed_at INTO v_state, v_sealed_at
  FROM __SCHEMA__.wh_stream_lifecycle l
  WHERE l.stream_id = p_predecessor_stream_id;

  IF v_state = 'Archived' THEN
    RETURN QUERY SELECT 'archived'::TEXT, NULL::BIGINT;
    RETURN;
  END IF;
  IF v_sealed_at IS NOT NULL THEN
    RETURN QUERY SELECT 'already_sealed'::TEXT, NULL::BIGINT;
    RETURN;
  END IF;
  -- 911 (#2808): a seal now would refuse the appends the stream was restored for with another reason than their restore,
  -- so they would not fold into their dead letter; wait, as every archive, cut and end of life does (900).
  IF __SCHEMA__._wh_stream_awaits_replay(p_predecessor_stream_id) THEN
    RETURN QUERY SELECT 'awaiting_replay'::TEXT, NULL::BIGINT;
    RETURN;
  END IF;

  SELECT MAX(es.version) INTO v_newest
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_predecessor_stream_id
    AND COALESCE(es.flags, 0) & c_flags_off_the_ledger = 0;
  IF v_newest IS NULL THEN
    RETURN QUERY SELECT 'nothing_to_close'::TEXT, NULL::BIGINT;
    RETURN;
  END IF;
  IF v_newest <> p_expected_last_version THEN
    RETURN QUERY SELECT 'stream_changed'::TEXT, NULL::BIGINT;
    RETURN;
  END IF;

  -- (1) The closing summary, the stream's last event.
  v_version := __SCHEMA__.wh_append_event(
    p_closing_event_id, p_predecessor_stream_id, p_predecessor_stream_id, p_closing_aggregate_type, p_closing_event_type,
    p_closing_event_data, p_closing_metadata, p_closing_scope, p_now, p_closing_flags);
  IF v_version <> p_expected_last_version + 1 THEN
    RAISE EXCEPTION USING
      ERRCODE = 'internal_error',
      MESSAGE = format('wh_close_books: the closing summary of stream %s was stored at version %s, not %s.',
                       p_predecessor_stream_id, v_version, p_expected_last_version + 1);
  END IF;

  -- (2) The seal: every later append to the stream is refused.
  PERFORM __SCHEMA__.wh_finalize_stream(p_predecessor_stream_id, p_reason, p_now);

  -- (3) The successor, opened by the opening balance.
  PERFORM __SCHEMA__.wh_append_event(
    p_opening_event_id, p_successor_stream_id, p_successor_stream_id, p_opening_aggregate_type, p_opening_event_type,
    p_opening_event_data, p_opening_metadata, p_opening_scope, p_now, p_opening_flags);

  RETURN QUERY SELECT 'closed'::TEXT, v_version::BIGINT;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_close_books(UUID, BIGINT, UUID, TEXT, TEXT, JSONB, JSONB, JSONB, INTEGER, UUID, UUID, TEXT, TEXT, JSONB, JSONB, JSONB, INTEGER, TEXT, TIMESTAMPTZ) IS
  'Closes a stream''s books (#1741): appends the closing summary, seals the stream and opens the successor with the '
  'opening balance, in one transaction. Answers closed, nothing_to_close, archived, already_sealed or stream_changed. '
  '911 (#2808): awaiting_replay while the stream waits for the replay of appends it was restored for (_wh_stream_awaits_replay).';

SELECT __SCHEMA__.drop_all_overloads('wh_seal_stream_if_unchanged');

-- Seals an open stream under its append lock, but only when it is still Active, unsealed and at p_last_version, the version
-- an end-of-life policy saw when it picked it. Returns whether this call sealed it. A purge or a compaction by policy seals
-- first, so an append between the pick and the purge is either stored before the seal (and the seal refused, the stream
-- being alive again) or refused by it. 911 (#2808): nor while the stream waits for the replay of appends it was restored
-- for (_wh_stream_awaits_replay): the seal would refuse them with another reason than their restore.
-- <docs>fundamentals/events/stream-end-of-life#policies</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:SealIfUnchanged_SealsAnOpenStreamAtTheVersionSeen_AndNotOneAppendedSinceOrAlreadySealedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:SealIfUnchanged_WaitsForTheStreamsAppendLockAsync</tests>
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:ClosingTheBooks_OrASealByPolicy_OfAStreamWhoseRestoreRequestIsOpen_WaitsAwaitingReplay_AndSealsNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_seal_stream_if_unchanged(p_stream_id UUID, p_last_version BIGINT, p_reason TEXT, p_now TIMESTAMPTZ)
RETURNS BOOLEAN AS $$
BEGIN
  -- The append lock every write path takes (266), so the version compared is the version stored.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));

  -- 911 (#2808): the restore wait rule (900), read under the lock, so a restore queued after the policy read readiness is
  -- still seen.
  IF __SCHEMA__._wh_stream_awaits_replay(p_stream_id) THEN
    RETURN FALSE;
  END IF;

  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET state = 'Sealed',
      sealed_at = p_now,
      sealed_reason = p_reason
  WHERE l.stream_id = p_stream_id
    AND l.state = 'Active'
    AND l.sealed_at IS NULL
    AND l.last_version = p_last_version;
  RETURN FOUND;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_seal_stream_if_unchanged(UUID, BIGINT, TEXT, TIMESTAMPTZ) IS
  'Seals an open stream under its append lock only when its newest version is still p_last_version (#1740). Returns whether '
  'it sealed. 911 (#2808): false while the stream waits for the replay of appends it was restored for.';
