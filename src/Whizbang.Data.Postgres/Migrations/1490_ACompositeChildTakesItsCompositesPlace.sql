-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1490_ACompositeChildTakesItsCompositesPlace.sql
-- Date: 2026-12-19
-- Description: A composite's child that carries no origin position takes its composite's place in its stream's order,
--              never its own id's (#3216).
--
--              An ordinary composite (one that carries no ids or positions for its children) has no row in its origin's
--              event store, so it goes out with no origin position and its children are received with none. Each child's
--              id is derived from the composite's: its first 80 bits, the child's ordinal, then a hash. Every event the
--              composite's handling emitted shares those 80 bits and its own emission ordinal, so the first child's id
--              sorts at random against the event that created its stream (ordinal 0 against ordinal 0), and the order put
--              it before creation whenever its hash did: a replay, a rewind and a rebuild folded it first, and a perspective
--              that ignores events before its creating event dropped it. The receive chain's straggler test, confirmed by
--              this order (1431), declared a rewind for it on every receipt.
--
--                _wh_composite_child_of   (new) the composite an event was expanded from: the cause its first hop names,
--                                 when its id is the child id derived from that cause, the ordinal the id carries and its
--                                 type; NULL otherwise. IMMUTABLE, pure arithmetic and one SHA-256.
--                wh_received_stream_order (last word 1391, copied whole) the delta: an event with neither an origin commit
--                                 sequence nor an origin stream version that is a composite's child is placed by its
--                                 composite's id wherever the order places an event by its id, and its own id breaks the
--                                 tie among its siblings. ReplayEventOrder in C# applies the same rule.
--
--              Cost: an event that carries a position reads nothing new. An event without one reads its body row by its key
--              (one probe of wh_event_body's primary key) and hashes once. Not on the receive or claim path except through
--              the straggler confirmation, which runs this order for a flagged event only (1431).
--
--              Rolling deploys: no signature changes. An instance of an earlier release replays such a child by its own id,
--              as before, and this order, which the re-sequence window and the straggler confirmation read, places it by its
--              composite: the re-sequence stores the stream in the new order and declares the rewinds of the perspectives it
--              moves, and an older instance folding the stream by id is corrected by that rewind once it runs on a newer
--              instance. Rows written before this release are read the same way, from the first hop they stored.
--
--              Number 1490: reserved for this change (1490 to 1494).
--
-- Reversal: reversible (the down file restores 1391's wh_received_stream_order verbatim and drops _wh_composite_child_of)
-- Dependencies: 1391 (wh_received_stream_order), 286 (_wh_try_uuid), 077 (wh_event_body)
-- Objects: _wh_composite_child_of, wh_received_stream_order
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- _wh_composite_child_of: the composite a stored event was expanded from (#3216).
-- ---------------------------------------------------------------------------------------------
-- p_causation (the message the event's first hop names as its cause) when p_event_id is the child id a receiver derives
-- from it, the child's ordinal and its type: CompositeChildIdentity.ForChild in C#, which is the composite id's first 80
-- bits (version 7, variant 10), the 12-bit ordinal (read back from the id itself), then 36 bits of SHA-256 over
-- "whizbang.composite-child.v2\n{composite}\n{ordinal}\n{type}". NULL for any other event. The C# twin is
-- CompositeChildIdentity.IsDerivedChild; a test holds the two to the same answer over real ids.
SELECT __SCHEMA__.drop_all_overloads('_wh_composite_child_of');
-- <docs>fundamentals/event-store/origin-version-order#composite-children</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CompositeChildOfSqlTests.cs:CompositeChildOf_IsTheCSharpDerivation_ForEveryOrdinalAndType_AndNullOtherwiseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.CompositeChildren.cs:TheOneOrder_PlacesCompositeChildrenWhereTheCompositeWasEmitted_InTheirOrdinalOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_composite_child_of(p_event_id UUID, p_causation UUID, p_event_type TEXT)
RETURNS UUID AS $$
  SELECT p_causation
  FROM (SELECT replace(p_event_id::text, '-', '') AS e, replace(p_causation::text, '-', '') AS c) x
  CROSS JOIN LATERAL (SELECT ('x' || substr(x.e, 21, 3))::bit(12)::int AS ordinal) o
  CROSS JOIN LATERAL (
    SELECT sha256(convert_to('whizbang.composite-child.v2' || E'\n' || x.c || E'\n' || o.ordinal::text || E'\n' || p_event_type,
                             'UTF8')) AS h
  ) d
  WHERE p_causation <> __EMPTY_UUID__::uuid
    AND x.e = substr(x.c, 1, 12) || '7' || substr(x.c, 14, 3)
              || to_hex(8 | (('x' || substr(x.c, 17, 1))::bit(4)::int & 3)) || substr(x.c, 18, 3)
              || substr(x.e, 21, 3) || to_hex(get_byte(d.h, 0) & 15) || encode(substring(d.h FROM 2 FOR 4), 'hex');
$$ LANGUAGE sql IMMUTABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_composite_child_of(UUID, UUID, TEXT) IS
'#3216: p_causation when p_event_id is the child id a receiver derives from that composite, the ordinal the id carries and the type p_event_type (CompositeChildIdentity.ForChild); NULL otherwise. A composite''s child without an origin position is placed by the composite''s id, never its own.';

-- ---------------------------------------------------------------------------------------------
-- wh_received_stream_order: 1391's, whole, with 1490's place of a composite's child (#3216).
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
-- 1490 (#3216): an event that carries neither an origin commit sequence nor an origin stream version and is a composite's
-- derived child (_wh_composite_child_of) is placed by its composite's id wherever the order places an event by its id, and
-- events placed before the same anchor break a tie by that id, then their own: a child takes its composite's place, never
-- its own id's, and keeps its ordinal among its siblings (ReplayEventOrder in C#).
-- <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.OneRule.cs:TheOrder_InSqlAndInCSharp_AgreeOverGeneratedStreams_UnderBothRulesAsync</tests>
-- <docs>fundamentals/event-store/origin-version-order#composite-children</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.CompositeChildren.cs:TheOneOrder_PlacesCompositeChildrenWhereTheCompositeWasEmitted_InTheirOrdinalOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.CompositeChildren.cs:CompositeChildrenReceivedAfterTheAppliedCreatingEvent_AreNoStragglers_WhateverTheirIdsAsync</tests>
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
           COALESCE(p_version_first AND s.origin_stream_version > 0, FALSE) AS backbone,
           -- 1490 (#3216): the id the event is placed by when nothing positional places it: its composite's, for a
           -- composite's derived child without a position (its first hop, read from its body row only for such an
           -- event); its own otherwise.
           CASE WHEN COALESCE(s.origin_commit_sequence > 0 OR s.origin_stream_version > 0, FALSE) THEN s.event_id
                ELSE COALESCE(__SCHEMA__._wh_composite_child_of(s.event_id, (
                       SELECT __SCHEMA__._wh_try_uuid(COALESCE(h.hop ->> 'ca', h.hop ->> 'CausationId'))
                       FROM __SCHEMA__.wh_event_body b
                       CROSS JOIN LATERAL (SELECT COALESCE(b.metadata -> 'Hops', b.metadata -> 'hops') -> 0 AS hop) h
                       WHERE b.event_id = s.event_id), s.event_type), s.event_id)
           END AS place_event_id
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
    SELECT r.event_id, r.origin, 1 AS phase, r.ver AS pos, r.place_event_id
    FROM received r
    WHERE NOT r.backbone AND r.seq IS NULL
    UNION ALL
    SELECT r.event_id, r.origin, 2, r.seq, r.place_event_id
    FROM received r
    WHERE NOT r.backbone AND p_version_first
  ),
  -- The first anchor above each placed event, found by a running minimum over a descending sort (never a comparison of
  -- every pair): lane 1 by position, an anchor at an equal position not above (the placed event sorts first in a tie);
  -- lane 2 by id against the anchors without a position; lane 3 by id against every anchor, for an event without one.
  -- 1490 (#3216): in lane 3 the event is compared by the id it is placed by (key_event_id), its composite's for a child.
  lanes AS (
    SELECT p.origin, p.phase, 1 AS lane, p.event_id, NULL::BIGINT AS rank, p.pos AS key_pos, 0 AS key_tie, p.event_id AS key_event_id
    FROM placed p WHERE p.pos IS NOT NULL
    UNION ALL
    SELECT a.origin, a.phase, 1, a.event_id, a.rank, a.pos, 1, a.event_id FROM anchors a WHERE a.pos IS NOT NULL
    UNION ALL
    SELECT p.origin, p.phase, 2, p.event_id, NULL, NULL, 0, p.event_id FROM placed p WHERE p.pos IS NOT NULL
    UNION ALL
    SELECT a.origin, a.phase, 2, a.event_id, a.rank, NULL, 0, a.event_id FROM anchors a WHERE a.pos IS NULL
    UNION ALL
    SELECT p.origin, p.phase, 3, p.event_id, NULL, NULL, 0, p.place_event_id FROM placed p WHERE p.pos IS NULL
    UNION ALL
    SELECT a.origin, a.phase, 3, a.event_id, a.rank, NULL, 0, a.event_id FROM anchors a
  ),
  above AS (
    SELECT l.phase, l.lane, l.event_id, l.rank,
           min(l.rank) OVER (PARTITION BY l.origin, l.phase, l.lane
                             ORDER BY l.key_pos DESC NULLS LAST, l.key_tie ASC, l.key_event_id DESC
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
             ORDER BY COALESCE(a1.rank, f1.place), (a1.rank IS NOT NULL), (r.ver IS NOT NULL), COALESCE(r.ver, 0), r.place_event_id,
                      r.event_id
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
'#3132: the one SQL implementation of a received stream''s order. 1490 (#3216): a composite''s derived child without an origin position is placed by its composite''s id wherever an event is placed by its id, its own id breaking the tie among its siblings. Each received event of p_stream_id (of p_event_types, when given: the order a replay that reads only them folds, which is not the whole stream''s order restricted to them) with the version it is stored at (stored_version) and the version its origins'' order gives it (ordered_version): each origin''s events dealt, in the origin''s order, into the versions that origin''s events hold, local events never read. The origin''s order is rule 2''s when p_version_first, rule 1''s otherwise (ReplayEventOrder in C#, held to this by a property test). The re-sequence window marks a stream when an event''s two versions differ, and the re-sequence''s plan is those events, so the two cannot disagree. Reads the stream''s received events once, by its index. Read-only.';
