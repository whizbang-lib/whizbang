-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1323_AWalkStepWithMoreLeftIsAskedOnAtOnce.sql
-- Date: 2026-12-13
-- Description: A whole-history walk step whose answer moved the walk and says more remains is asked on at once, within
--              the paced drain's own budget, instead of waiting a full backoff (#3073, owner's decision).
--
--              A walk answered one window per ask, and the row then waited out the drain's backoff (doubling with its
--              attempts) and its answer timeout before the next window was asked; every step also spent an attempt, so a
--              history many windows long converged at a window per backoff, or stopped at the attempt budget. A deficit of
--              a few thousand events took about thirty hours.
--
--                wh_integrity_record_type_lane_walk   793's definition copied whole, with the delta: when the answer moved
--                                 the walk (it stopped past where the walk stood) and more remains, the row is claimable
--                                 at once (its last ask dated -infinity, its answer no longer awaited) and the step's
--                                 attempt is given back. The drain's token bucket and per-tick bound still pace it. An
--                                 answer that moved nothing changes nothing of the row's backoff.
--
--              Cost: none added; the same single-row update.
--
--              Rolling deploys: one definition in the database for every instance.
--
-- Reversal: reversible (the down file restores 793's definition)
-- Dependencies: 793 (wh_integrity_record_type_lane_walk, the walk), 791 (wh_integrity_claim_repair_drain)
-- Objects: wh_integrity_record_type_lane_walk
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_type_lane_walk');

-- Applies the origin's window answer (BackfillWindowAnswer) to the type lane awaiting that walk step: the walk continues
-- after p_stopped_at when more remains (p_has_more), and starts again from the beginning when the answer reached the
-- origin's head. The step stops being awaited either way. Returns the rows that took it: 0 for an answer to anything
-- else (a subscription backfill, a later step, a row since asked another way).
-- <docs>resilience/stream-integrity#a-whole-history-ask-walks-the-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerThatStoppedAtTheOriginsCap_IsWhereTheNextAskStartsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerThatReachedTheHead_StartsTheNextWalkFromTheBeginningAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerToAStepNoLongerAwaited_MovesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerWithMoreRemaining_IsAskedOnAtOnce_WithoutSpendingAnAttemptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceTypeLaneWalkTests.cs:Drain_AWindowlessTypeLaneDeficitLargerThanTheOriginsCap_IsWalked_AndHealsWithinTheBudgetAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_type_lane_walk(
  p_origin_service_id UUID,
  p_request_id        UUID,
  p_stopped_at        BIGINT,
  p_has_more          BOOLEAN,
  p_now               TIMESTAMPTZ
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_taken INTEGER;
BEGIN
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET walk_after      = CASE WHEN p_has_more THEN COALESCE(p_stopped_at, l.walk_after) ELSE NULL END,
      walk_request_id = NULL,
      last_touched    = p_now,
      -- 1323 (#3073): a step that moved the walk with more left is asked on at once, within the drain's own pacing:
      -- it waits neither its backoff nor its answer timeout, and its attempt is given back, so a long history is walked
      -- to its end instead of running out its budget. A step that moved nothing waits as any repeated ask does.
      last_repair_at = CASE WHEN p_has_more AND p_stopped_at > COALESCE(l.walk_after, -1) THEN '-infinity'::timestamptz
                            ELSE l.last_repair_at END,
      answer_pending_until = CASE WHEN p_has_more AND p_stopped_at > COALESCE(l.walk_after, -1) THEN NULL
                                  ELSE l.answer_pending_until END,
      repair_attempts = CASE WHEN p_has_more AND p_stopped_at > COALESCE(l.walk_after, -1)
                             THEN GREATEST(l.repair_attempts - 1, 0) ELSE l.repair_attempts END,
      exhausted_at = CASE WHEN p_has_more AND p_stopped_at > COALESCE(l.walk_after, -1) THEN NULL ELSE l.exhausted_at END
  WHERE l.walk_request_id = p_request_id   -- idx_integrity_ledger_walk_request
    AND l.origin_service_id = p_origin_service_id
    AND l.stream_id = __EMPTY_UUID__::uuid;
  GET DIAGNOSTICS v_taken = ROW_COUNT;
  RETURN v_taken;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_type_lane_walk(UUID, UUID, BIGINT, BOOLEAN, TIMESTAMPTZ) IS
'793 (#2664): applies a whole-history walk step''s window answer to the type lane of p_origin_service_id awaiting step p_request_id: walk_after moves to p_stopped_at when p_has_more, and is cleared (the next walk starts at the beginning) when the answer reached the origin''s head; the step stops being awaited. 1323 (#3073): a step that moved the walk with more left is claimable at once, its attempt given back. Returns the rows that took it (0 or 1).';
