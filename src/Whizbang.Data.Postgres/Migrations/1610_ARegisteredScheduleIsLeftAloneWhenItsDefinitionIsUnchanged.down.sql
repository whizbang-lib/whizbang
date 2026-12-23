-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1610_ARegisteredScheduleIsLeftAloneWhenItsDefinitionIsUnchanged.sql (#3282): wh_create_schedule goes back
-- to 069's definition and wh_update_schedule to 070's, and the columns 1610 added are dropped.
-- Objects: wh_schedules.start_at, wh_schedules.skip_while_pending, wh_schedules.run_retention_ms,
--          wh_schedules.event_flags, wh_schedules.ephemeral_ttl_seconds,
--          wh_schedules.event_type_pinned_id, idx_wh_schedules_event_type_pinned_id, wh_create_schedule, wh_update_schedule

SELECT __SCHEMA__.drop_all_overloads('wh_create_schedule');

-- <docs>fundamentals/temporal/temporal-engine</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TemporalScheduleManagementSqlTests.cs:Create_Cron_ComputesNextFireAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TemporalScheduleManagementSqlTests.cs:Create_IdempotentByKey_UpdatesInPlaceAsync</tests>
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
  p_authority_claims JSONB DEFAULT NULL
) RETURNS TABLE(o_schedule_id UUID, o_next_fire_at TIMESTAMPTZ, o_was_created BOOLEAN)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_next TIMESTAMPTZ;
  v_id UUID;
  v_created BOOLEAN;
BEGIN
  -- Run-as authority is EXPLICIT and REQUIRED: an async fire has no interactive user, so the caller must
  -- state whose authority the occurrence executes under. There is deliberately no implicit
  -- creator-authority fallback — that decision must be made on purpose.
  IF p_authority_principal_id IS NULL THEN
    RAISE EXCEPTION 'Schedule requires an authority principal (the identity its occurrences run as).';
  END IF;

  -- Initial next fire: one-shot fires at start (or now); interval fires one interval out (or at start);
  -- cron fires at the next matching time after start/now.
  v_next := CASE p_recurrence_kind
    WHEN 0 THEN COALESCE(p_start_at, NOW())
    WHEN 1 THEN COALESCE(p_start_at, NOW() + make_interval(secs => COALESCE(p_interval_ms, 0) / 1000.0))
    WHEN 2 THEN __SCHEMA__.wh_cron_next(p_cron, COALESCE(p_start_at, NOW()), COALESCE(p_timezone, 'UTC'))
    ELSE NULL
  END;
  IF v_next IS NULL THEN
    RAISE EXCEPTION 'Schedule has no valid next fire (kind=%, cron=%)', p_recurrence_kind, p_cron;
  END IF;

  WITH upserted AS (
    INSERT INTO __SCHEMA__.wh_schedules AS sch (
      schedule_id, schedule_key, stream_id, partition_number, recurrence_kind, interval_ms, cron, timezone,
      next_fire_at, until_at, max_occurrences, misfire_policy, delivery_guarantee, status,
      event_type, event_data, scope, catch_up_lookback_ms, authority_principal_id, authority_claims
    ) VALUES (
      p_schedule_id, p_schedule_key, p_stream_id, COALESCE(p_partition_number, 0), p_recurrence_kind,
      p_interval_ms, p_cron, p_timezone, v_next, p_until_at, p_max_occurrences,
      COALESCE(p_misfire_policy, 0), COALESCE(p_delivery_guarantee, 0), 0, p_event_type, p_event_data, p_scope,
      p_catch_up_lookback_ms, p_authority_principal_id, p_authority_claims
    )
    ON CONFLICT (schedule_key) WHERE schedule_key IS NOT NULL
    DO UPDATE SET
      stream_id = EXCLUDED.stream_id,
      partition_number = EXCLUDED.partition_number,
      recurrence_kind = EXCLUDED.recurrence_kind,
      interval_ms = EXCLUDED.interval_ms,
      cron = EXCLUDED.cron,
      timezone = EXCLUDED.timezone,
      next_fire_at = EXCLUDED.next_fire_at,
      until_at = EXCLUDED.until_at,
      max_occurrences = EXCLUDED.max_occurrences,
      misfire_policy = EXCLUDED.misfire_policy,
      delivery_guarantee = EXCLUDED.delivery_guarantee,
      status = 0,                                 -- re-activate on create-or-update by key
      event_type = EXCLUDED.event_type,
      event_data = EXCLUDED.event_data,
      scope = EXCLUDED.scope,
      catch_up_lookback_ms = EXCLUDED.catch_up_lookback_ms,
      authority_principal_id = EXCLUDED.authority_principal_id,
      authority_claims = EXCLUDED.authority_claims,
      version = sch.version + 1
    RETURNING sch.schedule_id, sch.next_fire_at, (sch.xmax = 0) AS was_created
  )
  SELECT upserted.schedule_id, upserted.was_created INTO v_id, v_created FROM upserted;

  -- Arm-on-mutation: ring the owning instance's schedule doorbell so it re-arms its in-memory timer
  -- to this schedule's (possibly near-term) next_fire_at without waiting for the backstop.
  IF p_stream_id IS NOT NULL THEN
    PERFORM __SCHEMA__.notify_instance_owners('schedule', ARRAY[p_stream_id]);
  END IF;

  o_schedule_id := v_id;
  o_next_fire_at := v_next;
  o_was_created := v_created;
  RETURN NEXT;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_create_schedule IS
  'Creates a schedule (or idempotently updates it by schedule_key), computing the initial next_fire_at '
  'from the recurrence config. Returns (schedule_id, next_fire_at, was_created).';

SELECT __SCHEMA__.drop_all_overloads('wh_update_schedule');

-- <docs>fundamentals/temporal/temporal-engine</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgScheduleManagerIntegrationTests.cs:Update_RecomputesNextFireAsync</tests>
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
  p_catch_up_lookback_ms BIGINT DEFAULT NULL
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
      next_fire_at = v_next,
      until_at = p_until_at,
      max_occurrences = p_max_occurrences,
      misfire_policy = COALESCE(p_misfire_policy, misfire_policy),
      delivery_guarantee = COALESCE(p_delivery_guarantee, delivery_guarantee),
      event_data = p_event_data,
      scope = p_scope,
      catch_up_lookback_ms = p_catch_up_lookback_ms,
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
  'honoring an optional optimistic-concurrency version check. Rings the arm-on-mutation doorbell.';

DROP INDEX IF EXISTS __SCHEMA__.idx_wh_schedules_event_type_pinned_id;

-- RECLAIM: not required: wh_schedules holds one row per schedule, which every fire rewrites.
ALTER TABLE __SCHEMA__.wh_schedules
  DROP COLUMN IF EXISTS start_at,
  DROP COLUMN IF EXISTS skip_while_pending,
  DROP COLUMN IF EXISTS run_retention_ms,
  DROP COLUMN IF EXISTS event_flags,
  DROP COLUMN IF EXISTS ephemeral_ttl_seconds,
  DROP COLUMN IF EXISTS event_type_pinned_id;
