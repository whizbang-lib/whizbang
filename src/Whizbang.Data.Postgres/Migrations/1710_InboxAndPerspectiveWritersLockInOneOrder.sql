-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1710_InboxAndPerspectiveWritersLockInOneOrder.sql
-- Date: 2026-12-26
-- Description: Every writer of wh_inbox_state that can wait for a row takes its rows in message_id order (#3002), and every
--              one of wh_perspective_events in (stream_id, perspective_name, event_id) order (#3003).
--
--              A lock cycle needs each transaction in it to hold a row the next one waits for. It cannot form when every
--              transaction takes a table's rows in one ascending order of one key. 172 gave wh_outbox that key. These two
--              tables had none: the failure flushes wrote row by row in their caller's order, and the completions, renewals
--              and releases in whatever order the plan of a bare statement read them. Two failure flushes over the same
--              three rows in opposite orders deadlocked with no race at all, on both tables; a handler that
--              outlives its lease while another instance runs the message again produces the pair.
--
--              The keys: message_id for wh_inbox_state (its primary key; commit_handler_batch, the hottest completion path,
--              already sorts by it and is unchanged), and the unique key uq_perspective_event for wh_perspective_events, so a
--              pair's completion locks one contiguous range. Neither is ever updated on a queued row.
--
--                process_inbox_failures, process_inbox_completions, process_perspective_event_failures
--                                       the loop runs in the table's order (the perspective one reads each named row's key
--                                       by primary key to sort). Same statements and writes per row.
--                wh_renew_held_leases, renew_leases, wh_release_holder_leases, release_unprocessed_inbox,
--                release_unstarted_leases, wh_drop_exhausted_inbox_rows, complete_perspective_events,
--                process_perspective_event_completions, reap_exhausted_orphaned_perspective_rows
--                                       the rows are locked first in an ordered, materialized pass (172's pattern) and
--                                       written by key, the locked ids as an index condition, never a join the planner may
--                                       turn into a pass over the queue. The ledger rows a renewal or release writes are
--                                       locked the same way, in stream_id order, after the work rows; renew_leases reads
--                                       the streams and holders first, unlocked, as its outbox branch does.
--                complete_perspective_cursor_work
--                                       the same, and the pair's work rows before its cursor, the order the batched
--                                       completion takes them in: the two paths over one pair deadlocked.
--                claim_and_fetch_pending_perspective_events, get_stream_events_with_origin_order,
--                get_stream_events_in_stream_order, get_stream_events_with_cursor_generation
--                                       their one SKIP LOCKED pass is ordered by the key (before, event_work_id). A
--                                       SKIP LOCKED statement can wait (1340 says when).
--
--              The claims themselves are 1711 and 1712, the bulk writers 1713, the lapsed-lease sweep 1714. The store pass
--              (_wh_emit_received_events) still writes the rows its caller leases in plan order.
--
--              Cost: no row is written that was not written before. A statement that writes a set of rows locks them in a
--              sorted pass before it writes them (the bare statement took the same locks as it wrote), so each row is found
--              by its key once more. renew_leases reads the renewed rows' streams and holders in a statement of its own.
--
-- Reversal: reversible (the down file restores each function's last word before 1710, verbatim)
-- Dependencies: 172 (the ordered-lock pattern), 162, 409, 154, 037, 241, 1353, 136, 575, 576, 902, 1052, 571, 1140, 740,
--               350 (the functions as they stood)
-- Objects: process_inbox_failures, process_inbox_completions, process_perspective_event_failures, complete_perspective_events, process_perspective_event_completions, complete_perspective_cursor_work, reap_exhausted_orphaned_perspective_rows, claim_and_fetch_pending_perspective_events, get_stream_events_with_origin_order, get_stream_events_in_stream_order, get_stream_events_with_cursor_generation, wh_renew_held_leases, renew_leases, wh_release_holder_leases, release_unprocessed_inbox, release_unstarted_leases, wh_drop_exhausted_inbox_rows
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- process_inbox_failures: copied from its last word (162), with the 1710 delta: wh_inbox_state rows in message_id
-- order.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/failure-handling</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxInboxFailureReasonSqlTests.cs:InboxFailure_InTheShapeTheRuntimeWrites_KeepsItsReasonAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:TwoFailureFlushes_OverTheSameRowsInOppositeOrders_DoNotDeadlockAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:ProcessInboxFailures_WritesItsRowsInMessageIdOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:TwoFailureFlushes_OverTheSameRowsInOppositeOrders_DoNotDeadlockAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.process_inbox_failures(
  p_failures JSONB,
  p_now TIMESTAMPTZ
) RETURNS VOID AS $$
DECLARE
  v_failure RECORD;
BEGIN
  IF jsonb_array_length(p_failures) = 0 THEN RETURN; END IF;

  FOR v_failure IN
    SELECT
      (elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID as msg_id,
      (elem->>'CompletedStatus')::INTEGER as status_flags,
      elem->>'Error' as error_message,
      COALESCE(elem->>'Reason', elem->>'FailureReason')::INTEGER as failure_reason
    FROM jsonb_array_elements(p_failures) as elem
    -- 1710 (#3002): in message_id order, the one order every waiting writer of wh_inbox_state locks in. The loop took
    -- the caller's order, so two flushes over the same rows could each hold a row the other waited for.
    ORDER BY (elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID
  LOOP
    -- 162: every column this writes is work state, including status, so it stays one statement
    -- against one table. An earlier draft split it in two because status was going to stay on
    -- wh_inbox; status moved once it turned out the held-lane index INCLUDEs it for an index-only
    -- probe, and the split went away with it.
    --
    -- Attempts are counted by claim_orphaned_inbox alone, so the backoff reads attempts as it
    -- stands: the value after the claim's bump is the attempt that just failed.
    UPDATE __SCHEMA__.wh_inbox_state ist
    SET status = ist.status | v_failure.status_flags | 32768,  -- Set Failed bit (32768)
        error = v_failure.error_message,
        failure_reason = COALESCE(v_failure.failure_reason, 0),  -- Default to Unknown (0)
        -- Exponential backoff: 30s * 2^attempts, capped at 5 minutes
        scheduled_for = p_now + (INTERVAL '30 seconds' * LEAST(POWER(2, LEAST(ist.attempts, 10)), 10)),
        instance_id = NULL,
        lease_expiry = NULL
    WHERE ist.message_id = v_failure.msg_id;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

-- ---------------------------------------------------------------------------------------------
-- process_inbox_completions: copied from its last word (409), with the 1710 delta: wh_inbox_state rows in message_id
-- order.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/work-coordinator/handler-commit</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HandledLedgerSqlTests.cs:AnEventCompletedAsProcessed_IsRecordedHandledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HandledLedgerSqlTests.cs:ACompletionThatIsNotProcessed_ACommand_AndAnUntimedId_AreNotRecordedAsync</tests>
-- <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitHandlerResultSqlTests.cs:CommitHandlerResult_HappyPath_MarksInboxProcessedAndStoresOutboxAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitHandlerResultSqlTests.cs:CommitHandlerResult_DebugModeInRequest_RetainsInboxRowEvenWhenEventStoredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitHandlerResultSqlTests.cs:CommitHandlerResult_ProductionMode_DeletesInboxRowOnEventStoredCompletionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredDeadLetterReentrySqlTests.cs:ARecoveredMessage_CompletedUnprocessedByAGate_IsHeldForReview_WithTheOutcomeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredDeadLetterReentrySqlTests.cs:ARecoveredCommand_CompletedAsProcessed_IsRecoveredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:ProcessInboxCompletions_WritesItsRowsInMessageIdOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.process_inbox_completions(
  p_completions JSONB,
  p_now TIMESTAMPTZ,
  p_debug_mode BOOLEAN DEFAULT FALSE
) RETURNS TABLE(
  message_id UUID,
  stream_id UUID,
  was_deleted BOOLEAN
) AS $$
DECLARE
  v_completion RECORD;
  v_current_status INTEGER;
  v_new_status INTEGER;
  v_stream_id UUID;
  v_recovered_from UUID;   -- 236: the dead letter a recovered message re-entered from
  v_is_event BOOLEAN;      -- 236
BEGIN
  IF jsonb_array_length(p_completions) = 0 THEN RETURN; END IF;

  FOR v_completion IN
    SELECT
      (elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID as msg_id,
      (elem->>'Status')::INTEGER as status_flags
    FROM jsonb_array_elements(p_completions) as elem
    -- 1710 (#3002): in message_id order, the one order every waiting writer of wh_inbox_state locks in.
    ORDER BY (elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID
  LOOP
    -- Get current status and stream_id
    -- 162: both columns are on the state table now (stream_id as an immutable copy), so the
    -- lookup never touches the wide row.
    -- 236: and the recovery columns, from the same row this lookup already reads.
    SELECT ist.status, ist.stream_id, ist.recovered_from_dead_letter_id, ist.is_event
    INTO v_current_status, v_stream_id, v_recovered_from, v_is_event
    FROM __SCHEMA__.wh_inbox_state ist
    WHERE ist.message_id = v_completion.msg_id;

    -- Skip if message not found (already deleted or never existed)
    IF NOT FOUND THEN
      CONTINUE;
    END IF;

    v_new_status := v_current_status | v_completion.status_flags;

    -- 409 (#2273): an event completed as processed is recorded handled, so a repair can later prove it was never
    -- handled here by its absence. Only a time-ordered (version 7) id: the ledger is kept by the time an id carries,
    -- and an event whose id carries none is never run on repair, so its record would be dead weight. One index entry.
    IF v_is_event AND (v_completion.status_flags & 2) = 2 AND substr(v_completion.msg_id::TEXT, 15, 1) = '7' THEN
      INSERT INTO __SCHEMA__.wh_receptor_handled (event_id) VALUES (v_completion.msg_id) ON CONFLICT DO NOTHING;
    END IF;

    -- 236 (#1664): a recovered message settles its dead letter when it completes. It was processed when the
    -- dispatch completed it as processed (EventStored), or when it is an event the inbox copy already appended
    -- (a gate after the copy declines only the receptors). Anything else is a gate completing it unprocessed.
    IF v_recovered_from IS NOT NULL THEN
      PERFORM __SCHEMA__._wh_settle_recovered_dead_letter(
        v_recovered_from,
        (v_new_status & 2) = 2
          OR (v_is_event AND EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = v_completion.msg_id)),
        p_now);
    END IF;

    IF p_debug_mode THEN
      -- Debug mode: Retain message for troubleshooting
      -- 162: status is work state too, so this stays one statement against one table.
      UPDATE __SCHEMA__.wh_inbox_state ist
      SET status = v_new_status,
          processed_at = p_now,
          instance_id = NULL,
          lease_expiry = NULL
      WHERE ist.message_id = v_completion.msg_id;

      RETURN QUERY SELECT v_completion.msg_id AS message_id, v_stream_id AS stream_id, FALSE AS was_deleted;

    ELSE
      -- Production: Delete if EventStored flag set (inbox completion = event stored)
      IF (v_new_status & 2) = 2 THEN
        -- 162: unchanged. The lease row goes with it through ON DELETE CASCADE, which is why the
        -- foreign key exists rather than being tidiness: a lease left behind for a deleted message
        -- is a row every reclaim path would keep considering forever.
        DELETE FROM __SCHEMA__.wh_inbox i WHERE i.message_id = v_completion.msg_id;
        RETURN QUERY SELECT v_completion.msg_id AS message_id, v_stream_id AS stream_id, TRUE AS was_deleted;
      ELSE
        -- Event not yet stored, retain with updated status
        -- 162: same single statement as the debug branch above.
        UPDATE __SCHEMA__.wh_inbox_state ist
        SET status = v_new_status,
            processed_at = p_now,
            instance_id = NULL,
            lease_expiry = NULL
        WHERE ist.message_id = v_completion.msg_id;
        RETURN QUERY SELECT v_completion.msg_id AS message_id, v_stream_id AS stream_id, FALSE AS was_deleted;
      END IF;
    END IF;
  END LOOP;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.process_inbox_completions(JSONB, TIMESTAMPTZ, BOOLEAN) IS
  '1710 (#3002): applies the completions in message_id order. '
  'Applies inbox completions: deletes a row completed as EventStored, otherwise records the status (162: on wh_inbox_state). 236 (#1664): a recovered message settles the dead letter it re-entered from, Recovered when processed and HoldForReview with the outcome when a gate completed it unprocessed. 409 (#2273): an event completed as processed is recorded in wh_receptor_handled.';

-- ---------------------------------------------------------------------------------------------
-- process_perspective_event_failures: copied from its last word (154), with the 1710 delta: wh_perspective_events
-- rows in (stream_id, perspective_name, event_id) order.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/work-coordinator/failure-and-recovery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:TwoFailureFlushes_OverTheSameRowsInOppositeOrders_DoNotDeadlockAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:ProcessPerspectiveEventFailures_WritesItsRowsInCanonicalOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:ProcessPerspectiveEventFailures_ARowThatIsGone_IsPassedOverAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.process_perspective_event_failures(
  p_failures JSONB,
  p_now TIMESTAMPTZ
) RETURNS VOID AS $$
DECLARE
  v_failure RECORD;
BEGIN
  IF jsonb_array_length(p_failures) = 0 THEN RETURN; END IF;

  FOR v_failure IN
        SELECT f.work_id, f.status_flags, f.error_message, f.failure_reason
    FROM (
    SELECT
      COALESCE(elem->>__ENVELOPE_FIELD_MESSAGE_ID__, elem->>'EventWorkId')::UUID as work_id,
      (elem->>'CompletedStatus')::INTEGER as status_flags,
      elem->>'Error' as error_message,
        COALESCE(elem->>'Reason', elem->>'FailureReason')::INTEGER as failure_reason,
        ord
      FROM jsonb_array_elements(p_failures) WITH ORDINALITY as e(elem, ord)
    ) f
    -- 1710 (#3003): in (stream_id, perspective_name, event_id) order, the one order every waiting writer of
    -- wh_perspective_events locks in: each named row's key is read by primary key to sort the loop. The loop took the
    -- caller's order, so two flushes over the same rows could each hold a row the other waited for. A named
    -- row that is gone is not written, as before.
    JOIN __SCHEMA__.wh_perspective_events k ON k.event_work_id = f.work_id
    ORDER BY k.stream_id, k.perspective_name, k.event_id, f.ord
  LOOP
    UPDATE __SCHEMA__.wh_perspective_events pe
    SET status = pe.status | v_failure.status_flags | 32768,  -- Set Failed bit (32768)
        error = v_failure.error_message,
        failure_reason = COALESCE(v_failure.failure_reason, 0),  -- Default to Unknown (0)
        failures = pe.failures + 1,
        -- Exponential backoff: 30s * 2^failures, capped at 5 minutes
        scheduled_for = p_now + (INTERVAL '30 seconds' * LEAST(POWER(2, LEAST(pe.failures + 1, 10)), 10)),
        instance_id = NULL,
        lease_expiry = NULL
    WHERE pe.event_work_id = v_failure.work_id
      -- Not a second report of a failure already recorded for this lease (issue #987).
      AND NOT (pe.instance_id IS NULL AND (pe.status & 32768) <> 0);
  END LOOP;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.process_perspective_event_failures(JSONB, TIMESTAMPTZ) IS
  '1710 (#3003): applies the failures in (stream_id, perspective_name, event_id) order. '
  'Records apply failures: sets the Failed bit and error, bumps failures (never attempts), schedules '
  'the retry with a backoff that escalates on failures, and releases the lease. A report for a row already '
  'failed and not leased again since is the same failure and is ignored. Reads the element the '
  'runtime writes (MessageId, Reason) as well as the older names (EventWorkId, FailureReason).';

-- ---------------------------------------------------------------------------------------------
-- complete_perspective_events: copied from its last word (037), with the 1710 delta: wh_perspective_events rows in
-- (stream_id, perspective_name, event_id) order.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('complete_perspective_events');

-- <docs>fundamentals/work-coordinator/failure-and-recovery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:CompletePerspectiveEvents_LocksItsRowsInCanonicalOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:CompletePerspectiveEvents_InDebugMode_LocksItsRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.complete_perspective_events(
  p_event_work_ids UUID[],
  p_debug_mode BOOLEAN DEFAULT FALSE
) RETURNS INTEGER AS $$
DECLARE
  v_affected INTEGER;
BEGIN
  IF p_event_work_ids IS NULL OR array_length(p_event_work_ids, 1) IS NULL THEN
    RETURN 0;
  END IF;

  IF p_debug_mode THEN
    -- Debug mode: retain the row for forensics; stamp processed_at so eligible_*
    -- filters skip it on subsequent claims.
    -- 1710 (#3003): the rows are locked first, in (stream_id, perspective_name, event_id) order, the one order every
    -- waiting writer of wh_perspective_events locks in (the bare statement took them in plan order), and written by key:
    -- an index condition on the locked ids, never a join the planner may turn into a pass over the queue.
    WITH locked AS MATERIALIZED (
      SELECT l.event_work_id
      FROM __SCHEMA__.wh_perspective_events l
      WHERE l.event_work_id = ANY(p_event_work_ids)
        AND (l.processed_at IS NULL) IS TRUE
      ORDER BY l.stream_id, l.perspective_name, l.event_id
      FOR UPDATE OF l
    )
    UPDATE __SCHEMA__.wh_perspective_events w
    SET processed_at = NOW(),
        instance_id = NULL,
        lease_expiry = NULL
    WHERE w.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l));
  ELSE
    -- Production: row exits the table on completion, so claim_work can never re-issue it.
    -- 1710 (#3003): locked first in the same order, and deleted by key.
    WITH locked AS MATERIALIZED (
      SELECT l.event_work_id
      FROM __SCHEMA__.wh_perspective_events l
      WHERE l.event_work_id = ANY(p_event_work_ids)
      ORDER BY l.stream_id, l.perspective_name, l.event_id
      FOR UPDATE OF l
    )
    DELETE FROM __SCHEMA__.wh_perspective_events w
    WHERE w.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l));
  END IF;

  GET DIAGNOSTICS v_affected = ROW_COUNT;
  RETURN v_affected;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.complete_perspective_events IS
'1710 (#3003): locks its rows in (stream_id, perspective_name, event_id) order before it writes them. '
  'Completes wh_perspective_events rows by event_work_id. Production (p_debug_mode=FALSE, default): DELETEs the rows. Debug (p_debug_mode=TRUE): retains rows with processed_at stamped: eligible perspective_events filters processed_at IS NULL so claim_work skips them. Returns rows-affected.';

-- ---------------------------------------------------------------------------------------------
-- process_perspective_event_completions: copied from its last word (241), with the 1710 delta: wh_perspective_events
-- rows in (stream_id, perspective_name, event_id) order.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/perspectives/perspective-sync#applied-ledger</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveAppliedLedgerSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredPerspectiveDeadLetterApplyTests.cs:ARecoveredPerspectiveWorkRow_IsApplied_AndReadsRecoveredOnceAppliedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:FlushCompletions_RetiresItsPerspectiveRowsInCanonicalOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:CompletePerspective_InDebugMode_RetiresItsRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.process_perspective_event_completions(
  p_completions JSONB,
  p_now TIMESTAMPTZ,
  p_debug_mode BOOLEAN DEFAULT FALSE
) RETURNS TABLE(
  event_work_id UUID,
  stream_id UUID,
  perspective_name VARCHAR(200),
  was_deleted BOOLEAN
) AS $$
BEGIN
  IF jsonb_array_length(p_completions) = 0 THEN RETURN; END IF;

  -- One set-based statement per mode (v0.671). Not-found completions are naturally filtered: the join
  -- only matches IDs that exist in wh_perspective_events, so already-deleted or never-existing IDs neither
  -- appear in RETURNING nor reach the ledger.
  --
  -- #959: each retired row is recorded in wh_perspective_applied in the same statement, so the ledger
  -- holds exactly the applies the worker completed. ON CONFLICT: a redelivered completion, or a debug-mode
  -- row completed twice, records once.
  IF p_debug_mode THEN
    -- Debug mode: retain rows, stamp status | status_flags + processed_at, clear lease columns.
    RETURN QUERY
    WITH completions AS (
      SELECT
        (elem->>'EventWorkId')::UUID AS work_id,
        (elem->>'StatusFlags')::INTEGER AS status_flags
      FROM jsonb_array_elements(p_completions) AS elem
    ),
    completed AS (
      UPDATE __SCHEMA__.wh_perspective_events pe
      SET status = pe.status | c.status_flags,
          processed_at = p_now,
          instance_id = NULL,
          lease_expiry = NULL
      -- 1710 (#3003): the rows are locked first, in (stream_id, perspective_name, event_id) order, the one order every
      -- waiting writer of wh_perspective_events locks in; the join took them in plan order.
      FROM (
        SELECT l.event_work_id, c.status_flags
      FROM completions c
        JOIN __SCHEMA__.wh_perspective_events l ON l.event_work_id = c.work_id
        ORDER BY l.stream_id, l.perspective_name, l.event_id
        FOR UPDATE OF l
      ) c
      WHERE pe.event_work_id = c.event_work_id
      RETURNING pe.event_work_id, pe.stream_id, pe.perspective_name, pe.event_id, pe.recovered_from_dead_letter_id
    ),
    recorded AS (
      INSERT INTO __SCHEMA__.wh_perspective_applied (event_id, perspective_name, stream_id, applied_at)
      SELECT DISTINCT ON (cd.event_id, cd.perspective_name) cd.event_id, cd.perspective_name, cd.stream_id, p_now
      FROM completed cd
      ON CONFLICT ON CONSTRAINT pk_wh_perspective_applied DO NOTHING
    ),
    -- 241 (#1722): an applied row recovered from a dead letter settles that dead letter Recovered, in the same
    -- statement (the processed branch of _wh_settle_recovered_dead_letter, written set-based).
    settled AS (
      UPDATE __SCHEMA__.wh_dead_letters dl
      SET recovery_status = 3,
          recovered_at = p_now,
          retried_on_generations =
            CASE WHEN dl.generation = ANY(dl.retried_on_generations) THEN dl.retried_on_generations
                 ELSE array_append(dl.retried_on_generations, dl.generation) END
      FROM completed cd
      WHERE cd.recovered_from_dead_letter_id IS NOT NULL
        AND dl.dead_letter_id = cd.recovered_from_dead_letter_id
        AND dl.recovery_status = 1
    )
    SELECT cd.event_work_id, cd.stream_id, cd.perspective_name, FALSE AS was_deleted
    FROM completed cd;
  ELSE
    -- Production: DELETE matched rows, returning identity for cursor advancement.
    RETURN QUERY
    WITH completions AS (
      SELECT (elem->>'EventWorkId')::UUID AS work_id
      FROM jsonb_array_elements(p_completions) AS elem
    ),
    -- 1710 (#3003): the rows are locked first, in (stream_id, perspective_name, event_id) order, the one order every
    -- waiting writer of wh_perspective_events locks in (the bare statement took them in plan order), and written by key:
    -- an index condition on the locked ids, never a join the planner may turn into a pass over the queue.
    locked AS MATERIALIZED (
      SELECT l.event_work_id
      FROM __SCHEMA__.wh_perspective_events l
      WHERE l.event_work_id = ANY(ARRAY(SELECT c.work_id FROM completions c))
      ORDER BY l.stream_id, l.perspective_name, l.event_id
      FOR UPDATE OF l
    ),
    completed AS (
      DELETE FROM __SCHEMA__.wh_perspective_events pe
      WHERE pe.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l))
      RETURNING pe.event_work_id, pe.stream_id, pe.perspective_name, pe.event_id, pe.recovered_from_dead_letter_id
    ),
    recorded AS (
      INSERT INTO __SCHEMA__.wh_perspective_applied (event_id, perspective_name, stream_id, applied_at)
      SELECT DISTINCT ON (cd.event_id, cd.perspective_name) cd.event_id, cd.perspective_name, cd.stream_id, p_now
      FROM completed cd
      ON CONFLICT ON CONSTRAINT pk_wh_perspective_applied DO NOTHING
    ),
    -- 241 (#1722): an applied row recovered from a dead letter settles that dead letter Recovered, in the same
    -- statement (the processed branch of _wh_settle_recovered_dead_letter, written set-based).
    settled AS (
      UPDATE __SCHEMA__.wh_dead_letters dl
      SET recovery_status = 3,
          recovered_at = p_now,
          retried_on_generations =
            CASE WHEN dl.generation = ANY(dl.retried_on_generations) THEN dl.retried_on_generations
                 ELSE array_append(dl.retried_on_generations, dl.generation) END
      FROM completed cd
      WHERE cd.recovered_from_dead_letter_id IS NOT NULL
        AND dl.dead_letter_id = cd.recovered_from_dead_letter_id
        AND dl.recovery_status = 1
    )
    SELECT cd.event_work_id, cd.stream_id, cd.perspective_name, TRUE AS was_deleted
    FROM completed cd;
  END IF;

  -- Bounded prune of the ledger: rows older than an hour, oldest first, at most 1000 per call, so a
  -- backlog of expired rows drains across calls rather than stalling one completion.
  DELETE FROM __SCHEMA__.wh_perspective_applied pa
  WHERE pa.ctid IN (
    SELECT old.ctid
    FROM __SCHEMA__.wh_perspective_applied old
    WHERE old.applied_at < p_now - INTERVAL '1 hour'
    ORDER BY old.applied_at
    LIMIT 1000
  );
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.process_perspective_event_completions(JSONB, TIMESTAMPTZ, BOOLEAN) IS
  '1710 (#3003): locks its rows in (stream_id, perspective_name, event_id) order before it writes them. '
  'Retires completed perspective work rows (DELETE, or stamped in debug mode) and records each in the applied-event '
  'ledger wh_perspective_applied (177, #959), pruning ledger rows older than an hour. 241 (#1722): a retired row '
  'recovered from a dead letter settles that dead letter Recovered.';

-- ---------------------------------------------------------------------------------------------
-- complete_perspective_cursor_work: copied from its last word (1353), with the 1710 delta: wh_perspective_events rows
-- in (stream_id, perspective_name, event_id) order. Before the cursor, as the batched completion takes them.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('complete_perspective_cursor_work');

-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:AStragglerFoundAtCompletion_RecordsWhereTheHistoryChangedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:CompletePerspectiveCursorWork_AndAFlushOfTheSamePair_DoNotDeadlockAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:CompletePerspectiveCursorWork_LocksThePairsRowsInCanonicalOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:CompletePerspectiveCursorWork_ForARunOfAnOlderGeneration_LocksThePairsRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.complete_perspective_cursor_work(
  p_stream_id UUID,
  p_perspective_name TEXT,
  p_last_event_id UUID,
  p_processed_event_ids JSONB,
  p_status SMALLINT,
  p_error_message TEXT DEFAULT NULL,
  p_replayed_through_commit_sequence BIGINT DEFAULT NULL,
  p_generation BIGINT DEFAULT NULL
) RETURNS VOID AS $$
DECLARE
  v_found BOOLEAN;
  v_is_catching_up BOOLEAN;
  v_event_ids UUID[];
  v_cursor_version BIGINT;
  v_reported_version BIGINT;
  v_position_event_id UUID;
  v_position_version BIGINT;
  v_replayed_through BIGINT;
  v_trigger UUID;
  v_trigger_version BIGINT;
  v_trigger_sequence BIGINT;
  v_keep_flag BOOLEAN := FALSE;
  v_straggler_event_id UUID;
  v_straggler_version BIGINT;
  v_generation BIGINT;
  -- 1052 (#2933): the origin of the cursor's event, of the reported one, and of the position the run leaves; and the
  -- marks the write leaves on the cursor.
  v_cursor_origin UUID;
  v_reported_origin UUID;
  v_reported_sequence BIGINT;
  v_position_origin UUID;
  v_mark_origin UUID;
  v_mark_position BIGINT;
  v_mark_id UUID;
  v_mark_unpositioned_id UUID;
  v_mark_positioned_id UUID;
  v_mark_other_origins JSONB;
  v_marks_complete BOOLEAN;
  -- 1710 (#3003): the pair's work rows this run names, locked before the cursor.
  v_work_ids UUID[];
BEGIN
  -- Parse JSONB array of event IDs to UUID[] for use in queries
  IF p_processed_event_ids IS NOT NULL
     AND jsonb_typeof(p_processed_event_ids) = 'array'
     AND jsonb_array_length(p_processed_event_ids) > 0 THEN
    SELECT array_agg(e::UUID) INTO v_event_ids
    FROM jsonb_array_elements_text(p_processed_event_ids) AS e;
  ELSE
    v_event_ids := '{}'::UUID[];
  END IF;

  -- 1710 (#3003): the pair's work rows are locked first, before its cursor, in event_id order (within one stream and
  -- perspective, the one order every waiting writer of wh_perspective_events locks in). Work rows before cursors is the
  -- order the batched path takes them in (flush_completions retires the work rows, then moves the cursors); before, this
  -- function took the cursor and then the work rows, in plan order, so the two paths completing one pair could each hold
  -- what the other waited for. The updates below write exactly the rows locked here.
  IF cardinality(v_event_ids) > 0 THEN
    SELECT array_agg(locked.event_work_id) INTO v_work_ids
    FROM (
      SELECT l.event_work_id
      FROM __SCHEMA__.wh_perspective_events l
      WHERE l.stream_id = p_stream_id
        AND l.perspective_name = p_perspective_name
        AND l.processed_at IS NULL
        AND l.event_id = ANY(v_event_ids)
      ORDER BY l.stream_id, l.perspective_name, l.event_id
      FOR UPDATE OF l
    ) locked;
  END IF;

  -- The cursor as it stands, locked: CatchingUp, its position's version, its frontier and the trigger it is flagged for.
  SELECT TRUE, (c.status & 8) = 8, ce.version, c.replayed_through_commit_sequence,
         CASE WHEN (c.status & 32) = 32 THEN c.rewind_trigger_event_id END, COALESCE(c.generation, 0), ce.origin_service_id
  INTO v_found, v_is_catching_up, v_cursor_version, v_replayed_through, v_trigger, v_generation, v_cursor_origin
  FROM __SCHEMA__.wh_perspective_cursors c
  LEFT JOIN __SCHEMA__.wh_event_store ce ON ce.event_id = c.last_event_id
  WHERE c.stream_id = p_stream_id
    AND c.perspective_name = p_perspective_name
  FOR UPDATE OF c;

  -- 902 (#2788): a run that read an older generation applied the stream before a writer asked for a rewind. Its events
  -- are marked processed (the rewind replays them from the store), and the cursor is left as it is, flag included.
  IF v_found AND p_generation IS NOT NULL AND v_generation <> p_generation THEN
    UPDATE __SCHEMA__.wh_perspective_events pe
    SET processed_at = NOW()
    -- 1710 (#3003): the rows locked at the top, by key.
    WHERE pe.event_work_id = ANY(v_work_ids)
      AND pe.processed_at IS NULL;
    RETURN;
  END IF;

  IF v_found THEN
    -- One order (#2366): the cursor moves only to an event later in the stream by version, never back. A cursor whose
    -- event the store no longer holds is behind any event it does; a reported event the store does not hold cannot be
    -- placed, so it moves only a cursor that cannot be placed either (the report is then all there is to go by).
    SELECT e.version, e.origin_service_id, e.commit_sequence INTO v_reported_version, v_reported_origin, v_reported_sequence
    FROM __SCHEMA__.wh_event_store e WHERE e.event_id = p_last_event_id;
    IF (v_reported_version IS NOT NULL AND (v_cursor_version IS NULL OR v_reported_version > v_cursor_version))
       OR (v_reported_version IS NULL AND v_cursor_version IS NULL) THEN
      v_position_event_id := p_last_event_id;
      v_position_version := v_reported_version;
      v_position_origin := v_reported_origin;
    ELSE
      v_position_version := v_cursor_version;
      v_position_origin := v_cursor_origin;
    END IF;
    v_replayed_through := GREATEST(v_replayed_through, p_replayed_through_commit_sequence);

    -- The flag stays until the cursor is at or past its trigger, or a completed replay read the trigger.
    IF v_trigger IS NOT NULL THEN
      SELECT e.version, e.commit_sequence INTO v_trigger_version, v_trigger_sequence
      FROM __SCHEMA__.wh_event_store e WHERE e.event_id = v_trigger;
      v_keep_flag := v_trigger_version IS NOT NULL
        AND (v_position_version IS NULL OR v_trigger_version > v_position_version)
        AND NOT (v_trigger_sequence IS NOT NULL AND v_trigger_sequence <= COALESCE(v_replayed_through, -1));
    END IF;

    UPDATE __SCHEMA__.wh_perspective_cursors
    SET last_event_id = COALESCE(v_position_event_id, last_event_id),
        -- 1052 (#2933): the event the cursor moves to, as read above; kept when it does not move.
        at_event_id = CASE WHEN v_position_event_id IS NOT NULL THEN v_position_event_id ELSE at_event_id END,
        at_origin = CASE WHEN v_position_event_id IS NOT NULL THEN v_reported_origin ELSE at_origin END,
        at_commit_sequence = CASE WHEN v_position_event_id IS NOT NULL THEN v_reported_sequence ELSE at_commit_sequence END,
        -- 1353 (#3028 A.7): a row that returned keeps its flag until its catch-up has run.
        status = p_status | CASE WHEN v_keep_flag OR catch_up_pending THEN 32 ELSE 0 END,
        processed_at = NOW(),
        error = p_error_message,
        replayed_through_commit_sequence = v_replayed_through,
        rewind_trigger_event_id = CASE WHEN v_keep_flag OR catch_up_pending THEN rewind_trigger_event_id END,
        rewind_flagged_at = CASE WHEN v_keep_flag OR catch_up_pending THEN rewind_flagged_at END,
        rewind_first_flagged_at = CASE WHEN v_keep_flag OR catch_up_pending THEN rewind_first_flagged_at END,
        -- 903 (#2788): the origin marks of what this run applied, merged; a rewind's recomputed from what it replayed.
        (mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins) = (
          SELECT m.origin, m.pos, m.id, m.uid, m.pid, m.other
          FROM __SCHEMA__._wh_merged_origin_marks(
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_origin END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_position END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_id END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_unpositioned_id END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_positioned_id END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_other_origins END,
            __SCHEMA__._wh_origin_marks_of(p_stream_id, p_perspective_name, v_event_ids || p_last_event_id,
                                           p_replayed_through_commit_sequence)) m),
        marks_complete = CASE WHEN p_replayed_through_commit_sequence IS NOT NULL THEN TRUE ELSE marks_complete END
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name
    -- 1052 (#2933): the marks the cursor now holds, which the straggler test below reads.
    RETURNING mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins, marks_complete
    INTO v_mark_origin, v_mark_position, v_mark_id, v_mark_unpositioned_id, v_mark_positioned_id, v_mark_other_origins,
         v_marks_complete;
  ELSE
    -- A pair with no cursor gets one at the reported event, as update_perspective_cursors creates a missing one (#2366).
    -- Before, this path only updated, so a new stream completed here never had a cursor. A reported event the store
    -- does not hold cannot be placed, so it creates none.
    SELECT e.version, e.origin_service_id, e.commit_sequence INTO v_position_version, v_position_origin, v_reported_sequence
    FROM __SCHEMA__.wh_event_store e WHERE e.event_id = p_last_event_id AND e.stream_id = p_stream_id;
    IF v_position_version IS NOT NULL THEN
      -- 903 (#2788): the pair's first run made the cursor, so its marks are complete.
      INSERT INTO __SCHEMA__.wh_perspective_cursors
        (stream_id, perspective_name, last_event_id, status, processed_at, error, replayed_through_commit_sequence,
         mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins, marks_complete,
         at_event_id, at_origin, at_commit_sequence)
      SELECT p_stream_id, p_perspective_name, p_last_event_id, p_status & ~(32::SMALLINT), NOW(), p_error_message,
             p_replayed_through_commit_sequence, m.origin, m.pos, m.id, m.uid, m.pid, m.other, TRUE,
             p_last_event_id, v_position_origin, v_reported_sequence
      FROM __SCHEMA__._wh_merged_origin_marks(NULL, NULL, NULL, NULL, NULL, NULL,
             __SCHEMA__._wh_origin_marks_of(p_stream_id, p_perspective_name, v_event_ids || p_last_event_id,
                                            p_replayed_through_commit_sequence)) m
      ON CONFLICT (stream_id, perspective_name) DO NOTHING
      -- 1052 (#2933): the marks the new cursor holds.
      RETURNING mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins,
                marks_complete
      INTO v_mark_origin, v_mark_position, v_mark_id, v_mark_unpositioned_id, v_mark_positioned_id, v_mark_other_origins,
           v_marks_complete;
      v_found := FOUND;
      v_is_catching_up := FALSE;
      v_replayed_through := p_replayed_through_commit_sequence;
    END IF;
  END IF;

  -- CRITICAL: Mark ONLY actually-processed perspective events
  -- Uses explicit event ID array instead of range-based marking (event_id <= cursor)
  -- to prevent concurrent late-arriving events from being incorrectly marked as processed.
  UPDATE __SCHEMA__.wh_perspective_events pe
  SET processed_at = NOW()
  -- 1710 (#3003): the rows locked at the top, by key.
  WHERE pe.event_work_id = ANY(v_work_ids)
    AND pe.processed_at IS NULL;

  IF NOT COALESCE(v_found, FALSE) THEN
    RETURN;
  END IF;

  -- A straggler is an unprocessed row below the cursor in the stream's order (by version), which the run never saw.
  -- A row for an event a completed replay read through is covered, never a straggler: it is a copy queued again.
  -- 1052 (#2933): nor is a row that follows the cursor in the stream's order although it was stored below it: the
  -- cursor's event is of the row's origin, and the row follows every applied event of that origin (the replay deals it
  -- into a place after them). A row below a local event, or another origin's, keeps its place before it.
  SELECT pe.event_id, e.version INTO v_straggler_event_id, v_straggler_version
  FROM __SCHEMA__.wh_perspective_events pe
  JOIN __SCHEMA__.wh_event_store e ON e.event_id = pe.event_id
  WHERE pe.stream_id = p_stream_id
    AND pe.perspective_name = p_perspective_name
    AND pe.processed_at IS NULL
    AND e.version < v_position_version
    AND NOT (e.commit_sequence IS NOT NULL AND e.commit_sequence <= COALESCE(v_replayed_through, -1))
    AND NOT (COALESCE(v_marks_complete, FALSE)
             AND e.origin_service_id = v_position_origin
             AND __SCHEMA__._wh_follows_origin_marks(e.origin_service_id, e.origin_commit_sequence, e.origin_stream_version,
                   e.event_id, v_mark_origin, v_mark_position, v_mark_id, v_mark_unpositioned_id, v_mark_positioned_id,
                   v_mark_other_origins))
  ORDER BY e.version, pe.event_id
  LIMIT 1;

  IF v_straggler_event_id IS NOT NULL THEN
    UPDATE __SCHEMA__.wh_perspective_cursors
    SET status = status | 32,  -- RewindRequired flag (1 << 5)
        rewind_trigger_event_id = CASE
          WHEN NOT v_keep_flag OR v_straggler_version < v_trigger_version THEN v_straggler_event_id
          ELSE rewind_trigger_event_id
        END,
        -- 1352 (#3028 I3): a straggler found at completion is a late event: the history changed there.
        history_changed_at = CASE
          WHEN NOT v_keep_flag OR history_changed_at IS NULL THEN v_straggler_event_id
          WHEN v_straggler_version < COALESCE(
                 (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = history_changed_at),
                 9223372036854775807)
            THEN v_straggler_event_id
          ELSE history_changed_at
        END,
        rewind_flagged_at = NOW(),
        rewind_first_flagged_at = COALESCE(rewind_first_flagged_at, NOW())
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name;
  END IF;

  -- If we were catching up and successfully completed, clear the CatchingUp flag
  IF v_is_catching_up AND (p_status & 2) = 2 THEN  -- Completed flag
    UPDATE __SCHEMA__.wh_perspective_cursors
    SET status = status & ~8  -- Clear CatchingUp flag (bitwise AND NOT)
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name;
  END IF;
END;
$$ LANGUAGE plpgsql;

-- ---------------------------------------------------------------------------------------------
-- reap_exhausted_orphaned_perspective_rows: copied from its last word (136), with the 1710 delta:
-- wh_perspective_events rows in (stream_id, perspective_name, event_id) order.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('reap_exhausted_orphaned_perspective_rows');

-- <docs>fundamentals/work-coordinator/failure-and-recovery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:ReapExhaustedOrphanedPerspectiveRows_LocksItsRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.reap_exhausted_orphaned_perspective_rows(
  p_instance_id UUID,
  p_stream_ids  UUID[],
  p_max_attempts INTEGER
) RETURNS INTEGER AS $$
DECLARE
  v_count INTEGER;
BEGIN
  -- 1710 (#3003): the rows are locked first, in (stream_id, perspective_name, event_id) order, the one order every
  -- waiting writer of wh_perspective_events locks in (the bare statement took them in plan order), and written by key:
  -- an index condition on the locked ids, never a join the planner may turn into a pass over the queue.
  WITH locked AS MATERIALIZED (
    SELECT l.event_work_id
    FROM __SCHEMA__.wh_perspective_events l
    WHERE l.processed_at IS NULL
      AND l.stream_id = ANY(p_stream_ids)
      AND l.instance_id = p_instance_id
      AND l.attempts >= p_max_attempts
    AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = l.event_id
      )
    ORDER BY l.stream_id, l.perspective_name, l.event_id
    FOR UPDATE OF l
  )
  DELETE FROM __SCHEMA__.wh_perspective_events pe
  WHERE pe.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l));
  GET DIAGNOSTICS v_count = ROW_COUNT;
  RETURN v_count;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.reap_exhausted_orphaned_perspective_rows IS
'1710 (#3003): locks its rows in (stream_id, perspective_name, event_id) order before it deletes them. '
  'Reactive orphan disposal (136, #679): deletes pending perspective-event rows for the given streams, leased to the calling instance, that have been attempted p_max_attempts+ times and whose source event is absent from wh_event_store. Attempts (not age) are the safety, so the drainer can dispose an orphan the moment it confirms the event is gone, instead of livelocking. Returns the number reaped.';

-- ---------------------------------------------------------------------------------------------
-- claim_and_fetch_pending_perspective_events: copied from its last word (575), with the 1710 delta:
-- wh_perspective_events rows in (stream_id, perspective_name, event_id) order.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/event-store/version-ordering#reads</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/StreamOrderNeverByIdGuardTests.cs:NoStoreReceiveOrReplayFunction_OrdersAStreamById_InItsLatestDefinitionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:ClaimAndFetchPendingPerspectiveEvents_LocksItsRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.claim_and_fetch_pending_perspective_events(
  p_stream_id UUID,
  p_perspective_name TEXT,
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ
) RETURNS TABLE(
  out_event_work_id UUID,
  out_event_id UUID,
  -- INNER JOIN wh_event_store + commit_sequence IS NOT NULL gate on both the claim CTE
  -- and the return-fetch: rows whose post-commit stamper hasn't caught up are neither
  -- leased nor returned. Closes the stamper-lag race at the SQL source, downstream
  -- filters can rely on every row coming through here having an authoritative
  -- commit_sequence. Unstamped rows stay unowned until a later cycle (post-stamping).
  out_commit_sequence BIGINT
) AS $$
BEGIN
  -- Step 1: atomic claim. Lease every eligible row (orphaned, expired, or already
  -- ours) to this instance. Same instance gets lease-extension; new claims bump
  -- attempts to match the claim_orphaned_perspective_events convention.
  --
  -- Deadlock prevention (slice 25 hotfix): inner CTE acquires row locks in
  -- deterministic event_work_id order via FOR UPDATE SKIP LOCKED. Concurrent
  -- callers can't lock rows in conflicting orders, same-row contention turns
  -- into "the loser skips this row this cycle" instead of a deadlock.
  -- Slice 28: only UPDATE rows that actually NEED claiming, unowned or with expired
  -- lease. Rows already leased to us are returned by step 2's SELECT without re-extending
  -- the lease here; LeaseRenewalWorker handles in-flight renewals separately. Skipping the
  -- redundant own-row UPDATEs eliminates ~7x WAL write volume on wh_perspective_events
  -- (pg_stat_user_tables in a production run showed a large multiple of UPDATEs versus inserts).
  WITH eligible AS (
    SELECT pe.event_work_id, pe.instance_id, pe.attempts
    FROM __SCHEMA__.wh_perspective_events pe
    INNER JOIN __SCHEMA__.wh_event_store es ON es.event_id = pe.event_id
    WHERE pe.stream_id = p_stream_id
      AND pe.perspective_name = p_perspective_name
      AND pe.processed_at IS NULL
      AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
      AND (
        pe.instance_id IS NULL
        OR pe.lease_expiry < p_now
      )
      AND es.commit_sequence IS NOT NULL
    -- 1710 (#3003): in (stream_id, perspective_name, event_id) order, the one order every waiting writer of
    -- wh_perspective_events locks in (a SKIP LOCKED pass can wait, #2845); before, by event_work_id.
    ORDER BY pe.stream_id, pe.perspective_name, pe.event_id
    FOR UPDATE OF pe SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_perspective_events pe
  SET instance_id = p_instance_id,
      lease_expiry = p_lease_expiry,
      attempts = pe.attempts + 1
  FROM eligible e
  WHERE pe.event_work_id = e.event_work_id;

  -- Step 2: return all rows now claimed by us, in event_id ASC order.
  -- Within the same transaction so we see our own UPDATE writes.
  -- Same stamper-lag gate as the claim CTE, defense in depth in case a row was
  -- already leased to us before its commit_sequence got stamped.
  RETURN QUERY
  SELECT
    pe.event_work_id,
    pe.event_id,
    es.commit_sequence
  FROM __SCHEMA__.wh_perspective_events pe
  INNER JOIN __SCHEMA__.wh_event_store es ON es.event_id = pe.event_id
  WHERE pe.stream_id = p_stream_id
    AND pe.perspective_name = p_perspective_name
    AND pe.instance_id = p_instance_id
    AND pe.processed_at IS NULL
    AND es.commit_sequence IS NOT NULL
  -- 575 (#2551): the stream's events in stream order, never by id.
  ORDER BY es.version;
END;
$$ LANGUAGE plpgsql;

-- ---------------------------------------------------------------------------------------------
-- get_stream_events_with_origin_order: copied from its last word (1052), with the 1710 delta: wh_perspective_events
-- rows in (stream_id, perspective_name, event_id) order.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('get_stream_events_with_origin_order');

-- <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:TheDrainFetch_CarriesEachRowsCursorGeneration_AndNoneForAPairWithoutACursorAsync</tests>
-- <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:TheDrainFetch_NamesTheCursorsSequence_ForARowBelowItThatFollowsItInItsOriginsOrder_AndNoneOtherwiseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.InversionByOriginPosition.cs:AnEventAfterTheCursorByOriginPosition_StoredWithALowerLocalSequence_IsAppliedWithoutARewindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:TheWorkersStreamReads_LockTheirRowsInCanonicalOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:TheWorkersRead_ALaterEventLeasedWhileTheEarlierIsHeld_IsRepairedByARewindAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.get_stream_events_with_origin_order(
  p_instance_id UUID,
  p_stream_ids UUID[],
  p_now TIMESTAMPTZ DEFAULT NOW(),
  p_lease_seconds INTEGER DEFAULT 300
) RETURNS TABLE(
  out_stream_id UUID,
  out_event_id UUID,
  out_event_type TEXT,
  out_event_data TEXT,
  out_metadata TEXT,
  out_scope TEXT,
  out_event_work_id UUID,
  out_perspective_name VARCHAR(200),
  out_commit_sequence BIGINT,
  out_attempts INTEGER,
  out_failures INTEGER,
  out_first_in_stream BOOLEAN,
  out_version BIGINT,
  out_cursor_generation BIGINT,
  out_follows_cursor_at BIGINT
) AS $$
DECLARE
  v_lease_expiry TIMESTAMPTZ;
  v_stamp_grace CONSTANT INTERVAL := INTERVAL '5 seconds';
  v_stamp_cutoff TIMESTAMPTZ;
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
BEGIN
  v_lease_expiry := p_now + (p_lease_seconds || ' seconds')::INTERVAL;
  v_stamp_cutoff := p_now - v_stamp_grace;

  -- Atomic claim+fetch (slice 25) + grace-windowed unstamped gate (mig 058) + live-owner gate
  -- (mig 059). A row is claimable only if its stream is NOT owned by a DIFFERENT live instance:
  -- enforcing single-writer-per-stream so two pods never apply one stream concurrently.
  -- 536: the event and the ledger row are each one probe per work row (LATERAL ... LIMIT 1 cannot be flattened into a
  -- join, so no plan can scan either table whole against the batch).
  WITH
  -- 566 (#2555): in map mode, the partitions this instance owns, read once per call through wh_partitions_i_own (the set
  -- form of wh_i_own: the same rule over the same table) and tested by hash membership, as the rank was tested by
  -- arithmetic. A per-row probe over the window would cost one index probe per row the window reads. Empty when off.
  mine_partitions AS MATERIALIZED (
    SELECT mp.partition_number
    FROM __SCHEMA__.wh_partitions_i_own(p_instance_id) AS mp(partition_number)
    WHERE v_map
  ),
  eligible AS (
    SELECT pe.event_work_id, pe.instance_id, pe.attempts
    FROM __SCHEMA__.wh_perspective_events pe
    CROSS JOIN LATERAL (
      SELECT es.commit_sequence
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = pe.event_id
        AND es.stream_id = pe.stream_id
      LIMIT 1
    ) es
    LEFT JOIN LATERAL (
      -- mig 059: single-writer gate. Do not claim a row whose stream is owned by a different LIVE instance. 317
      -- (#2027): the owner counts while the one liveness rule calls it live. Caller-owned / unowned / dead-owner
      -- streams stay claimable.
      SELECT 1 AS held
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = pe.stream_id
        AND ast.assigned_instance_id IS NOT NULL
        AND ast.assigned_instance_id <> p_instance_id
        AND ast.assigned_instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
        -- 566: the stored owner decides nothing in map mode, so the ledger is not read.
        AND NOT v_map
      LIMIT 1
    ) owner ON TRUE
    WHERE pe.stream_id = ANY(p_stream_ids)
      AND pe.processed_at IS NULL
      AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
      -- 536: the lease test is a filter on the batch's rows, never an index condition (IS TRUE keeps it out of the
      -- lease and per-instance indexes): as a range over a lease index it read every row the instance holds, or every
      -- lapsed row, whichever the statistics guessed was the smaller.
      AND (
        pe.instance_id IS NULL
        OR pe.lease_expiry < p_now
      ) IS TRUE
      AND (es.commit_sequence IS NOT NULL OR pe.created_at <= v_stamp_cutoff)
      -- 566 (#2555): in map mode a row is fetched exactly when this instance owns its partition (the set form of
      -- wh_i_own); the live-owner gate is the legacy mode's.
      AND CASE WHEN v_map THEN (pe.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp) ELSE owner.held IS NULL END
    -- 1710 (#3003): in (stream_id, perspective_name, event_id) order, the one order every waiting writer of
    -- wh_perspective_events locks in (a SKIP LOCKED pass can wait, #2845); before, by event_work_id.
    ORDER BY pe.stream_id, pe.perspective_name, pe.event_id
    FOR UPDATE OF pe SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_perspective_events pe
  SET instance_id = p_instance_id,
      lease_expiry = v_lease_expiry,
      attempts = pe.attempts + 1
  -- 536: by key, the locked rows as an index condition (an UPDATE ... FROM may be planned as a pass over the queue).
  WHERE pe.event_work_id = ANY(ARRAY(SELECT e.event_work_id FROM eligible e));

  RETURN QUERY
  SELECT
    pe.stream_id,
    es.event_id,
    es.event_type::TEXT,
    eb.event_data::TEXT,
    eb.metadata::TEXT,
    es.scope::TEXT,
    pe.event_work_id,
    pe.perspective_name,
    es.commit_sequence,
    pe.attempts,
    pe.failures,
    -- 264 (#1878): the event's position decides it, never a row. A version-1 event is first unless its stream also
    -- holds a version 0 (numbered from 0, before numbering was unified); the probe runs for version-1 rows only.
    CASE
      WHEN es.version = 0 THEN TRUE
      WHEN es.version = 1 THEN NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store e0
        WHERE e0.stream_id = es.stream_id AND e0.version = 0
      )
      ELSE FALSE
    END,
    -- 576 (#2551): the event's stream position, which the drain applies the stream in.
    es.version::BIGINT,
    -- 902 (#2788): the pair's cursor generation; null when it has no cursor. The planner reads each pair's cursor once.
    CASE WHEN pc.stream_id IS NOT NULL THEN COALESCE(pc.generation, 0) END,
    -- 1052 (#2933): the commit sequence of the cursor's event when this row is below it by commit sequence yet follows it
    -- in the stream's order: the cursor's event is of the row's origin, and the row follows every applied event of that
    -- origin by the cursor's complete marks. Null otherwise. Read from the cursor row the statement already joins (its
    -- at_ columns, written with the cursor), so no row reads anything more.
    CASE WHEN pc.at_event_id = pc.last_event_id
              AND pc.at_origin = es.origin_service_id
              AND pc.at_commit_sequence > es.commit_sequence
              AND COALESCE(pc.marks_complete, FALSE)
              AND __SCHEMA__._wh_follows_origin_marks(es.origin_service_id, es.origin_commit_sequence,
                    es.origin_stream_version, es.event_id, pc.mark_origin, pc.mark_position, pc.mark_id,
                    pc.mark_unpositioned_id, pc.mark_positioned_id, pc.mark_other_origins)
         THEN pc.at_commit_sequence
    END
  FROM __SCHEMA__.wh_perspective_events pe
  -- 536: the event by its key, one probe per work row.
  CROSS JOIN LATERAL (
    -- 1052 (#2933): and its origin columns, from the same row.
    SELECT s.event_id, s.stream_id, s.event_type, s.scope, s.commit_sequence, s.version,
           s.origin_service_id, s.origin_commit_sequence, s.origin_stream_version
    FROM __SCHEMA__.wh_event_store s
    WHERE s.event_id = pe.event_id
      AND s.stream_id = pe.stream_id
    LIMIT 1
  ) es
  -- Migration 072: COALESCE the offloaded ephemeral body back in. Sourced events have a non-NULL
  -- inline body so the join contributes nothing; ephemeral events read their body from wh_event_body.
  -- 536: by its key, one probe per work row.
  LEFT JOIN LATERAL (
    SELECT b.event_data, b.metadata
    FROM __SCHEMA__.wh_event_body b
    WHERE b.event_id = es.event_id
    LIMIT 1
  ) eb ON TRUE
  -- 536: the batch's rows by stream, the lease a filter on them (IS TRUE: as an index condition on the instance's lease
  -- it read every row the instance holds, which during a fan-out is the whole backlog).
  -- 902 (#2788): the pair's cursor, by its key.
  LEFT JOIN __SCHEMA__.wh_perspective_cursors pc
    ON pc.stream_id = pe.stream_id AND pc.perspective_name = pe.perspective_name
  WHERE (pe.instance_id = p_instance_id AND pe.lease_expiry > p_now) IS TRUE
    AND pe.processed_at IS NULL
    AND pe.stream_id = ANY(p_stream_ids)
    AND (es.commit_sequence IS NOT NULL OR pe.created_at <= v_stamp_cutoff)
  -- 575 (#2551): an unstamped event is read in stream order, its version, never by id.
  ORDER BY pe.stream_id, es.commit_sequence ASC NULLS LAST, es.version;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.get_stream_events_with_origin_order(UUID, UUID[], TIMESTAMPTZ, INTEGER) IS
'1710 (#3003): its SKIP LOCKED pass takes the rows in (stream_id, perspective_name, event_id) order. '
  '1052 (#2933): get_stream_events_with_cursor_generation (902) copied whole, with each row''s verdict against its cursor: '
'the cursor event''s commit sequence when the row is below it yet follows it in its origin''s order, else null. A new '
'name, because a function''s result never changes under its name (454).';

-- ---------------------------------------------------------------------------------------------
-- get_stream_events_in_stream_order: copied from its last word (576), with the 1710 delta: wh_perspective_events rows
-- in (stream_id, perspective_name, event_id) order.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/perspectives/perspectives-with-actions#no-row-contract</docs>
-- <docs>fundamentals/work-coordinator/commit-sequence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FirstEventInStreamReadTests.cs:GetStreamEvents_ReturnsWhetherEachEventIsTheFirstInItsStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/GetStreamEventsCommitSequencePropagationSqlTests.cs:GetStreamEvents_StampedReturnedUnstampedExcludedOnSameStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveFailureCounterSqlTests.cs:GetStreamEvents_SurfacesFailures_ForTheDeadLetterDecisionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/GetStreamEventsCrossPodOwnershipTests.cs:LiveOwnersExpiredLeaseRow_NotStolenByAnotherInstance</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkQueueBacklogCostSqlTests.cs:GetStreamEvents_ReadsWhatItsBatchHolds_NotTheBacklogAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:Fetch_TheNewOwnerFetchesTheStream_AndTheStoredOwnerNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ClaimPathsDecideThroughTheOwnershipTableGuardTests.cs:EveryClaimFunction_DecidesThroughWhIOwn_AndRanksOnlyInTheLegacyBranchAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#reads</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FetchInboxBatchStreamOrderSqlTests.cs:GetStreamEvents_CarriesEachEventsVersion_InStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/StreamOrderNeverByIdGuardTests.cs:NoStoreReceiveOrReplayFunction_OrdersAStreamById_InItsLatestDefinitionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:TheWorkersStreamReads_LockTheirRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.get_stream_events_in_stream_order(
  p_instance_id UUID,
  p_stream_ids UUID[],
  p_now TIMESTAMPTZ DEFAULT NOW(),
  p_lease_seconds INTEGER DEFAULT 300
) RETURNS TABLE(
  out_stream_id UUID,
  out_event_id UUID,
  out_event_type TEXT,
  out_event_data TEXT,
  out_metadata TEXT,
  out_scope TEXT,
  out_event_work_id UUID,
  out_perspective_name VARCHAR(200),
  out_commit_sequence BIGINT,
  out_attempts INTEGER,
  out_failures INTEGER,
  out_first_in_stream BOOLEAN,
  out_version BIGINT
) AS $$
DECLARE
  v_lease_expiry TIMESTAMPTZ;
  v_stamp_grace CONSTANT INTERVAL := INTERVAL '5 seconds';
  v_stamp_cutoff TIMESTAMPTZ;
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
BEGIN
  v_lease_expiry := p_now + (p_lease_seconds || ' seconds')::INTERVAL;
  v_stamp_cutoff := p_now - v_stamp_grace;

  -- Atomic claim+fetch (slice 25) + grace-windowed unstamped gate (mig 058) + live-owner gate
  -- (mig 059). A row is claimable only if its stream is NOT owned by a DIFFERENT live instance:
  -- enforcing single-writer-per-stream so two pods never apply one stream concurrently.
  -- 536: the event and the ledger row are each one probe per work row (LATERAL ... LIMIT 1 cannot be flattened into a
  -- join, so no plan can scan either table whole against the batch).
  WITH
  -- 566 (#2555): in map mode, the partitions this instance owns, read once per call through wh_partitions_i_own (the set
  -- form of wh_i_own: the same rule over the same table) and tested by hash membership, as the rank was tested by
  -- arithmetic. A per-row probe over the window would cost one index probe per row the window reads. Empty when off.
  mine_partitions AS MATERIALIZED (
    SELECT mp.partition_number
    FROM __SCHEMA__.wh_partitions_i_own(p_instance_id) AS mp(partition_number)
    WHERE v_map
  ),
  eligible AS (
    SELECT pe.event_work_id, pe.instance_id, pe.attempts
    FROM __SCHEMA__.wh_perspective_events pe
    CROSS JOIN LATERAL (
      SELECT es.commit_sequence
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = pe.event_id
        AND es.stream_id = pe.stream_id
      LIMIT 1
    ) es
    LEFT JOIN LATERAL (
      -- mig 059: single-writer gate. Do not claim a row whose stream is owned by a different LIVE instance. 317
      -- (#2027): the owner counts while the one liveness rule calls it live. Caller-owned / unowned / dead-owner
      -- streams stay claimable.
      SELECT 1 AS held
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = pe.stream_id
        AND ast.assigned_instance_id IS NOT NULL
        AND ast.assigned_instance_id <> p_instance_id
        AND ast.assigned_instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
        -- 566: the stored owner decides nothing in map mode, so the ledger is not read.
        AND NOT v_map
      LIMIT 1
    ) owner ON TRUE
    WHERE pe.stream_id = ANY(p_stream_ids)
      AND pe.processed_at IS NULL
      AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
      -- 536: the lease test is a filter on the batch's rows, never an index condition (IS TRUE keeps it out of the
      -- lease and per-instance indexes): as a range over a lease index it read every row the instance holds, or every
      -- lapsed row, whichever the statistics guessed was the smaller.
      AND (
        pe.instance_id IS NULL
        OR pe.lease_expiry < p_now
      ) IS TRUE
      AND (es.commit_sequence IS NOT NULL OR pe.created_at <= v_stamp_cutoff)
      -- 566 (#2555): in map mode a row is fetched exactly when this instance owns its partition (the set form of
      -- wh_i_own); the live-owner gate is the legacy mode's.
      AND CASE WHEN v_map THEN (pe.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp) ELSE owner.held IS NULL END
    -- 1710 (#3003): in (stream_id, perspective_name, event_id) order, the one order every waiting writer of
    -- wh_perspective_events locks in (a SKIP LOCKED pass can wait, #2845); before, by event_work_id.
    ORDER BY pe.stream_id, pe.perspective_name, pe.event_id
    FOR UPDATE OF pe SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_perspective_events pe
  SET instance_id = p_instance_id,
      lease_expiry = v_lease_expiry,
      attempts = pe.attempts + 1
  -- 536: by key, the locked rows as an index condition (an UPDATE ... FROM may be planned as a pass over the queue).
  WHERE pe.event_work_id = ANY(ARRAY(SELECT e.event_work_id FROM eligible e));

  RETURN QUERY
  SELECT
    pe.stream_id,
    es.event_id,
    es.event_type::TEXT,
    eb.event_data::TEXT,
    eb.metadata::TEXT,
    es.scope::TEXT,
    pe.event_work_id,
    pe.perspective_name,
    es.commit_sequence,
    pe.attempts,
    pe.failures,
    -- 264 (#1878): the event's position decides it, never a row. A version-1 event is first unless its stream also
    -- holds a version 0 (numbered from 0, before numbering was unified); the probe runs for version-1 rows only.
    CASE
      WHEN es.version = 0 THEN TRUE
      WHEN es.version = 1 THEN NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store e0
        WHERE e0.stream_id = es.stream_id AND e0.version = 0
      )
      ELSE FALSE
    END,
    -- 576 (#2551): the event's stream position, which the drain applies the stream in.
    es.version::BIGINT
  FROM __SCHEMA__.wh_perspective_events pe
  -- 536: the event by its key, one probe per work row.
  CROSS JOIN LATERAL (
    SELECT s.event_id, s.stream_id, s.event_type, s.scope, s.commit_sequence, s.version
    FROM __SCHEMA__.wh_event_store s
    WHERE s.event_id = pe.event_id
      AND s.stream_id = pe.stream_id
    LIMIT 1
  ) es
  -- Migration 072: COALESCE the offloaded ephemeral body back in. Sourced events have a non-NULL
  -- inline body so the join contributes nothing; ephemeral events read their body from wh_event_body.
  -- 536: by its key, one probe per work row.
  LEFT JOIN LATERAL (
    SELECT b.event_data, b.metadata
    FROM __SCHEMA__.wh_event_body b
    WHERE b.event_id = es.event_id
    LIMIT 1
  ) eb ON TRUE
  -- 536: the batch's rows by stream, the lease a filter on them (IS TRUE: as an index condition on the instance's lease
  -- it read every row the instance holds, which during a fan-out is the whole backlog).
  WHERE (pe.instance_id = p_instance_id AND pe.lease_expiry > p_now) IS TRUE
    AND pe.processed_at IS NULL
    AND pe.stream_id = ANY(p_stream_ids)
    AND (es.commit_sequence IS NOT NULL OR pe.created_at <= v_stamp_cutoff)
  -- 575 (#2551): an unstamped event is read in stream order, its version, never by id.
  ORDER BY pe.stream_id, es.commit_sequence ASC NULLS LAST, es.version;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.get_stream_events_in_stream_order(UUID, UUID[], TIMESTAMPTZ, INTEGER) IS
  '1710 (#3003): its SKIP LOCKED pass takes the rows in (stream_id, perspective_name, event_id) order. '
  '576 (#2551): get_stream_events with each event''s version (out_version), its stream position, which the perspective drain applies a stream by. A new name, because a function''s result never changes under its name (migration 454).';

-- ---------------------------------------------------------------------------------------------
-- get_stream_events_with_cursor_generation: copied from its last word (902), with the 1710 delta:
-- wh_perspective_events rows in (stream_id, perspective_name, event_id) order.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('get_stream_events_with_cursor_generation');

-- <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs:TheDrainFetch_CarriesEachRowsCursorGeneration_AndNoneForAPairWithoutACursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:TheWorkersStreamReads_LockTheirRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.get_stream_events_with_cursor_generation(
  p_instance_id UUID,
  p_stream_ids UUID[],
  p_now TIMESTAMPTZ DEFAULT NOW(),
  p_lease_seconds INTEGER DEFAULT 300
) RETURNS TABLE(
  out_stream_id UUID,
  out_event_id UUID,
  out_event_type TEXT,
  out_event_data TEXT,
  out_metadata TEXT,
  out_scope TEXT,
  out_event_work_id UUID,
  out_perspective_name VARCHAR(200),
  out_commit_sequence BIGINT,
  out_attempts INTEGER,
  out_failures INTEGER,
  out_first_in_stream BOOLEAN,
  out_version BIGINT,
  out_cursor_generation BIGINT
) AS $$
DECLARE
  v_lease_expiry TIMESTAMPTZ;
  v_stamp_grace CONSTANT INTERVAL := INTERVAL '5 seconds';
  v_stamp_cutoff TIMESTAMPTZ;
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
BEGIN
  v_lease_expiry := p_now + (p_lease_seconds || ' seconds')::INTERVAL;
  v_stamp_cutoff := p_now - v_stamp_grace;

  -- Atomic claim+fetch (slice 25) + grace-windowed unstamped gate (mig 058) + live-owner gate
  -- (mig 059). A row is claimable only if its stream is NOT owned by a DIFFERENT live instance:
  -- enforcing single-writer-per-stream so two pods never apply one stream concurrently.
  -- 536: the event and the ledger row are each one probe per work row (LATERAL ... LIMIT 1 cannot be flattened into a
  -- join, so no plan can scan either table whole against the batch).
  WITH
  -- 566 (#2555): in map mode, the partitions this instance owns, read once per call through wh_partitions_i_own (the set
  -- form of wh_i_own: the same rule over the same table) and tested by hash membership, as the rank was tested by
  -- arithmetic. A per-row probe over the window would cost one index probe per row the window reads. Empty when off.
  mine_partitions AS MATERIALIZED (
    SELECT mp.partition_number
    FROM __SCHEMA__.wh_partitions_i_own(p_instance_id) AS mp(partition_number)
    WHERE v_map
  ),
  eligible AS (
    SELECT pe.event_work_id, pe.instance_id, pe.attempts
    FROM __SCHEMA__.wh_perspective_events pe
    CROSS JOIN LATERAL (
      SELECT es.commit_sequence
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = pe.event_id
        AND es.stream_id = pe.stream_id
      LIMIT 1
    ) es
    LEFT JOIN LATERAL (
      -- mig 059: single-writer gate. Do not claim a row whose stream is owned by a different LIVE instance. 317
      -- (#2027): the owner counts while the one liveness rule calls it live. Caller-owned / unowned / dead-owner
      -- streams stay claimable.
      SELECT 1 AS held
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = pe.stream_id
        AND ast.assigned_instance_id IS NOT NULL
        AND ast.assigned_instance_id <> p_instance_id
        AND ast.assigned_instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
        -- 566: the stored owner decides nothing in map mode, so the ledger is not read.
        AND NOT v_map
      LIMIT 1
    ) owner ON TRUE
    WHERE pe.stream_id = ANY(p_stream_ids)
      AND pe.processed_at IS NULL
      AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
      -- 536: the lease test is a filter on the batch's rows, never an index condition (IS TRUE keeps it out of the
      -- lease and per-instance indexes): as a range over a lease index it read every row the instance holds, or every
      -- lapsed row, whichever the statistics guessed was the smaller.
      AND (
        pe.instance_id IS NULL
        OR pe.lease_expiry < p_now
      ) IS TRUE
      AND (es.commit_sequence IS NOT NULL OR pe.created_at <= v_stamp_cutoff)
      -- 566 (#2555): in map mode a row is fetched exactly when this instance owns its partition (the set form of
      -- wh_i_own); the live-owner gate is the legacy mode's.
      AND CASE WHEN v_map THEN (pe.partition_number % 10000) IN (SELECT mp.partition_number FROM mine_partitions mp) ELSE owner.held IS NULL END
    -- 1710 (#3003): in (stream_id, perspective_name, event_id) order, the one order every waiting writer of
    -- wh_perspective_events locks in (a SKIP LOCKED pass can wait, #2845); before, by event_work_id.
    ORDER BY pe.stream_id, pe.perspective_name, pe.event_id
    FOR UPDATE OF pe SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_perspective_events pe
  SET instance_id = p_instance_id,
      lease_expiry = v_lease_expiry,
      attempts = pe.attempts + 1
  -- 536: by key, the locked rows as an index condition (an UPDATE ... FROM may be planned as a pass over the queue).
  WHERE pe.event_work_id = ANY(ARRAY(SELECT e.event_work_id FROM eligible e));

  RETURN QUERY
  SELECT
    pe.stream_id,
    es.event_id,
    es.event_type::TEXT,
    eb.event_data::TEXT,
    eb.metadata::TEXT,
    es.scope::TEXT,
    pe.event_work_id,
    pe.perspective_name,
    es.commit_sequence,
    pe.attempts,
    pe.failures,
    -- 264 (#1878): the event's position decides it, never a row. A version-1 event is first unless its stream also
    -- holds a version 0 (numbered from 0, before numbering was unified); the probe runs for version-1 rows only.
    CASE
      WHEN es.version = 0 THEN TRUE
      WHEN es.version = 1 THEN NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store e0
        WHERE e0.stream_id = es.stream_id AND e0.version = 0
      )
      ELSE FALSE
    END,
    -- 576 (#2551): the event's stream position, which the drain applies the stream in.
    es.version::BIGINT,
    -- 902 (#2788): the pair's cursor generation; null when it has no cursor. The planner reads each pair's cursor once.
    CASE WHEN pc.stream_id IS NOT NULL THEN COALESCE(pc.generation, 0) END
  FROM __SCHEMA__.wh_perspective_events pe
  -- 536: the event by its key, one probe per work row.
  CROSS JOIN LATERAL (
    SELECT s.event_id, s.stream_id, s.event_type, s.scope, s.commit_sequence, s.version
    FROM __SCHEMA__.wh_event_store s
    WHERE s.event_id = pe.event_id
      AND s.stream_id = pe.stream_id
    LIMIT 1
  ) es
  -- Migration 072: COALESCE the offloaded ephemeral body back in. Sourced events have a non-NULL
  -- inline body so the join contributes nothing; ephemeral events read their body from wh_event_body.
  -- 536: by its key, one probe per work row.
  LEFT JOIN LATERAL (
    SELECT b.event_data, b.metadata
    FROM __SCHEMA__.wh_event_body b
    WHERE b.event_id = es.event_id
    LIMIT 1
  ) eb ON TRUE
  -- 536: the batch's rows by stream, the lease a filter on them (IS TRUE: as an index condition on the instance's lease
  -- it read every row the instance holds, which during a fan-out is the whole backlog).
  -- 902 (#2788): the pair's cursor, by its key.
  LEFT JOIN __SCHEMA__.wh_perspective_cursors pc
    ON pc.stream_id = pe.stream_id AND pc.perspective_name = pe.perspective_name
  WHERE (pe.instance_id = p_instance_id AND pe.lease_expiry > p_now) IS TRUE
    AND pe.processed_at IS NULL
    AND pe.stream_id = ANY(p_stream_ids)
    AND (es.commit_sequence IS NOT NULL OR pe.created_at <= v_stamp_cutoff)
  -- 575 (#2551): an unstamped event is read in stream order, its version, never by id.
  ORDER BY pe.stream_id, es.commit_sequence ASC NULLS LAST, es.version;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.get_stream_events_with_cursor_generation(UUID, UUID[], TIMESTAMPTZ, INTEGER) IS
'1710 (#3003): its SKIP LOCKED pass takes the rows in (stream_id, perspective_name, event_id) order. '
  '902 (#2788): get_stream_events_in_stream_order (576) copied whole, with each row''s cursor generation read in the same '
'statement (null when the pair has no cursor). A new name, because a function''s result never changes under its name (454).';

-- ---------------------------------------------------------------------------------------------
-- wh_renew_held_leases: copied from its last word (571), with the 1710 delta: the inbox and perspective rows in their
-- tables' one order.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/work-coordinator/batched-flushers</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldLeaseRenewalSqlTests.cs:RenewHeldLeases_Inbox_AFormerHolder_DoesNotExtendTheNewHoldersLease_AndReportsTheRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldLeaseRenewalSqlTests.cs:RenewHeldLeases_Inbox_TheHolder_RenewsTheRowAndItsStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldLeaseRenewalSqlTests.cs:RenewHeldLeases_Outbox_AFormerHolder_DoesNotExtendTheNewHoldersLease_AndReportsTheRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldLeaseRenewalSqlTests.cs:RenewHeldLeases_Outbox_TheHolder_RenewsTheRowAndItsStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldLeaseRenewalSqlTests.cs:RenewHeldLeases_PerspectiveEvent_AFormerHolder_DoesNotExtendTheNewHoldersLease_AndReportsTheRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldLeaseRenewalSqlTests.cs:RenewHeldLeases_PerspectiveEvent_TheHolder_RenewsTheRowAndItsStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldLeaseRenewalSqlTests.cs:RenewHeldLeases_ARowThatIsGoneOrCompleted_IsReportedNotRenewedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldLeaseRenewalSqlTests.cs:RenewHeldLeases_NoIds_ReportsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldLeaseRenewalSqlTests.cs:RenewHeldLeases_AnUnknownCategory_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/WorkTablesAreLockedInOneOrderTests.cs:TheHeldLeaseRenewal_TakesEachCategoryBeforeTheLedgerAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Renewal_KeepsARowWhileHandingOver_ButNotOnceThePartitionHasMovedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Renewal_SwitchOff_RenewsAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:RenewHeldLeases_LocksItsInboxRowsInMessageIdOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:RenewHeldLeases_LocksItsPerspectiveRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_renew_held_leases(
  p_category TEXT,
  p_instance_id UUID,
  p_ids UUID[],
  p_lease_seconds INTEGER DEFAULT 300
) RETURNS UUID[] AS $$
DECLARE
  v_new_expiry TIMESTAMPTZ := NOW() + (p_lease_seconds || ' seconds')::INTERVAL;
  v_renewed UUID[];
  v_streams UUID[];
  -- 571 (#2557): whether the service owns by map, read once.
  v_map BOOLEAN;
BEGIN
  IF p_ids IS NULL OR array_length(p_ids, 1) IS NULL THEN
    RETURN ARRAY[]::UUID[];
  END IF;
  v_map := __SCHEMA__.wh_partition_ownership_by_map();

  CASE p_category
    WHEN __CATEGORY_OUTBOX__ THEN
      -- 172's order: outbox rows in (stream_id, created_at, message_id) order, the order every waiting writer of
      -- the outbox uses. The lock re-asserts the holder, so a row another instance claimed is not renewed.
      WITH renewed AS (
        UPDATE __SCHEMA__.wh_outbox o
          SET lease_expiry = v_new_expiry
          FROM (
            SELECT l.message_id
            FROM __SCHEMA__.wh_outbox l
            WHERE l.message_id = ANY(p_ids)
              AND l.instance_id = p_instance_id
              AND l.processed_at IS NULL
              -- 571 (#2557): in map mode, only while this instance owns the row's partition (either state): the
              -- switch is read once, and the ownership is one primary-key probe per row.
              AND (NOT v_map OR l.partition_number IS NULL OR EXISTS (
                SELECT 1 FROM __SCHEMA__.wh_partition_ownership o
                WHERE o.partition_number = l.partition_number % 10000 AND o.owner_instance_id = p_instance_id))
            ORDER BY l.stream_id, l.created_at, l.message_id
            FOR UPDATE OF l
          ) locked
          WHERE o.message_id = locked.message_id
          RETURNING o.message_id, o.stream_id
      )
      SELECT array_agg(r.message_id), array_agg(r.stream_id) FILTER (WHERE r.stream_id IS NOT NULL)
        INTO v_renewed, v_streams
        FROM renewed r;
    WHEN __CATEGORY_INBOX__ THEN
      WITH
      -- 1710 (#3002): the rows are locked first, in message_id order, the one order every waiting writer of
      -- wh_inbox_state locks in (the bare statement took them in plan order), and written by key: an index condition on
      -- the locked ids, never a join the planner may turn into a pass over the queue.
      -- The other tests are written IS TRUE so they stay filters on the named rows: as index conditions they read every
      -- leased row of the queue (536). The lock re-asserts the holder.
      locked AS MATERIALIZED (
            SELECT l.message_id
        FROM __SCHEMA__.wh_inbox_state l
            WHERE l.message_id = ANY(p_ids)
          AND (l.instance_id = p_instance_id AND l.processed_at IS NULL) IS TRUE
          -- 571 (#2557): in map mode, only while this instance owns the row's partition (either state): the
          -- switch is read once, and the ownership is one primary-key probe per row.
              AND (NOT v_map OR l.partition_number IS NULL OR EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_partition_ownership o
                WHERE o.partition_number = l.partition_number % 10000 AND o.owner_instance_id = p_instance_id))
        ORDER BY l.message_id
            FOR UPDATE OF l
      ),
      renewed AS (
        UPDATE __SCHEMA__.wh_inbox_state s
          SET lease_expiry = v_new_expiry
          WHERE s.message_id = ANY(ARRAY(SELECT l.message_id FROM locked l))
          RETURNING s.message_id, s.stream_id
      )
      SELECT array_agg(r.message_id), array_agg(r.stream_id) FILTER (WHERE r.stream_id IS NOT NULL)
        INTO v_renewed, v_streams
        FROM renewed r;
    WHEN 'perspective_event' THEN
      WITH
      -- 1710 (#3003): the rows are locked first, in (stream_id, perspective_name, event_id) order, the one order every
      -- waiting writer of wh_perspective_events locks in (the bare statement took them in plan order), and written by key:
      -- an index condition on the locked ids, never a join the planner may turn into a pass over the queue.
      -- The other tests are written IS TRUE so they stay filters on the named rows: as index conditions they read every
      -- leased row of the queue (536). The lock re-asserts the holder.
      locked AS MATERIALIZED (
        SELECT l.event_work_id
        FROM __SCHEMA__.wh_perspective_events l
        WHERE l.event_work_id = ANY(p_ids)
          AND (l.instance_id = p_instance_id AND l.processed_at IS NULL) IS TRUE
          -- 571 (#2557): in map mode, only while this instance owns the row's partition (either state): the
          -- switch is read once, and the ownership is one primary-key probe per row.
              AND (NOT v_map OR l.partition_number IS NULL OR EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_partition_ownership o
                WHERE o.partition_number = l.partition_number % 10000 AND o.owner_instance_id = p_instance_id))
        ORDER BY l.stream_id, l.perspective_name, l.event_id
            FOR UPDATE OF l
      ),
      renewed AS (
        UPDATE __SCHEMA__.wh_perspective_events pe
          SET lease_expiry = v_new_expiry
          WHERE pe.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l))
          RETURNING pe.event_work_id, pe.stream_id
      )
      SELECT array_agg(r.event_work_id), array_agg(r.stream_id) FILTER (WHERE r.stream_id IS NOT NULL)
        INTO v_renewed, v_streams
        FROM renewed r;
    ELSE
      RAISE EXCEPTION 'wh_renew_held_leases: unknown category %', p_category
        USING HINT = 'Valid categories: outbox, inbox, perspective_event';
  END CASE;

  -- The stream leases of the renewed rows' streams that this instance is assigned (148), in stream_id order (172).
  IF v_streams IS NOT NULL THEN
    UPDATE __SCHEMA__.wh_active_streams ast
      SET lease_expiry = v_new_expiry
      FROM (
        SELECT a.stream_id
        FROM __SCHEMA__.wh_active_streams a
        WHERE a.stream_id = ANY(v_streams)
          AND a.assigned_instance_id = p_instance_id
        ORDER BY a.stream_id
        FOR UPDATE OF a
      ) locked
      WHERE ast.stream_id = locked.stream_id;
  END IF;

  -- The caller's ids this call did not renew, from the two arrays alone.
  RETURN ARRAY(
    SELECT asked.id FROM unnest(p_ids) AS asked(id)
    EXCEPT
    SELECT renewed.id FROM unnest(v_renewed) AS renewed(id)
  );
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.wh_renew_held_leases(TEXT, UUID, UUID[], INTEGER) IS
  '1710 (#3002, #3003): inbox rows are locked in message_id order and perspective rows in (stream_id, perspective_name, event_id) order. '
  'Batched lease extension per category for the supplied ids that p_instance_id holds and that are not yet processed, '
  'with the stream leases of their streams that it is assigned (148). Returns the ids it did not renew (another '
  'instance holds the row, it completed, or it is gone), which the caller stops holding (#1852). Outbox rows are '
  'locked in (stream_id, created_at, message_id) order and ledger rows in stream_id order (172). 571 (#2557): in map mode a row is renewed only while the caller owns its partition (active or handing over), so a renewal never keeps a row of a partition that has moved.';

-- ---------------------------------------------------------------------------------------------
-- renew_leases: copied from its last word (172), with the 1710 delta: the inbox and perspective rows in their tables'
-- one order, and the stream ledger's in stream_id order.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/work-coordinator/overview</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ActiveStreamLeaseExpirySqlTests.cs:RenewLeases_ExtendsTheStreamLease_ForTheOwnersStreamsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ActiveStreamLeaseExpirySqlTests.cs:RenewLeases_LeavesAStreamAssignedToAnotherInstanceAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RenewLeasesSqlTests.cs:RenewLeases_OutboxCategory_ExtendsLeaseExpiryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:RenewLeases_ForTheOutbox_TakesItsRowsInStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:RenewLeases_ForTheOutbox_RenewsTheStreamLedgerInStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:RenewLeases_LocksItsInboxRowsInMessageIdOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:RenewLeases_LocksItsPerspectiveRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.renew_leases(
  p_category TEXT,
  p_ids UUID[],
  p_lease_seconds INTEGER DEFAULT 300
) RETURNS INTEGER AS $$
DECLARE
  v_new_expiry TIMESTAMPTZ := NOW() + (p_lease_seconds || ' seconds')::INTERVAL;
  v_updated INTEGER;
  -- 172: the outbox branch's held streams, read before the ledger is locked; 1710: every branch's.
  v_streams UUID[];
  v_holders UUID[];
BEGIN
  IF p_ids IS NULL OR array_length(p_ids, 1) IS NULL THEN
    RETURN 0;
  END IF;

  CASE p_category
    WHEN __CATEGORY_OUTBOX__ THEN
      -- 172: outbox rows in (stream_id, created_at, message_id) order, then ledger rows in stream_id
      -- order: the table order and the row orders every waiting writer of the outbox and the ledger
      -- uses. As bare multi-row UPDATEs both followed whatever order the plan produced, and the
      -- ledger write waits against the claim's refresh of the same rows.
      UPDATE __SCHEMA__.wh_outbox o
        SET lease_expiry = v_new_expiry
        FROM (
          SELECT l.message_id
          FROM __SCHEMA__.wh_outbox l
          WHERE l.message_id = ANY(p_ids)
            AND l.processed_at IS NULL
          ORDER BY l.stream_id, l.created_at, l.message_id
          FOR UPDATE OF l
        ) locked
        WHERE o.message_id = locked.message_id;
      GET DIAGNOSTICS v_updated = ROW_COUNT;
      -- The streams and their holders are read first, without a lock, so the ledger statement below
      -- names only the ledger (WorkTablesAreLockedInOneOrderTests reads text order as lock order).
      SELECT array_agg(h.stream_id), array_agg(h.instance_id)
        INTO v_streams, v_holders
        FROM (
          SELECT DISTINCT o.stream_id, o.instance_id
          FROM __SCHEMA__.wh_outbox o
          WHERE o.message_id = ANY(p_ids)
            AND o.processed_at IS NULL
            AND o.stream_id IS NOT NULL
            AND o.instance_id IS NOT NULL
        ) h;
      UPDATE __SCHEMA__.wh_active_streams ast
        SET lease_expiry = v_new_expiry
        FROM (
          SELECT a.stream_id
          FROM unnest(v_streams, v_holders) AS held(stream_id, instance_id)
          JOIN __SCHEMA__.wh_active_streams a
            ON a.stream_id = held.stream_id
           AND a.assigned_instance_id = held.instance_id
          ORDER BY a.stream_id
          FOR UPDATE OF a
        ) locked
        WHERE ast.stream_id = locked.stream_id;
    WHEN __CATEGORY_INBOX__ THEN
      -- 162: renewing a lease is the purest case for the split. It used to rewrite a row carrying
      -- the whole message body and twenty indexes to move one timestamp.
      -- 1710 (#3002): the rows are locked first, in message_id order, the one order every waiting writer of
      -- wh_inbox_state locks in (the bare statement took them in plan order), and written by key: an index condition on
      -- the locked ids, never a join the planner may turn into a pass over the queue.
      WITH locked AS MATERIALIZED (
          SELECT l.message_id
        FROM __SCHEMA__.wh_inbox_state l
          WHERE l.message_id = ANY(p_ids)
          AND (l.processed_at IS NULL) IS TRUE
        ORDER BY l.message_id
          FOR UPDATE OF l
      )
      UPDATE __SCHEMA__.wh_inbox_state s
        SET lease_expiry = v_new_expiry
        WHERE s.message_id = ANY(ARRAY(SELECT l.message_id FROM locked l));
      GET DIAGNOSTICS v_updated = ROW_COUNT;
      -- 1710: the streams and their holders are read first, without a lock, so the ledger statement below names only the
      -- ledger (the outbox branch's shape: WorkTablesAreLockedInOneOrderTests reads text order as lock order, and a lock
      -- pass whose plan also read the work table would sit outside the work table's one order). The ledger rows are then
      -- locked in stream_id order (172's rule for wh_active_streams, which the claim's ledger pass follows) and written by
      -- key; the bare statement took them in plan order, and a release against a claim that each held a ledger row the
      -- other waited for lost one to a deadlock.
      SELECT array_agg(h.stream_id), array_agg(h.instance_id)
        INTO v_streams, v_holders
        FROM (
          SELECT DISTINCT ist.stream_id, ist.instance_id
        FROM __SCHEMA__.wh_inbox_state ist
        WHERE ist.message_id = ANY(p_ids)
            AND (ist.processed_at IS NULL) IS TRUE
            AND ist.stream_id IS NOT NULL
            AND ist.instance_id IS NOT NULL
        ) h;
      WITH locked AS MATERIALIZED (
          SELECT a.stream_id
          FROM unnest(v_streams, v_holders) AS held(stream_id, instance_id)
          JOIN __SCHEMA__.wh_active_streams a
            ON a.stream_id = held.stream_id
           AND a.assigned_instance_id = held.instance_id
          ORDER BY a.stream_id
          FOR UPDATE OF a
      )
      UPDATE __SCHEMA__.wh_active_streams ast
        SET lease_expiry = v_new_expiry
        WHERE ast.stream_id = ANY(ARRAY(SELECT l.stream_id FROM locked l));
    WHEN 'perspective_event' THEN
      -- 1710 (#3003): the rows are locked first, in (stream_id, perspective_name, event_id) order, the one order every
      -- waiting writer of wh_perspective_events locks in (the bare statement took them in plan order), and written by key:
      -- an index condition on the locked ids, never a join the planner may turn into a pass over the queue.
      WITH locked AS MATERIALIZED (
        SELECT l.event_work_id
        FROM __SCHEMA__.wh_perspective_events l
        WHERE l.event_work_id = ANY(p_ids)
          AND (l.processed_at IS NULL) IS TRUE
        ORDER BY l.stream_id, l.perspective_name, l.event_id
          FOR UPDATE OF l
      )
      UPDATE __SCHEMA__.wh_perspective_events w
        SET lease_expiry = v_new_expiry
        WHERE w.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l));
      GET DIAGNOSTICS v_updated = ROW_COUNT;
      -- 1710: the streams and their holders are read first, without a lock, so the ledger statement below names only the
      -- ledger (the outbox branch's shape: WorkTablesAreLockedInOneOrderTests reads text order as lock order, and a lock
      -- pass whose plan also read the work table would sit outside the work table's one order). The ledger rows are then
      -- locked in stream_id order (172's rule for wh_active_streams, which the claim's ledger pass follows) and written by
      -- key; the bare statement took them in plan order, and a release against a claim that each held a ledger row the
      -- other waited for lost one to a deadlock.
      SELECT array_agg(h.stream_id), array_agg(h.instance_id)
        INTO v_streams, v_holders
        FROM (
          SELECT DISTINCT pe.stream_id, pe.instance_id
        FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.event_work_id = ANY(p_ids)
            AND (pe.processed_at IS NULL) IS TRUE
            AND pe.stream_id IS NOT NULL
            AND pe.instance_id IS NOT NULL
        ) h;
      WITH locked AS MATERIALIZED (
          SELECT a.stream_id
          FROM unnest(v_streams, v_holders) AS held(stream_id, instance_id)
          JOIN __SCHEMA__.wh_active_streams a
            ON a.stream_id = held.stream_id
           AND a.assigned_instance_id = held.instance_id
          ORDER BY a.stream_id
          FOR UPDATE OF a
      )
      UPDATE __SCHEMA__.wh_active_streams ast
        SET lease_expiry = v_new_expiry
        WHERE ast.stream_id = ANY(ARRAY(SELECT l.stream_id FROM locked l));
    ELSE
      RAISE EXCEPTION 'renew_leases: unknown category %', p_category
        USING HINT = 'Valid categories: outbox, inbox, perspective_event';
  END CASE;

  RETURN v_updated;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.renew_leases(TEXT, UUID[], INTEGER) IS
  '1710 (#3002, #3003): inbox rows are locked in message_id order and perspective rows in (stream_id, perspective_name, event_id) order, then the ledger in stream_id order. '
  'Batched lease extension per category, for the supplied ids that are not yet processed, and the stream lease of the '
  'streams they hold (148). 172: the outbox branch locks its outbox rows in (stream_id, created_at, message_id) order '
  'and then its ledger rows in stream_id order.';

-- ---------------------------------------------------------------------------------------------
-- wh_release_holder_leases: copied from its last word (1140), with the 1710 delta: the inbox and perspective rows in
-- their tables' one order, and the stream ledger's in stream_id order.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_release_holder_leases');

-- <docs>fundamentals/work-coordinator/partition-assignment#releasing-a-holders-leases</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Ack_ARowRefundedBackToNoClaim_UnrecordsItsDerivationSchemeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:DeadlineSweep_AnInboxRowWhoseLeaseRanOut_IsStampedAs740sLapsedLaneStampsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Reap_AnInboxRowWhoseLeaseRanOut_IsStamped_AndOneStillLeasedIsNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Ack_RingsTheNewOwnerOnce_AndNeverTheOldOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Deregister_RingsTheLiveOwnerOfWhatItReleased_AndNotItselfAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCharacterizationSqlTests.cs:Reap_ReleasesEveryUnprocessedRowTheDeadInstanceHeld_KeepingItsAttempts_AndNothingElseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCharacterizationSqlTests.cs:Ack_ReleasesTheOldOwnersRowsOnEveryQueueInTheFlippedPartitions_WithTheAttemptRefundedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:ReleaseHolderLeases_LocksItsInboxRowsInMessageIdOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:ReleaseHolderLeases_LocksItsPerspectiveRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_release_holder_leases(
  p_holder UUID,
  -- The partitions to release in (numbers below 10,000); NULL releases every partition. A NULL element also releases
  -- the holder's rows that have no partition (a row without a stream), which only the safety sweep names.
  p_partitions INTEGER[],
  -- TRUE: the rows were never started, so the attempt their claim charged is given back (and a row given back to no
  -- claim un-records the derivation scheme that claim stamped, 740).
  p_refund BOOLEAN,
  -- TRUE: an inbox row whose lease had run out is stamped as the claim's lapsed-lease branch stamps it (740).
  p_stamp BOOLEAN,
  -- When set, only leases that ran out before it are released (the safety sweep); NULL releases every lease.
  p_expired_before TIMESTAMPTZ DEFAULT NULL,
  -- FALSE queues no doorbell (the reap wakes every live instance itself).
  p_ring BOOLEAN DEFAULT TRUE
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_now TIMESTAMPTZ := NOW();
  v_released INTEGER := 0;
  v_count INTEGER;
  v_all BOOLEAN := p_partitions IS NULL;
  -- Whether a row with no partition is released: always for a whole holder, and when the caller names a NULL.
  v_unpartitioned BOOLEAN := p_partitions IS NULL OR array_position(p_partitions, NULL) IS NOT NULL;
  -- The partitions the released rows were in, for the ring.
  v_touched INTEGER[] := ARRAY[]::INTEGER[];
  v_part INTEGER[];
  v_live UUID[];
  v_map BOOLEAN;
BEGIN
  IF p_holder IS NULL OR (p_partitions IS NOT NULL AND array_length(p_partitions, 1) IS NULL) THEN
    RETURN 0;
  END IF;

  -- The outbox first, its rows locked in (stream_id, created_at, message_id) order (172), the order every writer of the
  -- outbox uses; then the inbox and perspective work, then the ledger (571).
  WITH released AS (
    UPDATE __SCHEMA__.wh_outbox o
    SET attempts = CASE WHEN p_refund THEN GREATEST(o.attempts - 1, 0) ELSE o.attempts END,
        instance_id = NULL,
        lease_expiry = NULL
    FROM (
      SELECT l.message_id
      FROM __SCHEMA__.wh_outbox l
      WHERE l.instance_id = p_holder
        AND l.processed_at IS NULL
        AND l.published_at IS NULL
        AND (v_all OR l.partition_number % 10000 = ANY(p_partitions) OR (v_unpartitioned AND l.partition_number IS NULL))
        AND (p_expired_before IS NULL OR l.lease_expiry < p_expired_before)
      ORDER BY l.stream_id, l.created_at, l.message_id
      FOR UPDATE OF l
    ) locked
    WHERE o.message_id = locked.message_id
    RETURNING o.partition_number
  )
  SELECT count(*), COALESCE(array_agg(DISTINCT r.partition_number % 10000) FILTER (WHERE r.partition_number IS NOT NULL), ARRAY[]::INTEGER[])
    INTO v_count, v_part
  FROM released r;
  v_released := v_released + v_count;
  v_touched := v_touched || v_part;

    WITH
  -- 1710 (#3002): the rows are locked first, in message_id order, the one order every waiting writer of
  -- wh_inbox_state locks in (the bare statement took them in plan order), and written by key: an index condition on
  -- the locked ids, never a join the planner may turn into a pass over the queue.
  locked AS MATERIALIZED (
      SELECT l.message_id
    FROM __SCHEMA__.wh_inbox_state l
      WHERE l.instance_id = p_holder
        AND l.processed_at IS NULL
        AND (v_all OR l.partition_number % 10000 = ANY(p_partitions) OR (v_unpartitioned AND l.partition_number IS NULL))
        AND (p_expired_before IS NULL OR l.lease_expiry < p_expired_before)
    ORDER BY l.message_id
      FOR UPDATE OF l
  ),
  released AS (
    UPDATE __SCHEMA__.wh_inbox_state s
    SET attempts = CASE WHEN p_refund THEN GREATEST(s.attempts - 1, 0) ELSE s.attempts END,
        -- 740 (#2633): a refund back to no claim at all un-records the scheme the refunded claim stamped, since that claim
        -- never ran the row: the row's first run, whichever build it is on, records its own.
        derivation_scheme = CASE WHEN p_refund AND s.attempts <= 1 THEN NULL ELSE s.derivation_scheme END,
        -- 740's stamp, word for word, and on 740's predicate: the attempt this lease belonged to ended without a reported
        -- outcome. Guarded on error IS NULL so a recorded failure, the better diagnostic, is never papered over. A lease
        -- still running is released silently, as before.
        failure_reason = CASE
          WHEN p_stamp AND s.lease_expiry < v_now AND s.error IS NULL
          THEN 6  -- MessageFailureReason.LeaseExpired
          ELSE s.failure_reason
        END,
        error = CASE
          WHEN p_stamp AND s.lease_expiry < v_now AND s.error IS NULL
          THEN 'Attempt ' || s.attempts || ' ended without a reported outcome: lease held by instance '
               || s.instance_id::text || ' expired at ' || s.lease_expiry::text
               || ' (process terminated mid-dispatch, or the handler outran its lease). '
               || 'No dispatch failure was recorded for that attempt.'
          ELSE s.error
        END,
        instance_id = NULL,
        lease_expiry = NULL
    WHERE s.message_id = ANY(ARRAY(SELECT l.message_id FROM locked l))
    RETURNING s.partition_number
  )
  SELECT count(*), COALESCE(array_agg(DISTINCT r.partition_number % 10000) FILTER (WHERE r.partition_number IS NOT NULL), ARRAY[]::INTEGER[])
    INTO v_count, v_part
  FROM released r;
  v_released := v_released + v_count;
  v_touched := v_touched || v_part;

    WITH
  -- 1710 (#3003): the rows are locked first, in (stream_id, perspective_name, event_id) order, the one order every
  -- waiting writer of wh_perspective_events locks in (the bare statement took them in plan order), and written by key:
  -- an index condition on the locked ids, never a join the planner may turn into a pass over the queue.
  locked AS MATERIALIZED (
    SELECT l.event_work_id
    FROM __SCHEMA__.wh_perspective_events l
      WHERE l.instance_id = p_holder
        AND l.processed_at IS NULL
        AND (v_all OR l.partition_number % 10000 = ANY(p_partitions) OR (v_unpartitioned AND l.partition_number IS NULL))
        AND (p_expired_before IS NULL OR l.lease_expiry < p_expired_before)
    ORDER BY l.stream_id, l.perspective_name, l.event_id
      FOR UPDATE OF l
  ),
  released AS (
    UPDATE __SCHEMA__.wh_perspective_events pe
    SET attempts = CASE WHEN p_refund THEN GREATEST(pe.attempts - 1, 0) ELSE pe.attempts END,
        instance_id = NULL,
        lease_expiry = NULL
    WHERE pe.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l))
    RETURNING pe.partition_number
  )
  SELECT count(*), COALESCE(array_agg(DISTINCT r.partition_number % 10000) FILTER (WHERE r.partition_number IS NOT NULL), ARRAY[]::INTEGER[])
    INTO v_count, v_part
  FROM released r;
  v_released := v_released + v_count;
  v_touched := v_touched || v_part;

  -- 1710: the ledger rows are locked first, in stream_id order (172's rule for wh_active_streams, which the claim's
  -- ledger pass follows), and written by key; the bare statement took them in plan order, and a release against a claim
  -- that each held a ledger row the other waited for lost one to a deadlock.
  WITH locked AS MATERIALIZED (
    SELECT a.stream_id
    FROM __SCHEMA__.wh_active_streams a
    WHERE a.assigned_instance_id = p_holder
      AND (v_all OR a.partition_number % 10000 = ANY(p_partitions) OR (v_unpartitioned AND a.partition_number IS NULL))
      AND (p_expired_before IS NULL OR a.lease_expiry < p_expired_before)
    ORDER BY a.stream_id
    FOR UPDATE OF a
  )
  UPDATE __SCHEMA__.wh_active_streams ast
  SET assigned_instance_id = NULL,
      lease_expiry = NULL
  WHERE ast.stream_id = ANY(ARRAY(SELECT l.stream_id FROM locked l));

  -- One lossy wake per instance that may now claim what was released (#2958): the ring is a ring, never a payload and
  -- never needed for correctness. Named partitions ring their owners whether or not anything was released, since a
  -- partition that just flipped holds work nobody could claim while it handed over.
  IF p_ring THEN
    SELECT COALESCE(array_agg(l.instance_id ORDER BY l.instance_id), ARRAY[]::UUID[]) INTO v_live
    FROM __SCHEMA__.wh_live_instance_ids() l;
    v_map := __SCHEMA__.wh_partition_ownership_by_map();
    PERFORM __SCHEMA__._queue_doorbell('wh_work_i_' || t.target::text, 'orphan')
    FROM (
      SELECT DISTINCT CASE
               WHEN o.owner_instance_id = ANY(v_live) THEN o.owner_instance_id
               -- Legacy mode: the live rank the doorbell targeting routes a partition with no live owner to (566).
               WHEN NOT v_map AND cardinality(v_live) > 0 THEN v_live[1 + (p.partition_number % cardinality(v_live))]
             END AS target
      FROM unnest(CASE WHEN v_all THEN v_touched ELSE p_partitions END) AS p(partition_number)
      LEFT JOIN __SCHEMA__.wh_partition_ownership o ON o.partition_number = p.partition_number
      WHERE p.partition_number IS NOT NULL
    ) t
    WHERE t.target IS NOT NULL
      AND t.target <> p_holder
    ORDER BY t.target;
  END IF;

  RETURN v_released;
END;
$$;
COMMENT ON FUNCTION __SCHEMA__.wh_release_holder_leases(UUID, INTEGER[], BOOLEAN, BOOLEAN, TIMESTAMPTZ, BOOLEAN) IS
  '1710 (#3002, #3003): every table''s rows are locked in the table''s one order before they are written. '
  '1140 (#2958): the one release of a holder''s leases. p_holder''s unprocessed outbox, inbox and perspective rows in '
  'p_partitions (NULL: all; a NULL element: rows with no partition too) and its ledger rows there go back unassigned, '
  'only those whose lease ran out before p_expired_before when it is set. p_refund gives back the attempt (a row given '
  'back to no claim un-records its derivation scheme, 740); p_stamp stamps 740''s LeaseExpired diagnostic on an inbox '
  'row whose lease had run out. p_ring queues one ''orphan'' doorbell for each live instance that may now claim there '
  '(the named partitions'' owners, or the released rows'' partitions'' owners; in legacy mode the live rank for a '
  'partition with no live owner), never the holder. Returns how many queue rows it released. The outbox is locked in '
  '(stream_id, created_at, message_id) order (172); every row is read through the holder indexes.';

-- ---------------------------------------------------------------------------------------------
-- release_unprocessed_inbox: copied from its last word (740), with the 1710 delta: wh_inbox_state rows in message_id
-- order.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/work-coordinator/claim-loop#releasing-unstarted-work</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimDerivationSchemeSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGracefulReleaseSqlTests.cs:ReleaseUnprocessed_RefundsTheClaimAttemptAndClearsTheLeaseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGracefulReleaseSqlTests.cs:ReleaseUnprocessed_NeverDrivesAttemptsNegativeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGracefulReleaseSqlTests.cs:RepeatedOverClaim_DoesNotAccumulateAttemptsOnUntouchedRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:ReleaseUnprocessedInbox_LocksItsRowsInMessageIdOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.release_unprocessed_inbox(
  p_instance_id UUID,
  p_message_ids UUID[]
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_released INTEGER;
BEGIN
  -- 1710 (#3002): the rows are locked first, in message_id order, the one order every waiting writer of
  -- wh_inbox_state locks in (the bare statement took them in plan order), and written by key: an index condition on
  -- the locked ids, never a join the planner may turn into a pass over the queue.
  -- The lock asserts the two conditions the comments below describe.
  WITH locked AS MATERIALIZED (
    SELECT l.message_id
    FROM __SCHEMA__.wh_inbox_state l
    WHERE l.message_id = ANY(p_message_ids)
      AND (l.instance_id = p_instance_id AND l.processed_at IS NULL) IS TRUE
    ORDER BY l.message_id
    FOR UPDATE OF l
  )
  UPDATE __SCHEMA__.wh_inbox_state ist
  SET
      -- GREATEST(...,0) keeps the budget from going negative under a duplicated release (retry,
      -- at-least-once flush, a shutdown path that runs twice). A negative budget would make the row
      -- effectively un-dead-letterable, trading this bug for an unbounded-retry one.
      attempts = GREATEST(ist.attempts - 1, 0),
      -- 740 (#2633): a refund back to no claim at all un-records the scheme the refunded claim stamped, since that
      -- claim never ran the row: the row's first run, whichever build it is on, records its own.
      derivation_scheme = CASE WHEN ist.attempts <= 1 THEN NULL ELSE ist.derivation_scheme END,
      -- Clear the lease so the row is immediately claimable again rather than invisible until it
      -- would have expired. Handing work back is the whole point; making the caller wait out a lease
      -- it explicitly relinquished would just reintroduce the stall.
      instance_id = NULL,
      lease_expiry = NULL
    WHERE ist.message_id = ANY(ARRAY(SELECT l.message_id FROM locked l))
    -- Scoped to the caller's OWN claim. A release from an instance that does not hold the row is a
    -- no-op: without this, one worker could unlock a row another instance is actively dispatching
    -- and two workers would handle the same message concurrently. This predicate is also what makes
    -- the call idempotent: after the first release instance_id is NULL, so a repeat matches nothing
    -- and cannot refund twice.
    AND ist.instance_id = p_instance_id
    -- Never disturb rows that already completed.
    AND ist.processed_at IS NULL;

  GET DIAGNOSTICS v_released = ROW_COUNT;
  RETURN v_released;
END;
$$;

-- ---------------------------------------------------------------------------------------------
-- release_unstarted_leases: copied from its last word (740), with the 1710 delta: the inbox and perspective rows in
-- their tables' one order, and the stream ledger's in stream_id order.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('release_unstarted_leases');

-- <docs>fundamentals/work-coordinator/claim-loop#releasing-unstarted-work</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimDerivationSchemeSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReleasedStreamFollowsItsAssignmentSqlTests.cs:AReleasedPerspectiveStream_IsClaimedNextByTheLiveInstanceItsPartitionIsAssignedToAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReleasedStreamFollowsItsAssignmentSqlTests.cs:AReleasedPerspectiveStreamWhosePartitionIsAssignedToTheReleaser_ComesBackToItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReleasedStreamFollowsItsAssignmentSqlTests.cs:AReleaseLeavesAStreamItDoesNotNameWithItsOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BoundedAcquisitionRewriteSqlTests.cs:ReleaseUnstartedLeases_ReturnsOnlyTheNamedStreamsRefundsTheAttemptAndOpensThemToSiblingsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BoundedAcquisitionRewriteSqlTests.cs:ReleaseUnstartedLeases_NeverTouchesAnotherInstancesLeasesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:ReleaseUnstartedLeases_LocksItsInboxRowsInMessageIdOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkCanonicalLockOrderSqlTests.cs:ReleaseUnstartedLeases_LocksItsPerspectiveRowsInCanonicalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.release_unstarted_leases(
  p_instance_id UUID,
  p_inbox_stream_ids UUID[],
  p_perspective_stream_ids UUID[]
) RETURNS TABLE(inbox_released INTEGER, perspective_released INTEGER) AS $$
DECLARE
  v_inbox INTEGER := 0;
  v_perspective INTEGER := 0;
BEGIN
  IF p_inbox_stream_ids IS NOT NULL AND array_length(p_inbox_stream_ids, 1) > 0 THEN
    -- 162: stream_id is on the lease table as an immutable copy, so the whole predicate and the
    -- whole update are local to it and never touch the wide row.
    -- 1710 (#3002): the rows are locked first, in message_id order, the one order every waiting writer of
    -- wh_inbox_state locks in (the bare statement took them in plan order), and written by key: an index condition on
    -- the locked ids, never a join the planner may turn into a pass over the queue.
    WITH locked AS MATERIALIZED (
      SELECT l.message_id
      FROM __SCHEMA__.wh_inbox_state l
      WHERE l.instance_id = p_instance_id
        AND l.processed_at IS NULL
        AND l.stream_id = ANY(p_inbox_stream_ids)
      ORDER BY l.message_id
      FOR UPDATE OF l
    )
    UPDATE __SCHEMA__.wh_inbox_state ist
    SET attempts = GREATEST(ist.attempts - 1, 0),
        -- 740 (#2633): a refund back to no claim at all un-records the scheme the refunded claim stamped, since that
        -- claim never ran the row: the row's first run, whichever build it is on, records its own.
        derivation_scheme = CASE WHEN ist.attempts <= 1 THEN NULL ELSE ist.derivation_scheme END,
        instance_id = NULL,
        lease_expiry = NULL
    WHERE ist.message_id = ANY(ARRAY(SELECT l.message_id FROM locked l));
    GET DIAGNOSTICS v_inbox = ROW_COUNT;
  END IF;
  IF p_perspective_stream_ids IS NOT NULL AND array_length(p_perspective_stream_ids, 1) > 0 THEN
    -- 1710 (#3003): the rows are locked first, in (stream_id, perspective_name, event_id) order, the one order every
    -- waiting writer of wh_perspective_events locks in (the bare statement took them in plan order), and written by key:
    -- an index condition on the locked ids, never a join the planner may turn into a pass over the queue.
    WITH locked AS MATERIALIZED (
      SELECT l.event_work_id
      FROM __SCHEMA__.wh_perspective_events l
      WHERE l.instance_id = p_instance_id
        AND l.processed_at IS NULL
        AND l.stream_id = ANY(p_perspective_stream_ids)
      ORDER BY l.stream_id, l.perspective_name, l.event_id
      FOR UPDATE OF l
    )
    UPDATE __SCHEMA__.wh_perspective_events pe
    SET attempts = GREATEST(pe.attempts - 1, 0),
        instance_id = NULL,
        lease_expiry = NULL
    WHERE pe.event_work_id = ANY(ARRAY(SELECT l.event_work_id FROM locked l));
    GET DIAGNOSTICS v_perspective = ROW_COUNT;
  END IF;
  -- End this instance's ownership of the released streams so the unowned path opens to siblings.
  -- 563 (#2545): the ledger owner is cleared, not only its lease. Perspective acquisition lets the named owner claim
  -- whatever its lease and keeps every other instance out while that owner is live, so a lease ended alone handed a
  -- released perspective stream straight back to the live instance that released it. deregister_instance (463) clears
  -- the owner the same way. The predicate is unchanged, and with it the plan: the releaser's ledger rows by
  -- idx_active_streams_instance, filtered to the named streams.
  -- 1710: the ledger rows are locked first, in stream_id order (172's rule for wh_active_streams, which the claim's
  -- ledger pass follows), and written by key; the bare statement took them in plan order, and a release against a claim
  -- that each held a ledger row the other waited for lost one to a deadlock.
  WITH locked AS MATERIALIZED (
    SELECT a.stream_id
    FROM __SCHEMA__.wh_active_streams a
    WHERE a.assigned_instance_id = p_instance_id
      AND a.stream_id = ANY(COALESCE(p_inbox_stream_ids, ARRAY[]::UUID[]) || COALESCE(p_perspective_stream_ids, ARRAY[]::UUID[]))
    ORDER BY a.stream_id
    FOR UPDATE OF a
  )
  UPDATE __SCHEMA__.wh_active_streams ast
  SET assigned_instance_id = NULL,
      lease_expiry = NULL
  WHERE ast.stream_id = ANY(ARRAY(SELECT l.stream_id FROM locked l));
  RETURN QUERY SELECT v_inbox, v_perspective;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.release_unstarted_leases(UUID, UUID[], UUID[]) IS
  '1710 (#3002, #3003): every table''s rows are locked in the table''s one order before they are written. '
  'Releases the calling instance''s leased-but-not-started inbox and perspective rows in the given streams back to '
  'unassigned (attempt refunded, lease cleared) and ends its ownership of those streams, clearing the stored owner so '
  'the live instance each stream''s partition is assigned to claims it next (145, #724; 563, #2545). Called by the '
  'instance itself (a stuck claim loop, a halt, a failed batch); never by a sibling. 740 (#2633): a refund to no claim un-records the derivation scheme the refunded claim stamped.';

-- ---------------------------------------------------------------------------------------------
-- wh_drop_exhausted_inbox_rows: copied from its last word (350), with the 1710 delta: wh_inbox_state rows in
-- message_id order.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/observability/stuck-row-sentinel#exhausted-rows-are-concluded</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ExhaustedInboxDropSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperFleetRecoveryTests.cs:DropExhaustedInboxRows_DropsOnlyTheGivenRowsPastTheCeilingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:DropExhaustedInboxRows_LocksItsRowsInMessageIdOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxCanonicalLockOrderSqlTests.cs:DropExhaustedInboxRows_InDebugMode_LocksItsRowsInMessageIdOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_drop_exhausted_inbox_rows(
  p_message_ids UUID[],
  p_max_attempts INTEGER
) RETURNS INTEGER AS $$
DECLARE
  v_debug_mode BOOLEAN;
  v_rows INTEGER;
BEGIN
  IF p_message_ids IS NULL OR cardinality(p_message_ids) = 0 THEN
    RETURN 0;
  END IF;

  SELECT COALESCE(
    (SELECT setting_value::BOOLEAN FROM __SCHEMA__.wh_settings WHERE setting_key = 'debug_mode'),
    FALSE
  ) INTO v_debug_mode;

  IF v_debug_mode THEN
    -- 1710 (#3002): the rows are locked first, in message_id order, the one order every waiting writer of
    -- wh_inbox_state locks in (the bare statement took them in plan order), and written by key: an index condition on
    -- the locked ids, never a join the planner may turn into a pass over the queue.
    WITH locked AS MATERIALIZED (
      SELECT l.message_id
      FROM __SCHEMA__.wh_inbox_state l
      WHERE l.message_id = ANY(p_message_ids)
        AND (l.processed_at IS NULL AND l.attempts > p_max_attempts) IS TRUE
      ORDER BY l.message_id
      FOR UPDATE OF l
    )
    UPDATE __SCHEMA__.wh_inbox_state s
    SET processed_at = NOW(), instance_id = NULL, lease_expiry = NULL
    WHERE s.message_id = ANY(ARRAY(SELECT l.message_id FROM locked l));
  ELSE
    -- 1710 (#3002): each message row and its state row, which goes with it through the cascade, are locked first, in
    -- message_id order, and deleted by key.
    WITH locked AS MATERIALIZED (
      SELECT m.message_id
      FROM __SCHEMA__.wh_inbox m
      JOIN __SCHEMA__.wh_inbox_state s ON s.message_id = m.message_id
      WHERE m.message_id = ANY(p_message_ids)
        AND (s.processed_at IS NULL AND s.attempts > p_max_attempts) IS TRUE
      ORDER BY m.message_id
      FOR UPDATE OF m, s
    )
    DELETE FROM __SCHEMA__.wh_inbox i
    WHERE i.message_id = ANY(ARRAY(SELECT l.message_id FROM locked l));
  END IF;
  GET DIAGNOSTICS v_rows = ROW_COUNT;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.wh_drop_exhausted_inbox_rows(UUID[], INTEGER) IS
  '1710 (#3002): locks its rows in message_id order before it writes them. '
  '350 (#2117): drops the given inbox rows that are still unprocessed and past p_max_attempts (stamped processed_at in '
  'debug mode, deleted otherwise) and returns how many. The maintenance cycle calls it for exhausted control-plane rows, '
  'which are never stored in the dead-letter table, when no dispatcher concluded them.';
