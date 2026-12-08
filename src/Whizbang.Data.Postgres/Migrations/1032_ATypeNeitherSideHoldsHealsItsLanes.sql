-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1032_ATypeNeitherSideHoldsHealsItsLanes.sql
-- Date: 2026-12-07
-- Description: A type the origin's whole-history re-check answer holds nothing of, and this service holds nothing of
--              either, heals its type lanes and per-stream rows (#2928).
--
--              A checkpoint counts ephemeral events (the counted rule of constants.txt) and a digest leaves them out
--              (its digest-eligible rule), so a checkpoint gap on an ephemeral type opens a type lane that no digest
--              comparison can reach: the re-check (997) asks the origin for the type's whole-history roll-up, the origin
--              holds no digest of the type and stayed silent, and the heal (#2207) only ever reached the types an answer
--              named. The lane was asked about again once per re-check interval for good.
--
--              The lane is judged by the rule both sides fold by. The origin now answers a type-level re-check even when it
--              holds no digest of a type it was asked about, naming the types it was asked (the answer is the whole
--              answer: one chunk, no window). A type it names no digest for holds nothing digest-eligible there; when this
--              service holds nothing digest-eligible of it either, both sides agree on it and its rows are closed: the
--              repair the checkpoint asked for has answered, and nothing a digest comparison counts differs.
--
--              1. wh_integrity_heal_types_absent_on_both_sides (new): removes the origin's ledger rows of p_event_types
--                 this service holds no stored digest of: a type lane when no stream of its (tenant, type) has one, a
--                 per-stream row when its stream has none (as 798's wh_integrity_heal_absent_buckets judges a stream).
--                 Answers each removed row's age in seconds and whether it was still open.
--
-- Reversal: reversible (the down file drops the function; rows it removed stay removed, as every heal's do)
-- Dependencies: 090 (wh_integrity_ledger), 798 (wh_integrity_heal_absent_buckets, whose shape this follows)
-- Objects: wh_integrity_heal_types_absent_on_both_sides
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_heal_types_absent_on_both_sides');

-- Removes the origin's ledger rows of p_event_types that this service holds nothing digest-eligible of, after a complete
-- whole-history re-check answer named no digest of those types: a type lane (the empty stream) when no stored digest of its
-- (tenant, type) counts an event, a per-stream row when no stored digest of its stream does. Answers each removed row's age
-- in seconds and whether it was still open. Reads the origin's rows of the types through the primary key's origin prefix
-- (090 caps the ledger), once per answer.
-- <docs>resilience/stream-integrity#a-type-neither-side-holds-heals-its-lanes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:HealTypesAbsentOnBothSides_ForgetsOnlyTheRowsOfTypesThisServiceHoldsNothingOfAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceEphemeralTypeLaneTests.cs:Recheck_ATypeLaneOverEventsBothSidesHoldAlike_HealsWhateverTheTypesFlagsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorIntegrityLedgerDegradationTests.cs:IntegrityHealTypesAbsentOnBothSides_WithTheLedgerUnavailable_ReturnsNullAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_heal_types_absent_on_both_sides(
  p_origin_service_id UUID,
  p_event_types       TEXT[]
) RETURNS TABLE (age_seconds DOUBLE PRECISION, was_open BOOLEAN)
LANGUAGE plpgsql
AS $$
BEGIN
  RETURN QUERY
  WITH cured AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = p_origin_service_id
      AND l.event_type = ANY(COALESCE(p_event_types, ARRAY[]::text[]))
      AND NOT EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_stream_digests d
            WHERE d.origin_service_id = l.origin_service_id AND d.scope_tenant = l.tenant_scope
              AND d.event_type = l.event_type AND d.event_count > 0
              AND (l.stream_id = __EMPTY_UUID__::uuid OR d.stream_id = l.stream_id))
    RETURNING l.first_seen_at, l.unhealable_at
  )
  SELECT GREATEST(EXTRACT(EPOCH FROM (NOW() - c.first_seen_at)), 0)::DOUBLE PRECISION, c.unhealable_at IS NULL
  FROM cured c;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_heal_types_absent_on_both_sides(UUID, TEXT[]) IS
'1032 (#2928): removes the origin''s ledger rows of the types a complete whole-history re-check answer named no digest of, when this service holds no stored digest of them either (a type lane by its tenant and type, a per-stream row by its stream). Answers each removed row''s age in seconds and whether it was still open.';
