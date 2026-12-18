-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1475_PlacedChildrenAndGivenUpRearmsKeepTheirState.sql: restores 796's wh_integrity_seal_pins and
-- 1420's wh_integrity_health_findings verbatim.
-- Objects: wh_integrity_seal_pins, wh_integrity_health_findings
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_seal_pins');

-- 796's definition restored verbatim.
-- <docs>resilience/stream-integrity#a-seal-repair-gave-up-on</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinReportSqlTests.cs:Pins_NameTheLowestDiscrepancyRepairGaveUpOn_AtOrAboveTheSeal_OfEachAuditedOriginAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_seal_pins(p_max_attempts INTEGER, p_cap INTEGER)
RETURNS TABLE(pin_origin_service_id UUID, pin_origin_service_name TEXT, pin_sealed_through BIGINT, pin_tenant_scope TEXT,
              pin_event_type TEXT, pin_window_from BIGINT, pin_window_until BIGINT, pin_state TEXT, pinning_buckets BIGINT,
              held_streams BIGINT, held_capped BOOLEAN)
LANGUAGE sql
STABLE
AS $$
  WITH pinning AS (
    SELECT l.origin_service_id AS origin,
           COALESCE(NULLIF(k.origin_service_name, ''), l.origin_service_id::text) AS origin_name,
           s.sealed_through, l.tenant_scope, l.event_type, l.stream_id, l.window_from, l.window_until,
           CASE WHEN l.unhealable_at IS NOT NULL THEN 'unhealable' ELSE 'exhausted' END AS bucket_state
    FROM __SCHEMA__.wh_integrity_ledger l
    JOIN __SCHEMA__.wh_integrity_seals s ON s.origin_service_id = l.origin_service_id
    JOIN __SCHEMA__.wh_integrity_known_origins k
      ON k.origin_service_id = l.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
    WHERE (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL OR l.repair_attempts >= p_max_attempts)
      AND (l.window_until IS NULL OR l.window_until >= s.sealed_through)
  ),
  lowest AS (
    SELECT DISTINCT ON (p.origin) p.origin, p.origin_name, p.sealed_through, p.tenant_scope, p.event_type, p.window_from,
           p.window_until, p.bucket_state, COUNT(*) OVER (PARTITION BY p.origin) AS n
    FROM pinning p
    ORDER BY p.origin, p.window_from NULLS FIRST, p.tenant_scope, p.event_type, p.stream_id
  )
  SELECT lo.origin, lo.origin_name, lo.sealed_through, lo.tenant_scope, lo.event_type, lo.window_from, lo.window_until,
         lo.bucket_state, lo.n, LEAST(COALESCE(h.held, 0), GREATEST(p_cap, 1)::BIGINT),
         COALESCE(h.held, 0) > GREATEST(p_cap, 1)
  FROM lowest lo
  LEFT JOIN __SCHEMA__.wh_integrity_cuts_held_by_origin(p_cap) h ON h.held_origin_service_id = lo.origin
  ORDER BY lo.origin;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_seal_pins(INTEGER, INTEGER) IS
  '796 (#2667): per audited origin, the lowest-window discrepancy repair gave up on at or above the seal, with how many such discrepancies exist and how many streams the seal holds from a cut (capped). Reads only.';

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
