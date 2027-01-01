-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1251_ASealKeepsWhatARewriteDidNotReach.sql (#3024): restores 408's guard and the advance a statement
-- of its own, and drops the ranges guard, the subtraction, the advance and the two kept-range columns. Kept ranges are
-- forgotten, so a later rewrite re-verifies from its lowest position, as before.
-- Objects: wh_integrity_seals, _wh_integrity_ranges_subtract, wh_integrity_seal_guard_ranges, wh_integrity_seal_guard,
--          wh_integrity_advance_seal
-- Constants: none.

-- wh_integrity_seal_guard: 408's definition, restored verbatim.
-- TRUE = compare away; FALSE = skip this round. The seal row is locked, so two manifests of one origin decide in turn.
-- <docs>resilience/stream-integrity</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Guard_ARewriteAtOrAboveTheSeal_KeepsTheSeal_AndProceedsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Guard_ARewriteBelowTheSeal_LowersItToTheRewritePoint_NotToZeroAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Guard_ARewriteNamingNoPosition_KeepsTheSealAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Guard_FrequentBumpsAboveTheSeal_NeverResetItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Guard_AFloorFromAGenerationNewerThanTheRecordedOne_IsUnknown_AndResetsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Guard_AnOlderGeneration_ResetsAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Guard_WithoutAFloor_ResetsAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginGenerationSqlTests.cs:SealGenerationGuard_ResetsTheSealOnce_ThenProceedsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_seal_guard(
  p_origin          UUID,
  p_generation      BIGINT,
  p_rewritten_since BIGINT,
  p_rewritten_from  BIGINT
) RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
DECLARE
  v_gen  BIGINT;
  v_seal BIGINT;
BEGIN
  INSERT INTO __SCHEMA__.wh_integrity_seals (origin_service_id, sealed_through, origin_generation, updated_at)
  VALUES (p_origin, 0, p_generation, NOW())
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT s.origin_generation, s.sealed_through INTO v_gen, v_seal
  FROM __SCHEMA__.wh_integrity_seals s
  WHERE s.origin_service_id = p_origin
  FOR UPDATE;

  IF v_gen = p_generation THEN
    RETURN TRUE;
  END IF;

  -- The floor covers every rewrite after p_rewritten_since, so it covers those after the recorded generation too.
  IF p_rewritten_since IS NOT NULL AND p_rewritten_since <= v_gen AND v_gen < p_generation THEN
    IF p_rewritten_from IS NULL OR p_rewritten_from >= v_seal THEN
      UPDATE __SCHEMA__.wh_integrity_seals
      SET origin_generation = p_generation, updated_at = NOW()
      WHERE origin_service_id = p_origin;
      RETURN TRUE;   -- nothing below the seal changed.
    END IF;
    UPDATE __SCHEMA__.wh_integrity_seals
    SET sealed_through = GREATEST(p_rewritten_from, 0), origin_generation = p_generation, updated_at = NOW()
    WHERE origin_service_id = p_origin;
    RETURN FALSE;   -- the round in flight was asked from the old seal.
  END IF;

  UPDATE __SCHEMA__.wh_integrity_seals
  SET sealed_through = 0, origin_generation = p_generation, updated_at = NOW()
  WHERE origin_service_id = p_origin;
  RETURN FALSE;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_seal_guard(UUID, BIGINT, BIGINT, BIGINT) IS
'Issue #2262, the consumer guard: an unchanged generation proceeds. A newer one with the origin''s rewrite floor keeps a seal the rewrite did not reach (and proceeds) and lowers one it did to the floor (and skips the round); without a usable floor the seal resets to 0 once and the round is skipped, as before.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_advance_seal');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_seal_guard_ranges');
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_ranges_subtract');

-- RECLAIM: not required: one row per origin a consumer audits, a few hundred at most, rewritten on every guard and advance.
ALTER TABLE __SCHEMA__.wh_integrity_seals DROP COLUMN IF EXISTS verified_above_until;
ALTER TABLE __SCHEMA__.wh_integrity_seals DROP COLUMN IF EXISTS verified_above_from;  -- RECLAIM: not required, as above
