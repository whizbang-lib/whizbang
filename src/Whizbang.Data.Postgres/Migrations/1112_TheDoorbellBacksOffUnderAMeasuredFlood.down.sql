-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1112_TheDoorbellBacksOffUnderAMeasuredFlood.sql (#2958): restores 369's _wh_notify_debounced_for
-- verbatim and the 100 ms default of notify_rapid_gap_ms where the marker moved it (a value an operator set since is
-- kept), then drops the marker.
-- Objects: _wh_notify_debounced_for

UPDATE __SCHEMA__.wh_settings
SET setting_value = '100'
WHERE setting_key = 'notify_rapid_gap_ms'
  AND setting_value = '200'
  AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings m WHERE m.setting_key = 'notify_volume_axis_calibration');

DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'notify_volume_axis_calibration';

SELECT __SCHEMA__.drop_all_overloads('_wh_notify_debounced_for');

-- <docs>fundamentals/workers/instance-liveness</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveDoorbellCostSqlTests.cs:NotifyOwners_ManyOwners_JudgesLivenessOnceNotPerOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveDoorbellCostSqlTests.cs:NotifyOwners_ALiveOwnerDraining_IsSuppressed_ButADeadOneIsRungAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/NotifyKindAndPayloadSqlTests.cs:NotifyInstanceOwners_KindAndPayloadAreIndependent_PayloadReachesTheWire_KindKeysTheStateAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_notify_debounced_for(
  p_instance_id UUID,
  p_kind TEXT,
  p_payload TEXT,
  p_window INTEGER,
  p_live BOOLEAN
) RETURNS VOID AS $$
DECLARE
  v_channel TEXT := 'wh_work_i_' || p_instance_id::text;
  v_now TIMESTAMPTZ := NOW();
  -- 369: the caller judged liveness once for every target of its call; NULL counts as not live.
  v_live BOOLEAN := COALESCE(p_live, false);
  v_last_attempt TIMESTAMPTZ;
  v_last_work TIMESTAMPTZ;
  v_rapid_run INTEGER;
  v_floor_ms INTEGER;
  v_rapid_gap_ms INTEGER;
  v_churn_run INTEGER;
  v_gap_ms DOUBLE PRECISION;
  v_effective_ms INTEGER;
  v_suppress BOOLEAN := FALSE;
BEGIN
  -- Adaptive knobs (the ceiling arrives as p_window; read the floor/rapid-gap/churn once).
  SELECT COALESCE((SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings
                   WHERE setting_key = 'notify_debounce_floor_ms'), 50),
         COALESCE((SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings
                   WHERE setting_key = 'notify_rapid_gap_ms'), 100),
         COALESCE((SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings
                   WHERE setting_key = 'notify_churn_run'), 5)
  INTO v_floor_ms, v_rapid_gap_ms, v_churn_run;

  -- Only a LIVE target may ever be suppressed: a corpse's fresh watermark must not strand work
  --: its doorbell must fire so the deterministic re-target path engages (130). Liveness arrives as p_live, judged by
  -- the one rule (317, #2027) once per caller rather than once per target (369).

  -- This target's current state, taken WITHOUT waiting (143). The row lock we take here lives
  -- until the caller's transaction ends, which is exactly why the next writer must skip it.
  SELECT last_attempt_at, last_work_at, rapid_run
    INTO v_last_attempt, v_last_work, v_rapid_run
  FROM __SCHEMA__.wh_notify_state
  WHERE instance_id = p_instance_id AND payload_kind = p_kind
  FOR UPDATE SKIP LOCKED;

  IF NOT FOUND THEN
    -- Held by another writer (it is ringing or sliding this target right now), or the row does
    -- not exist yet. Held: ring and leave the state to the holder. Absent: one creator at a time;
    -- a loser rings and returns rather than queue behind the winner's transaction.
    IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_notify_state
               WHERE instance_id = p_instance_id AND payload_kind = p_kind)
       OR NOT pg_try_advisory_xact_lock(hashtext(p_instance_id::text), hashtext(p_kind)) THEN
      PERFORM __SCHEMA__._queue_doorbell(v_channel, p_payload);
      RETURN;
    END IF;

    -- Born without a found-work watermark: only claim_work arms last_work_at (131/137).
    INSERT INTO __SCHEMA__.wh_notify_state
      (instance_id, payload_kind, last_work_at, last_attempt_at, rapid_run, effective_window_ms,
       fired_count, suppressed_count)
    VALUES (p_instance_id, p_kind, NULL, NULL, 0, 0, 0, 0)
    ON CONFLICT (instance_id, payload_kind) DO NOTHING;

    IF NOT FOUND THEN
      -- Committed by someone else between the probe and the insert: theirs, not ours.
      PERFORM __SCHEMA__._queue_doorbell(v_channel, p_payload);
      RETURN;
    END IF;
    -- The row is ours (uncommitted insert): state is empty, the same as a first doorbell after idle.
  END IF;

  -- VOLUME axis: advance the rapid run while doorbells arrive closer than the rapid gap; reset
  -- on the first calm gap. No prior attempt = calm (a lone doorbell after idle).
  v_gap_ms := CASE WHEN v_last_attempt IS NULL THEN NULL
                   ELSE EXTRACT(EPOCH FROM (v_now - v_last_attempt)) * 1000 END;
  IF v_gap_ms IS NOT NULL AND v_gap_ms < v_rapid_gap_ms THEN
    v_rapid_run := COALESCE(v_rapid_run, 0) + 1;
  ELSE
    v_rapid_run := 0;
  END IF;

  -- TIME axis: floor window normally; escalate to the ceiling (p_window seconds) once the run
  -- trips churn. p_window <= 0 is the global OFF switch: suppression disabled (floor ignored).
  IF p_window <= 0 THEN
    v_effective_ms := 0;
  ELSIF v_rapid_run >= v_churn_run THEN
    v_effective_ms := p_window * 1000;
  ELSE
    v_effective_ms := GREATEST(v_floor_ms, 0);
  END IF;

  -- Suppress iff: live AND the drainer is genuinely draining this kind (found-work watermark
  -- fresh within the EFFECTIVE window). A NULL last_work_at (fire-born row, claim_work never
  -- armed) can never satisfy this: "a fire never arms suppression" (131), by construction.
  IF v_live AND v_effective_ms > 0 AND v_last_work IS NOT NULL
     AND v_last_work > v_now - (v_effective_ms * INTERVAL '1 millisecond') THEN
    v_suppress := TRUE;
  END IF;

  IF v_suppress THEN
    -- Slide the found-work watermark (a suppressed store IS work the linger poll will find) and
    -- record the attempt + rate state + the suppressed count for OTel. The row is ours.
    UPDATE __SCHEMA__.wh_notify_state
    SET last_work_at = v_now,
        last_attempt_at = v_now,
        rapid_run = v_rapid_run,
        effective_window_ms = v_effective_ms,
        suppressed_count = suppressed_count + 1
    WHERE instance_id = p_instance_id AND payload_kind = p_kind;
  ELSE
    PERFORM __SCHEMA__._queue_doorbell(v_channel, p_payload);
    -- Record the attempt + rate state + fired count WITHOUT arming suppression: last_work_at is
    -- left untouched (only claim_work arms it). The row is ours.
    UPDATE __SCHEMA__.wh_notify_state
    SET last_attempt_at = v_now,
        rapid_run = v_rapid_run,
        effective_window_ms = v_effective_ms,
        fired_count = fired_count + 1
    WHERE instance_id = p_instance_id AND payload_kind = p_kind;
    -- Opportunistic hygiene on the rare fire path: rows for long-departed instances, aged by
    -- most-recent activity (either watermark) so fire-born NULL-last_work_at rows also expire.
    -- Never waits: a row someone holds is, by definition, not long-departed.
    DELETE FROM __SCHEMA__.wh_notify_state ns
    WHERE ns.ctid IN (
      SELECT stale.ctid FROM __SCHEMA__.wh_notify_state stale
      WHERE GREATEST(COALESCE(stale.last_work_at, 'epoch'::timestamptz),
                     COALESCE(stale.last_attempt_at, 'epoch'::timestamptz)) < v_now - INTERVAL '7 days'
      FOR UPDATE SKIP LOCKED);
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_notify_debounced_for(UUID, TEXT, TEXT, INTEGER, BOOLEAN) IS
'369: one doorbell with adaptive debounce (130, 131, 137, 143, 146) for a target whose liveness the caller already judged by the one rule (317): only a live target that found work within the effective window is suppressed; every other target is rung. Called by notify_instance_owners_with_payload, which reads liveness once per call, and by _notify_debounced.';

COMMENT ON FUNCTION __SCHEMA__._wh_notify_debounced_for(UUID, TEXT, TEXT, INTEGER, BOOLEAN) IS
'369: one doorbell with adaptive debounce (130, 131, 137, 143, 146) for a target whose liveness the caller already judged by the one rule (317): only a live target that found work within the effective window is suppressed; every other target is rung. Called by notify_instance_owners_with_payload, which reads liveness once per call, and by _notify_debounced.';
