-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1328_TheResequenceWindowReadsOnlyItsStreams.sql
-- Date: 2026-12-14
-- Description: The received-stream re-sequence's window reads its own streams and nothing else of the store (#3087).
--
--              The window gathered the store's distinct streams after the walk's position and joined them to the event
--              table for their received events. Under the generic plan a prepared caller settles into, and on a store
--              whose statistics trail a bulk load, that join was planned as a hash join over a scan of the whole event
--              table (and the streams as a sort of every distinct stream), so each window of a hundred streams read the
--              store about twice: at production volume, a pass over the store per call, once per window of the walk.
--              The stream order rule was also read once per row instead of once per call.
--
--                wh_received_stream_order_window  1203's definition copied, with the delta: the window's streams are
--                                       walked one index descent at a time (the first stream after the last, through
--                                       idx_event_store_stream, p_window times); each stream's received events are read
--                                       by its own probe of the same index, kept per stream (a lateral read with
--                                       OFFSET 0, so it is never flattened into a join over a scan of the store); the
--                                       rule is read once. What it marks, its skip reasons and its order are 1203's.
--
--              Cost: one index descent per stream of the window and one index probe per stream for its events, whatever
--              the statistics say. No index is added. Not on the receive, claim or drain path.
--
--              Rolling deploys: the name and argument list are unchanged, so every instance calls the one definition.
--
--              Number 1328: reserved for this change (#3087).
--
-- Reversal: reversible (the down file restores 1203's definition)
-- Dependencies: 1203 (wh_received_stream_order_window), 1200 (_wh_stream_order_version_first)
-- Objects: wh_received_stream_order_window
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_received_stream_order_window: 1203's definition, its window read by index (1328).
-- ---------------------------------------------------------------------------------------------
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Window_AStreamInItsOriginVersionOrder_IsNotMarked_WhateverItsIdsAsync</tests>
-- <docs>operations/infrastructure/resequencing-received-streams#finding-the-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Window_MarksEveryStreamThePlannerWouldMove_AndNoStreamInOrder_OverEveryArrangementAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Resequence_EphemeralCollectiveAndArchivedStreams_AreLeftAloneAndReportedAsync</tests>
-- <docs>fundamentals/event-store/origin-version-order#every-place-that-decides-a-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.VersionFirst.cs:Window_UnderRuleTwo_MarksEveryStreamThePlannerWouldMove_AndNoPureStreamInOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Window.cs:Window_OnALargeStore_ReadsAtMostItsWindowPerCallAsync</tests>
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
  received AS (
    SELECT es.stream_id, es.event_id, es.version, es.origin_service_id,
           COALESCE(es.origin_commit_sequence, 0) AS seq,
           -- 914 (#2800): the origin versions, which order an origin's events that carry them; the id only where not.
           es.origin_stream_version AS ver,
           -- 1203 (#2994): a backbone event of rule 2 carries an origin stream version. Each lag is over the events of
           -- the row's own kind (backbone or not): under rule 1 no event is backbone, and they are 914's lags.
           rule.version_first,
           (rule.version_first AND es.origin_stream_version IS NOT NULL) AS backbone,
           lag(es.event_id) OVER kind AS prev_id,
           lag(es.origin_stream_version) OVER kind AS prev_ver,
           -- 1203: what places an event without a version against the backbone: the row stored just before it, the
           -- highest commit sequence among the versioned events stored before it, and what the origin's events hold.
           lag(es.origin_stream_version IS NOT NULL) OVER stored AS prev_versioned,
           lag(COALESCE(es.origin_commit_sequence, 0)) OVER stored AS prev_seq,
           max(es.origin_commit_sequence) FILTER (WHERE es.origin_stream_version IS NOT NULL)
             OVER (stored ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS versioned_seq_before,
           bool_or(es.origin_stream_version IS NOT NULL) OVER origin_events AS any_versioned,
           bool_or(es.origin_stream_version IS NULL) OVER origin_events AS any_unversioned,
           bool_or(es.origin_commit_sequence IS NULL) OVER origin_events AS any_unsequenced
    FROM w
    CROSS JOIN rule
    -- 1328 (#3087): each stream's received events read by its own index probe (idx_event_store_stream). OFFSET 0 keeps
    -- the probe per stream: a flattened join may be planned as a hash join over a scan of the whole store.
    CROSS JOIN LATERAL (
      SELECT s.stream_id, s.event_id, s.version, s.origin_service_id, s.origin_commit_sequence, s.origin_stream_version
      FROM __SCHEMA__.wh_event_store s
      WHERE s.stream_id = w.stream_id
        AND s.origin_service_id IS NOT NULL
        AND s.origin_service_id <> __EMPTY_UUID__::uuid
      OFFSET 0
    ) es
    WINDOW origin_events AS (PARTITION BY es.stream_id, es.origin_service_id),
           stored AS (PARTITION BY es.stream_id, es.origin_service_id ORDER BY es.version ASC),
           kind AS (PARTITION BY es.stream_id, es.origin_service_id, (rule.version_first AND es.origin_stream_version IS NOT NULL)
                    ORDER BY es.version ASC)
  ),
  positioned AS (
    SELECT r.stream_id, r.seq,
           lag(r.seq) OVER (PARTITION BY r.stream_id, r.origin_service_id ORDER BY r.version ASC) AS prev_seq
    FROM received r
    -- 1203: rule 2's backbone is ordered by version, whatever its commit sequences say.
    WHERE r.seq > 0 AND NOT r.backbone
  ),
  marked AS (
    SELECT w.stream_id,
           EXISTS (SELECT 1 FROM received r WHERE r.stream_id = w.stream_id AND NOT r.backbone
                     AND CASE WHEN r.prev_ver IS NOT NULL AND r.ver IS NOT NULL THEN r.prev_ver > r.ver
                              ELSE r.prev_id > r.event_id END)
           OR EXISTS (SELECT 1 FROM positioned p WHERE p.stream_id = w.stream_id AND p.prev_seq > p.seq)
           -- 1203 (#2994), rule 2: the backbone out of its version order (the id breaking a tie).
           OR EXISTS (SELECT 1 FROM received r WHERE r.stream_id = w.stream_id AND r.backbone
                     AND (r.prev_ver > r.ver OR (r.prev_ver = r.ver AND r.prev_id > r.event_id)))
           -- 1203 (#2994), rule 2: an origin whose events mix versioned and not. An event without a version goes just
           -- before the first versioned event with a higher commit sequence, so it is misplaced when a versioned event
           -- stored before it carries a higher sequence, or when the versioned event stored just after it is not above
           -- it by the highest sequence so far. An origin with an event that has no sequence is placed by ids, which
           -- no window reads: it is always a candidate, and the planner decides.
           OR EXISTS (SELECT 1 FROM received r WHERE r.stream_id = w.stream_id
                     AND r.version_first AND r.any_versioned AND r.any_unversioned
                     AND (r.any_unsequenced
                          OR (NOT r.backbone AND r.versioned_seq_before > r.seq)
                          OR (r.backbone AND NOT r.prev_versioned
                              AND GREATEST(COALESCE(r.versioned_seq_before, 0), r.seq) <= r.prev_seq)))
           AS out_of_order
    FROM w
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
'#1629: the next p_window streams after p_after_stream_id, each marked a candidate for the re-sequence (out of its origins'' order by the stream order rule in force), with why an out-of-order stream is left alone (Ephemeral, Collective or Archived, the names of ResequenceSkipReason). Rule 1 (914, #2800): for one origin, a later version holding a lower origin stream version when both carry one (a lower id otherwise), or a later positioned event a lower origin sequence. Rule 2 (1203, #2994): an origin''s versioned events out of version order, its events without a version out of rule 1''s order among themselves, or one of them misplaced against the versioned ones. A candidate filter: the planner (ReceivedStreamOrder) decides the moves. 1328 (#3087): the streams are found one index descent at a time and each stream''s events read by its own index probe, so a call reads its window and never the store. Read-only.';
