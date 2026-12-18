-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1481_IntegrityPinAgeAndSealStopPruning.sql (#3190, #3209): restores 1420's
-- wh_integrity_health_report, wh_integrity_health_findings, and wh_integrity_seal_stops shape, and drops
-- wh_integrity_sync_seal_pins and trg_integrity_seals_prune_stops.
-- Objects: wh_integrity_health_report, wh_integrity_health_findings, wh_integrity_sync_seal_pins,
--          trg_integrity_seals_prune_stops, _wh_prune_resolved_seal_stop_on_seal, wh_integrity_seal_stops

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_health_report');

-- 1420's definition restored verbatim.
-- <docs>resilience/stream-integrity#integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Report_StatesEachPairsSealLagAndFindings_AndWhyItIsNotHealthy_InTheReportsOwnOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_health_report(p_max_attempts INTEGER, p_cap INTEGER)
RETURNS TABLE(origin_service_id UUID, origin_service_name TEXT, healthy BOOLEAN, reason TEXT, sealed_through BIGINT,
              latest_commit_sequence BIGINT, unverified_sequences BIGINT, unhealable_buckets BIGINT, exhausted_buckets BIGINT,
              stop_reason TEXT, unplaced_held_events BIGINT, awaiting_operator BIGINT, streams_held BIGINT,
              streams_held_capped BOOLEAN, facts JSONB)
LANGUAGE sql
STABLE
AS $$
  WITH findings AS (
    SELECT * FROM __SCHEMA__.wh_integrity_health_findings(p_max_attempts)
  ),
  facts AS (
    SELECT h.origin_service_id AS origin,
           (SELECT x.n FROM unnest(h.fact_names, h.fact_values) AS x(n, v) WHERE x.v > 0 ORDER BY x.n COLLATE "C" LIMIT 1) AS first_above_zero,
           (SELECT COALESCE(jsonb_object_agg(x.n, x.v), '{}'::jsonb) FROM unnest(h.fact_names, h.fact_values) AS x(n, v)) AS doc
    FROM findings h
  ),
  unplaced AS (SELECT u.origin_service_id AS origin, u.unfilled FROM __SCHEMA__.wh_origin_positions_unfilled() u),
  awaiting AS (SELECT w.origin_service_id AS origin, w.awaiting FROM __SCHEMA__.wh_origin_positions_awaiting_operator() w),
  held AS (SELECT c.held_origin_service_id AS origin, c.held FROM __SCHEMA__.wh_integrity_cuts_held_by_origin(p_cap) c),
  rows AS (
    SELECT h.origin_service_id AS origin, h.origin_service_name AS origin_name, h.sealed_through,
           k.last_commit_sequence AS latest, h.unhealable_buckets, h.exhausted_buckets, h.stop_reason,
           COALESCE(u.unfilled, 0) AS unplaced, COALESCE(w.awaiting, 0) AS awaiting, hd.held, fa.first_above_zero, fa.doc,
           h.origin_service_id = __EMPTY_UUID__::uuid AS is_service
    FROM findings h
    JOIN facts fa ON fa.origin = h.origin_service_id
    LEFT JOIN __SCHEMA__.wh_integrity_known_origins k ON k.origin_service_id = h.origin_service_id
    LEFT JOIN unplaced u ON u.origin = h.origin_service_id
    LEFT JOIN awaiting w ON w.origin = h.origin_service_id
    LEFT JOIN held hd ON hd.origin = h.origin_service_id
  ),
  judged AS (
    SELECT r.*,
           CASE WHEN r.is_service THEN r.first_above_zero
                WHEN r.unhealable_buckets + r.exhausted_buckets > 0 THEN 'pinned'
                WHEN r.stop_reason IS NOT NULL THEN r.stop_reason
                WHEN r.awaiting > 0 THEN 'awaiting_operator'
                ELSE r.first_above_zero END AS why
    FROM rows r
  )
  SELECT j.origin, j.origin_name, j.why IS NULL, j.why,
         CASE WHEN j.is_service THEN NULL ELSE j.sealed_through END,
         CASE WHEN j.is_service THEN NULL ELSE j.latest END,
         CASE WHEN j.is_service OR j.latest IS NULL THEN NULL
              ELSE GREATEST(j.latest, 0) - LEAST(GREATEST(j.sealed_through - 1, 0), GREATEST(j.latest, 0)) END,
         j.unhealable_buckets, j.exhausted_buckets, j.stop_reason,
         CASE WHEN j.is_service THEN NULL ELSE j.unplaced END,
         CASE WHEN j.is_service THEN NULL ELSE j.awaiting END,
         CASE WHEN j.is_service THEN NULL ELSE LEAST(COALESCE(j.held, 0), GREATEST(p_cap, 1)::BIGINT) END,
         CASE WHEN j.is_service THEN NULL ELSE COALESCE(j.held, 0) > GREATEST(p_cap, 1) END,
         j.doc
  FROM judged j
  ORDER BY j.is_service ASC, j.why IS NULL ASC, j.origin ASC;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_health_report(INTEGER, INTEGER) IS
  '1420 (#3164): the integrity health report for an operator: per audited origin, where its seal stands against the origin''s last checkpoint, the unverified lag, why it stops, the held events, the streams its seal holds (up to p_cap), the facts, and whether it is healthy; the service''s facts last. Reads only; bounded by origins.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_health_findings');

-- 1420's definition restored verbatim.
-- <docs>resilience/stream-integrity#integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Findings_CountTheDiscrepanciesRepairGaveUpOn_AtOrAboveTheSeal_ByState_OfEachAuditedOriginAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_health_findings(p_max_attempts INTEGER)
RETURNS TABLE(origin_service_id UUID, origin_service_name TEXT, sealed_through BIGINT, unhealable_buckets BIGINT,
              exhausted_buckets BIGINT, stop_reason TEXT, fact_names TEXT[], fact_values BIGINT[],
              fact_recorded_at TIMESTAMPTZ[])
LANGUAGE sql
STABLE
AS $$
  WITH audited AS (
    SELECT s.origin_service_id AS origin,
           COALESCE(NULLIF(k.origin_service_name, ''), s.origin_service_id::text) AS origin_name,
           s.sealed_through
    FROM __SCHEMA__.wh_integrity_seals s
    JOIN __SCHEMA__.wh_integrity_known_origins k
      ON k.origin_service_id = s.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
  ),
  pins AS (
    SELECT l.origin_service_id AS origin,
           COUNT(*) FILTER (WHERE l.unhealable_at IS NOT NULL)::BIGINT AS unhealable,
           COUNT(*) FILTER (WHERE l.unhealable_at IS NULL)::BIGINT AS exhausted
    FROM __SCHEMA__.wh_integrity_ledger l
    JOIN audited a ON a.origin = l.origin_service_id
    WHERE (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL OR l.repair_attempts >= p_max_attempts)
      AND (l.window_until IS NULL OR l.window_until >= a.sealed_through)
    GROUP BY l.origin_service_id
  ),
  facts AS (
    SELECT f.origin_service_id AS origin,
           array_agg(f.fact ORDER BY f.fact COLLATE "C") AS names,
           array_agg(f.value ORDER BY f.fact COLLATE "C") AS vals,
           array_agg(f.recorded_at ORDER BY f.fact COLLATE "C") AS ats
    FROM __SCHEMA__.wh_integrity_health_facts f
    GROUP BY f.origin_service_id
  )
  SELECT x.origin, x.origin_name, x.sealed_through, x.unhealable, x.exhausted, x.stop_reason, x.names, x.vals, x.ats
  FROM (
    SELECT a.origin, a.origin_name, a.sealed_through, COALESCE(p.unhealable, 0) AS unhealable,
           COALESCE(p.exhausted, 0) AS exhausted,
           CASE WHEN st.stop_from >= a.sealed_through THEN st.reason END AS stop_reason,
           COALESCE(f.names, '{}'::TEXT[]) AS names, COALESCE(f.vals, '{}'::BIGINT[]) AS vals,
           COALESCE(f.ats, '{}'::TIMESTAMPTZ[]) AS ats
    FROM audited a
    LEFT JOIN pins p ON p.origin = a.origin
    LEFT JOIN __SCHEMA__.wh_integrity_seal_stops st ON st.origin_service_id = a.origin
    LEFT JOIN facts f ON f.origin = a.origin
    UNION ALL
    SELECT f.origin, '', NULL::BIGINT, 0::BIGINT, 0::BIGINT, NULL::TEXT, f.names, f.vals, f.ats
    FROM facts f
    WHERE f.origin = __EMPTY_UUID__::uuid
  ) x
  ORDER BY x.origin;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_health_findings(INTEGER) IS
  '1420 (#3164): per audited origin, the discrepancies repair gave up on at or above the seal by state, the stop the audit recorded while it stands, and the facts recorded; then the service''s facts under the empty id. What the maintenance tick reads for the health report. Reads only.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_sync_seal_pins');

DROP TRIGGER IF EXISTS trg_integrity_seals_prune_stops ON __SCHEMA__.wh_integrity_seals;
SELECT __SCHEMA__.drop_all_overloads('_wh_prune_resolved_seal_stop_on_seal');

DELETE FROM __SCHEMA__.wh_integrity_seal_stops
WHERE reason IS NULL OR stop_from IS NULL OR stop_until IS NULL OR recorded_at IS NULL;

-- RECLAIM: not required -- wh_integrity_seal_stops holds at most one row per audited origin.
ALTER TABLE __SCHEMA__.wh_integrity_seal_stops
  DROP COLUMN IF EXISTS pinned_since,
  ALTER COLUMN reason SET NOT NULL,
  ALTER COLUMN stop_from SET NOT NULL,
  ALTER COLUMN stop_until SET NOT NULL,
  ALTER COLUMN recorded_at SET NOT NULL;
