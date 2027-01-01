-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1531_TheEscalationBackfillFollowsTheConfiguredBound.sql
-- Date: 2026-12-19
-- Description: Migration 1476 escalated, once, the pre-1210 events already answered unknown three times: the default of
--              OriginPositionFill:UnknownAnswersBeforeResolution, hard-coded. A service configured with
--              another bound got the wrong events awaiting an operator (#3220): with five, the events answered three or
--              four times; with two, none of those answered twice.
--
--              A migration cannot know the configured bound, and the service passes it to wh_origin_position_ask every
--              cycle (p_unknown_bound). So the ask's first call with a bound corrects 1476's backfill to it, once
--              (_wh_origin_position_escalation_rebound, gated on the wh_settings marker origin_position_escalated_bound,
--              which records the bound it was corrected to):
--                a bound above three withdraws the escalations of events answered three times or more but fewer than
--                the bound (each is escalated again by the answer that reaches the bound, as 1210 does);
--                a bound below three escalates, as 1476 did, the events answered the bound's number of times or more but
--                fewer than three, with no unable answers, unplaced, held without the origin's position and with no
--                origin copy held.
--              Bound three changes nothing. An instance that passes no bound (a previous release) changes nothing and
--              records no marker, so the first instance that knows the bound still corrects it.
--
-- Reversal: reversible (the down file restores 1476's wh_origin_position_ask, drops the helper and removes the
--           marker; the escalations corrected stay as corrected).
-- Dependencies: 1476 (wh_origin_position_ask, the origin_position_escalated_backfilled backfill), 1210 (escalated_at),
--               1314 (unable_answers), 1400 (_wh_origin_copy_held)
-- Objects: wh_origin_position_ask, _wh_origin_position_escalation_rebound
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_origin_position_escalation_rebound');

-- Corrects 1476's escalation backfill, made at the default bound of three, to the configured bound, once per database
-- (marker origin_position_escalated_bound). Returns the rows it changed; 0 when already corrected or another session is.
-- <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EscalationBound.cs:Ask_WithABoundAboveTheBackfillsThree_WithdrawsTheEscalationsBelowIt_OnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EscalationBound.cs:Ask_WithABoundBelowTheBackfillsThree_EscalatesTheEventsAtOrPastIt_OnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_origin_position_escalation_rebound(p_bound INTEGER, p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  -- 1476's backfill escalated at three, the default bound.
  c_backfilled CONSTANT INTEGER := 3;
  v_bound INTEGER := GREATEST(p_bound, 1);
  v_claimed INTEGER;
  v_changed INTEGER := 0;
BEGIN
  IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'origin_position_escalated_bound') THEN
    RETURN 0;
  END IF;
  -- One session corrects: a concurrent one waits on the marker's key until this commits, then inserts nothing.
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('origin_position_escalated_bound', v_bound::TEXT, 'integer',
          '1531 (#3220): the configured unknown-answer bound 1476''s escalation backfill (made at 3) was corrected to, once.',
          p_now, 'wh_origin_position_ask')
  ON CONFLICT (setting_key) DO NOTHING;
  GET DIAGNOSTICS v_claimed = ROW_COUNT;
  IF v_claimed = 0 THEN
    RETURN 0;
  END IF;

  IF v_bound > c_backfilled THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET escalated_at = NULL
    WHERE u.escalated_at IS NOT NULL
      AND u.answers >= c_backfilled AND u.answers < v_bound;
    GET DIAGNOSTICS v_changed = ROW_COUNT;
  ELSIF v_bound < c_backfilled THEN
    -- 1476's backfill, at the configured bound.
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET escalated_at = COALESCE(u.recorded_at, p_now)
    WHERE u.answers >= v_bound AND u.answers < c_backfilled
      AND u.escalated_at IS NULL
      AND u.unable_answers = 0
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = u.event_id)
      AND (
        EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                WHERE es.event_id = u.event_id AND es.origin_commit_sequence IS NULL
                  AND NOT __SCHEMA__._wh_origin_copy_held(es.event_id, u.origin_service_id))
        OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_unplaced_carried_events c
                   WHERE c.event_id = u.event_id AND c.placed_position IS NULL)
      );
    GET DIAGNOSTICS v_changed = ROW_COUNT;
  END IF;
  RETURN v_changed;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_origin_position_escalation_rebound(INTEGER, TIMESTAMPTZ) IS
'Internal (1531, #3220): corrects 1476''s escalation backfill, made at the default bound of three, to the configured unknown-answer bound, once per database (wh_settings origin_position_escalated_bound).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');

-- 1476's wh_origin_position_ask, copied whole; 1531 (#3220) first corrects 1476's escalation backfill to the bound it is
-- given (_wh_origin_position_escalation_rebound), once per database.
-- <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_ServesTheOriginServedLeastRecently_AndLeavesOutUnknownAnswersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_AnUnknownAnswerOlderThanTheRecheck_IsAskedOnceMore_AndWaitsTheIntervalAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_AParkedWalk_WakesWhenTheBackoffOfAnEphemeralEventItPassedComesDueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownHeavy.cs:CatchUp_AnUnanswerableOriginOverOrdinaryBudget_DoesNotBumpUnknownRecheckWithoutSendingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EscalationBound.cs:Ask_WithABoundAboveTheBackfillsThree_WithdrawsTheEscalationsBelowIt_OnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EscalationBound.cs:Ask_WithoutABound_ThePreviousReleasesCall_LeavesTheBackfillAsItIsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size                     INTEGER,
  p_lap_pause                      INTERVAL,
  p_now                            TIMESTAMPTZ,
  p_unknown_recheck                INTERVAL DEFAULT NULL,
  p_max_read                       INTEGER DEFAULT NULL,
  p_unknown_bound                  INTEGER DEFAULT NULL,
  p_backoff_factor                 DOUBLE PRECISION DEFAULT NULL,
  p_suppress_recheck_stamp_origins UUID[] DEFAULT NULL
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN, passed_unknown INTEGER, passed_ineligible INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_batch INTEGER := GREATEST(p_batch_size, 1);
  v_bound INTEGER := GREATEST(p_batch_size, COALESCE(p_max_read, p_batch_size), 1);
  v_origin UUID;
  v_after_at TIMESTAMPTZ;
  v_after_id UUID;
  v_ids UUID[];
  v_read INTEGER;
  v_consumed INTEGER;
  v_unknown INTEGER;
  v_ineligible INTEGER;
  v_last_at TIMESTAMPTZ;
  v_last_id UUID;
  v_lap_ended BOOLEAN;
  v_lap_asked BOOLEAN;
  v_lo BIGINT;
  v_hi BIGINT;
  v_n BIGINT;
  v_due TIMESTAMPTZ;
BEGIN
  -- 1531 (#3220): 1476's escalation backfill assumed the default bound; the first call that knows the bound corrects it.
  IF p_unknown_bound IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_origin_position_escalation_rebound(p_unknown_bound, p_now);
  END IF;

  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
     WHERE u.placed_position IS NULL ORDER BY u.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
            WHERE u.placed_position IS NULL AND u.origin_service_id > o.id
            ORDER BY u.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT w.origin_service_id, w.after_created_at, w.after_event_id, w.lap_asked INTO v_origin, v_after_at, v_after_id, v_lap_asked
  FROM __SCHEMA__.wh_origin_position_walk w
  WHERE CASE
          WHEN w.parked_count IS NULL THEN w.next_lap_at IS NULL OR w.next_lap_at <= p_now
          ELSE (w.next_lap_at IS NOT NULL AND w.next_lap_at <= p_now)
               OR NOT EXISTS (SELECT 1 FROM __SCHEMA__._wh_origin_held_fingerprint(w.origin_service_id) f
                              WHERE f.lo = w.parked_lo AND f.hi = w.parked_hi AND f.n = w.parked_count)
        END
  ORDER BY w.updated_at ASC NULLS FIRST, w.origin_service_id
  LIMIT 1
  FOR UPDATE SKIP LOCKED;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  WITH r AS (
    SELECT z.event_id, z.created_at, z.counted,
           z.counted
           AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = z.event_id)
           AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
                                     WHERE u.event_id = z.event_id
                                       AND (p_unknown_recheck IS NULL
                                            OR u.recorded_at > p_now - p_unknown_recheck
                                                 * __SCHEMA__._wh_unknown_backoff(u.answers, p_unknown_bound, p_backoff_factor))) AS askable
    FROM (
      (SELECT es.event_id, es.created_at, __INTEGRITY_COUNTED_V2__(es) AS counted
       FROM __SCHEMA__.wh_event_store es
       WHERE es.origin_service_id = v_origin
         AND es.origin_commit_sequence IS NULL
         AND (v_after_at IS NULL OR (es.created_at, es.event_id) > (v_after_at, v_after_id))
       ORDER BY es.created_at, es.event_id
       LIMIT v_bound)
      UNION ALL
      (SELECT u.event_id, u.created_at, TRUE
       FROM __SCHEMA__.wh_unplaced_carried_events u
       WHERE u.origin_service_id = v_origin
         AND u.placed_position IS NULL
         AND (v_after_at IS NULL OR (u.created_at, u.event_id) > (v_after_at, v_after_id))
       ORDER BY u.created_at, u.event_id
       LIMIT v_bound)
    ) z
    ORDER BY z.created_at, z.event_id
    LIMIT v_bound
  ),
  n AS (
    SELECT r.*, count(*) FILTER (WHERE r.askable) OVER (ORDER BY r.created_at, r.event_id ROWS UNBOUNDED PRECEDING) AS taken
    FROM r
  ),
  b AS (
    SELECT n.* FROM n WHERE n.taken < v_batch OR (n.askable AND n.taken = v_batch)
  )
  SELECT COALESCE(array_agg(b.event_id ORDER BY b.created_at, b.event_id) FILTER (WHERE b.askable), ARRAY[]::UUID[]),
         count(*)::int,
         (count(*) FILTER (WHERE b.counted AND NOT b.askable))::int,
         (count(*) FILTER (WHERE NOT b.counted))::int,
         (array_agg(b.created_at ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (array_agg(b.event_id ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (SELECT count(*)::int FROM r)
    INTO v_ids, v_consumed, v_unknown, v_ineligible, v_last_at, v_last_id, v_read
  FROM b;

  -- 1476 (#3201): only stamp recorded_at when this origin is within its wire budget for the cycle.
  IF p_unknown_recheck IS NOT NULL AND cardinality(v_ids) > 0
     AND NOT (v_origin = ANY(COALESCE(p_suppress_recheck_stamp_origins, ARRAY[]::UUID[]))) THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = p_now
    WHERE u.event_id = ANY(v_ids);
  END IF;

  v_lap_ended := v_read < v_bound AND v_consumed = v_read;
  v_lap_asked := COALESCE(v_lap_asked, FALSE) OR cardinality(v_ids) > 0;
  IF v_lap_ended AND NOT v_lap_asked AND p_unknown_recheck IS NOT NULL THEN
    SELECT f.lo, f.hi, f.n INTO v_lo, v_hi, v_n FROM __SCHEMA__._wh_origin_held_fingerprint(v_origin) f;
    SELECT min(u.recorded_at + p_unknown_recheck * __SCHEMA__._wh_unknown_backoff(u.answers, p_unknown_bound, p_backoff_factor))
      INTO v_due
    FROM __SCHEMA__.wh_origin_position_unknown u
    WHERE u.origin_service_id = v_origin
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = u.event_id)
      AND (EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                   WHERE es.event_id = u.event_id AND es.origin_service_id = v_origin AND es.origin_commit_sequence IS NULL
                     AND __INTEGRITY_COUNTED_V2__(es))
           OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_unplaced_carried_events c
                      WHERE c.event_id = u.event_id AND c.origin_service_id = v_origin AND c.placed_position IS NULL));
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, updated_at = p_now, lap_asked = FALSE,
        next_lap_at = CASE WHEN v_due IS NULL THEN NULL ELSE GREATEST(v_due, p_now + p_lap_pause) END,
        parked_lo = v_lo, parked_hi = v_hi, parked_count = v_n
    WHERE w.origin_service_id = v_origin;
  ELSIF v_lap_ended THEN
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, next_lap_at = p_now + p_lap_pause, updated_at = p_now,
        lap_asked = FALSE, parked_lo = NULL, parked_hi = NULL, parked_count = NULL
    WHERE w.origin_service_id = v_origin;
  ELSE
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = v_last_at, after_event_id = v_last_id, next_lap_at = NULL, updated_at = p_now,
        lap_asked = v_lap_asked, parked_lo = NULL, parked_hi = NULL, parked_count = NULL
    WHERE w.origin_service_id = v_origin;
  END IF;

  RETURN QUERY SELECT v_origin, v_ids, v_lap_ended, v_unknown, v_ineligible;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTERVAL, INTEGER, INTEGER, DOUBLE PRECISION, UUID[]) IS
'1476 (#3201): 1300''s position ask walk, adding p_suppress_recheck_stamp_origins so batches dropped past an unanswerable origin''s ordinary budget do not bump recorded_at without sending. 1531 (#3220): its first call with a bound corrects 1476''s escalation backfill to that bound, once.';
