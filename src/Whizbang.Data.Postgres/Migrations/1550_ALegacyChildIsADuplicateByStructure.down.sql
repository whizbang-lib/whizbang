-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1550_ALegacyChildIsADuplicateByStructure.sql (#3242): restores 1400's _wh_origin_copy_held verbatim,
-- drops the two triggers, _wh_composite_children_due, _wh_composite_children_settled and _wh_origin_child_twin_held, and
-- removes the backfill's marker. Exclusions the rule made by structure stay, reversible through the exclusion path; the rows
-- the backfill made due are asked as they come due.
-- Objects: _wh_origin_copy_held, _wh_origin_child_twin_held, _wh_composite_children_settled, _wh_composite_children_due,
--          trg_integrity_exclusions_composite_children_due, trg_placed_child_composite_children_due

DROP TRIGGER IF EXISTS trg_integrity_exclusions_composite_children_due ON __SCHEMA__.wh_integrity_exclusions;
DROP TRIGGER IF EXISTS trg_placed_child_composite_children_due ON __SCHEMA__.wh_placed_child_origin_ids;
SELECT __SCHEMA__.drop_all_overloads('_wh_composite_children_due');

-- Whether p_event_id's stream holds the origin's copy of it: a positioned event of p_origin, other than it, of the same
-- type and with the same body (#2818). Written once; the rule, the cleanup's selection and the identification call it
-- (OriginCopyPredicateGuardTests). One primary-key probe of the event and one stream-index probe of its stream.
SELECT __SCHEMA__.drop_all_overloads('_wh_origin_copy_held');
-- <docs>resilience/legacy-composite-children#one-predicate</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_AChildWhoseStreamHoldsTheOriginsCopy_IsEligible_AndAnyOtherWaitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:TheRule_ExcludesAtItsBound_ExactlyWhatTheCleanupSelectsNowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WithNoOriginCopyInItsStream_WaitsForAnOperatorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_origin_copy_held(p_event_id UUID, p_origin UUID)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_store es
    JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    JOIN __SCHEMA__.wh_event_store cp ON cp.stream_id = es.stream_id
    JOIN __SCHEMA__.wh_event_body cb ON cb.event_id = cp.event_id
    WHERE es.event_id = p_event_id
      AND cp.event_id <> es.event_id
      AND cp.origin_service_id = p_origin
      AND cp.origin_commit_sequence IS NOT NULL
      AND cp.event_type = es.event_type
      AND cb.event_data = eb.event_data);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_origin_copy_held(UUID, UUID) IS
'1400 (#3184): whether the event''s stream holds the origin''s copy of it: a positioned event of p_origin, other than it, of the same type and body. The #2818 predicate, written once: the rule (wh_origin_position_resolve_unknown), the cleanup''s selection (wh_integrity_exclusion_select bit 8) and the identification (wh_legacy_composite_children) call it.';

SELECT __SCHEMA__.drop_all_overloads('_wh_composite_children_settled');
SELECT __SCHEMA__.drop_all_overloads('_wh_origin_child_twin_held');
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'legacy_duplicates_by_structure_asked_again';
