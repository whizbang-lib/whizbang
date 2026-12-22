-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1577_TheLegacyChildrenReportReadsEachOriginAndNamesAChildByItsStructure.sql
-- Date: 2026-12-22
-- Description: The identification of a store's legacy composite children reads each origin to its own bound and says per
--              origin when its read stopped there, and names an event a legacy child by the structure a composite leaves,
--              never by the time its id embeds alone (#3267).
--
--              wh_legacy_composite_children (1553) had two faults:
--                its reads were one bound across every origin, in origin order, so the first origin's rows filled the bound
--                  and every later origin read none: an origin with escalated children reported none awaiting an operator,
--                  and the truncation it reported said only that the whole report was cut;
--                it named every held event whose id embeds a time before the legacy boundary a legacy child, so the held
--                  events of streams an origin purged before it kept positions, and lone events, were reported as legacy
--                  children awaiting an operator, which an operator then looks for and does not find.
--
--                _wh_composite_child_by_structure (new): an id carries a composite's structure when another event is held or
--                  archived under its composite prefix (its first 80 bits: a sibling, a twin or the composite), or its first
--                  hop's cause carries the same prefix (the lineage hop a composite's fan-out gives every child). An event
--                  with neither is no composite's child, whatever time its id embeds.
--                wh_legacy_composite_children: last word 1553, copied whole, with
--                  every read bounded per origin: the origins are found by one index probe each (a skip scan of each
--                    source's origin index), and each origin's read of each source stops at p_max_rows (and one more, to know
--                    it stopped there), so no origin's rows hide another's;
--                  truncated on each row says whether that row's origin's read stopped at its bound; an origin whose read
--                    stopped with nothing classified is named alone on one row with no tenant, type or state;
--                  a held event is a legacy child only by its structure as well as its id; a held event under an older id
--                    with no such structure that the origin answered unknown is reported as unknown_to_origin, apart from the
--                    children, and one the origin was never asked about is not reported.
--
--              Cost: nothing on the emit, claim, inbox or apply paths. The read is a maintenance read, as before: at most
--              p_max_rows rows of each source per origin, and one index probe per origin to find them. Each held event read
--              adds the structure probe: one primary-key range probe under its prefix in the store, stopping at its first
--              row other than the event (at most two rows), and one in the archive and one primary-key read of its body,
--              only when the store's probe finds nothing.
--
--              Rolling deploys: no signature change. An earlier release ORs each row's truncated into one flag and skips a
--              row with no state, so it reads the per-origin rows as before; it reads a state it does not know as nothing
--              (#3184), so it leaves unknown_to_origin out.
--
--              Number 1577: in the range reserved for #3266 and #3267 (1577 to 1579).
--
-- Reversal: reversible (1577_TheLegacyChildrenReportReadsEachOriginAndNamesAChildByItsStructure.down.sql restores 1553's
--           definition and drops the structure probe)
-- Dependencies: 1553 (wh_legacy_composite_children), 1552 (_wh_origin_copy_held, the composite prefix), 1400
--               (_wh_legacy_child_id), 1325 (the first hop's cause, as the origin correction reads it), 085 (wh_event_archive)
-- Objects: _wh_composite_child_by_structure, wh_legacy_composite_children
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Whether p_event_id carries a composite's structure: another event held or archived under its composite prefix (its first
-- 80 bits), or a first hop whose cause carries the same prefix, compared as the origin correction compares them (1325): the
-- millisecond field, the 12 bits after the version digit and the 12 after the variant digit. The store is probed by one
-- primary-key range under the prefix, which stops at its first row other than the event (at most two rows read); the
-- archive and the body only when it finds nothing.
SELECT __SCHEMA__.drop_all_overloads('_wh_composite_child_by_structure');
-- <docs>resilience/legacy-composite-children#which-events-are-legacy-children</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.PerOrigin.cs:Identify_AnEventWithNoCompositeStructure_IsNoLegacyChild_AndOneTheOriginAnsweredUnknownIsReportedApartAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_composite_child_by_structure(p_event_id UUID)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store s
                 WHERE s.event_id BETWEEN (c.p || '000000000000')::uuid AND (c.p || 'ffffffffffff')::uuid
                   AND s.event_id <> p_event_id)
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive a
                 WHERE a.event_id BETWEEN (c.p || '000000000000')::uuid AND (c.p || 'ffffffffffff')::uuid
                   AND a.event_id <> p_event_id)
      OR EXISTS (SELECT 1
                 FROM __SCHEMA__.wh_event_body eb
                 CROSS JOIN LATERAL (SELECT lower(COALESCE(h.hop ->> 'ca', h.hop ->> 'CausationId', '')) AS cause
                                     FROM (SELECT COALESCE(eb.metadata -> 'Hops', eb.metadata -> 'hops') -> 0 AS hop) h) f
                 WHERE eb.event_id = p_event_id
                   AND left(f.cause, 13) = left(p_event_id::text, 13)
                   AND substr(f.cause, 16, 3) = substr(p_event_id::text, 16, 3)
                   AND substr(f.cause, 21, 3) = substr(p_event_id::text, 21, 3))
  FROM (SELECT left(replace(p_event_id::text, '-', ''), 20) AS p) c;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_composite_child_by_structure(UUID) IS
'1577 (#3267): whether the event carries a composite''s structure: another event held or archived under its composite prefix (its first 80 bits: a sibling, a twin or the composite), or a first hop whose cause carries the same prefix. A legacy child is named by this and its id''s time, never by the time alone.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_legacy_composite_children: last word 1553, copied whole; 1577 bounds each origin's reads and names a child by its structure ──
-- A store's legacy composite children by state (#3184): per origin, tenant, type and state (placed, excluded,
-- eligible_duplicate, awaiting_operator, waiting, and unknown_to_origin for what is none), how many and the first p_sample ids.
-- Read-only and bounded per origin (1577, #3267): the origins are found by one probe of each source's origin index each, and
-- each origin's read of each source takes at most p_max_rows rows (and one more, to know it stopped there):
--   placed    wh_placed_child_origin_ids by idx_placed_child_origin_ids_position (an excluded one counts as excluded);
--   excluded  wh_integrity_exclusions by idx_integrity_exclusions_origin, legacy ids only;
--   held      the origin's events held without a position that the epoch fold counts (1553), by
--             idx_event_store_unsequenced_received, legacy ids only, not excluded and received: eligible_duplicate when
--             _wh_origin_copy_held; otherwise, for an event with a composite's structure (_wh_composite_child_by_structure,
--             1577), awaiting_operator when escalated and waiting otherwise; and for one without, unknown_to_origin once
--             the origin answered it unknown, nothing before.
-- truncated on each row says whether its origin's read stopped at its bound, so that origin's counts are floors; an origin
-- whose read stopped there with nothing classified is named on one row with no tenant, type or state, so an empty answer for
-- it is never taken for a complete one.
-- next_ask_at (1553) on a waiting group: the earliest next ask of its children the origin answered unknown, by the ask's own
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.States.cs:Identify_CountsOnlyWhatTheEpochFoldCounts_AndItsBoundCountsOnlyThatAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.PerOrigin.cs:Identify_AnEventWithNoCompositeStructure_IsNoLegacyChild_AndOneTheOriginAnsweredUnknownIsReportedApartAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.PerOrigin.cs:Identify_EachOriginReadsToItsOwnBound_AndSaysWhetherItsOwnReadStoppedThereAsync</tests>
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
  WITH RECURSIVE
  local AS (
    SELECT (SELECT sc.service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1) AS id
  ),
  -- 1577 (#3267): each source's origins, one probe of its origin index each (a skip scan); none when one origin is asked.
  held_origins(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE p_origin IS NULL AND es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM held_origins o WHERE o.id IS NOT NULL
  ),
  placed_origins(id) AS (
    (SELECT p.origin_service_id FROM __SCHEMA__.wh_placed_child_origin_ids p
     WHERE p_origin IS NULL ORDER BY p.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT p.origin_service_id FROM __SCHEMA__.wh_placed_child_origin_ids p
            WHERE p.origin_service_id > o.id ORDER BY p.origin_service_id LIMIT 1)
    FROM placed_origins o WHERE o.id IS NOT NULL
  ),
  excluded_origins(id) AS (
    (SELECT x.origin_service_id FROM __SCHEMA__.wh_integrity_exclusions x
     WHERE p_origin IS NULL ORDER BY x.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT x.origin_service_id FROM __SCHEMA__.wh_integrity_exclusions x
            WHERE x.origin_service_id > o.id ORDER BY x.origin_service_id LIMIT 1)
    FROM excluded_origins o WHERE o.id IS NOT NULL
  ),
  origins AS (
    SELECT DISTINCT o.id
    FROM (SELECT p_origin AS id
          UNION ALL SELECT h.id FROM held_origins h
          UNION ALL SELECT pl.id FROM placed_origins pl
          UNION ALL SELECT ex.id FROM excluded_origins ex) o
    CROSS JOIN local l
    WHERE o.id IS NOT NULL AND o.id <> __EMPTY_UUID__::uuid AND o.id IS DISTINCT FROM l.id
  ),
  placed_read AS (
    SELECT pr.*
    FROM origins og
    CROSS JOIN LATERAL (
      SELECT r.event_id, r.origin_service_id,
             row_number() OVER (ORDER BY r.origin_service_id, r.origin_commit_sequence, r.event_id) AS rn
      FROM (SELECT p.event_id, p.origin_service_id, p.origin_commit_sequence
            FROM __SCHEMA__.wh_placed_child_origin_ids p
            WHERE p.origin_service_id = og.id
            ORDER BY p.origin_service_id, p.origin_commit_sequence
            LIMIT GREATEST(p_max_rows, 1) + 1) r) pr
  ),
  excluded_read AS (
    SELECT er.*
    FROM origins og
    CROSS JOIN LATERAL (
      SELECT r.event_id, r.origin_service_id, r.tenant_scope, r.event_type,
             row_number() OVER (ORDER BY r.origin_service_id, r.origin_state, r.event_type, r.origin_commit_sequence, r.event_id) AS rn
      FROM (SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.origin_state, x.origin_commit_sequence
            FROM __SCHEMA__.wh_integrity_exclusions x
            WHERE x.origin_service_id = og.id
            ORDER BY x.origin_service_id, x.origin_state, x.event_type, x.origin_commit_sequence
            LIMIT GREATEST(p_max_rows, 1) + 1) r) er
  ),
  held_read AS (
    SELECT hr.*
    FROM origins og
    CROSS JOIN LATERAL (
      SELECT r.*, row_number() OVER (ORDER BY r.origin_service_id, r.created_at, r.event_id) AS rn
      FROM (SELECT es.event_id, es.origin_service_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type::text AS event_type,
                   es.created_at, COALESCE(es.flags, 0) AS flags
            FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id = og.id AND es.origin_commit_sequence IS NULL
              -- 1553 (#3244): only what the epoch fold counts, so the bound counts only events integrity compares.
              AND __DIGEST_ELIGIBLE_V2__(es)
            ORDER BY es.origin_service_id, es.created_at
            LIMIT GREATEST(p_max_rows, 1) + 1) r) hr
  ),
  -- 1577 (#3267): whether each origin's own read of any source stopped at its bound.
  status AS (
    SELECT og.id AS origin,
           EXISTS (SELECT 1 FROM placed_read r WHERE r.origin_service_id = og.id AND r.rn > GREATEST(p_max_rows, 1))
        OR EXISTS (SELECT 1 FROM excluded_read r WHERE r.origin_service_id = og.id AND r.rn > GREATEST(p_max_rows, 1))
        OR EXISTS (SELECT 1 FROM held_read r WHERE r.origin_service_id = og.id AND r.rn > GREATEST(p_max_rows, 1)) AS truncated
    FROM origins og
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
    SELECT j.origin_service_id, j.tenant_scope, j.event_type, j.state, j.event_id, j.next_ask_at
    FROM (
      SELECT h.origin_service_id, h.tenant_scope, h.event_type,
             CASE WHEN __SCHEMA__._wh_origin_copy_held(h.event_id, h.origin_service_id) THEN 'eligible_duplicate'
                  -- 1577 (#3267): no composite's structure, so no child: reported apart once the origin answered it unknown.
                  WHEN NOT __SCHEMA__._wh_composite_child_by_structure(h.event_id)
                    THEN CASE WHEN u.event_id IS NOT NULL THEN 'unknown_to_origin' END
                  -- 1553 (#3244): escalated to an operator, so no answer from the origin will change it.
                  WHEN u.escalated_at IS NOT NULL THEN 'awaiting_operator'
                  ELSE 'waiting' END AS state,
             h.event_id,
             u.recorded_at + p_unknown_recheck * __SCHEMA__._wh_unknown_backoff(u.answers, p_unknown_bound, p_backoff_factor) AS next_ask_at
      FROM held_read h CROSS JOIN local l
      LEFT JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = h.event_id
      WHERE h.rn <= GREATEST(p_max_rows, 1)
        AND h.origin_service_id <> __EMPTY_UUID__::uuid AND h.origin_service_id IS DISTINCT FROM l.id
        AND h.flags & 256 = 0
        AND __SCHEMA__._wh_legacy_child_id(h.event_id)
    ) j
    WHERE j.state IS NOT NULL
  ),
  grouped AS (
    SELECT c.origin_service_id, c.tenant_scope, c.event_type, c.state, count(*)::bigint AS event_count,
           (array_agg(c.event_id ORDER BY c.event_id))[1:GREATEST(p_sample, 0)] AS sample_event_ids,
           min(c.next_ask_at) FILTER (WHERE c.state = 'waiting') AS next_ask_at
    FROM classified c
    GROUP BY c.origin_service_id, c.tenant_scope, c.event_type, c.state
  )
  SELECT s.origin, g.tenant_scope, g.event_type, g.state, COALESCE(g.event_count, 0),
         COALESCE(g.sample_event_ids, ARRAY[]::UUID[]), s.truncated, g.next_ask_at
  FROM status s
  LEFT JOIN grouped g ON g.origin_service_id = s.origin
  WHERE g.state IS NOT NULL OR s.truncated
  ORDER BY s.origin ASC, g.tenant_scope ASC, g.event_type ASC, g.state ASC;
$$ LANGUAGE sql STABLE
SET enable_seqscan = off
SET enable_bitmapscan = off;

COMMENT ON FUNCTION __SCHEMA__.wh_legacy_composite_children(UUID, INTEGER, INTEGER, INTERVAL, INTEGER, DOUBLE PRECISION) IS
'1400 (#3184): a store''s legacy composite children by state, per origin, tenant and type: placed (by correspondence, corrected by design, never re-keyed), excluded (settled), eligible_duplicate (its stream holds the origin''s copy, so the cleanup may exclude it now) and waiting (on the origin''s answer), each with its count and the first p_sample ids. Read-only; each of three sources is read through its own index, at most p_max_rows rows; truncated says a read stopped at its bound. 1553 (#3244): awaiting_operator (escalated to an operator and unsettled), next_ask_at on a waiting group, and the held read keeps only the events the epoch fold counts. 1577 (#3267): every read is bounded per origin and truncated says whether the row''s origin''s read stopped at its bound; a held event is a child only by its composite''s structure (_wh_composite_child_by_structure) as well as its id, and one with none that the origin answered unknown is reported as unknown_to_origin.';
