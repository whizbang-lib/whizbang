-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 962_AKeysPlaceIsTakenFromItsOrigin.sql: wh_origin_positions_of goes back to its 800 definition and the
-- place check goes. Places already moved stay where the origin answered them.
SELECT __SCHEMA__.drop_all_overloads('wh_apply_origin_places');
SELECT __SCHEMA__.drop_all_overloads('wh_place_check_ask');
SELECT __SCHEMA__.drop_all_overloads('wh_origin_positions_of');
SELECT __SCHEMA__.drop_all_overloads('_wh_lane_slot_place');

-- ── wh_origin_positions_of: back to 800 ──
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPlaceCheckSqlTests.cs:TheOrigin_AnswersTheKeysPlaceInItsOwnLane_ForEveryCopyItHoldsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_positions_of(p_event_ids UUID[])
RETURNS TABLE(event_id UUID, state TEXT, commit_sequence BIGINT, tenant_scope TEXT, event_type TEXT, stream_id UUID) AS $$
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
         END
  FROM (SELECT DISTINCT x.eid FROM unnest(p_event_ids) AS x(eid)) u
  LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_event_archive a ON a.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_archived_event_positions p ON p.event_id = u.eid
  ORDER BY u.eid;
$$ LANGUAGE sql STABLE;

DROP TABLE IF EXISTS __SCHEMA__.wh_place_checks;
