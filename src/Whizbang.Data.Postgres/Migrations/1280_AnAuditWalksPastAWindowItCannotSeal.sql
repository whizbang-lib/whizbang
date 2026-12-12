-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1280_AnAuditWalksPastAWindowItCannotSeal.sql
-- Date: 2026-12-10
-- Description: A seal stopped at an event that cannot be repaired no longer hides every gap beyond one audit's reach above
--              it (#3051).
--
--              The audit asks from the seal and walks at most MaxAuditWindowsPerAudit windows. A window that does not
--              verify is never sealed, so while one event below the head cannot be repaired (its origin purged it before
--              this service received it), every audit walked the same windows above it, and a gap further up, in any
--              tenant, was never compared or repaired. Two things change, both beside the seal, which keeps its meaning
--              (every position below it verified against the origin's current generation):
--
--                kept ranges    a window above the seal that verifies on its own is kept as a verified range
--                               (1251's verified_above_from/until, the ranges a rewrite did not reach), when it was
--                               verified against the generation the seal row records. The seal takes it once it reaches
--                               it, as it takes a range a rewrite did not reach. wh_integrity_keep_verified.
--                the walk       a walk past a window that did not seal goes on from where the last audit's walk stopped
--                               (walk_resume_from, new), when that lies further up, and never asks for a kept range
--                               again. Each audit therefore asks the window at the seal (the blocker, which may have
--                               healed) and spends the rest of its budget on history the last audit did not reach; when
--                               a walk reaches the origin's settled head the cursor is cleared, and the next audit's walk
--                               starts over above the seal. However many windows do not verify, every position above the
--                               seal is compared within a bounded number of audits. wh_integrity_walk_from,
--                               wh_integrity_walk_stopped.
--
--              walk_resume_generation records the generation the cursor was taken under; a cursor of another generation
--              is not followed, so a rewrite never moves a walk past history it reached.
--
--              Mixed releases: a consumer instance on an earlier release neither keeps ranges nor follows the cursor; it
--              walks from the seal as before. Its advance statement leaves the kept ranges where they are and the next
--              advance on this release takes them; its guard (408's name, 1251's ranges guard) drops every kept range
--              above a rewrite's floor. Nothing is trusted that it could not see.
--
--              Cost: each function reads and writes the origin's one seal row by primary key, with the range arithmetic
--              over at most 64 ranges in memory; the cursor is written only when it changes. None is on the emit path.
--
--              Number 1280: 1280 to 1284 are this change's.
--
-- Reversal: lossy (the down file drops the three functions and the two cursor columns; a walk then starts from the seal on
--           every audit and the ranges already kept stay, for an advance to take)
-- Dependencies: 092 (wh_integrity_seals), 1251 (the kept ranges, wh_integrity_advance_seal)
-- Objects: wh_integrity_seals, wh_integrity_keep_verified, wh_integrity_walk_from, wh_integrity_walk_stopped
-- Constants: none.

ALTER TABLE __SCHEMA__.wh_integrity_seals ADD COLUMN IF NOT EXISTS walk_resume_from BIGINT;
ALTER TABLE __SCHEMA__.wh_integrity_seals ADD COLUMN IF NOT EXISTS walk_resume_generation BIGINT;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_seals.walk_resume_from IS
  '1280 (#3051): where the last audit''s walk past a window that did not seal ran out of budget; the next walk past one goes on from here. NULL: the last walk reached the origin''s settled head.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_seals.walk_resume_generation IS
  '1280 (#3051): the origin generation walk_resume_from was taken under; a cursor of another generation is not followed.';

-- ===========================================================================================
-- Keeping a window verified above the seal
-- ===========================================================================================

-- [p_from, p_until) verified against p_generation: kept beside the seal, merged with the ranges it overlaps or touches
-- (the 64 lowest kept); an advance when it starts at or below the seal. Nothing is kept against another generation than
-- the one the seal row records. Returns the seal.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_keep_verified');
-- <docs>resilience/stream-integrity#an-audit-walks-past-a-window-it-cannot-seal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:AWindowVerifiedAboveTheSeal_IsKept_AndTheSealTakesItOnceItReachesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:WindowsKeptSideBySide_MergeIntoOneRangeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:AWindowVerifiedAgainstAnotherGeneration_IsNotKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:AWindowFromTheSeal_AdvancesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:AnEmptyWindow_OrAnOriginWithNoSeal_KeepsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:PastSixtyFourRanges_TheHighestGoAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_keep_verified(
  p_origin     UUID,
  p_generation BIGINT,
  p_from       BIGINT,
  p_until      BIGINT
) RETURNS BIGINT
LANGUAGE plpgsql
AS $$
DECLARE
  v_gen   BIGINT;
  v_seal  BIGINT;
  v_from  BIGINT[];
  v_until BIGINT[];
  v_f     BIGINT := p_from;
  v_u     BIGINT := p_until;
  v_i     INTEGER;
  v_nf    BIGINT[] := ARRAY[]::bigint[];
  v_nu    BIGINT[] := ARRAY[]::bigint[];
BEGIN
  SELECT s.origin_generation, s.sealed_through, s.verified_above_from, s.verified_above_until
  INTO v_gen, v_seal, v_from, v_until
  FROM __SCHEMA__.wh_integrity_seals s
  WHERE s.origin_service_id = p_origin
  FOR UPDATE;

  IF NOT FOUND OR p_until <= p_from OR v_gen IS DISTINCT FROM p_generation THEN
    RETURN COALESCE(v_seal, 0);
  END IF;

  IF p_from <= v_seal THEN
    RETURN __SCHEMA__.wh_integrity_advance_seal(p_origin, p_until);
  END IF;

  -- Ascending and disjoint: each kept range the new one overlaps or touches joins it; the rest stay as they are.
  FOR v_i IN 1 .. COALESCE(cardinality(v_from), 0) LOOP
    IF v_until[v_i] < v_f OR v_from[v_i] > v_u THEN
      v_nf := v_nf || v_from[v_i];
      v_nu := v_nu || v_until[v_i];
    ELSE
      v_f := LEAST(v_f, v_from[v_i]);
      v_u := GREATEST(v_u, v_until[v_i]);
    END IF;
  END LOOP;

  SELECT array_agg(r.f ORDER BY r.f), array_agg(r.u ORDER BY r.f)
  INTO v_nf, v_nu
  FROM unnest(v_nf || v_f, v_nu || v_u) AS r(f, u);

  UPDATE __SCHEMA__.wh_integrity_seals
  SET verified_above_from = v_nf[1:64],
      verified_above_until = v_nu[1:64],
      updated_at = NOW()
  WHERE origin_service_id = p_origin;
  RETURN v_seal;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_keep_verified(UUID, BIGINT, BIGINT, BIGINT) IS
  'Issue #3051: keeps [p_from, p_until), verified against p_generation above the seal, beside the seal (merged with the kept ranges it overlaps or touches; the 64 lowest kept), for the seal to take once it reaches it; advances the seal when the range starts at or below it. Nothing is kept against a generation other than the recorded one. Returns the seal.';

-- ===========================================================================================
-- Where a walk goes on
-- ===========================================================================================

-- The next position a walk asks from after a window ending at p_from: from the seal when the window sealed (the seal may
-- have taken kept ranges past it); past a window that did not seal, from the last walk's cursor when it lies further up
-- and was taken under the current generation; then past every kept range it falls in.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_walk_from');
-- <docs>resilience/stream-integrity#an-audit-walks-past-a-window-it-cannot-seal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:AWalkPastAWindowThatDidNotSeal_GoesOnFromTheLastWalksCursor_PastEveryKeptRangeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:AWalkWhoseWindowSealed_GoesOnFromTheSeal_NotTheCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:ACursorTakenUnderAnotherGeneration_IsNotFollowedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:AnOriginWithNoSeal_IsWalkedFromWhereTheWindowEndedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_walk_from(p_origin UUID, p_from BIGINT) RETURNS BIGINT
LANGUAGE plpgsql STABLE
AS $$
DECLARE
  v_seal       BIGINT;
  v_gen        BIGINT;
  v_from       BIGINT[];
  v_until      BIGINT[];
  v_resume     BIGINT;
  v_resume_gen BIGINT;
  v_at         BIGINT;
  v_i          INTEGER;
BEGIN
  SELECT s.sealed_through, s.origin_generation, s.verified_above_from, s.verified_above_until, s.walk_resume_from,
         s.walk_resume_generation
  INTO v_seal, v_gen, v_from, v_until, v_resume, v_resume_gen
  FROM __SCHEMA__.wh_integrity_seals s
  WHERE s.origin_service_id = p_origin;

  v_at := GREATEST(p_from, COALESCE(v_seal, 0));
  IF v_seal < p_from AND v_resume > v_at AND v_resume_gen IS NOT DISTINCT FROM v_gen THEN
    v_at := v_resume;
  END IF;
  -- Ascending: a range ending where the next starts is passed in the same pass.
  FOR v_i IN 1 .. COALESCE(cardinality(v_from), 0) LOOP
    IF v_from[v_i] <= v_at AND v_at < v_until[v_i] THEN
      v_at := v_until[v_i];
    END IF;
  END LOOP;
  RETURN v_at;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_walk_from(UUID, BIGINT) IS
  'Issue #3051: where a walk goes on after a window ending at p_from: the seal when it reached p_from; otherwise the last walk''s cursor when it lies further up and was taken under the current generation; then past every kept range.';

-- ===========================================================================================
-- Where a walk stopped
-- ===========================================================================================

-- A walk that spent its budget with its next window at p_resume_from above the seal leaves it for the next walk; a walk
-- that reached the origin's settled head (p_resume_from NULL), or one whose next window is at or below the seal, clears
-- it. The row is written only when the cursor changes.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_walk_stopped');
-- <docs>resilience/stream-integrity#an-audit-walks-past-a-window-it-cannot-seal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:AWalkPastAWindowThatDidNotSeal_GoesOnFromTheLastWalksCursor_PastEveryKeptRangeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:AWalkThatReachedTheHead_ClearsTheCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs:ACursorAtOrBelowTheSeal_IsNotKept_AndAnUnchangedOneIsNotRewrittenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_walk_stopped(p_origin UUID, p_resume_from BIGINT) RETURNS VOID
LANGUAGE sql
AS $$
  UPDATE __SCHEMA__.wh_integrity_seals s
  SET walk_resume_from = r.resume,
      walk_resume_generation = CASE WHEN r.resume IS NULL THEN NULL ELSE s.origin_generation END
  FROM (
    SELECT CASE WHEN p_resume_from > s2.sealed_through THEN p_resume_from END AS resume
    FROM __SCHEMA__.wh_integrity_seals s2
    WHERE s2.origin_service_id = p_origin
  ) r
  WHERE s.origin_service_id = p_origin
    AND (s.walk_resume_from IS DISTINCT FROM r.resume
         OR (r.resume IS NOT NULL AND s.walk_resume_generation IS DISTINCT FROM s.origin_generation));
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_walk_stopped(UUID, BIGINT) IS
  'Issue #3051: records where an audit''s walk stopped: p_resume_from (above the seal) for the next walk past a window that did not seal to go on from, under the current generation; NULL (the walk reached the origin''s settled head) clears it. Written only when it changes.';
