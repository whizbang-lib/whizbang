-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 920_RefiledEventsKeepTheirPositionsOrder.sql
-- Date: 2026-12-04
-- Description: Events refiled onto one stream are versioned by their positions, never by their ids (#2801).
--
--              wh_refile_events (662) numbered the events it moves onto a stream by origin commit sequence, then commit
--              sequence, then event id. An event with neither (an unstamped local event, or a received one published
--              before its stamp) was placed by its id, and ids derived inside one cascade sort by a hash.
--
--                wh_refile_events  662's definition copied: the origin stream version (912) after the origin sequence,
--                                  and the place the event held in the stream it came from before the id.
--
--              Cost: the same rows are read; the sort that numbers them gains three keys. Not on the receive, claim or
--              drain path: the refile is an operator repair.
--
--              Number 920: the range continues at 920 (916 to 919 belong to another change).
--
-- Reversal: reversible (the down file restores 662's definition)
-- Dependencies: 912 (wh_event_store.origin_stream_version), 662 (wh_refile_events)
-- Objects: wh_refile_events
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>operations/infrastructure/purging-streams#refiling-composite-children</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanoutChildRefileSqlTests.cs</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_refile_events(
  p_event_ids UUID[],
  p_target_streams UUID[]
) RETURNS TABLE(event_id UUID, from_stream UUID, to_stream UUID, to_version BIGINT) AS $$
#variable_conflict use_column
DECLARE
  c_flag_ephemeral CONSTANT INTEGER := 8;      -- EventFlags.Ephemeral (1 << 3)
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
BEGIN
  IF cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_target_streams) THEN
    RAISE EXCEPTION 'wh_refile_events: % event ids but % target streams', cardinality(p_event_ids), cardinality(p_target_streams);
  END IF;
  IF __EMPTY_UUID__::uuid = ANY(p_target_streams) THEN
    RAISE EXCEPTION 'wh_refile_events: the empty stream id names no stream';
  END IF;

  -- The streams an append to either side would lock, in the emit chain's order, before anything is read.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
  FROM (
    SELECT DISTINCT x.sid
    FROM (
      SELECT es.stream_id AS sid
      FROM unnest(p_event_ids, p_target_streams) AS m(eid, target)
      JOIN __SCHEMA__.wh_event_store es ON es.event_id = m.eid
      WHERE es.stream_id <> m.target
      UNION
      SELECT m.target
      FROM unnest(p_event_ids, p_target_streams) AS m(eid, target)
      JOIN __SCHEMA__.wh_event_store es ON es.event_id = m.eid
      WHERE es.stream_id <> m.target
    ) x
    ORDER BY x.sid
  ) s;

  CREATE TEMP TABLE IF NOT EXISTS _wh_refile_moves (
    event_id UUID PRIMARY KEY,
    from_stream UUID NOT NULL,
    to_stream UUID NOT NULL,
    to_version BIGINT NOT NULL,
    origin_service_id UUID,
    scope_tenant TEXT NOT NULL,
    event_type TEXT NOT NULL,
    digested BOOLEAN NOT NULL
  ) ON COMMIT DROP;
  TRUNCATE _wh_refile_moves;

  INSERT INTO _wh_refile_moves
  SELECT
    es.event_id,
    es.stream_id,
    m.target,
    COALESCE((SELECT MAX(t.version) FROM __SCHEMA__.wh_event_store t WHERE t.stream_id = m.target), 0)
      + ROW_NUMBER() OVER (
          PARTITION BY m.target
          -- 920 (#2801): positions first, the id only as the last tie-break: the origin's commit sequence, then its
          -- stream version (a received event published before its stamp), then this store's commit sequence, then the
          -- place the event held in its stream (an unstamped local event), then the id.
          ORDER BY es.origin_commit_sequence NULLS LAST, es.origin_stream_version NULLS LAST, es.commit_sequence NULLS LAST,
                   es.stream_id, es.version, es.event_id),
    es.origin_service_id,
    COALESCE(es.scope ->> 't', ''),
    es.event_type,
    __DIGEST_ELIGIBLE_V2__(es)
  FROM (SELECT DISTINCT ON (u.eid) u.eid, u.target FROM unnest(p_event_ids, p_target_streams) AS u(eid, target) ORDER BY u.eid) m
  JOIN __SCHEMA__.wh_event_store es ON es.event_id = m.eid
  WHERE es.stream_id <> m.target;

  -- The move itself. New versions sit past the target's tail, so no (stream_id, version) pair collides.
  UPDATE __SCHEMA__.wh_event_store es
  SET stream_id = r.to_stream, aggregate_id = r.to_stream, version = r.to_version
  FROM _wh_refile_moves r
  WHERE es.event_id = r.event_id;

  -- The streams left behind keep contiguous versions, in their old order, from the version they started at (a stream
  -- written by a direct append starts at 0, one stored from the inbox at 1). The new numbers are worked out first; the
  -- stream is then negated, so the renumbering never meets a version another row of the stream still holds.
  CREATE TEMP TABLE IF NOT EXISTS _wh_refile_renumber (event_id UUID PRIMARY KEY, new_version BIGINT NOT NULL) ON COMMIT DROP;
  TRUNCATE _wh_refile_renumber;
  INSERT INTO _wh_refile_renumber
  SELECT t.event_id,
         MIN(t.version) OVER (PARTITION BY t.stream_id) + ROW_NUMBER() OVER (PARTITION BY t.stream_id ORDER BY t.version) - 1
  FROM __SCHEMA__.wh_event_store t
  WHERE t.stream_id IN (SELECT DISTINCT r.from_stream FROM _wh_refile_moves r);
  UPDATE __SCHEMA__.wh_event_store es SET version = -es.version - 1
  FROM _wh_refile_renumber n WHERE es.event_id = n.event_id;
  UPDATE __SCHEMA__.wh_event_store es SET version = n.new_version
  FROM _wh_refile_renumber n WHERE es.event_id = n.event_id;

  -- Integrity digests: XOR is self-inverse, so the event's hash leaves one bucket and joins the other.
  -- 336 (#2106): every lane leaves through the one fold helper.
  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(COALESCE(r.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(r.scope_tenant), array_agg(r.event_type), array_agg(r.from_stream),
    array_agg(r.event_id), 'unfold', now())
  FROM _wh_refile_moves r
  WHERE r.digested;
  DELETE FROM __SCHEMA__.wh_stream_digests d
  WHERE d.event_count <= 0
    AND d.stream_id IN (SELECT DISTINCT r.from_stream FROM _wh_refile_moves r);

  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(COALESCE(r.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(r.scope_tenant), array_agg(r.event_type), array_agg(r.to_stream),
    array_agg(r.event_id), 'fold', now())
  FROM _wh_refile_moves r
  WHERE r.digested;

  -- Rows keyed by the event that also name its stream follow it.
  UPDATE __SCHEMA__.wh_inbox i SET stream_id = r.to_stream FROM _wh_refile_moves r WHERE i.message_id = r.event_id;
  UPDATE __SCHEMA__.wh_inbox_state st SET stream_id = r.to_stream FROM _wh_refile_moves r WHERE st.message_id = r.event_id;
  UPDATE __SCHEMA__.wh_perspective_applied pa SET stream_id = r.to_stream FROM _wh_refile_moves r WHERE pa.event_id = r.event_id;

  -- Work that would apply the event to the old row, and folds and positions that no longer describe either stream.
  DELETE FROM __SCHEMA__.wh_perspective_events pe USING _wh_refile_moves r WHERE pe.event_id = r.event_id;
  DELETE FROM __SCHEMA__.wh_perspective_snapshots sn
  WHERE sn.stream_id IN (SELECT r.from_stream FROM _wh_refile_moves r UNION SELECT r.to_stream FROM _wh_refile_moves r);
  DELETE FROM __SCHEMA__.wh_perspective_cursors c USING _wh_refile_moves r
  WHERE c.stream_id = r.from_stream AND c.last_event_id = r.event_id;

  RETURN QUERY SELECT r.event_id, r.from_stream, r.to_stream, r.to_version FROM _wh_refile_moves r ORDER BY r.to_stream, r.to_version;
END;
$$ LANGUAGE plpgsql;
