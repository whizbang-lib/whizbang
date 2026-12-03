-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 890_AClosedSagaRunIsReclaimedOnlyWhenItsBooksSaySo.sql
-- Date: 2026-12-02
-- Description: A closed saga run's progress is reclaimed only once its bookkeeping proves it is finalized past the grace
--              period, checked inside the statement that removes it (#2695; decisions 7 and 15 of the saga
--              closing-the-books design).
--
--              wh_reclaim_closed_saga_run is one statement, run in a transaction of its own. It first locks the run's
--              retained closed claim (saga-closed:{sagaName}:{sagaId} in wh_unique_emission_claims) FOR SHARE, and returns
--              not_eligible with nothing changed unless that claim exists and was taken at least the grace ago by the
--              database's own clock. The lock is held until the removal commits, so the claim the check verified cannot
--              be released or pruned in between: there is no gap between checking and deleting for anything to fall
--              into. The application never checks first; what asked for the reclaim carries no authority.
--
--              Once the gate passes, debug_mode keeps everything (debug_skipped). Otherwise, for the Delete disposition,
--              the item streams of the batch must have no unprocessed perspective work (blocked) and no active
--              destruction hold (held), the guards the prefix truncate applies to its own range; then the run stream's
--              prefix before its closing event is truncated through wh_truncate_stream_prefix (every guard of that
--              function still applies, and a refusal is returned with nothing changed) and the item streams are purged
--              whole through wh_purge_streams, which marks each one purged so a late event on it is skipped rather than
--              recreating a row. The Archive disposition seals the item streams (wh_finalize_stream; the scheduled stream
--              disposition archives them after its own grace) and archives the prefix (the truncate's archive path).
--
--              Repeatable: an item stream already marked purged is not purged again, and a prefix already truncated
--              removes nothing, so a redelivered call changes nothing. The purge audit's id is derived from the claim
--              key, so each batch of a run audits once.
--
--              The closing event is found on the run stream by its stored type (the newest event of that type), so the
--              point kept is the run's own books, not a version the caller computed.
--
--              Not on a hot path: called once per batch of a closed run, in the background, after the grace. It adds no
--              write to the claim, inbox or emit paths. Rolling deploys: a new function only; an older instance never
--              calls it, and nothing it reads or writes changes shape.
--
--              Number 890: above develop's 880 and every open pull request's migration (881).
--
-- Dependencies: 060 (wh_unique_emission_claims), 180/463 (wh_purge_streams, wh_stream_purge_markers), 266
--               (wh_finalize_stream), 460 (wh_truncate_stream_prefix), wh_settings (debug_mode)
-- Objects: wh_reclaim_closed_saga_run
-- Reversal: reversible (the down file drops the function; it holds no data, and nothing an earlier version runs calls it)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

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
