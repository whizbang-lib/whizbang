-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 796_ASealRepairGaveUpOnIsNamed.sql
-- Date: 2026-11-29
-- Description: The streams each origin's seal holds are counted, and an origin whose seal a discrepancy repair gave up on
--              pins is named (#2667).
--
--              An origin's seal advances only when the whole window above it matches the origin. A ledger row repair
--              gave up on (unhealable, or exhausted: exhausted_at, or its repair budget spent) at or above the seal never
--              will match, so the seal stays where it is, and the "cut waits for seal" gate holds from archiving every
--              stream holding that origin's events above it. Nothing reported it.
--
--              1. wh_integrity_cuts_held_by_origin (new): per origin with a seal, the streams the record (795) names it
--                 as holding, each count reading at most p_cap + 1 entries of idx_integrity_cuts_awaiting_seal_origin.
--                 Origins holding none are left out. The maintainer duty's holder reads it with the per-task count
--                 (whizbang.maintenance.eligible_not_yet_deleted_by_origin).
--              2. wh_integrity_seal_pins (new): per audited origin (a known origin with a request address, 560) whose
--                 seal such a row pins, the lowest of them by position (a row compared over the whole history first),
--                 how many there are, and the streams its seal holds. SealPinReportStep warns once per origin.
--
--              Cost: one row per origin with a seal (bounded by origins) and bounded index reads for the counts; the
--              pins read the ledger rows repair gave up on, a pass the backlog read (405) already makes every tick over
--              the same bounded ledger. Both are read once per maintenance tick by one instance. No index: the pins'
--              filter is the backlog's, over a ledger 090 caps.
--
--              Number 796: 795 is #2666 in the same change.
--
-- Reversal: reversible (the functions go; they store nothing)
-- Dependencies: 090 (wh_integrity_ledger), 097 (window_from, window_until), 249 (unhealable_at), 320 (exhausted_at), 460
--               (wh_integrity_seals), 560 (wh_integrity_known_origins request_topic), 795 (origin_service_id on
--               wh_integrity_cuts_awaiting_seal, idx_integrity_cuts_awaiting_seal_origin)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_cuts_held_by_origin');

-- Per origin with a seal, the streams wh_integrity_cuts_awaiting_seal names it as holding, counted up to p_cap + 1 (a
-- count above p_cap reads as at least p_cap). Origins holding none are left out.
-- <docs>resilience/stream-integrity#integrity-instruments</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsAwaitingSealSqlTests.cs:TheReading_CountsTheStreamsEachOriginsSealHolds_UpToTheCap_AndAStreamNoOriginHoldsUnderNoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinReportSqlTests.cs:Pins_NameTheLowestDiscrepancyRepairGaveUpOn_AtOrAboveTheSeal_OfEachAuditedOriginAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_cuts_held_by_origin(p_cap INTEGER)
RETURNS TABLE(held_origin_service_id UUID, held BIGINT)
LANGUAGE sql
STABLE
AS $$
  SELECT s.origin_service_id, x.n
  FROM __SCHEMA__.wh_integrity_seals s
  CROSS JOIN LATERAL (
    SELECT COUNT(*)::BIGINT AS n
    FROM (
      SELECT 1 FROM __SCHEMA__.wh_integrity_cuts_awaiting_seal c
      WHERE c.origin_service_id = s.origin_service_id
      LIMIT GREATEST(p_cap, 1)::BIGINT + 1) y) x
  WHERE x.n > 0
  ORDER BY s.origin_service_id;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_cuts_held_by_origin(INTEGER) IS
  '796 (#2667): per origin with a seal, the streams its seal holds from a cut, counted up to p_cap + 1; origins holding '
  'none left out. Reads only.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_seal_pins');

-- Per audited origin whose seal a discrepancy repair gave up on pins: a ledger row unhealable, exhausted, or at
-- p_max_attempts, at or above the seal (its window reaching the seal, or no window: compared over the whole history).
-- One row per origin: its name (its id when no checkpoint named it), the seal, the lowest such row (no window first,
-- then by the window's floor) with its tenant, type, window and state, how many such rows there are, and the streams its
-- seal holds, counted up to p_cap (held_capped: at least that many).
-- <docs>resilience/stream-integrity#a-seal-repair-gave-up-on</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinReportSqlTests.cs:Pins_NameTheLowestDiscrepancyRepairGaveUpOn_AtOrAboveTheSeal_OfEachAuditedOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinReportSqlTests.cs:Step_WarnsOncePerPinnedOrigin_NotPerStreamOrRun_AndAgainOnlyOnceThePinClearedAndReturnedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinReportSqlTests.cs:Step_WithNoIntegrityOptions_CountsTheDefaultRepairBudget_AndFromServicesUsesTheHostsMemoryAsync</tests>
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
  '796 (#2667): per audited origin whose seal a discrepancy repair gave up on (unhealable or exhausted, at or above the '
  'seal) pins, the lowest such discrepancy, how many there are, and the streams the seal holds, counted up to p_cap. '
  'Reads only.';
