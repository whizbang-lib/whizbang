-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1836_ACompositesOtherChildrenAreFoundByItsPrefix.sql
-- Date: 2026-12-29
-- Description: Making a composite's other children due reads the composites touched, not every unknown answer (#3400).
--
--              After an exclusion or a placement under a composite, a statement trigger (1552, #3242) makes the composite's
--              other children that wait on an unknown answer due at once. It looked them up by the composite's id prefix, a
--              computed range the planner cannot size, in one join with the event store, and the planner paired every
--              received event without a position with every unknown answer before it applied the prefix. With 2.5 million
--              events and 550,000 unknown answers, ten touched rows took 11 seconds and a full answer passed the command
--              timeout. The answer's transaction rolled back, so nothing was recorded and the same answer was asked for
--              again: the backlog that made the lookup slow could never shrink.
--
--                _wh_composite_children_due   (last word 1552) the delta: each touched prefix reads its own range of the
--                                 unknown answers' primary key, and each row found looks up its event by primary key. Only
--                                 the rows that qualify are locked, as before, and one an ask holds is still skipped.
--
--              The same rows become due, and the same walks wake.
--
--              Cost: one primary-key range per composite touched and one primary-key lookup per waiting child in it.
--
--              Rolling deploys: the function is replaced in place, so both triggers keep firing throughout and instances of
--              either release use it.
--
-- Reversal: reversible (the down file restores 1552's function whole)
-- Dependencies: 1552 (the function, copied whole with the change above, and its two triggers)
-- Objects: _wh_composite_children_due
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- Replaced in place, never dropped: drop_all_overloads would take the two triggers with it.
-- <docs>resilience/legacy-composite-children#siblings-are-asked-at-once</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.Structure.cs:AnExclusionUnderAComposite_MakesItsChildrenWaitingOnUnknownAnswersDueAtOnce_AndTheNextAskAsksThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.Structure.cs:APlacementUnderAComposite_MakesItsDuplicateDueAtOnce_AndTheRuleExcludesItOnTheNextAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.DueCost.cs:MakingACompositesOtherChildrenDue_ReadsThatComposite_NotEveryUnknownAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.DueCost.cs:MakingACompositesOtherChildrenDue_LeavesTheOnesThatDoNotWait_AndNeverWaitsForOneAnAskHoldsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_composite_children_due() RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
  WITH touched AS (
    SELECT DISTINCT left(replace(t.event_id::text, '-', ''), 20) AS p FROM touched_rows t
  ),
  -- 1836 (#3400): each touched prefix reads its own range of the unknown answers, then each row found its event by key. The
  -- ranges are computed, so the planner cannot size them; written as one join, it paired every received event with every
  -- unknown answer first. OFFSET 0 keeps each step where it is written.
  waiting AS MATERIALIZED (
    SELECT x.event_id
    FROM touched c
    CROSS JOIN LATERAL (
      SELECT p.event_id, p.origin_service_id
      FROM __SCHEMA__.wh_origin_position_unknown p
      WHERE p.event_id BETWEEN (c.p || '000000000000')::uuid AND (c.p || 'ffffffffffff')::uuid
        AND p.recorded_at > '-infinity'::timestamptz
      OFFSET 0) x
    CROSS JOIN LATERAL (
      SELECT 1 FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = x.event_id AND es.origin_service_id = x.origin_service_id
        AND es.origin_commit_sequence IS NULL AND COALESCE(es.flags, 0) & 256 = 0
      OFFSET 0) held
    WHERE NOT EXISTS (SELECT 1 FROM touched_rows t WHERE t.event_id = x.event_id)
  ),
  due AS (
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = '-infinity'::timestamptz
    WHERE u.event_id IN (
      SELECT x.event_id
      FROM __SCHEMA__.wh_origin_position_unknown x
      WHERE x.event_id = ANY(ARRAY(SELECT w.event_id FROM waiting w))
        AND x.recorded_at > '-infinity'::timestamptz
      -- An ask stamping the row is asking it now; the trigger never waits on it (the ask locks its walk, then these rows).
      FOR UPDATE OF x SKIP LOCKED)
    RETURNING u.origin_service_id
  )
  UPDATE __SCHEMA__.wh_origin_position_walk w
  SET parked_lo = NULL, parked_hi = NULL, parked_count = NULL, next_lap_at = NULL,
      after_created_at = NULL, after_event_id = NULL
  WHERE w.origin_service_id IN (
    SELECT k.origin_service_id FROM __SCHEMA__.wh_origin_position_walk k
    WHERE k.origin_service_id IN (SELECT d.origin_service_id FROM due d)
    -- A walk an ask holds is walking now; its lap reaches these rows.
    FOR UPDATE SKIP LOCKED);
  RETURN NULL;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_composite_children_due() IS
'Internal (1552, #3242): after an exclusion or a placement under a composite, its other children held without a position and waiting on an unknown answer are due at once, and their origins'' walks wake. 1836 (#3400): found by each composite''s id prefix, so it reads the composites touched, not every unknown answer.';
