-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1662_ARemovedRowCheckReadsOnlyItsOwnStreams.sql (#3312): restores 1442's
-- wh_check_removed_row_group verbatim, which reads the event store to name a held-live group's candidate epochs. The index
-- idx_stream_digests_carried is the framework's and stays.
-- Objects: wh_check_removed_row_group

SELECT __SCHEMA__.drop_all_overloads('wh_check_removed_row_group');
-- ── wh_check_removed_row_group: last word 1319, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:ARemovedCountForEventsHeldLive_IsReported_WithItsCandidateEpochsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:ARemovedRowNoBucketCarried_IsReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:LegitimateRemovals_RaiseNoFindingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_check_removed_row_group(
  p_origin UUID, p_tenant TEXT, p_type TEXT, p_now TIMESTAMPTZ
) RETURNS TABLE(shape TEXT, events INTEGER, streams INTEGER, candidate_epochs BIGINT[], unrecorded INTEGER[]) AS $$
#variable_conflict use_column
DECLARE
  v_parts RECORD;
  v_shape TEXT := 'none';
  v_events INTEGER := 0;
  v_streams INTEGER := 0;
  v_epochs BIGINT[] := ARRAY[]::BIGINT[];
  v_unrecorded INTEGER[] := ARRAY[]::INTEGER[];
  v_width BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
BEGIN
  SELECT * INTO v_parts FROM __SCHEMA__._wh_removed_group_parts(p_origin, p_tenant, p_type);

  IF v_parts.live_streams > 0 THEN
    v_shape := 'held-live';
    v_events := v_parts.live_n::int;
    v_streams := v_parts.live_streams;
  ELSIF v_parts.removed_n <> v_parts.carried_n + v_parts.recorded_n
     OR v_parts.removed_lo <> v_parts.carried_lo # v_parts.recorded_lo
     OR v_parts.removed_hi <> v_parts.carried_hi # v_parts.recorded_hi THEN
    v_shape := 'unbalanced';
    v_events := (v_parts.removed_n - v_parts.carried_n - v_parts.recorded_n)::int;
  END IF;

  IF v_shape = 'none' THEN
    DELETE FROM __SCHEMA__.wh_removed_row_findings f
    WHERE f.origin_service_id = p_origin AND f.scope_tenant = p_tenant AND f.event_type = p_type;
    RETURN QUERY SELECT v_shape, 0, 0, ARRAY[]::BIGINT[], ARRAY[]::INTEGER[];
    RETURN;
  END IF;

  -- The candidate epochs: -1, and the epochs the held events' positions name (where a placement may have moved their
  -- part before the restore deleted its record); for an unbalanced group, every epoch holding a removed row. For each,
  -- the removed count no placement record explains.
  WITH held_epochs AS (
    SELECT DISTINCT __SCHEMA__.wh_epoch_of(COALESCE(es.supersede_slot_at,
                             CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END), v_width) AS epoch
    FROM __SCHEMA__.wh_stream_digests d
    JOIN __SCHEMA__.wh_event_store es ON es.stream_id = d.stream_id
    WHERE v_shape = 'held-live'
      AND d.origin_service_id = p_origin AND d.scope_tenant = p_tenant AND d.event_type = p_type AND d.carried_at IS NOT NULL
      AND COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) = p_origin
      AND COALESCE(es.scope ->> 't', '') = p_tenant
      AND __SCHEMA__._wh_stream_is_wholly_live(d.stream_id)
  ),
  epochs AS (
    SELECT -1::bigint AS epoch
    UNION
    SELECT h.epoch FROM held_epochs h WHERE h.epoch IS NOT NULL
    UNION
    SELECT r.epoch_id FROM __SCHEMA__.wh_digest_epoch_removed r
    WHERE v_shape = 'unbalanced' AND r.origin_service_id = p_origin AND r.scope_tenant = p_tenant AND r.event_type = p_type
  ),
  counted AS (
    SELECT e.epoch,
           COALESCE((SELECT r.removed_count FROM __SCHEMA__.wh_digest_epoch_removed r
                     WHERE r.origin_service_id = p_origin AND r.scope_tenant = p_tenant AND r.event_type = p_type
                       AND r.epoch_id = e.epoch), 0)
           - (SELECT COUNT(*) FROM __SCHEMA__.wh_unplaced_carried_events u
              WHERE u.origin_service_id = p_origin AND u.scope_tenant = p_tenant AND u.event_type = p_type
                AND CASE WHEN u.placed_position IS NULL THEN -1 ELSE __SCHEMA__.wh_epoch_of(u.placed_position, v_width) END = e.epoch) AS unrecorded
    FROM epochs e
  )
  SELECT array_agg(c.epoch ORDER BY c.epoch), array_agg(c.unrecorded::int ORDER BY c.epoch) INTO v_epochs, v_unrecorded
  FROM counted c;

  IF v_shape = 'unbalanced' THEN
    SELECT COUNT(DISTINCT d.stream_id)::int INTO v_streams
    FROM __SCHEMA__.wh_stream_digests d
    WHERE d.origin_service_id = p_origin AND d.scope_tenant = p_tenant AND d.event_type = p_type AND d.carried_at IS NOT NULL;
  END IF;

  INSERT INTO __SCHEMA__.wh_removed_row_findings AS f
    (origin_service_id, scope_tenant, event_type, shape, events, streams, candidate_epochs, unrecorded, found_at, updated_at)
  VALUES (p_origin, p_tenant, p_type, v_shape, v_events, v_streams, v_epochs, v_unrecorded, p_now, p_now)
  ON CONFLICT (origin_service_id, scope_tenant, event_type) DO UPDATE SET
    reported = f.reported AND f.shape = EXCLUDED.shape AND f.events = EXCLUDED.events,
    shape = EXCLUDED.shape, events = EXCLUDED.events, streams = EXCLUDED.streams,
    candidate_epochs = EXCLUDED.candidate_epochs, unrecorded = EXCLUDED.unrecorded, updated_at = EXCLUDED.updated_at;

  RETURN QUERY SELECT v_shape, v_events, v_streams, v_epochs, v_unrecorded;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_check_removed_row_group(UUID, TEXT, TEXT, TIMESTAMPTZ) IS
  '1319 (#3074): checks one group for a removed count with no event behind it: held-live (a carried part on a wholly live stream) or unbalanced (its removed rows do not sum to its carried parts and recorded events). Records or clears the finding; returns the shape (none when balanced), the count, the streams, the candidate epochs and each one''s removed count no placement record explains.';
