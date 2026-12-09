-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1160_AnOriginPlacesALegacyChildByItsOrdinalAndType.sql
-- Date: 2026-12-08
-- Description: An origin places the composite children a receiver holds under the ids it derived before #2266 by an exact
--              correspondence between the receiver's children and its own copies under the composite's prefix (#2962).
--
--              984 (#2868) recomputes the receiver's pre-#2266 id from the composite the origin's copy names as its first
--              hop's cause and from a rendering of the type. Neither holds on a real origin: its copy's first hop names
--              the inbound command whose handling emitted the composite, never the composite, and the receiver hashed
--              its own build's rendering at the time, a contract version no build renders later. So 984 places nothing.
--
--              Every id involved keeps the composite's first 80 bits. The asker now sends, for the prefix of each asked
--              event the origin answered unknown before, every event it holds from that origin under the prefix with the
--              version-free type it stores it under. The origin reads its own copies under the prefix and places the
--              receiver's children only when the two correspond exactly, by count and by type in ordinal order (a match by
--              ordinal alone names the next sibling where the origin numbered its copies over the non-null children of a
--              composite holding a null, and the receiver by place in the composite), then by rank.
--
--                wh_legacy_child_copies (new): per composite prefix of the given ids whose embedded time is before
--                                 wh_legacy_child_id_boundary, the events this service wrote (no origin) before the
--                                 boundary under the prefix, from the store and the archive table: their type, answer
--                                 state, position, tenant scope and stream. Each table is read as one primary-key range
--                                 per prefix, at most p_max_per_prefix rows of it, whatever is filtered out after; a read
--                                 that reaches the bound is marked truncated, so the caller does not take part of the
--                                 prefix for all of it. No body is read.
--                wh_legacy_held_children (new): the asker's side. Per composite prefix of the given ids that p_origin
--                                 answered unknown, every event held from p_origin under the prefix, from the store and the
--                                 archive table, with its stored type; one bounded primary-key range per prefix, a range at
--                                 its bound marked truncated.
--
--              Both functions run with sequential and bitmap scans off, so each range is read in primary-key order and
--              stops at its bound: the planner cannot estimate how many events share one prefix.
--
--              Number 1160: reserved for this change (1160 to 1169).
--
-- Reversal: reversible (the functions go; answers already given stay filled, which is correct)
-- Dependencies: 085 and 262 (wh_event_archive and its origin columns), 561 (wh_origin_position_unknown),
--               984 (wh_legacy_child_id_boundary)
-- Objects: wh_legacy_child_copies, wh_legacy_held_children
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_legacy_child_copies');
-- <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.Correspondence.cs:Copies_AreTheEventsWrittenHereUnderEachPrefix_BeforeTheBoundary_EachReadBoundedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.Correspondence.cs:Copies_VisitAtMostTheBoundPerPrefix_ByPrimaryKeyRange_NeverAScanAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.Correspondence.cs:PositionsOf_TheNullGapShape_PlacesEveryHeldChildAtItsOwnCopy_ByRankAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_legacy_child_copies(
  p_event_ids UUID[],
  p_max_per_prefix INTEGER
) RETURNS TABLE(prefix_of UUID, event_id UUID, event_type TEXT, state TEXT, commit_sequence BIGINT, tenant_scope TEXT,
                stream_id UUID, truncated BOOLEAN) AS $$
  WITH boundary AS (
    SELECT b.written_before,
           (extract(epoch FROM b.written_before) * 1000)::bigint AS before_ms
    FROM __SCHEMA__.wh_legacy_child_id_boundary b
  ),
  prefixes AS (
    SELECT DISTINCT ON (left(replace(u.eid::text, '-', ''), 20)) left(replace(u.eid::text, '-', ''), 20) AS p, u.eid AS prefix_of
    FROM unnest(p_event_ids) AS u(eid), boundary b
    WHERE ('x' || left(replace(u.eid::text, '-', ''), 12))::bit(48)::bigint < b.before_ms
    ORDER BY left(replace(u.eid::text, '-', ''), 20), u.eid
  )
  SELECT x.prefix_of, c.event_id, c.event_type, c.state, c.commit_sequence, c.tenant_scope, c.stream_id, c.truncated
  FROM prefixes x
  CROSS JOIN boundary b
  CROSS JOIN LATERAL (
    SELECT r.event_id, r.event_type, r.state, r.commit_sequence, r.tenant_scope, r.stream_id, r.truncated
    FROM (
      SELECT es.event_id, es.event_type::text AS event_type,
             CASE WHEN es.commit_sequence IS NOT NULL THEN 'positioned' ELSE 'unstamped' END AS state,
             es.commit_sequence, es.scope ->> 't' AS tenant_scope, es.stream_id,
             es.origin_service_id IS NULL AND es.created_at < b.written_before AS own,
             count(*) OVER () >= GREATEST(p_max_per_prefix, 1) AS truncated
      FROM (SELECT s.event_id, s.event_type, s.commit_sequence, s.scope, s.stream_id, s.origin_service_id, s.created_at
            FROM __SCHEMA__.wh_event_store s
            WHERE s.event_id BETWEEN (x.p || '000000000000')::uuid AND (x.p || 'ffffffffffff')::uuid
            ORDER BY s.event_id
            LIMIT GREATEST(p_max_per_prefix, 1)) es
    ) r
    WHERE r.own
    UNION ALL
    SELECT r.event_id, r.event_type, r.state, r.commit_sequence, r.tenant_scope, r.stream_id, r.truncated
    FROM (
      SELECT ar.event_id, ar.event_type::text AS event_type,
             -- An archived event without a sequence still takes its rank; the origin cannot answer with it.
             CASE WHEN ar.commit_sequence IS NOT NULL THEN 'archived' ELSE 'unknown' END AS state,
             ar.commit_sequence, ar.scope ->> 't' AS tenant_scope, ar.stream_id,
             ar.origin_service_id IS NULL AND ar.created_at < b.written_before AS own,
             count(*) OVER () >= GREATEST(p_max_per_prefix, 1) AS truncated
      FROM (SELECT a.event_id, a.event_type, a.commit_sequence, a.scope, a.stream_id, a.origin_service_id, a.created_at
            FROM __SCHEMA__.wh_event_archive a
            WHERE a.event_id BETWEEN (x.p || '000000000000')::uuid AND (x.p || 'ffffffffffff')::uuid
            ORDER BY a.event_id
            LIMIT GREATEST(p_max_per_prefix, 1)) ar
    ) r
    WHERE r.own
  ) c
  ORDER BY x.prefix_of, c.event_id, c.state = 'archived';
$$ LANGUAGE sql STABLE
-- An ordered primary-key range that stops at the bound is the only read that keeps the bound: a bitmap read must fetch the
-- whole range before sorting it, and the planner cannot tell how many events share a prefix.
SET enable_seqscan = off
SET enable_bitmapscan = off;

COMMENT ON FUNCTION __SCHEMA__.wh_legacy_child_copies(UUID[], INTEGER) IS
  '1160 (#2962): per composite prefix (first 80 bits) of the given ids derived before wh_legacy_child_id_boundary, the events '
  'this service wrote before it under the prefix, from the store and the archive table, at most p_max_per_prefix rows of '
  'each read, a read at its bound marked truncated. The origin places a receiver''s children by their exact correspondence '
  'with these.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_legacy_held_children');
-- <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.Correspondence.cs:Held_AreTheEventsHeldFromTheOriginUnderThePrefixOfEachUnknownAnswer_EachReadBoundedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_SendsEveryEventHeldFromTheOriginUnderThePrefixOfEachUnknownAnswer_AndLeavesOutAPrefixAtTheBoundAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_legacy_held_children(
  p_origin UUID,
  p_event_ids UUID[],
  p_max_per_prefix INTEGER
) RETURNS TABLE(prefix_of UUID, event_ids UUID[], event_types TEXT[], truncated BOOLEAN) AS $$
  WITH prefixes AS (
    SELECT DISTINCT ON (left(replace(u.event_id::text, '-', ''), 20)) left(replace(u.event_id::text, '-', ''), 20) AS p,
           u.event_id AS prefix_of
    FROM __SCHEMA__.wh_origin_position_unknown u
    WHERE u.event_id = ANY(p_event_ids) AND u.origin_service_id = p_origin
    ORDER BY left(replace(u.event_id::text, '-', ''), 20), u.event_id
  )
  SELECT x.prefix_of,
         COALESCE(array_agg(h.event_id ORDER BY h.event_id) FILTER (WHERE h.held), ARRAY[]::UUID[]),
         COALESCE(array_agg(h.event_type ORDER BY h.event_id) FILTER (WHERE h.held), ARRAY[]::TEXT[]),
         count(h.event_id) FILTER (WHERE h.archived IS FALSE) >= GREATEST(p_max_per_prefix, 1)
           OR count(h.event_id) FILTER (WHERE h.archived) >= GREATEST(p_max_per_prefix, 1)
  FROM prefixes x
  LEFT JOIN LATERAL (
    (SELECT s.event_id, s.event_type::text AS event_type, s.origin_service_id = p_origin AS held, false AS archived
     FROM __SCHEMA__.wh_event_store s
     WHERE s.event_id BETWEEN (x.p || '000000000000')::uuid AND (x.p || 'ffffffffffff')::uuid
     ORDER BY s.event_id
     LIMIT GREATEST(p_max_per_prefix, 1))
    UNION ALL
    (SELECT a.event_id, a.event_type::text, a.origin_service_id = p_origin, true
     FROM __SCHEMA__.wh_event_archive a
     WHERE a.event_id BETWEEN (x.p || '000000000000')::uuid AND (x.p || 'ffffffffffff')::uuid
     ORDER BY a.event_id
     LIMIT GREATEST(p_max_per_prefix, 1))
  ) h ON true
  GROUP BY x.prefix_of;
$$ LANGUAGE sql STABLE
SET enable_seqscan = off
SET enable_bitmapscan = off;

COMMENT ON FUNCTION __SCHEMA__.wh_legacy_held_children(UUID, UUID[], INTEGER) IS
  '1160 (#2962): the asker''s side. Per composite prefix (first 80 bits) of the given ids that p_origin answered unknown, every '
  'event held from p_origin under the prefix, from the store and the archive table, with its stored type: at most '
  'p_max_per_prefix rows of each read, a read at its bound marked truncated. Sent with the position ask so the origin can '
  'place the composite''s children by an exact correspondence.';
