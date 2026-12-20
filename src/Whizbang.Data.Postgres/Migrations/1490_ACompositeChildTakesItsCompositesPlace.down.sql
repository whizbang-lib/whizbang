-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1490_ACompositeChildTakesItsCompositesPlace.sql (#3216), reversible: wh_received_stream_order goes back
-- to 1391's definition, which places a composite's child without a position by its own id, and _wh_composite_child_of is
-- dropped after it, as nothing then calls it.
-- Objects: wh_received_stream_order, _wh_composite_child_of
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_received_stream_order: the one SQL implementation of a received stream's order (#3132).
-- ---------------------------------------------------------------------------------------------
-- Each origin's events are dealt, in the origin's order, into the versions that origin's events hold; local events never
-- move and are not read. Given p_event_types, only events of those types are read and dealt, as a replay that reads only
-- them orders them (the order is not stable under taking a subset, so a subset is never cut from the whole stream's). The origin's order, as ReplayEventOrder in C#:
--   rule 1 (p_version_first false): the events with a commit sequence by it (the id breaking a tie); each other event
--     just before the first of them it precedes: by origin stream version when both carry one, by id otherwise; events
--     placed before the same one go those without a version first, then by version, then by id.
--   rule 2 (p_version_first true): the events with an origin stream version (the backbone) by it (the id breaking a tie);
--     the others, in rule 1's order among themselves, each just before the first backbone event it precedes: by commit
--     sequence when both carry one, by id otherwise. An origin with no backbone is in rule 1's order.
-- "The first anchor an event precedes" is found the same way in both rules: the lowest-numbered anchor above it, by
-- position where both carry one, by id where the anchor carries none, by id alone where the event carries none.
-- <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.OneRule.cs:TheOrder_InSqlAndInCSharp_AgreeOverGeneratedStreams_UnderBothRulesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.OneRule.cs:Window_ARuleOneStreamInCommitOrder_WithADerivedIdAtItsTail_IsNotMarked_AndTwoPassesMoveNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.OneRule.cs:Window_AStreamOutOfItsOriginsOrder_IsMarked_FixedInOnePass_AndNotMarkedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/StreamOrderOneImplementationGuardTests.cs:NoSqlFunction_DecidesAReceivedStreamsOrderInline_OutsideTheOneImplementationAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_received_stream_order(
  p_stream_id UUID,
  p_version_first BOOLEAN,
  -- The event types a read takes, as a replay that reads only them folds them; NULL for every event of the stream.
  p_event_types TEXT[] DEFAULT NULL
)
RETURNS TABLE(event_id UUID, stored_version BIGINT, ordered_version BIGINT) AS $$
#variable_conflict use_column
BEGIN
  -- PL/pgSQL, so the planner never inlines it into a caller: a caller reading many streams calls it once per stream,
  -- and each call reads that stream's received events once (an inlined copy was planned with two reads of them).
  RETURN QUERY
  WITH received AS MATERIALIZED (
    -- The stream's received events, read once by the stream's own index probe (idx_event_store_stream). OFFSET 0 keeps
    -- the probe per stream when a caller reads many: a flattened join may be planned as a scan of the whole store.
    SELECT s.event_id, s.version::BIGINT AS version, s.origin_service_id AS origin,
           CASE WHEN s.origin_commit_sequence > 0 THEN s.origin_commit_sequence END AS seq,
           CASE WHEN s.origin_stream_version > 0 THEN s.origin_stream_version END AS ver,
           COALESCE(p_version_first AND s.origin_stream_version > 0, FALSE) AS backbone
    FROM __SCHEMA__.wh_event_store s
    WHERE s.stream_id = p_stream_id
      AND s.origin_service_id IS NOT NULL
      AND s.origin_service_id <> __EMPTY_UUID__::uuid
      AND (p_event_types IS NULL OR s.event_type = ANY(p_event_types))
    OFFSET 0
  ),
  -- The anchors, numbered from 0 in their order. Phase 1 places rule 1's events without a commit sequence among those
  -- with one, by origin stream version; phase 2 places rule 2's events without a version among the backbone, by commit
  -- sequence.
  anchors AS (
    SELECT r.event_id, r.origin, 1 AS phase, r.ver AS pos,
           row_number() OVER (PARTITION BY r.origin ORDER BY r.seq, r.event_id) - 1 AS rank
    FROM received r
    WHERE NOT r.backbone AND r.seq IS NOT NULL
    UNION ALL
    SELECT r.event_id, r.origin, 2, r.seq,
           row_number() OVER (PARTITION BY r.origin ORDER BY r.ver, r.event_id) - 1
    FROM received r
    WHERE r.backbone
  ),
  placed AS (
    SELECT r.event_id, r.origin, 1 AS phase, r.ver AS pos
    FROM received r
    WHERE NOT r.backbone AND r.seq IS NULL
    UNION ALL
    SELECT r.event_id, r.origin, 2, r.seq
    FROM received r
    WHERE NOT r.backbone AND p_version_first
  ),
  -- The first anchor above each placed event, found by a running minimum over a descending sort (never a comparison of
  -- every pair): lane 1 by position, an anchor at an equal position not above (the placed event sorts first in a tie);
  -- lane 2 by id against the anchors without a position; lane 3 by id against every anchor, for an event without one.
  lanes AS (
    SELECT p.origin, p.phase, 1 AS lane, p.event_id, NULL::BIGINT AS rank, p.pos AS key_pos, 0 AS key_tie
    FROM placed p WHERE p.pos IS NOT NULL
    UNION ALL
    SELECT a.origin, a.phase, 1, a.event_id, a.rank, a.pos, 1 FROM anchors a WHERE a.pos IS NOT NULL
    UNION ALL
    SELECT p.origin, p.phase, 2, p.event_id, NULL, NULL, 0 FROM placed p WHERE p.pos IS NOT NULL
    UNION ALL
    SELECT a.origin, a.phase, 2, a.event_id, a.rank, NULL, 0 FROM anchors a WHERE a.pos IS NULL
    UNION ALL
    SELECT p.origin, p.phase, 3, p.event_id, NULL, NULL, 0 FROM placed p WHERE p.pos IS NULL
    UNION ALL
    SELECT a.origin, a.phase, 3, a.event_id, a.rank, NULL, 0 FROM anchors a
  ),
  above AS (
    SELECT l.phase, l.lane, l.event_id, l.rank,
           min(l.rank) OVER (PARTITION BY l.origin, l.phase, l.lane
                             ORDER BY l.key_pos DESC NULLS LAST, l.key_tie ASC, l.event_id DESC
                             ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS first_above
    FROM lanes l
  ),
  anchor_counts AS (
    SELECT a.origin, a.phase, count(*) AS n FROM anchors a GROUP BY a.origin, a.phase
  ),
  firsts AS (
    SELECT p.event_id, p.phase,
           COALESCE(
             CASE WHEN p.pos IS NOT NULL
                  THEN LEAST(min(b.first_above) FILTER (WHERE b.lane = 1), min(b.first_above) FILTER (WHERE b.lane = 2))
                  ELSE min(b.first_above) FILTER (WHERE b.lane = 3)
             END,
             max(c.n), 0) AS place
    FROM placed p
    JOIN above b ON b.event_id = p.event_id AND b.phase = p.phase AND b.rank IS NULL
    LEFT JOIN anchor_counts c ON c.origin = p.origin AND c.phase = p.phase
    GROUP BY p.event_id, p.phase, p.pos
  ),
  keyed AS (
    SELECT r.event_id, r.origin, r.version, r.backbone,
           a2.rank AS backbone_rank,
           COALESCE(f2.place, 0) AS backbone_place,
           -- Rule 1's order among the events that are not the backbone.
           row_number() OVER (
             PARTITION BY r.origin, r.backbone
             ORDER BY COALESCE(a1.rank, f1.place), (a1.rank IS NOT NULL), (r.ver IS NOT NULL), COALESCE(r.ver, 0), r.event_id
           ) AS among_others
    FROM received r
    LEFT JOIN anchors a1 ON a1.event_id = r.event_id AND a1.phase = 1
    LEFT JOIN firsts f1 ON f1.event_id = r.event_id AND f1.phase = 1
    LEFT JOIN anchors a2 ON a2.event_id = r.event_id AND a2.phase = 2
    LEFT JOIN firsts f2 ON f2.event_id = r.event_id AND f2.phase = 2
  ),
  ordered AS (
    SELECT k.event_id, k.origin, k.version,
           -- Each backbone event at its number, the others placed just before it in rule 1's order among themselves.
           row_number() OVER (
             PARTITION BY k.origin
             ORDER BY CASE WHEN k.backbone THEN k.backbone_rank ELSE k.backbone_place END, k.backbone, k.among_others
           ) AS in_order,
           row_number() OVER (PARTITION BY k.origin ORDER BY k.version) AS slot
    FROM keyed k
  )
  SELECT o.event_id, o.version, s.version
  FROM ordered o
  JOIN ordered s ON s.origin = o.origin AND s.slot = o.in_order;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_received_stream_order(UUID, BOOLEAN, TEXT[]) IS
'#3132: the one SQL implementation of a received stream''s order. Each received event of p_stream_id (of p_event_types, when given: the order a replay that reads only them folds, which is not the whole stream''s order restricted to them) with the version it is stored at (stored_version) and the version its origins'' order gives it (ordered_version): each origin''s events dealt, in the origin''s order, into the versions that origin''s events hold, local events never read. The origin''s order is rule 2''s when p_version_first, rule 1''s otherwise (ReplayEventOrder in C#, held to this by a property test). The re-sequence window marks a stream when an event''s two versions differ, and the re-sequence''s plan is those events, so the two cannot disagree. Reads the stream''s received events once, by its index. Read-only.';

DROP FUNCTION IF EXISTS __SCHEMA__._wh_composite_child_of(UUID, UUID, TEXT);
