-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1821_ARunsEventsAreReadByItsStream.sql
-- Date: 2026-12-29
-- Description: Whether a run ended is read from that run's events, whatever the table's statistics say (#3405).
--
--                wh_unclosed_run_candidates   (last word 1791) the delta: the newest event that ends or opens a run is looked
--                                 for in the stream's own events, read by the stream. 1791 joined the event store to the
--                                 ending event types, which left the planner free to read by type: with missing or stale
--                                 statistics it read every ending event in the store, once for each stream picked.
--
--              What it answers, checks and writes is unchanged.
--
--              Cost: a maintenance path. For each of the at most p_limit streams picked, one index scan of its own events,
--              newest first up to the newest that ends or opens a run, or all of them where the planner sorts a short stream.
--
--              Rolling deploys: the signature and the answers are unchanged, so instances of either release call it alike.
--
-- Reversal: reversible (the down file restores 1791's definition verbatim)
-- Dependencies: 1791 (the function, copied whole with the change above)
-- Objects: wh_unclosed_run_candidates
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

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
    -- The newest event that ends a run of this type or opens one again; NULL when the stream holds neither. OFFSET 0 reads
    -- the stream's events by the stream, and only then asks what each one is: joined to the event types, the read could be
    -- planned by type instead, which is every ending event in the store, once per stream (#3405).
    SELECT h.reopens
    FROM (
      SELECT es.version,
             (SELECT COALESCE(e.reopens, TRUE)
              FROM unnest(p_ending_stream_types, p_ending_event_types, p_ending_reopens) AS e(stream_type, event_type, reopens)
              WHERE e.stream_type = u.stream_type AND e.event_type = es.event_type
              LIMIT 1) AS reopens
      FROM __SCHEMA__.wh_event_store es
      WHERE es.stream_id = u.stream_id
      ORDER BY es.version DESC
      OFFSET 0
    ) h
    WHERE h.reopens IS NOT NULL
    ORDER BY h.version DESC
    LIMIT 1
  ) newest ON TRUE
  ORDER BY u.n;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_unclosed_run_candidates(
  TIMESTAMPTZ, INTEGER, INTERVAL, TEXT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[], TEXT[], TEXT[], BOOLEAN[]) IS
  '1821 (#3405), 1791 (#3355): the run streams a whole-stream end-of-life trigger would pick but for their missing closed claim, quiet for '
  'p_grace, least recently appended first, of the at most p_limit picked, each with what its events say of its run: 1 ended, '
  '2 open (nothing ends it, or something opened it again since), 3 ended with a message of its stream still waiting. Checks '
  'what each picked stream is (#3359): another type''s run is corrected and held, and not returned; nothing else is written. '
  'Returns nothing until an instance has declared its runs.';
