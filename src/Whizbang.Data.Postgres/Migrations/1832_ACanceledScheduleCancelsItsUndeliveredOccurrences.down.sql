-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1832_ACanceledScheduleCancelsItsUndeliveredOccurrences.sql: restores 069's wh_transition_schedule, which marks
-- the schedule only, and drops the cascade. A run already marked canceled (6) keeps the mark.

-- <docs>fundamentals/temporal/temporal-engine#canceling-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:TheReverseScript_CancelsTheScheduleOnly_AndAppliedAgainTheCascadeIsBackAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_transition_schedule(
  p_schedule_id UUID,
  p_target_status SMALLINT,
  p_expected_version BIGINT DEFAULT NULL
) RETURNS TABLE(o_updated BOOLEAN, o_version BIGINT)
LANGUAGE plpgsql
AS $$
DECLARE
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
    -- Arm-on-mutation: ring the owning instance's schedule doorbell so it re-arms its timer
    -- (a resume may add a near-term fire; a pause/cancel removes one from the minimum).
    IF v_stream IS NOT NULL THEN
      PERFORM __SCHEMA__.notify_instance_owners('schedule', ARRAY[v_stream]);
    END IF;
    RETURN QUERY SELECT TRUE, v_version;
  ELSE
    RETURN QUERY SELECT FALSE, NULL::BIGINT;
  END IF;
END;
$$;


SELECT __SCHEMA__.drop_all_overloads('_wh_cancel_schedule_occurrences');
