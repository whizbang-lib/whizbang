-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1611_AScheduleCanSkipAFireWhileItsLastOneIsPending.sql
-- Date: 2026-12-22
-- Description: A recurring schedule can skip a fire that comes due while its previous occurrence is still pending (#3282).
--
--              The claim stored an occurrence whether or not the schedule's last one had been handled, so a receptor slower
--              than its schedule left a queue of ticks behind it.
--
--              1. wh_schedules.last_occurrence_id   the occurrence the last cadence fire stored, written in the update a
--                 fire already makes. NULL until the first fire after this migration: nothing is waited for.
--              2. _wh_occurrence_pending   whether an occurrence is neither completed nor given up on. An occurrence's only
--                 delivery is its outbox row, so the row answers: gone (completed, dead-lettered or lost) or marked
--                 processed (completed, rows retained for debugging) is not pending, and nor is one parked for good
--                 (scheduled_for infinity: an at-most-once occurrence that failed). One leased, waiting, deferred by the
--                 pre-fire hook or waiting for its retry is.
--              3. wh_claim_due_schedules   626's definition copied whole. The delta: a recurring schedule with
--                 skip_while_pending (1610) whose last occurrence is pending stores nothing, logs one skipped run saying
--                 why, and moves to its first fire still to come, whatever its misfire policy. A skipped fire uses no
--                 occurrence of max_occurrences. A one-shot ignores the option: its one fire is all it has.
--
--              Cost: for a schedule without the option, none (the flag is read from the row the claim already holds). With
--              it, one primary-key probe of wh_outbox per due fire, and a skipped fire writes one run row in place of the
--              outbox row, the event and the run a fire writes.
--
-- Reversal: lossy (dropping last_occurrence_id discards it; an earlier release does not read it)
-- Dependencies: 626 (wh_claim_due_schedules), 1610 (skip_while_pending), 930 (process_outbox_failures parks at infinity)
-- Objects: wh_schedules.last_occurrence_id, _wh_occurrence_pending, wh_claim_due_schedules

ALTER TABLE __SCHEMA__.wh_schedules
  ADD COLUMN IF NOT EXISTS last_occurrence_id UUID;

COMMENT ON COLUMN __SCHEMA__.wh_schedules.last_occurrence_id IS
  '#3282: the occurrence the last fire on the schedule''s cadence stored (a manual trigger is extra and is not recorded). '
  'What skip_while_pending asks about.';

-- ---------------------------------------------------------------------------------------------
-- _wh_occurrence_pending: whether an occurrence is still to be handled.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('_wh_occurrence_pending');

-- <docs>fundamentals/temporal/temporal-engine#skipping-a-fire-while-the-last-one-is-pending</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:OnceTheLastOccurrenceIsCompleted_TheNextFireIsStoredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:OnceTheLastOccurrenceIsDeadLettered_TheNextFireIsStoredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:WhenTheLastOccurrenceIsLost_TheNextFireIsStoredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:WhenAnAtMostOnceOccurrenceFailed_TheNextFireIsStoredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:WhileAFailedOccurrenceWaitsForItsRetry_FiresAreSkippedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:WhetherTheLastOccurrenceIsPending_IsReadThroughTheOutboxPrimaryKeyAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_occurrence_pending(p_occurrence_id UUID) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  SELECT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_outbox o
    WHERE o.message_id = p_occurrence_id
      AND o.processed_at IS NULL
      AND o.scheduled_for IS DISTINCT FROM 'infinity'::TIMESTAMPTZ)
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_occurrence_pending(UUID) IS
  '#3282: whether a schedule occurrence is still to be handled: its outbox row exists, is not processed, and is not parked '
  'for good (an at-most-once occurrence that failed). A completed, dead-lettered or lost occurrence has no such row.';

-- ---------------------------------------------------------------------------------------------
-- wh_claim_due_schedules: copied from its last word (626), with the 1611 deltas marked.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_claim_due_schedules');

-- <docs>fundamentals/temporal/temporal-engine#which-instance-fires-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TemporalScheduleClaimSqlTests.cs:DueOwned_SpawnsOccurrence_AdvancesNextFire_LogsRunAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TemporalScheduleOwnerlessClaimSqlTests.cs:DueSchedule_OnAStreamNothingHasWritten_FiresOnce_AndPinsItsStreamToTheClaimerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TemporalScheduleOwnerlessClaimSqlTests.cs:DueSchedule_WhoseStreamOwnerIsNotLive_IsTakenOverByALiveInstanceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TemporalScheduleOwnerlessClaimSqlTests.cs:DueSchedule_WhoseStreamIsPinnedToAnotherLiveInstance_IsLeftToThatInstanceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TemporalScheduleOwnerlessClaimSqlTests.cs:OwnerlessSchedule_ClaimedConcurrently_FiresExactlyOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.Schedules.cs:InMapMode_AScheduleWithNoLedgerRow_FiresOnItsPartitionsOwnerOnlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TemporalScheduleClaimSqlTests.cs:NotOwned_NotClaimedAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:Schedules_FireOnThePartitionsOwner_NotTheStoredOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ClaimPathsDecideThroughTheOwnershipTableGuardTests.cs:EveryClaimFunction_DecidesThroughWhIOwn_AndRanksOnlyInTheLegacyBranchAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#occurrence-ids</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceIdSqlTests.cs:AScheduledFire_MintsAUuidV7_StampedWithItsScheduledFireTimeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceIdSqlTests.cs:TheClaim_MintsTheCadenceIdThroughTheOneOccurrenceIdFunctionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceIdSqlTests.cs:ACoalescedMisfire_MintsAUuidV7_StampedWithTheMissedFireTimeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceIdSqlTests.cs:ACatchUpReplay_MintsAUuidV7PerMissedOccurrence_EachStampedWithItsOwnFireTimeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceIdSqlTests.cs:ACatchUpReplayPastItsLookback_MintsAUuidV7Async</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceIdSqlTests.cs:ASkippedMisfire_LogsItsRunUnderAUuidV7Async</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceIdSqlTests.cs:ARunLoggedUnderTheOldId_KeepsItsId_WhenTheNextOccurrenceFiresAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceIdSqlTests.cs:AScheduledFire_IsPublishedThroughTheOutboxUnderItsOccurrenceIdAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#skipping-a-fire-while-the-last-one-is-pending</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:ADueFire_WhileTheLastOccurrenceIsPending_IsSkipped_Recorded_AndNotMadeUpForAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:FiresMissedWhilePending_AreSkippedInOneStep_UnderEveryMisfirePolicyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:ASkipThatReachesTheEndBound_CompletesTheScheduleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:AOneShot_ArmedAgainWhileItsLastOccurrenceIsPending_StillFiresAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:ATriggeredOccurrence_IsExtra_AndTheNextFireDoesNotWaitForItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_claim_due_schedules(
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_partition_count INTEGER,
  p_limit INTEGER DEFAULT 100,
  p_now TIMESTAMPTZ DEFAULT NULL
) RETURNS TABLE(
  o_schedule_id UUID,
  o_occurrence_id UUID,
  o_fired_at TIMESTAMPTZ,
  o_next_fire_at TIMESTAMPTZ,
  o_completed BOOLEAN
)
SET timezone = 'UTC'   -- function-local: due comparison + spawn run in UTC regardless of caller session
AS $$
DECLARE
  v_sched RECORD;
  v_occurrence_id UUID;
  v_next TIMESTAMPTZ;
  v_completed BOOLEAN;
  v_cursor TIMESTAMPTZ;
  v_horizon TIMESTAMPTZ;
  v_skipped BOOLEAN;
  -- 1611 (#3282): the previous occurrence is still pending and the schedule skips a fire while it is.
  v_pending BOOLEAN;
  -- DB clock is authority for the due decision (avoids multi-instance skew). p_now is a test seam.
  v_now TIMESTAMPTZ := COALESCE(p_now, NOW());
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  -- 601 (#2575): the legacy mode's live instances, read once per claim (the alive-lock read is not per row). Map mode
  -- does not read them.
  v_live UUID[] := CASE WHEN v_map THEN NULL
                        ELSE ARRAY(SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l) END;
BEGIN
  FOR v_sched IN
    SELECT sc.*
    FROM __SCHEMA__.wh_schedules sc
    -- 566 (#2555): in map mode a schedule fires on the owner of its stream's partition (wh_i_own), the schedule's own
    -- number (compute_partition for a row without one). The stored owner is the legacy mode's test, and a stream with no
    -- ledger row fires nowhere in it, as before.
    -- 601 (#2575): in the legacy mode a stream no live instance holds (no ledger row, an unassigned row, or an owner the
    -- liveness rule calls dead) is any live claimer's (wh_schedule_owner_admits); the row lock below keeps the fire
    -- exactly-once, and the fire pins the stream. A stream another live instance holds stays that instance's.
    LEFT JOIN __SCHEMA__.wh_active_streams s ON s.stream_id = sc.stream_id
    WHERE CASE WHEN v_map
               THEN __SCHEMA__.wh_i_own(COALESCE(sc.partition_number, __SCHEMA__.compute_partition(sc.stream_id, p_partition_count)), p_instance_id) IS NOT NULL
               ELSE __SCHEMA__.wh_schedule_owner_admits(s.assigned_instance_id, p_instance_id, v_live) END
      AND sc.status = 0
      AND sc.next_fire_at <= v_now
    ORDER BY sc.next_fire_at
    LIMIT p_limit
    FOR UPDATE OF sc SKIP LOCKED
  LOOP
    -- Deterministic occurrence id (schedule + occurrence#) so a redelivered fire dedups at the outbox.
    v_occurrence_id := __SCHEMA__.wh_schedule_occurrence_id(v_sched.schedule_id, v_sched.occurrence_count, v_sched.next_fire_at);
    v_cursor := v_sched.next_fire_at;
    v_skipped := FALSE;
    -- 1611 (#3282): asked only for a recurring schedule that opted in; one primary-key probe of the outbox.
    v_pending := v_sched.skip_while_pending AND v_sched.recurrence_kind <> 0
      AND __SCHEMA__._wh_occurrence_pending(v_sched.last_occurrence_id);

    -- CatchUp burst bound: never replay occurrences older than the lookback horizon. Jump the cursor
    -- forward to the horizon first so a long outage can't unleash an unbounded replay storm.
    IF v_sched.misfire_policy = 1 AND v_sched.catch_up_lookback_ms IS NOT NULL THEN
      v_horizon := v_now - make_interval(secs => v_sched.catch_up_lookback_ms / 1000.0);
      IF v_cursor < v_horizon THEN
        v_cursor := COALESCE(__SCHEMA__._wh_advance_past(
          v_sched.recurrence_kind, v_sched.cron, v_sched.interval_ms, v_sched.timezone,
          v_cursor, v_horizon), v_cursor);
      END IF;
    END IF;

    -- One-step next fire from the cursor.
    v_next := __SCHEMA__.wh_schedule_next_fire(
      v_sched.recurrence_kind, v_sched.cron, v_sched.interval_ms, v_sched.timezone, v_cursor);

    -- MISFIRE: the very next fire is ALSO already due => more than one fire was missed (paused a long
    -- time / owner was down). Without this, an interval schedule would advance one step per claim and
    -- grind through every missed occurrence.
    IF v_next IS NOT NULL AND v_next <= v_now THEN
      IF v_pending THEN
        -- 1611 (#3282): every fire missed while the occurrence waits is skipped in this one step, whatever the policy.
        v_next := __SCHEMA__._wh_advance_past(
          v_sched.recurrence_kind, v_sched.cron, v_sched.interval_ms, v_sched.timezone, v_cursor, v_now);
      ELSIF v_sched.misfire_policy = 0 THEN
        -- Coalesce (default): fire ONCE now, then fast-forward past the whole missed window.
        v_next := __SCHEMA__._wh_advance_past(
          v_sched.recurrence_kind, v_sched.cron, v_sched.interval_ms, v_sched.timezone, v_cursor, v_now);
      ELSIF v_sched.misfire_policy = 2 THEN
        -- Skip: do NOT fire for the missed window at all; just fast-forward back onto cadence.
        v_skipped := TRUE;
        v_next := __SCHEMA__._wh_advance_past(
          v_sched.recurrence_kind, v_sched.cron, v_sched.interval_ms, v_sched.timezone, v_cursor, v_now);
      END IF;
      -- CatchUp (1): keep the one-step next => replay each missed occurrence, one per claim
      -- (bounded by catch_up_lookback_ms above).
    END IF;

    v_skipped := v_skipped OR v_pending;

    -- Bounds. A skipped fire doesn't consume a max_occurrences slot.
    IF v_next IS NOT NULL AND v_sched.until_at IS NOT NULL AND v_next > v_sched.until_at THEN
      v_next := NULL;
    END IF;
    IF NOT v_skipped AND v_next IS NOT NULL AND v_sched.max_occurrences IS NOT NULL
       AND (v_sched.occurrence_count + 1) >= v_sched.max_occurrences THEN
      v_next := NULL;
    END IF;
    v_completed := (v_next IS NULL);

    IF v_skipped THEN
      -- No occurrence spawned: record the skip so it stays auditable (2 = Skipped; 1611 says why when the previous
      -- occurrence is what it waits for). One row where a fire writes an outbox row, its event and a run.
      INSERT INTO __SCHEMA__.wh_schedule_runs
        (schedule_id, occurrence_id, fired_at, status, error_message, instance_id)
      VALUES (v_sched.schedule_id, v_occurrence_id, v_now, 2,
              CASE WHEN v_pending
                   THEN format('skipped: the previous occurrence %s is still pending', v_sched.last_occurrence_id) END,
              p_instance_id);
    ELSE
      -- Spawn the occurrence transactionally through the shared emit (run status 0 = fired).
      PERFORM __SCHEMA__._wh_spawn_occurrence(
        v_sched.schedule_id, v_occurrence_id, v_sched.occurrence_count,
        v_sched.event_type, v_sched.event_data, v_sched.scope, v_sched.stream_id,
        v_sched.delivery_guarantee, p_instance_id, p_lease_expiry, v_now, p_partition_count,
        0::SMALLINT, v_sched.authority_principal_id, v_sched.authority_claims);
    END IF;

    -- Advance the schedule. Completed schedules keep their (past) next_fire_at; status 2 excludes
    -- them from the due-detect/notify queries so they never re-fire, satisfying the NOT NULL column.
    UPDATE __SCHEMA__.wh_schedules
    SET last_fire_at = CASE WHEN v_skipped THEN last_fire_at ELSE v_now END,
        next_fire_at = COALESCE(v_next, next_fire_at),
        occurrence_count = occurrence_count + CASE WHEN v_skipped THEN 0 ELSE 1 END,
        -- 1611 (#3282): recorded in the update a fire already makes.
        last_occurrence_id = CASE WHEN v_skipped THEN last_occurrence_id ELSE v_occurrence_id END,
        status = CASE WHEN v_completed THEN 2 ELSE status END,
        version = version + 1
    WHERE schedule_id = v_sched.schedule_id;

    o_schedule_id := v_sched.schedule_id;
    o_occurrence_id := v_occurrence_id;
    o_fired_at := v_now;
    o_next_fire_at := v_next;
    o_completed := v_completed;
    RETURN NEXT;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_claim_due_schedules(UUID, TIMESTAMPTZ, INTEGER, INTEGER, TIMESTAMPTZ) IS
  'Temporal engine authoritative fire: leases due Active schedules this instance may fire (SKIP LOCKED), spawns each '
  'occurrence into the outbox, advances next_fire_at (wh_schedule_next_fire + until/max bounds; completion => status 2), '
  'and logs a wh_schedule_runs row, all atomically (exactly-once creation). 566: in map mode the owner of the schedule''s '
  'partition (wh_i_own). 601 (#2575): otherwise the stream''s stored owner, or any instance when no live instance holds '
  'the stream (wh_schedule_owner_admits). 626 (#2599): the occurrence id is wh_schedule_occurrence_id, a deterministic '
  'UUIDv7 of the scheduled fire time. 1611 (#3282): a recurring schedule with skip_while_pending skips (run status 2) every '
  'fire due while its previous occurrence (last_occurrence_id, recorded here) is pending (_wh_occurrence_pending).';
