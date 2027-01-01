-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1206_AVersionWalkWithNothingAfterItsPositionWritesNothing.sql
-- Date: 2026-12-10
-- Description: The origin stream version walk (1204, #2994) writes nothing when no origin has a received event after its
--              walk's position.
--
--              1204's ask took the origin asked longest ago and, having read nothing after its position, still wrote its
--              walk row (updated_at). Once every origin's history is asked, every maintenance cycle rewrote a walk row
--              and asked nothing: a lap without progress, which the convergence harness (#3010) reports for every era run
--              under stream order rule 2.
--
--                wh_origin_version_ask: the origin is taken only when it holds a received event after its walk's
--                               position (one probe of idx_event_store_origin_lane per walk row read). An origin with
--                               none is passed and not written, so an idle walk writes nothing, and an origin that is
--                               caught up never takes the turn of one that has an event to ask about. Everything else is
--                               1204's: the rule 1 guard, the walk rows' upsert, the read bound and the advance.
--
--              Cost: one index probe per walk row the selection reads (one walk row per origin), instead of a write per
--              call. Maintenance cycle and idle-gated integrity drain only, never the receive, claim or drain path.
--
--              Number 1206: the seventh of the range reserved for #2994 (1200 to 1209).
--
-- Reversal: reversible (1206_AVersionWalkWithNothingAfterItsPositionWritesNothing.down.sql restores 1204's ask)
-- Dependencies: 1204 (wh_origin_version_ask, wh_origin_version_walk), 155 (idx_event_store_origin_lane), 1200 (the switch)
-- Objects: wh_origin_version_ask
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- ── wh_origin_version_ask: last word 1204, copied whole; 1206 takes only an origin with a row after its position ──
-- <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_NamesTheReceivedEventsThatHoldASequenceAndNoVersion_InTheOriginsOrder_AndAdvancesPastWhatItReadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_WhileRuleOneIsInForce_AsksNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_TakesTheOriginAskedLongestAgo_AndReadsNoMoreThanItsBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_WithNothingAfterAnyWalksPosition_WritesNoWalk_UntilANewlyReceivedEventIsAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_PassesAnOriginWithNothingAfterItsPosition_SoAnotherOriginsNewEventIsAskedAtOnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_version_ask(
  p_batch_size INTEGER,
  p_max_read INTEGER,
  p_now TIMESTAMPTZ
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], rows_read INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_batch INTEGER := GREATEST(p_batch_size, 1);
  v_bound INTEGER := GREATEST(p_batch_size, COALESCE(p_max_read, p_batch_size), 1);
  v_origin UUID;
  v_after BIGINT;
  v_ids UUID[];
  v_read INTEGER;
  v_last BIGINT;
BEGIN
  -- Rule 1 orders nothing by a filled version, and nothing changes before every instance has reached rule 2.
  IF NOT __SCHEMA__._wh_stream_order_version_first() THEN
    RETURN;
  END IF;

  -- Every origin events are held from, one probe of the lane index per origin (a skip scan).
  INSERT INTO __SCHEMA__.wh_origin_version_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE es.origin_service_id IS NOT NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT w.origin_service_id, w.after_sequence INTO v_origin, v_after
  FROM __SCHEMA__.wh_origin_version_walk w
  -- An origin that answered no versions (an earlier release) is asked again only once its wait has passed.
  WHERE (w.next_ask_at IS NULL OR w.next_ask_at <= p_now)
    -- 1206: only an origin with a row after its walk's position, one probe of its lane index. An origin with none is
    -- passed and its walk is not written, so an idle walk writes nothing and never holds the turn of one with work.
    AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                WHERE es.origin_service_id = w.origin_service_id
                  AND es.origin_commit_sequence > w.after_sequence)
  ORDER BY w.updated_at ASC NULLS FIRST, w.origin_service_id
  LIMIT 1
  FOR UPDATE SKIP LOCKED;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  -- Up to v_bound rows after the walk's position, in the origin's order; the batch consumes every row up to its
  -- v_batch-th one without a version, so a run of versioned rows never spends a request.
  WITH r AS (
    SELECT es.event_id, es.origin_commit_sequence AS seq, es.origin_stream_version IS NULL AS unversioned
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id = v_origin
      AND es.origin_commit_sequence > v_after
    ORDER BY es.origin_commit_sequence
    LIMIT v_bound
  ),
  numbered AS (
    SELECT r.*, count(*) FILTER (WHERE r.unversioned) OVER (ORDER BY r.seq) AS asked_so_far
    FROM r
  )
  SELECT array_agg(n.event_id ORDER BY n.seq) FILTER (WHERE n.unversioned), count(*)::int, max(n.seq)
    INTO v_ids, v_read, v_last
  FROM numbered n
  WHERE n.asked_so_far < v_batch OR (n.asked_so_far = v_batch AND n.unversioned);

  UPDATE __SCHEMA__.wh_origin_version_walk w
  SET after_sequence = COALESCE(v_last, w.after_sequence),
      asked = w.asked + COALESCE(cardinality(v_ids), 0),
      updated_at = p_now
  WHERE w.origin_service_id = v_origin;

  RETURN QUERY SELECT v_origin, COALESCE(v_ids, ARRAY[]::UUID[]), COALESCE(v_read, 0);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_version_ask(INTEGER, INTEGER, TIMESTAMPTZ) IS
  'Issue #2994: takes the origin asked longest ago and returns the next p_batch_size of its received events that hold a '
  'commit sequence and no origin stream version, after its walk''s position, reading at most p_max_read rows; advances '
  'the walk past every row it consumed. Nothing while stream order rule 1 is in force. 1206: takes only an origin with a '
  'row after its walk''s position, so an ask with nothing to read writes nothing. Called by the origin-position-fill '
  'maintenance step.';
