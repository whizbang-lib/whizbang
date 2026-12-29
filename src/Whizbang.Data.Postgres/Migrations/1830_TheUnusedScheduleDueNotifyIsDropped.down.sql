-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1830_TheUnusedScheduleDueNotifyIsDropped.sql: restores 066's notify_schedules_due(), which a release before
-- 1830 ships and never calls.
SELECT __SCHEMA__.drop_all_overloads('notify_schedules_due');

-- <docs>fundamentals/temporal/temporal-engine</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleDueNotifyRemovalTests.cs:TheReverseScript_PutsTheFunctionBack_AndAppliedAgainItIsDroppedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.notify_schedules_due()
RETURNS INTEGER AS $$
DECLARE
  v_streams UUID[];
  v_now TIMESTAMPTZ := NOW();
BEGIN
  SELECT ARRAY_AGG(DISTINCT stream_id) INTO v_streams
  FROM __SCHEMA__.wh_schedules
  WHERE status = 0
    AND next_fire_at <= v_now
    AND stream_id IS NOT NULL;

  IF v_streams IS NOT NULL AND array_length(v_streams, 1) > 0 THEN
    PERFORM __SCHEMA__.notify_instance_owners('schedule', v_streams);
    RETURN array_length(v_streams, 1);
  END IF;

  RETURN 0;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.notify_schedules_due IS
'Emits schedule-wake NOTIFYs (payload ''schedule'') for streams owning Active schedules whose next_fire_at has elapsed, one per owning instance. Called periodically by the temporal backup tick; stream-less schedules ride the pull-source backstop. Returns the count of distinct streams woken.';
