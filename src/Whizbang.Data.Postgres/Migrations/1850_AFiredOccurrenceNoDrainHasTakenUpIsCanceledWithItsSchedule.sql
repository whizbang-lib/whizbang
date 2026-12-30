-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1850_AFiredOccurrenceNoDrainHasTakenUpIsCanceledWithItsSchedule.sql
-- Date: 2026-12-29
-- Description: Canceling a schedule cancels an occurrence that was just fired and that no drain has taken up (#3410).
--
--              A fire stores its occurrence leased to the instance that fired it (_wh_spawn_occurrence, for the lease
--              duration, 300 seconds by default), and the cascade (1832) took any lease that had not run out for a
--              delivery. So for up to the lease duration after a fire a cancel left the occurrence to run, though
--              nothing had begun to deliver it. Nothing on the row told the two apart: the drain's fetch reads and
--              writes nothing, and a claim does not write a row its own instance already holds.
--
--                wh_take_up_occurrence   new. What the outbox drain calls before it first delivers an occurrence it
--                                 holds under the lease the occurrence was stored with (attempts 0): one update of the
--                                 row by primary key, which sets the DeliveryStarted bit (8) of wh_outbox.status when
--                                 the row is pending and the caller's lease on it has not run out, and answers whether
--                                 it did. FALSE tells the drain the row is not its to deliver (canceled, taken by
--                                 another instance, or its lease ran out): it delivers nothing, and reports no failure
--                                 and no outcome.
--                _wh_cancel_schedule_occurrences   1833's definition, with the delta: a row whose lease has not run
--                                 out is in flight only when a drain took it up, that is when a claim leased it
--                                 (attempts above 0: a claim counts the attempt it leases a row for, the lease a row is
--                                 stored under does not) or the bit is set. A row held only by the lease it was stored
--                                 under is canceled as one nobody holds is, which releases that lease.
--                _wh_spawn_occurrence, wh_claim_due_schedules, wh_trigger_schedule_now   not redefined.
--
--              The race. The take-up and the cascade meet on the occurrence's outbox row, and whichever takes the row
--              first decides. Take-up first: the cascade passes over a row another transaction holds (SKIP LOCKED) and,
--              once the take-up has committed, reads the bit on the row as it then stands, so the occurrence is in
--              flight and is never recorded as canceled. Cascade first: the take-up waits for the cascade's
--              transaction, then finds the row removed (in debug mode processed) and answers FALSE, so nothing is
--              delivered and the run row says canceled; when the cascade rolls back, the take-up proceeds. An
--              occurrence is never both recorded as canceled and delivered.
--
--              Lock order: unchanged for the cascade (the schedule's row, then outbox rows in the canonical order with
--              SKIP LOCKED, then run rows); it still waits for no outbox row. The take-up locks one outbox row in one
--              statement of its own transaction and holds nothing else, so it can wait on a cancel and close no cycle.
--
--              Rolling deploys: an instance of an earlier release delivers an occurrence it fired without taking it up.
--              While such an instance runs, a cancel that lands between its fetch of a just-fired occurrence and its
--              completion removes the row under it: the delivery finishes, its completion finds no row, and the run
--              row says canceled. The window closes when the last such instance stops. An occurrence a claim leased is
--              unaffected on every release.
--
--              Cost: nothing on the claim, the fetch or the completion, and nothing for a row that is not a schedule
--              occurrence. For an occurrence's first delivery: one round trip and one update of its outbox row by
--              primary key (no indexed column changes). A retry, which a claim leased, calls nothing. The cascade
--              reads two more columns of rows it already read.
--
-- Reversal: reversible (the down file restores 1833's _wh_cancel_schedule_occurrences and drops wh_take_up_occurrence; a
--           row already given the bit keeps it, which an earlier release does not read)
-- Dependencies: 1832 and 1833 (_wh_cancel_schedule_occurrences), 1307 (_wh_spawn_occurrence, which stores the
--               occurrence under its lease), 001 (wh_outbox.status, attempts)
-- Objects: wh_take_up_occurrence, _wh_cancel_schedule_occurrences

SELECT __SCHEMA__.drop_all_overloads('wh_take_up_occurrence');

-- <docs>fundamentals/temporal/temporal-engine#canceling-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:TakeUp_OfAnOccurrenceTheInstanceHolds_MarksIt_AndAnswersTrue_HoweverOftenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:TakeUp_OfAnOccurrenceThatIsNotTheInstancesToDeliver_AnswersFalse_AndMarksNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceJustFired_ThatNoDrainHasTakenUp_RemovesIt_AndRecordsItCanceledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AJustFiredOccurrence_InDebugMode_KeepsTheRowMarkedProcessed_AndReleasesItsLeaseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_WhileADrainTakesUpTheOccurrence_DoesNotWait_AndLeavesItToFinishAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:ATakeUp_WhileACancelHoldsTheOccurrence_WaitsForIt_AndIsRefused_SoNothingIsDeliveredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:ATakeUp_WhileACancelThatIsRolledBackHoldsTheOccurrence_TakesItUpAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_take_up_occurrence(p_occurrence_id UUID, p_instance_id UUID)
RETURNS BOOLEAN
LANGUAGE sql
SET timezone = 'UTC'
AS $$
  -- One statement, one row, by primary key. It waits for a transaction that holds the row (a cancel removing it) and
  -- then judges the row as that transaction left it: gone or finished, nothing is updated and the answer is FALSE.
  WITH taken AS (
    UPDATE __SCHEMA__.wh_outbox o
    SET status = o.status | 8                -- MessageProcessingStatus.DeliveryStarted
    WHERE o.message_id = p_occurrence_id
      AND o.instance_id = p_instance_id
      AND o.lease_expiry > NOW()
      AND o.processed_at IS NULL
    RETURNING 1
  )
  SELECT EXISTS (SELECT 1 FROM taken);
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_take_up_occurrence(UUID, UUID) IS
  '1850 (#3410): the outbox drain takes up a schedule occurrence it holds before it first delivers it: sets the '
  'DeliveryStarted bit (8) of the pending outbox row while the instance''s lease on it has not run out, and answers '
  'whether it did. FALSE: the row is not the instance''s to deliver (canceled with its schedule, held by another, or its '
  'lease ran out), and the drain delivers nothing. A cancel leaves a row taken up under a live lease to finish.';

-- ---------------------------------------------------------------------------------------------
-- _wh_cancel_schedule_occurrences: copied from its last word (1833), with the 1850 delta: a lease alone is no delivery.
-- ---------------------------------------------------------------------------------------------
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceJustFired_ThatNoDrainHasTakenUp_RemovesIt_AndRecordsItCanceledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_OfACompletedOneShot_WhoseOccurrenceNoDrainHasTakenUp_CancelsIt_AndKeepsItCompletedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AJustFiredOccurrence_InDebugMode_KeepsTheRowMarkedProcessed_AndReleasesItsLeaseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceAClaimLeased_LeavesItToFinishAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceTakenUp_ThatFailedAndWaitsOnItsRetry_RemovesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_WhileADrainTakesUpTheOccurrence_DoesNotWait_AndLeavesItToFinishAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:ATakeUp_WhileACancelHoldsTheOccurrence_WaitsForIt_AndIsRefused_SoNothingIsDeliveredAsync</tests>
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
  -- 1850 (#3410): the bit wh_take_up_occurrence sets when a drain takes up an occurrence its instance was leased at the fire.
  c_delivery_started CONSTANT INTEGER := 8;  -- MessageProcessingStatus.DeliveryStarted
  v_now TIMESTAMPTZ := NOW();
  v_ids UUID[];
  v_dead_letters UUID[];
  v_dead_letter_id UUID;
BEGIN
  -- The occurrences still to be delivered that no drain has taken up, locked in the outbox's canonical order. A row
  -- another transaction holds (a claim leasing it, a drain taking it up, a completion or failure flush writing it) is
  -- passed over, never waited for: it is in flight. So is a row whose lease has not expired, when a drain took it up.
  -- 1850 (#3410): the lease a row is stored under when its schedule fires is not a take-up. Such a row has no counted
  -- claim (a claim counts the attempt it leases a row for) and no DeliveryStarted bit (the drain sets it before the
  -- first delivery, wh_take_up_occurrence), and it is canceled as a row nobody holds is. The test is evaluated again on
  -- the row as it stands when it is locked, so a take-up that commits first is seen. An at-most-once occurrence that
  -- failed is parked for good (scheduled_for infinity): it was delivered once, so it is not one still to deliver.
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
      AND (o.instance_id IS NULL OR o.lease_expiry IS NULL OR o.lease_expiry <= v_now
           OR (o.attempts = 0 AND (o.status & c_delivery_started) = 0))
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
  '1833 (#3406): a canceled run the service keeps no history for is removed. 1850 (#3410): an occurrence held only by '
  'the lease it was stored under when its schedule fired (no counted claim, not taken up by wh_take_up_occurrence) is '
  'canceled too, which releases that lease.';
