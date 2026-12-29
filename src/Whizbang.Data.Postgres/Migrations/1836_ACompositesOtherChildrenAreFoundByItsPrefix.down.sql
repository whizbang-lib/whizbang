-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1836_ACompositesOtherChildrenAreFoundByItsPrefix.sql: _wh_composite_children_due as 1552 defined it, whole. Replaced in
-- place, so its two triggers stay.

-- <docs>resilience/legacy-composite-children#siblings-are-asked-at-once</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.Structure.cs:AnExclusionUnderAComposite_MakesItsChildrenWaitingOnUnknownAnswersDueAtOnce_AndTheNextAskAsksThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.Structure.cs:APlacementUnderAComposite_MakesItsDuplicateDueAtOnce_AndTheRuleExcludesItOnTheNextAnswerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_composite_children_due() RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
  WITH touched AS (
    SELECT DISTINCT left(replace(t.event_id::text, '-', ''), 20) AS p FROM touched_rows t
  ),
  due AS (
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = '-infinity'::timestamptz
    WHERE u.event_id IN (
      SELECT x.event_id
      FROM touched c
      JOIN __SCHEMA__.wh_origin_position_unknown x
        ON x.event_id BETWEEN (c.p || '000000000000')::uuid AND (c.p || 'ffffffffffff')::uuid
      WHERE x.recorded_at > '-infinity'::timestamptz
        AND NOT EXISTS (SELECT 1 FROM touched_rows t WHERE t.event_id = x.event_id)
        AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                    WHERE es.event_id = x.event_id AND es.origin_service_id = x.origin_service_id
                      AND es.origin_commit_sequence IS NULL AND COALESCE(es.flags, 0) & 256 = 0)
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
'Internal (1552, #3242): after an exclusion or a placement under a composite, its other children held without a position and waiting on an unknown answer are due at once, and their origins'' walks wake.';
