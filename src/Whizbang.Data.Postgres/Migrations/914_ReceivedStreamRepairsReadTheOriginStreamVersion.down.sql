-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 914_ReceivedStreamRepairsReadTheOriginStreamVersion.sql: restores 555's
-- wh_received_stream_order_window and 590's wh_origin_position_fill_plan, which read no origin stream version.
-- Objects: wh_received_stream_order_window, wh_origin_position_fill_plan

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
           lag(es.event_id) OVER (PARTITION BY es.stream_id, es.origin_service_id ORDER BY es.version ASC) AS prev_id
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
           EXISTS (SELECT 1 FROM received r WHERE r.stream_id = w.stream_id AND r.prev_id > r.event_id)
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
'#1629: the next p_window streams after p_after_stream_id, each marked out of its origins'' order (for one origin, a later version holding a lower id or a later positioned event a lower origin sequence), with why an out-of-order stream is left alone (Ephemeral, Collective or Archived, the names of ResequenceSkipReason). Read-only.';


SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_fill_plan');
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:FillPlan_ReturnsTheOriginsEventsOfTheStreamsTheFillTouches_OnlyAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_fill_plan(p_origin UUID, p_event_ids UUID[])
RETURNS TABLE(stream_id UUID, event_id UUID, version BIGINT, origin_commit_sequence BIGINT, event_type TEXT) AS $$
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
  SELECT es.stream_id, es.event_id, es.version::bigint, es.origin_commit_sequence, es.event_type::text
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = ANY(v_streams)
    AND es.origin_service_id = p_origin
  ORDER BY es.stream_id, es.version;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_fill_plan(UUID, UUID[]) IS
'590 (#2571, from 561): locks the streams holding a named event received from p_origin without a position (the emit chain''s per-stream lock, in stream order) and returns p_origin''s events of those streams by version, with their types, for the caller to decide which perspectives the fill reorders.';

