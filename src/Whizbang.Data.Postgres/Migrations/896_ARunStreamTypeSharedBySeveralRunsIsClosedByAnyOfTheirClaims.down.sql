-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 896_ARunStreamTypeSharedBySeveralRunsIsClosedByAnyOfTheirClaims.sql (#2772): wh_stream_policy_candidates
-- as 895 defined it, whole (8 arguments, one prefix per policy, one overload). It holds no data.

SELECT __SCHEMA__.drop_all_overloads('wh_stream_policy_candidates');

-- The open streams an end-of-life trigger picks, as 297's 7-argument function picks them, except that a stream of a run
-- type (p_closed_claim_prefixes not NULL for its policy) is picked by IdleTtl, MaxAge or TenantByteCap only once the claim
-- prefix || stream id exists. Reads the lifecycle ledger, and the claims only for a run type.
-- <docs>fundamentals/events/archive-store#run-streams</docs>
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
  p_closed_claim_prefixes TEXT[] DEFAULT NULL)
RETURNS TABLE(candidate_stream_id UUID, candidate_stream_type TEXT, end_of_life_trigger INTEGER, candidate_last_version BIGINT,
              through_version BIGINT) AS $$
BEGIN
  RETURN QUERY
  WITH policy AS (
    SELECT p.stream_type, p.idle_us, p.age_us, p.keep_tail, p.byte_cap, p.closed_prefix
    FROM unnest(p_stream_types, p_idle_ttl_us, p_max_age_us, p_keep_tail_versions, p_tenant_byte_caps, p_closed_claim_prefixes)
      AS p(stream_type, idle_us, age_us, keep_tail, byte_cap, closed_prefix)
  ),
  open_stream AS (
    SELECT l.stream_id, l.stream_type, l.tenant, l.first_appended_at, l.last_appended_bucket, l.last_version, l.approx_bytes,
           l.truncated_through_version, p.idle_us, p.age_us, p.keep_tail, p.byte_cap, p.closed_prefix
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
    -- A CASE evaluates its conditions in order and stops at the first that holds, so the claim is probed only for a stream
    -- of a run type that a whole-stream trigger would otherwise pick.
    SELECT s.stream_id, s.stream_type, s.last_appended_bucket, s.last_version, s.keep_tail,
           CASE
             WHEN s.idle_us IS NOT NULL
                  AND s.last_appended_bucket + INTERVAL '1 hour' <= p_now - s.idle_us * INTERVAL '1 microsecond'
                  AND (s.closed_prefix IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c WHERE c.claim_key = s.closed_prefix || s.stream_id::text)) THEN 1
             WHEN s.age_us IS NOT NULL
                  AND s.first_appended_at <= p_now - s.age_us * INTERVAL '1 microsecond'
                  AND (s.closed_prefix IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c WHERE c.claim_key = s.closed_prefix || s.stream_id::text)) THEN 2
             WHEN k.running_bytes > k.byte_cap
                  AND (s.closed_prefix IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c WHERE c.claim_key = s.closed_prefix || s.stream_id::text)) THEN 3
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

COMMENT ON FUNCTION __SCHEMA__.wh_stream_policy_candidates(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[]) IS
  'The open streams an end-of-life policy trigger picks (#1740, #2765): 1 IdleTtl, 2 MaxAge, 3 TenantByteCap, 4 VersionCap '
  '(with the prefix''s last version), least recently appended first. A stream of a run type (a closed claim prefix given '
  'for its policy) is picked by 1, 2 or 3 only once its closed claim (prefix || stream id) exists. Reads the lifecycle '
  'ledger, and the claims only for a run type.';
