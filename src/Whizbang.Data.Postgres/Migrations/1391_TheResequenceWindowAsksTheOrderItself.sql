-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1391_TheResequenceWindowAsksTheOrderItself.sql
-- Date: 2026-12-16
-- Description: A received stream's order is decided by one implementation, and the re-sequence window asks it (#3132).
--
--              The window marked a stream by a check of its own: under rule 1, an event without an origin stream version
--              whose id sorted above the next one's. The plan (ReceivedStreamOrder in C#) placed events by the origin's
--              commit sequence first and by the id only to break a tie or to place an event without a position. An id
--              that does not follow its commit order (a derived id keeps its cause's timestamp, #2274) was marked by the
--              window and never moved by the plan, so such a stream was marked on every pass, for good.
--
--                wh_received_stream_order   (new) the one SQL implementation of a received stream's order: each received
--                                 event with the version it is stored at and the version its origins' order gives it
--                                 (ReplayEventOrder in C#, held to this by a property test over generated streams)
--                wh_received_stream_order_window   (last word 1328, copied whole) the delta: a stream is marked when the
--                                 order would move one of its events; its walk, its skip reasons and its order are 1328's
--
--              The re-sequence's plan is the same function's moves (PostgresReceivedStreamResequencer), so the window and
--              the plan cannot disagree.
--
--              Cost: the window reads each stream's received events once, by the stream's own index probe, as 1328 did
--              (one call of the order per stream; it is PL/pgSQL so it is never inlined into a plan that reads them twice);
--              the order is computed in memory with window functions over those rows (no per-pair comparison). No index
--              is added. Not on the receive, claim or drain path.
--
--              Rolling deploys: the window's name and arguments are unchanged. An instance of an earlier release plans in
--              C#, by the same rule, and applies through wh_resequence_stream_by_rule as before.
--
--              Number 1391: reserved for this change (#3132).
--
-- Reversal: reversible (the down file restores 1328's window and drops wh_received_stream_order)
-- Dependencies: 1328 (wh_received_stream_order_window), 1200 (_wh_stream_order_version_first)
-- Objects: wh_received_stream_order, wh_received_stream_order_window (last word 1328)
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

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

-- ---------------------------------------------------------------------------------------------
-- wh_received_stream_order_window: 1328's definition, a stream marked when the order would move an event (1391).
-- ---------------------------------------------------------------------------------------------
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Window_AStreamInItsOriginVersionOrder_IsNotMarked_WhateverItsIdsAsync</tests>
-- <docs>operations/infrastructure/resequencing-received-streams#finding-the-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Window_MarksEveryStreamThePlannerWouldMove_AndNoStreamInOrder_OverEveryArrangementAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Resequence_EphemeralCollectiveAndArchivedStreams_AreLeftAloneAndReportedAsync</tests>
-- <docs>fundamentals/event-store/origin-version-order#every-place-that-decides-a-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.VersionFirst.cs:Window_UnderRuleTwo_MarksEveryStreamThePlannerWouldMove_AndNoPureStreamInOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Window.cs:Window_OnALargeStore_ReadsAtMostItsWindowPerCallAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.OneRule.cs:Window_ARuleOneStreamInCommitOrder_WithADerivedIdAtItsTail_IsNotMarked_AndTwoPassesMoveNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.OneRule.cs:TheOrder_InSqlAndInCSharp_AgreeOverGeneratedStreams_UnderBothRulesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_received_stream_order_window(p_after_stream_id UUID, p_window INTEGER)
RETURNS TABLE(stream_id UUID, out_of_order BOOLEAN, skip_reason TEXT) AS $$
  -- 1328 (#3087): the window's streams, one index descent each (idx_event_store_stream): the first stream after the
  -- last, then the first after that, p_window times. Never the store's distinct streams gathered and sorted.
  WITH RECURSIVE walk AS (
    (SELECT es.stream_id, 1 AS n
     FROM __SCHEMA__.wh_event_store es
     WHERE es.stream_id > p_after_stream_id AND p_window > 0
     ORDER BY es.stream_id ASC
     LIMIT 1)
    UNION ALL
    SELECT (SELECT es.stream_id
            FROM __SCHEMA__.wh_event_store es
            WHERE es.stream_id > walk.stream_id
            ORDER BY es.stream_id ASC
            LIMIT 1),
           walk.n + 1
    FROM walk
    WHERE walk.stream_id IS NOT NULL AND walk.n < p_window
  ),
  w AS (
    SELECT walk.stream_id FROM walk WHERE walk.stream_id IS NOT NULL
  ),
  -- 1203 (#2994): the stream order rule in force, read once. 1328 (#3087): materialized, so it is read once per call
  -- rather than once per row the window reads.
  rule AS MATERIALIZED (
    SELECT __SCHEMA__._wh_stream_order_version_first() AS version_first
  ),
  -- 1391 (#3132): a stream is marked when the one order (wh_received_stream_order) would move one of its events, the
  -- question the re-sequence's plan answers with the same function. Each stream's received events are read once there,
  -- by the stream's own index probe. Materialized, so the verdict is read twice below and asked once.
  marked AS MATERIALIZED (
    SELECT w.stream_id,
           EXISTS (SELECT 1 FROM __SCHEMA__.wh_received_stream_order(w.stream_id, rule.version_first) o
                   WHERE o.ordered_version <> o.stored_version) AS out_of_order
    FROM w
    CROSS JOIN rule
  )
  SELECT m.stream_id, m.out_of_order,
         CASE
           WHEN NOT m.out_of_order THEN NULL
           WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                        WHERE es.stream_id = m.stream_id AND COALESCE(es.flags, 0) & 8 <> 0) THEN 'Ephemeral'
           WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                        WHERE es.stream_id = m.stream_id AND COALESCE(es.flags, 0) & 1 <> 0) THEN 'Collective'
           WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_manifest am WHERE am.stream_id = m.stream_id)
             OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive ea WHERE ea.stream_id = m.stream_id) THEN 'Archived'
         END
  FROM marked m
  ORDER BY m.stream_id ASC;
$$ LANGUAGE sql STABLE;


COMMENT ON FUNCTION __SCHEMA__.wh_received_stream_order_window(UUID, INTEGER) IS
'#1629: the next p_window streams after p_after_stream_id, each marked a candidate for the re-sequence, with why an out-of-order stream is left alone (Ephemeral, Collective or Archived, the names of ResequenceSkipReason). 1391 (#3132): a stream is marked exactly when its origins'' order by the stream order rule in force (wh_received_stream_order, the one implementation the re-sequence''s plan reads too) would move one of its events, so a stream the plan leaves in place is never marked. 1328 (#3087): the streams are found one index descent at a time and each stream''s events read by its own index probe, so a call reads its window and never the store. Read-only.';
