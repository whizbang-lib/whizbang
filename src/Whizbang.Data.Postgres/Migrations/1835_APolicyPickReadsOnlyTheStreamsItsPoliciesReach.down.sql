-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1835_APolicyPickReadsOnlyTheStreamsItsPoliciesReach.sql: _wh_pick_policy_streams and wh_stream_policy_candidates as
-- 1790 defined them, each whole, with 1791's comment on the first. idx_stream_lifecycle_open_type is the framework's, not a
-- migration's, and stays; no function restored here reads by it.

SELECT __SCHEMA__.drop_all_overloads('_wh_pick_policy_streams');

-- The streams a trigger picks by their recorded type: 896's wh_stream_policy_candidates, whole, under its own name. Only
-- wh_stream_policy_candidates may call it, because the recorded type of what it returns is not yet checked.
-- <docs>fundamentals/events/archive-store#run-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:ARunTypeSharedBySeveralRuns_PicksEachRunOnlyOnceOneOfTheirClosedClaimsExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AnInstanceOfTheVersionBefore_StillCallsTheCandidatesWithOnePrefixPerPolicy_AndGetsWhatItAlwaysGotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AWholeStreamTrigger_LeavesAnOpenRun_AndPicksItOnceItsClosedClaimExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheVersionCap_StillCutsAnOpenRunsPrefix_WhichLeavesItAppendableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:WithNoRunType_TheCandidatesReadOnlyTheLifecycleLedger_AndARunTypeAddsOnlyTheClaimsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheCandidateFunction_HasOneOverload_AndAnInstanceBeforeThisVersion_StillCallsItWithSevenArgumentsAsync</tests>
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/RunStreamTypeGuardTests.cs:NoDestructionPath_TakesAStreamByItsRecordedTypeAloneAsync</tests>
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
BEGIN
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
END;
$$ LANGUAGE plpgsql STABLE;


COMMENT ON FUNCTION __SCHEMA__._wh_pick_policy_streams(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  '1790 (#3359): 896''s pick of the streams an end-of-life trigger picks, by their recorded type. Called by '
  'wh_stream_policy_candidates only, which checks that type before it returns a stream.';

COMMENT ON FUNCTION __SCHEMA__._wh_pick_policy_streams(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  '1790 (#3359): 896''s pick of the streams an end-of-life trigger picks, by their recorded type. Called by '
  'wh_stream_policy_candidates and wh_unclosed_run_candidates (1791), each of which checks that type before it returns a stream.';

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

  PERFORM 1 FROM __SCHEMA__._wh_correct_run_stream_types(ARRAY(
    SELECT l.stream_id
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.state = 'Active'
      AND l.sealed_at IS NULL
      AND l.disposition_due_at IS NULL
      AND l.stream_type = ANY(ARRAY(
        SELECT d.name FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Event'
        EXCEPT
        SELECT d.stream_type FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Event'))
    LIMIT p_limit), p_now);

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
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_stream_policy_candidates(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  'The open streams an end-of-life policy trigger picks (#1740, #2765, #2772): 1 IdleTtl, 2 MaxAge, 3 TenantByteCap, '
  '4 VersionCap (with the prefix''s last version), least recently appended first. A stream of a run type is picked by 1, 2 or '
  '3 only once one of its type''s closed claims exists. 1790 (#3359): never returns a run recorded as another type; it '
  'corrects the type instead. Returns nothing until an instance has declared which stream types are runs.';
