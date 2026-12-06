-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 951_AnOriginPlacesAChildByItsLegacyId.sql
-- Date: 2026-12-05
-- Description: An origin asked for the position of a composite child under the id a receiver derived before #2266 finds
--              its own copy of that child (#2868).
--
--              Before #2266 a composite's child id hashed the child's type name exactly as each path rendered it: a
--              receiver's typed expansion hashed its own assembly-qualified name, version included, while the origin
--              stored the child under another id (its own derivation from an emission of the composite before #2235,
--              or its own build's assembly-qualified name after it). The receiver holds the child under an id the origin
--              never stored, so the origin answered "unknown" to its position request for every such child.
--
--              Every id involved keeps the composite's first 80 bits and the child's ordinal in the next 12, so the
--              origin's candidates for an asked id are a range of its own primary key. The origin's code recomputes the
--              pre-#2266 id of each candidate from the composite its first hop's causation names, the ordinal and the
--              old type-name form, and answers the asked id with the matching child's position.
--
--                wh_legacy_child_id_boundary (new): the instant this migration first ran here. Every event this store
--                                 wrote before it can have been derived before #2266, which shipped earlier; nothing
--                                 after it was. Only asked ids whose embedded time is earlier are looked up, and only
--                                 events written earlier are candidates.
--                wh_legacy_composite_child_candidates (new): for the distinct 80-bit prefixes of the asked ids, the
--                                 events this service wrote (no origin) in that range of the store and of the archive
--                                 table, with the causation their first hop records, their type, their answer state and
--                                 position, at most p_max_per_composite per prefix. One bounded primary-key range scan
--                                 per composite asked about, never a scan of the store.
--
--              Number 951: reserved for this change (950 to 955).
--
-- Reversal: reversible (the function and the boundary go; answers already given stay filled, which is correct)
-- Dependencies: 085 and 262 (wh_event_archive and its origin columns), 286 (_wh_try_uuid), 561 (the position answer)
-- Objects: wh_legacy_child_id_boundary, wh_legacy_composite_child_candidates
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_legacy_child_id_boundary (
  singleton     BOOLEAN     NOT NULL DEFAULT true PRIMARY KEY CHECK (singleton),
  written_before TIMESTAMPTZ NOT NULL DEFAULT now()
);

COMMENT ON TABLE __SCHEMA__.wh_legacy_child_id_boundary IS
  '951 (#2868): when this store first ran migration 951. Composite child ids derived before #2266 belong to events written '
  'before it, so the legacy-id lookup reads nothing newer.';

INSERT INTO __SCHEMA__.wh_legacy_child_id_boundary (singleton, written_before) VALUES (true, now())
ON CONFLICT (singleton) DO NOTHING;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_legacy_composite_child_candidates');
-- <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.cs:Candidates_AreTheEventsWrittenHereUnderTheAskedComposite_BeforeTheBoundaryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.cs:Candidates_ReadARangeOfThePrimaryKey_NeverTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.cs:PositionsOf_AnswersALegacyChildId_WithTheChildsPositionAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_legacy_composite_child_candidates(
  p_event_ids UUID[],
  p_max_per_composite INTEGER
) RETURNS TABLE(event_id UUID, causation_id UUID, event_type TEXT, state TEXT, commit_sequence BIGINT, tenant_scope TEXT,
                stream_id UUID) AS $$
  WITH boundary AS (
    SELECT b.written_before,
           (extract(epoch FROM b.written_before) * 1000)::bigint AS before_ms
    FROM __SCHEMA__.wh_legacy_child_id_boundary b
  ),
  prefixes AS (
    SELECT DISTINCT left(replace(u.eid::text, '-', ''), 20) AS p
    FROM unnest(p_event_ids) AS u(eid), boundary b
    WHERE ('x' || left(replace(u.eid::text, '-', ''), 12))::bit(48)::bigint < b.before_ms
  )
  SELECT c.event_id, c.causation_id, c.event_type, c.state, c.commit_sequence, c.tenant_scope, c.stream_id
  FROM prefixes x
  CROSS JOIN boundary b
  CROSS JOIN LATERAL (
    (SELECT es.event_id,
            __SCHEMA__._wh_try_uuid(COALESCE(h.hop ->> 'ca', h.hop ->> 'CausationId')) AS causation_id,
            es.event_type::text AS event_type,
            CASE WHEN es.commit_sequence IS NOT NULL THEN 'positioned' ELSE 'unstamped' END AS state,
            es.commit_sequence, es.scope ->> 't' AS tenant_scope, es.stream_id
     FROM __SCHEMA__.wh_event_store es
     LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
     CROSS JOIN LATERAL (SELECT COALESCE(eb.metadata -> 'Hops', eb.metadata -> 'hops') -> 0 AS hop) h
     WHERE es.event_id BETWEEN (x.p || '000000000000')::uuid AND (x.p || 'ffffffffffff')::uuid
       AND es.origin_service_id IS NULL
       AND es.created_at < b.written_before
     ORDER BY es.event_id
     LIMIT GREATEST(p_max_per_composite, 1))
    UNION ALL
    (SELECT a.event_id,
            __SCHEMA__._wh_try_uuid(COALESCE(h.hop ->> 'ca', h.hop ->> 'CausationId')),
            a.event_type::text, 'archived', a.commit_sequence, a.scope ->> 't', a.stream_id
     FROM __SCHEMA__.wh_event_archive a
     CROSS JOIN LATERAL (SELECT COALESCE(a.metadata -> 'Hops', a.metadata -> 'hops') -> 0 AS hop) h
     WHERE a.event_id BETWEEN (x.p || '000000000000')::uuid AND (x.p || 'ffffffffffff')::uuid
       AND a.origin_service_id IS NULL
       AND a.commit_sequence IS NOT NULL
       AND a.created_at < b.written_before
     ORDER BY a.event_id
     LIMIT GREATEST(p_max_per_composite, 1))
  ) c
  ORDER BY c.event_id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_legacy_composite_child_candidates(UUID[], INTEGER) IS
  '951 (#2868): for each composite an asked id was derived from (its first 80 bits), the events this service wrote under '
  'it before wh_legacy_child_id_boundary, from the store and the archive table: their causation, type, answer state and '
  'position. The origin recomputes their pre-#2266 child ids from these and answers an asked id with the match.';
