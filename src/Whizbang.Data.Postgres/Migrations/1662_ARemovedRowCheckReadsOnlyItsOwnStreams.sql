-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1662_ARemovedRowCheckReadsOnlyItsOwnStreams.sql
-- Date: 2026-12-25
-- Description: The check of one group for a removed count with no event behind it reads the group's carried buckets and the
--              events of their streams, never the whole event store (#3312).
--
--              A group whose removed events the store still holds (held-live) is reported with its candidate epochs, the
--              epochs its held events' positions name. 1319 found them by joining the group's buckets to the event store
--              and filtering the events by origin and tenant, both through COALESCE. PostgreSQL has no statistics for those
--              expressions and guessed that a few dozen events pass, so it read the whole event store first and probed the
--              digest table once per event, on every such group.
--
--                wh_check_removed_row_group   1442's definition copied whole, with the delta: the held streams are listed
--                                 first (MATERIALIZED), then each one's events are read through the stream index
--                                 (LATERAL ... OFFSET 0, which the planner cannot turn back into a join).
--                idx_stream_digests_carried   (new, built concurrently by the framework index step after the migrations,
--                                 ConcurrentIndexBuild.FrameworkIndexes) the buckets a cut ever carried into, by lane,
--                                 tenant, type and stream. _wh_removed_group_parts and this check read a group's carried
--                                 buckets, which were found only by reading every bucket of the group, or of the table.
--                                 A bucket that never carried has no entry, so an emit into one writes nothing to it, and
--                                 an emit changes none of its columns, so one into a bucket that carried does not either
--                                 while the row's new version fits its page.
--
--              Measured on PostgreSQL 17, 2,000,000 buckets and 2,000,000 events, a held-live group of 1,000,000 buckets of
--              which 200 carried:
--                before                 7,100 ms, 10,112,000 buffers
--                with this definition   300 ms, 99,800 buffers
--                and with the index     5 ms, 5,500 buffers
--              What the check finds and writes is unchanged. Never on the emit, claim, inbox or apply path.
--
--              Rolling deploys: the signature is unchanged, so an instance of an earlier release calls this definition.
--              Until the index is built the check is correct and reads the group's buckets as before.
--
-- Reversal: reversible (the down file restores 1442's wh_check_removed_row_group; the index is the framework's and stays)
-- Dependencies: 1442 (wh_check_removed_row_group), 1319 (_wh_removed_group_parts, wh_removed_row_findings),
--               1312 (_wh_stream_is_wholly_live)
-- Objects: wh_check_removed_row_group
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_check_removed_row_group');
-- ── wh_check_removed_row_group: last word 1442, copied whole; 1662 reads the events of the held streams stream by stream ──
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:ARemovedCountForEventsHeldLive_IsReported_WithItsCandidateEpochsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:ARemovedRowNoBucketCarried_IsReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:LegitimateRemovals_RaiseNoFindingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowCheckCost.cs:AGroupsCheck_ReadsItsCarriedBucketsAndTheirStreams_NotTheStoreAsync</tests>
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
  -- 1662 (#3312): the streams first, then each one's own events through the stream index, never the store joined to them.
  WITH held_streams AS MATERIALIZED (
    SELECT d.stream_id
    FROM __SCHEMA__.wh_stream_digests d
    WHERE v_shape = 'held-live'
      AND d.origin_service_id = p_origin AND d.scope_tenant = p_tenant AND d.event_type = p_type AND d.carried_at IS NOT NULL
      AND __SCHEMA__._wh_stream_is_wholly_live(d.stream_id)
  ),
  held_epochs AS (
    SELECT DISTINCT __SCHEMA__.wh_epoch_of(x.position_at, v_width) AS epoch
    FROM held_streams s
    CROSS JOIN LATERAL (
      SELECT COALESCE(es.supersede_slot_at,
                      CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS position_at
      FROM __SCHEMA__.wh_event_store es
      WHERE es.stream_id = s.stream_id
        AND COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) = p_origin
        AND COALESCE(es.scope ->> 't', '') = p_tenant
      OFFSET 0
    ) x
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
  '1319 (#3074): checks one group for a removed count with no event behind it: held-live (a carried part on a wholly live stream) or unbalanced (its removed rows do not sum to its carried parts and recorded events). Records or clears the finding; returns the shape (none when balanced), the count, the streams, the candidate epochs and each one''s removed count no placement record explains. 1662 (#3312): reads the events of the held streams through the stream index, a stream at a time.';
