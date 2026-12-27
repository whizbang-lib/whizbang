-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1750_ARunThatEndedBeforeClosedClaimsIsFound.sql
-- Date: 2026-12-27
-- Description: A run that finished before the framework took closed claims can be ended by its policy (#3355).
--
--              Since 895 (#2765) a whole-stream trigger picks a run stream only once the run's closed claim exists. A run that
--              ended on an earlier release has none and nothing takes one afterwards, so its stream was kept for good.
--
--                wh_unclosed_run_candidates  new, read only. The run streams a whole-stream trigger would pick but for the
--                                 missing claim, each with what its own events say: 1 the run ended and nothing waits to be
--                                 done on it, 2 it is open (nothing ends it, or something opened it again since), 3 it
--                                 ended and a message of its stream still waits.
--
--              No claim is written for such a run. A closed claim is also what the closed-run scan (904, 972) arms a reclaim
--              from, by an event appended to the run's stream, and what refuses new work on a run; writing one long after
--              the run would do both. The answer is read from the stream each time instead, so a run opened again after it
--              ended is never taken for an ended one.
--
--              Rolling deploys: an instance of an earlier release does not call it and goes on leaving these streams alone.
--
--              Cost: a maintenance path. The triggers are 896's own function, over the lifecycle ledger; the claims are one
--              primary key probe per such stream; the events of at most p_limit streams are read, newest first, by the
--              stream's version index, up to the newest event that ends or opens a run. The disposition step puts a run it
--              finds open off for a day, so one that never ends costs one read a day.
--
-- Reversal: reversible (the down file drops the function; it holds no data)
-- Dependencies: 060 (wh_unique_emission_claims), 162 (wh_inbox_state), 260 (wh_stream_lifecycle), 896
--               (wh_stream_policy_candidates, called with no closed claim prefix)
-- Objects: wh_unclosed_run_candidates
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_unclosed_run_candidates');

-- <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:ARunWhoseStreamShowsItEnded_IsFoundOncePastItsTrigger_AndNotBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:ARunWithNoEnding_OrOpenedAgainSince_IsOpenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:ARunThatEnded_WithAMessageStillWaiting_HasWorkPendingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs:AClosedRun_AndARunQuietForLessThanTheGrace_AreNotAsked_AndNoMoreThanTheLimitAreAsync</tests>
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
BEGIN
  RETURN QUERY
  WITH unclosed AS MATERIALIZED (
    -- The triggers' own function, told of no run type, so an open run is picked like any other stream; no version cap,
    -- which an open run's stream already takes.
    SELECT c.candidate_stream_id AS stream_id, c.candidate_stream_type AS stream_type, c.end_of_life_trigger AS picked_by,
           c.candidate_last_version AS last_version, l.last_appended_bucket AS bucket
    FROM __SCHEMA__.wh_stream_policy_candidates(
           p_now, NULL, p_stream_types, p_idle_ttl_us, p_max_age_us,
           array_fill(NULL::BIGINT, ARRAY[cardinality(p_stream_types)]), p_tenant_byte_caps) c
    JOIN __SCHEMA__.wh_stream_lifecycle l ON l.stream_id = c.candidate_stream_id
    WHERE l.last_appended_bucket + INTERVAL '1 hour' <= p_now - p_grace
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims k
        WHERE k.claim_key = ANY (ARRAY(
          SELECT r.prefix || c.candidate_stream_id::text
          FROM unnest(p_closed_claim_types, p_closed_claim_prefixes) AS r(stream_type, prefix)
          WHERE r.stream_type = c.candidate_stream_type)))
    ORDER BY l.last_appended_bucket, c.candidate_stream_id
    LIMIT p_limit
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
  ORDER BY u.bucket, u.stream_id;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_unclosed_run_candidates(
  TIMESTAMPTZ, INTEGER, INTERVAL, TEXT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[], TEXT[], TEXT[], BOOLEAN[]) IS
  '1750 (#3355): the run streams a whole-stream end-of-life trigger would pick but for their missing closed claim, quiet for '
  'p_grace, least recently appended first, at most p_limit, each with what its events say of its run: 1 ended, 2 open '
  '(nothing ends it, or something opened it again since), 3 ended with a message of its stream still waiting. Reads only.';
