-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 2020_ASupersededEventKeepsItsEnvelope.sql (#2435): restores 987's _wh_queue_superseded_events and
-- wh_reap_superseded_events, so a superseded copy is removed again, row and body; drops wh_set_supersede_layouts and the
-- layouts table; and drops the locator columns and their constraint. A copy already converted keeps its envelope row and
-- its metadata but loses its locator: the earlier release reads it as an event with no body, and removes it when a newer
-- copy of its key queues it again. event_data is NOT NULL again only when no row is without content.
-- Objects: locator_kind, locator_target, ck_event_body_inline_or_located, wh_supersede_layouts, wh_set_supersede_layouts,
--          _wh_queue_superseded_events, wh_reap_superseded_events
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ── _wh_queue_superseded_events: 987's definition ──
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:TheReaper_RemovesACopyOnlyForANewerOneOfItsOwnLane_AndNeitherLanesCountMovesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_queue_superseded_events(p_event_ids UUID[], p_now TIMESTAMPTZ)
RETURNS VOID AS $$
BEGIN
  -- 454 (#2350): in both directions, as the history walk queues: the older copies of each stored event's key, and each
  -- stored event an already-stored copy supersedes. The second is a restored older copy: stored above the newest by
  -- version, it is older in its origin's order (_wh_supersedes), so it is queued itself and the newest is not.
  INSERT INTO __SCHEMA__.wh_superseded_events (event_id, stream_id, queued_at)
  SELECT DISTINCT q.event_id, q.stream_id, p_now
  FROM (
    SELECT older.event_id, older.stream_id
    FROM __SCHEMA__.wh_event_store newer
    JOIN __SCHEMA__.wh_event_store older
      ON older.stream_id = newer.stream_id
     AND COALESCE(older.supersede_group, older.event_type) = COALESCE(newer.supersede_group, newer.event_type)
     AND older.supersede_key = newer.supersede_key
     -- 987: within a lane only; each lane keeps its own copy of a key.
     AND older.origin_service_id IS NOT DISTINCT FROM newer.origin_service_id
     AND __SCHEMA__._wh_supersedes(newer.origin_service_id, newer.origin_commit_sequence, newer.version,
                               older.origin_service_id, older.origin_commit_sequence, older.version)
    WHERE newer.event_id = ANY(p_event_ids)
      AND newer.supersede_key IS NOT NULL
    UNION ALL
    SELECT stored.event_id, stored.stream_id
    FROM __SCHEMA__.wh_event_store stored
    WHERE stored.event_id = ANY(p_event_ids)
      AND stored.supersede_key IS NOT NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store n
        WHERE n.stream_id = stored.stream_id
          AND COALESCE(n.supersede_group, n.event_type) = COALESCE(stored.supersede_group, stored.event_type)
          AND n.supersede_key = stored.supersede_key
          AND n.origin_service_id IS NOT DISTINCT FROM stored.origin_service_id
          AND __SCHEMA__._wh_supersedes(n.origin_service_id, n.origin_commit_sequence, n.version,
                                 stored.origin_service_id, stored.origin_commit_sequence, stored.version))
  ) q
  ON CONFLICT DO NOTHING;
END;
$$ LANGUAGE plpgsql;

-- ── wh_reap_superseded_events: 987's definition ──
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:TheReaper_RemovesACopyOnlyForANewerOneOfItsOwnLane_AndNeitherLanesCountMovesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reap_superseded_events(p_batch_size INTEGER DEFAULT 5000)
RETURNS TABLE(task_name TEXT, rows_affected BIGINT, duration_ms DOUBLE PRECISION, status TEXT) AS $$
DECLARE
  v_start TIMESTAMPTZ := clock_timestamp();
  v_debug BOOLEAN;
  v_candidates UUID[];
  v_streams UUID[];
  v_victims UUID[];
  v_deleted BIGINT := 0;
  c_task CONSTANT TEXT := 'reap_superseded_events';
  c_flag_superseding CONSTANT INTEGER := 128;  -- EventFlags.Superseding (1 << 7)
  c_flags_state_based CONSTANT INTEGER := 24;  -- EventFlags.Ephemeral (1 << 3) | EventFlags.Compacted (1 << 4)
BEGIN
  -- debug_mode keeps every event for forensics, as every other reaper does.
  SELECT COALESCE(
    (SELECT s.setting_value::BOOLEAN FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'debug_mode'),
    FALSE
  ) INTO v_debug;
  IF v_debug THEN
    RETURN QUERY SELECT c_task, 0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION, 'skipped (debug_mode=true)'::TEXT;
    RETURN;
  END IF;

  -- A queued event something else already removed (a prefix truncate, an archive, a purge) is forgotten.
  DELETE FROM __SCHEMA__.wh_superseded_events q
  WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = q.event_id);

  -- The batch, oldest queued first, and its streams in lock order.
  SELECT array_agg(b.event_id), array_agg(DISTINCT b.stream_id)
  INTO v_candidates, v_streams
  FROM (
    SELECT q.event_id, q.stream_id
    FROM __SCHEMA__.wh_superseded_events q
    ORDER BY q.queued_at, q.event_id
    LIMIT p_batch_size
  ) b;
  IF v_candidates IS NULL THEN
    RETURN QUERY SELECT c_task, 0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION, 'ok'::TEXT;
    RETURN;
  END IF;

  -- The emit chains' per-stream locks, in stream id order (array_agg DISTINCT sorts), so nothing is appended to,
  -- truncated from or archived out of these streams while their events are judged and removed.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || u.sid::text))
  FROM unnest(v_streams) AS u(sid)
  ORDER BY u.sid;

  -- 532 (#2433): a cursor resting on a queued copy whose key's newest copy its perspective has applied moves on, as the
  -- key's slot is handed on, so a lagging pointer no longer holds the copy forever. 538 (#2329): through the one hand-on
  -- every removal of a perspective's applied events shares.
  PERFORM __SCHEMA__._wh_hand_on_cursors(v_candidates, v_streams, TRUE);

  -- The gates, read under the locks.
  SELECT array_agg(es.event_id) INTO v_victims
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(v_candidates)
    AND es.supersede_key IS NOT NULL
    AND COALESCE(es.flags, 0) & c_flag_superseding <> 0
    AND COALESCE(es.flags, 0) & c_flags_state_based = 0
    -- Never the newest of its key: a newer event of the same stream, group and key is stored. 352 (#2124): the group is
    -- the stored supersede_group, or the event type for an ungrouped row, so an ungrouped type is its own group.
    AND EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store n
      WHERE n.stream_id = es.stream_id
        AND COALESCE(n.supersede_group, n.event_type) = COALESCE(es.supersede_group, es.event_type)
        AND n.supersede_key = es.supersede_key
        -- 987: of its own lane. A copy whose newer copies are all of other lanes is its lane's last: each lane counts its
        -- own copy of a key (rule semantics 4), so removing it would take the key out of its lane's digest.
        AND n.origin_service_id IS NOT DISTINCT FROM es.origin_service_id
        -- 454 (#2350): newer in the origin's order where both copies carry it, so a restored older copy stored above
        -- the newest is the one reaped, and the newest never is
        AND __SCHEMA__._wh_supersedes(n.origin_service_id, n.origin_commit_sequence, n.version,
                                  es.origin_service_id, es.origin_commit_sequence, es.version))
    -- The commit-sequence stamper has reached it, so nothing that walks the stamped order still owes it a place.
    AND es.commit_sequence IS NOT NULL
    -- Every perspective that consumes it has processed it.
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
      WHERE pe.event_id = es.event_id AND pe.processed_at IS NULL)
    -- No cursor rests on it (fk_perspective_cursors_event is RESTRICT on the EF Core schema).
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_cursors c
      WHERE c.stream_id = es.stream_id AND c.last_event_id = es.event_id)
    -- No snapshot rests on it: a rewind restores a snapshot and moves the cursor onto its event.
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_snapshots s
      WHERE s.stream_id = es.stream_id AND s.snapshot_event_id = es.event_id)
    -- A PreDestruction hook's Cancel or Defer is honored, as by every other path that removes an event.
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h
      WHERE h.event_id = es.event_id AND h.hold_until > NOW());

  -- 987: a copy queued before rule semantics 4 that no newer copy of its own lane supersedes is never reaped now, so it
  -- leaves the queue instead of holding its head.
  DELETE FROM __SCHEMA__.wh_superseded_events q
  USING __SCHEMA__.wh_event_store es
  WHERE q.event_id = ANY(v_candidates) AND es.event_id = q.event_id
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store n
      WHERE n.stream_id = es.stream_id
        AND COALESCE(n.supersede_group, n.event_type) = COALESCE(es.supersede_group, es.event_type)
        AND n.supersede_key = es.supersede_key
        AND n.origin_service_id IS NOT DISTINCT FROM es.origin_service_id
        AND __SCHEMA__._wh_supersedes(n.origin_service_id, n.origin_commit_sequence, n.version,
                                  es.origin_service_id, es.origin_commit_sequence, es.version));

  IF v_victims IS NOT NULL THEN
    -- 461 (#2364): the digest counts a key's slot, not its copies, and a newer copy of every victim's key stays, so
    -- nothing is subtracted, refolded or bumped: physical deletion is timing, and the digest does not follow it. The
    -- copies left behind inherit a victim anchor's place first, so the slot is still counted where its first copy sat.
    PERFORM __SCHEMA__._wh_hand_on_slots(v_victims);

    -- 358 (#2152): a victim that is its stream's first event leaves its business time on the stream's ledger row. 538
    -- (#2329): through the helper every removal of a stream's first event shares.
    PERFORM __SCHEMA__._wh_keep_stream_start(v_victims);

    -- Lapsed holds of the victims go with them; the gates proved no active one remains. Their processed perspective
    -- work rows are left to Task 3's purge: this task runs after the work tables were visited in their canonical order,
    -- and touching one again here would break that order.
    DELETE FROM __SCHEMA__.wh_event_destruction_hold h WHERE h.event_id = ANY(v_victims);

    -- Bodies first, then pointers (rows that reference an event cascade from it on the EF Core schema).
    DELETE FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = ANY(v_victims);
    DELETE FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ANY(v_victims);
    GET DIAGNOSTICS v_deleted = ROW_COUNT;

    DELETE FROM __SCHEMA__.wh_superseded_events q WHERE q.event_id = ANY(v_victims);
  END IF;

  RETURN QUERY SELECT c_task, v_deleted,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION, 'ok'::TEXT;
END;
$$ LANGUAGE plpgsql;

SELECT __SCHEMA__.drop_all_overloads('wh_set_supersede_layouts');
DROP TABLE IF EXISTS __SCHEMA__.wh_supersede_layouts;

ALTER TABLE __SCHEMA__.wh_event_body DROP CONSTRAINT IF EXISTS ck_event_body_inline_or_located;
-- RECLAIM: not required. Only the rows of converted copies hold a value, and they are few beside the bodies stored whole.
ALTER TABLE __SCHEMA__.wh_event_body DROP COLUMN IF EXISTS locator_target;
-- RECLAIM: not required, as above.
ALTER TABLE __SCHEMA__.wh_event_body DROP COLUMN IF EXISTS locator_kind;

-- The column constraint returns only when every row has content: a converted copy has none to put back.
DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_body eb WHERE eb.event_data IS NULL) THEN
    ALTER TABLE __SCHEMA__.wh_event_body ALTER COLUMN event_data SET NOT NULL;
  END IF;
END $$;
