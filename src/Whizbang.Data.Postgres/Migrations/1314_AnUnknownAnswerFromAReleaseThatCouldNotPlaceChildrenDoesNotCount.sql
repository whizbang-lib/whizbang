-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1314_AnUnknownAnswerFromAReleaseThatCouldNotPlaceChildrenDoesNotCount.sql
-- Date: 2026-12-12
-- Description: An unknown answer about a composite child from an origin release that could not place composite children
--              does not count toward the unknown-answer bound or its backoff; once the origin answers as a release that
--              can, those children are asked again at once (#3076).
--
--              The #3015 backoff counted every unknown answer. An origin release before #2994 (it answers without stream
--              versions, and before 1191/1192 could not place a composite child by correspondence) answers such a child
--              unknown because it cannot try, not because the child cannot be placed. Its three answers spent the bound,
--              so the first useful ask after the origin's upgrade waited out the backoff, about two days, and the seals
--              those children held waited with it. Owner's decision (2026-12-12): each answer is told apart by the
--              answering release's rule level (whether it answers with stream versions, the answer's
--              AnswersStreamVersions); old answers do not count; those events are asked again at once on the new release,
--              under the ask's per-cycle budget; unknowns the new release gives itself back off as before.
--
--                wh_origin_position_unknown.unable_answers   (new) the unknown answers about a composite child (flags
--                                 & 4) given by a release that cannot place composite children. They are kept apart from
--                                 answers, which the bound, the backoff and the escalation read: such a child waits only
--                                 the recheck interval between asks while its origin is on that release.
--                wh_origin_position_record_unable_answers   (new) records such answers: for each named event that is a
--                                 composite child held from the origin without its position, one more unable answer (a
--                                 new row counts none of its answers). Returns the events it recorded, which the caller
--                                 leaves out of the answer it resolves and fills, so they are never counted.
--                wh_record_origin_answers_ids   1305's, copied whole: the first time an origin is recorded as answering
--                                 as a release that names ids, its rows with unable answers are due at once (recorded_at
--                                 -infinity) and its position walk wakes (its park and lap pause cleared), so the next
--                                 fill cycle asks them, under its batch.
--
--              Backfill, once (setting origin_position_unable_answers_backfilled): a composite child's row recorded before
--              answers were told apart counts its answers as unable, as the issue's rule for such rows says, and its
--              escalation, made on answers that no longer count, is withdrawn. A row of an origin already recorded as
--              answering ids is due at once and that origin's walk wakes; one of an origin still on the earlier release
--              waits its recheck interval.
--
--              Cost: one primary-key probe per answered event on an answer from an earlier release; nothing on the emit,
--              claim, inbox or apply path.
--
--              Rolling deploys: an instance of an earlier release counts every answer as before, and reads the new column
--              as nothing; a row it counted keeps that count.
--
-- Reversal: reversible (the down file folds unable answers back into answers, drops the column and the function, and
--           restores 1305's wh_record_origin_answers_ids)
-- Dependencies: 561, 910, 1210 (wh_origin_position_unknown, answers, escalated_at), 1211 (the walk's park), 1305
--               (wh_origin_answers_ids, wh_record_origin_answers_ids)
-- Objects: wh_origin_position_unknown.unable_answers, wh_origin_position_record_unable_answers, wh_record_origin_answers_ids
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_origin_position_unknown ADD COLUMN IF NOT EXISTS unable_answers INTEGER NOT NULL DEFAULT 0;

COMMENT ON COLUMN __SCHEMA__.wh_origin_position_unknown.unable_answers IS
'1314 (#3076): unknown answers about a composite child from an origin release that cannot place composite children (one answering without stream versions). Kept apart from answers, which the bound and its backoff read.';

-- The backfill, once (README rule 6): composite children's rows recorded before answers were told apart.
WITH marked AS (
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('origin_position_unable_answers_backfilled', 'true', 'boolean',
          '1314 (#3076): the unknown answers of composite children recorded before answers were told apart were counted once as an earlier release''s.',
          NOW(), 'migration 1314')
  ON CONFLICT (setting_key) DO NOTHING
  RETURNING 1
),
converted AS (
  UPDATE __SCHEMA__.wh_origin_position_unknown u
  SET unable_answers = u.unable_answers + u.answers, answers = 0, escalated_at = NULL,
      recorded_at = CASE WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_answers_ids a WHERE a.origin_service_id = u.origin_service_id)
                         THEN '-infinity'::timestamptz ELSE u.recorded_at END
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = u.event_id AND COALESCE(es.flags, 0) & 4 = 4 AND u.answers > 0
    AND EXISTS (SELECT 1 FROM marked)
  RETURNING u.origin_service_id
)
UPDATE __SCHEMA__.wh_origin_position_walk w
SET parked_lo = NULL, parked_hi = NULL, parked_count = NULL, next_lap_at = NULL
WHERE w.origin_service_id IN (SELECT c.origin_service_id FROM converted c)
  AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_answers_ids a WHERE a.origin_service_id = w.origin_service_id);

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_record_unable_answers');
-- <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownSqlTests.cs:AnUnknownAnsweredByAReleaseThatCouldNotPlaceChildren_IsAskedAgainNow_UnderTheCycleBudgetAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_record_unable_answers(p_origin UUID, p_event_ids UUID[], p_now TIMESTAMPTZ)
RETURNS SETOF UUID AS $$
  INSERT INTO __SCHEMA__.wh_origin_position_unknown AS u (event_id, origin_service_id, recorded_at, answers, unable_answers)
  SELECT es.event_id, p_origin, p_now, 0, 1
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(COALESCE(p_event_ids, ARRAY[]::UUID[]))
    AND es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
    AND COALESCE(es.flags, 0) & 4 = 4
  ON CONFLICT (event_id) DO UPDATE SET unable_answers = u.unable_answers + 1
  WHERE u.origin_service_id = p_origin
  RETURNING u.event_id;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_record_unable_answers(UUID, UUID[], TIMESTAMPTZ) IS
'1314 (#3076): records an unknown answer from an origin release that cannot place composite children, for each named composite child held from the origin without its position: one more unable answer, none counted. Returns the events it recorded.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_record_origin_answers_ids');
-- ── wh_record_origin_answers_ids: 1305's, copied whole; 1314 makes the origin's unable answers due at once ──
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerAtTheLevelThatNamesIds_RecordsItsOriginOnce_AndOnlyThenAreItsChildrenAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownSqlTests.cs:AnOriginFirstAnsweringAsANewRelease_MakesItsChildrenAnsweredByTheEarlierOneDueAtOnce_AndWakesItsWalkAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_origin_answers_ids(p_origin UUID, p_now TIMESTAMPTZ, p_answered UUID[])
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
  -- child it could not place is not placed by asking again. Only one whose answer was lost is asked again.
  UPDATE __SCHEMA__.wh_placed_child_reasks r
  SET next_ask_at = 'infinity'
  WHERE r.event_id = ANY(p_answered) AND r.origin_service_id = p_origin;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_origin_answers_ids(UUID, TIMESTAMPTZ, UUID[]) IS
'1305 (#3010): records, once, an origin that answered a positions ask as a release that names its ids does (with stream versions), and stops asking it again about the placed children it answered. 1314 (#3076): the first time, its children only an earlier release answered unknown are due at once, and its position walk wakes.';
