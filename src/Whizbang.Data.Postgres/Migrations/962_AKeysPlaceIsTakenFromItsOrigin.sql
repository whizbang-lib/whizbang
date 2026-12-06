-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 962_AKeysPlaceIsTakenFromItsOrigin.sql
-- Date: 2026-12-06
-- Description: A superseding key's place in a lane is checked against its origin, so a copy that sits at a place its
--              origin does not count the key at moves to the origin's place (#2865).
--
--              Before rule semantics 4 a reap could hand a key's place to a copy of another lane: that copy now counts in
--              its own lane at a position taken from another lane's numbering, which its origin never counts it at.
--              Nothing in this store tells such a place from one inherited within the lane (959, 960), so the audit
--              found the two windows differ and repair could not help: the origin redelivered a copy this service
--              already held. Only the origin knows where it counts the key.
--
--              The exchange the origin-position fill already uses (#2544) carries it. The origin answers, for a
--              superseding event it wrote and holds, the place it counts the event's key at in its own lane
--              (wh_origin_positions_of, slot_place: its anchor's inherited place or position, or the place a cut carried
--              it at). The asker asks, besides events it holds without a position, every copy it counts a key by that
--              sits at an inherited place (supersede_slot_at) not yet confirmed by its origin (wh_place_check_ask, once
--              per interval), and applies each answered place (wh_apply_origin_places): a copy at another place moves
--              to the origin's, the sealed epochs of both places are refolded, and the place is recorded confirmed. An
--              origin on an older release answers no place; nothing moves, and the copy is asked again after the
--              interval.
--
--              Cost: one probe of the key's copies per answered superseding event at the origin; at the asker, one read
--              of the inherited places (idx_event_store_slot_at holds only those rows) per maintenance cycle and one
--              update and refold per place that moves. One row per checked copy.
--
-- Reversal: reversible (the down file restores 800's wh_origin_positions_of and drops the rest)
-- Dependencies: 800 (wh_origin_positions_of), 959 and 961 (the per-lane anchor, wh_carried_slots), 592
--               (_wh_fold_digest_epoch)
-- Objects: wh_place_checks, _wh_lane_slot_place, wh_origin_positions_of, wh_place_check_ask, wh_apply_origin_places
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_place_checks (
  event_id        UUID        NOT NULL PRIMARY KEY,   -- a received copy that counts its key at an inherited place
  origin_service_id UUID      NOT NULL,
  asked_at        TIMESTAMPTZ,
  confirmed_place BIGINT                              -- the place its origin answered, once applied
);

COMMENT ON TABLE __SCHEMA__.wh_place_checks IS
  '962 (#2865): the received copies whose inherited place was asked of their origin, when, and the place it confirmed.';

SELECT __SCHEMA__.drop_all_overloads('_wh_lane_slot_place');
SELECT __SCHEMA__.drop_all_overloads('wh_origin_positions_of');
SELECT __SCHEMA__.drop_all_overloads('wh_place_check_ask');
SELECT __SCHEMA__.drop_all_overloads('wh_apply_origin_places');

-- The place a lane counts a superseding key at: the place a cut carried it at, or its anchor's inherited place or
-- position; null when the lane holds no copy and carried none.
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPlaceCheckSqlTests.cs:TheOrigin_AnswersTheKeysPlaceInItsOwnLane_ForEveryCopyItHoldsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lane_slot_place(p_lane UUID, p_stream_id UUID, p_group TEXT, p_key TEXT)
RETURNS BIGINT AS $$
  SELECT COALESCE(
    (SELECT cs.place FROM __SCHEMA__.wh_carried_slots cs
     WHERE cs.lane = COALESCE(p_lane, __EMPTY_UUID__::uuid) AND cs.stream_id = p_stream_id
       AND cs.slot_group = p_group AND cs.slot_key = p_key),
    (SELECT COALESCE(es.supersede_slot_at,
                     CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END)
     FROM __SCHEMA__.wh_event_store es
     WHERE es.stream_id = p_stream_id AND COALESCE(es.supersede_group, es.event_type) = p_group
       AND es.supersede_key = p_key AND es.origin_service_id IS NOT DISTINCT FROM p_lane
       AND __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, p_group, p_key, es.origin_service_id,
                                        es.origin_commit_sequence, es.version)
     LIMIT 1));
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_lane_slot_place(UUID, UUID, TEXT, TEXT) IS
  '962 (#2865): where a lane (NULL: this service''s own) counts a superseding key: a carried place, else its anchor''s inherited place or position.';

-- ── wh_origin_positions_of: last word 800, copied whole; 962 answers a superseding key's place ──
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPlaceCheckSqlTests.cs:TheOrigin_AnswersTheKeysPlaceInItsOwnLane_ForEveryCopyItHoldsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_positions_of(p_event_ids UUID[])
RETURNS TABLE(event_id UUID, state TEXT, commit_sequence BIGINT, tenant_scope TEXT, event_type TEXT, stream_id UUID,
              slot_place BIGINT) AS $$
  SELECT u.eid,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL AND es.commit_sequence IS NOT NULL THEN 'positioned'
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN 'unstamped'
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN 'archived'
           -- 800 (#2701): archived to an object store, its position kept by the archive.
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN 'archived'
           ELSE 'unknown'
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.commit_sequence
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.commit_sequence
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.commit_sequence
         END,
         -- 663 (#2588): the bucket the event is counted in here, for an asker that excluded it.
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.scope ->> 't'
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.scope ->> 't'
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.tenant_scope
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.event_type
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.event_type::text
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.event_type
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.stream_id
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.stream_id
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.stream_id
         END,
         -- 962 (#2865): for a superseding event this service wrote and holds, the place its key is counted at in this
         -- service's own lane, so an asker whose copy sits at another place takes this one.
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL AND es.supersede_key IS NOT NULL
             THEN __SCHEMA__._wh_lane_slot_place(NULL, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key)
         END
  FROM (SELECT DISTINCT x.eid FROM unnest(p_event_ids) AS x(eid)) u
  LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_event_archive a ON a.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_archived_event_positions p ON p.event_id = u.eid
  ORDER BY u.eid;
$$ LANGUAGE sql STABLE;

-- The asker's next batch of inherited places to check: the received copies, of one audited origin, that count a key at
-- an inherited place its origin has not confirmed, not asked within p_recheck. Marks them asked. Rows of copies no
-- longer stored are forgotten first.
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPlaceCheckSqlTests.cs:TheAsk_TakesUnconfirmedInheritedPlaces_OncePerInterval_OneOriginABatchAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_place_check_ask(p_batch INTEGER, p_recheck INTERVAL, p_now TIMESTAMPTZ)
RETURNS TABLE(origin_service_id UUID, event_ids UUID[]) AS $$
DECLARE
  v_origin UUID;
  v_ids UUID[];
BEGIN
  DELETE FROM __SCHEMA__.wh_place_checks pc
  WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = pc.event_id);

  SELECT c.origin_service_id INTO v_origin
  FROM __SCHEMA__.wh_event_store c
  JOIN __SCHEMA__.wh_integrity_known_origins k
    ON k.origin_service_id = c.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
  LEFT JOIN __SCHEMA__.wh_place_checks pc ON pc.event_id = c.event_id
  WHERE c.supersede_slot_at IS NOT NULL AND c.origin_service_id IS NOT NULL AND c.supersede_key IS NOT NULL
    AND (pc.event_id IS NULL OR (pc.confirmed_place IS DISTINCT FROM c.supersede_slot_at
                                 AND (pc.asked_at IS NULL OR pc.asked_at <= p_now - p_recheck)))
  ORDER BY c.origin_service_id
  LIMIT 1;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  SELECT array_agg(x.event_id ORDER BY x.event_id) INTO v_ids
  FROM (
    SELECT c.event_id
    FROM __SCHEMA__.wh_event_store c
    LEFT JOIN __SCHEMA__.wh_place_checks pc ON pc.event_id = c.event_id
    WHERE c.origin_service_id = v_origin AND c.supersede_slot_at IS NOT NULL AND c.supersede_key IS NOT NULL
      AND (pc.event_id IS NULL OR (pc.confirmed_place IS DISTINCT FROM c.supersede_slot_at
                                   AND (pc.asked_at IS NULL OR pc.asked_at <= p_now - p_recheck)))
    ORDER BY c.event_id
    LIMIT p_batch
  ) x;

  INSERT INTO __SCHEMA__.wh_place_checks AS pc (event_id, origin_service_id, asked_at)
  SELECT u.id, v_origin, p_now FROM unnest(v_ids) AS u(id)
  ON CONFLICT (event_id) DO UPDATE SET asked_at = EXCLUDED.asked_at;

  RETURN QUERY SELECT v_origin, v_ids;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_place_check_ask(INTEGER, INTERVAL, TIMESTAMPTZ) IS
  '962 (#2865): one audited origin''s next batch of received copies at an inherited place it has not confirmed, not asked within the interval; marks them asked.';

-- Applies an origin's answered places: each answered copy of p_origin's lane that this service counts its key by is
-- moved to the answered place when it sits elsewhere (supersede_slot_at, null when the place is its own position), the
-- sealed epochs of both places are refolded, and the place is recorded confirmed. Returns the copies moved.
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPlaceCheckSqlTests.cs:AnAnsweredPlace_MovesTheCopyThere_RefoldsBothEpochs_AndIsConfirmedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_apply_origin_places(
  p_origin UUID, p_event_ids UUID[], p_places BIGINT[], p_now TIMESTAMPTZ) RETURNS INTEGER AS $$
DECLARE
  v_row RECORD;
  v_width BIGINT;
  v_closed BIGINT;
  v_moved INTEGER := 0;
BEGIN
  SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_closed
  FROM __SCHEMA__.wh_digest_epoch_frontiers f WHERE f.origin_service_id = p_origin;

  FOR v_row IN
    SELECT es.event_id, a.place AS answered,
           COALESCE(es.supersede_slot_at, es.origin_commit_sequence) AS current_place, es.origin_commit_sequence AS own
    FROM unnest(p_event_ids, p_places) AS a(event_id, place)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = a.event_id
    WHERE a.place IS NOT NULL
      AND es.origin_service_id = p_origin AND es.supersede_key IS NOT NULL
      AND __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type),
                                       es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version)
    ORDER BY es.event_id
  LOOP
    IF v_row.current_place IS DISTINCT FROM v_row.answered THEN
      UPDATE __SCHEMA__.wh_event_store
      SET supersede_slot_at = NULLIF(v_row.answered, v_row.own)
      WHERE event_id = v_row.event_id;
      v_moved := v_moved + 1;
      IF v_width IS NOT NULL THEN
        IF v_row.current_place / v_width <= v_closed THEN
          PERFORM __SCHEMA__._wh_fold_digest_epoch(p_origin, v_row.current_place / v_width, v_width, p_now);
        END IF;
        IF v_row.answered / v_width <= v_closed AND v_row.answered / v_width <> v_row.current_place / v_width THEN
          PERFORM __SCHEMA__._wh_fold_digest_epoch(p_origin, v_row.answered / v_width, v_width, p_now);
        END IF;
      END IF;
    END IF;
    INSERT INTO __SCHEMA__.wh_place_checks AS pc (event_id, origin_service_id, asked_at, confirmed_place)
    VALUES (v_row.event_id, p_origin, p_now, NULLIF(v_row.answered, v_row.own))
    ON CONFLICT (event_id) DO UPDATE SET confirmed_place = EXCLUDED.confirmed_place;
  END LOOP;
  RETURN v_moved;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_apply_origin_places(UUID, UUID[], BIGINT[], TIMESTAMPTZ) IS
  '962 (#2865): moves each answered copy of the origin''s lane that counts its key to the place the origin answered, refolds the sealed epochs of both places, and records the place confirmed. Returns the copies moved.';
