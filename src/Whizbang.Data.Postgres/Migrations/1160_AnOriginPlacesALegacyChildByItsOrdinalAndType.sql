-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1160_AnOriginPlacesALegacyChildByItsOrdinalAndType.sql
-- Date: 2026-12-08
-- Description: An origin places a composite child a receiver holds under the id it derived before #2266 by the child's
--              composite prefix, ordinal and type, with no hash (#2962).
--
--              984 (#2868) recomputes the receiver's pre-#2266 id from the composite the origin's copy names as its first
--              hop's cause and from a rendering of the type. Neither holds on a real origin: its copy's first hop names
--              the inbound command whose handling emitted the composite, never the composite, and the receiver hashed
--              its own build's rendering at the time, a contract version no build renders later. So 984 places nothing.
--
--              Every id involved still keeps the composite's first 80 bits and the child's ordinal in the next 12. The
--              asker now sends the version-free type it stores each asked event under; the origin reads the events it
--              wrote before the 984 boundary at the asked id's 92-bit prefix and answers with the one of that type.
--
--                wh_legacy_child_copies (new): per asked id whose embedded time is before wh_legacy_child_id_boundary,
--                                 the events this service wrote (no origin) before the boundary at the same composite
--                                 prefix and ordinal, from the store and the archive table: their type, answer state,
--                                 position, tenant scope and stream. Each table is read as one primary-key range per
--                                 asked id, at most p_max_per_id rows of it, whatever is filtered out after; a read that
--                                 reaches the bound is marked truncated, so the caller can tell a lone candidate from one
--                                 of many. No body is read.
--
--              Number 1160: reserved for this change (1160 to 1169).
--
-- Reversal: reversible (the function goes; answers already given stay filled, which is correct)
-- Dependencies: 085 and 262 (wh_event_archive and its origin columns), 984 (wh_legacy_child_id_boundary)
-- Objects: wh_legacy_child_copies
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_legacy_child_copies');
-- <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.ByType.cs:Copies_AreTheEventsWrittenHereAtTheAskedPrefixAndOrdinal_BeforeTheBoundary_EachReadBoundedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.ByType.cs:Copies_VisitAtMostTheBoundPerAskedId_ByPrimaryKeyRange_NeverAScanAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.ByType.cs:PositionsOf_TheRealShape_PlacesTheChildByItsPrefixOrdinalAndType_WithNoHashAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_legacy_child_copies(
  p_event_ids UUID[],
  p_max_per_id INTEGER
) RETURNS TABLE(asked_id UUID, event_id UUID, event_type TEXT, state TEXT, commit_sequence BIGINT, tenant_scope TEXT,
                stream_id UUID, truncated BOOLEAN) AS $$
  WITH boundary AS (
    SELECT b.written_before,
           (extract(epoch FROM b.written_before) * 1000)::bigint AS before_ms
    FROM __SCHEMA__.wh_legacy_child_id_boundary b
  ),
  asked AS (
    SELECT DISTINCT u.eid AS asked_id, left(replace(u.eid::text, '-', ''), 23) AS p
    FROM unnest(p_event_ids) AS u(eid), boundary b
    WHERE ('x' || left(replace(u.eid::text, '-', ''), 12))::bit(48)::bigint < b.before_ms
  )
  SELECT a.asked_id, c.event_id, c.event_type, c.state, c.commit_sequence, c.tenant_scope, c.stream_id, c.truncated
  FROM asked a
  CROSS JOIN boundary b
  CROSS JOIN LATERAL (
    SELECT r.event_id, r.event_type, r.state, r.commit_sequence, r.tenant_scope, r.stream_id, r.truncated
    FROM (
      SELECT es.event_id, es.event_type::text AS event_type,
             CASE WHEN es.commit_sequence IS NOT NULL THEN 'positioned' ELSE 'unstamped' END AS state,
             es.commit_sequence, es.scope ->> 't' AS tenant_scope, es.stream_id,
             es.origin_service_id IS NULL AND es.created_at < b.written_before AS own,
             count(*) OVER () >= GREATEST(p_max_per_id, 1) AS truncated
      FROM (SELECT * FROM __SCHEMA__.wh_event_store s
            WHERE s.event_id BETWEEN (a.p || '000000000')::uuid AND (a.p || 'fffffffff')::uuid
              AND s.event_id <> a.asked_id
            ORDER BY s.event_id
            LIMIT GREATEST(p_max_per_id, 1)) es
    ) r
    WHERE r.own
    UNION ALL
    SELECT r.event_id, r.event_type, r.state, r.commit_sequence, r.tenant_scope, r.stream_id, r.truncated
    FROM (
      SELECT ar.event_id, ar.event_type::text AS event_type,
             -- An archived event without a sequence is a candidate the origin cannot answer with: it stays unknown.
             CASE WHEN ar.commit_sequence IS NOT NULL THEN 'archived' ELSE 'unknown' END AS state,
             ar.commit_sequence, ar.scope ->> 't' AS tenant_scope, ar.stream_id,
             ar.origin_service_id IS NULL AND ar.created_at < b.written_before AS own,
             count(*) OVER () >= GREATEST(p_max_per_id, 1) AS truncated
      FROM (SELECT * FROM __SCHEMA__.wh_event_archive x
            WHERE x.event_id BETWEEN (a.p || '000000000')::uuid AND (a.p || 'fffffffff')::uuid
              AND x.event_id <> a.asked_id
            ORDER BY x.event_id
            LIMIT GREATEST(p_max_per_id, 1)) ar
    ) r
    WHERE r.own
  ) c
  ORDER BY a.asked_id, c.event_id, c.state = 'archived';
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_legacy_child_copies(UUID[], INTEGER) IS
  '1160 (#2962): per asked id derived before wh_legacy_child_id_boundary, the events this service wrote before it at the '
  'same composite prefix and ordinal (the id''s first 92 bits), from the store and the archive table, at most p_max_per_id '
  'rows of each read, a read at its bound marked truncated. The origin answers an asked id with the one of the type the '
  'asker stores it under.';
