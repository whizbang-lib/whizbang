-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1571_AnOldOriginsUnknownBesideATwinDoesNotCount.sql (#3264): 1343's record of an origin that answers
-- ids comes back; the twin helpers, the level column and the marker go. Answers the backfill gave back stay unable
-- answers, which 1314's rule reads as answers an earlier release could not give: the siblings keep waiting only the
-- recheck interval between asks.
-- Objects: wh_origin_answers_ids.integrity_level, _wh_composite_twinned, wh_origin_position_record_unable_twin_answers,
--          wh_record_origin_answers_ids
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_record_unable_twin_answers');
SELECT __SCHEMA__.drop_all_overloads('_wh_composite_twinned');
-- RECLAIM: not required: wh_origin_answers_ids holds one row per origin, and the dropped integer column is four bytes of each.
ALTER TABLE __SCHEMA__.wh_origin_answers_ids DROP COLUMN IF EXISTS integrity_level;
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'legacy_twin_siblings_answers_given_back';

SELECT __SCHEMA__.drop_all_overloads('wh_record_origin_answers_ids');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerAtTheLevelThatNamesIds_RecordsItsOriginOnce_AndOnlyThenAreItsChildrenAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownSqlTests.cs:AnOriginFirstAnsweringAsANewRelease_MakesItsChildrenAnsweredByTheEarlierOneDueAtOnce_AndWakesItsWalkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerToAnotherRequest_LeavesAPlacedChildsReaskOpen_AndTheAnswerToItSettlesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_origin_answers_ids(p_origin UUID, p_now TIMESTAMPTZ, p_answered UUID[], p_request_id UUID DEFAULT NULL)
RETURNS VOID AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_origin_answers_ids (origin_service_id, recorded_at)
  VALUES (p_origin, p_now)
  ON CONFLICT (origin_service_id) DO NOTHING;
  -- 1314 (#3076): the first answer as such a release: the children only an earlier release answered unknown are asked
  -- again at once, under the walk's batch, and the walk parked over them wakes.
  IF FOUND THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = '-infinity'
    WHERE u.origin_service_id = p_origin AND u.unable_answers > 0;
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET parked_lo = NULL, parked_hi = NULL, parked_count = NULL, next_lap_at = NULL
    WHERE w.origin_service_id = p_origin;
  END IF;
  -- A placed child such an origin answered is not asked again: it named the id when it could place the child, and a
  -- child it could not place is not placed by asking again. Only one whose answer was lost is asked again. 1343 (#3087):
  -- only an answer to the request the child was asked under settles it; an answer to another question (the stream-version
  -- walk asks a placed child by the id it is held under, without the held set) leaves its re-ask open.
  UPDATE __SCHEMA__.wh_placed_child_reasks r
  SET next_ask_at = 'infinity'
  WHERE r.event_id = ANY(p_answered) AND r.origin_service_id = p_origin AND r.asked_request_id = p_request_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_origin_answers_ids(UUID, TIMESTAMPTZ, UUID[], UUID) IS
'1343 (#3087): called for an answer from an instance at the level that names composite child ids, and settles only the re-asks asked under the answered request (p_request_id). 1305 (#3010): records, once, an origin that answered a positions ask as a release that names its ids does (with stream versions), and stops asking it again about the placed children it answered. 1314 (#3076): the first time, its children only an earlier release answered unknown are due at once, and its position walk wakes.';

