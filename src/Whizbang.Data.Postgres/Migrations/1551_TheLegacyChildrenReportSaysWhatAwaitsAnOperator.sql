-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1551_TheLegacyChildrenReportSaysWhatAwaitsAnOperator.sql
-- Date: 2026-12-20
-- Description: The identification of a store's legacy composite children names the ones escalated to an operator, says
--              when a waiting one is asked again, and counts only what integrity counts (#3244).
--
--              wh_legacy_composite_children (1400) named every held legacy child without its origin's copy beside it
--              waiting, on the origin's answer. Three things were wrong with that:
--                a child answered unknown to the bound and escalated to an operator (wh_origin_position_unknown.escalated_at)
--                  read as waiting, though no answer from the origin will change it;
--                the held read took every held event whose id embeds a time before the legacy boundary, including events no
--                  digest folds (audit events, events delivered at most once, ephemeral ones) and events that are no
--                  composite child, which the origin is never asked about;
--                those uncounted events filled the read's bound, so a read that stopped there undercounted the children.
--
--                wh_legacy_composite_children: last word 1400, copied whole, with
--                  a fifth state, awaiting_operator: held without the origin's copy, escalated, and still unsettled;
--                  waiting now means the origin will be asked again, and each waiting group says when it next is
--                    (next_ask_at: the earliest of its asked children's next asks, the ask's own backoff given its
--                    recheck interval, bound and factor; null when none was answered unknown yet, or no interval is given);
--                  the held read keeps only what the epoch fold counts, through the fold's own eligibility rule, and
--                    composite children only (EventFlags.NoRebroadcast, which composite fan-out stamps on every child), so
--                    its bound counts children.
--
--              Cost: nothing on the emit, claim, inbox or apply paths. The held read filters on columns of the row it
--              reads; it reads past held events integrity does not count to fill its bound, at most the origin's held
--              rows. One primary-key probe of wh_origin_position_unknown per held child. The planner cannot estimate the
--              filters' expressions, so the function walks its indexes in order (sequential and bitmap scans off for its
--              own statements, as 1191's held read does) and each read still stops at its bound.
--
--              Rolling deploys: the three parameters an earlier release passes keep their meaning, and the new ones default
--              to null; the columns it reads keep their names and order, and the new column comes last. An earlier
--              release reads a state it does not know as nothing (#3184), so it leaves awaiting_operator out.
--
--              Number 1551: reserved for #3242 and #3244 (1550 to 1559).
--
-- Reversal: reversible (1551_TheLegacyChildrenReportSaysWhatAwaitsAnOperator.down.sql restores 1400's definition)
-- Dependencies: 1400 (wh_legacy_composite_children), 1210 (escalated_at, _wh_unknown_backoff), 1550
--               (_wh_origin_copy_held)
-- Objects: wh_legacy_composite_children
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_legacy_composite_children: last word 1400, copied whole; 1551 adds awaiting_operator, next_ask_at and the counted read ──
-- A store's legacy composite children by state (#3184): per origin, tenant, type and state (placed, excluded,
-- eligible_duplicate, awaiting_operator, waiting), how many and the first p_sample ids. Read-only and bounded: each of its
-- three sources is read through its own index, at most p_max_rows rows (and one more, to know it stopped there):
--   placed    wh_placed_child_origin_ids by idx_placed_child_origin_ids_position (an excluded one counts as excluded);
--   excluded  wh_integrity_exclusions by idx_integrity_exclusions_origin, legacy ids only;
--   held      the origin's composite children held without a position that the epoch fold counts (1551, #3244), by
--             idx_event_store_unsequenced_received, legacy ids only, not excluded and received: eligible_duplicate when
--             _wh_origin_copy_held, awaiting_operator when escalated to an operator (1551), waiting otherwise.
-- truncated on every row says a read stopped at its bound, so the counts are floors; when a read stopped there and nothing
-- was classified, one row with no origin, tenant, type or state says so alone, so an empty answer is complete.
-- next_ask_at (1551) on a waiting group: the earliest next ask of its children the origin answered unknown, by the ask's own
-- backoff (p_unknown_recheck, p_unknown_bound, p_backoff_factor, as wh_origin_position_ask takes them); null otherwise.
-- The held read's filters are expressions the planner cannot estimate, and with them it would read every held row and
-- sort; sequential and bitmap scans are off for the function, so each read walks its own index in order and stops at its
-- bound, as wh_legacy_held_children (1191) does.
SELECT __SCHEMA__.drop_all_overloads('wh_legacy_composite_children');
-- <docs>resilience/legacy-composite-children#identifying-them</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_NamesEachKind_PerOriginTenantAndType_WithACountAndASampleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_CountsEveryChildOfAGroup_AndSamplesTheFirstIdsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_APlacedChildExcludedAfterItsPlacement_IsCountedOnce_AsExcludedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_ReadsEachSourceUpToItsBound_AndSaysWhenItStoppedThereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_OnALargeStore_ReadsItsBoundThroughTheIndexes_NeverTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.States.cs:Identify_AnEscalatedChild_AwaitsAnOperator_AndAWaitingGroupSaysWhenItIsAskedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.States.cs:Identify_CountsOnlyCompositeChildrenTheEpochFoldCounts_AndItsBoundCountsOnlyThemAsync</tests>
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
            -- 1551 (#3244): what the epoch fold counts, and composite children only, so the bound counts children.
            AND __DIGEST_ELIGIBLE_V2__(es)
            AND COALESCE(es.flags, 0) & 4 <> 0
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
                -- 1551 (#3244): escalated to an operator, so no answer from the origin will change it.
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
'1400 (#3184): a store''s legacy composite children by state, per origin, tenant and type: placed (by correspondence, corrected by design, never re-keyed), excluded (settled), eligible_duplicate (its stream holds the origin''s copy, so the cleanup may exclude it now) and waiting (on the origin''s answer), each with its count and the first p_sample ids. Read-only; each of three sources is read through its own index, at most p_max_rows rows; truncated says a read stopped at its bound. 1551 (#3244): awaiting_operator (escalated to an operator and unsettled), next_ask_at on a waiting group, and the held read keeps only the composite children the epoch fold counts.';
