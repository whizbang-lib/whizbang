-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1513_TheFillAndTheCatchUpPlaceACompositeChildByItsComposite.sql
-- Date: 2026-12-19
-- Description: The origin position fill and the replay-order catch-up read each composite child's composite, so they place
--              it by the one rule the replay uses (#3216).
--
--              Both decide whether a stream's order changed by computing the replay order in C# (ReplayEventOrder), from
--              the events these functions return. Neither returned the composite a child without a position was expanded
--              from, so both placed such a child by its own id while the replay, the received-stream order and the receive
--              chain place it by its composite: the fill judged its own filling of a child's position a reordering and
--              declared a rewind it did not need, and the catch-up found a stream stored in the replay's order out of
--              place.
--
--                wh_origin_position_fill_plan (last word 914, replaced) appends composite_id.
--                wh_replay_order_catch_up_events (last word 917, replaced; transitional) appends composite_id.
--
--              composite_id is _wh_composite_child_of of the event's stored first hop, read only for an event without an
--              origin position (one primary-key probe of wh_event_body and one hash), as wh_received_stream_order reads it.
--
--              Cost: neither is on the claim, inbox, receive or commit path. The fill plan reads the body row of each of
--              the origin's unpositioned events in the streams it locks; the catch-up, of each unpositioned event a cursor
--              applied, once per pass.
--
--              Rolling deploys: the column is appended, so an instance of an earlier release, which names the columns it
--              reads, reads what it read before.
--
--              Number 1513: reserved for #3216 (1510 to 1514).
--
-- Reversal: reversible (the down file restores 914's and 917's definitions verbatim)
-- Dependencies: 914 (wh_origin_position_fill_plan), 917 (wh_replay_order_catch_up_events), 1511 (_wh_composite_child_of),
--               286 (_wh_try_uuid), 077 (wh_event_body)
-- Objects: wh_origin_position_fill_plan, wh_replay_order_catch_up_events
-- Constants: the double-underscore tokens in this file (for example __CATEGORY_PERSPECTIVE__) are substituted at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_origin_position_fill_plan: 914's, with each event's composite (1513).
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_fill_plan');
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:FillPlan_ReturnsEachEventsOriginVersionAsync</tests>
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:FillPlan_ReturnsTheOriginsEventsOfTheStreamsTheFillTouches_OnlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.CompositeChildren.cs:CompositeChildrenGivenTheirPositionsByTheFill_DeclareNoRewindAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_fill_plan(p_origin UUID, p_event_ids UUID[])
RETURNS TABLE(stream_id UUID, event_id UUID, version BIGINT, origin_commit_sequence BIGINT, event_type TEXT,
  -- 914 (#2800): appended, so a caller that reads by position reads what it read before.
  origin_stream_version BIGINT,
  -- 1513 (#3216): appended likewise: the composite an event without a position was expanded from, or NULL.
  composite_id UUID) AS $$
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
  SELECT es.stream_id, es.event_id, es.version::bigint, es.origin_commit_sequence, es.event_type::text, es.origin_stream_version,
         -- 1513 (#3216): the composite an event without a position was expanded from, read from the first hop its body
         -- row stored (_wh_composite_child_of); NULL for any other event. Its place is that composite's.
         CASE WHEN es.origin_commit_sequence IS NULL AND es.origin_stream_version IS NULL
              THEN __SCHEMA__._wh_composite_child_of(es.event_id, (
                     SELECT __SCHEMA__._wh_try_uuid(COALESCE(h.hop ->> 'ca', h.hop ->> 'CausationId'))
                     FROM __SCHEMA__.wh_event_body b
                     CROSS JOIN LATERAL (SELECT COALESCE(b.metadata -> 'Hops', b.metadata -> 'hops') -> 0 AS hop) h
                     WHERE b.event_id = es.event_id), es.event_type)
         END
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = ANY(v_streams)
    AND es.origin_service_id = p_origin
  ORDER BY es.stream_id, es.version;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_fill_plan(UUID, UUID[]) IS
'590 (#2571, from 561): locks the streams holding a named event received from p_origin without a position (the emit chain''s per-stream lock, in stream order) and returns p_origin''s events of those streams by version, with their types and (914, #2800) origin stream versions, for the caller to decide which perspectives the fill reorders. 1513 (#3216): and, for an event without a position, the composite it was expanded from (composite_id), so the caller places it as the replay does and a fill that lands where the composite already placed it changes nothing.';

-- ---------------------------------------------------------------------------------------------
-- wh_replay_order_catch_up_events: 917's, with each event's composite (1513). TRANSITIONAL (#2810), remove before 1.0.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_replay_order_catch_up_events');
-- <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:Declare_AfterADryRun_RewalksAndDeclaresARewindAtTheEarliestOutOfPlaceEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:TheOrder_IsReadFromThePerspectivesOwnTypes_AtOrBelowTheCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:AnOriginsEventsPublishedBeforeTheirStamp_AreJudgedByTheirOriginStreamVersion_AsTheReplayPlacesThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:ACompositesChildren_StoredWhereTheirCompositeWasEmitted_AreInTheReplaysOrder_WhateverTheirIdsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_replay_order_catch_up_events(
  p_stream_ids UUID[],
  p_perspective_names TEXT[],
  p_through_versions BIGINT[]
) RETURNS TABLE(cursor_ordinal INTEGER, event_id UUID, origin_service_id UUID, origin_commit_sequence BIGINT,
                 origin_stream_version BIGINT,
                 -- 1513 (#3216): appended: the composite an event without a position was expanded from, or NULL.
                 composite_id UUID) AS $$
  SELECT r.ord::INTEGER, es.event_id, es.origin_service_id, es.origin_commit_sequence, es.origin_stream_version,
         -- 1513 (#3216): the composite an event without a position was expanded from, read from the first hop its body
         -- row stored (_wh_composite_child_of); NULL for any other event. Its place is that composite's.
         CASE WHEN es.origin_commit_sequence IS NULL AND es.origin_stream_version IS NULL
              THEN __SCHEMA__._wh_composite_child_of(es.event_id, (
                     SELECT __SCHEMA__._wh_try_uuid(COALESCE(h.hop ->> 'ca', h.hop ->> 'CausationId'))
                     FROM __SCHEMA__.wh_event_body b
                     CROSS JOIN LATERAL (SELECT COALESCE(b.metadata -> 'Hops', b.metadata -> 'hops') -> 0 AS hop) h
                     WHERE b.event_id = es.event_id), es.event_type)
         END
  FROM unnest(p_stream_ids, p_perspective_names, p_through_versions) WITH ORDINALITY AS r(sid, pname, through, ord)
  JOIN __SCHEMA__.wh_event_store es ON es.stream_id = r.sid AND es.version <= r.through
  WHERE EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_message_associations ma
    WHERE ma.target_name = r.pname AND ma.association_type = __CATEGORY_PERSPECTIVE__
      AND ma.normalized_message_type = es.event_type)
  ORDER BY r.ord, es.version
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_replay_order_catch_up_events(UUID[], TEXT[], BIGINT[]) IS
'917 (#2810), TRANSITIONAL, remove before 1.0: for each (stream, perspective, version) triple, numbered from 1, the '
'stream''s events at or below the version of the types the perspective''s association rows name (a perspective with none reads nothing, as 660 rules), in stream '
'order, with their origin and their origin positions (commit sequence, and the stream version of 912, #2800). 1513 (#3216): '
'and, for an event without a position, the composite it was expanded from (composite_id), so the walk places it as the replay does.';
