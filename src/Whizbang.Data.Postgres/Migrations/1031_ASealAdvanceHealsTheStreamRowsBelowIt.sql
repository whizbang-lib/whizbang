-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1031_ASealAdvanceHealsTheStreamRowsBelowIt.sql
-- Date: 2026-12-07
-- Description: A seal advance heals the per-stream ledger rows whose window lies wholly below the new seal (#2930).
--
--              The seal advances through a position only when a type-level comparison of a window starting at or below
--              it matched in every bucket, so every stream of every compared type agrees with the origin below the seal.
--              798 healed the type lanes such a proof covers, but only on a window that reached the origin's settled head,
--              and never a per-stream row: a row an older release recorded and a repair answered stayed open below the
--              seal for good, although the seal proves its window, and one given up on was re-armed again and again.
--
--              1. wh_integrity_heal_stream_rows_through (new): removes the origin's per-stream rows (not the type lanes)
--                 whose recorded window ends at or below p_through, answering each removed row's age in seconds and
--                 whether it was still open. A row with no window (a whole-history comparison recorded it) is not
--                 covered by a seal and is kept, as is a row whose window reaches above it. Called after every seal
--                 advance (a narrowed one too), through the position the advance proved.
--
-- Reversal: reversible (the down file drops the function; rows it removed stay removed, as every heal's do)
-- Dependencies: 090 (wh_integrity_ledger), 798 (wh_integrity_heal_type_lanes_through, whose shape this follows)
-- Objects: wh_integrity_heal_stream_rows_through
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_heal_stream_rows_through');

-- Removes every per-stream row (not the empty stream) of the origin whose recorded window ends at or below p_through,
-- answering each removed row's age in seconds and whether it was still open (not marked). The caller advanced the seal
-- through p_through: everything below it is proven. One read of the origin's ledger rows through the primary key's origin
-- prefix (090 caps the ledger), once per seal advance.
-- <docs>resilience/stream-integrity#a-seal-advance-heals-the-stream-rows-below-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:HealStreamRowsThrough_ForgetsTheOriginsStreamRowsBelowTheSeal_AndNothingElseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServicePerStreamRowBelowSealTests.cs:APerStreamRowWhoseCountsAgree_IsHealedOnceTheSealPassesItsWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorIntegrityLedgerDegradationTests.cs:IntegrityHealStreamRowsThrough_WithTheLedgerUnavailable_ReturnsNullAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_heal_stream_rows_through(
  p_origin_service_id UUID,
  p_through           BIGINT
) RETURNS TABLE (age_seconds DOUBLE PRECISION, was_open BOOLEAN)
LANGUAGE plpgsql
AS $$
BEGIN
  RETURN QUERY
  WITH cured AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = p_origin_service_id
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.window_from IS NOT NULL AND l.window_until IS NOT NULL
      AND l.window_until <= p_through
    RETURNING l.first_seen_at, l.unhealable_at
  )
  SELECT GREATEST(EXTRACT(EPOCH FROM (NOW() - c.first_seen_at)), 0)::DOUBLE PRECISION, c.unhealable_at IS NULL
  FROM cured c;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_heal_stream_rows_through(UUID, BIGINT) IS
'1031 (#2930): removes every per-stream ledger row of the origin whose recorded window ends at or below p_through, once the seal advanced through it; a row with no window is kept. Answers each removed row''s age in seconds and whether it was still open.';
