-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1832_ACanceledScheduleCancelsItsUndeliveredOccurrences.sql
-- Date: 2026-12-29
-- Description: Canceling a schedule cancels the occurrences it fired that have not been delivered yet (#3410).
--
--              wh_transition_schedule marked the schedule only. An occurrence it had already put in the outbox still
--              ran: one waiting to be picked up, one a pre-fire hook deferred to a later time, one waiting on a retry.
--              A deferred occurrence could run long after its schedule was canceled.
--
--                _wh_cancel_schedule_occurrences   new. The schedule's occurrences still in the outbox that no instance
--                                 holds: found from the schedule's runs still marked fired (0, or 3 for a manual
--                                 trigger) by the outbox primary key, locked in the outbox's canonical order
--                                 (stream_id, created_at, message_id) skipping any row another transaction holds,
--                                 removed (in debug mode marked processed, as a completion marks them), and their run
--                                 rows marked canceled (6). A dead letter such a row was recovered from goes back to
--                                 HoldForReview. Returns how many it canceled.
--                wh_transition_schedule   069's definition, with the delta: a cancel (target 3) runs the cascade in the
--                                 same transaction. A schedule that already fired its last occurrence (Completed, 2)
--                                 keeps that status, so that it fired is not forgotten; a cancel of it cancels what is
--                                 left of its occurrences and answers TRUE when there was one.
--
--              An occurrence an instance holds is not interrupted: a row whose lease has not expired (its receptor may be
--              running, or it waits in its holder's queue), and a row a claim, completion or failure flush has locked at
--              that moment. It finishes, and its run row says what it finished as. A canceled occurrence's event stays
--              in the event store, as a skipped one's does.
--
--              Lock order: the schedule's row, then outbox rows in the canonical order, then run rows. The cascade never
--              waits for an outbox row (SKIP LOCKED), and every other writer of a run row either holds that occurrence's
--              outbox row first or writes a row whose outbox row is leased, which the cascade passes over; so it cannot
--              close a cycle with a claim, a completion or a failure flush in progress.
--
--              Rolling deploys: the function is shared, so a cancel from an instance of an earlier release cascades too
--              once this is applied. Run status 6 is new; a reader of an earlier release shows it as a number it does
--              not name.
--
--              Cost: a management path, never the claim or completion path. One range read of the schedule's runs on
--              idx_wh_schedule_runs_by_schedule (its runs inside the retention window), a primary-key probe of the
--              outbox per run still marked fired, and one write per occurrence canceled. A pause or resume runs
--              nothing new.
--
-- Reversal: reversible (the down file restores 069's wh_transition_schedule and drops the cascade; a run already marked
--           canceled keeps the mark, which an earlier release does not name)
-- Dependencies: 066 (wh_schedules, wh_schedule_runs), 069 (wh_transition_schedule), 172 (the outbox lock order),
--               236 (_wh_settle_recovered_dead_letter), 241 (wh_outbox.recovered_from_dead_letter_id)
-- Objects: _wh_cancel_schedule_occurrences, wh_transition_schedule

SELECT __SCHEMA__.drop_all_overloads('_wh_cancel_schedule_occurrences');

-- <docs>fundamentals/temporal/temporal-engine#canceling-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceWaitingToBePickedUp_RemovesIt_AndRecordsItCanceledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceAPreFireHookDeferred_RemovesIt_AndRecordsItCanceledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceWaitingOnARetry_RemovesIt_AndRecordsItCanceledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceAnInstanceHolds_LeavesItToFinishAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_WhileAClaimHoldsTheOccurrence_DoesNotWait_AndLeavesItToItsClaimerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:AClaim_WhileACancelHoldsTheOccurrence_NeverDeadlocks_AndTakesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_InDebugMode_KeepsTheOutboxRowMarkedProcessedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceRecoveredFromADeadLetter_PutsTheDeadLetterBackForReviewAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_LeavesAnAtMostOnceOccurrenceThatFailed_AndAnotherSchedulesOccurrencesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_cancel_schedule_occurrences(p_schedule_id UUID)
RETURNS INTEGER
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  c_fired CONSTANT SMALLINT := 0;            -- ScheduleRunStatus.Fired
  c_triggered CONSTANT SMALLINT := 3;        -- ScheduleRunStatus.TriggeredEarly
  c_canceled CONSTANT SMALLINT := 6;         -- ScheduleRunStatus.Canceled
  v_now TIMESTAMPTZ := NOW();
  v_ids UUID[];
  v_dead_letters UUID[];
  v_dead_letter_id UUID;
BEGIN
  -- The occurrences still to be delivered that no instance holds, locked in the outbox's canonical order. A row another
  -- transaction holds (a claim leasing it, a completion or failure flush writing it) is passed over, never waited for:
  -- it is in flight. So is a row whose lease has not expired. An at-most-once occurrence that failed is parked for good
  -- (scheduled_for infinity): it was delivered once, so it is not one still to deliver.
  SELECT array_agg(l.message_id),
         array_agg(l.recovered_from_dead_letter_id) FILTER (WHERE l.recovered_from_dead_letter_id IS NOT NULL)
    INTO v_ids, v_dead_letters
  FROM (
    SELECT o.message_id, o.recovered_from_dead_letter_id
    FROM __SCHEMA__.wh_schedule_runs r
    JOIN __SCHEMA__.wh_outbox o ON o.message_id = r.occurrence_id
    WHERE r.schedule_id = p_schedule_id
      AND r.status IN (c_fired, c_triggered)
      AND o.processed_at IS NULL
      AND o.scheduled_for IS DISTINCT FROM 'infinity'::TIMESTAMPTZ
      AND (o.instance_id IS NULL OR o.lease_expiry IS NULL OR o.lease_expiry <= v_now)
    ORDER BY o.stream_id, o.created_at, o.message_id
    FOR UPDATE OF o SKIP LOCKED
  ) l;

  IF v_ids IS NULL THEN
    RETURN 0;
  END IF;

  IF COALESCE((SELECT st.setting_value::BOOLEAN FROM __SCHEMA__.wh_settings st WHERE st.setting_key = 'debug_mode'), FALSE) THEN
    -- Debug mode keeps finished rows, as a completion does: marked processed, never published.
    UPDATE __SCHEMA__.wh_outbox o
    SET processed_at = v_now,
        instance_id = NULL,
        lease_expiry = NULL
    WHERE o.message_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_outbox o WHERE o.message_id = ANY(v_ids);
  END IF;

  -- Each occurrence's run row says canceled. The row written when it fired is the one updated; no indexed column changes.
  UPDATE __SCHEMA__.wh_schedule_runs r
  SET status = c_canceled
  WHERE r.schedule_id = p_schedule_id
    AND r.occurrence_id = ANY(v_ids)
    AND r.status IN (c_fired, c_triggered);

  -- An occurrence an operator re-drove from a dead letter was not delivered: its dead letter goes back for review.
  IF v_dead_letters IS NOT NULL THEN
    FOREACH v_dead_letter_id IN ARRAY v_dead_letters LOOP
      PERFORM __SCHEMA__._wh_settle_recovered_dead_letter(v_dead_letter_id, FALSE, v_now);
    END LOOP;
  END IF;

  RETURN cardinality(v_ids);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_cancel_schedule_occurrences(UUID) IS
  '1832 (#3410): cancels a schedule''s occurrences still in the outbox that no instance holds (no lease, or an expired '
  'one, and not locked by another transaction): removes them (marks them processed in debug mode) and marks their run '
  'rows canceled (6). Returns how many. Called by wh_transition_schedule on a cancel.';

-- ---------------------------------------------------------------------------
-- wh_transition_schedule: 069's definition, with the 1832 delta: a cancel cascades to the undelivered occurrences.
-- ---------------------------------------------------------------------------
-- <docs>fundamentals/temporal/temporal-engine#canceling-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceWaitingToBePickedUp_RemovesIt_AndRecordsItCanceledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:CancelByKey_CancelsTheUndeliveredOccurrencesTooAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Pause_LeavesTheOccurrencesAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_OfAScheduleThatAlreadyFiredItsLastOccurrence_CancelsWhatIsLeft_AndKeepsItCompletedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_OfACompletedScheduleWithNothingLeft_OrUnderAStaleVersion_ChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleLifecycleByKeyTests.cs:CancelByKey_ThenCreateWithTheSameKey_IsActiveAgain_OnTheNewDefinitionAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_transition_schedule(
  p_schedule_id UUID,
  p_target_status SMALLINT,
  p_expected_version BIGINT DEFAULT NULL
) RETURNS TABLE(o_updated BOOLEAN, o_version BIGINT)
LANGUAGE plpgsql
AS $$
DECLARE
  c_completed CONSTANT SMALLINT := 2;
  c_canceled CONSTANT SMALLINT := 3;
  v_version BIGINT;
  v_stream UUID;
BEGIN
  -- Only Active(0) / Paused(1) are transitionable; Completed(2) / Canceled(3) are terminal.
  UPDATE __SCHEMA__.wh_schedules
  SET status = p_target_status,
      version = version + 1
  WHERE schedule_id = p_schedule_id
    AND status IN (0, 1)
    AND (p_expected_version IS NULL OR version = p_expected_version)
  RETURNING version, stream_id INTO v_version, v_stream;

  IF FOUND THEN
    -- 1832 (#3410): a cancel also cancels the occurrences already fired and not delivered yet, in this transaction.
    IF p_target_status = c_canceled THEN
      PERFORM __SCHEMA__._wh_cancel_schedule_occurrences(p_schedule_id);
    END IF;
    -- Arm-on-mutation: ring the owning instance's schedule doorbell so it re-arms its timer
    -- (a resume may add a near-term fire; a pause/cancel removes one from the minimum).
    IF v_stream IS NOT NULL THEN
      PERFORM __SCHEMA__.notify_instance_owners('schedule', ARRAY[v_stream]);
    END IF;
    RETURN QUERY SELECT TRUE, v_version;
    RETURN;
  END IF;

  -- 1832 (#3410): a schedule that fired its last occurrence is Completed and stays so (that it fired is not forgotten),
  -- but an occurrence of it may still wait in the outbox, deferred or between retries. A cancel stops those, under the
  -- schedule's row lock as above, and answers TRUE when there was one.
  IF p_target_status = c_canceled THEN
    SELECT s.version INTO v_version
    FROM __SCHEMA__.wh_schedules s
    WHERE s.schedule_id = p_schedule_id
      AND s.status = c_completed
      AND (p_expected_version IS NULL OR s.version = p_expected_version)
    FOR UPDATE OF s;
    IF FOUND AND __SCHEMA__._wh_cancel_schedule_occurrences(p_schedule_id) > 0 THEN
      RETURN QUERY SELECT TRUE, v_version;
      RETURN;
    END IF;
  END IF;

  RETURN QUERY SELECT FALSE, NULL::BIGINT;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_transition_schedule IS
  'Transitions a schedule to a target status (0=resume/Active, 1=Pause, 3=Cancel) from a non-terminal '
  'state, honoring an optional optimistic-concurrency version check. Returns (updated, new_version). 1832 (#3410): a '
  'cancel also cancels the schedule''s occurrences not delivered yet (_wh_cancel_schedule_occurrences), and a cancel of '
  'a Completed schedule cancels what is left of its occurrences, keeps it Completed and answers TRUE when there was one.';
