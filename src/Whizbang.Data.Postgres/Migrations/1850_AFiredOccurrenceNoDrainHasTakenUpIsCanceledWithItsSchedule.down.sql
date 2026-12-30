-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1850_AFiredOccurrenceNoDrainHasTakenUpIsCanceledWithItsSchedule.sql: restores 1833's
-- _wh_cancel_schedule_occurrences, which takes any lease that has not run out for a delivery, and drops
-- wh_take_up_occurrence. An outbox row already given the DeliveryStarted bit (8) keeps it, which nothing then reads.

SELECT __SCHEMA__.drop_all_overloads('wh_take_up_occurrence');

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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:FailuresOnly_KeepsNoRowOfAnOccurrenceTheCancelCascadedToAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:ACancel_ReachesAnOccurrenceWaitingOnItsRetry_WhoseOneRowSaysFailedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:TheReverseScriptOf1850_LeavesAJustFiredOccurrenceToItsLease_AndAppliedAgainItIsCanceledAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_cancel_schedule_occurrences(p_schedule_id UUID)
RETURNS INTEGER
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  c_fired CONSTANT SMALLINT := 0;            -- ScheduleRunStatus.Fired
  c_triggered CONSTANT SMALLINT := 3;        -- ScheduleRunStatus.TriggeredEarly
  c_canceled CONSTANT SMALLINT := 6;         -- ScheduleRunStatus.Canceled
  -- 1833 (#3406): a failure is recorded on the occurrence's one row, so an occurrence waiting on its retry reads Failed.
  c_failed CONSTANT SMALLINT := 1;           -- ScheduleRunStatus.Failed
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
      AND r.status IN (c_fired, c_triggered, c_failed)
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
  -- 1833 (#3406): or is removed, when the service keeps no history of a canceled occurrence.
  IF __SCHEMA__._wh_schedule_run_kept(c_canceled) THEN
    UPDATE __SCHEMA__.wh_schedule_runs r
    SET status = c_canceled
    WHERE r.schedule_id = p_schedule_id
      AND r.occurrence_id = ANY(v_ids)
      AND r.status IN (c_fired, c_triggered, c_failed);
  ELSE
    DELETE FROM __SCHEMA__.wh_schedule_runs r
    WHERE r.schedule_id = p_schedule_id
      AND r.occurrence_id = ANY(v_ids);
  END IF;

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
  'rows canceled (6). Returns how many. Called by wh_transition_schedule on a cancel. '
  '1833 (#3406): a canceled run the service keeps no history for is removed.';
