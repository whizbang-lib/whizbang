-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 895_AnOpenRunIsNotEndedAndItsRefusedWritesRestore.sql (#2765): wh_stream_policy_candidates as 297 defined
-- it, whole (7 arguments, one overload), and the requeue of refused writes dropped. Dead letters already moved to
-- AwaitingRestore stay where they are, and a version before 895 restores and redrives them like any other.

-- ---------------------------------------------------------------------------------------------
-- wh_stream_policy_candidates: 297's definition, whole.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_stream_policy_candidates');

-- The open streams an end-of-life policy trigger picks at p_now, least recently appended first, up to p_limit. The policies
-- are parallel arrays, one element per stream type; a NULL threshold is no trigger. Each picked stream carries the first
-- trigger it meets, numbered as StreamEndOfLifeTrigger numbers them:
--   1 IdleTtl:       the end of the hour of the newest append is at least the TTL before p_now;
--   2 MaxAge:        the first append is at least the age before p_now;
--   3 TenantByteCap: the stream is among the least recently appended of its type and tenant (no tenant is one group) that
--                    must go for the rest, kept newest first, to hold no more than the cap;
--   4 VersionCap:    more versions above the recorded cut than the tail; the prefix through the newest version less the
--                    tail goes (through_version).
-- Reads only the lifecycle ledger.
-- <docs>fundamentals/events/stream-end-of-life#policies</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:IdleTtl_PicksAStreamOnceItsNewestAppendsHourIsAFullTtlOld_AndNotASecondBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:MaxAge_PicksAStreamWhoseFirstAppendIsAMaxAgeOld_AndNotAMicrosecondBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:KeepTailVersions_PicksAStreamWithMoreHotVersions_ThroughTheVersionThatLeavesExactlyTheTail_AndTheTruncateLeavesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:TenantByteCap_PicksTheLeastRecentlyAppendedStreamsUntilTheRestFit_PerTenant_WithNoTenantAsOneGroupAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:Triggers_PickOnlyOpenUnscheduledStreamsOfAPolicysType_LeastRecentlyAppendedFirst_TheFirstTriggerWinning_UpToTheLimitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:PolicyCandidates_ReadOnlyTheLifecycleLedger_AndNoOtherTableAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_stream_policy_candidates(
  p_now TIMESTAMPTZ,
  p_limit INTEGER,
  p_stream_types TEXT[],
  p_idle_ttl_us BIGINT[],
  p_max_age_us BIGINT[],
  p_keep_tail_versions BIGINT[],
  p_tenant_byte_caps BIGINT[])
RETURNS TABLE(candidate_stream_id UUID, candidate_stream_type TEXT, end_of_life_trigger INTEGER, candidate_last_version BIGINT,
              through_version BIGINT) AS $$
BEGIN
  RETURN QUERY
  WITH policy AS (
    SELECT p.stream_type, p.idle_us, p.age_us, p.keep_tail, p.byte_cap
    FROM unnest(p_stream_types, p_idle_ttl_us, p_max_age_us, p_keep_tail_versions, p_tenant_byte_caps)
      AS p(stream_type, idle_us, age_us, keep_tail, byte_cap)
  ),
  open_stream AS (
    SELECT l.stream_id, l.stream_type, l.tenant, l.first_appended_at, l.last_appended_bucket, l.last_version, l.approx_bytes,
           l.truncated_through_version, p.idle_us, p.age_us, p.keep_tail, p.byte_cap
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
    SELECT s.stream_id, s.stream_type, s.last_appended_bucket, s.last_version, s.keep_tail,
           CASE
             WHEN s.idle_us IS NOT NULL
                  AND s.last_appended_bucket + INTERVAL '1 hour' <= p_now - s.idle_us * INTERVAL '1 microsecond' THEN 1
             WHEN s.age_us IS NOT NULL
                  AND s.first_appended_at <= p_now - s.age_us * INTERVAL '1 microsecond' THEN 2
             WHEN k.running_bytes > k.byte_cap THEN 3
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

COMMENT ON FUNCTION __SCHEMA__.wh_stream_policy_candidates(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[]) IS
  'The open streams an end-of-life policy trigger picks (#1740): 1 IdleTtl, 2 MaxAge, 3 TenantByteCap, 4 VersionCap (with the '
  'prefix''s last version), least recently appended first. Reads only the lifecycle ledger.';

DROP FUNCTION IF EXISTS __SCHEMA__.wh_requeue_archived_dead_letters(INTEGER, TIMESTAMPTZ);
