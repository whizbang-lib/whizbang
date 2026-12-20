-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1545_AParkedWalksWakeCheckIsCostedAsOneCall.sql
-- Date: 2026-12-19
-- Description: The position walk's ask (wh_origin_position_ask) picks the next walk row with a filter that, for a parked
--              walk only, asks whether its origin's held set changed (_wh_origin_held_fingerprint). The helper was a SQL
--              function, so the planner inlined it into the walk-row scan and costed, for every walk row it guessed,
--              the aggregate over the origin's held totals and their pending changes: about 16 million on a held set
--              of 500,000 rows, far over jit_above_cost, although the check runs only for a parked walk and the walk
--              table holds one row per origin. With JIT on (PostgreSQL's default), every ask spent about 400 ms
--              compiling a statement that ran in under a millisecond, beside about 6 ms of real reads; the position
--              walk's tick (#3217) asks ten times every maintenance tick, and a catching-up pass up to 400 times.
--
--              The helper is now PL/pgSQL, which the planner never inlines: the walk-row scan costs it as one call
--              returning one row, and the aggregate is planned on its own, only when a parked walk is checked, at the
--              cost of the origin's rows it reads. Same signature, same result; the ask and every other caller are
--              unchanged, so a previous release's instance calls it as before.
--
--              Cost: the walk-row selection is planned at a few units instead of millions; no read or write is added.
--
--              Number 1545: after 1531 (#3220), which last defined wh_origin_position_ask, and the bundle's 1540.
--
-- Reversal: reversible (1545_AParkedWalksWakeCheckIsCostedAsOneCall.down.sql restores 1211's SQL helper)
-- Dependencies: 1211 (_wh_origin_held_fingerprint), 452 (wh_unsequenced_digest_totals, wh_unsequenced_digest_changes),
--               801 (wh_unplaced_carried_events), 1531 (wh_origin_position_ask, its caller)
-- Objects: _wh_origin_held_fingerprint
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- An origin's held set: the XOR of the digest lanes of the counted events held from it without its position, and their
-- count, from the maintained totals and their pending changes (XOR and sum fold the same either way, so a fold of the
-- changes into the totals leaves it unchanged), plus the events a cut carried without a position and not placed yet.
-- PL/pgSQL so the planner costs a call as one row (ROWS 1) instead of inlining the aggregate into its caller's scan.
-- <docs>resilience/stream-integrity#a-walk-with-nothing-to-ask-parks</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_ALapThatAsksNothing_ParksTheWalk_WhichWritesNothingUntilANewlyHeldEventWakesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_AnOriginWithNothingLeftHeld_ParksItsWalk_AndALaterHeldEventWakesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.AskWithoutJit.cs:Ask_OnALargeHeldSet_WithJitOnAtItsDefaults_CompilesNothing_AndTheWakeCheckIsNotReadInsideTheWalksScanAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_origin_held_fingerprint(p_origin UUID)
RETURNS TABLE(lo BIGINT, hi BIGINT, n BIGINT) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  SELECT COALESCE(bit_xor(x.lo), 0)::bigint, COALESCE(bit_xor(x.hi), 0)::bigint, COALESCE(sum(x.n), 0)::bigint
  FROM (
    SELECT t.digest_lo AS lo, t.digest_hi AS hi, t.event_count AS n
    FROM __SCHEMA__.wh_unsequenced_digest_totals t WHERE t.origin_service_id = p_origin
    UNION ALL
    SELECT c.digest_lo, c.digest_hi, c.event_count::bigint
    FROM __SCHEMA__.wh_unsequenced_digest_changes c WHERE c.origin_service_id = p_origin
    UNION ALL
    SELECT __SCHEMA__._wh_digest_lane(u.event_id, 0), __SCHEMA__._wh_digest_lane(u.event_id, 1), 1::bigint
    FROM __SCHEMA__.wh_unplaced_carried_events u WHERE u.origin_service_id = p_origin AND u.placed_position IS NULL
  ) x;
END;
$$ LANGUAGE plpgsql STABLE ROWS 1;

COMMENT ON FUNCTION __SCHEMA__._wh_origin_held_fingerprint(UUID) IS
'1211 (#3029), 1545 (#3217): an origin''s held set as one value: the XOR of the digest lanes of the counted events held from it without a position and their count, from the held totals, their pending changes and the unplaced carried events. A parked position walk wakes when it changes. PL/pgSQL, so a caller''s plan costs it as one call and is not pushed over jit_above_cost by an inlined aggregate.';
