-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1251_ASealKeepsWhatARewriteDidNotReach.sql
-- Date: 2026-12-10
-- Description: A consumer re-verifies only the ranges an origin's rewrite reached, and keeps its verification of the
--              history between and above them (#3024).
--
--              408's guard lowers a consumer's seal to the lowest rewritten position and forgets everything verified
--              above it. With 1250's ranges, it now subtracts them from what is verified instead:
--
--                the seal       wh_integrity_seals.sealed_through keeps its meaning exactly: every position below it was
--                               verified against the origin's current generation. A rewrite reaching below it lowers it
--                               to the first position the rewrite reached, never lower.
--                kept ranges    verified_above_from and verified_above_until (new, in step): the ranges above the seal,
--                               half-open and disjoint, that were verified against the current generation and that no
--                               rewrite since reached. They are not part of the seal's claim; they spare the re-asking of
--                               history verified once. Every rewrite the guard learns of is subtracted from them too.
--                the guard      wh_integrity_seal_guard_ranges(origin, generation, since, froms, untils): the verified
--                               positions ([0, seal) and the kept ranges) minus the rewritten ranges the consumer counts
--                               (until NULL: no end known); the seal becomes the end of what is left from 0, and the
--                               rest is kept. True (proceed) when the seal did not fall; false when it did (the round in
--                               flight was asked from the old seal). Without a usable answer (no since, a later since, a
--                               generation that went back) the seal resets to 0 and nothing is kept, as before.
--                408's guard    wh_integrity_seal_guard (same arity) is the ranges guard with one range from the floor
--                               with no end, so a consumer on an older release, or an answer from an origin on one, lowers
--                               exactly as before and drops every kept range above the floor.
--                the advance    wh_integrity_advance_seal(origin, through): the monotonic advance, then every kept range
--                               the seal now reaches joins it (the seal moves to its end), then 795's release of the cuts
--                               the seal held. A release that still advances with its own statement leaves the kept
--                               ranges where they are, and the next advance takes them.
--
--              At most 64 kept ranges per origin: past that the highest go, which re-asks them and never trusts more.
--
--              Cost: the guard and the advance read and write the origin's one seal row by primary key, as before; the
--              range arithmetic is over at most 64 ranges in memory. Neither is on the emit path.
--
--              Number 1251: 1250 to 1254 are this change's.
--
-- Reversal: lossy (the down file restores 408's guard and drops the ranges guard, the advance and the two columns; kept
--           ranges are forgotten, so a later rewrite re-verifies from its lowest position, as before)
-- Dependencies: 092 (wh_integrity_seals), 408 (wh_integrity_seal_guard, integrity_seal_generation_guard), 795
--               (wh_release_cuts_held_by_seal), 1250 (the ranges an answer carries)
-- Objects: wh_integrity_seals, _wh_integrity_ranges_subtract, wh_integrity_seal_guard_ranges, wh_integrity_seal_guard,
--          wh_integrity_advance_seal
-- Constants: none.

ALTER TABLE __SCHEMA__.wh_integrity_seals ADD COLUMN IF NOT EXISTS verified_above_from BIGINT[];
ALTER TABLE __SCHEMA__.wh_integrity_seals ADD COLUMN IF NOT EXISTS verified_above_until BIGINT[];

COMMENT ON COLUMN __SCHEMA__.wh_integrity_seals.verified_above_from IS
  '1251 (#3024): the starts of the ranges above sealed_through verified against origin_generation that no rewrite since reached, in step with verified_above_until; the seal takes each one it reaches. NULL: none.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_seals.verified_above_until IS
  '1251 (#3024): the ends (exclusive) of the ranges verified_above_from starts.';

-- ===========================================================================================
-- The subtraction
-- ===========================================================================================

-- Half-open ranges [from, until) minus the cut ranges (a cut until NULL: no end); the ranges left, ascending. Each cut
-- splits a range it falls inside and trims one it overlaps.
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_ranges_subtract');
-- <docs>resilience/stream-integrity#a-seal-keeps-what-a-rewrite-did-not-reach</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:OverlappingRewrites_LeaveOnlyWhatNeitherReached_VerifiedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:ARewriteWhileARewriteIsReVerified_TrimsTheKeptRanges_AndProceedsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_ranges_subtract(
  p_froms BIGINT[], p_untils BIGINT[], p_cut_froms BIGINT[], p_cut_untils BIGINT[],
  OUT froms BIGINT[], OUT untils BIGINT[])
LANGUAGE plpgsql IMMUTABLE
AS $$
DECLARE
  v_i INTEGER;
  v_j INTEGER;
  v_cf BIGINT;
  v_cu BIGINT;
  v_nf BIGINT[];
  v_nu BIGINT[];
BEGIN
  froms := COALESCE(p_froms, ARRAY[]::bigint[]);
  untils := COALESCE(p_untils, ARRAY[]::bigint[]);
  FOR v_j IN 1 .. COALESCE(cardinality(p_cut_froms), 0) LOOP
    v_cf := p_cut_froms[v_j];
    v_cu := p_cut_untils[v_j];
    CONTINUE WHEN v_cf IS NULL OR v_cu <= v_cf;
    v_nf := ARRAY[]::bigint[];
    v_nu := ARRAY[]::bigint[];
    FOR v_i IN 1 .. COALESCE(cardinality(froms), 0) LOOP
      IF (v_cu IS NOT NULL AND v_cu <= froms[v_i]) OR v_cf >= untils[v_i] THEN
        v_nf := v_nf || froms[v_i];
        v_nu := v_nu || untils[v_i];
      ELSE
        IF froms[v_i] < v_cf THEN
          v_nf := v_nf || froms[v_i];
          v_nu := v_nu || v_cf;
        END IF;
        IF v_cu IS NOT NULL AND v_cu < untils[v_i] THEN
          v_nf := v_nf || v_cu;
          v_nu := v_nu || untils[v_i];
        END IF;
      END IF;
    END LOOP;
    froms := v_nf;
    untils := v_nu;
  END LOOP;
  SELECT COALESCE(array_agg(r.f ORDER BY r.f), ARRAY[]::bigint[]), COALESCE(array_agg(r.u ORDER BY r.f), ARRAY[]::bigint[])
  INTO froms, untils
  FROM unnest(froms, untils) AS r(f, u);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_ranges_subtract(BIGINT[], BIGINT[], BIGINT[], BIGINT[]) IS
  'Internal (#3024): half-open ranges minus cut ranges (a NULL cut end: no end), ascending.';

-- ===========================================================================================
-- The guard
-- ===========================================================================================

-- The rewritten ranges a consumer counts are subtracted from what it verified: [0, seal) and its kept ranges. The seal is
-- the end of what is left from 0; the rest is kept (the 64 lowest ranges). An unchanged generation proceeds untouched.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_seal_guard_ranges');
-- <docs>resilience/stream-integrity#a-seal-keeps-what-a-rewrite-did-not-reach</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:ARewriteBelowTheSeal_LowersItToTheRangesStart_AndKeepsWhatLiesAboveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:OverlappingRewrites_LeaveOnlyWhatNeitherReached_VerifiedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:ARewriteReachingTheHead_LowersTheSeal_AndKeepsNothingAboveItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:ARewriteWhileARewriteIsReVerified_TrimsTheKeptRanges_AndProceedsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:NoRangeCounted_AdoptsTheGeneration_AndKeepsEverythingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:WithoutAUsableAnswer_TheSealResets_AndNothingIsKeptAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_seal_guard_ranges(
  p_origin          UUID,
  p_generation      BIGINT,
  p_rewritten_since BIGINT,
  p_froms           BIGINT[],
  p_untils          BIGINT[]
) RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
DECLARE
  v_gen  BIGINT;
  v_seal BIGINT;
  v_kept_from BIGINT[];
  v_kept_until BIGINT[];
  v_left_from BIGINT[];
  v_left_until BIGINT[];
  v_new_seal BIGINT := 0;
BEGIN
  INSERT INTO __SCHEMA__.wh_integrity_seals (origin_service_id, sealed_through, origin_generation, updated_at)
  VALUES (p_origin, 0, p_generation, NOW())
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT s.origin_generation, s.sealed_through, s.verified_above_from, s.verified_above_until
  INTO v_gen, v_seal, v_kept_from, v_kept_until
  FROM __SCHEMA__.wh_integrity_seals s
  WHERE s.origin_service_id = p_origin
  FOR UPDATE;

  IF v_gen = p_generation THEN
    RETURN TRUE;
  END IF;

  -- The answer covers every rewrite after p_rewritten_since, so it covers those after the recorded generation too.
  IF p_rewritten_since IS NULL OR p_rewritten_since > v_gen OR v_gen >= p_generation THEN
    UPDATE __SCHEMA__.wh_integrity_seals
    SET sealed_through = 0, origin_generation = p_generation, verified_above_from = NULL, verified_above_until = NULL,
        updated_at = NOW()
    WHERE origin_service_id = p_origin;
    RETURN FALSE;
  END IF;

  SELECT d.froms, d.untils INTO v_left_from, v_left_until
  FROM __SCHEMA__._wh_integrity_ranges_subtract(
    CASE WHEN v_seal > 0 THEN ARRAY[0::bigint] ELSE ARRAY[]::bigint[] END || COALESCE(v_kept_from, ARRAY[]::bigint[]),
    CASE WHEN v_seal > 0 THEN ARRAY[v_seal] ELSE ARRAY[]::bigint[] END || COALESCE(v_kept_until, ARRAY[]::bigint[]),
    p_froms, p_untils) d;

  IF cardinality(v_left_from) > 0 AND v_left_from[1] <= 0 THEN
    v_new_seal := v_left_until[1];
    v_left_from := v_left_from[2:];
    v_left_until := v_left_until[2:];
  END IF;

  UPDATE __SCHEMA__.wh_integrity_seals
  SET sealed_through = v_new_seal,
      origin_generation = p_generation,
      verified_above_from = NULLIF(v_left_from[1:64], ARRAY[]::bigint[]),
      verified_above_until = NULLIF(v_left_until[1:64], ARRAY[]::bigint[]),
      updated_at = NOW()
  WHERE origin_service_id = p_origin;
  RETURN v_new_seal >= v_seal;   -- the seal did not fall: nothing below it changed, and the round in flight stands.
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_seal_guard_ranges(UUID, BIGINT, BIGINT, BIGINT[], BIGINT[]) IS
  'Issue #3024, the consumer guard by range: an unchanged generation proceeds. A newer one subtracts the rewritten ranges the consumer counts (an end NULL: no end known) from the seal and the kept ranges: the seal falls to the first position they reached below it (the round in flight is skipped), and what they did not reach stays kept. Without a usable answer the seal resets to 0 and nothing is kept.';

-- 408's guard, same arity, for a consumer on an older release and an answer without ranges: one range from the floor with
-- no end known (no floor: none). So the seal falls to the floor as before, and every kept range above it goes.
-- <docs>resilience/stream-integrity#rewrite-floor</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:TheFloorGuard_OfAnOlderRelease_DropsEveryKeptRangeAboveTheFloorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Guard_ARewriteAtOrAboveTheSeal_KeepsTheSeal_AndProceedsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Guard_ARewriteBelowTheSeal_LowersItToTheRewritePoint_NotToZeroAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Guard_WithoutAFloor_ResetsAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Guard_AnOlderGeneration_ResetsAsBeforeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_seal_guard(
  p_origin          UUID,
  p_generation      BIGINT,
  p_rewritten_since BIGINT,
  p_rewritten_from  BIGINT
) RETURNS BOOLEAN
LANGUAGE sql
AS $$
  SELECT __SCHEMA__.wh_integrity_seal_guard_ranges(
    p_origin, p_generation, p_rewritten_since,
    CASE WHEN p_rewritten_from IS NULL THEN ARRAY[]::bigint[] ELSE ARRAY[GREATEST(p_rewritten_from, 0)] END,
    CASE WHEN p_rewritten_from IS NULL THEN ARRAY[]::bigint[] ELSE ARRAY[NULL::bigint] END);
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_seal_guard(UUID, BIGINT, BIGINT, BIGINT) IS
'Issue #2262, the consumer guard: an unchanged generation proceeds. A newer one with the origin''s rewrite floor keeps a seal the rewrite did not reach (and proceeds) and lowers one it did to the floor (and skips the round); without a usable floor the seal resets to 0 once and the round is skipped, as before. 1251 (#3024): the ranges guard with one range from the floor with no end, so every kept range above the floor goes.';

-- ===========================================================================================
-- The advance
-- ===========================================================================================

-- The monotonic advance (GREATEST, as the statement it replaces), then the kept ranges the seal now reaches join it, then
-- 795's release of the cuts the seal held, at the seal the advance ends at. Returns that seal.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_advance_seal');
-- <docs>resilience/stream-integrity#a-seal-keeps-what-a-rewrite-did-not-reach</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:OverlappingRewrites_LeaveOnlyWhatNeitherReached_VerifiedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:AnAdvanceShortOfAKeptRange_LeavesItKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs:AnAdvance_OfAnOriginWithNoSeal_StartsOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_advance_seal(p_origin UUID, p_through BIGINT) RETURNS BIGINT
LANGUAGE plpgsql
AS $$
DECLARE
  v_seal BIGINT;
  v_from BIGINT[];
  v_until BIGINT[];
  v_i INTEGER;
  v_rest_from BIGINT[] := ARRAY[]::bigint[];
  v_rest_until BIGINT[] := ARRAY[]::bigint[];
BEGIN
  INSERT INTO __SCHEMA__.wh_integrity_seals AS s (origin_service_id, sealed_through, updated_at)
  VALUES (p_origin, p_through, NOW())
  ON CONFLICT (origin_service_id) DO UPDATE
    SET sealed_through = GREATEST(s.sealed_through, EXCLUDED.sealed_through),
        updated_at = NOW()
  RETURNING s.sealed_through, s.verified_above_from, s.verified_above_until INTO v_seal, v_from, v_until;

  IF COALESCE(cardinality(v_from), 0) > 0 THEN
    -- Ascending and disjoint: each range the seal reaches joins it, in turn.
    FOR v_i IN 1 .. cardinality(v_from) LOOP
      IF v_from[v_i] <= v_seal THEN
        v_seal := GREATEST(v_seal, v_until[v_i]);
      ELSE
        v_rest_from := v_rest_from || v_from[v_i];
        v_rest_until := v_rest_until || v_until[v_i];
      END IF;
    END LOOP;
    UPDATE __SCHEMA__.wh_integrity_seals
    SET sealed_through = v_seal,
        verified_above_from = NULLIF(v_rest_from, ARRAY[]::bigint[]),
        verified_above_until = NULLIF(v_rest_until, ARRAY[]::bigint[])
    WHERE origin_service_id = p_origin;
  END IF;

  PERFORM __SCHEMA__.wh_release_cuts_held_by_seal(p_origin, v_seal);
  RETURN v_seal;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_advance_seal(UUID, BIGINT) IS
  'Issue #3024: advances a consumer''s seal for an origin to p_through, never back; then every kept range the seal reaches joins it; then releases the cuts the seal held (795). Returns the seal.';
