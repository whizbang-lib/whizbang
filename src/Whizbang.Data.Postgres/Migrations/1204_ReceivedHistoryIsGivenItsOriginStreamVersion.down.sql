-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1204_ReceivedHistoryIsGivenItsOriginStreamVersion.sql (#2994): restores 1175's
-- wh_origin_positions_of and drops the version walk, its ask and its fill. Versions already filled stay.
-- Objects: wh_origin_positions_of, wh_origin_version_walk, wh_origin_version_ask, wh_fill_origin_stream_versions,
--          wh_origin_version_ask_again
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_origin_version_ask_again');
SELECT __SCHEMA__.drop_all_overloads('wh_fill_origin_stream_versions');
SELECT __SCHEMA__.drop_all_overloads('wh_origin_version_ask');
DROP TABLE IF EXISTS __SCHEMA__.wh_origin_version_walk;
SELECT __SCHEMA__.drop_all_overloads('wh_origin_positions_of');

-- ── wh_origin_positions_of: last word 800, copied whole; 990 answers a superseding key's place ──
-- 1175 (#2967): and an event written here that a purge removed, from the position the purge kept.
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <docs>resilience/stream-integrity#a-purged-event-keeps-its-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_ByPolicy_KeepsEachOwnEventsPosition_SoTheOriginStillPlacesItAsync</tests>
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
           -- 1175 (#2967): purged by this service, its position kept by the purge; answered as an archived event is, so a
           -- release still running reads it as placed too.
           WHEN es.event_id IS NULL AND pp.event_id IS NOT NULL THEN 'archived'
           ELSE 'unknown'
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.commit_sequence
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.commit_sequence
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.commit_sequence
           WHEN es.event_id IS NULL AND pp.event_id IS NOT NULL THEN pp.commit_sequence
         END,
         -- 663 (#2588): the bucket the event is counted in here, for an asker that excluded it.
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.scope ->> 't'
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.scope ->> 't'
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.tenant_scope
           WHEN es.event_id IS NULL AND pp.event_id IS NOT NULL THEN pp.tenant_scope
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.event_type
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.event_type::text
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.event_type
           WHEN es.event_id IS NULL AND pp.event_id IS NOT NULL THEN pp.event_type
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.stream_id
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.stream_id
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.stream_id
           WHEN es.event_id IS NULL AND pp.event_id IS NOT NULL THEN pp.stream_id
         END,
         -- 990 (#2865): for a superseding event this service wrote and holds, the place its key is counted at in this
         -- service's own lane, so an asker whose copy sits at another place takes this one.
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL AND es.supersede_key IS NOT NULL
             THEN __SCHEMA__._wh_lane_slot_place(NULL, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key)
         END
  FROM (SELECT DISTINCT x.eid FROM unnest(p_event_ids) AS x(eid)) u
  LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_event_archive a ON a.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_archived_event_positions p ON p.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_purged_event_positions pp ON pp.event_id = u.eid
  ORDER BY u.eid;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_positions_of(UUID[]) IS
  '1175 (#2967): also answers an event this service wrote that a stream purge removed, from the position the purge kept (wh_purged_event_positions), as archived. 990 (#2865): a superseding key''s place in this service''s own lane. 800 (#2701): an event archived to an object store. Every asked event: positioned, unstamped, archived or unknown.';
