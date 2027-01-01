-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1420_IntegrityStatesItsHealth.sql
-- Date: 2026-12-16
-- Description: Integrity states its health, in the logs and to an operator who reads SQL (#3164).
--
--              Whether a service's data is verified was visible only through metrics and a scattering of log lines: a
--              seal-pin warning logged once per origin, a seal that cannot advance logged at Information, coverage gaps one
--              line per stream with no total, and nothing at all for the healthy case. The maintenance tick of the instance
--              holding the maintainer duty now reads the findings below each tick, publishes them to gauges, and logs a
--              report built from the gauges' readings (IntegrityHealthLog).
--
--              1. wh_integrity_seal_stops (new): per origin, why the audit last found its seal cannot advance, at which
--                 range: inside one of the origin's sealed epochs (sealed_epoch, #2927) or at events held without the
--                 origin's position that could not be placed (held_events, #3014). Written by the manifest receptor where
--                 it logs the same finding; one row per origin, the later replacing the earlier. A stop is stated only
--                 while the seal has not passed its first position, so a seal that advanced makes it stale on its own.
--              2. wh_integrity_health_facts (new): named counts of something that needs an operator's attention, per
--                 origin or (the empty id) for the whole service, the later replacing the earlier. The extension point for
--                 additional health facts: whatever finds something records it here under a name, and the findings, the
--                 report, the gauge and the log state it with no change of their own. The audit records the coverage-gap
--                 streams its last coverage walk found (coverage_gap_streams), one page of the walk, never a full walk.
--              3. wh_integrity_health_findings (new): per audited origin (a seal and a request address, as
--                 wh_integrity_seal_pins), the discrepancies repair gave up on at or above the seal by state, the stop while
--                 it stands, and the facts; then one row for the service's own facts (the empty id) when it has any. What
--                 the maintenance tick reads.
--              4. wh_integrity_health_report (new): the same report for an operator, read-only: each pair's findings with
--                 where its seal stands against the origin's last checkpoint, the unverified lag, the held events (from
--                 wh_origin_positions_unfilled and wh_origin_positions_awaiting_operator, the gauges' own functions), the
--                 streams its seal holds from a cut (wh_integrity_cuts_held_by_origin, counted up to p_cap), and whether it
--                 is healthy and why not. Bounded: one row per audited origin, and one for the service.
--
--              Cost: the findings read the seals and known origins (one row per origin), the ledger rows repair gave up on
--              (the filter wh_integrity_seal_pins already reads every tick, over a ledger 090 caps), and two small tables
--              keyed by origin. No coverage walk: the coverage gaps are what the audit's last walk recorded. Read once per
--              maintenance tick, by one instance. Each write is one upsert of a small table, made where the finding is
--              made (an audit answer, an audit cycle), never on a claim, inbox, outbox or emit path.
--
-- Reversal: reversible (the down file drops the functions and the two tables; what they recorded is gone, and a version
--           before 1420 never reads it)
-- Dependencies: 090 (wh_integrity_ledger), 097 (window_until), 249 (unhealable_at), 320 (exhausted_at), 460
--               (wh_integrity_seals), 407 (wh_integrity_known_origins last_commit_sequence), 560
--               (wh_integrity_known_origins request_topic), 796
--               (wh_integrity_cuts_held_by_origin), 801 (wh_origin_positions_unfilled), 1210
--               (wh_origin_positions_awaiting_operator)
-- Objects: wh_integrity_seal_stops, wh_integrity_health_facts, wh_integrity_record_seal_stop, wh_integrity_record_health_fact, wh_integrity_health_findings, wh_integrity_health_report
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_integrity_seal_stops (
  origin_service_id UUID        NOT NULL PRIMARY KEY,
  reason            TEXT        NOT NULL,   -- sealed_epoch | held_events
  stop_from         BIGINT      NOT NULL,   -- the first position the seal cannot pass
  stop_until        BIGINT      NOT NULL,   -- the exclusive end of the range the audit could not decide
  recorded_at       TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_integrity_seal_stops IS
  '1420 (#3164): per origin, why the audit last found its seal cannot advance (sealed_epoch | held_events) and where; stated by the health report while the seal has not passed stop_from.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_integrity_health_facts (
  origin_service_id UUID        NOT NULL,   -- the empty id: the whole service
  fact              TEXT        NOT NULL,
  value             BIGINT      NOT NULL,
  recorded_at       TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (origin_service_id, fact)
);

COMMENT ON TABLE __SCHEMA__.wh_integrity_health_facts IS
  '1420 (#3164): named counts of something that needs an operator''s attention, per origin or (the empty id) for the service, the later replacing the earlier; the health report''s extension point.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_seal_stop');

-- Keeps why the origin's seal stops and where, one row per origin, the later replacing the earlier.
-- <docs>resilience/stream-integrity#integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Findings_StateAStopOnlyWhileTheSealHasNotPassedIt_TheLaterReplacingTheEarlierAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_seal_stop(
  p_origin UUID, p_reason TEXT, p_from BIGINT, p_until BIGINT, p_at TIMESTAMPTZ)
RETURNS VOID AS $$
  INSERT INTO __SCHEMA__.wh_integrity_seal_stops AS st (origin_service_id, reason, stop_from, stop_until, recorded_at)
  VALUES (p_origin, p_reason, p_from, p_until, p_at)
  ON CONFLICT (origin_service_id) DO UPDATE SET
    reason = EXCLUDED.reason, stop_from = EXCLUDED.stop_from, stop_until = EXCLUDED.stop_until, recorded_at = EXCLUDED.recorded_at;
$$ LANGUAGE sql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_seal_stop(UUID, TEXT, BIGINT, BIGINT, TIMESTAMPTZ) IS
  '1420 (#3164): keeps why the origin''s seal stops (sealed_epoch | held_events) and where, one row per origin.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_health_fact');

-- Keeps a named count for the origin (the empty id: the service), the later replacing the earlier.
-- <docs>resilience/stream-integrity#health-facts</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Findings_CarryEveryFactRecorded_PerOriginAndForTheService_TheLaterReplacingTheEarlierAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_health_fact(p_origin UUID, p_fact TEXT, p_value BIGINT, p_at TIMESTAMPTZ)
RETURNS VOID AS $$
  INSERT INTO __SCHEMA__.wh_integrity_health_facts AS f (origin_service_id, fact, value, recorded_at)
  VALUES (p_origin, p_fact, p_value, p_at)
  ON CONFLICT (origin_service_id, fact) DO UPDATE SET value = EXCLUDED.value, recorded_at = EXCLUDED.recorded_at;
$$ LANGUAGE sql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_health_fact(UUID, TEXT, BIGINT, TIMESTAMPTZ) IS
  '1420 (#3164): keeps a named count of something that needs attention for the origin (the empty id: the service), the later replacing the earlier.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_health_findings');

-- Per audited origin (a seal and a request address), the discrepancies repair gave up on at or above the seal by state
-- (unhealable, else exhausted: exhausted_at or p_max_attempts spent), the stop the audit recorded while the seal has not
-- passed it, and the facts recorded for the origin, in name order; then the service's own facts under the empty id, when
-- it has any. Reads only.
-- <docs>resilience/stream-integrity#integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Findings_CountTheDiscrepanciesRepairGaveUpOn_AtOrAboveTheSeal_ByState_OfEachAuditedOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Findings_StateAStopOnlyWhileTheSealHasNotPassedIt_TheLaterReplacingTheEarlierAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Findings_CarryEveryFactRecorded_PerOriginAndForTheService_TheLaterReplacingTheEarlierAsync</tests>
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

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_health_report');

-- The integrity health report for an operator: one row per audited origin, the service's own facts last. Each pair's
-- findings (wh_integrity_health_findings) with where its seal stands against the origin's last checkpoint, the unverified
-- lag (the verified_percent formula: latest - min(max(sealed_through - 1, 0), latest)), the held events (the gauges' own
-- functions), the streams its seal holds from a cut (counted up to p_cap; capped: at least that many), and whether it is
-- healthy and, if not, the first reason: pinned, the stop, awaiting_operator, then the first fact above zero by name.
-- Read-only and bounded: no coverage walk (the coverage gaps are the audit's last recorded count).
-- <docs>resilience/stream-integrity#integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Report_StatesEachPairsSealLagAndFindings_AndWhyItIsNotHealthy_InTheReportsOwnOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Report_ReasonAgreesWithTheLogsRule_ForEveryPairAsync</tests>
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
