-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1112_TheDoorbellBacksOffUnderAMeasuredFlood.sql
-- Date: 2026-12-08
-- Description: The doorbell debounce's volume axis is calibrated to the traffic it meets (#2958), so a flood toward one
--              target escalates and the target drains on its linger polls, while a lone ring is still rung at once.
--
--              The axis (137) counts a ring as rapid when it follows the previous ring toward the same (instance, kind)
--              by less than notify_rapid_gap_ms, and escalates the suppression window from the 50 ms floor to the
--              ceiling (notify_debounce_seconds, 7) after notify_churn_run (5) rapid rings in a row. With the gap at
--              100 ms that needed more than ten rings a second sustained for half a second. Measured over 21.8 minutes
--              on a development fleet: the busiest target was rung about once a second (1,383 rings, mean gap 944 ms),
--              the median target once every 7.7 seconds; every target sat at the floor, rapid_run never passed 1, and
--              the debounce backed nothing off. The intent (#665, 137) was the opposite: back off under a flood so the
--              service drains instead of answering every ring.
--
--              The gap becomes 200 ms. Escalation then needs five rings in a row each under 200 ms apart: at least five
--              a second sustained for a second, five times the busiest steady rate measured. At that steady rate
--              (about one a second, arrivals independent) five such gaps in a row occur about once in five thousand
--              rings, and a single escalation only widens the window while the target is draining (its found-work
--              watermark is fresh, 131), where its linger polls find the work. A ring after a calm gap resets the run, so
--              a lone ring stays on the floor and is rung in real time. The churn run (5), the floor (50 ms) and the
--              ceiling (7 s, below the 8 s drain linger, which now polls on every host) are unchanged, and so is
--              everything else: the SKIP LOCKED never-wait rule (143, #713), the ring-and-leave of a row another writer
--              holds, the live-target and armed-watermark conditions for suppression (130, 131), and the store's edge
--              ring (114).
--
--              Delta: the shipped default of notify_rapid_gap_ms becomes 200 where it is still 100 (an operator's own
--              value is kept), once, recorded by the marker notify_volume_axis_calibration; and _wh_notify_debounced_for
--              (last word 369) is copied whole with its fallback for a missing setting changed from 100 to 200.
--
-- Reversal: reversible (the down file restores 369's function and the 100 ms default the marker changed)
-- Dependencies: 137 (the adaptive debounce and its settings), 143 (never wait), 369 (_wh_notify_debounced_for)
-- Objects: _wh_notify_debounced_for

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The calibrated default, applied once, and only where the shipped default is still in place.
UPDATE __SCHEMA__.wh_settings
SET setting_value = '200',
    description = 'Adaptive notify (137, calibrated 1112): two consecutive doorbells toward the same (instance, payload_kind) closer than this many ms count as RAPID and advance rapid_run; a wider gap resets it to 0. The volume axis of the controller: at 200 ms, escalation needs at least five rings a second sustained for a second, five times the busiest steady per-target rate measured, while a lone ring, or a steady one a second, stays at the floor.'
WHERE setting_key = 'notify_rapid_gap_ms'
  AND setting_value = '100'
  AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings m WHERE m.setting_key = 'notify_volume_axis_calibration');

INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description)
VALUES ('notify_volume_axis_calibration', '1112', 'integer',
        'Marker (1112, #2958): the doorbell debounce''s volume axis was calibrated to measured traffic; the notify_rapid_gap_ms default moved from 100 to 200 where it was still the shipped value. Kept so a re-run never overwrites an operator''s later value.')
ON CONFLICT (setting_key) DO NOTHING;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_notify_debounced_for: last word 369, copied whole with the 1112 delta (the missing-setting fallback is 200).
SELECT __SCHEMA__.drop_all_overloads('_wh_notify_debounced_for');

-- <docs>fundamentals/workers/instance-liveness</docs>
-- <docs>fundamentals/work-coordinator/notifications-and-pgbouncer#the-doorbell-backs-off-under-a-flood</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveDoorbellCostSqlTests.cs:NotifyOwners_ManyOwners_JudgesLivenessOnceNotPerOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveDoorbellCostSqlTests.cs:NotifyOwners_ALiveOwnerDraining_IsSuppressed_ButADeadOneIsRungAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/NotifyDebounceCalibrationSqlTests.cs:AFloodOfRingsAFifthOfASecondApartOrCloser_EscalatesToTheCeilingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/NotifyDebounceCalibrationSqlTests.cs:ALoneRingAfterAFlood_ResetsTheRun_AndIsRungAsync</tests>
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
                   WHERE setting_key = 'notify_rapid_gap_ms'), 200),  -- 1112: the calibrated default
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
  -- on the first calm gap. No prior attempt = calm (a lone doorbell after idle). 1112 (#2958): the gap is calibrated to
  -- measured traffic (200 ms), so a flood escalates and a lone ring, or a steady one a second, does not.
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
'1112 (#2958): the volume axis is calibrated to measured traffic (notify_rapid_gap_ms default 200). 369: one doorbell with adaptive debounce (130, 131, 137, 143, 146) for a target whose liveness the caller already judged by the one rule (317): only a live target that found work within the effective window is suppressed; every other target is rung. Called by notify_instance_owners_with_payload, which reads liveness once per call, and by _notify_debounced.';
