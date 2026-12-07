-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 997_AnAnsweredTypeLaneIsRechecked.sql (#2905): restores 881's type-lane re-check claim, which
-- claims only the type lanes repair gave up on.
-- Objects: wh_integrity_claim_type_lane_recheck_rearming
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- wh_integrity_claim_type_lane_recheck_rearming: 881's definition, restored verbatim.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_type_lane_recheck_rearming');

-- Claims up to p_limit type-lane rows (the empty stream) of the given origins that repair gave up on and were not
-- re-checked since p_rechecked_before, exactly as 856's wh_integrity_claim_type_lane_recheck does, stamping each
-- re-checked at p_now. A claimed row whose back-off has passed (_wh_integrity_rearm_due) also takes a fresh ladder in the
-- same UPDATE, keeping the window it holds, so the grant that follows asks for that window again (rearmed; reopened says
-- an unhealable mark was lifted).
-- <docs>resilience/stream-integrity#a-type-lane-repair-gave-up-on-is-rechecked-over-the-whole-history</docs>
-- <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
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
      AND __SCHEMA__._wh_integrity_gave_up(l.unhealable_at, l.exhausted_at, l.repair_attempts, p_max_attempts)
      AND (l.rechecked_at IS NULL OR l.rechecked_at < p_rechecked_before)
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
'881 (#2742): claims type lanes repair gave up on for the idle re-check exactly as 856''s wh_integrity_claim_type_lane_recheck does, and gives each one whose back-off has passed a fresh ladder in the same UPDATE, keeping its window (rearmed; reopened when an unhealable mark was lifted).';
