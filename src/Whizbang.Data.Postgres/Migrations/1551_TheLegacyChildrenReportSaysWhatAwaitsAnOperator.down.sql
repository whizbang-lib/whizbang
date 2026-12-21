-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1551_TheLegacyChildrenReportSaysWhatAwaitsAnOperator.sql (#3244): restores 1400's
-- wh_legacy_composite_children verbatim (four states, every held legacy-time event read, no next_ask_at).
-- Objects: wh_legacy_composite_children

-- A store's legacy composite children by state (#3184): per origin, tenant, type and state (placed, excluded,
-- eligible_duplicate, waiting), how many and the first p_sample ids. Read-only and bounded: each of its three sources is
-- read through its own index, at most p_max_rows rows (and one more, to know it stopped there):
--   placed    wh_placed_child_origin_ids by idx_placed_child_origin_ids_position (an excluded one counts as excluded);
--   excluded  wh_integrity_exclusions by idx_integrity_exclusions_origin, legacy ids only;
--   held      the origin's rows held without a position by idx_event_store_unsequenced_received, legacy ids only, not
--             excluded and received: eligible_duplicate when _wh_origin_copy_held, waiting otherwise.
-- truncated on every row says a read stopped at its bound, so the counts are floors; when a read stopped there and nothing
-- was classified, one row with no origin, tenant, type or state says so alone, so an empty answer is complete.
SELECT __SCHEMA__.drop_all_overloads('wh_legacy_composite_children');
-- <docs>resilience/legacy-composite-children#identifying-them</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_NamesEachKind_PerOriginTenantAndType_WithACountAndASampleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_CountsEveryChildOfAGroup_AndSamplesTheFirstIdsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_APlacedChildExcludedAfterItsPlacement_IsCountedOnce_AsExcludedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_ReadsEachSourceUpToItsBound_AndSaysWhenItStoppedThereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_OnALargeStore_ReadsItsBoundThroughTheIndexes_NeverTheStoreAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_legacy_composite_children(
  p_origin UUID DEFAULT NULL,
  p_max_rows INTEGER DEFAULT 10000,
  p_sample INTEGER DEFAULT 5
) RETURNS TABLE(origin_service_id UUID, tenant_scope TEXT, event_type TEXT, state TEXT, event_count BIGINT,
                sample_event_ids UUID[], truncated BOOLEAN) AS $$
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
           'placed'::text AS state, pl.event_id
    FROM placed_read pl
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = pl.event_id
    WHERE pl.rn <= GREATEST(p_max_rows, 1) AND COALESCE(es.flags, 0) & 256 = 0
    UNION ALL
    SELECT x.origin_service_id, x.tenant_scope, x.event_type, 'excluded', x.event_id
    FROM excluded_read x
    WHERE x.rn <= GREATEST(p_max_rows, 1) AND __SCHEMA__._wh_legacy_child_id(x.event_id)
    UNION ALL
    SELECT h.origin_service_id, h.tenant_scope, h.event_type,
           CASE WHEN __SCHEMA__._wh_origin_copy_held(h.event_id, h.origin_service_id) THEN 'eligible_duplicate' ELSE 'waiting' END,
           h.event_id
    FROM held_read h CROSS JOIN local l
    WHERE h.rn <= GREATEST(p_max_rows, 1)
      AND h.origin_service_id <> __EMPTY_UUID__::uuid AND h.origin_service_id IS DISTINCT FROM l.id
      AND h.flags & 256 = 0
      AND __SCHEMA__._wh_legacy_child_id(h.event_id)
  ),
  grouped AS (
    SELECT c.origin_service_id, c.tenant_scope, c.event_type, c.state, count(*)::bigint AS event_count,
           (array_agg(c.event_id ORDER BY c.event_id))[1:GREATEST(p_sample, 0)] AS sample_event_ids
    FROM classified c
    GROUP BY c.origin_service_id, c.tenant_scope, c.event_type, c.state
  )
  SELECT g.origin_service_id, g.tenant_scope, g.event_type, g.state, COALESCE(g.event_count, 0),
         COALESCE(g.sample_event_ids, ARRAY[]::UUID[]), s.truncated
  FROM status s
  LEFT JOIN grouped g ON true
  WHERE g.state IS NOT NULL OR s.truncated
  ORDER BY g.origin_service_id ASC, g.tenant_scope ASC, g.event_type ASC, g.state ASC;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_legacy_composite_children(UUID, INTEGER, INTEGER) IS
'1400 (#3184): a store''s legacy composite children by state, per origin, tenant and type: placed (by correspondence, corrected by design, never re-keyed), excluded (settled), eligible_duplicate (its stream holds the origin''s copy, so the cleanup may exclude it now) and waiting (on the origin''s answer), each with its count and the first p_sample ids. Read-only; each of three sources is read through its own index, at most p_max_rows rows; truncated says a read stopped at its bound.';
