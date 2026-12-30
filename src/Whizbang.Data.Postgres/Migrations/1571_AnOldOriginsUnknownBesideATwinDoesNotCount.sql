-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1571_AnOldOriginsUnknownBesideATwinDoesNotCount.sql
-- Date: 2026-12-22
-- Description: An unknown answer about the sibling of a legacy twin, from an origin release that cannot set the twin aside,
--              does not count toward the unknown-answer bound or its backoff; once the origin answers as a release that
--              can, every child under such a composite is asked again at once (#3264).
--
--              #3242 taught the origin to set aside a legacy composite child the receiver also holds under the origin's
--              own id (a twin), so the twin's siblings can be placed by correspondence, and 1552 made every such child due
--              at once. In a rolling deploy where the consumer upgrades first, that ask is answered by the origin's earlier
--              release, which cannot set the twin aside and answers unknown for every child of the composite. The answer
--              came at integrity level 1, the highest there was, so it counted: the siblings, already past the bound, went
--              into a backoff of days, and nothing asked them again when the origin was upgraded minutes later. The
--              origin now announces level 2 (IntegrityCapability.SETS_ASIDE_LEGACY_TWINS), and the consumer tells the two
--              apart, as 1314 does for the level that names ids.
--
--                _wh_composite_twinned (new): whether the event's composite holds, from the origin, a legacy child without
--                                   a position and unexcluded, beside the origin's positioned copy of the same child: the
--                                   shape 1552's backfill asks again, written once.
--                wh_origin_position_record_unable_twin_answers (new): for an answer below level 2, records each named
--                                   legacy child of such a composite held from the origin without a position, other than
--                                   the twin's own legacy copy, as one more unable answer (a new row counts none). The
--                                   twin's copy is answered unknown by every release, so its answer is evidence and
--                                   counts. Returns the events it recorded, which the caller leaves out of the answer it
--                                   resolves and fills.
--                wh_origin_answers_ids.integrity_level (new): the highest level the origin answered at, 1 for a row an
--                                   earlier release recorded (it records only answers at level 1).
--                wh_record_origin_answers_ids: 1343's, copied whole, with p_level (default 1): the first answer at level 2
--                                   records it, makes every unknown row under such a composite of the origin due at once
--                                   (recorded_at -infinity) and wakes the origin's walk, so the next fill cycle asks them
--                                   under its batch. Rows and a walk an ask holds are skipped, as 1552's trigger skips them.
--
--              Backfill, once (setting legacy_twin_siblings_answers_given_back): every unknown answer counted for such a
--              sibling was given by a release below level 2, which could not set the twin aside, so each moves to
--              unable_answers, its escalation is withdrawn, it is due at once and its origin's walk wakes. The twin's own
--              copy and every other row keep their counts. The setting's value is how many rows were given back.
--
--              Cost: on an answer at level 1 only, per answered unknown id one primary-key probe, one primary-key range
--              probe of its composite's prefix and the twin's stream probe per unplaced sibling; on an answer at level 2,
--              one primary-key probe that writes nothing after the first. Nothing on the emit, claim, inbox or apply path.
--
--              Rolling deploys: both directions. An earlier consumer calls wh_record_origin_answers_ids without the level
--              (it defaults to 1) and counts every answer at level 1 or above as before; it reads a level 2 announcement
--              as the highest it knows. A consumer of this release records an earlier origin's answers about a twin's
--              siblings as unable, and asks them again at once when that origin first answers at level 2.
--
--              Number 1571: in the range reserved for this change (1571 to 1573).
--
-- Reversal: reversible (the down file restores 1343's wh_record_origin_answers_ids, drops the new functions and the column,
--           and removes the marker; answers given back stay unable answers, which 1314 reads as an earlier release's)
-- Dependencies: 1210/1314 (wh_origin_position_unknown, answers, unable_answers, escalated_at), 1211 (wh_origin_position_walk),
--               1305/1343 (wh_origin_answers_ids, wh_record_origin_answers_ids), 1400 (_wh_legacy_child_id), 1552
--               (_wh_origin_child_twin_held)
-- Objects: wh_origin_answers_ids.integrity_level, _wh_composite_twinned, wh_origin_position_record_unable_twin_answers,
--          wh_record_origin_answers_ids
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_origin_answers_ids ADD COLUMN IF NOT EXISTS integrity_level INTEGER NOT NULL DEFAULT 1;

COMMENT ON COLUMN __SCHEMA__.wh_origin_answers_ids.integrity_level IS
'1571 (#3264): the highest integrity level the origin answered a positions ask at. 1 names composite child ids; 2 also sets aside a legacy child the asker holds beside the origin''s own copy of it (#3242). A row an earlier release recorded reads 1.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Whether p_event_id's composite (its first 80 bits) holds, from p_origin, a legacy child held without a position and
-- unexcluded whose stream holds the origin's positioned copy of the same child: an origin below level 2 cannot place that
-- composite's children by correspondence. One primary-key range probe of the prefix, and the twin probe per such child.
SELECT __SCHEMA__.drop_all_overloads('_wh_composite_twinned');
-- <docs>resilience/legacy-composite-children#an-earlier-origin-cannot-set-a-twin-aside</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.TwinLevel.cs:AnUnknownBelowTheTwinLevel_IsUnableForTheSiblingsOfATwin_AndCountsForTheTwinAndElsewhereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.TwinLevel.cs:TheUpgrade_GivesBackTheAnswersCountedForATwinsSiblings_KeepsEveryOtherCount_AndAsksThemAtOnce_OnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_composite_twinned(p_event_id UUID, p_origin UUID)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (
    SELECT 1
    FROM (SELECT left(replace(p_event_id::text, '-', ''), 20) AS p) c
    JOIN __SCHEMA__.wh_event_store s
      ON s.event_id BETWEEN (c.p || '000000000000')::uuid AND (c.p || 'ffffffffffff')::uuid
    WHERE s.origin_service_id = p_origin
      AND s.origin_commit_sequence IS NULL
      AND COALESCE(s.flags, 0) & 256 = 0
      AND __SCHEMA__._wh_legacy_child_id(s.event_id)
      AND __SCHEMA__._wh_origin_child_twin_held(s.event_id, p_origin));
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_composite_twinned(UUID, UUID) IS
'1571 (#3264): whether the event''s composite holds, from p_origin, a legacy child without a position and unexcluded beside the origin''s positioned copy of the same child (_wh_origin_child_twin_held): an origin below integrity level 2 cannot place its children by correspondence.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_record_unable_twin_answers');
-- <docs>resilience/legacy-composite-children#an-earlier-origin-cannot-set-a-twin-aside</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.TwinLevel.cs:AnUnknownBelowTheTwinLevel_IsUnableForTheSiblingsOfATwin_AndCountsForTheTwinAndElsewhereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceOriginBeforeTwinSetAsideTests.cs:AConsumerUpgradedBeforeItsOrigin_NeverCountsTheOldOriginsUnknownForATwinsSiblings_AndSealsToTheHeadAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_record_unable_twin_answers(p_origin UUID, p_event_ids UUID[], p_now TIMESTAMPTZ)
RETURNS SETOF UUID AS $$
  INSERT INTO __SCHEMA__.wh_origin_position_unknown AS u (event_id, origin_service_id, recorded_at, answers, unable_answers)
  SELECT es.event_id, p_origin, p_now, 0, 1
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(COALESCE(p_event_ids, ARRAY[]::UUID[]))
    AND es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
    AND COALESCE(es.flags, 0) & 256 = 0
    AND __SCHEMA__._wh_legacy_child_id(es.event_id)
    -- The twin's own legacy copy is answered unknown by every release: its answer is evidence.
    AND NOT __SCHEMA__._wh_origin_child_twin_held(es.event_id, p_origin)
    AND __SCHEMA__._wh_composite_twinned(es.event_id, p_origin)
  ON CONFLICT (event_id) DO UPDATE SET unable_answers = u.unable_answers + 1
  WHERE u.origin_service_id = p_origin
  RETURNING u.event_id;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_record_unable_twin_answers(UUID, UUID[], TIMESTAMPTZ) IS
'1571 (#3264): records an unknown answer from an origin below integrity level 2, which cannot set a legacy twin aside, for each named legacy child held from the origin without a position under a composite that holds such a twin (_wh_composite_twinned), the twin''s own legacy copy excepted: one more unable answer, none counted. Returns the events it recorded.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_record_origin_answers_ids');
-- ── wh_record_origin_answers_ids: 1343's, copied whole; 1571 records the level and asks a twin's composite again ──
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

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The backfill, once (README rule 6): the answers already counted for a twin's siblings were all given by releases below
-- level 2, which could not set the twin aside; they become unable answers, the escalation made on them is withdrawn, and
-- the siblings are asked at once.
DO $$
DECLARE
  v_given_back INTEGER;
BEGIN
  IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'legacy_twin_siblings_answers_given_back') THEN
    RETURN;
  END IF;
  WITH given AS (
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET unable_answers = u.unable_answers + u.answers, answers = 0, escalated_at = NULL, recorded_at = '-infinity'::timestamptz
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = u.event_id AND es.origin_service_id = u.origin_service_id
      AND u.answers > 0
      AND es.origin_commit_sequence IS NULL
      AND COALESCE(es.flags, 0) & 256 = 0
      AND __SCHEMA__._wh_legacy_child_id(es.event_id)
      AND NOT __SCHEMA__._wh_origin_child_twin_held(es.event_id, u.origin_service_id)
      AND __SCHEMA__._wh_composite_twinned(es.event_id, u.origin_service_id)
    RETURNING u.origin_service_id
  ),
  woken AS (
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET parked_lo = NULL, parked_hi = NULL, parked_count = NULL, next_lap_at = NULL,
        after_created_at = NULL, after_event_id = NULL
    WHERE w.origin_service_id IN (SELECT g.origin_service_id FROM given g)
    RETURNING 1
  )
  SELECT count(*)::int INTO v_given_back FROM given;

  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('legacy_twin_siblings_answers_given_back', v_given_back::text, 'integer',
          '1571 (#3264): how many unknown-answer rows of legacy twins'' siblings had their counted answers given back as an earlier release''s and were made due at once, once.',
          NOW(), 'migration 1571')
  ON CONFLICT (setting_key) DO NOTHING;
END;
$$;
