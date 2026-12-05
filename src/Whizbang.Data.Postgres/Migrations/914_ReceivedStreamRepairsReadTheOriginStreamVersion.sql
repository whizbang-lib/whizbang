-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 914_ReceivedStreamRepairsReadTheOriginStreamVersion.sql
-- Date: 2026-12-04
-- Description: The received-stream re-sequence and the origin-position fill read each event's origin stream version, so
--              neither undoes the order the receive chain stores a stream in (#2800, #2801).
--
--              Since 913 a received event without a commit sequence is placed by its origin stream version. The two
--              repairs that re-derive that order read the stream themselves and placed such an event by its id: the
--              re-sequence (#1629, in the maintenance cycle by default) would have stored a cascade received before its
--              stamp back in its ids' hash order, and the fill (#2544) would have judged a fill that lands where the
--              version already placed the event as a reorder and rewound for it.
--
--                wh_received_stream_order_window  555's definition copied: a later version of one origin is out of
--                                       order when its origin version is below the previous one's, both carrying one,
--                                       and by the ids only otherwise. The planner (ReceivedStreamOrder) decides the
--                                       moves; this is its candidate filter.
--                wh_origin_position_fill_plan     590's definition copied, one column appended (origin_stream_version).
--
--              Cost: the window adds one window function over the rows it already reads; the plan returns a column of
--              the rows it already returns. Neither is on the receive, claim or drain path.
--
--              Number 914: the third of the range reserved for #2800 and #2801 (912 to 915).
--
-- Reversal: reversible (the down file restores 555's window and 590's plan)
-- Dependencies: 912 (wh_event_store.origin_stream_version), 555 (wh_received_stream_order_window), 590
--               (wh_origin_position_fill_plan)
-- Objects: wh_received_stream_order_window, wh_origin_position_fill_plan
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_received_stream_order_window: 555's definition, marking by origin version where both events carry one (914).
-- ---------------------------------------------------------------------------------------------
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Window_AStreamInItsOriginVersionOrder_IsNotMarked_WhateverItsIdsAsync</tests>
-- <docs>operations/infrastructure/resequencing-received-streams#finding-the-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Window_MarksEveryStreamThePlannerWouldMove_AndNoStreamInOrder_OverEveryArrangementAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Resequence_EphemeralCollectiveAndArchivedStreams_AreLeftAloneAndReportedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_received_stream_order_window(p_after_stream_id UUID, p_window INTEGER)
RETURNS TABLE(stream_id UUID, out_of_order BOOLEAN, skip_reason TEXT) AS $$
  WITH w AS (
    SELECT DISTINCT es.stream_id
    FROM __SCHEMA__.wh_event_store es
    WHERE es.stream_id > p_after_stream_id
    ORDER BY es.stream_id ASC
    LIMIT p_window
  ),
  received AS (
    SELECT es.stream_id, es.event_id, es.version, es.origin_service_id,
           COALESCE(es.origin_commit_sequence, 0) AS seq,
           lag(es.event_id) OVER (PARTITION BY es.stream_id, es.origin_service_id ORDER BY es.version ASC) AS prev_id,
           -- 914 (#2800): the origin versions, which order an origin's events that carry them; the id only where not.
           es.origin_stream_version AS ver,
           lag(es.origin_stream_version) OVER (PARTITION BY es.stream_id, es.origin_service_id ORDER BY es.version ASC) AS prev_ver
    FROM __SCHEMA__.wh_event_store es
    JOIN w ON w.stream_id = es.stream_id
    WHERE es.origin_service_id IS NOT NULL
      AND es.origin_service_id <> __EMPTY_UUID__::uuid
  ),
  positioned AS (
    SELECT r.stream_id, r.seq,
           lag(r.seq) OVER (PARTITION BY r.stream_id, r.origin_service_id ORDER BY r.version ASC) AS prev_seq
    FROM received r
    WHERE r.seq > 0
  ),
  marked AS (
    SELECT w.stream_id,
           EXISTS (SELECT 1 FROM received r WHERE r.stream_id = w.stream_id
                     AND CASE WHEN r.prev_ver IS NOT NULL AND r.ver IS NOT NULL THEN r.prev_ver > r.ver
                              ELSE r.prev_id > r.event_id END)
           OR EXISTS (SELECT 1 FROM positioned p WHERE p.stream_id = w.stream_id AND p.prev_seq > p.seq) AS out_of_order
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
'#1629: the next p_window streams after p_after_stream_id, each marked out of its origins'' order (for one origin, a later version holding a lower id or a later positioned event a lower origin sequence; 914, #2800: a later version a lower origin stream version when both carry one, the id only otherwise), with why an out-of-order stream is left alone (Ephemeral, Collective or Archived, the names of ResequenceSkipReason). Read-only.';


-- ---------------------------------------------------------------------------------------------
-- wh_origin_position_fill_plan: 590's definition, returning each event's origin stream version (914).
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_fill_plan');
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:FillPlan_ReturnsEachEventsOriginVersionAsync</tests>
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:FillPlan_ReturnsTheOriginsEventsOfTheStreamsTheFillTouches_OnlyAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_fill_plan(p_origin UUID, p_event_ids UUID[])
RETURNS TABLE(stream_id UUID, event_id UUID, version BIGINT, origin_commit_sequence BIGINT, event_type TEXT,
  -- 914 (#2800): appended, so a caller that reads by position reads what it read before.
  origin_stream_version BIGINT) AS $$
DECLARE
  v_streams UUID[];
BEGIN
  SELECT array_agg(DISTINCT es.stream_id ORDER BY es.stream_id) INTO v_streams
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids)
    AND es.origin_service_id = p_origin
    AND es.origin_commit_sequence IS NULL;
  IF v_streams IS NULL THEN
    RETURN;
  END IF;

  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
  FROM unnest(v_streams) AS s(sid);

  RETURN QUERY
  SELECT es.stream_id, es.event_id, es.version::bigint, es.origin_commit_sequence, es.event_type::text, es.origin_stream_version
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = ANY(v_streams)
    AND es.origin_service_id = p_origin
  ORDER BY es.stream_id, es.version;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_fill_plan(UUID, UUID[]) IS
'590 (#2571, from 561): locks the streams holding a named event received from p_origin without a position (the emit chain''s per-stream lock, in stream order) and returns p_origin''s events of those streams by version, with their types and (914, #2800) origin stream versions, for the caller to decide which perspectives the fill reorders.';

