-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1481_IntegrityPinAgeAndSealStopPruning.sql
-- Date: 2026-12-18
-- Description: Tracks when each integrity pair's pin was first seen (#3190) and prunes resolved rows from
--              wh_integrity_seal_stops when the seal advances past stop_from (#3209).
--
--              1. wh_integrity_seal_stops (altered): adds pinned_since TIMESTAMPTZ NULL and allows NULL stop
--                 columns (reason, stop_from, stop_until, recorded_at) so one row per origin holds either a
--                 standing seal stop, a standing pin timestamp, or both.
--              2. _wh_prune_resolved_seal_stop_on_seal / trg_integrity_seals_prune_stops (new): when an origin's
--                 seal advances past stop_from (via wh_integrity_advance_seal or direct update), clears the stop
--                 columns if pinned_since stands, or deletes the row when no pin stands.
--              3. wh_integrity_sync_seal_pins (new): records pinned_since = p_now when an audited origin is first
--                 seen pinned (unhealable or exhausted at or above the seal), preserves the existing pinned_since
--                 while pinned, clears pinned_since when the pin clears, and deletes empty rows.
--              4. wh_integrity_health_findings & wh_integrity_health_report (updated): surface pinned_since and
--                 pin_age_seconds from the same canonical findings reading, with no second computation.
--
-- Reversal: reversible (1481_IntegrityPinAgeAndSealStopPruning.down.sql restores 1420's functions and table shape).
-- Dependencies: 1420 (wh_integrity_seal_stops, wh_integrity_health_findings, wh_integrity_health_report),
--               090 (wh_integrity_ledger), 460 (wh_integrity_seals), 560 (wh_integrity_known_origins)
-- Objects: wh_integrity_seal_stops, _wh_prune_resolved_seal_stop_on_seal, trg_integrity_seals_prune_stops,
--          wh_integrity_sync_seal_pins, wh_integrity_health_findings, wh_integrity_health_report
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_seal_stops
  ALTER COLUMN reason DROP NOT NULL,
  ALTER COLUMN stop_from DROP NOT NULL,
  ALTER COLUMN stop_until DROP NOT NULL,
  ALTER COLUMN recorded_at DROP NOT NULL,
  ADD COLUMN IF NOT EXISTS pinned_since TIMESTAMPTZ NULL;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_seal_stops.pinned_since IS
  '1481 (#3190): when a pin (unhealable or exhausted discrepancy at or above the seal) for this origin was first seen; NULL when not pinned.';

-- One-time cleanup (#3209): prune pre-existing stop rows already passed by their origin's seal.
DELETE FROM __SCHEMA__.wh_integrity_seal_stops st
USING __SCHEMA__.wh_integrity_seals s
WHERE st.origin_service_id = s.origin_service_id
  AND st.stop_from IS NOT NULL
  AND st.stop_from < s.sealed_through
  AND st.pinned_since IS NULL;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_prune_resolved_seal_stop_on_seal');

-- Prunes or clears resolved stop columns in wh_integrity_seal_stops whenever an origin's seal advances past stop_from.
-- <docs>resilience/stream-integrity#integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:SealStops_ArePruned_WhenSealAdvancesPastStopFromAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:SealStops_PrunesStopOnly_KeepingPinnedSince_WhilePinStandsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_prune_resolved_seal_stop_on_seal() RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
  UPDATE __SCHEMA__.wh_integrity_seal_stops st
  SET reason = NULL, stop_from = NULL, stop_until = NULL, recorded_at = NULL
  WHERE st.origin_service_id = NEW.origin_service_id
    AND st.stop_from IS NOT NULL
    AND st.stop_from < NEW.sealed_through
    AND st.pinned_since IS NOT NULL;

  DELETE FROM __SCHEMA__.wh_integrity_seal_stops st
  WHERE st.origin_service_id = NEW.origin_service_id
    AND ((st.stop_from IS NOT NULL AND st.stop_from < NEW.sealed_through) OR st.reason IS NULL)
    AND st.pinned_since IS NULL;

  RETURN NEW;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_prune_resolved_seal_stop_on_seal() IS
  'Internal (#3209, #3190): prunes resolved wh_integrity_seal_stops rows when sealed_through advances past stop_from, preserving pinned_since if a pin still stands.';

DROP TRIGGER IF EXISTS trg_integrity_seals_prune_stops ON __SCHEMA__.wh_integrity_seals;
CREATE TRIGGER trg_integrity_seals_prune_stops
  AFTER INSERT OR UPDATE OF sealed_through ON __SCHEMA__.wh_integrity_seals
  FOR EACH ROW
  EXECUTE FUNCTION __SCHEMA__._wh_prune_resolved_seal_stop_on_seal();

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_sync_seal_pins');

-- Records pinned_since = p_now for every audited origin newly pinned (unhealable or exhausted at or above the seal),
-- preserves existing pinned_since timestamps, clears pinned_since when a pin clears, and prunes empty or resolved rows.
-- <docs>resilience/stream-integrity#integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:PinAge_IsRecordedWhenFirstSeen_KeptAcrossTicks_AndClearedWhenPinClearsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:SealStops_PrunesStopOnly_KeepingPinnedSince_WhilePinStandsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_sync_seal_pins(
  p_max_attempts INTEGER,
  p_now          TIMESTAMPTZ
) RETURNS VOID
LANGUAGE plpgsql
VOLATILE
AS $$
DECLARE
  v_pinned UUID[];
BEGIN
  WITH audited AS (
    SELECT s.origin_service_id AS origin, s.sealed_through
    FROM __SCHEMA__.wh_integrity_seals s
    JOIN __SCHEMA__.wh_integrity_known_origins k
      ON k.origin_service_id = s.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
  )
  SELECT COALESCE(array_agg(DISTINCT l.origin_service_id), ARRAY[]::UUID[])
  INTO v_pinned
  FROM __SCHEMA__.wh_integrity_ledger l
  JOIN audited a ON a.origin = l.origin_service_id
  WHERE (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL OR l.repair_attempts >= p_max_attempts
         OR l.given_up_rearms > 0)
    AND (l.window_until IS NULL OR l.window_until >= a.sealed_through);

  INSERT INTO __SCHEMA__.wh_integrity_seal_stops AS st (origin_service_id, pinned_since)
  SELECT p_origin, p_now
  FROM unnest(v_pinned) AS p_origin
  ON CONFLICT (origin_service_id) DO UPDATE SET
    pinned_since = COALESCE(st.pinned_since, EXCLUDED.pinned_since);

  UPDATE __SCHEMA__.wh_integrity_seal_stops st
  SET pinned_since = NULL
  WHERE st.pinned_since IS NOT NULL
    AND NOT (st.origin_service_id = ANY(v_pinned));

  UPDATE __SCHEMA__.wh_integrity_seal_stops st
  SET reason = NULL, stop_from = NULL, stop_until = NULL, recorded_at = NULL
  FROM __SCHEMA__.wh_integrity_seals s
  WHERE st.origin_service_id = s.origin_service_id
    AND st.stop_from IS NOT NULL
    AND st.stop_from < s.sealed_through
    AND st.pinned_since IS NOT NULL;

  DELETE FROM __SCHEMA__.wh_integrity_seal_stops st
  WHERE st.pinned_since IS NULL
    AND (st.stop_from IS NULL
         OR EXISTS (
           SELECT 1 FROM __SCHEMA__.wh_integrity_seals s
           WHERE s.origin_service_id = st.origin_service_id
             AND st.stop_from < s.sealed_through));
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_sync_seal_pins(INTEGER, TIMESTAMPTZ) IS
  '1481 (#3190, #3209): records pinned_since when each origin''s pin is first seen, clears it when the pin clears, and prunes resolved wh_integrity_seal_stops rows.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_health_findings');

-- 1475's definition extended with pinned_since and pin_age_seconds from wh_integrity_seal_stops while the pin stands.
-- <docs>resilience/stream-integrity#integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Findings_CountTheDiscrepanciesRepairGaveUpOn_AtOrAboveTheSeal_ByState_OfEachAuditedOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Findings_StateAStopOnlyWhileTheSealHasNotPassedIt_TheLaterReplacingTheEarlierAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Findings_CarryEveryFactRecorded_PerOriginAndForTheService_TheLaterReplacingTheEarlierAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:PinAge_IsRecordedWhenFirstSeen_KeptAcrossTicks_AndClearedWhenPinClearsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/PlacedChildChunkAndPinStabilityTests.cs:SealPins_AndHealthFindings_DoNotFlicker_WhenAGivenUpRowIsReArmedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_health_findings(p_max_attempts INTEGER)
RETURNS TABLE(origin_service_id UUID, origin_service_name TEXT, sealed_through BIGINT, unhealable_buckets BIGINT,
              exhausted_buckets BIGINT, stop_reason TEXT, fact_names TEXT[], fact_values BIGINT[],
              fact_recorded_at TIMESTAMPTZ[], pinned_since TIMESTAMPTZ, pin_age_seconds DOUBLE PRECISION)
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
    WHERE (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL OR l.repair_attempts >= p_max_attempts
           OR l.given_up_rearms > 0)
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
  SELECT x.origin, x.origin_name, x.sealed_through, x.unhealable, x.exhausted, x.stop_reason, x.names, x.vals, x.ats,
         x.pinned_since,
         CASE WHEN x.pinned_since IS NOT NULL
              THEN GREATEST(0, EXTRACT(EPOCH FROM (NOW() - x.pinned_since)))::DOUBLE PRECISION END
  FROM (
    SELECT a.origin, a.origin_name, a.sealed_through, COALESCE(p.unhealable, 0) AS unhealable,
           COALESCE(p.exhausted, 0) AS exhausted,
           CASE WHEN st.stop_from >= a.sealed_through THEN st.reason END AS stop_reason,
           COALESCE(f.names, '{}'::TEXT[]) AS names, COALESCE(f.vals, '{}'::BIGINT[]) AS vals,
           COALESCE(f.ats, '{}'::TIMESTAMPTZ[]) AS ats,
           CASE WHEN COALESCE(p.unhealable, 0) + COALESCE(p.exhausted, 0) > 0 THEN st.pinned_since END AS pinned_since
    FROM audited a
    LEFT JOIN pins p ON p.origin = a.origin
    LEFT JOIN __SCHEMA__.wh_integrity_seal_stops st ON st.origin_service_id = a.origin
    LEFT JOIN facts f ON f.origin = a.origin
    UNION ALL
    SELECT f.origin, '', NULL::BIGINT, 0::BIGINT, 0::BIGINT, NULL::TEXT, f.names, f.vals, f.ats, NULL::TIMESTAMPTZ
    FROM facts f
    WHERE f.origin = __EMPTY_UUID__::uuid
  ) x
  ORDER BY x.origin;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_health_findings(INTEGER) IS
  '1420 (#3164), 1481 (#3190): per audited origin, the discrepancies repair gave up on at or above the seal by state, the stop while it stands, the facts recorded, and pinned_since / pin_age_seconds while pinned; then the service''s facts under the empty id. Reads only.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_health_report');

-- 1420's definition extended with pinned_since and pin_age_seconds from wh_integrity_health_findings.
-- <docs>resilience/stream-integrity#integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Report_StatesEachPairsSealLagAndFindings_AndWhyItIsNotHealthy_InTheReportsOwnOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:Report_ReasonAgreesWithTheLogsRule_ForEveryPairAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_health_report(p_max_attempts INTEGER, p_cap INTEGER)
RETURNS TABLE(origin_service_id UUID, origin_service_name TEXT, healthy BOOLEAN, reason TEXT, sealed_through BIGINT,
              latest_commit_sequence BIGINT, unverified_sequences BIGINT, unhealable_buckets BIGINT, exhausted_buckets BIGINT,
              stop_reason TEXT, unplaced_held_events BIGINT, awaiting_operator BIGINT, streams_held BIGINT,
              streams_held_capped BOOLEAN, facts JSONB, pinned_since TIMESTAMPTZ, pin_age_seconds DOUBLE PRECISION)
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
           h.pinned_since, h.pin_age_seconds,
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
         j.doc,
         CASE WHEN j.is_service THEN NULL ELSE j.pinned_since END,
         CASE WHEN j.is_service THEN NULL ELSE j.pin_age_seconds END
  FROM judged j
  ORDER BY j.is_service ASC, j.why IS NULL ASC, j.origin ASC;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_health_report(INTEGER, INTEGER) IS
  '1420 (#3164), 1481 (#3190): the integrity health report for an operator: per audited origin, where its seal stands against the origin''s last checkpoint, the unverified lag, why it stops, the pin age while pinned, the held events, the streams its seal holds (up to p_cap), the facts, and whether it is healthy; the service''s facts last. Reads only; bounded by origins.';
