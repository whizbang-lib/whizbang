-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 811_ATypeLaneIsAskedForTheWindowItIsShortIn.sql
-- Date: 2026-12-01
-- Description: A type-lane repair record repair gave up on is asked again for a gap in another window, and is re-checked
--              over its type's whole history so a gap that has since closed heals (#2723).
--
--              A type-lane ledger row (the empty stream: one per origin, tenant and type) holds one window. Two
--              consequences:
--
--              1. A row marked unhealable or exhausted for one window never asked again when a later comparison found
--                 its type short in another window: only a grown deficit_events re-arms a row (405), and a smaller, real
--                 gap elsewhere in the type's history is not larger than the deficit the row recorded.
--                 wh_integrity_rearm_type_lanes_for_window (new): the bulk-backfill path calls it, after its report and
--                 before its grant, with the window the comparison found short. Each named type lane repair gave up on
--                 (unhealable, exhausted, or at the attempt budget) whose recorded window differs takes that window and
--                 a fresh ladder (attempts, the marks, a pending answer, a whole-history walk), so the grant that
--                 follows asks for it. A row already holding that window, a row still being repaired and a per-stream
--                 row are left alone. It answers the rows re-armed and the unhealable marks lifted (reopened, 405).
--              2. A row whose gap has since healed stayed unhealable or exhausted. Its heal needs a type-level proof
--                 from an uncapped window at or below the seal, and these same rows hold the seal (797), so neither
--                 moved. wh_integrity_claim_type_lane_recheck (new): the idle ledger re-check claims such rows (the
--                 per-stream claim, 348 to 404, never claims a type lane), at most once per re-check interval, and asks
--                 the origin for each type's roll-up over its whole history. A (tenant, type) whose roll-up matches is
--                 healed by the comparison's existing whole-history heal (#2207), whatever the seal and the other types.
--
--              Cost: the re-arm reads and writes only the type lanes a bulk-sized deficit names, by primary key. The
--              claim reads the origin's type lanes (the ledger is capped, 090) once per re-check tick and writes only the
--              rows it claims.
--
--              Number 811: 810 is #2722's, on the same branch.
--
-- Reversal: reversible (both functions are dropped; rows already re-armed or healed stay so)
-- Dependencies: 090 (wh_integrity_ledger), 097 (window_from, window_until), 249 (unhealable_at), 320 (exhausted_at,
--               answer_pending_until, answered_at), 348 (rechecked_at), 405 (the reopened accounting), 793 (walk_after,
--               walk_request_id), 797 (the rows that hold the seal)
-- Objects: wh_integrity_rearm_type_lanes_for_window, wh_integrity_claim_type_lane_recheck
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_rearm_type_lanes_for_window: a type lane repair gave up on is asked for the window it is short in (#2723).
-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_rearm_type_lanes_for_window');

-- For each named (tenant, type), its type-lane row (the empty stream) of the origin that repair gave up on (unhealable,
-- exhausted, or at p_max_attempts) and whose recorded window is not [p_window_from (NULL: 0), p_window_until]: records
-- that window and resets the ladder (attempts, last repair, the unhealable and exhausted marks, a pending or recorded
-- answer, a whole-history walk), so the next grant asks for it. The rows are locked in primary key order. Answers the
-- rows re-armed and, of those, the unhealable marks lifted (a bucket reopened, 405).
-- <docs>resilience/stream-integrity#a-type-lane-is-asked-for-the-window-it-is-short-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRearmSqlTests.cs:Rearm_AnExhaustedTypeLaneShortInAnotherWindow_TakesThatWindow_AndIsGrantedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRearmSqlTests.cs:Rearm_AnUnhealableTypeLaneShortInAnotherWindow_IsReopenedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRearmSqlTests.cs:Rearm_InTheWindowTheRowAlreadyHolds_LeavesItAsItIsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRearmSqlTests.cs:Rearm_LeavesARowStillBeingRepaired_APerStreamRow_AndAnotherTypeAloneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_rearm_type_lanes_for_window(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_window_from       BIGINT,
  p_window_until      BIGINT,
  p_max_attempts      INTEGER,
  p_now               TIMESTAMPTZ
) RETURNS TABLE(rearmed INTEGER, reopened INTEGER)
LANGUAGE plpgsql
AS $$
#variable_conflict use_column
DECLARE
  v_from     BIGINT := COALESCE(p_window_from, 0);
  v_rearmed  INTEGER;
  v_reopened INTEGER;
BEGIN
  WITH keys AS (
    SELECT DISTINCT COALESCE(k.tenant, '') AS tenant, k.etype
    FROM unnest(p_tenant_scopes, p_event_types) AS k(tenant, etype)
  ),
  given_up AS (
    SELECT l.tenant_scope, l.event_type, l.unhealable_at IS NOT NULL AS was_unhealable
    FROM keys k
    JOIN __SCHEMA__.wh_integrity_ledger l
      ON l.origin_service_id = p_origin_service_id AND l.tenant_scope = k.tenant AND l.event_type = k.etype
     AND l.stream_id = __EMPTY_UUID__::uuid
    WHERE (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL OR l.repair_attempts >= p_max_attempts)
      AND (l.window_from IS DISTINCT FROM v_from OR l.window_until IS DISTINCT FROM p_window_until)
    ORDER BY l.tenant_scope, l.event_type
    FOR UPDATE OF l
  ),
  armed AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET window_from          = v_from,
        window_until         = p_window_until,
        repair_attempts      = 0,
        last_repair_at       = NULL,
        unhealable_at        = NULL,
        exhausted_at         = NULL,
        answer_pending_until = NULL,
        answered_at          = NULL,
        walk_after           = NULL,
        walk_request_id      = NULL,
        last_touched         = p_now
    FROM given_up g
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = g.tenant_scope AND l.event_type = g.event_type
      AND l.stream_id = __EMPTY_UUID__::uuid
    RETURNING g.was_unhealable
  )
  SELECT COUNT(*)::INTEGER, (COUNT(*) FILTER (WHERE r.was_unhealable))::INTEGER
  INTO v_rearmed, v_reopened
  FROM armed r;

  RETURN QUERY SELECT v_rearmed, v_reopened;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_rearm_type_lanes_for_window(UUID, TEXT[], TEXT[], BIGINT, BIGINT, INTEGER, TIMESTAMPTZ) IS
'811 (#2723): re-arms each named type lane (the empty stream) of the origin that repair gave up on (unhealable, exhausted, or at p_max_attempts) when its recorded window is not the one a comparison now finds its type short in ([COALESCE(p_window_from, 0), p_window_until]): the row takes that window and a fresh ladder (attempts, marks, pending and recorded answer, whole-history walk). Answers the rows re-armed and the unhealable marks lifted (reopened).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_claim_type_lane_recheck: the type lanes repair gave up on, for the idle re-check (#2723).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_type_lane_recheck');

-- Claims up to p_limit type-lane rows (the empty stream) of the given origins that repair gave up on (unhealable,
-- exhausted, or at p_max_attempts) and were not re-checked since p_rechecked_before, least recently re-checked first, and
-- stamps each re-checked at p_now. SKIP LOCKED keeps two claimers disjoint.
-- <docs>resilience/stream-integrity#a-type-lane-repair-gave-up-on-is-rechecked-over-the-whole-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRearmSqlTests.cs:ClaimTypeLaneRecheck_ClaimsTheTypeLanesRepairGaveUpOn_OncePerIntervalAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_claim_type_lane_recheck(
  p_origin_ids        UUID[],
  p_rechecked_before  TIMESTAMPTZ,
  p_max_attempts      INTEGER,
  p_now               TIMESTAMPTZ,
  p_limit             INTEGER
) RETURNS TABLE (
  origin_service_id UUID,
  tenant_scope      TEXT,
  event_type        TEXT
)
LANGUAGE plpgsql
AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  WITH given_up AS (
    SELECT l.origin_service_id, l.tenant_scope, l.event_type
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = ANY(p_origin_ids)
      AND l.stream_id = __EMPTY_UUID__::uuid
      AND (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL OR l.repair_attempts >= p_max_attempts)
      AND (l.rechecked_at IS NULL OR l.rechecked_at < p_rechecked_before)
    ORDER BY l.rechecked_at ASC NULLS FIRST, l.first_seen_at ASC
    LIMIT p_limit
    FOR UPDATE SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET rechecked_at = p_now
  FROM given_up g
  WHERE l.origin_service_id = g.origin_service_id
    AND l.tenant_scope = g.tenant_scope
    AND l.event_type = g.event_type
    AND l.stream_id = __EMPTY_UUID__::uuid
  RETURNING l.origin_service_id, l.tenant_scope, l.event_type;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_claim_type_lane_recheck(UUID[], TIMESTAMPTZ, INTEGER, TIMESTAMPTZ, INTEGER) IS
'811 (#2723): claims up to p_limit type lanes (the empty stream) of the origins that repair gave up on (unhealable, exhausted, or at p_max_attempts) and were not re-checked since p_rechecked_before, least recently re-checked first, stamping rechecked_at; the idle re-check asks each one''s origin for its type''s roll-up over the whole history.';
