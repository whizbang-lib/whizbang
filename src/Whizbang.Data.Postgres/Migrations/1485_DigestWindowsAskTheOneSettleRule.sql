-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration 1485: Fold digest windows, settled-max, placement, and placed-child helpers onto wh_unsettled_from / wh_arrived_unsettled (#3195)
-- Date: 2026-12-18
-- Purpose: Eliminates duplicated inline settle-instant and arrival-comparison logic across 12 functions by routing
--          every caller through __SCHEMA__.wh_unsettled_from and __SCHEMA__.wh_arrived_unsettled while keeping all
--          SQL plans inlined and STABLE (#3158 follow-up #3195).
-- Changes:
--   1. integrity_settled_max: uses wh_unsettled_from + wh_arrived_unsettled.
--   2. _wh_placed_child_corrections & _wh_placed_child_epoch_corrections: compare es.created_at via wh_arrived_unsettled.
--   3. compute_type_digests_epoch & compute_type_digests_epoch_window: use wh_unsettled_from + wh_arrived_unsettled.
--   4. wh_compute_stream_digests_window[_streams|_archived|_archived_streams]: use wh_unsettled_from + wh_arrived_unsettled.
--   5. wh_verified_placement_place_subset & wh_verified_placement_place_window: use wh_unsettled_from + wh_arrived_unsettled.
--   6. wh_unsequenced_received_type_digests: uses wh_arrived_unsettled(es.created_at, NOW() - p_settle) on the DB clock.
-- Reversal: reversible (1485_DigestWindowsAskTheOneSettleRule.down.sql restores the prior 12 function definitions).
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_placed_child_corrections');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_ThatNamesTheOriginsId_RecordsIt_AndEveryWindowedFoldFoldsTheOriginsIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AnExcludedPurgedArchivedOrRepositionedChild_StopsBeingCorrected_WithNothingToUndoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:TheFold_IsAFunctionOfTheRows_NotOfHowOftenTheCorrectionIsReadOrRecordedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildRefoldChainSqlTests.cs:ADrainWriteIntoASealedEpoch_WritesNothingMore_AndReadsTheRecordAFixedNumberOfTimes_EmptyOrPopulatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/UnsettledEpochGuardTests.cs:NoSqlFunction_DecidesAnArrivalsSettlednessInline_OutsideTheOneRuleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_placed_child_corrections(
  p_lane            UUID,
  p_since           BIGINT,        -- inclusive
  p_until           BIGINT,        -- exclusive
  p_types           TEXT[],
  p_settled_before  TIMESTAMPTZ,
  p_streams         UUID[]
) RETURNS TABLE (c_tenant TEXT, c_type TEXT, c_stream UUID, c_l0 BIGINT, c_l1 BIGINT, c_l2 BIGINT, c_l3 BIGINT)
LANGUAGE sql STABLE
AS $$
  SELECT COALESCE(es.scope ->> 't', ''), es.event_type, es.stream_id,
         bit_xor(__SCHEMA__._wh_digest_lane(p.event_id, 0) # __SCHEMA__._wh_digest_lane(p.origin_event_id, 0)),
         bit_xor(__SCHEMA__._wh_digest_lane(p.event_id, 1) # __SCHEMA__._wh_digest_lane(p.origin_event_id, 1)),
         bit_xor(__SCHEMA__._wh_digest_lane(p.event_id, 2) # __SCHEMA__._wh_digest_lane(p.origin_event_id, 2)),
         bit_xor(__SCHEMA__._wh_digest_lane(p.event_id, 3) # __SCHEMA__._wh_digest_lane(p.origin_event_id, 3))
  FROM __SCHEMA__.wh_placed_child_origin_ids p
  JOIN __SCHEMA__.wh_event_store es ON es.event_id = p.event_id
  WHERE p.origin_service_id = p_lane
    AND p.origin_commit_sequence >= p_since AND p.origin_commit_sequence < p_until
    AND es.origin_service_id = p_lane
    AND es.origin_commit_sequence = p.origin_commit_sequence
    AND es.supersede_key IS NULL
    AND es.supersede_slot_at IS NULL
    AND __DIGEST_ELIGIBLE_V2__(es)
    AND (p_types IS NULL OR es.event_type = ANY(p_types))
    AND (p_settled_before IS NULL OR NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, p_settled_before))
    AND (p_streams IS NULL OR es.stream_id = ANY(p_streams))
  GROUP BY 1, 2, 3
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_placed_child_corrections(UUID, BIGINT, BIGINT, TEXT[], TIMESTAMPTZ, UUID[]) IS
'Internal (1192, #2991, #3195): the one reader of wh_placed_child_origin_ids. Uses wh_arrived_unsettled when p_settled_before is provided.';

SELECT __SCHEMA__.drop_all_overloads('_wh_placed_child_epoch_corrections');
-- <docs>resilience/stream-integrity#a-placed-child-archived-after-its-placement</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildArchivedAfterPlacement_IsStillKnown_AndEveryEpochRefoldedAfterTheCutFoldsTheOriginsIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildRefoldChainSqlTests.cs:ADrainWriteIntoASealedEpoch_WritesNothingMore_AndReadsTheRecordAFixedNumberOfTimes_EmptyOrPopulatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/UnsettledEpochGuardTests.cs:NoSqlFunction_DecidesAnArrivalsSettlednessInline_OutsideTheOneRuleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_placed_child_epoch_corrections(
  p_lane            UUID,
  p_since           BIGINT,        -- inclusive
  p_until           BIGINT,        -- exclusive
  p_types           TEXT[],
  p_settled_before  TIMESTAMPTZ,
  p_live            BOOLEAN
) RETURNS TABLE (c_tenant TEXT, c_type TEXT, c_epoch BIGINT, c_l0 BIGINT, c_l1 BIGINT)
LANGUAGE sql STABLE
AS $$
  SELECT COALESCE(es.scope ->> 't', p.scope_tenant), COALESCE(es.event_type, p.event_type),
         __SCHEMA__.wh_epoch_of(p.origin_commit_sequence, __SCHEMA__._wh_epoch_width(p_lane)),
         bit_xor(__SCHEMA__._wh_digest_lane(p.event_id, 0) # __SCHEMA__._wh_digest_lane(p.origin_event_id, 0)),
         bit_xor(__SCHEMA__._wh_digest_lane(p.event_id, 1) # __SCHEMA__._wh_digest_lane(p.origin_event_id, 1))
  FROM __SCHEMA__.wh_placed_child_origin_ids p
  LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = p.event_id
  WHERE p.origin_service_id = p_lane
    AND p.origin_commit_sequence >= p_since AND p.origin_commit_sequence < p_until
    AND CASE
          WHEN es.event_id IS NULL THEN
            p.event_type IS NOT NULL
            AND (p_types IS NULL OR p.event_type = ANY(p_types))
            AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_exclusions x WHERE x.event_id = p.event_id)
          ELSE
            p_live
            AND es.origin_service_id = p_lane
            AND es.origin_commit_sequence = p.origin_commit_sequence
            AND es.supersede_key IS NULL
            AND es.supersede_slot_at IS NULL
            AND __DIGEST_ELIGIBLE_V2__(es)
            AND (p_types IS NULL OR es.event_type = ANY(p_types))
            AND (p_settled_before IS NULL OR NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, p_settled_before))
        END
  GROUP BY 1, 2, 3
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_placed_child_epoch_corrections(UUID, BIGINT, BIGINT, TEXT[], TIMESTAMPTZ, BOOLEAN) IS
'Internal (1240, #3035, 1442, #3195): reads wh_placed_child_origin_ids per epoch, using wh_arrived_unsettled when p_settled_before is provided.';

-- <docs>resilience/stream-integrity#windowed-manifests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryWindowSqlTests.cs:ASettledHead_ReachesHistoryOnlyAnArchiveHolds_AndTheWindowCountsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryWindowSqlTests.cs:ASettledHead_StopsBelowAnUnsettledEventOfTheLane_EvenWhenArchivedHistorySitsAboveItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryWindowSqlTests.cs:ARemovedRowWithNoRecordedPositions_IsNeverVouchedForAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ThreeServiceTwoOriginsTests.cs:AnOriginThatArchivedEveryStreamItHolds_IsSealedPastTheHistoryItAnnouncedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsettledEpochAgreementTests.cs:DigestWindowsAndSettledMax_AgreeWithTheOneRule_OnExactBoundary_AndKeepInlinedPlansAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.integrity_settled_max(
  p_origin_lane    UUID,          -- NULL = the local lane
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS BIGINT
LANGUAGE plpgsql STABLE
AS $$
DECLARE
  v_settled   TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
  v_max       BIGINT;
  v_removed   BIGINT;
  v_unsettled BIGINT;
BEGIN
  IF p_origin_lane IS NULL THEN
    SELECT MAX(es.commit_sequence) INTO v_max
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id IS NULL
      AND es.commit_sequence IS NOT NULL
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled);
  ELSE
    SELECT MAX(es.origin_commit_sequence) INTO v_max
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id = p_origin_lane
      AND es.origin_commit_sequence IS NOT NULL
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled);
  END IF;

  SELECT MAX(r.removed_through) INTO v_removed
  FROM __SCHEMA__.wh_digest_epoch_removed r
  WHERE r.origin_service_id = COALESCE(p_origin_lane, __EMPTY_UUID__::uuid)
    AND r.epoch_id >= 0
    AND r.removed_count > 0;
  IF v_removed IS NULL OR v_removed <= COALESCE(v_max, -1) THEN
    RETURN v_max;
  END IF;
  IF p_origin_lane IS NULL THEN
    SELECT MIN(es.commit_sequence) INTO v_unsettled
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id IS NULL
      AND es.commit_sequence > COALESCE(v_max, -1)
      AND es.commit_sequence <= v_removed
      AND __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled);
  ELSE
    SELECT MIN(es.origin_commit_sequence) INTO v_unsettled
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id = p_origin_lane
      AND es.origin_commit_sequence > COALESCE(v_max, -1)
      AND es.origin_commit_sequence <= v_removed
      AND __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled);
  END IF;
  RETURN CASE WHEN v_unsettled IS NULL THEN v_removed ELSE GREATEST(v_max, v_unsettled - 1) END;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.integrity_settled_max IS
'Settled maximum sequence for a lane (1090, #3195): computed via wh_unsettled_from and wh_arrived_unsettled.';

-- <docs>resilience/stream-integrity#a-placed-child-archived-after-its-placement</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildArchivedInAnOpenEpoch_IsReadUnderTheOriginsId_ByTheOpenWindowAndTheWindowedFoldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildArchivedAfterPlacement_IsStillKnown_AndEveryEpochRefoldedAfterTheCutFoldsTheOriginsIdAsync</tests>
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_ThatNamesTheOriginsId_RecordsIt_AndEveryWindowedFoldFoldsTheOriginsIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_FromAnOriginThatNamesNoId_RecordsNothing_AndFoldsAsBeforeAsync</tests>
-- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync</tests>
-- <docs>resilience/stream-integrity#unstamped-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochServedTypeDigestSqlTests.cs:LocalLane_AnUnstampedRow_IsLeftOutOfTheOpenWindowUntilItIsStampedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochServedTypeDigestSqlTests.cs:ReceivedLane_ARowWithNoOriginSequence_StillFoldsInTheOpenWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochServedTypeDigestSqlTests.cs:EpochComposition_EqualsTheFullFold_AcrossClosedAndOpenRangesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditDigestLaneSqlTests.cs:Reconciliation_AuditTraffic_OriginAndSubscriberAnswerTheSameAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:TypeAnswer_IsTheSameBeforeAndAfterACut_SealedOrOpenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingCountsTheKeySqlTests.cs:Reap_DeletesOlderCopies_AndLeavesTheDigestTheSealsAndTheGenerationAsTheyWereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsettledEpochAgreementTests.cs:DigestWindowsAndSettledMax_AgreeWithTheOneRule_OnExactBoundary_AndKeepInlinedPlansAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.compute_type_digests_epoch(
  p_origin_lane    UUID,          -- NULL = the local lane (this service's own emissions)
  p_event_types    TEXT[],        -- NULL = all types
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS TABLE (tenant TEXT, event_type TEXT, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER)
LANGUAGE plpgsql STABLE
AS $$
DECLARE
  c_zero CONSTANT UUID := __EMPTY_UUID__;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_lane      UUID := COALESCE(p_origin_lane, c_zero);
  v_frontier  BIGINT := -1;
  v_width     BIGINT;
  v_open_from BIGINT := 0;
  v_types     TEXT[];
  v_settled   TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
BEGIN
  IF p_event_types IS NOT NULL THEN
    SELECT array_agg(__SCHEMA__.normalize_event_type(t)) INTO v_types
    FROM unnest(p_event_types) AS t;
  END IF;

  SELECT f.closed_through_epoch, f.epoch_width INTO v_frontier, v_width
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = v_lane;

  IF v_width IS NULL OR v_frontier < 0 THEN
    v_frontier := -1;
    v_open_from := 0;
  ELSE
    v_open_from := __SCHEMA__.wh_epoch_start(v_frontier + 1, v_width);
  END IF;

  RETURN QUERY
  WITH sealed AS (
    SELECT de.scope_tenant AS b_tenant, de.event_type AS b_type,
           bit_xor(de.digest_lo) AS lo, bit_xor(de.digest_hi) AS hi,
           SUM(de.event_count)::bigint AS cnt
    FROM __SCHEMA__.wh_digest_epochs de
    WHERE de.origin_service_id = v_lane
      AND de.epoch_id <= v_frontier
      AND (v_types IS NULL OR de.event_type = ANY(v_types))
    GROUP BY 1, 2
  ),
  open_fold AS (
    SELECT COALESCE(es.scope ->> 't', '') AS b_tenant, CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS b_type,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0)) AS lo,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1)) AS hi,
           COUNT(*)::bigint AS cnt
    FROM __SCHEMA__.wh_event_store es
    WHERE ((p_origin_lane IS NULL AND es.origin_service_id IS NULL)
           OR es.origin_service_id = p_origin_lane)
      AND (CASE WHEN p_origin_lane IS NULL
                THEN COALESCE(es.supersede_slot_at, es.commit_sequence) IS NOT NULL
                     AND COALESCE(es.supersede_slot_at, es.commit_sequence) >= v_open_from
                ELSE COALESCE(es.supersede_slot_at, es.origin_commit_sequence) IS NULL
                     OR COALESCE(es.supersede_slot_at, es.origin_commit_sequence) >= v_open_from
           END)
      AND (v_types IS NULL OR CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
    GROUP BY 1, 2
  ),
  open_removed AS (
    SELECT r.scope_tenant AS b_tenant, r.event_type AS b_type,
           bit_xor(r.removed_lo) AS lo, bit_xor(r.removed_hi) AS hi, SUM(r.removed_count)::bigint AS cnt
    FROM __SCHEMA__.wh_digest_epoch_removed r
    WHERE r.origin_service_id = v_lane
      AND (r.epoch_id > v_frontier OR r.epoch_id = -1)
      AND (v_types IS NULL OR r.event_type = ANY(v_types))
    GROUP BY 1, 2
  ),
  placed_sealed AS (
    SELECT v.b_tenant, v.b_type, v.b_lo AS lo, v.b_hi AS hi, -v.b_cnt AS cnt
    FROM __SCHEMA__._wh_verified_placed(v_lane, 0, v_frontier, v_width, v_types, v_settled) v
    WHERE p_origin_lane IS NOT NULL
  ),
  placed_children AS (
    SELECT c.c_tenant AS b_tenant, c.c_type AS b_type, c.c_l0 AS lo, c.c_l1 AS hi, 0::bigint AS cnt
    FROM __SCHEMA__._wh_placed_child_epoch_corrections(p_origin_lane, v_open_from, 9223372036854775807, v_types,
                                                        v_settled, true) c
  )
  SELECT u.b_tenant, u.b_type, bit_xor(u.lo), bit_xor(u.hi), SUM(u.cnt)::int
  FROM (SELECT * FROM sealed UNION ALL SELECT * FROM open_fold UNION ALL SELECT * FROM open_removed
        UNION ALL SELECT * FROM placed_sealed UNION ALL SELECT * FROM placed_children) u
  GROUP BY 1, 2
  ORDER BY 1, 2;
END;
$$;

-- <docs>resilience/stream-integrity#a-placed-child-archived-after-its-placement</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildArchivedInAnOpenEpoch_IsReadUnderTheOriginsId_ByTheOpenWindowAndTheWindowedFoldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildArchivedAfterPlacement_IsStillKnown_AndEveryEpochRefoldedAfterTheCutFoldsTheOriginsIdAsync</tests>
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_ThatNamesTheOriginsId_RecordsIt_AndEveryWindowedFoldFoldsTheOriginsIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_FromAnOriginThatNamesNoId_RecordsNothing_AndFoldsAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_IntoASealedEpoch_RefoldsItUnderTheOriginsId_AtCommitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:TheFold_IsAFunctionOfTheRows_NotOfHowOftenTheCorrectionIsReadOrRecordedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyChildPlacementE2ETests.cs:TheNullGapShape_WithAnExcludedDuplicateChild_FoldsTheOriginsIds_AndTheSealPassesThemAsync</tests>
-- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:AnOpenEpoch_CountsItsPlacedEvent_OnlyInAWindowThatHoldsTheEpochWholeAsync</tests>
-- <docs>resilience/stream-integrity#windowed-manifests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WindowedDigestLaneReadTests.cs:TypeDigestWindow_ReadsTheWindow_NotTheLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditDigestLaneSqlTests.cs:Reconciliation_AuditTraffic_OriginAndSubscriberAnswerTheSameAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>fundamentals/events/superseding-events#the-digest-counts-the-key</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingCountsTheKeySqlTests.cs:Reap_DeletesOlderCopies_AndLeavesTheDigestTheSealsAndTheGenerationAsTheyWereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeDigestWindowOverSealedEpochsReadTests.cs:AnAlignedWindowOverSealedEpochs_ReadsNoEventsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeDigestWindowOverSealedEpochsReadTests.cs:AnUnalignedWindowOverSealedEpochs_ReadsOnlyItsFringesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryWindowSqlTests.cs:AWindowThatEndsInsideWhatACutRemovedFromAnEpoch_DoesNotCountItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ThreeServiceArchivedHistoryTests.cs:AConsumerThatArchivedItsCopyBeforeSealing_AgreesWithTheOrigin_AndIsNotSentItAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsettledEpochAgreementTests.cs:DigestWindowsAndSettledMax_AgreeWithTheOneRule_OnExactBoundary_AndKeepInlinedPlansAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.compute_type_digests_epoch_window(
  p_origin_lane    UUID,          -- NULL = the local lane
  p_event_types    TEXT[],        -- NULL = all types
  p_since          BIGINT,        -- inclusive
  p_until          BIGINT,        -- exclusive, pre-clamped at the settled max
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS TABLE (tenant TEXT, event_type TEXT, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER)
LANGUAGE plpgsql STABLE
AS $$
DECLARE
  c_zero CONSTANT UUID := __EMPTY_UUID__;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_lane     UUID := COALESCE(p_origin_lane, c_zero);
  v_frontier BIGINT := -1;
  v_width    BIGINT;
  v_e_lo     BIGINT;
  v_e_hi     BIGINT;
  v_types    TEXT[];
  v_settled  TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
  v_r1_lo    BIGINT;
  v_r1_hi    BIGINT;
  v_r2_lo    BIGINT;
  v_r2_hi    BIGINT;
  v_pwidth   BIGINT;
  v_open     BIGINT;
BEGIN
  IF p_event_types IS NOT NULL THEN
    SELECT array_agg(__SCHEMA__.normalize_event_type(t)) INTO v_types
    FROM unnest(p_event_types) AS t;
  END IF;

  SELECT f.closed_through_epoch, f.epoch_width INTO v_frontier, v_width
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = v_lane;

  IF v_width IS NULL OR v_frontier < 0 THEN
    v_e_lo := 0;
    v_e_hi := -1;
  ELSE
    v_e_lo := __SCHEMA__.wh_epoch_of(p_since + v_width - 1, v_width);
    v_e_hi := LEAST(__SCHEMA__.wh_epoch_of(p_until, v_width) - 1, v_frontier);
  END IF;

  IF v_e_lo > v_e_hi THEN
    v_r1_lo := p_since;
    v_r1_hi := p_until;
    v_r2_lo := p_until;
    v_r2_hi := p_until;
  ELSE
    v_r1_lo := p_since;
    v_r1_hi := GREATEST(p_since, __SCHEMA__.wh_epoch_start(v_e_lo, v_width));
    v_r2_lo := LEAST(p_until, __SCHEMA__.wh_epoch_start(v_e_hi + 1, v_width));
    v_r2_hi := p_until;
  END IF;

  v_pwidth := __SCHEMA__._wh_epoch_width(v_lane);
  v_open := CASE WHEN v_width IS NULL OR v_frontier < 0 THEN 0 ELSE v_frontier + 1 END;

  RETURN QUERY
  WITH sealed AS (
    SELECT de.scope_tenant AS b_tenant, de.event_type AS b_type,
           bit_xor(de.digest_lo) AS lo, bit_xor(de.digest_hi) AS hi,
           SUM(de.event_count)::bigint AS cnt
    FROM __SCHEMA__.wh_digest_epochs de
    WHERE de.origin_service_id = v_lane
      AND de.epoch_id BETWEEN v_e_lo AND v_e_hi
      AND (v_types IS NULL OR de.event_type = ANY(v_types))
    GROUP BY 1, 2
  ),
  removed AS (
    SELECT r.scope_tenant AS b_tenant, r.event_type AS b_type,
           bit_xor(r.removed_lo # COALESCE(cc.lo, 0)) AS lo, bit_xor(r.removed_hi # COALESCE(cc.hi, 0)) AS hi,
           SUM(r.removed_count)::bigint AS cnt
    FROM __SCHEMA__.wh_digest_epoch_removed r
    LEFT JOIN LATERAL (
      SELECT bit_xor(c.c_l0) AS lo, bit_xor(c.c_l1) AS hi
      FROM __SCHEMA__._wh_placed_child_epoch_corrections(v_lane, __SCHEMA__.wh_epoch_start(r.epoch_id, v_pwidth), __SCHEMA__.wh_epoch_start(r.epoch_id + 1, v_pwidth),
                                                          ARRAY[r.event_type], NULL, false) c
      WHERE c.c_tenant = r.scope_tenant AND c.c_type = r.event_type
    ) cc ON true
    WHERE r.origin_service_id = v_lane
      AND r.epoch_id >= 0
      AND NOT (r.epoch_id BETWEEN v_e_lo AND v_e_hi)
      AND r.removed_from >= p_since
      AND r.removed_through < p_until
      AND r.removed_count > 0
      AND (v_types IS NULL OR r.event_type = ANY(v_types))
    GROUP BY 1, 2
  ),
  live_ranges AS (
    SELECT r.lo, r.hi FROM (VALUES (v_r1_lo, v_r1_hi), (v_r2_lo, v_r2_hi)) AS r(lo, hi) WHERE r.lo < r.hi
  ),
  lane AS (
    SELECT x.*
    FROM live_ranges rg
    CROSS JOIN LATERAL (
      SELECT es.*, es.commit_sequence AS lane_seq
      FROM __SCHEMA__.wh_event_store es
      WHERE p_origin_lane IS NULL AND es.origin_service_id IS NULL
        AND es.commit_sequence >= rg.lo AND es.commit_sequence < rg.hi
        AND es.supersede_slot_at IS NULL
      UNION ALL
      SELECT es.*, es.origin_commit_sequence AS lane_seq
      FROM __SCHEMA__.wh_event_store es
      WHERE p_origin_lane IS NOT NULL AND es.origin_service_id = p_origin_lane
        AND es.origin_commit_sequence >= rg.lo AND es.origin_commit_sequence < rg.hi
        AND es.supersede_slot_at IS NULL
      UNION ALL
      SELECT es.*, es.supersede_slot_at AS lane_seq
      FROM __SCHEMA__.wh_event_store es
      WHERE ((p_origin_lane IS NULL AND es.origin_service_id IS NULL) OR es.origin_service_id = p_origin_lane)
        AND es.supersede_slot_at >= rg.lo AND es.supersede_slot_at < rg.hi
    ) x
  ),
  live_fold AS (
    SELECT COALESCE(l.scope ->> 't', '') AS b_tenant, CASE WHEN l.supersede_key IS NULL THEN l.event_type ELSE COALESCE(l.supersede_slot_type, l.event_type) END AS b_type,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN l.supersede_key IS NULL THEN l.event_id ELSE __SCHEMA__._wh_slot_id(l.stream_id, COALESCE(l.supersede_group, l.event_type), l.supersede_key) END, 0)) AS lo,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN l.supersede_key IS NULL THEN l.event_id ELSE __SCHEMA__._wh_slot_id(l.stream_id, COALESCE(l.supersede_group, l.event_type), l.supersede_key) END, 1)) AS hi,
           COUNT(*)::bigint AS cnt
    FROM lane l
    WHERE l.lane_seq IS NOT NULL
      AND l.lane_seq >= p_since AND l.lane_seq < p_until
      AND (v_e_lo > v_e_hi
           OR l.lane_seq < __SCHEMA__.wh_epoch_start(v_e_lo, v_width)
           OR l.lane_seq >= __SCHEMA__.wh_epoch_start(v_e_hi + 1, v_width))
      AND (v_types IS NULL OR CASE WHEN l.supersede_key IS NULL THEN l.event_type ELSE COALESCE(l.supersede_slot_type, l.event_type) END = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(l)
      AND (l.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(l.event_id, l.stream_id, COALESCE(l.supersede_group, l.event_type), l.supersede_key, l.origin_service_id, l.origin_commit_sequence, l.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(l.created_at, v_settled)
    GROUP BY 1, 2
  ),
  placed AS (
    SELECT v.b_tenant, v.b_type, v.b_lo AS lo, v.b_hi AS hi, v.b_cnt AS cnt
    FROM __SCHEMA__._wh_verified_placed(v_lane, GREATEST(__SCHEMA__.wh_epoch_of(p_since + v_pwidth - 1, v_pwidth), v_open),
                                         __SCHEMA__.wh_epoch_of(p_until, v_pwidth) - 1, v_pwidth, v_types, v_settled) v
    WHERE p_origin_lane IS NOT NULL
  ),
  placed_children AS (
    SELECT c.c_tenant AS b_tenant, c.c_type AS b_type, c.c_l0 AS lo, c.c_l1 AS hi, 0::bigint AS cnt
    FROM live_ranges rg
    CROSS JOIN LATERAL __SCHEMA__._wh_placed_child_corrections(p_origin_lane, rg.lo, rg.hi, v_types, v_settled, NULL) c
  )
  SELECT u.b_tenant, u.b_type, bit_xor(u.lo), bit_xor(u.hi), SUM(u.cnt)::int
  FROM (SELECT * FROM sealed UNION ALL SELECT * FROM live_fold UNION ALL SELECT * FROM removed
        UNION ALL SELECT * FROM placed UNION ALL SELECT * FROM placed_children) u
  GROUP BY 1, 2
  ORDER BY 1, 2;
END;
$$;

-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_ThatNamesTheOriginsId_RecordsIt_AndEveryWindowedFoldFoldsTheOriginsIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_FromAnOriginThatNamesNoId_RecordsNothing_AndFoldsAsBeforeAsync</tests>
-- <docs>resilience/stream-integrity#windowed-manifests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WindowedDigestTypeIndexTests.cs:TypeFilteredWindow_ReadsThroughAnIndexConditionOnTheType_UnderAGenericPlanAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WindowedDigestTypeIndexTests.cs:TheRead_PlansEachCallAgainstItsOwnWindow_WhateverTheCallersPlanModeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WindowedDigestLaneReadTests.cs:ManifestStreamWindow_ReadsTheWindow_NotTheLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochWindowedDigestSqlTests.cs:StreamWindow_OnlyEventsInsideTheWindowContributeAsync</tests>
-- <docs>fundamentals/events/superseding-events#the-digest-counts-the-key</docs>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compute_stream_digests_window(
  p_origin_lane    UUID,          -- NULL = the local lane
  p_event_types    TEXT[],        -- NULL = all types
  p_since          BIGINT,        -- inclusive
  p_until          BIGINT,        -- exclusive, pre-clamped at the settled max
  p_resume_after   UUID,          -- page start: only streams above this id (NULL = from the first)
  p_max_streams    INTEGER,       -- whole streams on this page
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS TABLE (tenant TEXT, event_type TEXT, stream_id UUID, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER,
                id_lo BIGINT, id_hi BIGINT)
LANGUAGE plpgsql STABLE
SET plan_cache_mode = force_custom_plan
AS $$
DECLARE
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_types   TEXT[];
  v_settled TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
BEGIN
  IF p_event_types IS NOT NULL THEN
    SELECT array_agg(DISTINCT __SCHEMA__.normalize_event_type(t)) INTO v_types
    FROM unnest(p_event_types) AS t;
  END IF;

  RETURN QUERY
  WITH win AS (
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS w_event, es.stream_id AS w_stream, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS w_type,
           COALESCE(es.scope ->> 't', '') AS w_tenant
    FROM __SCHEMA__.wh_event_store es
    WHERE p_origin_lane IS NULL AND es.origin_service_id IS NULL
      AND es.commit_sequence >= p_since AND es.commit_sequence < p_until
      AND es.supersede_slot_at IS NULL
      AND (v_types IS NULL OR es.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
      AND (p_resume_after IS NULL OR es.stream_id > p_resume_after)
    UNION ALL
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, es.stream_id, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text, COALESCE(es.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_store es
    WHERE p_origin_lane IS NOT NULL AND es.origin_service_id = p_origin_lane
      AND es.origin_commit_sequence >= p_since AND es.origin_commit_sequence < p_until
      AND es.supersede_slot_at IS NULL
      AND (v_types IS NULL OR es.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
      AND (p_resume_after IS NULL OR es.stream_id > p_resume_after)
    UNION ALL
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, es.stream_id, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text, COALESCE(es.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_store es
    WHERE ((p_origin_lane IS NULL AND es.origin_service_id IS NULL) OR es.origin_service_id = p_origin_lane)
      AND es.supersede_slot_at >= p_since AND es.supersede_slot_at < p_until
      AND (v_types IS NULL OR COALESCE(es.supersede_slot_type, es.event_type) = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
      AND (p_resume_after IS NULL OR es.stream_id > p_resume_after)
  ),
  last_picked AS (
    SELECT p.w_stream
    FROM (SELECT DISTINCT w.w_stream FROM win w ORDER BY w.w_stream LIMIT p_max_streams) p
    ORDER BY p.w_stream DESC
    LIMIT 1
  )
  SELECT x.t, x.ty, x.s, bit_xor(x.l0), bit_xor(x.l1), SUM(x.n)::int, bit_xor(x.l2), bit_xor(x.l3)
  FROM (
    SELECT w.w_tenant AS t, w.w_type AS ty, w.w_stream AS s,
           __SCHEMA__._wh_digest_lane(w.w_event, 0) AS l0, __SCHEMA__._wh_digest_lane(w.w_event, 1) AS l1,
           __SCHEMA__._wh_digest_lane(w.w_event, 2) AS l2, __SCHEMA__._wh_digest_lane(w.w_event, 3) AS l3, 1 AS n
    FROM win w
    WHERE w.w_stream <= (SELECT lp.w_stream FROM last_picked lp)
    UNION ALL
    SELECT c.c_tenant, c.c_type, c.c_stream, c.c_l0, c.c_l1, c.c_l2, c.c_l3, 0
    FROM __SCHEMA__._wh_placed_child_corrections(p_origin_lane, p_since, p_until, v_types, v_settled, NULL) c
    WHERE c.c_stream <= (SELECT lp.w_stream FROM last_picked lp)
      AND (p_resume_after IS NULL OR c.c_stream > p_resume_after)
  ) x
  GROUP BY 1, 2, 3
  ORDER BY 3, 1, 2;
END;
$$;

SELECT __SCHEMA__.drop_all_overloads('wh_compute_stream_digests_window_streams');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_ThatNamesTheOriginsId_RecordsIt_AndEveryWindowedFoldFoldsTheOriginsIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_FromAnOriginThatNamesNoId_RecordsNothing_AndFoldsAsBeforeAsync</tests>
-- <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:TheByStreamWindowFold_EqualsThePagedFoldForTheAskedStreams_AndNamesNoOtherAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compute_stream_digests_window_streams(
  p_origin_lane    UUID,          -- NULL = the local lane
  p_event_types    TEXT[],        -- NULL = all types
  p_since          BIGINT,        -- inclusive
  p_until          BIGINT,        -- exclusive, pre-clamped at the settled max
  p_streams        UUID[],        -- 924 (#2815): only these streams, unpaged
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS TABLE (tenant TEXT, event_type TEXT, stream_id UUID, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER,
                id_lo BIGINT, id_hi BIGINT)
LANGUAGE plpgsql STABLE
SET plan_cache_mode = force_custom_plan
AS $$
DECLARE
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_types   TEXT[];
  v_settled TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
BEGIN
  IF p_event_types IS NOT NULL THEN
    SELECT array_agg(DISTINCT __SCHEMA__.normalize_event_type(t)) INTO v_types
    FROM unnest(p_event_types) AS t;
  END IF;

  RETURN QUERY
  WITH win AS (
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS w_event, es.stream_id AS w_stream, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS w_type,
           COALESCE(es.scope ->> 't', '') AS w_tenant
    FROM __SCHEMA__.wh_event_store es
    WHERE p_origin_lane IS NULL AND es.origin_service_id IS NULL
      AND es.commit_sequence >= p_since AND es.commit_sequence < p_until
      AND es.supersede_slot_at IS NULL
      AND (v_types IS NULL OR es.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
      AND es.stream_id = ANY(COALESCE(p_streams, ARRAY[]::UUID[]))
    UNION ALL
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, es.stream_id, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text, COALESCE(es.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_store es
    WHERE p_origin_lane IS NOT NULL AND es.origin_service_id = p_origin_lane
      AND es.origin_commit_sequence >= p_since AND es.origin_commit_sequence < p_until
      AND es.supersede_slot_at IS NULL
      AND (v_types IS NULL OR es.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
      AND es.stream_id = ANY(COALESCE(p_streams, ARRAY[]::UUID[]))
    UNION ALL
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, es.stream_id, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text, COALESCE(es.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_store es
    WHERE ((p_origin_lane IS NULL AND es.origin_service_id IS NULL) OR es.origin_service_id = p_origin_lane)
      AND es.supersede_slot_at >= p_since AND es.supersede_slot_at < p_until
      AND (v_types IS NULL OR COALESCE(es.supersede_slot_type, es.event_type) = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
      AND es.stream_id = ANY(COALESCE(p_streams, ARRAY[]::UUID[]))
  )
  SELECT x.t, x.ty, x.s, bit_xor(x.l0), bit_xor(x.l1), SUM(x.n)::int, bit_xor(x.l2), bit_xor(x.l3)
  FROM (
    SELECT w.w_tenant AS t, w.w_type AS ty, w.w_stream AS s,
           __SCHEMA__._wh_digest_lane(w.w_event, 0) AS l0, __SCHEMA__._wh_digest_lane(w.w_event, 1) AS l1,
           __SCHEMA__._wh_digest_lane(w.w_event, 2) AS l2, __SCHEMA__._wh_digest_lane(w.w_event, 3) AS l3, 1 AS n
    FROM win w
    UNION ALL
    SELECT c.c_tenant, c.c_type, c.c_stream, c.c_l0, c.c_l1, c.c_l2, c.c_l3, 0
    FROM __SCHEMA__._wh_placed_child_corrections(p_origin_lane, p_since, p_until, v_types, v_settled,
                                                  COALESCE(p_streams, ARRAY[]::UUID[])) c
  ) x
  GROUP BY 1, 2, 3
  ORDER BY 3, 1, 2;
END;
$$;

-- <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_AStreamPurgedWithItsPositionsKept_IsCountedInTheWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_AnObjectArchiveWhoseCarriedDetailRolledOff_IsStillCountedByItsIndexedPositionsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergencePurgedBeforeReceiptTests.cs:AnEventTheOriginPurgedBeforeTheConsumerReceivedIt_IsRecorded_AndNotAskedForEveryCycleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compute_stream_digests_window_archived(
  p_origin_lane    UUID,          -- must be NULL: only this service's own lane has an archive to count
  p_event_types    TEXT[],        -- NULL = all types
  p_since          BIGINT,        -- inclusive
  p_until          BIGINT,        -- exclusive, pre-clamped at the settled max
  p_resume_after   UUID,          -- page start: only streams above this id (NULL = from the first)
  p_max_streams    INTEGER,       -- whole streams on this page
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS TABLE (tenant TEXT, event_type TEXT, stream_id UUID, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER,
                id_lo BIGINT, id_hi BIGINT)
LANGUAGE plpgsql STABLE
SET plan_cache_mode = force_custom_plan
AS $$
DECLARE
  v_types   TEXT[];
  v_settled TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
BEGIN
  IF p_origin_lane IS NOT NULL THEN
    RETURN;
  END IF;
  IF p_event_types IS NOT NULL THEN
    SELECT array_agg(DISTINCT __SCHEMA__.normalize_event_type(t)) INTO v_types
    FROM unnest(p_event_types) AS t;
  END IF;

  RETURN QUERY
  WITH win AS (
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS w_event, es.stream_id AS w_stream, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS w_type,
           COALESCE(es.scope ->> 't', '') AS w_tenant
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id IS NULL
      AND es.commit_sequence >= p_since AND es.commit_sequence < p_until
      AND es.supersede_slot_at IS NULL
      AND (v_types IS NULL OR es.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
      AND (p_resume_after IS NULL OR es.stream_id > p_resume_after)
    UNION ALL
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, es.stream_id, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text, COALESCE(es.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id IS NULL
      AND es.supersede_slot_at >= p_since AND es.supersede_slot_at < p_until
      AND (v_types IS NULL OR COALESCE(es.supersede_slot_type, es.event_type) = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
      AND (p_resume_after IS NULL OR es.stream_id > p_resume_after)
    UNION ALL
    SELECT a.event_id, a.stream_id, a.event_type::text, COALESCE(a.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_archive a
    WHERE a.origin_service_id IS NULL
      AND a.commit_sequence >= p_since AND a.commit_sequence < p_until
      AND (v_types IS NULL OR a.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(a)
      AND NOT __SCHEMA__.wh_arrived_unsettled(a.created_at, v_settled)
      AND (p_resume_after IS NULL OR a.stream_id > p_resume_after)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive x
                      WHERE x.stream_id = a.stream_id AND COALESCE(x.flags, 0) & 128 <> 0)
    UNION ALL
    SELECT p.event_id, p.stream_id, p.event_type, COALESCE(p.tenant_scope, '')
    FROM (SELECT ix.*, NULL::integer AS flags FROM __SCHEMA__.wh_archived_event_positions ix) p
    WHERE p.commit_sequence >= p_since AND p.commit_sequence < p_until
      AND (v_types IS NULL OR p.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(p)
      AND (p_resume_after IS NULL OR p.stream_id > p_resume_after)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive x WHERE x.stream_id = p.stream_id)
      AND (SELECT COUNT(*) FROM __SCHEMA__.wh_archived_event_positions q
           WHERE q.stream_id = p.stream_id AND q.event_type = p.event_type
             AND COALESCE(q.tenant_scope, '') = COALESCE(p.tenant_scope, ''))
          = (SELECT COALESCE(SUM(CASE
                     WHEN d.carried_count IS NOT NULL THEN d.carried_count
                     WHEN d.carried_at IS NOT NULL THEN d.event_count - (
                       SELECT COUNT(*) FROM __SCHEMA__.wh_event_store es
                       WHERE es.stream_id = d.stream_id AND es.origin_service_id IS NULL
                         AND COALESCE(es.scope ->> 't', '') = d.scope_tenant
                         AND (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END) = d.event_type
                         AND __DIGEST_ELIGIBLE_V2__(es)
                         AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version)))
                   END), 0)
             FROM __SCHEMA__.wh_stream_digests d
             WHERE d.origin_service_id = __EMPTY_UUID__::uuid AND d.stream_id = p.stream_id
               AND d.event_type = p.event_type AND d.scope_tenant = COALESCE(p.tenant_scope, ''))
    UNION ALL
    SELECT pp.event_id, pp.stream_id, pp.event_type, COALESCE(pp.tenant_scope, '')
    FROM (SELECT px.*, NULL::integer AS flags FROM __SCHEMA__.wh_purged_event_positions px) pp
    WHERE pp.commit_sequence >= p_since AND pp.commit_sequence < p_until
      AND (v_types IS NULL OR pp.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(pp)
      AND (p_resume_after IS NULL OR pp.stream_id > p_resume_after)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive x WHERE x.stream_id = pp.stream_id)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_archived_event_positions x WHERE x.stream_id = pp.stream_id)
      AND (SELECT COUNT(*) FROM __SCHEMA__.wh_purged_event_positions q
           WHERE q.stream_id = pp.stream_id AND q.event_type = pp.event_type
             AND COALESCE(q.tenant_scope, '') = COALESCE(pp.tenant_scope, ''))
          = (SELECT COALESCE(SUM(CASE
                     WHEN d.carried_count IS NOT NULL THEN d.carried_count
                     WHEN d.carried_at IS NOT NULL THEN d.event_count - (
                       SELECT COUNT(*) FROM __SCHEMA__.wh_event_store es
                       WHERE es.stream_id = d.stream_id AND es.origin_service_id IS NULL
                         AND COALESCE(es.scope ->> 't', '') = d.scope_tenant
                         AND (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END) = d.event_type
                         AND __DIGEST_ELIGIBLE_V2__(es)
                         AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version)))
                   END), 0)
             FROM __SCHEMA__.wh_stream_digests d
             WHERE d.origin_service_id = __EMPTY_UUID__::uuid AND d.stream_id = pp.stream_id
               AND d.event_type = pp.event_type AND d.scope_tenant = COALESCE(pp.tenant_scope, ''))
  ),
  last_picked AS (
    SELECT pk.w_stream
    FROM (SELECT DISTINCT w.w_stream FROM win w ORDER BY w.w_stream LIMIT p_max_streams) pk
    ORDER BY pk.w_stream DESC
    LIMIT 1
  )
  SELECT w.w_tenant, w.w_type, w.w_stream,
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 0)),
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 1)),
         COUNT(*)::int,
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 2)),
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 3))
  FROM win w
  WHERE w.w_stream <= (SELECT lp.w_stream FROM last_picked lp)
  GROUP BY 1, 2, 3
  ORDER BY 3, 1, 2;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_compute_stream_digests_window_archived(UUID, TEXT[], BIGINT, BIGINT, UUID, INTEGER, TIMESTAMPTZ, INTEGER) IS
'1221 (#3034), 1256 (#3037), 1257 (#3052), #3195: windowed archived stream fold asking wh_unsettled_from and wh_arrived_unsettled.';

-- <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_ANamedAskCountingArchivedHistory_CountsTheNamedStreamsAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergencePurgedBeforeReceiptTests.cs:AnEventTheOriginPurgedBeforeTheConsumerReceivedIt_IsRecorded_AndNotAskedForEveryCycleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compute_stream_digests_window_archived_streams(
  p_event_types    TEXT[],        -- NULL = all types
  p_since          BIGINT,        -- inclusive
  p_until          BIGINT,        -- exclusive, pre-clamped at the settled max
  p_streams        UUID[],        -- only these streams, unpaged (924's rule)
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS TABLE (tenant TEXT, event_type TEXT, stream_id UUID, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER,
                id_lo BIGINT, id_hi BIGINT)
LANGUAGE plpgsql STABLE
SET plan_cache_mode = force_custom_plan
AS $$
DECLARE
  v_types   TEXT[];
  v_settled TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
BEGIN
  IF p_event_types IS NOT NULL THEN
    SELECT array_agg(DISTINCT __SCHEMA__.normalize_event_type(t)) INTO v_types
    FROM unnest(p_event_types) AS t;
  END IF;

  RETURN QUERY
  WITH win AS (
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS w_event, es.stream_id AS w_stream, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS w_type,
           COALESCE(es.scope ->> 't', '') AS w_tenant
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id IS NULL
      AND es.commit_sequence >= p_since AND es.commit_sequence < p_until
      AND es.supersede_slot_at IS NULL
      AND (v_types IS NULL OR es.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
      AND es.stream_id = ANY(p_streams)
    UNION ALL
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, es.stream_id, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text, COALESCE(es.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id IS NULL
      AND es.supersede_slot_at >= p_since AND es.supersede_slot_at < p_until
      AND (v_types IS NULL OR COALESCE(es.supersede_slot_type, es.event_type) = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
      AND es.stream_id = ANY(p_streams)
    UNION ALL
    SELECT a.event_id, a.stream_id, a.event_type::text, COALESCE(a.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_archive a
    WHERE a.origin_service_id IS NULL
      AND a.commit_sequence >= p_since AND a.commit_sequence < p_until
      AND (v_types IS NULL OR a.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(a)
      AND NOT __SCHEMA__.wh_arrived_unsettled(a.created_at, v_settled)
      AND a.stream_id = ANY(p_streams)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive x
                      WHERE x.stream_id = a.stream_id AND COALESCE(x.flags, 0) & 128 <> 0)
    UNION ALL
    SELECT p.event_id, p.stream_id, p.event_type, COALESCE(p.tenant_scope, '')
    FROM (SELECT ix.*, NULL::integer AS flags FROM __SCHEMA__.wh_archived_event_positions ix) p
    WHERE p.commit_sequence >= p_since AND p.commit_sequence < p_until
      AND (v_types IS NULL OR p.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(p)
      AND p.stream_id = ANY(p_streams)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive x WHERE x.stream_id = p.stream_id)
      AND (SELECT COUNT(*) FROM __SCHEMA__.wh_archived_event_positions q
           WHERE q.stream_id = p.stream_id AND q.event_type = p.event_type
             AND COALESCE(q.tenant_scope, '') = COALESCE(p.tenant_scope, ''))
          = (SELECT COALESCE(SUM(CASE
                     WHEN d.carried_count IS NOT NULL THEN d.carried_count
                     WHEN d.carried_at IS NOT NULL THEN d.event_count - (
                       SELECT COUNT(*) FROM __SCHEMA__.wh_event_store es
                       WHERE es.stream_id = d.stream_id AND es.origin_service_id IS NULL
                         AND COALESCE(es.scope ->> 't', '') = d.scope_tenant
                         AND (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END) = d.event_type
                         AND __DIGEST_ELIGIBLE_V2__(es)
                         AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version)))
                   END), 0)
             FROM __SCHEMA__.wh_stream_digests d
             WHERE d.origin_service_id = __EMPTY_UUID__::uuid AND d.stream_id = p.stream_id
               AND d.event_type = p.event_type AND d.scope_tenant = COALESCE(p.tenant_scope, ''))
    UNION ALL
    SELECT pp.event_id, pp.stream_id, pp.event_type, COALESCE(pp.tenant_scope, '')
    FROM (SELECT px.*, NULL::integer AS flags FROM __SCHEMA__.wh_purged_event_positions px) pp
    WHERE pp.commit_sequence >= p_since AND pp.commit_sequence < p_until
      AND (v_types IS NULL OR pp.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(pp)
      AND pp.stream_id = ANY(p_streams)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive x WHERE x.stream_id = pp.stream_id)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_archived_event_positions x WHERE x.stream_id = pp.stream_id)
      AND (SELECT COUNT(*) FROM __SCHEMA__.wh_purged_event_positions q
           WHERE q.stream_id = pp.stream_id AND q.event_type = pp.event_type
             AND COALESCE(q.tenant_scope, '') = COALESCE(pp.tenant_scope, ''))
          = (SELECT COALESCE(SUM(CASE
                     WHEN d.carried_count IS NOT NULL THEN d.carried_count
                     WHEN d.carried_at IS NOT NULL THEN d.event_count - (
                       SELECT COUNT(*) FROM __SCHEMA__.wh_event_store es
                       WHERE es.stream_id = d.stream_id AND es.origin_service_id IS NULL
                         AND COALESCE(es.scope ->> 't', '') = d.scope_tenant
                         AND (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END) = d.event_type
                         AND __DIGEST_ELIGIBLE_V2__(es)
                         AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version)))
                   END), 0)
             FROM __SCHEMA__.wh_stream_digests d
             WHERE d.origin_service_id = __EMPTY_UUID__::uuid AND d.stream_id = pp.stream_id
               AND d.event_type = pp.event_type AND d.scope_tenant = COALESCE(pp.tenant_scope, ''))
  )
  SELECT w.w_tenant, w.w_type, w.w_stream,
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 0)),
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 1)),
         COUNT(*)::int,
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 2)),
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 3))
  FROM win w
  GROUP BY 1, 2, 3
  ORDER BY 3, 1, 2;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_compute_stream_digests_window_archived_streams(TEXT[], BIGINT, BIGINT, UUID[], TIMESTAMPTZ, INTEGER) IS
'1259 (#3034, #3052), #3195: named archived stream fold asking wh_unsettled_from and wh_arrived_unsettled.';

SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_place_subset');
-- <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_TheOneHeldEventTheDifferenceNames_IsPlacedInTheEpoch_AndTheOthersStayHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_AllButOneHeldEvent_IsPlacedByTheOneItLeavesOutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_NoSubsetTheDifferenceNames_PlacesNothing_AndRecordsWhyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_ADigestMatchOfAnotherSize_IsRejected_AndPlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_MoreCandidatesThanTheCap_PlacesNothing_AndRecordsWhyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_AWindowWiderThanOneEpoch_PlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_OverCap_PlacesUnambiguousTotalOrChronologicalPrefix_By128BitDigestProofAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceHeldSealTests.cs:ASealHeldInsideASealedEpoch_WithHeldEventsSpreadAcrossEpochsAndOverSubsetCap_PlacesThemAndAdvancesTheSealAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_place_subset(
  p_origin           UUID,
  p_since            BIGINT,
  p_until            BIGINT,
  p_tenants          TEXT[],
  p_types            TEXT[],
  p_lo               BIGINT[],
  p_hi               BIGINT[],
  p_counts           INTEGER[],
  p_unknown_answers  INTEGER,
  p_settle_seconds   INTEGER,
  p_max_candidates   INTEGER,
  p_max_combinations INTEGER,
  p_now              TIMESTAMPTZ
) RETURNS TABLE (scope_tenant TEXT, event_type TEXT, outcome TEXT, placed INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_reason CONSTANT TEXT :=
    'held without its origin''s position, which the origin answered unknown to the bound: the one subset of the bucket''s '
    'held events whose size and digest are the epoch''s difference, and the epoch''s fold here with it placed equals the '
    'origin''s digest of the epoch (#3071, #3075)';
  v_width         BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_settled       TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
  v_one           BOOLEAN := p_since >= 0 AND p_since = __SCHEMA__.wh_epoch_start(__SCHEMA__.wh_epoch_of(p_since, v_width), v_width) AND p_until = p_since + v_width;
  v_bucket        RECORD;
  v_ids           UUID[];
  v_los           BIGINT[];
  v_his           BIGINT[];
  v_mine_lo       BIGINT;
  v_mine_hi       BIGINT;
  v_mine_n        INTEGER;
  v_deficit       INTEGER;
  v_target_lo     BIGINT;
  v_target_hi     BIGINT;
  v_outcome       TEXT;
  v_picks         INTEGER[];
  v_placed        INTEGER;
  v_total_n       INTEGER;
  v_total_lo      BIGINT;
  v_total_hi      BIGINT;
  v_match_streams UUID[];
  v_oldest_ids    UUID[];
  v_oldest_lo     BIGINT;
  v_oldest_hi     BIGINT;
  v_oldest_n      INTEGER;
  v_newest_ids    UUID[];
  v_newest_lo     BIGINT;
  v_newest_hi     BIGINT;
  v_newest_n      INTEGER;
  v_oldest_ok     BOOLEAN;
  v_newest_ok     BOOLEAN;
BEGIN
  FOR v_bucket IN
    SELECT COALESCE(m.te, '') AS te, m.ty, m.lo, m.hi, m.n
    FROM unnest(p_tenants, p_types, p_lo, p_hi, p_counts) AS m(te, ty, lo, hi, n)
  LOOP
    v_placed := 0;
    v_ids := ARRAY[]::UUID[];
    IF NOT v_one THEN
      v_outcome := 'not-one-epoch';
    ELSE
      SELECT COALESCE(bit_xor(w.digest_lo), 0), COALESCE(bit_xor(w.digest_hi), 0), COALESCE(SUM(w.event_count), 0)::int
      INTO v_mine_lo, v_mine_hi, v_mine_n
      FROM __SCHEMA__.compute_type_digests_epoch_window(p_origin, ARRAY[v_bucket.ty], p_since, p_until, p_now, p_settle_seconds) w
      WHERE w.tenant = v_bucket.te AND w.event_type = v_bucket.ty;

      SELECT COALESCE(array_agg(x.event_id ORDER BY x.event_id), ARRAY[]::UUID[]),
             COALESCE(array_agg(__SCHEMA__._wh_digest_lane(x.event_id, 0) ORDER BY x.event_id), ARRAY[]::BIGINT[]),
             COALESCE(array_agg(__SCHEMA__._wh_digest_lane(x.event_id, 1) ORDER BY x.event_id), ARRAY[]::BIGINT[])
      INTO v_ids, v_los, v_his
      FROM (
        SELECT es.event_id
        FROM __SCHEMA__.wh_event_store es
        JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
        WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
          AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
          AND __DIGEST_ELIGIBLE_V2__(es)
          AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
          AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
          AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
        ORDER BY es.event_id
        LIMIT GREATEST(p_max_candidates, 0) + 1
      ) x;

      v_deficit := v_bucket.n - v_mine_n;
      IF v_deficit <= 0 THEN
        v_outcome := 'no-deficit';
      ELSE
        v_target_lo := v_bucket.lo # v_mine_lo;
        v_target_hi := v_bucket.hi # v_mine_hi;
        IF cardinality(v_ids) > p_max_candidates THEN
          v_outcome := 'candidates-over-cap';
        ELSE
          SELECT r.outcome, r.picks INTO v_outcome, v_picks
          FROM __SCHEMA__._wh_held_subset_match(v_los, v_his, v_target_lo, v_target_hi, v_deficit, p_max_combinations) r;
          IF v_outcome = 'none' THEN
            v_outcome := 'no-match';
          ELSIF v_outcome = 'one' THEN
            v_outcome := 'placed';
            v_ids := ARRAY(SELECT v_ids[p] FROM unnest(v_picks) AS p);
          END IF;
        END IF;

        -- 1476 (#3201): when combinatorial search is past a cap, test deterministic 128-bit digest-verified subsets in O(N).
        IF v_outcome IN ('candidates-over-cap', 'subset-size-over-cap', 'combinations-over-cap') THEN
          SELECT COUNT(*)::int,
                 COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)), 0),
                 COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)), 0)
          INTO v_total_n, v_total_lo, v_total_hi
          FROM __SCHEMA__.wh_event_store es
          JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
          WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
            AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
            AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
            AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
            AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id);

          IF v_total_n = v_deficit AND v_total_lo = v_target_lo AND v_total_hi = v_target_hi THEN
            SELECT COALESCE(array_agg(es.event_id ORDER BY es.event_id), ARRAY[]::UUID[])
            INTO v_ids
            FROM __SCHEMA__.wh_event_store es
            JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
            WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
              AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
              AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
              AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
              AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id);
            v_outcome := 'placed';
          ELSE
            SELECT COALESCE(array_agg(s.stream_id ORDER BY s.stream_id), ARRAY[]::UUID[])
            INTO v_match_streams
            FROM (
              SELECT es.stream_id
              FROM __SCHEMA__.wh_event_store es
              JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
              WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
                AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
                AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
                AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
                AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
              GROUP BY es.stream_id
              HAVING COUNT(*) >= 2 AND COUNT(*) = v_deficit
                 AND bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)) = v_target_lo
                 AND bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)) = v_target_hi
            ) s;

            IF cardinality(v_match_streams) = 1 THEN
              SELECT COALESCE(array_agg(es.event_id ORDER BY es.event_id), ARRAY[]::UUID[])
              INTO v_ids
              FROM __SCHEMA__.wh_event_store es
              JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
              WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
                AND es.stream_id = v_match_streams[1]
                AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
                AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
                AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
                AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id);
              v_outcome := 'placed';
            ELSE
              SELECT COALESCE(array_agg(o.event_id ORDER BY o.event_id), ARRAY[]::UUID[]),
                     COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(o.event_id, 0)), 0),
                     COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(o.event_id, 1)), 0),
                     COUNT(*)::int
              INTO v_oldest_ids, v_oldest_lo, v_oldest_hi, v_oldest_n
              FROM (
                SELECT es.event_id
                FROM __SCHEMA__.wh_event_store es
                JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
                WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
                  AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
                  AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
                  AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
                  AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
                ORDER BY es.created_at ASC, es.event_id ASC
                LIMIT v_deficit
              ) o;

              SELECT COALESCE(array_agg(n.event_id ORDER BY n.event_id), ARRAY[]::UUID[]),
                     COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(n.event_id, 0)), 0),
                     COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(n.event_id, 1)), 0),
                     COUNT(*)::int
              INTO v_newest_ids, v_newest_lo, v_newest_hi, v_newest_n
              FROM (
                SELECT es.event_id
                FROM __SCHEMA__.wh_event_store es
                JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
                WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
                  AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
                  AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
                  AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
                  AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
                ORDER BY es.created_at DESC, es.event_id DESC
                LIMIT v_deficit
              ) n;

              v_oldest_ok := v_oldest_n = v_deficit AND v_oldest_lo = v_target_lo AND v_oldest_hi = v_target_hi;
              v_newest_ok := v_newest_n = v_deficit AND v_newest_lo = v_target_lo AND v_newest_hi = v_target_hi;
              IF v_oldest_ok AND (NOT v_newest_ok OR v_oldest_ids = v_newest_ids) THEN
                v_ids := v_oldest_ids;
                v_outcome := 'placed';
              ELSIF v_newest_ok AND NOT v_oldest_ok THEN
                v_ids := v_newest_ids;
                v_outcome := 'placed';
              END IF;
            END IF;
          END IF;
        END IF;
      END IF;
    END IF;

    IF v_outcome = 'placed' THEN
      WITH done AS (
        INSERT INTO __SCHEMA__.wh_verified_placements
          (event_id, origin_service_id, stream_id, scope_tenant, event_type, epoch_id, epoch_width, received_at, reason, verified_at)
        SELECT es.event_id, p_origin, es.stream_id, COALESCE(es.scope ->> 't', ''), es.event_type, __SCHEMA__.wh_epoch_of(p_since, v_width), v_width,
               es.created_at, c_reason, p_now
        FROM __SCHEMA__.wh_event_store es
        WHERE es.event_id = ANY(v_ids)
        ORDER BY es.event_id
        ON CONFLICT (event_id) DO NOTHING
        RETURNING event_id, scope_tenant, event_type
      ),
      left_held AS (
        INSERT INTO __SCHEMA__.wh_unsequenced_digest_changes
          (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
        SELECT p_origin, d.scope_tenant, d.event_type, __SCHEMA__._wh_digest_lane(d.event_id, 0),
               __SCHEMA__._wh_digest_lane(d.event_id, 1), -1
        FROM done d
        RETURNING 1
      )
      SELECT COUNT(*)::int INTO v_placed FROM left_held;
      IF v_placed > 0 THEN
        PERFORM __SCHEMA__._wh_touch_sealed_epochs(ARRAY[p_origin], ARRAY[p_since]);
      END IF;
    END IF;

    IF v_one THEN
      INSERT INTO __SCHEMA__.wh_verified_placement_subset_outcomes AS o
        (origin_service_id, scope_tenant, event_type, epoch_id, outcome, candidates, recorded_at)
      VALUES (p_origin, v_bucket.te, v_bucket.ty, __SCHEMA__.wh_epoch_of(p_since, v_width), v_outcome, COALESCE(cardinality(v_ids), 0), p_now)
      ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
        outcome = EXCLUDED.outcome, candidates = EXCLUDED.candidates, recorded_at = EXCLUDED.recorded_at;
    END IF;

    scope_tenant := v_bucket.te;
    event_type := v_bucket.ty;
    outcome := v_outcome;
    placed := v_placed;
    RETURN NEXT;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_place_subset(UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], INTEGER, INTEGER, INTEGER, INTEGER, TIMESTAMPTZ) IS
'1476 (#3201), #3195: held-subset placement with deterministic O(N) 128-bit digest-verified checks using wh_unsettled_from and wh_arrived_unsettled.';

-- <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_HeldEventsCompletingOneEpoch_ArePlacedThere_AndTheWindowFoldsTheOriginsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_AWindowWiderThanOneEpoch_PlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_AnOriginDigestTheHeldEventsDoNotComplete_PlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_AHeldEventTheOriginMayStillPosition_PlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_ASecondHeldEventOfTheType_MakesTheWindowsProofTooSmall_AndPlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_ABucketNoEventIsHeldIn_PlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceScenarioTests.cs:Scenario_NeverSealsPastAnEventNobodySettledAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_place_window(
  p_origin          UUID,
  p_since           BIGINT,
  p_until           BIGINT,
  p_tenants         TEXT[],
  p_types           TEXT[],
  p_lo              BIGINT[],
  p_hi              BIGINT[],
  p_counts          INTEGER[],
  p_unknown_answers INTEGER,
  p_settle_seconds  INTEGER,
  p_now             TIMESTAMPTZ
) RETURNS INTEGER AS $$
DECLARE
  c_reason CONSTANT TEXT :=
    'held without its origin''s position, which the origin answered unknown to the bound: the audit window it completes is '
    'one epoch, and the epoch''s fold here with it placed equals the origin''s digest of the epoch (#3014)';
  v_width    BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_settled  TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
  v_bucket   RECORD;
  v_ids      UUID[] := ARRAY[]::UUID[];
  v_held     UUID[];
  v_lo       BIGINT;
  v_hi       BIGINT;
  v_n        INTEGER;
  v_open     INTEGER;
  v_mine_lo  BIGINT;
  v_mine_hi  BIGINT;
  v_mine_n   INTEGER;
  v_placed   INTEGER;
BEGIN
  IF p_since < 0 OR p_since <> __SCHEMA__.wh_epoch_start(__SCHEMA__.wh_epoch_of(p_since, v_width), v_width) OR p_until <> p_since + v_width OR COALESCE(cardinality(p_types), 0) = 0 THEN
    RETURN 0;
  END IF;

  FOR v_bucket IN
    SELECT COALESCE(m.te, '') AS te, m.ty, m.lo, m.hi, m.n
    FROM unnest(p_tenants, p_types, p_lo, p_hi, p_counts) AS m(te, ty, lo, hi, n)
  LOOP
    SELECT COALESCE(array_agg(es.event_id ORDER BY es.event_id), ARRAY[]::UUID[]),
           COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)), 0),
           COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)), 0),
           COUNT(*)::int,
           COUNT(*) FILTER (WHERE es.supersede_key IS NOT NULL OR COALESCE(u.answers, 0) < p_unknown_answers)::int
    INTO v_held, v_lo, v_hi, v_n, v_open
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
    WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
      AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id);
    IF v_n = 0 OR v_open > 0 THEN
      RETURN 0;
    END IF;

    SELECT COALESCE(bit_xor(w.digest_lo), 0), COALESCE(bit_xor(w.digest_hi), 0), COALESCE(SUM(w.event_count), 0)::int
    INTO v_mine_lo, v_mine_hi, v_mine_n
    FROM __SCHEMA__.compute_type_digests_epoch_window(p_origin, ARRAY[v_bucket.ty], p_since, p_until, p_now, p_settle_seconds) w
    WHERE w.tenant = v_bucket.te AND w.event_type = v_bucket.ty;
    IF NOT (v_mine_lo # v_lo = v_bucket.lo AND v_mine_hi # v_hi = v_bucket.hi AND v_mine_n + v_n = v_bucket.n) THEN
      RETURN 0;
    END IF;
    v_ids := v_ids || v_held;
  END LOOP;

  WITH placed AS (
    INSERT INTO __SCHEMA__.wh_verified_placements
      (event_id, origin_service_id, stream_id, scope_tenant, event_type, epoch_id, epoch_width, received_at, reason, verified_at)
    SELECT es.event_id, p_origin, es.stream_id, COALESCE(es.scope ->> 't', ''), es.event_type, __SCHEMA__.wh_epoch_of(p_since, v_width), v_width,
           es.created_at, c_reason, p_now
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_ids)
    ORDER BY es.event_id
    ON CONFLICT (event_id) DO NOTHING
    RETURNING event_id, scope_tenant, event_type
  ),
  left_held AS (
    INSERT INTO __SCHEMA__.wh_unsequenced_digest_changes
      (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
    SELECT p_origin, p.scope_tenant, p.event_type, __SCHEMA__._wh_digest_lane(p.event_id, 0),
           __SCHEMA__._wh_digest_lane(p.event_id, 1), -1
    FROM placed p
    RETURNING 1
  )
  SELECT COUNT(*)::int INTO v_placed FROM left_held;

  IF v_placed > 0 THEN
    PERFORM __SCHEMA__._wh_touch_sealed_epochs(ARRAY[p_origin], ARRAY[p_since]);
  END IF;
  RETURN v_placed;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_place_window(UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], INTEGER, INTEGER, TIMESTAMPTZ) IS
'1220 (#3014), 1442, #3195: places verified placement window using wh_unsettled_from and wh_arrived_unsettled.';

SELECT __SCHEMA__.drop_all_overloads('wh_unsequenced_received_type_digests');
-- <docs>resilience/stream-integrity#the-held-fold-is-maintained-as-rows-change</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedHeldFoldCostSqlTests.cs:ByType_UnderAGenericPlan_ReadsOnlyTheUnsettledRowsOfTheEventStore_NeverItsHistoryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedHeldFoldCostSqlTests.cs:EveryKindOfChange_LeavesTheAnswerEqualToAFoldOfTheRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedReceivedDigestSqlTests.cs:ByType_FoldsPerTenantAndType_AcrossStreamsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsettledEpochAgreementTests.cs:UnsequencedReceivedDigests_UsesTheOneArrivalRule_WithDatabaseClockAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unsequenced_received_type_digests(
  p_origin_service_id UUID,
  p_event_types TEXT[],
  p_settle INTERVAL
) RETURNS TABLE(scope_tenant TEXT, event_type TEXT, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_fold_batch CONSTANT INTEGER := 10000;
BEGIN
  PERFORM __SCHEMA__._wh_fold_unsequenced_digest_changes(p_origin_service_id, c_fold_batch);
  RETURN QUERY
  WITH parts AS (
    SELECT t.scope_tenant AS te, t.event_type AS ty, t.digest_lo AS lo, t.digest_hi AS hi, t.event_count AS n
    FROM __SCHEMA__.wh_unsequenced_digest_totals t
    WHERE t.origin_service_id = p_origin_service_id AND t.event_type = ANY(p_event_types)
    UNION ALL
    SELECT c.scope_tenant, c.event_type, c.digest_lo, c.digest_hi, c.event_count::bigint
    FROM __SCHEMA__.wh_unsequenced_digest_changes c
    WHERE c.origin_service_id = p_origin_service_id AND c.event_type = ANY(p_event_types)
    UNION ALL
    SELECT COALESCE(es.scope ->> 't', ''), es.event_type,
           __SCHEMA__._wh_digest_lane(es.event_id, 0), __SCHEMA__._wh_digest_lane(es.event_id, 1), -1::bigint
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id = p_origin_service_id
      AND es.origin_service_id IS NOT NULL
      AND es.origin_commit_sequence IS NULL
      AND __SCHEMA__.wh_arrived_unsettled(es.created_at, NOW() - p_settle)
      AND es.event_type = ANY(p_event_types)
      AND __DIGEST_ELIGIBLE_V2__(es)
  )
  SELECT p.te, p.ty, bit_xor(p.lo), bit_xor(p.hi), SUM(p.n)::int
  FROM parts p
  GROUP BY p.te, p.ty
  HAVING SUM(p.n) > 0
  ORDER BY p.te, p.ty;
END;
$$ LANGUAGE plpgsql;
