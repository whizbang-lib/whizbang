-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1552_ALegacyChildIsADuplicateByStructure.sql
-- Date: 2026-12-20
-- Description: A legacy composite child held beside the origin's copy of the same child is a duplicate whatever its body,
--              and the composite's other children are asked again at once when its settlement changes (#3242).
--
--              A receiver that holds a composite child under the id it derived before #2266, and the origin's copy of the
--              same child under the origin's id, holds a duplicate. 1400 proved it only by equal bodies, but a receiver's
--              copy is the body it rendered from the composite as published, which can differ from the origin's stored
--              body in the fields the origin stamps at store time (an account, the sending service, the send time). Such a
--              duplicate was never excluded: the origin answered it unknown to the bound, it was escalated to an operator,
--              and while it stayed held the origin could not place its siblings by correspondence, so the epoch they sit
--              in never matched and the seal stayed inside it.
--
--                _wh_composite_child_key (new): an id's composite prefix (its first 80 bits) and ordinal field (the next
--                                   12 bits), the key two copies of one child share, written once.
--                _wh_origin_child_twin_held (new): the event's stream holds a positioned event of the origin, other than
--                                   it, with the same key and type: the structure of a duplicate.
--                _wh_composite_children_settled (new): the guard. No other legacy child of the composite is held from the
--                                   origin without a position, unexcluded, unless it is itself such a duplicate: the
--                                   rest of the composite has been placed (by correspondence, which needs it exact), so
--                                   the child the duplicate stands beside is the one it duplicates. A child with no
--                                   positioned twin is never a duplicate by structure.
--                _wh_origin_copy_held: last word 1400, copied whole, plus the structural proof: equal bodies, or a legacy
--                                   child with a positioned twin and its composite otherwise settled. Every reader picks
--                                   it up unchanged: the #2818 rule, the cleanup's selection, the identification and
--                                   the 1531 escalation correction.
--                _wh_composite_children_due (new): a statement trigger on wh_integrity_exclusions (every exclusion: the
--                                   rule, the cleanup, an operator) and on wh_placed_child_origin_ids (every placement
--                                   that names the origin's id). The other children of each composite touched that are
--                                   held without a position and waiting on an unknown answer become due at once
--                                   (recorded_at -infinity, as 1314 does), and their origins' parked walks wake, so the
--                                   next fill cycle asks them under its budget instead of after their backoff.
--
--              Backfill, once (setting legacy_duplicates_by_structure_asked_again): every legacy child the origin
--              answered unknown whose stream holds its positioned twin, and every other child under the same composite
--              waiting on an unknown answer, are due at once, and their origins' walks wake. The rule then judges each by
--              the new predicate on its next answer, through the exclusion path with its audit log and reversal; nothing is
--              excluded here. The setting's value is how many rows were made due.
--
--              Cost: nothing on the emit, claim, inbox or apply paths. The rule and the identification add, only when the
--              bodies differ, the twin's probe (the body comparison's plan: the event's row and its stream) per judged legacy
--              child, and, only when it has a twin, one primary-key range probe of its composite's prefix.
--              The trigger runs once per statement that excludes or records placements, one primary-key range update per
--              composite touched. It never waits on a lock: an unknown row or a walk an ask holds is being asked now, so it
--              is skipped (the ask locks its walk, then its rows; waiting here, inside the answer's transaction, could
--              deadlock with it).
--
--              Rolling deploys: no signature changes. An earlier release calls the rule and the selection with the same
--              arguments and gets the structural answer too. An origin of an earlier release does not set a duplicate
--              aside in its correspondence, so a duplicate beside unplaced siblings waits for the origin's upgrade, as
--              today; one beside no unplaced sibling is excluded at once.
--
--              Number 1552: in the range reserved for this change (1550 to 1559), after 1550, which another change took first.
--
-- Reversal: reversible (the down file restores 1400's _wh_origin_copy_held, drops the triggers and the new functions, and
--           removes the marker; exclusions made by rule stay, reversible through the exclusion path)
-- Dependencies: 1400 (_wh_origin_copy_held, _wh_legacy_child_id), 663 (wh_integrity_exclusions), 1192/1240
--               (wh_placed_child_origin_ids), 1210/1314 (wh_origin_position_unknown), 1211 (wh_origin_position_walk)
-- Objects: _wh_composite_child_key, _wh_origin_child_twin_held, _wh_composite_children_settled, _wh_origin_copy_held, _wh_composite_children_due,
--          trg_integrity_exclusions_composite_children_due, trg_placed_child_composite_children_due
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- An id's composite prefix (its first 80 bits) and ordinal field (the next 12 bits), as its first 23 hex digits: the key two
-- copies of one composite child share. A receiver's legacy id and the origin's id both keep the composite's first 80 bits
-- and the child's ordinal, and both are version 7 with the same variant bits, so the digits compare as text. Written once;
-- the origin's correspondence reads the same key in LegacyCompositeChildIds.SameChild.
SELECT __SCHEMA__.drop_all_overloads('_wh_composite_child_key');
-- <docs>resilience/legacy-composite-children#a-duplicate-is-recognized-by-structure</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.Structure.cs:AChildBesideTheOriginsCopyOfTheSameChild_IsADuplicateByStructure_ForTheReportTheRuleAndTheCleanupAlikeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/OriginCopyPredicateGuardTests.cs:TheStructureOfADuplicate_IsWrittenOnce_AndTheOriginCopyPredicateReadsItWithItsGuardAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_composite_child_key(p_event_id UUID)
RETURNS TEXT AS $$
  SELECT left(replace(p_event_id::text, '-', ''), 23);
$$ LANGUAGE sql IMMUTABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_composite_child_key(UUID) IS
'1552 (#3242): an id''s composite prefix and ordinal field, its first 23 hex digits: the key two copies of one composite child share.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Whether p_event_id's stream holds a positioned event of p_origin, other than it, that is the same composite child by
-- structure: the same key (_wh_composite_child_key) and the same type. The body comparison's plan: one primary-key probe
-- of the event and one stream-index probe of its stream.
SELECT __SCHEMA__.drop_all_overloads('_wh_origin_child_twin_held');
-- <docs>resilience/legacy-composite-children#a-duplicate-is-recognized-by-structure</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.Structure.cs:AChildBesideTheOriginsCopyOfTheSameChild_IsADuplicateByStructure_ForTheReportTheRuleAndTheCleanupAlikeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.Structure.cs:TheUpgrade_AsksEveryLegacyChildBesideItsTwinAndItsCompositesWaitingChildrenAgainAtOnce_OnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_origin_child_twin_held(p_event_id UUID, p_origin UUID)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_store es
    JOIN __SCHEMA__.wh_event_store cp ON cp.stream_id = es.stream_id
    WHERE es.event_id = p_event_id
      AND cp.event_id <> es.event_id
      AND cp.origin_service_id = p_origin
      AND cp.origin_commit_sequence IS NOT NULL
      AND cp.event_type = es.event_type
      AND __SCHEMA__._wh_composite_child_key(cp.event_id) = __SCHEMA__._wh_composite_child_key(es.event_id));
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_origin_child_twin_held(UUID, UUID) IS
'1552 (#3242): whether the event''s stream holds a positioned event of p_origin, other than it, that is the same composite child by structure: the same composite prefix and ordinal field (_wh_composite_child_key) and the same type.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Whether the rest of p_event_id's composite is settled: no other legacy child under its prefix is held from p_origin
-- without a position and unexcluded, unless it is itself the same child as a positioned copy of the origin's. Placement by
-- correspondence places a composite's children only when they correspond exactly, so once the rest is placed the copy a
-- duplicate stands beside is the one it duplicates; while a sibling waits, a null gap could pair it with another child's
-- copy. One primary-key range probe under the prefix, and the twin probe per unsettled sibling.
SELECT __SCHEMA__.drop_all_overloads('_wh_composite_children_settled');
-- <docs>resilience/legacy-composite-children#a-duplicate-is-recognized-by-structure</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.Structure.cs:AChildBesideTheOriginsCopyOfTheSameChild_IsADuplicateByStructure_ForTheReportTheRuleAndTheCleanupAlikeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.Structure.cs:APlacementUnderAComposite_MakesItsDuplicateDueAtOnce_AndTheRuleExcludesItOnTheNextAnswerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_composite_children_settled(p_event_id UUID, p_origin UUID)
RETURNS BOOLEAN AS $$
  SELECT NOT EXISTS (
    SELECT 1
    FROM (SELECT left(replace(p_event_id::text, '-', ''), 20) AS p) c
    JOIN __SCHEMA__.wh_event_store s
      ON s.event_id BETWEEN (c.p || '000000000000')::uuid AND (c.p || 'ffffffffffff')::uuid
    WHERE s.event_id <> p_event_id
      AND s.origin_service_id = p_origin
      AND s.origin_commit_sequence IS NULL
      AND COALESCE(s.flags, 0) & 256 = 0
      AND __SCHEMA__._wh_legacy_child_id(s.event_id)
      AND NOT __SCHEMA__._wh_origin_child_twin_held(s.event_id, p_origin));
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_composite_children_settled(UUID, UUID) IS
'1552 (#3242): whether no other legacy child of the event''s composite is held from p_origin without a position and unexcluded, unless it is itself a structural duplicate: the guard under which a structural duplicate is a duplicate.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── _wh_origin_copy_held: last word 1400, copied whole; 1552 adds the structural proof ──
-- Whether p_event_id's stream holds the origin's copy of it: a positioned event of p_origin, other than it, of the same
-- type and with the same body (#2818); or (1552, #3242) p_event_id is a legacy composite child, its stream holds the
-- origin's positioned copy of the same child by structure, and the rest of its composite is settled. Written once; the
-- rule, the cleanup's selection, the identification and the 1531 escalation correction call it (OriginCopyPredicateGuardTests).
-- One read of the event and its stream, as before: the bodies and the structure are compared over the same rows.
SELECT __SCHEMA__.drop_all_overloads('_wh_origin_copy_held');
-- <docs>resilience/legacy-composite-children#one-predicate</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_AChildWhoseStreamHoldsTheOriginsCopy_IsEligible_AndAnyOtherWaitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:TheRule_ExcludesAtItsBound_ExactlyWhatTheCleanupSelectsNowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.Structure.cs:AChildBesideTheOriginsCopyOfTheSameChild_IsADuplicateByStructure_ForTheReportTheRuleAndTheCleanupAlikeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WithNoOriginCopyInItsStream_WaitsForAnOperatorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_origin_copy_held(p_event_id UUID, p_origin UUID)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_store es
    JOIN __SCHEMA__.wh_event_store cp ON cp.stream_id = es.stream_id
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    LEFT JOIN __SCHEMA__.wh_event_body cb ON cb.event_id = cp.event_id
    WHERE es.event_id = p_event_id
      AND cp.event_id <> es.event_id
      AND cp.origin_service_id = p_origin
      AND cp.origin_commit_sequence IS NOT NULL
      AND cp.event_type = es.event_type
      AND (cb.event_data = eb.event_data
           -- 1552 (#3242): the same child by structure, its body as the receiver rendered it, its composite otherwise settled.
           OR (__SCHEMA__._wh_composite_child_key(cp.event_id) = __SCHEMA__._wh_composite_child_key(es.event_id)
               AND __SCHEMA__._wh_legacy_child_id(es.event_id)
               AND __SCHEMA__._wh_composite_children_settled(es.event_id, p_origin))));
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_origin_copy_held(UUID, UUID) IS
'1400 (#3184): whether the event''s stream holds the origin''s copy of it: a positioned event of p_origin, other than it, of the same type and body. The #2818 predicate, written once: the rule (wh_origin_position_resolve_unknown), the cleanup''s selection (wh_integrity_exclusion_select bit 8) and the identification (wh_legacy_composite_children) call it. 1552 (#3242): or the event is a legacy composite child whose stream holds the origin''s positioned copy of the same child by structure (_wh_origin_child_twin_held), with the rest of its composite settled (_wh_composite_children_settled), whatever its body.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- A statement trigger on the rows an exclusion or a placement records: the other children of each composite touched that
-- are held without a position, unexcluded and waiting on an unknown answer become due at once (recorded_at -infinity), and
-- the walks of their origins wake (park, lap pause and cursor cleared), so the next fill cycle asks them under its budget.
SELECT __SCHEMA__.drop_all_overloads('_wh_composite_children_due');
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

DROP TRIGGER IF EXISTS trg_integrity_exclusions_composite_children_due ON __SCHEMA__.wh_integrity_exclusions;
CREATE TRIGGER trg_integrity_exclusions_composite_children_due
  AFTER INSERT ON __SCHEMA__.wh_integrity_exclusions
  REFERENCING NEW TABLE AS touched_rows
  FOR EACH STATEMENT
  EXECUTE FUNCTION __SCHEMA__._wh_composite_children_due();

DROP TRIGGER IF EXISTS trg_placed_child_composite_children_due ON __SCHEMA__.wh_placed_child_origin_ids;
CREATE TRIGGER trg_placed_child_composite_children_due
  AFTER INSERT ON __SCHEMA__.wh_placed_child_origin_ids
  REFERENCING NEW TABLE AS touched_rows
  FOR EACH STATEMENT
  EXECUTE FUNCTION __SCHEMA__._wh_composite_children_due();

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The backfill, once (README rule 6): a deployment that already gave up on such duplicates asks them again at once, with
-- their composites' waiting children, so the rule judges each by the new predicate on its next answer.
DO $$
DECLARE
  v_due INTEGER;
BEGIN
  IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'legacy_duplicates_by_structure_asked_again') THEN
    RETURN;
  END IF;
  WITH twinned AS (
    SELECT DISTINCT left(replace(u.event_id::text, '-', ''), 20) AS p
    FROM __SCHEMA__.wh_origin_position_unknown u
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.event_id AND es.origin_service_id = u.origin_service_id
    WHERE es.origin_commit_sequence IS NULL
      AND COALESCE(es.flags, 0) & 256 = 0
      AND __SCHEMA__._wh_legacy_child_id(es.event_id)
      AND __SCHEMA__._wh_origin_child_twin_held(es.event_id, u.origin_service_id)
  ),
  due AS (
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = '-infinity'::timestamptz
    FROM twinned c
    WHERE u.event_id BETWEEN (c.p || '000000000000')::uuid AND (c.p || 'ffffffffffff')::uuid
      AND u.recorded_at > '-infinity'::timestamptz
      AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                  WHERE es.event_id = u.event_id AND es.origin_service_id = u.origin_service_id
                    AND es.origin_commit_sequence IS NULL AND COALESCE(es.flags, 0) & 256 = 0)
    RETURNING u.origin_service_id
  ),
  woken AS (
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET parked_lo = NULL, parked_hi = NULL, parked_count = NULL, next_lap_at = NULL,
        after_created_at = NULL, after_event_id = NULL
    WHERE w.origin_service_id IN (SELECT d.origin_service_id FROM due d)
    RETURNING 1
  )
  SELECT count(*)::int INTO v_due FROM due;

  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('legacy_duplicates_by_structure_asked_again', v_due::text, 'integer',
          '1552 (#3242): how many unknown-answered legacy composite children beside the origin''s copy of the same child, with their composites'' waiting children, were made due at once, once.',
          NOW(), 'migration 1552')
  ON CONFLICT (setting_key) DO NOTHING;
END;
$$;
