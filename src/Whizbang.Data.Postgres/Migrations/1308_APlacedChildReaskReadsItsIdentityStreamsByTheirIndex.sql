-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1308_APlacedChildReaskReadsItsIdentityStreamsByTheirIndex.sql
-- Date: 2026-12-12
-- Description: The placed-child re-ask (1305, #3067) finds its candidates by the composite-child flag, reads at most a bounded
--              number of held events per call, and reads them through the stream index only.
--
--              1305 found a candidate by probing the store for another event held from the origin under the same 80-bit
--              composite prefix. The prefix bounds were computed per row, so the planner could not estimate them, and on a
--              consumer whose store was far larger than the origin's lane it probed the origin's lane by origin alone, once per
--              held event of every identity stream: the call ran past the command timeout every cycle, and the failure ended
--              the whole origin-position fill before the position walk and the stream-version asks ran. The same probe also
--              selected nothing on a consumer that consumes one child type of a composite: it holds one child per prefix, so
--              no sibling shares it. And the call read every identity stream on every call, found new or not.
--
--                wh_placed_child_reask_ask   a candidate is a held event of the stream from its origin, positioned, with
--                                 EventFlags.NoRebroadcast (4) set and IntegrityExcluded (256) clear, and no origin id
--                                 recorded. Composite fan-out stamps NoRebroadcast on every child it expands, and has since
--                                 composites were introduced (the stamp and the fan-out shipped together), so every child a
--                                 receiver ever derived carries it; an event that is no child never does. Asking one whose
--                                 origin id equals its own would be harmless: the origin answers it by id. Each call reads
--                                 the identity streams in order through idx_event_store_stream, at most p_max_read held
--                                 events in all, and remembers per stream where it stopped and for which identity row
--                                 (wh_placed_child_reask_streams), so the next call goes on there and a stream read to its
--                                 end is not read again until its identity is recorded again. The ask that follows is 1305's,
--                                 except that it reads the store only by the primary key of the batch's ids: 1305 forgot a
--                                 child gone from the store with an anti-join the planner could run as a scan of the store.
--                wh_placed_child_reask_streams   (new) how far each identity stream has been read, for the identity row's
--                                 lost_at it was read for.
--                idx_integrity_ledger_identity   (new) the identity rows, by origin and stream, so the call finds its streams
--                                 without reading the ledger.
--
--              Cost: per call, the identity rows through their partial index, then at most p_max_read rows of the stream
--              index, one marker upsert per stream read, and 1305's ask over wh_placed_child_reasks. Nothing on the emit,
--              claim, inbox or apply path.
--
--              Rolling deploys: the function keeps 1305's first four arguments; an earlier release calls it with them and
--              reads p_max_read's default.
--
--              Number 1308: 1306 and 1307 are taken by work in flight.
--
-- Reversal: reversible (the down file restores 1305's function and drops the table and the index)
-- Dependencies: 1305 (wh_placed_child_reask_ask, wh_placed_child_reasks, wh_origin_answers_ids), 1304 (identity rows),
--               1192 (wh_placed_child_origin_ids)
-- Objects: wh_placed_child_reask_streams, idx_integrity_ledger_identity, wh_placed_child_reask_ask
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_placed_child_reask_streams (
  origin_service_id UUID NOT NULL,
  stream_id UUID NOT NULL,
  lost_at TIMESTAMPTZ NOT NULL,
  read_through INTEGER NULL,
  done BOOLEAN NOT NULL DEFAULT false,
  PRIMARY KEY (origin_service_id, stream_id)
);
COMMENT ON TABLE __SCHEMA__.wh_placed_child_reask_streams IS
'1308 (#3067): how far the placed-child re-ask has read each stream recorded as a settled identity difference, for the identity row''s lost_at it read it for: the last stream version read, and whether it reached the end. A stream recorded again is read again.';

CREATE INDEX IF NOT EXISTS idx_integrity_ledger_identity
  ON __SCHEMA__.wh_integrity_ledger (origin_service_id, stream_id)
  WHERE lost_reason = 'identity';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_placed_child_reask_ask');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_TakesThePlacedChildrenOfAnIdentityStream_AtMostThreeTimes_WithADoublingWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AChildHeldAloneUnderItsCompositePrefix_IsAskedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_ReadsAtMostItsBoundOfHeldEventsPerCall_AndGoesOnWhereItStoppedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AStreamReadToItsEnd_IsReadAgainOnlyOnceItsIdentityIsRecordedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_OnALargeOriginLane_ReadsTheIdentityStreamsByTheStreamIndex_NeverTheOriginLaneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_placed_child_reask_ask(
  p_batch INTEGER,
  p_recheck INTERVAL,
  p_now TIMESTAMPTZ,
  p_max_asks INTEGER DEFAULT 3,
  p_max_read INTEGER DEFAULT 2000
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[]) AS $$
#variable_conflict use_column
DECLARE
  v_left INTEGER := GREATEST(p_max_read, 1);
  v_stream RECORD;
  v_read INTEGER;
  v_last INTEGER;
  v_more BOOLEAN;
  v_origin UUID;
  v_ids UUID[];
  v_present UUID[];
BEGIN
  -- 1308: the identity streams of origins that answer ids, in order, from where each was last read for the identity row
  -- it holds now; a stream read to its end for that row is passed.
  FOR v_stream IN
    SELECT d.origin_service_id AS origin, d.stream_id AS stream, d.lost_at AS lost_at,
           CASE WHEN m.lost_at = d.lost_at THEN m.read_through END AS after_version
    FROM (SELECT l.origin_service_id, l.stream_id, max(l.lost_at) AS lost_at
          FROM __SCHEMA__.wh_integrity_ledger l
          WHERE l.lost_reason = 'identity' AND l.lost_at IS NOT NULL AND l.stream_id <> __EMPTY_UUID__::uuid
          GROUP BY l.origin_service_id, l.stream_id) d
    LEFT JOIN __SCHEMA__.wh_placed_child_reask_streams m
      ON m.origin_service_id = d.origin_service_id AND m.stream_id = d.stream_id
    WHERE EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_answers_ids a WHERE a.origin_service_id = d.origin_service_id)
      AND (m.stream_id IS NULL OR m.lost_at <> d.lost_at OR NOT m.done)
    ORDER BY d.origin_service_id, d.stream_id
  LOOP
    EXIT WHEN v_left <= 0;
    -- One more row than the budget, through the stream index, says whether the stream goes on past it.
    WITH page AS MATERIALIZED (
      SELECT s.event_id, s.version, s.origin_service_id AS origin, s.origin_commit_sequence AS position,
             COALESCE(s.flags, 0) AS flags, row_number() OVER (ORDER BY s.version) AS rn
      FROM (SELECT es.event_id, es.version, es.origin_service_id, es.origin_commit_sequence, es.flags
            FROM __SCHEMA__.wh_event_store es
            WHERE es.stream_id = v_stream.stream
              AND es.version > COALESCE(v_stream.after_version, -2147483648)
            ORDER BY es.version
            LIMIT v_left + 1) s
    ), taken AS (
      INSERT INTO __SCHEMA__.wh_placed_child_reasks (event_id, origin_service_id)
      SELECT p.event_id, p.origin FROM page p
      WHERE p.rn <= v_left AND p.origin = v_stream.origin AND p.position IS NOT NULL
        AND p.flags & 4 <> 0 AND p.flags & 256 = 0
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_placed_child_origin_ids o WHERE o.event_id = p.event_id)
      ON CONFLICT (event_id) DO NOTHING
      RETURNING 1
    )
    SELECT count(*) FILTER (WHERE p.rn <= v_left), max(p.version) FILTER (WHERE p.rn <= v_left),
           COALESCE(bool_or(p.rn > v_left), false)
    INTO v_read, v_last, v_more
    FROM page p;

    INSERT INTO __SCHEMA__.wh_placed_child_reask_streams (origin_service_id, stream_id, lost_at, read_through, done)
    VALUES (v_stream.origin, v_stream.stream, v_stream.lost_at, COALESCE(v_last, v_stream.after_version), NOT v_more)
    ON CONFLICT (origin_service_id, stream_id) DO UPDATE SET
      lost_at = EXCLUDED.lost_at, read_through = EXCLUDED.read_through, done = EXCLUDED.done;
    -- A stream with nothing left still costs one, so the loop always ends.
    v_left := v_left - GREATEST(v_read, 1);
  END LOOP;

  -- 1308: a child whose origin id is recorded is forgotten (a join of two tables bounded by the legacy children). A due
  -- child gone from the store since (archived or purged) is forgotten when its batch is read, by the store's primary key:
  -- nothing here reads the store but the asked ids.
  DELETE FROM __SCHEMA__.wh_placed_child_reasks r
  USING __SCHEMA__.wh_placed_child_origin_ids p
  WHERE p.event_id = r.event_id;

  LOOP
    v_origin := NULL;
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

    SELECT COALESCE(array_agg(es.event_id ORDER BY es.event_id), ARRAY[]::UUID[]) INTO v_present
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_ids);
    IF cardinality(v_present) < cardinality(v_ids) THEN
      DELETE FROM __SCHEMA__.wh_placed_child_reasks r
      WHERE r.event_id = ANY(v_ids) AND NOT (r.event_id = ANY(v_present));
    END IF;

    IF cardinality(v_present) > 0 THEN
      UPDATE __SCHEMA__.wh_placed_child_reasks r
      SET asks = r.asks + 1, next_ask_at = p_now + p_recheck * power(2, r.asks)
      WHERE r.event_id = ANY(v_present);
      RETURN QUERY SELECT v_origin, v_present;
      RETURN;
    END IF;
    -- Every child of the batch was gone and is forgotten now: the next batch is read.
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_placed_child_reask_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTEGER, INTEGER) IS
'1308 (#3067): the next batch of one origin''s composite children (EventFlags.NoRebroadcast) held placed without an origin id, in streams recorded as a settled identity difference, of an origin that answered as a release naming ids does; each asked at most p_max_asks times, waiting p_recheck * 2^asks between asks. Each call reads at most p_max_read held events of the identity streams, through the stream index, going on where the last call stopped.';
