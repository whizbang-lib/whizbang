-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1791_ARunThatEndedBeforeClosedClaimsIsFound.sql
-- Date: 2026-12-27
-- Description: A run that finished before the framework took closed claims can be ended by its policy (#3355).
--
--              Since 895 (#2765) a whole-stream trigger picks a run stream only once the run's closed claim exists. A run that
--              ended on an earlier release has none and nothing takes one afterwards, so its stream was kept for good.
--
--                wh_unclosed_run_candidates  new. The run streams a whole-stream trigger would pick but for the missing
--                                 claim, each with what its own events say: 1 the run ended and nothing waits to be done on
--                                 it, 2 it is open (nothing ends it, or something opened it again since), 3 it ended and a
--                                 message of its stream still waits.
--
--              It is a path that ends streams, so it checks what each stream is before it answers, as the three of 1790 do
--              (#3359). It takes the pick from _wh_pick_policy_streams, which goes by the recorded type, limited; asks
--              _wh_correct_run_stream_types about those streams alone; and leaves out every one that is another type's run,
--              which is thereby corrected and held for a day. That is the only thing it can write, so it is VOLATILE. A stream
--              corrected before is on hold, which the pick passes over. Until an instance has declared its runs it answers
--              nothing. wh_stream_policy_candidates cannot supply the pick: it first corrects streams of its own choosing,
--              and it would have to be asked with no limit, since the runs wanted here are the ones it leaves out.
--
--              No claim is written for such a run. A closed claim is also what the closed-run scan (904, 972) arms a reclaim
--              from, by an event appended to the run's stream, and what refuses new work on a run; writing one long after
--              the run would do both. The answer is read from the stream each time instead, so a run opened again after it
--              ended is never taken for an ended one.
--
--              Rolling deploys: an instance of an earlier release does not call it and goes on leaving these streams alone.
--
--              Cost: a maintenance path. One read of the lifecycle ledger's rows of the run types, the pick every policy
--              makes. Everything else is of the at most p_limit streams picked: the check of what each is, one primary key
--              probe for its closed claim, one for a waiting message in each queue, and its events, newest first, by the
--              stream's version index, up to the newest that ends or opens a run. The limit counts the streams picked, so a
--              call may answer fewer: a closed run among them is wh_stream_policy_candidates' to answer, in the same cycle.
--              The disposition step puts a run it finds open off for a day, so one that never ends costs one read a day.
--
-- Reversal: reversible (the down file drops the function; it holds no data)
-- Dependencies: 060 (wh_unique_emission_claims), 162 (wh_inbox_state), 260 (wh_stream_lifecycle), 1790
--               (wh_run_stream_declarations, _wh_pick_policy_streams, _wh_correct_run_stream_types)
-- Objects: wh_unclosed_run_candidates
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_unclosed_run_candidates');

-- <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:ARunWhoseStreamShowsItEnded_IsFoundOncePastItsTrigger_AndNotBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:ARunWithNoEnding_OrOpenedAgainSince_IsOpenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:ARunThatEnded_WithAMessageStillWaiting_HasWorkPendingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:AClosedRun_AndARunQuietForLessThanTheGrace_AreNotAsked_AndNoMoreThanTheLimitAreAsync</tests>
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:HoweverManyRunsAreUnclosed_OneCallReadsNoMoreStreamsThanItsLimitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:OneCall_ChangesNoLedgerRow_ButThatOfARunRecordedAsAnotherTypeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:ARunJustCorrected_IsNotFoundBeforeItsHoldIsOverAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:UntilAnInstanceHasDeclaredItsRuns_NothingIsFoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/RunStreamTypeGuardTests.cs:NoDestructionPath_TakesAStreamByItsRecordedTypeAloneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unclosed_run_candidates(
  p_now TIMESTAMPTZ,
  p_limit INTEGER,
  p_grace INTERVAL,
  p_stream_types TEXT[],
  p_idle_ttl_us BIGINT[],
  p_max_age_us BIGINT[],
  p_tenant_byte_caps BIGINT[],
  p_closed_claim_types TEXT[],
  p_closed_claim_prefixes TEXT[],
  p_ending_stream_types TEXT[],
  p_ending_event_types TEXT[],
  p_ending_reopens BOOLEAN[])
RETURNS TABLE(run_stream_id UUID, run_stream_type TEXT, end_of_life_trigger INTEGER, run_last_version BIGINT, run_state INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_ids UUID[];
  v_types TEXT[];
  v_triggers INTEGER[];
  v_last_versions BIGINT[];
  v_runs UUID[];
BEGIN
  -- 1790 (#3359): until an instance has declared which stream types are runs, no recorded type can be trusted.
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Declared') THEN
    RETURN;
  END IF;

  -- The triggers, told of no closed claim, so an open run is picked like any other stream; no version cap, which an open
  -- run's stream already takes.
  SELECT array_agg(c.candidate_stream_id ORDER BY c.n), array_agg(c.candidate_stream_type ORDER BY c.n),
         array_agg(c.end_of_life_trigger ORDER BY c.n), array_agg(c.candidate_last_version ORDER BY c.n)
    INTO v_ids, v_types, v_triggers, v_last_versions
  FROM __SCHEMA__._wh_pick_policy_streams(
         p_now, p_limit, p_stream_types, p_idle_ttl_us, p_max_age_us,
         array_fill(NULL::BIGINT, ARRAY[cardinality(p_stream_types)]), p_tenant_byte_caps)
    WITH ORDINALITY AS c(candidate_stream_id, candidate_stream_type, end_of_life_trigger, candidate_last_version, through_version, n);

  -- 1790 (#3359): what each picked stream is, from what it holds. One that is another type's run is not answered.
  v_runs := ARRAY(SELECT r.run_stream_id FROM __SCHEMA__._wh_correct_run_stream_types(v_ids, p_now) r);

  RETURN QUERY
  WITH unclosed AS MATERIALIZED (
    SELECT c.stream_id, c.stream_type, c.picked_by, c.last_version, c.n
    FROM unnest(v_ids, v_types, v_triggers, v_last_versions) WITH ORDINALITY AS c(stream_id, stream_type, picked_by, last_version, n)
    JOIN __SCHEMA__.wh_stream_lifecycle l ON l.stream_id = c.stream_id
    WHERE c.stream_id <> ALL(v_runs)
      -- As 1790: a run counted against a byte cap that was not its own may be why these were picked.
      AND (c.picked_by <> 3 OR cardinality(v_runs) = 0)
      AND l.last_appended_bucket + INTERVAL '1 hour' <= p_now - p_grace
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims k
        WHERE k.claim_key = ANY (ARRAY(
          SELECT r.prefix || c.stream_id::text
          FROM unnest(p_closed_claim_types, p_closed_claim_prefixes) AS r(stream_type, prefix)
          WHERE r.stream_type = c.stream_type)))
  )
  SELECT u.stream_id, u.stream_type, u.picked_by, u.last_version,
         CASE
           WHEN newest.reopens IS DISTINCT FROM FALSE THEN 2
           WHEN EXISTS (
                  SELECT 1 FROM __SCHEMA__.wh_outbox o WHERE o.stream_id = u.stream_id AND o.processed_at IS NULL)
             OR EXISTS (
                  SELECT 1 FROM __SCHEMA__.wh_inbox_state i WHERE i.stream_id = u.stream_id AND i.processed_at IS NULL) THEN 3
           ELSE 1
         END
  FROM unclosed u
  LEFT JOIN LATERAL (
    -- The newest event that ends a run of this type or opens one again; NULL when the stream holds neither.
    SELECT e.reopens
    FROM __SCHEMA__.wh_event_store es
    JOIN unnest(p_ending_stream_types, p_ending_event_types, p_ending_reopens) AS e(stream_type, event_type, reopens)
      ON e.stream_type = u.stream_type AND e.event_type = es.event_type
    WHERE es.stream_id = u.stream_id
    ORDER BY es.version DESC
    LIMIT 1
  ) newest ON TRUE
  ORDER BY u.n;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_unclosed_run_candidates(
  TIMESTAMPTZ, INTEGER, INTERVAL, TEXT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[], TEXT[], TEXT[], BOOLEAN[]) IS
  '1791 (#3355): the run streams a whole-stream end-of-life trigger would pick but for their missing closed claim, quiet for '
  'p_grace, least recently appended first, of the at most p_limit picked, each with what its events say of its run: 1 ended, '
  '2 open (nothing ends it, or something opened it again since), 3 ended with a message of its stream still waiting. Checks '
  'what each picked stream is (#3359): another type''s run is corrected and held, and not returned; nothing else is written. '
  'Returns nothing until an instance has declared its runs.';

COMMENT ON FUNCTION __SCHEMA__._wh_pick_policy_streams(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  '1790 (#3359): 896''s pick of the streams an end-of-life trigger picks, by their recorded type. Called by '
  'wh_stream_policy_candidates and wh_unclosed_run_candidates (1791), each of which checks that type before it returns a stream.';
