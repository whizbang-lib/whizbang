-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 896_ARunStreamTypeSharedBySeveralRunsIsClosedByAnyOfTheirClaims.sql
-- Date: 2026-12-03
-- Description: A run stream type shared by several runs is closed for a run once any of their closed claims exists for
--              it (#2772).
--
--              Several sagas can share one initiated event, so their runs share one run stream type while each saga's
--              closed claim has its own prefix (saga-closed:{sagaName}:{sagaId}). 895's wh_stream_policy_candidates
--              takes one prefix per policy, so only one saga's runs could ever read as closed; the others' closed runs
--              were never picked by IdleTtl, MaxAge or TenantByteCap. This redefinition takes the prefixes as pairs: a
--              new last argument, p_closed_claim_types, names the stream type of each element of p_closed_claim_prefixes,
--              so a type may carry several. A run stream (a type with at least one prefix) is picked by a whole-stream
--              trigger once any of its type's prefixes followed by its stream id exists as a claim.
--
--              Rolling deploys. p_closed_claim_types defaults to NULL, and with it NULL the prefixes pair with
--              p_stream_types element by element, exactly as 895 read them, so an instance of 895 (8 arguments) and one
--              before it (7 arguments) still get the candidates they always got. One overload, as every framework
--              function has.
--
--              Cost. With no run type (no prefix) the candidates read the lifecycle ledger alone, as before. A run type
--              adds, per stream a whole-stream trigger would pick, one probe of the wh_unique_emission_claims primary key
--              for the stream's keys (claim_key = ANY of the type's prefixes followed by the stream id). A maintenance
--              path; nothing here touches a claim, inbox, outbox or emit path.
--
--              Number 896: above develop's 895 and every open pull request's migration (882).
--
-- Dependencies: 060 (wh_unique_emission_claims), 260 (wh_stream_lifecycle), 280 (disposition_due_at), 895
--               (wh_stream_policy_candidates, redefined here with a 9th argument that defaults to NULL)
-- Objects: wh_stream_policy_candidates
-- Reversal: reversible (the down file restores 895's function; it holds no data)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_stream_policy_candidates');

-- The open streams an end-of-life trigger picks, as 895's function picks them, except that the closed claim prefixes come
-- as pairs: p_closed_claim_prefixes[i] belongs to the stream type p_closed_claim_types[i], or, with p_closed_claim_types
-- NULL (an instance of 895), to p_stream_types[i]. A stream of a type with at least one prefix (a run type) is picked by
-- IdleTtl, MaxAge or TenantByteCap only once one of its type's prefixes || stream id exists as a claim. Reads the lifecycle
-- ledger, and the claims only for a run type.
-- <docs>fundamentals/events/archive-store#run-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:ARunTypeSharedBySeveralRuns_PicksEachRunOnlyOnceOneOfTheirClosedClaimsExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AnInstanceOfTheVersionBefore_StillCallsTheCandidatesWithOnePrefixPerPolicy_AndGetsWhatItAlwaysGotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AWholeStreamTrigger_LeavesAnOpenRun_AndPicksItOnceItsClosedClaimExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheVersionCap_StillCutsAnOpenRunsPrefix_WhichLeavesItAppendableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:WithNoRunType_TheCandidatesReadOnlyTheLifecycleLedger_AndARunTypeAddsOnlyTheClaimsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheCandidateFunction_HasOneOverload_AndAnInstanceBeforeThisVersion_StillCallsItWithSevenArgumentsAsync</tests>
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

COMMENT ON FUNCTION __SCHEMA__.wh_stream_policy_candidates(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  'The open streams an end-of-life policy trigger picks (#1740, #2765, #2772): 1 IdleTtl, 2 MaxAge, 3 TenantByteCap, '
  '4 VersionCap (with the prefix''s last version), least recently appended first. Closed claim prefixes come as pairs with '
  'p_closed_claim_types (NULL: parallel to p_stream_types, as 895 passed them); a stream of a type with at least one prefix '
  '(a run type) is picked by 1, 2 or 3 only once one of its type''s prefixes || stream id exists as a claim. Reads the '
  'lifecycle ledger, and the claims only for a run type.';
