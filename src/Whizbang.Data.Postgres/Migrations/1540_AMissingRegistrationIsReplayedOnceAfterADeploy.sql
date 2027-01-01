-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1540_AMissingRegistrationIsReplayedOnceAfterADeploy.sql
-- Date: 2026-12-19
-- Description: A held dead letter whose failure a new build can fix is replayed once by the first start of a later
--              build (#3220).
--
--              A message dead-lettered because the build that received it had no serializer registration for its type
--              (MessageFailureReason.SerializerRegistrationMissing, 36) is held on that build, where every retry fails the
--              same way. The generation replay a new build runs re-offers PENDING rows only (051: held rows belong to the
--              canary campaigns), and the startup campaign is off by default, so after the fixed build shipped such a pile
--              waited for an operator.
--
--                wh_replay_held_dead_letters_for_generation  new: re-offers every held row of one of p_reasons that an
--                                 earlier build dead-lettered, with its recovery attempts cleared and its due time
--                                 staggered across p_stagger_minutes, appending the current generation to
--                                 retried_on_generations, and returns how many it re-offered. Once per message: a row
--                                 already replayed on a build other than its own, and a row whose message dead-lettered
--                                 for the same reason on another build (the replay that failed the same way), are left
--                                 held, as are rows an operator holds (operator_disposition 2 or 3, held_by_operator).
--
--              Bounded: the recovery worker gives a replayed row of an earlier build one attempt. A replay that fails the
--              same way writes a new dead letter on the current build, which this function never re-offers (its message
--              already dead-lettered for the reason on another build), and the re-entry's trigger holds the replayed row
--              under an operator hold (236). Nothing loops.
--
--              Cost: called once per recovery worker start, never on a hot path. The held rows of a reason are found
--              through wh_dead_letters_reason_status_idx (failure_reason, recovery_status); each candidate's siblings
--              through wh_dead_letters_source_lookup_idx (source_table, source_id, generation).
--
--              Rolling deploys: a new function, so an instance on an earlier release never calls it and keeps its
--              behavior; a row this release re-offers is due like any pending row, and an earlier release, which has no
--              rule for reason 36, recovers it under its Unknown rule.
--
--              Number 1540: in the range reserved for this round's issue #3220 C# work (1540 to 1544).
--
-- Reversal: reversible (the down file drops the function)
-- Dependencies: 050 (wh_dead_letters), 120 (wh_dead_letters_source_lookup_idx), 971 (held_by_operator)
-- Objects: wh_replay_held_dead_letters_for_generation
-- Constants: none.

SELECT __SCHEMA__.drop_all_overloads('wh_replay_held_dead_letters_for_generation');

-- wh_replay_held_dead_letters_for_generation: new in 1540 (#3220).
-- <docs>operations/dead-letter-queue/recovery#a-missing-registration-is-replayed-after-a-deploy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MissingRegistrationReplaySqlTests.cs:AHeldRowOfAnEarlierBuild_IsReOffered_WithItsAttemptsClearedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MissingRegistrationReplaySqlTests.cs:ARowTheReplayMustLeaveHeld_StaysHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MissingRegistrationReplaySqlTests.cs:AReplayThatFailedTheSameWay_IsNeverReplayedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MissingRegistrationReplaySqlTests.cs:TheReplay_IsOncePerGeneration_AndStaggeredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MissingRegistrationReplayIntegrationTests.cs:AMessageDeadLetteredForAMissingRegistration_IsHandledAfterTheFixedBuildStarts_WithNoOperatorActionAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_replay_held_dead_letters_for_generation(
  p_current_generation TEXT,
  p_reasons INTEGER[],
  p_stagger_minutes INTEGER DEFAULT 0
) RETURNS INTEGER AS $$
DECLARE
  v_count INTEGER;
BEGIN
  UPDATE __SCHEMA__.wh_dead_letters dl
  SET recovery_status = 0,  -- Pending
      recovery_attempts = 0,
      next_recovery_at = NOW() + (random() * make_interval(mins => GREATEST(p_stagger_minutes, 0))),
      retried_on_generations = array_append(dl.retried_on_generations, p_current_generation)
  WHERE dl.recovered_at IS NULL
    AND dl.recovery_status = 2  -- HoldForReview
    AND dl.failure_reason = ANY(p_reasons)
    -- Dead-lettered by an earlier build: the build that failed it fails it the same way.
    AND dl.generation IS DISTINCT FROM p_current_generation
    AND dl.operator_disposition NOT IN (2, 3)  -- HoldIndefinitely, MarkPermanentlyFailed
    AND NOT dl.held_by_operator
    -- Never replayed on a build other than its own: the replay is once.
    AND NOT EXISTS (
      SELECT 1 FROM unnest(dl.retried_on_generations) AS replayed(generation)
      WHERE replayed.generation IS DISTINCT FROM dl.generation)
    -- Its message never dead-lettered for the same reason on another build: a replay that failed the same way.
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_dead_letters sibling
      WHERE sibling.source_table IN ('broker', dl.source_table)
        AND sibling.source_id = dl.source_id
        AND sibling.dead_letter_id <> dl.dead_letter_id
        AND sibling.failure_reason = dl.failure_reason
        AND sibling.generation IS DISTINCT FROM dl.generation);
  GET DIAGNOSTICS v_count = ROW_COUNT;
  RETURN v_count;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_replay_held_dead_letters_for_generation(TEXT, INTEGER[], INTEGER) IS
  'The replay after a deploy for held dead letters a new build can fix (1540, #3220): re-offers each held row of one of '
  'p_reasons an earlier build dead-lettered, attempts cleared and due time staggered, once per message (a row replayed '
  'before, or whose message failed for the same reason on another build, stays held; operator holds are never touched). '
  'Returns the rows re-offered. Called on recovery worker startup beside reset_dead_letters_for_generation.';
