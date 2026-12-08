-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1036_AnArchivedStreamsLaneSplitIsReturnedByItsBucket.sql (#2943): restores 792's
-- wh_integrity_held_as_received_from, which reads the live store only, copied verbatim, and drops the three functions 1036
-- added. A release that calls them logs the failure and returns nothing to its own lane, as before.
-- Objects: wh_integrity_held_as_received_from, wh_integrity_requester_lane_digests, wh_integrity_own_event_ids,
--          wh_integrity_restore_written_here_by_lane
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_held_as_received_from');
-- <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:HeldAsReceivedFrom_NamesOnlyTheEventsReceivedFromTheAsker_AmongThoseItAskedAboutAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_held_as_received_from(
  p_requester_service_id UUID,
  p_event_ids UUID[]
) RETURNS TABLE(event_id UUID) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  SELECT es.event_id
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids)
    AND es.origin_service_id = p_requester_service_id
    AND p_requester_service_id <> __EMPTY_UUID__::uuid
  ORDER BY es.event_id;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_held_as_received_from(UUID, UUID[]) IS
  '792 (#2657): which of p_event_ids this store holds as received from p_requester_service_id (stored with that service '
  'as their origin). The proof an asker lacks that it wrote them: the answer it returns them to its local lane on.';
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_requester_lane_digests');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_own_event_ids');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_restore_written_here_by_lane');
