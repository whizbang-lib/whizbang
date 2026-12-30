-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1835_APolicyPickReadsOnlyTheStreamsItsPoliciesReach.sql
-- Date: 2026-12-28
-- Description: Picking the streams an end-of-life policy ends reads those streams, not the lifecycle ledger (#3383).
--
--              A pick read the whole ledger twice: once for open streams recorded as another event of a run (1790, #3359),
--              usually to find none, and once to sort every stream past its policy for the few it returns. On a ledger of two
--              million streams that ran into the command timeout, and the step ended nothing.
--
--                idx_stream_lifecycle_open_type   (new, built concurrently by the framework index step after the
--                                 migrations, ConcurrentIndexBuild.FrameworkIndexes) the open streams with no disposition
--                                 scheduled, by type and then by first append.
--                _wh_pick_policy_streams   (last word 1790) the delta: once the index is valid, an index range per policy, up
--                                 to a bound on the first append. Nothing keeps the streams in the order they are returned
--                                 (their newest append), because an index on that would be written by appends. But a stream's
--                                 newest append is never before its first, so the first-append order bounds it: see the body.
--                wh_stream_policy_candidates   (last word 1790) the delta: the streams recorded as another event of a run are
--                                 looked up by the index, per declared name. They are still asked for on every call, and every
--                                 picked stream is still checked: what a run is, and who may end it, is as 1790 left it.
--
--              Until the index is valid, and on a host that does not build the framework's indexes, both read as 1790's did.
--              What is picked, in what order and by which trigger is the same either way.
--
--              Cost: a maintenance path. A pick reads up to four times its limit per policy, then the streams first appended to
--              before the bound: about what it returns when streams are short-lived, and never a stream outside the policies'
--              types. A version cap or a tenant byte cap can only be judged stream by stream, so a type with one is read
--              whole. The index costs an append nothing: its columns (the type, the first append) and its predicate's (state,
--              sealed_at, disposition_due_at) are ones an append writes back unchanged, so the append stays heap-only. A
--              stream's first event adds one entry, and its seal, its schedule or its archive takes it out.
--
--              Rolling deploys: the signatures and the answers are unchanged, so instances of either release call them alike.
--
-- Reversal: reversible (the down file restores 1790's two functions verbatim; the index is the framework's and stays)
-- Dependencies: 260 (wh_stream_lifecycle), 1790 (the two functions, copied whole with the changes above), 1791 (which calls
--               the pick)
-- Objects: _wh_pick_policy_streams, wh_stream_policy_candidates
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_pick_policy_streams');

-- The streams a trigger picks by their recorded type: 896's wh_stream_policy_candidates, whole, under its own name. Only
-- wh_stream_policy_candidates may call it, because the recorded type of what it returns is not yet checked.
-- 1835 (#3383): once idx_stream_lifecycle_open_type is valid, read by it: for each policy, the open streams of its type
-- first appended to early enough to be among the ones returned. The same streams, in the same order.
-- <docs>fundamentals/events/archive-store#run-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:ARunTypeSharedBySeveralRuns_PicksEachRunOnlyOnceOneOfTheirClosedClaimsExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AnInstanceOfTheVersionBefore_StillCallsTheCandidatesWithOnePrefixPerPolicy_AndGetsWhatItAlwaysGotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AWholeStreamTrigger_LeavesAnOpenRun_AndPicksItOnceItsClosedClaimExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheVersionCap_StillCutsAnOpenRunsPrefix_WhichLeavesItAppendableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:WithNoRunType_TheCandidatesReadOnlyTheLifecycleLedger_AndARunTypeAddsOnlyTheClaimsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheCandidateFunction_HasOneOverload_AndAnInstanceBeforeThisVersion_StillCallsItWithSevenArgumentsAsync</tests>
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/RunStreamTypeGuardTests.cs:NoDestructionPath_TakesAStreamByItsRecordedTypeAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyPickCostSqlTests.cs:APick_ReadsWhatItReturns_NotTheLedger_HoweverItIsPlannedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyPickCostSqlTests.cs:ThePick_IsWhatItWasBeforeTheIndex_ForEveryTriggerAndLimitAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_pick_policy_streams(
  p_now TIMESTAMPTZ,
  p_limit INTEGER,
  p_stream_types TEXT[],
  p_idle_ttl_us BIGINT[],
  p_max_age_us BIGINT[],
  p_keep_tail_versions BIGINT[],
  p_tenant_byte_caps BIGINT[],
  p_closed_claim_prefixes TEXT[] DEFAULT NULL,
  p_closed_claim_types TEXT[] DEFAULT NULL)
RETURNS TABLE(candidate_stream_id UUID, candidate_stream_type TEXT, end_of_life_trigger INTEGER, candidate_last_version BIGINT,
              through_version BIGINT) AS $$
DECLARE
  -- 1835 (#3383): built by the framework after the migrations. Until it is valid, 1790's one pass over the ledger.
  v_index REGCLASS := to_regclass('__SCHEMA__.idx_stream_lifecycle_open_type');
  v_through TIMESTAMPTZ;
BEGIN
  IF v_index IS NULL OR NOT EXISTS (
       SELECT 1 FROM pg_index i WHERE i.indexrelid = v_index AND i.indisvalid AND i.indisready) THEN
    RETURN QUERY
    WITH run_claim AS (
      -- Each closed claim prefix with the stream type it belongs to; with no types given, the policy at the same position.
      SELECT r.stream_type, r.closed_prefix
      FROM unnest(COALESCE(p_closed_claim_types, p_stream_types), p_closed_claim_prefixes) AS r(stream_type, closed_prefix)
      WHERE r.stream_type IS NOT NULL
        AND r.closed_prefix IS NOT NULL
    ),
    policy AS (
      -- closed_prefixes is NULL for a type that is not a run.
      SELECT p.stream_type, p.idle_us, p.age_us, p.keep_tail, p.byte_cap,
             (SELECT array_agg(DISTINCT rc.closed_prefix) FROM run_claim rc WHERE rc.stream_type = p.stream_type) AS closed_prefixes
      FROM unnest(p_stream_types, p_idle_ttl_us, p_max_age_us, p_keep_tail_versions, p_tenant_byte_caps)
        AS p(stream_type, idle_us, age_us, keep_tail, byte_cap)
    ),
    open_stream AS (
      SELECT l.stream_id, l.stream_type, l.tenant, l.first_appended_at, l.last_appended_bucket, l.last_version, l.approx_bytes,
             l.truncated_through_version, p.idle_us, p.age_us, p.keep_tail, p.byte_cap, p.closed_prefixes
      FROM __SCHEMA__.wh_stream_lifecycle l
      JOIN policy p ON p.stream_type = l.stream_type
      WHERE l.state = 'Active'
        AND l.sealed_at IS NULL
        AND l.disposition_due_at IS NULL
    ),
    kept AS (
      -- Per type and tenant, the bytes of each stream and every stream appended after it: the streams whose running total
      -- passes the cap are the ones that must go for the newer ones to fit.
      SELECT s.stream_id,
             SUM(s.approx_bytes) OVER (
               PARTITION BY s.stream_type, s.tenant
               ORDER BY s.last_appended_bucket DESC, s.first_appended_at DESC, s.stream_id DESC) AS running_bytes,
             s.byte_cap
      FROM open_stream s
      WHERE s.byte_cap IS NOT NULL
    ),
    picked AS (
      -- A CASE evaluates its conditions in order and stops at the first that holds, so the claims are probed only for a
      -- stream of a run type that a whole-stream trigger would otherwise pick: one primary key probe for all its keys.
      SELECT s.stream_id, s.stream_type, s.last_appended_bucket, s.last_version, s.keep_tail,
             CASE
               WHEN s.idle_us IS NOT NULL
                    AND s.last_appended_bucket + INTERVAL '1 hour' <= p_now - s.idle_us * INTERVAL '1 microsecond'
                    AND (s.closed_prefixes IS NULL OR EXISTS (
                      SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                      WHERE c.claim_key = ANY (ARRAY(SELECT x || s.stream_id::text FROM unnest(s.closed_prefixes) AS x)))) THEN 1
               WHEN s.age_us IS NOT NULL
                    AND s.first_appended_at <= p_now - s.age_us * INTERVAL '1 microsecond'
                    AND (s.closed_prefixes IS NULL OR EXISTS (
                      SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                      WHERE c.claim_key = ANY (ARRAY(SELECT x || s.stream_id::text FROM unnest(s.closed_prefixes) AS x)))) THEN 2
               WHEN k.running_bytes > k.byte_cap
                    AND (s.closed_prefixes IS NULL OR EXISTS (
                      SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                      WHERE c.claim_key = ANY (ARRAY(SELECT x || s.stream_id::text FROM unnest(s.closed_prefixes) AS x)))) THEN 3
               WHEN s.keep_tail IS NOT NULL
                    AND s.last_version - COALESCE(s.truncated_through_version, 0) > s.keep_tail THEN 4
             END AS end_of_life_trigger
      FROM open_stream s
      LEFT JOIN kept k ON k.stream_id = s.stream_id
    )
    SELECT pk.stream_id,
           pk.stream_type,
           pk.end_of_life_trigger,
           pk.last_version,
           CASE WHEN pk.end_of_life_trigger = 4 THEN pk.last_version - pk.keep_tail END
    FROM picked pk
    WHERE pk.end_of_life_trigger IS NOT NULL
    ORDER BY pk.last_appended_bucket, pk.stream_id
    LIMIT p_limit;
    RETURN;
  END IF;

  -- The two reads below are one index range per policy. Their estimates are of types nobody has counted, and a wrong one
  -- would read the whole ledger. This function's own setting ends with it (its SET clause).
  PERFORM set_config('enable_seqscan', 'off', TRUE);

  -- The first p_limit streams in the order returned are, for any p_limit streams a trigger picks, no later than the latest of
  -- those. So take some, the ones first appended to longest ago (four times p_limit, so a few that lived long do not push
  -- the bound out), and let the p_limit-th least recently appended of them bound the read. Fewer: no bound is needed.
  WITH run_claim AS (
    -- Each closed claim prefix with the stream type it belongs to; with no types given, the policy at the same position.
    SELECT r.stream_type, r.closed_prefix
    FROM unnest(COALESCE(p_closed_claim_types, p_stream_types), p_closed_claim_prefixes) AS r(stream_type, closed_prefix)
    WHERE r.stream_type IS NOT NULL
      AND r.closed_prefix IS NOT NULL
  ),
  policy AS (
    -- closed_prefixes is NULL for a type that is not a run. reach: no stream first appended to after it meets the policy. A
    -- stream's newest append is never before its first, so one idle or old enough was first appended to that long ago; a
    -- version cap and a byte cap reach every open stream of the type.
    SELECT p.stream_type, p.idle_us, p.age_us, p.keep_tail, p.byte_cap,
           (SELECT array_agg(DISTINCT rc.closed_prefix) FROM run_claim rc WHERE rc.stream_type = p.stream_type) AS closed_prefixes,
           CASE WHEN p.keep_tail IS NOT NULL OR p.byte_cap IS NOT NULL THEN 'infinity'::timestamptz
                ELSE GREATEST(p_now - p.idle_us * INTERVAL '1 microsecond', p_now - p.age_us * INTERVAL '1 microsecond') END AS reach
    FROM unnest(p_stream_types, p_idle_ttl_us, p_max_age_us, p_keep_tail_versions, p_tenant_byte_caps)
      AS p(stream_type, idle_us, age_us, keep_tail, byte_cap)
  )
  SELECT s.last_appended_bucket + INTERVAL '1 hour' INTO v_through
  FROM policy p
  CROSS JOIN LATERAL (
    SELECT l.last_appended_bucket
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.stream_type = p.stream_type
      AND l.state = 'Active'
      AND l.sealed_at IS NULL
      AND l.disposition_due_at IS NULL
      AND l.first_appended_at <= p.reach
      AND CASE
            WHEN l.last_version - COALESCE(l.truncated_through_version, 0) > p.keep_tail THEN TRUE
            WHEN l.last_appended_bucket + INTERVAL '1 hour' <= p_now - p.idle_us * INTERVAL '1 microsecond'
                 OR l.first_appended_at <= p_now - p.age_us * INTERVAL '1 microsecond'
              THEN p.closed_prefixes IS NULL OR EXISTS (
                  SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                  WHERE c.claim_key = ANY (ARRAY(SELECT x || l.stream_id::text FROM unnest(p.closed_prefixes) AS x)))
            ELSE FALSE
          END
    ORDER BY l.first_appended_at
    LIMIT p_limit::bigint * 4
  ) s
  ORDER BY s.last_appended_bucket
  OFFSET GREATEST(p_limit, 1) - 1
  LIMIT 1;

  RETURN QUERY
  WITH run_claim AS (
    -- Each closed claim prefix with the stream type it belongs to; with no types given, the policy at the same position.
    SELECT r.stream_type, r.closed_prefix
    FROM unnest(COALESCE(p_closed_claim_types, p_stream_types), p_closed_claim_prefixes) AS r(stream_type, closed_prefix)
    WHERE r.stream_type IS NOT NULL
      AND r.closed_prefix IS NOT NULL
  ),
  policy AS (
    -- closed_prefixes is NULL for a type that is not a run. reach: no stream first appended to after it meets the policy. A
    -- stream's newest append is never before its first, so one idle or old enough was first appended to that long ago; a
    -- version cap and a byte cap reach every open stream of the type.
    SELECT p.stream_type, p.idle_us, p.age_us, p.keep_tail, p.byte_cap,
           (SELECT array_agg(DISTINCT rc.closed_prefix) FROM run_claim rc WHERE rc.stream_type = p.stream_type) AS closed_prefixes,
           CASE WHEN p.keep_tail IS NOT NULL OR p.byte_cap IS NOT NULL THEN 'infinity'::timestamptz
                ELSE GREATEST(p_now - p.idle_us * INTERVAL '1 microsecond', p_now - p.age_us * INTERVAL '1 microsecond') END AS reach
    FROM unnest(p_stream_types, p_idle_ttl_us, p_max_age_us, p_keep_tail_versions, p_tenant_byte_caps)
      AS p(stream_type, idle_us, age_us, keep_tail, byte_cap)
  ),
  open_stream AS (
    SELECT l.stream_id, p.stream_type, l.first_appended_at, l.last_appended_bucket, l.last_version,
           l.truncated_through_version, p.idle_us, p.age_us, p.keep_tail, p.closed_prefixes
    FROM policy p
    -- OFFSET 0 keeps the read an index range per policy.
    CROSS JOIN LATERAL (
      SELECT o.stream_id, o.first_appended_at, o.last_appended_bucket, o.last_version, o.truncated_through_version
      FROM __SCHEMA__.wh_stream_lifecycle o
      WHERE o.stream_type = p.stream_type
        AND o.state = 'Active'
        AND o.sealed_at IS NULL
        AND o.disposition_due_at IS NULL
        AND o.first_appended_at <= LEAST(p.reach, v_through)
      OFFSET 0
    ) l
  ),
  kept AS (
    -- Per type and tenant, the bytes of each stream and every stream appended after it: the streams whose running total
    -- passes the cap are the ones that must go for the newer ones to fit. Every open stream of the type counts.
    SELECT s.stream_id,
           SUM(s.approx_bytes) OVER (
             PARTITION BY s.stream_type, s.tenant
             ORDER BY s.last_appended_bucket DESC, s.first_appended_at DESC, s.stream_id DESC) AS running_bytes,
           s.byte_cap
    FROM (
      SELECT l.*, p.stream_type, p.byte_cap
      FROM policy p
      CROSS JOIN LATERAL (
        SELECT o.stream_id, o.tenant, o.approx_bytes, o.last_appended_bucket, o.first_appended_at
        FROM __SCHEMA__.wh_stream_lifecycle o
        WHERE o.stream_type = p.stream_type
          AND o.state = 'Active'
          AND o.sealed_at IS NULL
          AND o.disposition_due_at IS NULL
        OFFSET 0
      ) l
      WHERE p.byte_cap IS NOT NULL
    ) s
  ),
  picked AS (
    -- A CASE evaluates its conditions in order and stops at the first that holds, so the claims are probed only for a
    -- stream of a run type that a whole-stream trigger would otherwise pick: one primary key probe for all its keys.
    SELECT s.stream_id, s.stream_type, s.last_appended_bucket, s.last_version, s.keep_tail,
           CASE
             WHEN s.idle_us IS NOT NULL
                  AND s.last_appended_bucket + INTERVAL '1 hour' <= p_now - s.idle_us * INTERVAL '1 microsecond'
                  AND (s.closed_prefixes IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                    WHERE c.claim_key = ANY (ARRAY(SELECT x || s.stream_id::text FROM unnest(s.closed_prefixes) AS x)))) THEN 1
             WHEN s.age_us IS NOT NULL
                  AND s.first_appended_at <= p_now - s.age_us * INTERVAL '1 microsecond'
                  AND (s.closed_prefixes IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                    WHERE c.claim_key = ANY (ARRAY(SELECT x || s.stream_id::text FROM unnest(s.closed_prefixes) AS x)))) THEN 2
             WHEN k.running_bytes > k.byte_cap
                  AND (s.closed_prefixes IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                    WHERE c.claim_key = ANY (ARRAY(SELECT x || s.stream_id::text FROM unnest(s.closed_prefixes) AS x)))) THEN 3
             WHEN s.keep_tail IS NOT NULL
                  AND s.last_version - COALESCE(s.truncated_through_version, 0) > s.keep_tail THEN 4
           END AS end_of_life_trigger
    FROM open_stream s
    LEFT JOIN kept k ON k.stream_id = s.stream_id
  )
  SELECT pk.stream_id,
         pk.stream_type,
         pk.end_of_life_trigger,
         pk.last_version,
         CASE WHEN pk.end_of_life_trigger = 4 THEN pk.last_version - pk.keep_tail END
  FROM picked pk
  WHERE pk.end_of_life_trigger IS NOT NULL
  ORDER BY pk.last_appended_bucket, pk.stream_id
  LIMIT p_limit;
END;
$$ LANGUAGE plpgsql STABLE SET enable_seqscan = on;

COMMENT ON FUNCTION __SCHEMA__._wh_pick_policy_streams(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  '1835 (#3383, 1790''s): the streams an end-of-life trigger picks, by their recorded type, least recently appended first. '
  'Reads an index range per policy once idx_stream_lifecycle_open_type is built, one pass over the ledger until then. Called '
  'by wh_stream_policy_candidates and wh_unclosed_run_candidates (1791), each of which checks that type before it returns a stream.';

SELECT __SCHEMA__.drop_all_overloads('wh_stream_policy_candidates');

-- The open streams an end-of-life trigger picks (_wh_pick_policy_streams), less every one that is a run recorded as another
-- type: its type is corrected, so the run's own policy picks it once its hold of a day ends. The open streams typed by another
-- event of a run (its completion, stored first) are corrected first; no policy names such a type, so none ever picked them.
-- When a picked stream turned out to be a run, no stream is ended for its tenant's byte cap in this call: the run's bytes
-- were counted against it. Returns nothing until an instance has declared which stream types are runs.
-- <docs>fundamentals/events/archive-store#run-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:ARunTypeSharedBySeveralRuns_PicksEachRunOnlyOnceOneOfTheirClosedClaimsExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AnInstanceOfTheVersionBefore_StillCallsTheCandidatesWithOnePrefixPerPolicy_AndGetsWhatItAlwaysGotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AWholeStreamTrigger_LeavesAnOpenRun_AndPicksItOnceItsClosedClaimExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheVersionCap_StillCutsAnOpenRunsPrefix_WhichLeavesItAppendableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:WithNoRunType_TheCandidatesReadOnlyTheLifecycleLedger_AndARunTypeAddsOnlyTheClaimsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheCandidateFunction_HasOneOverload_AndAnInstanceBeforeThisVersion_StillCallsItWithSevenArgumentsAsync</tests>
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ARunStoredWithAnItemEventFirst_IsNotPurgedByTheItemPolicy_HoweverOldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:TheSameRun_IsArchivedByTheRunsOwnPolicy_OnceItIsClosedAndIdle_AndNotBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:AnOrdinaryItemStream_IsStillPurgedOnTime_AndNotBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:AnOlderInstanceRunningBesideANewerOne_CannotPurgeARunTheNewerOneCorrectedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ARunTypedByAnotherOfItsEvents_IsArchivedByTheRunsPolicyOnceClosedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ARunCountedAgainstTheItemsByteCap_EndsNoItemStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyPickCostSqlTests.cs:APick_ReadsWhatItReturns_NotTheLedger_HoweverItIsPlannedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyPickCostSqlTests.cs:AStreamTypedAsAnotherEventOfARun_AfterNothingWasLeftToCorrect_IsStillCorrectedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_stream_policy_candidates(
  p_now TIMESTAMPTZ,
  p_limit INTEGER,
  p_stream_types TEXT[],
  p_idle_ttl_us BIGINT[],
  p_max_age_us BIGINT[],
  p_keep_tail_versions BIGINT[],
  p_tenant_byte_caps BIGINT[],
  p_closed_claim_prefixes TEXT[] DEFAULT NULL,
  p_closed_claim_types TEXT[] DEFAULT NULL)
RETURNS TABLE(candidate_stream_id UUID, candidate_stream_type TEXT, end_of_life_trigger INTEGER, candidate_last_version BIGINT,
              through_version BIGINT) AS $$
DECLARE
  v_ids UUID[];
  v_types TEXT[];
  v_triggers INTEGER[];
  v_last_versions BIGINT[];
  v_through_versions BIGINT[];
  v_runs UUID[];
  v_mistyped UUID[];
BEGIN
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Declared') THEN
    RETURN;
  END IF;

  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind <> 'Declared') THEN
    RETURN QUERY
    SELECT c.* FROM __SCHEMA__._wh_pick_policy_streams(p_now, p_limit, p_stream_types, p_idle_ttl_us, p_max_age_us,
      p_keep_tail_versions, p_tenant_byte_caps, p_closed_claim_prefixes, p_closed_claim_types) c;
    RETURN;
  END IF;

  IF EXISTS (
       SELECT 1 FROM pg_index i
       WHERE i.indexrelid = to_regclass('__SCHEMA__.idx_stream_lifecycle_open_type') AND i.indisvalid AND i.indisready) THEN
    -- 1835 (#3383): one index lookup per declared event name, so asking costs next to nothing once no such stream is left,
    -- and it is still asked every time, because an instance or an append may type one so at any time.
    PERFORM set_config('enable_seqscan', 'off', TRUE);
    v_mistyped := ARRAY(
      SELECT s.stream_id
      FROM (
        SELECT d.name FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Event'
        EXCEPT
        SELECT d.stream_type FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Event'
      ) n
      CROSS JOIN LATERAL (
        SELECT l.stream_id
        FROM __SCHEMA__.wh_stream_lifecycle l
        WHERE l.stream_type = n.name
          AND l.state = 'Active'
          AND l.sealed_at IS NULL
          AND l.disposition_due_at IS NULL
        LIMIT p_limit
      ) s
      LIMIT p_limit);
    PERFORM set_config('enable_seqscan', 'on', TRUE);
  ELSE
    v_mistyped := ARRAY(
      SELECT l.stream_id
      FROM __SCHEMA__.wh_stream_lifecycle l
      WHERE l.state = 'Active'
        AND l.sealed_at IS NULL
        AND l.disposition_due_at IS NULL
        AND l.stream_type = ANY(ARRAY(
          SELECT d.name FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Event'
          EXCEPT
          SELECT d.stream_type FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Event'))
      LIMIT p_limit);
  END IF;
  PERFORM 1 FROM __SCHEMA__._wh_correct_run_stream_types(v_mistyped, p_now);

  SELECT array_agg(c.candidate_stream_id ORDER BY c.n), array_agg(c.candidate_stream_type ORDER BY c.n),
         array_agg(c.end_of_life_trigger ORDER BY c.n), array_agg(c.candidate_last_version ORDER BY c.n),
         array_agg(c.through_version ORDER BY c.n)
    INTO v_ids, v_types, v_triggers, v_last_versions, v_through_versions
  FROM __SCHEMA__._wh_pick_policy_streams(p_now, p_limit, p_stream_types, p_idle_ttl_us, p_max_age_us,
      p_keep_tail_versions, p_tenant_byte_caps, p_closed_claim_prefixes, p_closed_claim_types)
    WITH ORDINALITY AS c(candidate_stream_id, candidate_stream_type, end_of_life_trigger, candidate_last_version, through_version, n);

  v_runs := ARRAY(SELECT r.run_stream_id FROM __SCHEMA__._wh_correct_run_stream_types(v_ids, p_now) r);

  RETURN QUERY
  SELECT c.sid, c.stype, c.trig, c.last_version, c.through
  FROM unnest(v_ids, v_types, v_triggers, v_last_versions, v_through_versions) WITH ORDINALITY
    AS c(sid, stype, trig, last_version, through, n)
  WHERE c.sid <> ALL(v_runs)
    AND (c.trig <> 3 OR cardinality(v_runs) = 0)
  ORDER BY c.n;
END;
$$ LANGUAGE plpgsql SET enable_seqscan = on;

COMMENT ON FUNCTION __SCHEMA__.wh_stream_policy_candidates(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  'The open streams an end-of-life policy trigger picks (#1740, #2765, #2772): 1 IdleTtl, 2 MaxAge, 3 TenantByteCap, '
  '4 VersionCap (with the prefix''s last version), least recently appended first. A stream of a run type is picked by 1, 2 or '
  '3 only once one of its type''s closed claims exists. 1790 (#3359): never returns a run recorded as another type; it '
  'corrects the type instead. Returns nothing until an instance has declared which stream types are runs.';
