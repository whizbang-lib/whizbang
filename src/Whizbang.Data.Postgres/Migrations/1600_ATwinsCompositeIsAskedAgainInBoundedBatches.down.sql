-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1600_ATwinsCompositeIsAskedAgainInBoundedBatches.sql (#3281): 1571's record of an origin's answers
-- comes back, which asks a twin's composite again inside the first answer at level 2; the batch function and the cursor
-- column go. A pass not yet ended is dropped with its cursor: the children it had not reached wait their recheck
-- interval, as they did before 1571.
-- Objects: wh_origin_answers_ids.twin_reask_after, wh_record_origin_answers_ids, wh_origin_position_twin_reask
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_twin_reask');
-- RECLAIM: not required: wh_origin_answers_ids holds one row per origin, and the dropped column is sixteen bytes of each.
ALTER TABLE __SCHEMA__.wh_origin_answers_ids DROP COLUMN IF EXISTS twin_reask_after;

SELECT __SCHEMA__.drop_all_overloads('wh_record_origin_answers_ids');
-- ── wh_record_origin_answers_ids: 1571's, restored whole ──
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerAtTheLevelThatNamesIds_RecordsItsOriginOnce_AndOnlyThenAreItsChildrenAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownSqlTests.cs:AnOriginFirstAnsweringAsANewRelease_MakesItsChildrenAnsweredByTheEarlierOneDueAtOnce_AndWakesItsWalkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerToAnotherRequest_LeavesAPlacedChildsReaskOpen_AndTheAnswerToItSettlesItAsync</tests>
-- <docs>resilience/legacy-composite-children#an-earlier-origin-cannot-set-a-twin-aside</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.TwinLevel.cs:AnOriginFirstAnsweringAtTheTwinLevel_AsksEveryChildBesideATwinAgainAtOnce_AndWakesItsWalk_OnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_origin_answers_ids(
  p_origin UUID, p_now TIMESTAMPTZ, p_answered UUID[], p_request_id UUID DEFAULT NULL, p_level INTEGER DEFAULT 1)
RETURNS VOID AS $$
DECLARE
  v_sets_twins_aside BOOLEAN;
BEGIN
  INSERT INTO __SCHEMA__.wh_origin_answers_ids (origin_service_id, recorded_at, integrity_level)
  VALUES (p_origin, p_now, GREATEST(COALESCE(p_level, 1), 1))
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
    v_sets_twins_aside := COALESCE(p_level, 1) >= 2;
  ELSE
    -- 1571 (#3264): the first answer at level 2 of an origin recorded before; one primary-key probe that writes nothing
    -- once the level is recorded.
    UPDATE __SCHEMA__.wh_origin_answers_ids a
    SET integrity_level = p_level
    WHERE a.origin_service_id = p_origin AND a.integrity_level < 2 AND p_level >= 2;
    v_sets_twins_aside := FOUND;
  END IF;
  -- 1571 (#3264): the first answer as a release that sets a legacy twin aside: every child under a composite that holds a
  -- twin, waiting on an unknown answer, is asked again at once, and the walk wakes. A row or a walk an ask holds is being
  -- asked now and is skipped; waiting on it inside the answer's transaction could deadlock with the ask.
  IF v_sets_twins_aside THEN
    WITH due AS (
      UPDATE __SCHEMA__.wh_origin_position_unknown u
      SET recorded_at = '-infinity'::timestamptz
      WHERE u.event_id IN (
        SELECT y.event_id
        FROM __SCHEMA__.wh_origin_position_unknown y
        JOIN __SCHEMA__.wh_event_store s ON s.event_id = y.event_id AND s.origin_service_id = p_origin
        WHERE y.origin_service_id = p_origin AND y.recorded_at > '-infinity'::timestamptz
          AND s.origin_commit_sequence IS NULL AND COALESCE(s.flags, 0) & 256 = 0
          AND __SCHEMA__._wh_composite_twinned(s.event_id, p_origin)
        FOR UPDATE OF y SKIP LOCKED)
      RETURNING 1
    )
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET parked_lo = NULL, parked_hi = NULL, parked_count = NULL, next_lap_at = NULL,
        after_created_at = NULL, after_event_id = NULL
    WHERE w.origin_service_id IN (
      SELECT k.origin_service_id FROM __SCHEMA__.wh_origin_position_walk k
      WHERE k.origin_service_id = p_origin AND EXISTS (SELECT 1 FROM due)
      FOR UPDATE SKIP LOCKED);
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

COMMENT ON FUNCTION __SCHEMA__.wh_record_origin_answers_ids(UUID, TIMESTAMPTZ, UUID[], UUID, INTEGER) IS
'1571 (#3264): records the highest integrity level the origin answered at (p_level, default 1); the first answer at level 2, which sets a legacy twin aside, makes every child under a composite holding such a twin due at once and wakes the origin''s walk. 1343 (#3087): called for an answer from an instance at the level that names composite child ids, and settles only the re-asks asked under the answered request (p_request_id). 1305 (#3010): records, once, an origin that answered a positions ask as a release that names its ids does (with stream versions), and stops asking it again about the placed children it answered. 1314 (#3076): the first time, its children only an earlier release answered unknown are due at once, and its position walk wakes.';
