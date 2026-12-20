-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1513_TheFillAndTheCatchUpPlaceACompositeChildByItsComposite.sql (#3216), reversible: both functions go
-- back to their earlier definitions (914, 917), verbatim, without composite_id.
-- Objects: wh_origin_position_fill_plan, wh_replay_order_catch_up_events
-- Constants: the double-underscore tokens in this file (for example __CATEGORY_PERSPECTIVE__) are substituted at apply time (README rule 12).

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

SELECT __SCHEMA__.drop_all_overloads('wh_replay_order_catch_up_events');
-- <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:Declare_AfterADryRun_RewalksAndDeclaresARewindAtTheEarliestOutOfPlaceEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:TheOrder_IsReadFromThePerspectivesOwnTypes_AtOrBelowTheCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:AnOriginsEventsPublishedBeforeTheirStamp_AreJudgedByTheirOriginStreamVersion_AsTheReplayPlacesThemAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_replay_order_catch_up_events(
  p_stream_ids UUID[],
  p_perspective_names TEXT[],
  p_through_versions BIGINT[]
) RETURNS TABLE(cursor_ordinal INTEGER, event_id UUID, origin_service_id UUID, origin_commit_sequence BIGINT,
                 origin_stream_version BIGINT) AS $$
  SELECT r.ord::INTEGER, es.event_id, es.origin_service_id, es.origin_commit_sequence, es.origin_stream_version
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
'order, with their origin and their origin positions (commit sequence, and the stream version of 912, #2800).';
