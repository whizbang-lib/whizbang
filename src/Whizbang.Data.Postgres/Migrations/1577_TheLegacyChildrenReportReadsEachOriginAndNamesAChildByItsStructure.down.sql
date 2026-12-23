-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1577_TheLegacyChildrenReportReadsEachOriginAndNamesAChildByItsStructure.sql (#3267): restores 1553's
-- wh_legacy_composite_children verbatim (one bound across every origin, a child named by its id's time) and drops the
-- structure probe.
-- Objects: wh_legacy_composite_children, _wh_composite_child_by_structure

SELECT __SCHEMA__.drop_all_overloads('wh_legacy_composite_children');
-- <docs>resilience/legacy-composite-children#identifying-them</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_NamesEachKind_PerOriginTenantAndType_WithACountAndASampleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_CountsEveryChildOfAGroup_AndSamplesTheFirstIdsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_APlacedChildExcludedAfterItsPlacement_IsCountedOnce_AsExcludedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_ReadsEachSourceUpToItsBound_AndSaysWhenItStoppedThereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_OnALargeStore_ReadsItsBoundThroughTheIndexes_NeverTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.States.cs:Identify_AnEscalatedChild_AwaitsAnOperator_AndAWaitingGroupSaysWhenItIsAskedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.States.cs:Identify_CountsOnlyWhatTheEpochFoldCounts_AndItsBoundCountsOnlyThatAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/OriginCopyPredicateGuardTests.cs:TheLegacyChildrenReport_CountsByTheEpochFoldsOwnRuleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_legacy_composite_children(
  p_origin UUID DEFAULT NULL,
  p_max_rows INTEGER DEFAULT 10000,
  p_sample INTEGER DEFAULT 5,
  p_unknown_recheck INTERVAL DEFAULT NULL,
  p_unknown_bound INTEGER DEFAULT NULL,
  p_backoff_factor DOUBLE PRECISION DEFAULT NULL
) RETURNS TABLE(origin_service_id UUID, tenant_scope TEXT, event_type TEXT, state TEXT, event_count BIGINT,
                sample_event_ids UUID[], truncated BOOLEAN, next_ask_at TIMESTAMPTZ) AS $$
  WITH local AS (
    SELECT (SELECT sc.service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1) AS id
  ),
  placed_read AS (
    SELECT r.event_id, r.origin_service_id,
           row_number() OVER (ORDER BY r.origin_service_id, r.origin_commit_sequence, r.event_id) AS rn
    FROM (SELECT p.event_id, p.origin_service_id, p.origin_commit_sequence
          FROM __SCHEMA__.wh_placed_child_origin_ids p
          WHERE p_origin IS NULL OR p.origin_service_id = p_origin
          ORDER BY p.origin_service_id, p.origin_commit_sequence
          LIMIT GREATEST(p_max_rows, 1) + 1) r
  ),
  excluded_read AS (
    SELECT r.event_id, r.origin_service_id, r.tenant_scope, r.event_type,
           row_number() OVER (ORDER BY r.origin_service_id, r.origin_state, r.event_type, r.origin_commit_sequence, r.event_id) AS rn
    FROM (SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.origin_state, x.origin_commit_sequence
          FROM __SCHEMA__.wh_integrity_exclusions x
          WHERE p_origin IS NULL OR x.origin_service_id = p_origin
          ORDER BY x.origin_service_id, x.origin_state, x.event_type, x.origin_commit_sequence
          LIMIT GREATEST(p_max_rows, 1) + 1) r
  ),
  held_read AS (
    SELECT r.*, row_number() OVER (ORDER BY r.origin_service_id, r.created_at, r.event_id) AS rn
    FROM (SELECT es.event_id, es.origin_service_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type::text AS event_type,
                 es.created_at, COALESCE(es.flags, 0) AS flags
          FROM __SCHEMA__.wh_event_store es
          WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
            AND (p_origin IS NULL OR es.origin_service_id = p_origin)
            -- 1553 (#3244): only what the epoch fold counts, so the bound counts only events integrity compares.
            AND __DIGEST_ELIGIBLE_V2__(es)
          ORDER BY es.origin_service_id, es.created_at
          LIMIT GREATEST(p_max_rows, 1) + 1) r
  ),
  status AS (
    SELECT (SELECT count(*) FROM placed_read) > GREATEST(p_max_rows, 1)
        OR (SELECT count(*) FROM excluded_read) > GREATEST(p_max_rows, 1)
        OR (SELECT count(*) FROM held_read) > GREATEST(p_max_rows, 1) AS truncated
  ),
  classified AS (
    SELECT pl.origin_service_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type::text AS event_type,
           'placed'::text AS state, pl.event_id, NULL::timestamptz AS next_ask_at
    FROM placed_read pl
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = pl.event_id
    WHERE pl.rn <= GREATEST(p_max_rows, 1) AND COALESCE(es.flags, 0) & 256 = 0
    UNION ALL
    SELECT x.origin_service_id, x.tenant_scope, x.event_type, 'excluded', x.event_id, NULL::timestamptz
    FROM excluded_read x
    WHERE x.rn <= GREATEST(p_max_rows, 1) AND __SCHEMA__._wh_legacy_child_id(x.event_id)
    UNION ALL
    SELECT h.origin_service_id, h.tenant_scope, h.event_type,
           CASE WHEN __SCHEMA__._wh_origin_copy_held(h.event_id, h.origin_service_id) THEN 'eligible_duplicate'
                -- 1553 (#3244): escalated to an operator, so no answer from the origin will change it.
                WHEN u.escalated_at IS NOT NULL THEN 'awaiting_operator'
                ELSE 'waiting' END,
           h.event_id,
           u.recorded_at + p_unknown_recheck * __SCHEMA__._wh_unknown_backoff(u.answers, p_unknown_bound, p_backoff_factor)
    FROM held_read h CROSS JOIN local l
    LEFT JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = h.event_id
    WHERE h.rn <= GREATEST(p_max_rows, 1)
      AND h.origin_service_id <> __EMPTY_UUID__::uuid AND h.origin_service_id IS DISTINCT FROM l.id
      AND h.flags & 256 = 0
      AND __SCHEMA__._wh_legacy_child_id(h.event_id)
  ),
  grouped AS (
    SELECT c.origin_service_id, c.tenant_scope, c.event_type, c.state, count(*)::bigint AS event_count,
           (array_agg(c.event_id ORDER BY c.event_id))[1:GREATEST(p_sample, 0)] AS sample_event_ids,
           min(c.next_ask_at) FILTER (WHERE c.state = 'waiting') AS next_ask_at
    FROM classified c
    GROUP BY c.origin_service_id, c.tenant_scope, c.event_type, c.state
  )
  SELECT g.origin_service_id, g.tenant_scope, g.event_type, g.state, COALESCE(g.event_count, 0),
         COALESCE(g.sample_event_ids, ARRAY[]::UUID[]), s.truncated, g.next_ask_at
  FROM status s
  LEFT JOIN grouped g ON true
  WHERE g.state IS NOT NULL OR s.truncated
  ORDER BY g.origin_service_id ASC, g.tenant_scope ASC, g.event_type ASC, g.state ASC;
$$ LANGUAGE sql STABLE
SET enable_seqscan = off
SET enable_bitmapscan = off;

COMMENT ON FUNCTION __SCHEMA__.wh_legacy_composite_children(UUID, INTEGER, INTEGER, INTERVAL, INTEGER, DOUBLE PRECISION) IS
'1400 (#3184): a store''s legacy composite children by state, per origin, tenant and type: placed (by correspondence, corrected by design, never re-keyed), excluded (settled), eligible_duplicate (its stream holds the origin''s copy, so the cleanup may exclude it now) and waiting (on the origin''s answer), each with its count and the first p_sample ids. Read-only; each of three sources is read through its own index, at most p_max_rows rows; truncated says a read stopped at its bound. 1553 (#3244): awaiting_operator (escalated to an operator and unsettled), next_ask_at on a waiting group, and the held read keeps only the events the epoch fold counts.';

SELECT __SCHEMA__.drop_all_overloads('_wh_composite_child_by_structure');
