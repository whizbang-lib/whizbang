-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1308_APlacedChildReaskReadsItsIdentityStreamsByTheirIndex.sql (#3067): restores 1305's
-- wh_placed_child_reask_ask (copied whole), and drops the read markers and the identity rows' index.
-- Objects: wh_placed_child_reask_streams, idx_integrity_ledger_identity, wh_placed_child_reask_ask
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

DROP TABLE IF EXISTS __SCHEMA__.wh_placed_child_reask_streams;
DROP INDEX IF EXISTS __SCHEMA__.idx_integrity_ledger_identity;

-- ── wh_placed_child_reask_ask: back to its last word in 1305 (copied whole) ──
SELECT __SCHEMA__.drop_all_overloads('wh_placed_child_reask_ask');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_TakesThePlacedChildrenOfAnIdentityStream_AtMostThreeTimes_WithADoublingWaitAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_placed_child_reask_ask(
  p_batch INTEGER,
  p_recheck INTERVAL,
  p_now TIMESTAMPTZ,
  p_max_asks INTEGER DEFAULT 3
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[]) AS $$
#variable_conflict use_column
DECLARE
  v_origin UUID;
  v_ids UUID[];
BEGIN
  INSERT INTO __SCHEMA__.wh_placed_child_reasks (event_id, origin_service_id)
  SELECT DISTINCT es.event_id, es.origin_service_id
  FROM __SCHEMA__.wh_integrity_ledger l
  JOIN __SCHEMA__.wh_event_store es ON es.stream_id = l.stream_id AND es.origin_service_id = l.origin_service_id
  WHERE l.lost_reason = 'identity' AND l.lost_at IS NOT NULL AND l.stream_id <> __EMPTY_UUID__::uuid
    AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_answers_ids a WHERE a.origin_service_id = l.origin_service_id)
    AND es.origin_commit_sequence IS NOT NULL
    AND COALESCE(es.flags, 0) & 256 = 0
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_placed_child_origin_ids p WHERE p.event_id = es.event_id)
    AND EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store o
      WHERE o.event_id <> es.event_id AND o.origin_service_id = es.origin_service_id
        AND o.event_id BETWEEN (left(replace(es.event_id::text, '-', ''), 20) || '000000000000')::uuid
                           AND (left(replace(es.event_id::text, '-', ''), 20) || 'ffffffffffff')::uuid)
  ON CONFLICT (event_id) DO NOTHING;

  DELETE FROM __SCHEMA__.wh_placed_child_reasks r
  WHERE EXISTS (SELECT 1 FROM __SCHEMA__.wh_placed_child_origin_ids p WHERE p.event_id = r.event_id)
     OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = r.event_id);

  SELECT r.origin_service_id INTO v_origin
  FROM __SCHEMA__.wh_placed_child_reasks r
  WHERE r.asks < GREATEST(p_max_asks, 0) AND (r.next_ask_at IS NULL OR r.next_ask_at <= p_now)
  ORDER BY r.origin_service_id
  LIMIT 1;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  SELECT array_agg(x.event_id ORDER BY x.event_id) INTO v_ids
  FROM (
    SELECT r.event_id FROM __SCHEMA__.wh_placed_child_reasks r
    WHERE r.origin_service_id = v_origin AND r.asks < GREATEST(p_max_asks, 0)
      AND (r.next_ask_at IS NULL OR r.next_ask_at <= p_now)
    ORDER BY r.event_id
    LIMIT GREATEST(p_batch, 1)
  ) x;

  UPDATE __SCHEMA__.wh_placed_child_reasks r
  SET asks = r.asks + 1, next_ask_at = p_now + p_recheck * power(2, r.asks)
  WHERE r.event_id = ANY(v_ids);

  RETURN QUERY SELECT v_origin, v_ids;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_placed_child_reask_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTEGER) IS
'1305 (#3010): the next batch of one origin''s held events (an origin that answered as this release does), in streams recorded as a settled identity difference (lost_reason identity), that share their composite prefix with another held event and have no origin id recorded; each asked at most p_max_asks times, waiting p_recheck * 2^asks between asks.';
