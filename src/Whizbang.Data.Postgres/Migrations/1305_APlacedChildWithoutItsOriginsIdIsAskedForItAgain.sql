-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1305_APlacedChildWithoutItsOriginsIdIsAskedForItAgain.sql
-- Date: 2026-12-11
-- Description: A composite child placed under its legacy id with no origin id recorded is asked for its origin's id again,
--              so the identity difference it leaves is resolved, not only recorded (#3010).
--
--              While either side ran a release that kept no origin id for a placed child (an origin before 1192 named
--              none; an earlier consumer release dropped it), the child was placed at its origin's position under the id
--              the consumer derived before #2266, and every window holding it folds differently from the origin's with the
--              same count. 1304 records such a stream once it is seen the same way twice; nothing asked for the id after.
--
--                wh_integrity_ledger.lost_reason   'identity' (1304) for a settled identity difference, apart from the
--                                 origin's 'uncomparable' (1278), so it can be released when the difference is resolved.
--                wh_integrity_window_mismatch_is_uncomparable   last word 1278, copied whole; a recorded identity difference
--                                 explains a window as an uncomparable stream does.
--                wh_placed_child_reasks   (new) the placed children asked for their origin's id: how often, and when next.
--                wh_origin_answers_ids   (new) the origins that answered this service as a release that names its ids
--                                 does (a positions answer with stream versions, #2994, which came after 1192's ids):
--                                 only those are asked again, so an origin still on an earlier release is never asked.
--                wh_record_origin_answers_ids   records such an origin once (the fill, on such an answer; an insert
--                                 that conflicts writes nothing), and stops asking about the placed children it answered:
--                                 it names an id when it can place the child, so only a child whose answer was lost is
--                                 asked again.
--                wh_placed_child_reask_ask   the next batch of one origin's held events in a stream recorded as a settled
--                                 identity difference that share their composite prefix with another held event and have
--                                 no origin id recorded; each is asked at most p_max_asks times, the wait doubling after
--                                 each ask. The position fill sends it with the held set of the asked prefixes, so the
--                                 origin places each child by correspondence and names its own id, which the fill records.
--                wh_placed_child_held_set   wh_legacy_held_children (1191) for prefixes of the asked ids themselves.
--                wh_integrity_release_identity_rows   removes the identity rows of the streams of the given events, called
--                                 by the fill once it recorded origin ids for them: the audit compares those streams again.
--
--              Cost: the ask reads the ledger's identity rows (few) and their streams' held events through the stream index,
--              once per fill cycle; nothing on the emit, claim, inbox or apply path.
--
--              Rolling deploys: an earlier release neither asks nor records 'identity' rows. An origin is asked only
--              once it answered as this release does; if it is rolled back after that, it answers without its ids, and
--              the child is asked at most p_max_asks times.
--
--              Number 1305: after every migration of the round.
--
-- Reversal: reversible (the down file restores 1278's window function, drops the two tables and the five functions, and
--           turns identity rows into 1278's uncomparable rows)
-- Dependencies: 1278 (wh_integrity_window_mismatch_is_uncomparable), 1304 (identity rows), 1191 (wh_legacy_held_children),
--               1192 (wh_placed_child_origin_ids)
-- Objects: wh_placed_child_reasks, wh_origin_answers_ids, wh_integrity_window_mismatch_is_uncomparable,
--          wh_placed_child_reask_ask, wh_placed_child_held_set, wh_integrity_release_identity_rows,
--          wh_record_origin_answers_ids
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_placed_child_reasks (
  event_id UUID PRIMARY KEY,
  origin_service_id UUID NOT NULL,
  asks INTEGER NOT NULL DEFAULT 0,
  next_ask_at TIMESTAMPTZ NULL
);
CREATE INDEX IF NOT EXISTS idx_placed_child_reasks_origin ON __SCHEMA__.wh_placed_child_reasks (origin_service_id, next_ask_at);

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_origin_answers_ids (
  origin_service_id UUID PRIMARY KEY,
  recorded_at TIMESTAMPTZ NOT NULL
);
COMMENT ON TABLE __SCHEMA__.wh_origin_answers_ids IS
'1305 (#3010): the origins that answered a positions ask as a release that names the origin''s id of a placed child does (with stream versions, #2994). Only those are asked for the ids of children placed under their legacy ids.';
COMMENT ON TABLE __SCHEMA__.wh_placed_child_reasks IS
'1305 (#3010): the composite children placed under their legacy ids without the origin''s id that the position fill asks their origin for the id again: how often each was asked, and when it is next due. A row goes once its id is recorded.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_window_mismatch_is_uncomparable');
-- ── wh_integrity_window_mismatch_is_uncomparable: last word 1278, copied whole; 1305 reads identity rows too ──
-- <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UncomparableStreamSqlTests.cs:WindowMismatch_IsLearnedOnceTheDrillDownIsDone_AndForgottenWhenItChangesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:AnIdentityRow_ExplainsItsWindow_AsAnUncomparableRowDoesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_window_mismatch_is_uncomparable(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_since             BIGINT,
  p_until             BIGINT,
  p_difference_lo     BIGINT,
  p_difference_hi     BIGINT,
  p_difference_count  BIGINT
) RETURNS BOOLEAN AS $$
DECLARE
  v_tenant TEXT := COALESCE(p_tenant_scope, '');
  v_learned __SCHEMA__.wh_integrity_uncomparable_windows%ROWTYPE;
BEGIN
  -- 1305 (#3010): a stream recorded as a settled identity difference (1304) explains a window as one the origin cannot
  -- compare does.
  IF NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = v_tenant AND l.event_type = p_event_type
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.lost_reason IN ('uncomparable', 'identity') AND l.lost_at IS NOT NULL AND l.unhealable_at IS NOT NULL
      AND COALESCE(l.window_from, p_since) < p_until AND COALESCE(l.window_until, p_until) > p_since) THEN
    -- Nothing here the origin cannot compare: whatever was learned of the type is stale.
    DELETE FROM __SCHEMA__.wh_integrity_uncomparable_windows w
    WHERE w.origin_service_id = p_origin_service_id AND w.tenant_scope = v_tenant AND w.event_type = p_event_type;
    RETURN FALSE;
  END IF;

  SELECT * INTO v_learned FROM __SCHEMA__.wh_integrity_uncomparable_windows w
  WHERE w.origin_service_id = p_origin_service_id AND w.tenant_scope = v_tenant AND w.event_type = p_event_type
    AND w.window_from = p_since AND w.window_until = p_until;
  IF FOUND THEN
    IF v_learned.difference_lo = p_difference_lo AND v_learned.difference_hi = p_difference_hi
       AND v_learned.difference_count = p_difference_count THEN
      RETURN TRUE;
    END IF;
    -- The window moved: drill it again, and learn its difference afresh once that drill-down is done.
    DELETE FROM __SCHEMA__.wh_integrity_uncomparable_windows w
    WHERE w.origin_service_id = p_origin_service_id AND w.tenant_scope = v_tenant AND w.event_type = p_event_type
      AND w.window_from = p_since AND w.window_until = p_until;
    RETURN FALSE;
  END IF;

  -- Learned only once the window's drill-down is done: no stream row of the (tenant, type) in it still open, and no walk
  -- of it stopped part way.
  IF EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_integrity_ledger l
       WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = v_tenant AND l.event_type = p_event_type
         AND l.stream_id <> __EMPTY_UUID__::uuid AND l.unhealable_at IS NULL
         AND COALESCE(l.window_from, p_since) < p_until AND COALESCE(l.window_until, p_until) > p_since)
     OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_drill_cursors c
                WHERE c.origin_service_id = p_origin_service_id AND c.window_since = p_since)
     OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_drill_type_cursors c
                WHERE c.origin_service_id = p_origin_service_id AND c.window_since = p_since
                  AND c.event_type = p_event_type) THEN
    RETURN FALSE;
  END IF;

  INSERT INTO __SCHEMA__.wh_integrity_uncomparable_windows
    (origin_service_id, tenant_scope, event_type, window_from, window_until, difference_lo, difference_hi, difference_count)
  VALUES (p_origin_service_id, v_tenant, p_event_type, p_since, p_until, p_difference_lo, p_difference_hi, p_difference_count)
  ON CONFLICT (origin_service_id, tenant_scope, event_type, window_from, window_until) DO UPDATE SET
    difference_lo = EXCLUDED.difference_lo, difference_hi = EXCLUDED.difference_hi,
    difference_count = EXCLUDED.difference_count, recorded_at = NOW();
  RETURN TRUE;
END;
$$ LANGUAGE plpgsql;


-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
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

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_placed_child_held_set');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:HeldSet_IsWhatTheAskerHoldsUnderTheAskedIdsPrefixesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_placed_child_held_set(
  p_origin UUID,
  p_event_ids UUID[],
  p_max_per_prefix INTEGER
) RETURNS TABLE(prefix_of UUID, event_ids UUID[], event_types TEXT[], truncated BOOLEAN) AS $$
  WITH prefixes AS (
    -- 1305 (#3010): the prefixes of the asked ids themselves, which the asker holds already placed.
    SELECT DISTINCT ON (left(replace(u.id::text, '-', ''), 20)) left(replace(u.id::text, '-', ''), 20) AS p,
           u.id AS prefix_of
    FROM unnest(p_event_ids) AS u(id)
    ORDER BY left(replace(u.id::text, '-', ''), 20), u.id
  )
  SELECT x.prefix_of,
         COALESCE(array_agg(h.event_id ORDER BY h.event_id) FILTER (WHERE h.held), ARRAY[]::UUID[]),
         COALESCE(array_agg(h.event_type ORDER BY h.event_id) FILTER (WHERE h.held), ARRAY[]::TEXT[]),
         count(h.event_id) FILTER (WHERE h.archived IS FALSE) >= GREATEST(p_max_per_prefix, 1)
           OR count(h.event_id) FILTER (WHERE h.archived) >= GREATEST(p_max_per_prefix, 1)
  FROM prefixes x
  LEFT JOIN LATERAL (
    -- 1191 (#2991): an event excluded from integrity (EventFlags.IntegrityExcluded, 256) is not held for placement. It is left
    -- out of the set, not the read, so the bound counts it as the origin's read of its own copies counts every event.
    (SELECT s.event_id, s.event_type::text AS event_type,
            s.origin_service_id = p_origin AND COALESCE(s.flags, 0) & 256 = 0 AS held, false AS archived
     FROM __SCHEMA__.wh_event_store s
     WHERE s.event_id BETWEEN (x.p || '000000000000')::uuid AND (x.p || 'ffffffffffff')::uuid
     ORDER BY s.event_id
     LIMIT GREATEST(p_max_per_prefix, 1))
    UNION ALL
    (SELECT a.event_id, a.event_type::text, a.origin_service_id = p_origin AND COALESCE(a.flags, 0) & 256 = 0, true
     FROM __SCHEMA__.wh_event_archive a
     WHERE a.event_id BETWEEN (x.p || '000000000000')::uuid AND (x.p || 'ffffffffffff')::uuid
     ORDER BY a.event_id
     LIMIT GREATEST(p_max_per_prefix, 1))
  ) h ON true
  GROUP BY x.prefix_of;
$$ LANGUAGE sql STABLE
SET enable_seqscan = off
SET enable_bitmapscan = off;


COMMENT ON FUNCTION __SCHEMA__.wh_placed_child_held_set(UUID, UUID[], INTEGER) IS
'1305 (#3010): wh_legacy_held_children (1191) for the prefixes of the asked ids themselves: what the asker holds from the origin under each, for a re-ask of children it holds already placed.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_release_identity_rows');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Release_RemovesOnlyTheIdentityRowsOfTheGivenEventsStreamsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_release_identity_rows(p_origin UUID, p_event_ids UUID[])
RETURNS INTEGER AS $$
  WITH released AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING (SELECT DISTINCT es.stream_id FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ANY(p_event_ids)) s
    WHERE l.origin_service_id = p_origin AND l.stream_id = s.stream_id AND l.lost_reason = 'identity'
    RETURNING 1
  )
  SELECT count(*)::int FROM released;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_release_identity_rows(UUID, UUID[]) IS
'1305 (#3010): removes the settled identity rows (lost_reason identity) of the streams of the given events, once the fill recorded their origin ids: the audit compares those streams again.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_record_origin_answers_ids');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerAtTheLevelThatNamesIds_RecordsItsOriginOnce_AndOnlyThenAreItsChildrenAskedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_origin_answers_ids(p_origin UUID, p_now TIMESTAMPTZ, p_answered UUID[])
RETURNS VOID AS $$
  INSERT INTO __SCHEMA__.wh_origin_answers_ids (origin_service_id, recorded_at)
  VALUES (p_origin, p_now)
  ON CONFLICT (origin_service_id) DO NOTHING;
  -- A placed child such an origin answered is not asked again: it named the id when it could place the child, and a
  -- child it could not place is not placed by asking again. Only one whose answer was lost is asked again.
  UPDATE __SCHEMA__.wh_placed_child_reasks r
  SET next_ask_at = 'infinity'
  WHERE r.event_id = ANY(p_answered) AND r.origin_service_id = p_origin;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_origin_answers_ids(UUID, TIMESTAMPTZ, UUID[]) IS
'1305 (#3010): records, once, an origin that answered a positions ask as a release that names its ids does (with stream versions), and stops asking it again about the placed children it answered.';
