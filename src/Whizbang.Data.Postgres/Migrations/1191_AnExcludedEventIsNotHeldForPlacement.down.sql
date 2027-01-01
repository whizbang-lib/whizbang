-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1191_AnExcludedEventIsNotHeldForPlacement.sql (#2991): restores 1160's wh_legacy_held_children.
-- Objects: wh_legacy_held_children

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
