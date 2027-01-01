-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 797_ASealAdvancesBelowAGapRepairGaveUpOn.sql
-- Date: 2026-11-30
-- Description: An origin's seal advances up to, never past, the lowest discrepancy repair gave up on (#2668).
--
--              The seal advances only over a window that starts at it and matches the origin. A discrepancy repair gave
--              up on (unhealable, or exhausted: exhausted_at, or its repair budget spent) never will match, so a window
--              holding one kept the seal at the window's start however much of it matched. Now, when such a window does
--              not match and the gap's floor lies above the seal and inside the window, the consumer asks the origin
--              for the window from the seal to that floor; a match there advances the seal to it. Nothing is sealed that
--              a compare did not prove, and nothing is sealed past the gap: an operator repairs or excludes it.
--
--              wh_integrity_lowest_unresolved_floor (new): for one origin, the lowest window floor among its ledger rows
--              repair gave up on that reach the seal (window_until at or above it, or no window), a row compared over
--              the whole history counting as 0, since where in it the gap lies is unknown. Null when there is none. The
--              filter is wh_integrity_seal_pins' (796) for one origin. A row an operator's exclusion resolved is gone
--              from the ledger (663), so excluded events never pin.
--
--              Cost: read only when a window starting at the seal did not match; one probe of the ledger's primary key
--              by origin, a ledger 090 caps. No index.
--
-- Reversal: reversible (the function goes; it stores nothing)
-- Dependencies: 090 (wh_integrity_ledger), 097 (window_from, window_until), 249 (unhealable_at), 320 (exhausted_at), 460
--               (wh_integrity_seals), 663 (an exclusion removes its buckets' ledger rows)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_lowest_unresolved_floor');

-- For one origin: the lowest window floor of a ledger row repair gave up on (unhealable, exhausted, or at p_max_attempts)
-- that reaches the seal (its window ending at or above it, or no window: compared over the whole history, floor 0). Null
-- when none. The seal may advance up to this position and never past it.
-- <docs>resilience/stream-integrity#a-seal-advances-below-a-gap</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealAdvancesBelowGapSqlTests.cs:Floor_IsTheLowestWindowRepairGaveUpOn_ThatReachesTheSeal_OfThatOriginOnlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealAdvancesBelowGapSqlTests.cs:Floor_CountsUnhealableExhaustedAndTheBudget_EachOnItsOwnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealAdvancesBelowGapSqlTests.cs:Floor_OfARowComparedOverTheWholeHistory_IsTheStart_AndAnOriginWithNoSealIsReadFromZeroAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealAdvancesBelowGapSqlTests.cs:Floor_MovesUp_WhenTheLowestGapIsHealedOrReArmed_AndTheSealAdvancesToItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealAdvancesBelowGapSqlTests.cs:Floor_LeavesOutAGapWhoseStoredEventsAnOperatorExcludedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_lowest_unresolved_floor(p_origin UUID, p_max_attempts INTEGER)
RETURNS BIGINT
LANGUAGE sql
STABLE
AS $$
  SELECT MIN(COALESCE(l.window_from, 0))
  FROM __SCHEMA__.wh_integrity_ledger l
  WHERE l.origin_service_id = p_origin
    AND (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL OR l.repair_attempts >= p_max_attempts)
    AND (l.window_until IS NULL
         OR l.window_until >= COALESCE(
              (SELECT s.sealed_through FROM __SCHEMA__.wh_integrity_seals s WHERE s.origin_service_id = p_origin), 0));
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_lowest_unresolved_floor(UUID, INTEGER) IS
  '797 (#2668): for one origin, the lowest window floor of a ledger row repair gave up on (unhealable, exhausted or at '
  'p_max_attempts) that reaches the seal; a row with no window counts as 0. Null when none. The seal advances up to it, '
  'never past it. Reads only.';
