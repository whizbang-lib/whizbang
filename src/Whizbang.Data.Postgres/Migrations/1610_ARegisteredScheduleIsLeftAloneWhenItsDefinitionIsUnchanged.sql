-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1610_ARegisteredScheduleIsLeftAloneWhenItsDefinitionIsUnchanged.sql
-- Date: 2026-12-22
-- Description: Registering a schedule under a key it already has no longer undoes a pause or pushes its next fire back
--              (#3282).
--
--              Every instance registers its schedules at every start. wh_create_schedule, given an existing key, always set
--              the status back to Active and next_fire_at to now plus the interval, so a restart undid a pause, and
--              instances restarting less than one interval apart kept a schedule from ever firing.
--
--              1. wh_schedules.start_at   the start the definition names, which was used to compute the first fire and not
--                 kept. It is part of when a schedule fires, so a registration is compared with it. NULL on a row an
--                 earlier release wrote: the first registration that names a start is a change, and records it.
--                 skip_while_pending   the option 1611's claim reads, off by default.
--                 run_retention_ms     how long the schedule's runs are kept, read by 1612's sweep; NULL for the service's.
--                 event_flags, ephemeral_ttl_seconds   whether the schedule's occurrences are ephemeral, which 1613 stores
--                                      them by; 0 (permanent) on every row stored before.
--                 event_type_pinned_id  the event type's pinned id, with an index: schedules are found by it, among every
--                                      one-shot ever set.
--              2. wh_create_schedule      069's definition, rewritten where the key exists. When a schedule fires is its
--                 cadence (kind, interval, cron, time zone, start). A recurring schedule whose cadence is unchanged keeps
--                 its next fire; anything else the registration changes (payload, scope, principal, bounds) is taken in
--                 place; a registration that changes nothing writes nothing and rings no one. A paused schedule stays
--                 paused whatever changed. A recurring schedule that reached its bounds stays completed until its cadence
--                 or its bounds change. A canceled one is registered afresh, and a one-shot is re-armed at the time given,
--                 as before: saga deadlines, scheduled erasures and the framework's own checks rely on both.
--                 The partition a schedule is stored under, whose owner fires it, is the one the definition names or, when it
--                 names none, the stream's (compute_partition under the caller's partition count, p_partition_count). It
--                 was 0 for every schedule that named none, so with ownership by map one instance fired them all. The
--                 number is stored, not left NULL for the claim to compute: an instance of the earlier release reads the
--                 column to arm its timer. A row stored before keeps its number, which always has an owner, until it is
--                 next registered.
--                 The ephemeral mark goes with the stream it was given with, because a stream holds one kind of event
--                 (WHIZ133). When the stream would refuse an ephemeral occurrence (_wh_mixed_stream_refusals, the rule every
--                 append is judged by), the schedule is stored permanent and o_kept_permanent says so: its ticks go on as
--                 they were, where ephemeral ones would all be dead-lettered.
--              3. wh_update_schedule      070's definition copied whole; the delta records the start it was given, and sets
--                 the new options it names.
--
--              Rolling deploys: an earlier release's call still resolves (the new parameter has a default), so its instances
--              follow the same rule from the moment the migration runs. Its call names no partition count, which is how it is
--              told apart: the 0 it sends for a partition nobody named does not move a schedule back to partition 0.
--
--              Cost: a registration reads its row by the unique key before it writes, and writes only a changed row. No
--              hot path is touched.
--
-- Reversal: lossy (dropping the columns discards the starts recorded and the options set, which an earlier release does
--           not read)
-- Dependencies: 069 (wh_create_schedule), 070 (wh_update_schedule), 066 (wh_schedules), 067 (wh_cron_next),
--               001 (compute_partition), 573 (_wh_mixed_stream_refusals)
-- Objects: wh_schedules.start_at, wh_schedules.skip_while_pending, wh_schedules.run_retention_ms,
--          wh_schedules.event_flags, wh_schedules.ephemeral_ttl_seconds,
--          wh_schedules.event_type_pinned_id, idx_wh_schedules_event_type_pinned_id, wh_create_schedule, wh_update_schedule

ALTER TABLE __SCHEMA__.wh_schedules
  ADD COLUMN IF NOT EXISTS start_at TIMESTAMPTZ,
  ADD COLUMN IF NOT EXISTS skip_while_pending BOOLEAN NOT NULL DEFAULT FALSE,
  ADD COLUMN IF NOT EXISTS run_retention_ms BIGINT,
  ADD COLUMN IF NOT EXISTS event_flags INTEGER NOT NULL DEFAULT 0,
  ADD COLUMN IF NOT EXISTS ephemeral_ttl_seconds INTEGER,
  ADD COLUMN IF NOT EXISTS event_type_pinned_id UUID;

CREATE INDEX IF NOT EXISTS idx_wh_schedules_event_type_pinned_id
  ON __SCHEMA__.wh_schedules (event_type_pinned_id)
  WHERE event_type_pinned_id IS NOT NULL;

COMMENT ON COLUMN __SCHEMA__.wh_schedules.start_at IS
  '#3282: the start the definition names (the anchor its first fire was computed from), so a registration can be compared '
  'with the one before it. NULL when the definition names none, or the row is an earlier release''s.';

COMMENT ON COLUMN __SCHEMA__.wh_schedules.skip_while_pending IS
  '#3282: whether a recurring schedule skips a fire that comes due while its previous occurrence (last_occurrence_id) is '
  'still pending. Read by wh_claim_due_schedules (1611).';

COMMENT ON COLUMN __SCHEMA__.wh_schedules.run_retention_ms IS
  '#3282: how long the schedule''s runs are kept in wh_schedule_runs; NULL keeps them for the service''s window '
  '(schedule_run_retention_days). Read by reap_unbounded_ledgers (1612).';

COMMENT ON COLUMN __SCHEMA__.wh_schedules.event_flags IS
  '#3282: the EventFlags every occurrence of the schedule is stored with, decided when it is registered: 8 (Ephemeral) or '
  '0, which is what an earlier release''s row holds. The at-most-once flag is added at the fire. Read by '
  '_wh_spawn_occurrence (1613).';
COMMENT ON COLUMN __SCHEMA__.wh_schedules.ephemeral_ttl_seconds IS
  '#3282: the time to live of the schedule''s ephemeral occurrences, for an AfterTtl event type; NULL otherwise.';

COMMENT ON COLUMN __SCHEMA__.wh_schedules.event_type_pinned_id IS
  '#3282: the pinned id of the event type, which a rename leaves as it is where event_type is a name. NULL when the type '
  'has none, or the row is an earlier release''s. Schedules are found by it, and 1614 fires by it.';

-- ---------------------------------------------------------------------------------------------
-- wh_create_schedule: 069's, rewritten where the key exists.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_create_schedule');

-- <docs>fundamentals/temporal/temporal-engine#registering-a-schedule-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:AnUnchangedRecurringSchedule_KeepsItsNextFire_AndIsNotWrittenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:AnUnchangedCronSchedule_WithAFixedStart_KeepsItsNextFireAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:InstancesRegisteringInTurn_EachUnderItsOwnPrincipal_NeverMoveTheNextFireAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:AChangedPayload_TakesEffect_WithoutMovingTheNextFireAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:AChangedInterval_IsRecomputedFromNowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:APausedSchedule_StaysPaused_AndAChangedDefinitionIsStillTakenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:APausedOneShot_StaysPaused_AndTakesItsNewTimeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:ACanceledRecurringSchedule_RegisteredAgainUnchanged_IsActive_AndStartsAfreshAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:ACompletedRecurringSchedule_StaysCompletedUnchanged_AndIsReopenedByAChangedBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:ASagaDeadline_SetAgainAfterItFiredOrWasCanceled_IsArmedAtTheNewTimeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:ManyInstances_RegisteringANewKeyAtOnce_CreateItOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:DuringARollingDeploy_TheEarlierReleasesRegistrations_FollowTheSameRulesAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#a-schedules-partition</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SchedulePartitionTests.cs:WithNoneNamed_ItIsTheStreamsPartition_UnderTheConfiguredCountAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SchedulePartitionTests.cs:APartitionTheDefinitionNames_IsUsedAsItIs_ZeroIncludedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SchedulePartitionTests.cs:AScheduleStoredByTheEarlierRelease_StillFires_AndMovesWhenItIsNextRegistered_WithoutMovingItsFireAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SchedulePartitionTests.cs:DuringARollingDeploy_TheEarlierReleasesRegistration_DoesNotMoveItBack_ButOneItNamesIsTakenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.Schedules.cs:InMapMode_SchedulesThatNameNoPartition_AreFiredByTheirStreamsOwners_NotAllByOneInstanceAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#skipping-a-fire-while-the-last-one-is-pending</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:DuringARollingDeploy_TheEarlierReleasesRegistration_LeavesTheOptionOnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:ANewRegistration_TurnsTheOptionOff_WithoutMovingTheNextFireAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#how-long-runs-are-kept</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunRetentionTests.cs:ANewRegistration_ChangesTheRetention_WithoutMovingTheNextFire_AndTheEarlierReleasesLeavesItAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#ephemeral-occurrences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralScheduleTests.cs:AScheduleTheEarlierReleaseStored_FiresPermanentEvents_UntilItIsRegisteredOnAnotherStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralScheduleTests.cs:AScheduleOnAStreamThatHoldsPermanentTicks_KeepsFiringPermanentOnes_AndSaysSoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralScheduleTests.cs:DuringARollingDeploy_TheEarlierReleasesRegistration_LeavesTheMark_AndTakesItOffWhenItMovesTheStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralScheduleTests.cs:TheSchedulesRow_IsLockedBeforeItsStream_AsTheClaimLocksThemAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#finding-schedules-by-event-type</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleEventTypeIdentityTests.cs:TheSchedulesOfAnEventType_AreFoundByItsPinnedId_WithTheirIdKeyAndStatusAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleEventTypeIdentityTests.cs:AScheduleTheEarlierReleaseStored_IsFoundOnceItIsRegisteredAgain_AndKeepsItsIdThroughARollingDeployAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_create_schedule(
  p_schedule_id UUID,
  p_schedule_key TEXT,
  p_stream_id UUID,
  p_partition_number INTEGER,
  p_recurrence_kind SMALLINT,
  p_interval_ms BIGINT,
  p_cron TEXT,
  p_timezone TEXT,
  p_start_at TIMESTAMPTZ,
  p_until_at TIMESTAMPTZ,
  p_max_occurrences BIGINT,
  p_misfire_policy SMALLINT,
  p_delivery_guarantee SMALLINT,
  p_event_type TEXT,
  p_event_data JSONB,
  p_scope JSONB,
  p_catch_up_lookback_ms BIGINT DEFAULT NULL,
  p_authority_principal_id UUID DEFAULT NULL,
  p_authority_claims JSONB DEFAULT NULL,
  p_partition_count INTEGER DEFAULT NULL,
  p_skip_while_pending BOOLEAN DEFAULT NULL,
  p_run_retention_ms BIGINT DEFAULT NULL,
  p_event_flags INTEGER DEFAULT NULL,
  p_ephemeral_ttl_seconds INTEGER DEFAULT NULL,
  p_event_type_pinned_id UUID DEFAULT NULL
) RETURNS TABLE(o_schedule_id UUID, o_next_fire_at TIMESTAMPTZ, o_was_created BOOLEAN, o_kept_permanent BOOLEAN)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  c_active CONSTANT SMALLINT := 0;
  c_paused CONSTANT SMALLINT := 1;
  c_completed CONSTANT SMALLINT := 2;
  c_flag_ephemeral CONSTANT INTEGER := 8;     -- EventFlags.Ephemeral (1 << 3)
  v_next TIMESTAMPTZ;
  v_stored __SCHEMA__.wh_schedules%ROWTYPE;
  v_same_cadence BOOLEAN;
  v_same_bounds BOOLEAN;
  v_written BOOLEAN;     -- whether the row was written, which is what the doorbell is for
  v_status SMALLINT;
  -- 1610 (#3282): every caller from this migration's release on names its partition count; the release before it does not.
  v_earlier_release CONSTANT BOOLEAN := p_partition_count IS NULL;
  -- The partition the definition names, else the one the stream's own work is claimed by; 0 for a schedule with no stream.
  v_partition INTEGER := COALESCE(p_partition_number, __SCHEMA__.compute_partition(p_stream_id, p_partition_count), 0);
  v_skip BOOLEAN := COALESCE(p_skip_while_pending, FALSE);
  v_retention BIGINT := p_run_retention_ms;
  v_flags INTEGER := COALESCE(p_event_flags, 0);
  v_ttl INTEGER := p_ephemeral_ttl_seconds;
  v_pinned_id UUID := p_event_type_pinned_id;
  v_misfire SMALLINT := COALESCE(p_misfire_policy, 0::SMALLINT);
  v_delivery SMALLINT := COALESCE(p_delivery_guarantee, 0::SMALLINT);
BEGIN
  -- Run-as authority is EXPLICIT and REQUIRED: an async fire has no interactive user, so the caller must
  -- state whose authority the occurrence executes under. There is deliberately no implicit
  -- creator-authority fallback: that decision must be made on purpose.
  IF p_authority_principal_id IS NULL THEN
    RAISE EXCEPTION 'Schedule requires an authority principal (the identity its occurrences run as).';
  END IF;

  -- First fire of the definition as given: one-shot fires at start (or now); interval fires one interval out (or at
  -- start); cron fires at the next matching time after start/now.
  v_next := CASE p_recurrence_kind
    WHEN 0 THEN COALESCE(p_start_at, NOW())
    WHEN 1 THEN COALESCE(p_start_at, NOW() + make_interval(secs => COALESCE(p_interval_ms, 0) / 1000.0))
    WHEN 2 THEN __SCHEMA__.wh_cron_next(p_cron, COALESCE(p_start_at, NOW()), COALESCE(p_timezone, 'UTC'))
    ELSE NULL
  END;
  IF v_next IS NULL THEN
    RAISE EXCEPTION 'Schedule has no valid next fire (kind=%, cron=%)', p_recurrence_kind, p_cron;
  END IF;

  -- The insert decides which of several instances registering a new key at once creates it: the others wait for it on the
  -- key's unique index and then find its row, so the read below always has one.
  o_was_created := FALSE;
  IF p_schedule_key IS NULL OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_schedules s WHERE s.schedule_key = p_schedule_key) THEN
    INSERT INTO __SCHEMA__.wh_schedules AS sch (
      schedule_id, schedule_key, stream_id, partition_number, recurrence_kind, interval_ms, cron, timezone, start_at,
      next_fire_at, until_at, max_occurrences, misfire_policy, delivery_guarantee, status,
      event_type, event_data, scope, catch_up_lookback_ms, authority_principal_id, authority_claims,
      skip_while_pending, run_retention_ms, event_flags, ephemeral_ttl_seconds,
      event_type_pinned_id
    ) VALUES (
      p_schedule_id, p_schedule_key, p_stream_id, v_partition, p_recurrence_kind,
      p_interval_ms, p_cron, p_timezone, p_start_at, v_next, p_until_at, p_max_occurrences,
      v_misfire, v_delivery, c_active, p_event_type, p_event_data, p_scope,
      p_catch_up_lookback_ms, p_authority_principal_id, p_authority_claims,
      v_skip, v_retention, 0, NULL,
      v_pinned_id
    )
    ON CONFLICT (schedule_key) WHERE schedule_key IS NOT NULL DO NOTHING
    RETURNING sch.schedule_id INTO o_schedule_id;
    o_was_created := FOUND;
  END IF;
  IF NOT o_was_created THEN
    SELECT * INTO v_stored FROM __SCHEMA__.wh_schedules s WHERE s.schedule_key = p_schedule_key FOR UPDATE;
    o_schedule_id := v_stored.schedule_id;
  END IF;

  -- 1610 (#3282): an ephemeral occurrence is refused on a stream that holds permanent events (WHIZ133), so the schedule
  -- stays permanent there. Judged by the rule every append is judged by, over the one occurrence it would store next. The
  -- rule locks the stream, so it is asked once the schedule's row is held: the claim locks the row and then the stream
  -- (the occurrence's append), and the other order could deadlock with it.
  o_kept_permanent := (v_flags & c_flag_ephemeral) <> 0 AND EXISTS (
    SELECT 1 FROM __SCHEMA__._wh_mixed_stream_refusals(ARRAY[o_schedule_id], ARRAY[p_stream_id], ARRAY[v_flags], ARRAY[p_event_type]));
  IF o_kept_permanent THEN
    v_flags := v_flags & ~c_flag_ephemeral;
    v_ttl := NULL;
  END IF;

  IF o_was_created THEN
    v_written := TRUE;
    IF v_flags <> 0 THEN
      UPDATE __SCHEMA__.wh_schedules s SET event_flags = v_flags, ephemeral_ttl_seconds = v_ttl WHERE s.schedule_id = o_schedule_id;
    END IF;
  ELSE
    -- 1610 (#3282): when a schedule fires is its cadence; a one-shot has none, its time is given each time it is armed.
    v_same_cadence := p_recurrence_kind <> 0
      AND (v_stored.recurrence_kind, v_stored.interval_ms, v_stored.cron, COALESCE(v_stored.timezone, 'UTC'), v_stored.start_at)
          IS NOT DISTINCT FROM (p_recurrence_kind, p_interval_ms, p_cron, COALESCE(p_timezone, 'UTC'), p_start_at);
    v_same_bounds := (v_stored.until_at, v_stored.max_occurrences) IS NOT DISTINCT FROM (p_until_at, p_max_occurrences);

    -- The earlier release does not know the options added with 1610, so its registration leaves them as they are; and it
    -- sends 0 for a partition nobody named, so that leaves the stored number alone.
    IF v_earlier_release THEN
      v_partition := COALESCE(NULLIF(v_partition, 0), v_stored.partition_number);
      v_skip := v_stored.skip_while_pending;
      v_retention := v_stored.run_retention_ms;
      IF v_stored.event_type = p_event_type THEN
        v_pinned_id := v_stored.event_type_pinned_id;
      END IF;
      -- The ephemeral mark stays while the stream does. Moved to another stream (the framework's checks, which that
      -- release registers on the control stream it knows), the schedule fires permanent occurrences, as that release's did.
      IF v_stored.stream_id IS NOT DISTINCT FROM p_stream_id THEN
        v_flags := v_stored.event_flags;
        v_ttl := v_stored.ephemeral_ttl_seconds;
      END IF;
    END IF;

    -- A pause is ended by a resume only. A recurring schedule that reached the bounds it still has is done. Everything
    -- else (a canceled schedule, a one-shot that fired) is armed again.
    v_status := CASE
      WHEN v_stored.status = c_paused THEN c_paused
      WHEN v_stored.status = c_completed AND v_same_cadence AND v_same_bounds THEN c_completed
      ELSE c_active
    END;
    -- The next fire is kept while the cadence is, unless the schedule comes back from canceled or completed: what it
    -- missed meanwhile is not owed.
    IF v_same_cadence AND v_status = v_stored.status THEN
      v_next := v_stored.next_fire_at;
    END IF;

    UPDATE __SCHEMA__.wh_schedules s
    SET stream_id = p_stream_id,
        partition_number = v_partition,
        recurrence_kind = p_recurrence_kind,
        interval_ms = p_interval_ms,
        cron = p_cron,
        timezone = p_timezone,
        start_at = p_start_at,
        next_fire_at = v_next,
        until_at = p_until_at,
        max_occurrences = p_max_occurrences,
        misfire_policy = v_misfire,
        delivery_guarantee = v_delivery,
        status = v_status,
        event_type = p_event_type,
        event_data = p_event_data,
        scope = p_scope,
        catch_up_lookback_ms = p_catch_up_lookback_ms,
        authority_principal_id = p_authority_principal_id,
        authority_claims = p_authority_claims,
        skip_while_pending = v_skip,
        run_retention_ms = v_retention,
        event_flags = v_flags,
        ephemeral_ttl_seconds = v_ttl,
        event_type_pinned_id = v_pinned_id,
        version = s.version + 1
    WHERE s.schedule_id = v_stored.schedule_id
      -- A registration that changes nothing writes nothing.
      AND (NOT v_same_cadence
           OR (s.stream_id, s.partition_number, s.next_fire_at, s.until_at, s.max_occurrences, s.misfire_policy,
               s.delivery_guarantee, s.status, s.event_type, s.event_data, s.scope, s.catch_up_lookback_ms,
               s.authority_principal_id, s.authority_claims, s.skip_while_pending,
               s.run_retention_ms, s.event_flags, s.ephemeral_ttl_seconds, s.event_type_pinned_id)
              IS DISTINCT FROM
              (p_stream_id, v_partition, v_next, p_until_at, p_max_occurrences, v_misfire,
               v_delivery, v_status, p_event_type, p_event_data, p_scope, p_catch_up_lookback_ms,
               p_authority_principal_id, p_authority_claims, v_skip, v_retention, v_flags, v_ttl, v_pinned_id));
    v_written := FOUND;
  END IF;

  -- Arm-on-mutation: ring the owning instance's schedule doorbell so it re-arms its in-memory timer
  -- to this schedule's (possibly near-term) next_fire_at without waiting for the backstop. A registration
  -- that wrote nothing rings no one.
  IF v_written AND p_stream_id IS NOT NULL THEN
    PERFORM __SCHEMA__.notify_instance_owners('schedule', ARRAY[p_stream_id]);
  END IF;

  o_next_fire_at := v_next;
  RETURN NEXT;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_create_schedule IS
  'Creates a schedule, or registers it again under its schedule_key (069). 1610 (#3282): a recurring schedule whose cadence '
  '(kind, interval, cron, time zone, start) is unchanged keeps its next fire and a registration that changes nothing writes '
  'nothing; a paused schedule stays paused; a canceled one, and a one-shot, is armed again at the time computed from the '
  'definition; a schedule that names no partition is stored under its stream''s (p_partition_count, which only the release '
  'before 1610 leaves out). Returns (schedule_id, next_fire_at, was_created, kept_permanent: an ephemeral schedule on a '
  'stream that holds permanent events is stored permanent, or its occurrences would be refused).';

-- ---------------------------------------------------------------------------------------------
-- wh_update_schedule: copied from its last word (070), with the 1610 delta: the start is recorded, and the options it
-- names are set.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_update_schedule');

-- <docs>fundamentals/temporal/temporal-engine#registering-a-schedule-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRegistrationTests.cs:ADefinitionSetByAnUpdate_IsWhatTheNextRegistrationIsComparedWithAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#skipping-a-fire-while-the-last-one-is-pending</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs:AnUpdate_TurnsItOnOrOff_AndLeavesItAloneWhenNotNamedAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#how-long-runs-are-kept</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunRetentionTests.cs:AnUpdate_SetsTheRetention_AndLeavesItAloneWhenNotNamedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_update_schedule(
  p_schedule_id UUID,
  p_expected_version BIGINT,
  p_recurrence_kind SMALLINT,
  p_interval_ms BIGINT,
  p_cron TEXT,
  p_timezone TEXT,
  p_start_at TIMESTAMPTZ,
  p_until_at TIMESTAMPTZ,
  p_max_occurrences BIGINT,
  p_misfire_policy SMALLINT,
  p_delivery_guarantee SMALLINT,
  p_event_data JSONB,
  p_scope JSONB,
  p_catch_up_lookback_ms BIGINT DEFAULT NULL,
  p_skip_while_pending BOOLEAN DEFAULT NULL,
  p_run_retention_ms BIGINT DEFAULT NULL
) RETURNS TABLE(o_updated BOOLEAN, o_next_fire_at TIMESTAMPTZ, o_version BIGINT)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_next TIMESTAMPTZ;
  v_version BIGINT;
  v_stream UUID;
BEGIN
  -- Recompute the next fire from the NEW recurrence config (same rules as create).
  v_next := CASE p_recurrence_kind
    WHEN 0 THEN COALESCE(p_start_at, NOW())
    WHEN 1 THEN COALESCE(p_start_at, NOW() + make_interval(secs => COALESCE(p_interval_ms, 0) / 1000.0))
    WHEN 2 THEN __SCHEMA__.wh_cron_next(p_cron, COALESCE(p_start_at, NOW()), COALESCE(p_timezone, 'UTC'))
    ELSE NULL
  END;
  IF v_next IS NULL THEN
    RAISE EXCEPTION 'Updated schedule has no valid next fire (kind=%, cron=%)', p_recurrence_kind, p_cron;
  END IF;

  UPDATE __SCHEMA__.wh_schedules
  SET recurrence_kind = p_recurrence_kind,
      interval_ms = p_interval_ms,
      cron = p_cron,
      timezone = p_timezone,
      start_at = p_start_at,                                   -- 1610 (#3282)
      next_fire_at = v_next,
      until_at = p_until_at,
      max_occurrences = p_max_occurrences,
      misfire_policy = COALESCE(p_misfire_policy, misfire_policy),
      delivery_guarantee = COALESCE(p_delivery_guarantee, delivery_guarantee),
      event_data = p_event_data,
      scope = p_scope,
      catch_up_lookback_ms = p_catch_up_lookback_ms,
      -- 1610 (#3282): an option the update does not name (an earlier release names none) stays as it is.
      skip_while_pending = COALESCE(p_skip_while_pending, skip_while_pending),
      run_retention_ms = COALESCE(p_run_retention_ms, run_retention_ms),
      version = version + 1
  WHERE schedule_id = p_schedule_id
    AND status IN (0, 1)                                       -- non-terminal only
    AND (p_expected_version IS NULL OR version = p_expected_version)
  RETURNING version, stream_id INTO v_version, v_stream;

  IF FOUND THEN
    -- Arm-on-mutation: the recomputed next_fire_at may be nearer than the owner's armed timer.
    IF v_stream IS NOT NULL THEN
      PERFORM __SCHEMA__.notify_instance_owners('schedule', ARRAY[v_stream]);
    END IF;
    RETURN QUERY SELECT TRUE, v_next, v_version;
  ELSE
    RETURN QUERY SELECT FALSE, NULL::TIMESTAMPTZ, NULL::BIGINT;
  END IF;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_update_schedule IS
  'Reconfigures a non-terminal schedule (recurrence / bounds / payload) and recomputes next_fire_at, '
  'honoring an optional optimistic-concurrency version check. Rings the arm-on-mutation doorbell. 1610 (#3282): records the '
  'start it was given, which the next registration by key is compared with, and leaves an option it does not name as it is.';
