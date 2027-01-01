-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 997_AnAnsweredTypeLaneIsRechecked.sql
-- Date: 2026-12-07
-- Description: A type lane (the ledger row per origin, tenant and type) that a repair answered is re-checked over the
--              type's whole history, so a repair that succeeded closes it (#2905).
--
--              A confirmed checkpoint gap opens the type lane through the repair grant and stamps its window with the
--              pending answer; it reports no deficit. The repair's answer stamps answered_at and nothing more. No path
--              compared the row after that: the per-stream re-check excludes type lanes, the type-lane re-check (881)
--              claimed only rows repair gave up on, the drain's type-lane branch needs a reported deficit (793), the
--              answer-time heals need no window or a window digest (798, 974), and the whole-surface heals need a window
--              from the seal to the origin's head. The healed row stayed open, kept the unhealed gauges raised, and
--              handed the attempts it had spent to the next gap of the same tenant and type, whose repair was then
--              refused once the budget ran out.
--
--              wh_integrity_claim_type_lane_recheck_rearming: 881's, copied whole with the delta, same signature (no
--              caller changes, and a release still running during a rolling deploy calls it as before). Beside a type
--              lane repair gave up on, it claims one a repair answered that awaits no other answer (answer_pending_until
--              NULL or lapsed): at once when it was answered since its last re-check, otherwise once per re-check
--              interval (p_rechecked_before), which also asks again when a comparison's answer was lost. The re-check
--              worker asks the origin for each claimed type's whole-history roll-up, and a match heals the lane through
--              _healProvenTypeLanesAsync, which removes the row, its attempts and its answer with it. Rows stuck before
--              this heal on the first re-check tick after it is applied.
--
--              The pending answer (wh_integrity_mark_answer_pending) is left as it is: it runs after every grant, so
--              resetting the attempts there would make the attempt budget endless. A new gap starts from no attempts
--              because the healed lane's row is gone.
--
--              Cost: one more condition on the claim's read of the origin's type lanes, which are one row per tenant and
--              type; at most one whole-history type ask per interval for a lane whose answer was compared and still
--              differs, until the drain or a report takes it.
--
-- Reversal: reversible (the down file restores 881's claim)
-- Dependencies: 881 (wh_integrity_claim_type_lane_recheck_rearming, copied with the delta above), 320 (answered_at,
--               answer_pending_until), 348 (rechecked_at)
-- Objects: wh_integrity_claim_type_lane_recheck_rearming
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_claim_type_lane_recheck_rearming: 881's, copied whole with the 997 delta (an answered type lane is
-- re-checked).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_type_lane_recheck_rearming');

-- 997 (#2905): and the type lanes a repair answered that await no other answer (answer_pending_until NULL or lapsed):
-- one answered since its last re-check (rechecked_at NULL or before answered_at) at once, otherwise once per interval
-- (not re-checked since p_rechecked_before), which also asks again for a comparison whose answer was lost.
-- Claims up to p_limit type-lane rows (the empty stream) of the given origins that repair gave up on and were not
-- re-checked since p_rechecked_before, exactly as 856's wh_integrity_claim_type_lane_recheck does, stamping each
-- re-checked at p_now. A claimed row whose back-off has passed (_wh_integrity_rearm_due) also takes a fresh ladder in the
-- same UPDATE, keeping the window it holds, so the grant that follows asks for that window again (rearmed; reopened says
-- an unhealable mark was lifted).
-- <docs>resilience/stream-integrity#a-type-lane-repair-gave-up-on-is-rechecked-over-the-whole-history</docs>
-- <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
-- <docs>resilience/stream-integrity#an-answered-type-lane-is-rechecked-over-the-whole-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredTypeLaneRecheckSqlTests.cs:ClaimTypeLaneRecheck_ATypeLaneACheckpointGapRepaired_IsClaimedOnceItsAnswerLandsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredTypeLaneRecheckSqlTests.cs:ClaimTypeLaneRecheck_AnAnsweredTypeLane_IsReCheckedOncePerInterval_AndANewerAnswerAtOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredTypeLaneRecheckSqlTests.cs:ClaimTypeLaneRecheck_ATypeLaneAwaitingAnAnswer_OrNeverAnswered_IsLeftAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredTypeLaneRecheckSqlTests.cs:ClaimTypeLaneRecheck_APerStreamRowAnswered_IsNotATypeLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceRepairedTypeLaneTests.cs:Recheck_ATypeLaneWhoseCheckpointGapWasRepaired_IsComparedOverTheWholeHistory_AndHealsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRearmSqlTests.cs:ClaimTypeLaneRecheck_ClaimsTheTypeLanesRepairGaveUpOn_OncePerIntervalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimTypeLaneRecheck_AGivenUpTypeLanePastItsBackOff_IsReArmed_InTheWindowItHolds_AndGrantedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimTypeLaneRecheck_AGivenUpTypeLaneInItsBackOff_IsReCheckedButNotReArmedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_claim_type_lane_recheck_rearming(
  p_origin_ids        UUID[],
  p_rechecked_before  TIMESTAMPTZ,
  p_max_attempts      INTEGER,
  p_now               TIMESTAMPTZ,
  p_limit             INTEGER,
  p_rearm_first       INTERVAL,
  p_rearm_max         INTERVAL
) RETURNS TABLE (
  origin_service_id UUID,
  tenant_scope      TEXT,
  event_type        TEXT,
  rearmed           BOOLEAN,
  reopened          BOOLEAN
)
LANGUAGE plpgsql
AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  WITH given_up AS (
    SELECT l.origin_service_id, l.tenant_scope, l.event_type,
           l.unhealable_at IS NOT NULL AS was_unhealable,
           __SCHEMA__._wh_integrity_rearm_due(
             l.unhealable_at, l.exhausted_at, l.repair_attempts, l.last_repair_at, l.answer_pending_until, l.first_seen_at,
             l.given_up_rearms, p_max_attempts, p_rearm_first, p_rearm_max, p_now) AS due
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = ANY(p_origin_ids)
      AND l.stream_id = __EMPTY_UUID__::uuid
      AND ((__SCHEMA__._wh_integrity_gave_up(l.unhealable_at, l.exhausted_at, l.repair_attempts, p_max_attempts)
            AND (l.rechecked_at IS NULL OR l.rechecked_at < p_rechecked_before))
           -- 997 (#2905): a type lane a repair answered, awaiting no other answer. A checkpoint gap opens the lane with a
           -- grant and a pending answer and reports no deficit, so neither the drain nor the per-stream re-check reaches
           -- it; compared over the type's whole history, a match heals it (_healProvenTypeLanesAsync), which removes the
           -- row and with it the attempts it spent.
           OR (l.answered_at IS NOT NULL
               AND (l.answer_pending_until IS NULL OR l.answer_pending_until <= p_now)
               AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at OR l.rechecked_at < p_rechecked_before)))
    ORDER BY l.rechecked_at ASC NULLS FIRST, l.first_seen_at ASC
    LIMIT p_limit
    FOR UPDATE SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET rechecked_at         = p_now,
      repair_attempts      = CASE WHEN g.due THEN 0 ELSE l.repair_attempts END,
      last_repair_at       = CASE WHEN g.due THEN NULL ELSE l.last_repair_at END,
      unhealable_at        = CASE WHEN g.due THEN NULL ELSE l.unhealable_at END,
      exhausted_at         = CASE WHEN g.due THEN NULL ELSE l.exhausted_at END,
      answer_pending_until = CASE WHEN g.due THEN NULL ELSE l.answer_pending_until END,
      answered_at          = CASE WHEN g.due THEN NULL ELSE l.answered_at END,
      walk_after           = CASE WHEN g.due THEN NULL ELSE l.walk_after END,
      walk_request_id      = CASE WHEN g.due THEN NULL ELSE l.walk_request_id END,
      given_up_rearms      = l.given_up_rearms + CASE WHEN g.due THEN 1 ELSE 0 END,
      last_touched         = CASE WHEN g.due THEN p_now ELSE l.last_touched END
  FROM given_up g
  WHERE l.origin_service_id = g.origin_service_id
    AND l.tenant_scope = g.tenant_scope
    AND l.event_type = g.event_type
    AND l.stream_id = __EMPTY_UUID__::uuid
  RETURNING l.origin_service_id, l.tenant_scope, l.event_type, g.due, g.due AND g.was_unhealable;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_claim_type_lane_recheck_rearming(UUID[], TIMESTAMPTZ, INTEGER, TIMESTAMPTZ, INTEGER, INTERVAL, INTERVAL) IS
'997 (#2905): also claims a type lane a repair answered that awaits no other answer: at once when it was answered since its last re-check, otherwise once per interval (p_rechecked_before). 881 (#2742): claims type lanes repair gave up on for the idle re-check exactly as 856''s wh_integrity_claim_type_lane_recheck does, and gives each one whose back-off has passed a fresh ladder in the same UPDATE, keeping its window (rearmed; reopened when an unhealable mark was lifted).';
