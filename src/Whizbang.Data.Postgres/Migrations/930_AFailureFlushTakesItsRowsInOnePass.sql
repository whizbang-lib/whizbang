-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 930_AFailureFlushTakesItsRowsInOnePass.sql
-- Date: 2026-12-04
-- Description: A failure flush locks every outbox row it writes in one ordered pass before it writes any (#2830).
--
--              process_outbox_failures visits its failures in (stream_id, created_at, message_id) order (172) and, for
--              each, locks the failed row and then the rest of its run: the later rows of the stream its holder still
--              leases (171, 412, 579). A run is not bounded by the next failure. With two failures on one stream, F1 and
--              F2, and a row of another holder between them (F2 itself, leased elsewhere), F1's run reached past F2, so
--              the flush held R (after F2) while it waited on F2. A completion of F2 and R, which locks in that order,
--              held F2 and waited on R: a deadlock, reported at complete_outbox_published's DELETE. Found by the
--              concurrent rounds of OutboxStreamRunDeadlockSqlTests, once in 600 rounds.
--
--              Now every row the function writes (each failed row, and each run row it releases) is locked first in one
--              (stream_id, created_at, message_id) pass, the pass flush_completions already takes for the same rows
--              (245, #1785), and a run releases only the rows that pass locked, so the writes after it take no lock and
--              wait on nothing. Re-reading a run after the pass would lock a row leased to the holder since the pass read
--              it, after rows of later streams the pass already holds: the same crossing, one statement later. Such a
--              row stays leased to its holder, as a row its claim leases after the release statement always could.
--
--                process_outbox_failures   579's definition, with the pass before the loop.
--
--              Cost: no new write and no new statement on the claim or completion path. The failure path takes one
--              more statement per flush, the lock pass: a primary-key probe per failed row, and per retried row a range
--              scan of its stream after it on idx_outbox_stream_emission (the run walk's index; the holder test is on
--              an INCLUDEd column), priced by the run. A failed row is now locked by the pass before its UPDATE, one row
--              lock per failure; the run rows were already locked before their release (412).
--
-- Reversal: reversible (the down file restores 579's process_outbox_failures)
-- Dependencies: 579 (process_outbox_failures, emission_position, idx_outbox_stream_emission), 245 (flush_completions'
--               pass), 172 (the canonical outbox lock order)
-- Objects: process_outbox_failures
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- process_outbox_failures: copied from its last word (579), with the 930 delta: every row it writes is locked first.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('process_outbox_failures');

-- <docs>fundamentals/work-coordinator/per-stream-drain</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ProcessOutboxFailures_TakesItsRowsInStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunSqlTests.cs:ProcessOutboxFailures_MidRun_ReleasesTheRestOfTheRunToBeRetriedInOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxInboxFailureReasonSqlTests.cs:OutboxFailure_InTheShapeTheRuntimeWrites_KeepsItsReasonAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimOrphanedAttemptsIncrementSqlTests.cs:ProcessOutboxFailures_DoesNotDoubleCountAttemptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ProcessOutboxFailures_TakesTheRunItReleasesInStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ProcessOutboxFailures_TwoFailuresOfAStream_WhileAnotherTransactionCompletesTheSecondAndTheRun_NeverDeadlocksAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ProcessOutboxFailures_ARowLeasedBehindAFailureAfterItsRowsAreLocked_IsNotTakenOutOfOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ConcurrentClaimsDrainsContinuationsCompletionsAndFailureReleases_NeverDeadlockAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.process_outbox_failures(
  p_failures JSONB,
  p_now TIMESTAMPTZ
) RETURNS VOID AS $$
DECLARE
  v_failure RECORD;
  v_schedule_id TEXT;
  v_delivery INTEGER;
  -- 171: where the failed row sat, so the rest of its run can be released behind it.
  v_holder UUID;
  v_stream UUID;
  -- 579 (#2551): the failed row's place in its stream; the rows after it in emission order are its run's rest.
  v_emission BIGINT;
  -- 930 (#2830): the run rows the lock pass locked; the loop releases these and no others.
  v_run_ids UUID[];
BEGIN
  IF jsonb_array_length(p_failures) = 0 THEN RETURN; END IF;

  -- 930 (#2830): every outbox row the loop below writes is locked first, in one (stream_id, created_at, message_id)
  -- pass, as flush_completions locks them (245). kind 2: a failed row, which the loop writes whatever its state. kind 3:
  -- the rest of a failed row's run, which the loop releases while its holder still leases it and it is pending. The
  -- loop visited the failures in that order, but each one locked its row and then its run, and a run is not bounded by
  -- the next failure: with two failures on one stream and a row of another holder between them, the first failure's run
  -- reached past the second failed row, so the flush held a later row of the stream while it waited on an earlier one.
  -- A completion of the same rows, which locks in that order, closed the cycle.
  --
  -- The loop then writes only rows the pass locked: the failed rows, and of each run the rows collected here. A row
  -- leased to the holder after the pass read the runs is not released: locked now, it would be locked after rows of
  -- later streams the pass already holds, which is the same crossing again. With every row held first, the loop waits
  -- on nothing.
  SELECT array_agg(locked.message_id) FILTER (WHERE locked.k_kind = 3)
  INTO v_run_ids
  FROM (
    SELECT o.message_id, k.k_kind
    FROM __SCHEMA__.wh_outbox o
    JOIN (
      SELECT f.id AS k_id, 2 AS k_kind, NULL::UUID AS k_holder
      FROM (
        SELECT (e.elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID AS id
        FROM jsonb_array_elements(p_failures) AS e(elem)
      ) f
      UNION ALL
      SELECT t.message_id, 3, f.instance_id
      FROM __SCHEMA__.wh_outbox f
      JOIN __SCHEMA__.wh_outbox t
        ON t.stream_id = f.stream_id
       -- 579 (#2551): the rest of the run is the rows after the failed one in emission order, as the loop releases them.
       AND t.emission_position > f.emission_position
       AND t.instance_id = f.instance_id
      WHERE f.message_id IN (
          SELECT (e.elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID
          FROM jsonb_array_elements(p_failures) AS e(elem))
        AND f.instance_id IS NOT NULL
        AND f.stream_id IS NOT NULL
        AND f.stream_id <> __EMPTY_UUID__::uuid
        -- An at-most-once schedule occurrence is parked, never retried, so it releases no run.
        AND NOT (f.metadata->>'scheduleId' IS NOT NULL
                 AND COALESCE((f.metadata->>'deliveryGuarantee')::INTEGER, 0) = 1)
        AND t.processed_at IS NULL
        AND t.published_at IS NULL
        AND t.coalesce_group IS NULL
    ) k ON o.message_id = k.k_id
    WHERE k.k_kind = 2
       OR (o.instance_id = k.k_holder
           AND o.processed_at IS NULL
           AND o.published_at IS NULL
           AND o.coalesce_group IS NULL)
    ORDER BY o.stream_id, o.created_at, o.message_id
    FOR UPDATE OF o
  ) locked;

  -- 172: the failures are visited in (stream_id, created_at, message_id) order, not the order the
  -- flush delivered them in. Each one locks its row and then the rest of its run, which lie after it
  -- in that same order, so a flush takes its rows in one ascending pass, the order every other
  -- waiting writer of wh_outbox uses (complete_outbox_published, renew_leases). The read that sorts
  -- them takes no lock. A failure whose row is gone sorts last and updates nothing, as before.
  FOR v_failure IN
    SELECT f.msg_id, f.status_flags, f.error_message, f.failure_reason
    FROM (
      SELECT
        (e.elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID as msg_id,
        (e.elem->>'CompletedStatus')::INTEGER as status_flags,
        e.elem->>'Error' as error_message,
        COALESCE(e.elem->>'Reason', e.elem->>'FailureReason')::INTEGER as failure_reason,
        e.ord
      FROM jsonb_array_elements(p_failures) WITH ORDINALITY AS e(elem, ord)
    ) f
    LEFT JOIN __SCHEMA__.wh_outbox fo ON fo.message_id = f.msg_id
    ORDER BY fo.stream_id NULLS LAST, fo.created_at, f.msg_id, f.ord
  LOOP
    SELECT o.metadata->>'scheduleId', COALESCE((o.metadata->>'deliveryGuarantee')::INTEGER, 0),
           o.instance_id, o.stream_id, o.emission_position
    INTO v_schedule_id, v_delivery, v_holder, v_stream, v_emission
    FROM __SCHEMA__.wh_outbox o
    WHERE o.message_id = v_failure.msg_id;

    IF v_schedule_id IS NOT NULL THEN
      INSERT INTO __SCHEMA__.wh_schedule_runs
        (schedule_id, occurrence_id, fired_at, status, error_message)
      VALUES (v_schedule_id::UUID, v_failure.msg_id, p_now, 1, v_failure.error_message);
    END IF;

    IF v_schedule_id IS NOT NULL AND v_delivery = 1 THEN
      -- AT-MOST-ONCE (delivery_guarantee = 1): never redeliver. Parked terminally; the failure is
      -- durably recorded in wh_schedule_runs above, which is what makes this safe.
      UPDATE __SCHEMA__.wh_outbox o
      SET status = o.status | v_failure.status_flags | 32768,  -- Set Failed bit (32768)
          error = v_failure.error_message,
          failure_reason = COALESCE(v_failure.failure_reason, 0),
          scheduled_for = 'infinity'::TIMESTAMPTZ,             -- terminal: no retry, ever
          instance_id = NULL,
          lease_expiry = NULL
      WHERE o.message_id = v_failure.msg_id;
    ELSE
      -- Default (at-least-once, and every non-schedule message): retry with backoff. Attempts are
      -- counted by claim_orphaned_outbox alone, so the backoff reads o.attempts as it stands.
      UPDATE __SCHEMA__.wh_outbox o
      SET status = o.status | v_failure.status_flags | 32768,  -- Set Failed bit (32768)
          error = v_failure.error_message,
          failure_reason = COALESCE(v_failure.failure_reason, 0),  -- Default to Unknown (0)
          -- Exponential backoff: 30s * 2^attempts, capped at 5 minutes
          scheduled_for = p_now + (INTERVAL '30 seconds' * LEAST(POWER(2, LEAST(o.attempts, 10)), 10)),
          instance_id = NULL,
          lease_expiry = NULL
      WHERE o.message_id = v_failure.msg_id;

      -- 171: release the rest of the run. The rows of the same stream after the failed one that its
      -- holder still leases were claimed with it and must not publish ahead of its retry. Before
      -- this they stayed leased, the next drain of the stream fetched them, and they went out
      -- before the row that failed. Released, they are unowned and the acquisition's ordering rule
      -- (an earlier row deferred into the future blocks the later ones) holds them behind the
      -- retry. The attempt their claim charged is refunded: none of them was attempted. One range
      -- scan on idx_outbox_stream_run from the failed row's position; the holder test is an index
      -- filter on an INCLUDEd column.
      IF v_holder IS NOT NULL AND v_stream IS NOT NULL AND v_stream <> __EMPTY_UUID__::uuid THEN
        -- 412: the run's rows are locked in (created_at, message_id) order before they are released. The bare
        -- multi-row UPDATE locked them in whatever order its plan read them, which on a plan that reads the heap is not
        -- the stream's, so it could hold a later row of the run while waiting on an earlier one that a completion of
        -- the same rows, locking in stream order, already held: a deadlock.
        UPDATE __SCHEMA__.wh_outbox o
        SET instance_id = NULL,
            lease_expiry = NULL,
            attempts = GREATEST(o.attempts - 1, 0)
        FROM (
          SELECT r.message_id
          FROM __SCHEMA__.wh_outbox r
          WHERE r.stream_id = v_stream
            AND r.emission_position > v_emission
            -- 930 (#2830): only the run rows the lock pass locked, so this takes no lock the pass did not.
            AND r.message_id = ANY(v_run_ids)
            AND r.instance_id = v_holder
            AND r.processed_at IS NULL
            AND r.published_at IS NULL
            AND r.coalesce_group IS NULL
          ORDER BY r.created_at, r.message_id
          FOR UPDATE OF r
        ) run
        WHERE o.message_id = run.message_id
          AND o.instance_id = v_holder
          AND o.processed_at IS NULL
          AND o.published_at IS NULL
          AND o.coalesce_group IS NULL;
      END IF;
    END IF;
  END LOOP;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.process_outbox_failures(JSONB, TIMESTAMPTZ) IS
  '412: the run a retried row releases is locked in (created_at, message_id) order, whatever the plan reads. '
  'Processes outbox message failures: sets the Failed flag, records the error and reason, and '
  'schedules the retry with exponential backoff (capped at 5 minutes), releasing the lease for '
  'reclaim. A failing schedule occurrence also lands a wh_schedule_runs Failed row, and an '
  'at-most-once schedule (delivery_guarantee=1) is parked terminally instead of retried. Reads the '
  'element the runtime writes (MessageId, Reason) as well as the older name (FailureReason). 171: a '
  'retried row releases the rest of its run (later rows of its stream its holder still leases, attempt '
  'refunded), so the stream is retried in order. 172: the failures are applied in (stream_id, created_at, message_id) '
  'order, so the rows are locked in the order every waiting writer of wh_outbox uses. 930 (#2830): every row it writes '
  '(the failed rows and the runs they release) is locked first in one (stream_id, created_at, message_id) pass, so a run '
  'that reaches past a later failed row of its stream is never held while that row is waited on; a run releases only '
  'the rows that pass locked, so nothing is locked after it.';
