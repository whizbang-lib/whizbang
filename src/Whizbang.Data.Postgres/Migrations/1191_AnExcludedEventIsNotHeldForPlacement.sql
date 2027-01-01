-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1191_AnExcludedEventIsNotHeldForPlacement.sql
-- Date: 2026-12-09
-- Description: The held set a legacy composite child placement sends leaves out events excluded from integrity (#2991).
--
--              wh_legacy_held_children (1160, #2962) sends, with a position ask, every event the asker holds from the
--              origin under the composite prefix of an event the origin answered unknown. The origin places them only when
--              its own copies correspond exactly, count included. It also sent events the asker had excluded from integrity:
--              an operator's exclusion, and a duplicate child excluded by rule because the stream already holds the
--              origin's positioned copy (#2818). One such event made the asker hold one child more than the origin's copies,
--              so every child of the composite stayed unknown.
--
--                the held set  wh_legacy_held_children: 1160's, copied whole with the delta: an event flagged
--                              IntegrityExcluded (256), in the store or the archive table, is not held. It is left out of
--                              the set, not the read, so the bound still counts it, as the origin's read of its own copies
--                              counts every event under the prefix.
--
--              Rolling deploy: the function keeps its signature and result; an origin of either release places by the set
--              it is sent. Nothing changes on the wire.
--
--              Cost: none; the flag is read from the rows the ranges already read.
--
--              Number 1191: 1190 to 1199 are integrity round 9's.
--
-- Reversal: reversible (the down file restores 1160's wh_legacy_held_children)
-- Dependencies: 1160 (wh_legacy_held_children, copied with the delta above), 663 (EventFlags.IntegrityExcluded on the
--               store), 262 (wh_event_archive.flags)
-- Objects: wh_legacy_held_children

SELECT __SCHEMA__.drop_all_overloads('wh_legacy_held_children');
-- <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.Correspondence.cs:Held_AreTheEventsHeldFromTheOriginUnderThePrefixOfEachUnknownAnswer_EachReadBoundedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_SendsEveryEventHeldFromTheOriginUnderThePrefixOfEachUnknownAnswer_AndLeavesOutAPrefixAtTheBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.Correspondence.cs:Held_LeaveOutAnEventExcludedFromIntegrity_ButStillCountItTowardsTheBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyChildPlacementE2ETests.cs:TheNullGapShape_WithAnExcludedDuplicateChild_PlacesTheRemainingChildrenAsync</tests>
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
    -- 1191 (#2991): an event excluded from integrity (EventFlags.IntegrityExcluded, 256) is not held for placement. It is left
    -- out of the set, not the read, so the bound counts it as the origin's read of its own copies counts every event.
    (SELECT s.event_id, s.event_type::text AS event_type,
            s.origin_service_id = p_origin AND COALESCE(s.flags, 0) & 256 = 0 AS held, false AS archived
     FROM __SCHEMA__.wh_event_store s
     WHERE s.event_id BETWEEN (x.p || '000000000000')::uuid AND (x.p || 'ffffffffffff')::uuid
     ORDER BY s.event_id
     LIMIT GREATEST(p_max_per_prefix, 1))
    UNION ALL
    (SELECT a.event_id, a.event_type::text, a.origin_service_id = p_origin AND COALESCE(a.flags, 0) & 256 = 0, true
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
  'place the composite''s children by an exact correspondence. 1191 (#2991): an event excluded from integrity '
  '(EventFlags.IntegrityExcluded) is left out of the set and still counts towards the bound.';
