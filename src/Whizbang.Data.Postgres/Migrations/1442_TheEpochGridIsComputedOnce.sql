-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1442_TheEpochGridIsComputedOnce.sql
-- Date: 2026-12-16
-- Description: The digest epoch grid is computed by two functions, and every function that maps a position to its epoch
--              or an epoch to its first position asks them (#3157).
--
--              The grid (the epoch a position falls in is the position divided by the lane's width, and an epoch starts
--              at its number times the width) was written inline at 85 sites in 37 functions' latest
--              definitions, and again in C# (IntegrityEpochGrid), with nothing holding them to one answer:
--                wh_epoch_of     (new) the epoch a position falls in: p_position / p_width.
--                wh_epoch_start  (new) the first position of an epoch: p_epoch * p_width.
--                                Both are inlinable SQL functions (LANGUAGE sql, one expression, STABLE, no SET clause),
--                                so each caller's plan and each PL/pgSQL expression holds the arithmetic itself and
--                                nothing calls them at run time. IntegrityEpochGrid.EpochOf and EpochStart are the C#
--                                side, held to them by EpochGridAgreementTests; EpochGridGuardTests fails on the grid
--                                written inline in SQL or in C#.
--                every other function below: its latest definition copied whole, each X / width replaced by
--                                wh_epoch_of(X, width), each X * width by wh_epoch_start(X, width), and each
--                                X % width compared with 0 by X compared with the start of its own epoch.
--
--              What is computed is unchanged: the same arithmetic in the same types (BIGINT operands, as every width and
--              position is), and x % w = 0 exactly when x = (x / w) * w, for any sign, under truncating division.
--
--              Cost: none on any path. The functions are inlined (STABLE on purpose: an IMMUTABLE one with constant
--              arguments is called by the planner to fold it, which a first version of this migration measured: six calls
--              in one closure and re-check); EpochGridAgreementTests counts no call of either through the closure, the fold,
--              the re-check, the type reads and the seal reading. No index, table or write is added.
--
--              Rolling deploys: one definition of each function in the database for every instance; no signature changes.
--
--              Number 1442: 1440 to 1449 reserved for #3156 to #3159.
--
-- Reversal: reversible (the down file restores each function's last word below and drops the two functions)
-- Dependencies: 458 (wh_full_history_compare_start), 461 (wh_recompute_superseding_digests), 492
--               (wh_integrity_seal_reading), 592 (_wh_touch_sealed_epochs), 981 (_wh_cut_awaits_seal), 985
--               (_wh_integrity_move_origins), 988 (wh_recount_mixed_lane_keys), 990 (wh_apply_origin_places), 991
--               (wh_resolve_double_counted_slot), 1090 (_wh_carry_cut, _wh_place_carried_events), 1177
--               (_wh_forget_verified_placement, wh_verified_placement_candidates, wh_verified_placement_settle),
--               1220 (wh_verified_placement_place_window), 1240 (compute_type_digests_epoch,
--               compute_type_digests_epoch_window, _wh_placed_child_epoch_corrections), 1250
--               (_wh_refold_epochs_covering_types), 1252 (wh_retire_event_types), 1254
--               (wh_integrity_reattribute_origins), 1255 (_wh_uncarry_restored), 1285 (wh_adopt_redelivered_origin,
--               wh_reconcile_redelivered_bundle_by_first_hop, wh_reconcile_redelivered_bundle_counting_satisfied,
--               wh_reconcile_redelivered_bundles, wh_reconcile_redelivered_bundles_counting_satisfied), 1303
--               (_wh_note_local_rows_rewritten), 1311 (wh_verified_placement_place_subset), 1319
--               (wh_check_removed_row_group, wh_give_back_unreturned_removed), 1320 (wh_rebuild_removed_rows,
--               wh_record_removed_rebuild_lines), 1321 (_wh_uncarry_restored_by_bucket), 1329
--               (_wh_fold_digest_epoch), 1441 (wh_close_digest_epochs, _wh_read_epoch_buckets)
-- Objects: wh_epoch_of, wh_epoch_start, compute_type_digests_epoch, compute_type_digests_epoch_window,
--          wh_adopt_redelivered_origin, wh_apply_origin_places, _wh_carry_cut, wh_check_removed_row_group,
--          wh_close_digest_epochs, _wh_cut_awaits_seal, _wh_fold_digest_epoch, _wh_forget_verified_placement,
--          wh_full_history_compare_start, wh_give_back_unreturned_removed, _wh_integrity_move_origins,
--          wh_integrity_reattribute_origins, wh_integrity_seal_reading, _wh_note_local_rows_rewritten,
--          _wh_place_carried_events, _wh_placed_child_epoch_corrections, _wh_read_epoch_buckets,
--          wh_rebuild_removed_rows, wh_recompute_superseding_digests, wh_reconcile_redelivered_bundle_by_first_hop,
--          wh_reconcile_redelivered_bundle_counting_satisfied, wh_reconcile_redelivered_bundles,
--          wh_reconcile_redelivered_bundles_counting_satisfied, wh_record_removed_rebuild_lines,
--          wh_recount_mixed_lane_keys, _wh_refold_epochs_covering_types, wh_resolve_double_counted_slot,
--          wh_retire_event_types, _wh_touch_sealed_epochs, _wh_uncarry_restored, _wh_uncarry_restored_by_bucket,
--          wh_verified_placement_candidates, wh_verified_placement_place_subset,
--          wh_verified_placement_place_window, wh_verified_placement_settle
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ── wh_epoch_of (new): the epoch a position falls in ──
-- <docs>resilience/stream-integrity#a-window-over-cut-history-follows-the-epochs</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochGridAgreementTests.cs:TheGrid_InSqlAndInCSharp_AgreesOverGeneratedPositionsAndWidthsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochGridAgreementTests.cs:TheGridFunctions_AreInlined_NeverCalledByTheEpochPathsAsync</tests>
-- STABLE, not IMMUTABLE, on purpose: the planner calls an IMMUTABLE function whose arguments are all constants (as
-- PL/pgSQL's first plans of a statement bind its variables) to fold it, reading the function's SQL anew each time; a
-- STABLE one is always inlined, and its arithmetic then folds with no call. Keep it LANGUAGE sql, one expression, not
-- STRICT, with no SET clause: any of those changed makes every caller call it.
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_epoch_of(p_position BIGINT, p_width BIGINT)
RETURNS BIGINT AS $$
  SELECT p_position / p_width
$$ LANGUAGE sql STABLE PARALLEL SAFE;

COMMENT ON FUNCTION __SCHEMA__.wh_epoch_of(BIGINT, BIGINT) IS
'#3157: the digest epoch a position falls in on a lane of the given width (truncating division, as IntegrityEpochGrid.EpochOf). The one SQL statement of the grid with wh_epoch_start; inlined into every caller.';

-- ── wh_epoch_start (new): the first position of an epoch ──
-- <docs>resilience/stream-integrity#a-window-over-cut-history-follows-the-epochs</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochGridAgreementTests.cs:TheGrid_InSqlAndInCSharp_AgreesOverGeneratedPositionsAndWidthsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochGridAgreementTests.cs:TheGridFunctions_AreInlined_NeverCalledByTheEpochPathsAsync</tests>
-- Inlinable by design, as wh_epoch_of.
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_epoch_start(p_epoch BIGINT, p_width BIGINT)
RETURNS BIGINT AS $$
  SELECT p_epoch * p_width
$$ LANGUAGE sql STABLE PARALLEL SAFE;

COMMENT ON FUNCTION __SCHEMA__.wh_epoch_start(BIGINT, BIGINT) IS
'#3157: the first position of a digest epoch on a lane of the given width (as IntegrityEpochGrid.EpochStart); an epoch holds the positions from it to the next epoch''s start. Inlined into every caller.';

-- ── compute_type_digests_epoch: last word 1240, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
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
BEGIN
  IF p_event_types IS NOT NULL THEN
    SELECT array_agg(__SCHEMA__.normalize_event_type(t)) INTO v_types
    FROM unnest(p_event_types) AS t;
  END IF;

  SELECT f.closed_through_epoch, f.epoch_width INTO v_frontier, v_width
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = v_lane;

  IF v_width IS NULL OR v_frontier < 0 THEN
    v_frontier := -1;      -- nothing sealed: the whole lane folds live below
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
    -- The live remainder. #1791: in the local lane only stamped rows fold. A row the stamper has not yet
    -- sequenced is not settled here: the windowed answer, integrity_settled_max and the stamp fence all wait for its
    -- sequence, and once it has one it folds where that sequence puts it, so it never falls through the crack.
    -- A received row keeps the NULL-sequence branch: it can lack the origin's sequence for good (published
    -- before its stamp, or received before 087), and the open window is the only place it can ever fold.
    -- 461 (#2364): a superseding key counts as its slot, once, at the place its first copy sat.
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
      AND __DIGEST_ELIGIBLE_V2__(es)  -- 216 (#1492)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND es.created_at < p_now - make_interval(secs => p_settle_seconds)
    GROUP BY 1, 2
  ),
  open_removed AS (
    -- 460 (#2363): what a cut removed above the frontier (or with no position) still counts in the open window.
    SELECT r.scope_tenant AS b_tenant, r.event_type AS b_type,
           bit_xor(r.removed_lo) AS lo, bit_xor(r.removed_hi) AS hi, SUM(r.removed_count)::bigint AS cnt
    FROM __SCHEMA__.wh_digest_epoch_removed r
    WHERE r.origin_service_id = v_lane
      AND (r.epoch_id > v_frontier OR r.epoch_id = -1)
      AND (v_types IS NULL OR r.event_type = ANY(v_types))
    GROUP BY 1, 2
  ),
  placed_sealed AS (
    -- 1176 (#2979): an event placed by verification in a sealed epoch is counted by that epoch's fold. The open fold
    -- reads every held row, so it is taken out of it once more here (XOR is its own inverse), and counts once.
    SELECT v.b_tenant, v.b_type, v.b_lo AS lo, v.b_hi AS hi, -v.b_cnt AS cnt
    FROM __SCHEMA__._wh_verified_placed(v_lane, 0, v_frontier, v_width, v_types,
                                         p_now - make_interval(secs => p_settle_seconds)) v
    WHERE p_origin_lane IS NOT NULL
  ),
  placed_children AS (
    -- 1192 (#2991): a composite child placed by correspondence in the open window folds under the origin's id (the sealed
    -- epochs' own folds correct theirs). The local lane holds no placed child, so the helper finds none for it. 1240
    -- (#3035): and one a cut removed above the frontier, which open_removed counts under its legacy id, in the same read.
    SELECT c.c_tenant AS b_tenant, c.c_type AS b_type, c.c_l0 AS lo, c.c_l1 AS hi, 0::bigint AS cnt
    FROM __SCHEMA__._wh_placed_child_epoch_corrections(p_origin_lane, v_open_from, 9223372036854775807, v_types,
                                                        p_now - make_interval(secs => p_settle_seconds), true) c
  )
  SELECT u.b_tenant, u.b_type, bit_xor(u.lo), bit_xor(u.hi), SUM(u.cnt)::int
  FROM (SELECT * FROM sealed UNION ALL SELECT * FROM open_fold UNION ALL SELECT * FROM open_removed
        UNION ALL SELECT * FROM placed_sealed UNION ALL SELECT * FROM placed_children) u
  GROUP BY 1, 2
  ORDER BY 1, 2;
END;
$$;

-- ── compute_type_digests_epoch_window: last word 1240, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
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
  -- 1037: the two ranges the window folds live, each [lo, hi); an empty one has lo = hi.
  v_r1_lo    BIGINT;
  v_r1_hi    BIGINT;
  v_r2_lo    BIGINT;
  v_r2_hi    BIGINT;
  -- 1176 (#2979): the lane's epoch width, and the first epoch above its sealed run.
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
    v_e_hi := -1;   -- no sealed epochs: the whole window folds live
  ELSE
    -- Sealed epochs fully inside [p_since, p_until): first with start >= since, last whose
    -- exclusive end fits, both clamped to the frontier. An empty run (e_lo > e_hi) = all live.
    v_e_lo := __SCHEMA__.wh_epoch_of(p_since + v_width - 1, v_width);
    v_e_hi := LEAST(__SCHEMA__.wh_epoch_of(p_until, v_width) - 1, v_frontier);
  END IF;

  -- 1037: the positions the window folds live, as ranges the lane reads directly: the whole window when no sealed epoch
  -- fits, otherwise the low fringe below the first whole epoch and everything above the last sealed one. The sealed run
  -- between them is answered from wh_digest_epochs and its events are not read at all.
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
    -- 1090 (#2961): what a cut removed from an epoch the sealed run does not answer for, counted only when every
    -- position it removed lies inside the window (an epoch's removed row cannot be split). A sealed epoch's own fold
    -- already counts what was removed from it, so the sealed run's rows are left to it. A row with no recorded
    -- positions (a cut before 1090) is never counted here, and the window reads as it did.
    -- 1240 (#3035): a recorded child the cut carried in such an epoch is corrected with the row that counts it, and only
    -- then: the helper is read for the epochs whose removed row the window counts, and for nothing else.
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
    -- 1037: the ranges above, the empty one dropped.
    SELECT r.lo, r.hi FROM (VALUES (v_r1_lo, v_r1_hi), (v_r2_lo, v_r2_hi)) AS r(lo, hi) WHERE r.lo < r.hi
  ),
  lane AS (
    -- 332 (#2080): one branch per lane, each with the window as a direct range on its own indexed column, so the read
    -- is the window's rows (idx_event_store_commit_sequence for the local lane, the 155 lane index for an origin's)
    -- instead of the whole lane filtered through a CASE no index can serve. Exactly one branch is live per call.
    -- 461 (#2364): a row that inherited its key's place (supersede_slot_at) is read at that place, through
    -- idx_event_store_slot_at, and not at its own.
    -- 1037: each branch reads one live range at a time, so a range scan covers only positions the fold keeps; the whole
    -- window was read and its sealed positions dropped afterwards, a read the width of the window for every answer.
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
    -- The window minus the sealed run: the low fringe [since, e_lo*width) and the tail
    -- [(e_hi+1)*width, until), or the whole window when no epoch fits (e_lo > e_hi).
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
      AND __DIGEST_ELIGIBLE_V2__(l)  -- 216 (#1492)
      AND (l.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(l.event_id, l.stream_id, COALESCE(l.supersede_group, l.event_type), l.supersede_key, l.origin_service_id, l.origin_commit_sequence, l.version))
      AND l.created_at < p_now - make_interval(secs => p_settle_seconds)
    GROUP BY 1, 2
  ),
  placed AS (
    -- 1176 (#2979): the events placed by verification in an epoch the window holds whole and the sealed run does not
    -- answer for (a sealed epoch's own fold counts its placements). A placement names its epoch, never a position, so
    -- a window holding an epoch in part counts none of it. The windowed stream folds read no placement.
    SELECT v.b_tenant, v.b_type, v.b_lo AS lo, v.b_hi AS hi, v.b_cnt AS cnt
    FROM __SCHEMA__._wh_verified_placed(v_lane, GREATEST(__SCHEMA__.wh_epoch_of(p_since + v_pwidth - 1, v_pwidth), v_open),
                                         __SCHEMA__.wh_epoch_of(p_until, v_pwidth) - 1, v_pwidth, v_types,
                                         p_now - make_interval(secs => p_settle_seconds)) v
    WHERE p_origin_lane IS NOT NULL
  ),
  placed_children AS (
    -- 1192 (#2991): a composite child placed by correspondence in a live range folds under the origin's id, read for
    -- exactly the ranges the live fold reads (the sealed run's epochs correct their own children).
    SELECT c.c_tenant AS b_tenant, c.c_type AS b_type, c.c_l0 AS lo, c.c_l1 AS hi, 0::bigint AS cnt
    FROM live_ranges rg
    CROSS JOIN LATERAL __SCHEMA__._wh_placed_child_corrections(p_origin_lane, rg.lo, rg.hi, v_types,
                                                                p_now - make_interval(secs => p_settle_seconds), NULL) c
  )
  SELECT u.b_tenant, u.b_type, bit_xor(u.lo), bit_xor(u.hi), SUM(u.cnt)::int
  FROM (SELECT * FROM sealed UNION ALL SELECT * FROM live_fold UNION ALL SELECT * FROM removed
        UNION ALL SELECT * FROM placed UNION ALL SELECT * FROM placed_children) u
  GROUP BY 1, 2
  ORDER BY 1, 2;
END;
$$;

-- ── wh_adopt_redelivered_origin: last word 1285, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#pre-stamp-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_EventsStoredWithoutAnOrigin_TakeTheBundlesOriginAndSequencesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_TheNextCheckpointCountsTheAdoptedEvents_InsteadOfAskingForThemAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_MovesTheDigestFromTheLocalLaneToTheOriginsLane_LeavingLocalEventsWhereTheyAreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_AnEventReceivedFromAnotherOrigin_IsNeverReattributedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_IntoSealedEpochs_RefoldsBothLanes_AndAdvancesTheOriginGenerationAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestWritersTests.cs:AdoptRedeliveredOrigin_MovesEveryLaneToTheOriginsBucketAsync</tests>
-- <docs>resilience/stream-integrity#per-bundle-work-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:AdoptRedeliveredOrigin_AfterTheSessionIsReset_WritesNothingToTheSystemCatalogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryReconcileEquivalenceSqlTests.cs:AdoptRedeliveredOrigin_GivesWhatTheWorkTableVersionGaveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/PerCallFunctionsCreateNoTemporaryTableTests.cs:NoFunctionCreatesATemporaryTable_OutsideTheExemptOnesAsync</tests>
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:RedeliveryReconcile_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_adopt_redelivered_origin(
  p_origin_service_id UUID,
  p_event_ids UUID[],
  p_commit_sequences BIGINT[]
) RETURNS TABLE(stream_id UUID, tenant_scope TEXT, event_type TEXT, present_count INTEGER, adopted_count INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_flag_ephemeral CONSTANT INTEGER := 8;      -- EventFlags.Ephemeral (1 << 3)
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_local_service_id UUID;
  v_adoptable BOOLEAN;
  v_min BIGINT;
  v_max BIGINT;
  v_width BIGINT;
  -- 420: the bundle's stored events, one element per event, in parallel arrays (was a temporary table).
  v_w_ids UUID[];
  v_w_streams UUID[];
  v_w_tenants TEXT[];
  v_w_types TEXT[];
  v_w_left_local BOOLEAN[];
  v_w_local_seqs BIGINT[];
  v_w_origin_seqs BIGINT[];
  v_w_adopted BOOLEAN[];
  v_w_digested BOOLEAN[];
BEGIN
  IF cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_commit_sequences) THEN
    RAISE EXCEPTION 'wh_adopt_redelivered_origin: % event ids but % commit sequences',
      cardinality(p_event_ids), cardinality(p_commit_sequences);
  END IF;

  -- The emit chain's normalization (087): the local service and the empty id are "locally originated".
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;
  v_adoptable := p_origin_service_id IS NOT NULL
    AND p_origin_service_id <> __EMPTY_UUID__::uuid
    AND p_origin_service_id IS DISTINCT FROM v_local_service_id;

  -- The streams' append locks, in the emit chain's order, so a concurrent fold of the same bucket waits for this one.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
  FROM (
    SELECT DISTINCT es.stream_id AS sid
    FROM unnest(p_event_ids) AS u(eid)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
    ORDER BY 1
  ) s;

  -- 420 (#2181): the rows are gathered into arrays by one statement. The temporary table was dropped by every
  -- session reset, and a pooled connection is reset each time it is handed out, so it was created again on almost
  -- every call: catalog rows written and deleted, an invalidation for every other session, fresh plans, and new
  -- statement-statistics entries per call. The bundle answer had the same fix in 369 (#2179).
  SELECT array_agg(w.event_id), array_agg(w.stream_id), array_agg(w.tenant_scope), array_agg(w.event_type),
         array_agg(w.left_local_lane), array_agg(w.local_sequence), array_agg(w.origin_sequence),
         array_agg(w.adopted), array_agg(w.digested)
  INTO v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs, v_w_adopted,
       v_w_digested
  FROM (
  SELECT
    es.event_id,
    es.stream_id,
    COALESCE(es.scope ->> 't', ''),
    es.event_type,
    v_adoptable AND es.origin_service_id IS NULL,
    es.commit_sequence,
    COALESCE(es.origin_commit_sequence, NULLIF(m.seq, 0)),
    v_adoptable AND (
      es.origin_service_id IS NULL
      OR (es.origin_service_id = p_origin_service_id AND es.origin_commit_sequence IS NULL AND COALESCE(m.seq, 0) > 0)),
    __DIGEST_ELIGIBLE_V2__(es)
  FROM (SELECT DISTINCT ON (u.eid) u.eid, u.seq FROM unnest(p_event_ids, p_commit_sequences) AS u(eid, seq) ORDER BY u.eid) m
  JOIN __SCHEMA__.wh_event_store es ON es.event_id = m.eid
  ) AS w(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence, adopted,
        digested);

  -- 1285 (#3046): where the events leaving this service's lane sit above its sealed end, noted before they leave it; no
  -- epoch's refold records that part of the change.
  PERFORM __SCHEMA__._wh_note_local_rows_rewritten(array_agg(r.event_id))
  FROM unnest(v_w_ids, v_w_adopted, v_w_left_local) AS r(event_id, adopted, left_local_lane)
  WHERE r.adopted AND r.left_local_lane;

  UPDATE __SCHEMA__.wh_event_store es
  SET origin_service_id = p_origin_service_id, origin_commit_sequence = r.origin_sequence
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, digested)
  WHERE es.event_id = r.event_id AND r.adopted;

  -- Digests: XOR is self-inverse, so an adopted event's hash leaves the local bucket and joins the origin's.
  -- 336 (#2106): every lane leaves through the one fold helper.
  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(__EMPTY_UUID__::uuid), array_agg(r.tenant_scope), array_agg(r.event_type), array_agg(r.stream_id),
    array_agg(r.event_id), 'unfold', now())
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane;
  DELETE FROM __SCHEMA__.wh_stream_digests d
  WHERE d.origin_service_id = __EMPTY_UUID__::uuid
    AND d.event_count <= 0
    AND d.stream_id IN (SELECT r.stream_id
                         FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs,
                                       v_w_origin_seqs, v_w_adopted, v_w_digested)
                                AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence,
                                     origin_sequence, adopted, digested)
                         WHERE r.adopted AND r.digested AND r.left_local_lane);

  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(p_origin_service_id), array_agg(r.tenant_scope), array_agg(r.event_type), array_agg(r.stream_id),
    array_agg(r.event_id), 'fold', now())
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane;

  -- Sealed epochs over the moved events: the origin's lane by origin sequence, the local lane by local sequence.
  SELECT MIN(r.origin_sequence), MAX(r.origin_sequence) INTO v_min, v_max
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, digested)
  WHERE r.adopted AND r.digested AND r.origin_sequence IS NOT NULL;
  IF v_min IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_refold_epochs_covering(p_origin_service_id, v_min, v_max);
  END IF;

  SELECT MIN(r.local_sequence), MAX(r.local_sequence) INTO v_min, v_max
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane AND r.local_sequence IS NOT NULL;
  SELECT f.epoch_width INTO v_width
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = __EMPTY_UUID__::uuid;
  IF v_min IS NOT NULL AND v_width IS NOT NULL
     AND __SCHEMA__.refold_digest_epochs(__EMPTY_UUID__::uuid, __SCHEMA__.wh_epoch_of(v_min, v_width), __SCHEMA__.wh_epoch_of(v_max, v_width)) > 0 THEN
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
  -- 1285 (#3046): the generation records the note above when no sealed epoch was refolded; with nothing noted, it is left.
  PERFORM __SCHEMA__._wh_bump_origin_generation();

  RETURN QUERY
  SELECT r.stream_id, r.tenant_scope, r.event_type, COUNT(*)::int, (COUNT(*) FILTER (WHERE r.adopted))::int
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, digested)
  GROUP BY r.stream_id, r.tenant_scope, r.event_type
  ORDER BY r.stream_id, r.tenant_scope, r.event_type;
END;
$$ LANGUAGE plpgsql;

-- ── wh_apply_origin_places: last word 990, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- Applies an origin's answered places: each answered copy of p_origin's lane that this service counts its key by is
-- moved to the answered place when it sits elsewhere (supersede_slot_at, null when the place is its own position), the
-- sealed epochs of both places are refolded, and the place is recorded confirmed. Returns the copies moved.
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPlaceCheckSqlTests.cs:AnAnsweredPlace_MovesTheCopyThere_RefoldsBothEpochs_AndIsConfirmedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_apply_origin_places(
  p_origin UUID, p_event_ids UUID[], p_places BIGINT[], p_now TIMESTAMPTZ) RETURNS INTEGER AS $$
DECLARE
  v_row RECORD;
  v_width BIGINT;
  v_closed BIGINT;
  v_moved INTEGER := 0;
BEGIN
  SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_closed
  FROM __SCHEMA__.wh_digest_epoch_frontiers f WHERE f.origin_service_id = p_origin;

  FOR v_row IN
    SELECT es.event_id, a.place AS answered,
           COALESCE(es.supersede_slot_at, es.origin_commit_sequence) AS current_place, es.origin_commit_sequence AS own
    FROM unnest(p_event_ids, p_places) AS a(event_id, place)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = a.event_id
    WHERE a.place IS NOT NULL
      AND es.origin_service_id = p_origin AND es.supersede_key IS NOT NULL
      AND __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type),
                                       es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version)
    ORDER BY es.event_id
  LOOP
    IF v_row.current_place IS DISTINCT FROM v_row.answered THEN
      UPDATE __SCHEMA__.wh_event_store
      SET supersede_slot_at = NULLIF(v_row.answered, v_row.own)
      WHERE event_id = v_row.event_id;
      v_moved := v_moved + 1;
      IF v_width IS NOT NULL THEN
        IF __SCHEMA__.wh_epoch_of(v_row.current_place, v_width) <= v_closed THEN
          PERFORM __SCHEMA__._wh_fold_digest_epoch(p_origin, __SCHEMA__.wh_epoch_of(v_row.current_place, v_width), v_width, p_now);
        END IF;
        IF __SCHEMA__.wh_epoch_of(v_row.answered, v_width) <= v_closed AND __SCHEMA__.wh_epoch_of(v_row.answered, v_width) <> __SCHEMA__.wh_epoch_of(v_row.current_place, v_width) THEN
          PERFORM __SCHEMA__._wh_fold_digest_epoch(p_origin, __SCHEMA__.wh_epoch_of(v_row.answered, v_width), v_width, p_now);
        END IF;
      END IF;
    END IF;
    INSERT INTO __SCHEMA__.wh_place_checks AS pc (event_id, origin_service_id, asked_at, confirmed_place)
    VALUES (v_row.event_id, p_origin, p_now, NULLIF(v_row.answered, v_row.own))
    ON CONFLICT (event_id) DO UPDATE SET confirmed_place = EXCLUDED.confirmed_place;
  END LOOP;
  RETURN v_moved;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_apply_origin_places(UUID, UUID[], BIGINT[], TIMESTAMPTZ) IS
  '990 (#2865): moves each answered copy of the origin''s lane that counts its key to the place the origin answered, refolds the sealed epochs of both places, and records the place confirmed. Returns the copies moved.';

-- ── _wh_carry_cut: last word 1090, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:ANewCopyAfterACutCarriedItsKey_IsNotCountedAgain_AndLaterCutsOfItMoveNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryWindowSqlTests.cs:ALaterCutIntoTheSameEpoch_WidensWhereItsRemovedHistorySatAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_carry_cut(p_stream_ids UUID[], p_through_version BIGINT, p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  v_rows INTEGER := 0;
  v_epochs INTEGER := 0;   -- the removed rows written; read so both inserts run before the function returns
  v_unplaced INTEGER := 0; -- 801: the carried events recorded as waiting for a position; read so the insert runs
BEGIN
  WITH ev AS (
    -- 461 (#2364): a superseding key counts as its slot, once, at its first copy's place. A cut carries it only when it
    -- removes every copy of the key; when a newer copy stays, the slot stays counted and its place is handed on below.
    SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane, COALESCE(es.scope ->> 't', '') AS tenant,
           CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty, es.stream_id AS s, CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS event_id,
           COALESCE(es.supersede_slot_at,
                    CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS pos,
           es.event_id AS stored_id, es.created_at AS received_at
    FROM __SCHEMA__.wh_event_store es
    WHERE es.stream_id = ANY(p_stream_ids)
      AND (p_through_version IS NULL OR es.version <= p_through_version)
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND (es.supersede_key IS NULL OR p_through_version IS NULL OR NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store o
        WHERE o.stream_id = es.stream_id
          AND COALESCE(o.supersede_group, o.event_type) = COALESCE(es.supersede_group, es.event_type)
          AND o.supersede_key = es.supersede_key
          -- 987: a newer copy of the same lane; one of another lane leaves this lane's count to be carried.
          AND o.origin_service_id IS NOT DISTINCT FROM es.origin_service_id
          AND o.version > p_through_version))
  ),
  removed AS (
    INSERT INTO __SCHEMA__.wh_digest_epoch_removed AS r
      (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at,
       removed_from, removed_through)
    SELECT e.lane, e.tenant, e.ty,
           CASE WHEN e.pos IS NULL THEN -1 ELSE __SCHEMA__.wh_epoch_of(e.pos, __SCHEMA__._wh_epoch_width(e.lane)) END,
           bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)), bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)),
           COUNT(*)::int, p_now,
           -- 1090 (#2961): the lowest and highest position it removed from the epoch (none at epoch -1).
           MIN(e.pos), MAX(e.pos)
    FROM ev e
    GROUP BY 1, 2, 3, 4
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
      removed_lo = r.removed_lo # EXCLUDED.removed_lo,
      removed_hi = r.removed_hi # EXCLUDED.removed_hi,
      removed_count = r.removed_count + EXCLUDED.removed_count,
      -- 1090 (#2961): where the removed history sat. A row whose earlier positions were never recorded (a cut before
      -- 1090) stays unrecorded: its range is unknown, so nothing may be vouched for from it.
      removed_from = CASE WHEN r.removed_count > 0 AND r.removed_from IS NULL THEN NULL
                          ELSE LEAST(r.removed_from, EXCLUDED.removed_from) END,
      removed_through = CASE WHEN r.removed_count > 0 AND r.removed_through IS NULL THEN NULL
                             ELSE GREATEST(r.removed_through, EXCLUDED.removed_through) END,
      updated_at = EXCLUDED.updated_at
    RETURNING 1
  ),
  carried AS (
    INSERT INTO __SCHEMA__.wh_stream_digests AS d
      (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count, updated_at, id_lo, id_hi,
       carried_lo, carried_hi, carried_count, carried_id_lo, carried_id_hi, carried_at)
    SELECT b.lane, b.tenant, b.ty, b.s, b.lo, b.hi, b.n, p_now, b.ilo, b.ihi, b.lo, b.hi, b.n, b.ilo, b.ihi, p_now
    FROM (
      SELECT e.lane, e.tenant, e.ty, e.s,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)) AS hi,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 2)) AS ilo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 3)) AS ihi,
             COUNT(*)::int AS n
      FROM ev e
      GROUP BY 1, 2, 3, 4
    ) b
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, stream_id) DO UPDATE SET
      carried_lo = d.carried_lo # EXCLUDED.carried_lo,
      carried_hi = d.carried_hi # EXCLUDED.carried_hi,
      carried_count = d.carried_count + EXCLUDED.carried_count,
      carried_id_lo = d.carried_id_lo # EXCLUDED.carried_id_lo,
      carried_id_hi = d.carried_id_hi # EXCLUDED.carried_id_hi,
      carried_at = EXCLUDED.carried_at
    RETURNING 1
  ),
  unplaced AS (
    -- 801 (#2700): a received event carried without a position, recorded so the fill can place it in its epoch.
    INSERT INTO __SCHEMA__.wh_unplaced_carried_events
      (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at)
    SELECT e.stored_id, e.event_id, e.lane, e.tenant, e.ty, e.s, COALESCE(e.received_at, p_now), p_now
    FROM ev e
    WHERE e.pos IS NULL AND e.lane <> __EMPTY_UUID__::uuid
    ORDER BY e.stored_id
    ON CONFLICT (event_id) DO NOTHING
    RETURNING 1
  )
  SELECT (SELECT COUNT(*) FROM carried)::int, (SELECT COUNT(*) FROM removed)::int, (SELECT COUNT(*) FROM unplaced)::int
    INTO v_rows, v_epochs, v_unplaced;

  -- 989: each superseding key it carried is recorded for its lane, so a newer copy of the lane arriving later is not
  -- counted again: the carried count stands for the lane's oldest copy. Read while the rows are still stored, after the
  -- carry above (which judged them as anchors before the record existed).
  INSERT INTO __SCHEMA__.wh_carried_slots (lane, stream_id, slot_group, slot_key, place, carried_at)
  SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid), es.stream_id, COALESCE(es.supersede_group, es.event_type),
         es.supersede_key,
         COALESCE(es.supersede_slot_at,
                  CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END),
         p_now
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = ANY(p_stream_ids)
    AND (p_through_version IS NULL OR es.version <= p_through_version)
    AND es.supersede_key IS NOT NULL
    AND __DIGEST_ELIGIBLE_V2__(es)
    AND __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version)
    AND (p_through_version IS NULL OR NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store o
      WHERE o.stream_id = es.stream_id
        AND COALESCE(o.supersede_group, o.event_type) = COALESCE(es.supersede_group, es.event_type)
        AND o.supersede_key = es.supersede_key
        AND o.origin_service_id IS NOT DISTINCT FROM es.origin_service_id
        AND o.version > p_through_version))
  ON CONFLICT DO NOTHING;

  -- 461 (#2364): a prefix that removes a key's anchor while a newer copy stays hands the anchor's place on to it.
  IF p_through_version IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_hand_on_slots(ARRAY(
      SELECT es.event_id FROM __SCHEMA__.wh_event_store es
      WHERE es.stream_id = ANY(p_stream_ids) AND es.version <= p_through_version AND es.supersede_key IS NOT NULL));
  END IF;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;

-- ── wh_check_removed_row_group: last word 1319, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:ARemovedCountForEventsHeldLive_IsReported_WithItsCandidateEpochsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:ARemovedRowNoBucketCarried_IsReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:LegitimateRemovals_RaiseNoFindingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_check_removed_row_group(
  p_origin UUID, p_tenant TEXT, p_type TEXT, p_now TIMESTAMPTZ
) RETURNS TABLE(shape TEXT, events INTEGER, streams INTEGER, candidate_epochs BIGINT[], unrecorded INTEGER[]) AS $$
#variable_conflict use_column
DECLARE
  v_parts RECORD;
  v_shape TEXT := 'none';
  v_events INTEGER := 0;
  v_streams INTEGER := 0;
  v_epochs BIGINT[] := ARRAY[]::BIGINT[];
  v_unrecorded INTEGER[] := ARRAY[]::INTEGER[];
  v_width BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
BEGIN
  SELECT * INTO v_parts FROM __SCHEMA__._wh_removed_group_parts(p_origin, p_tenant, p_type);

  IF v_parts.live_streams > 0 THEN
    v_shape := 'held-live';
    v_events := v_parts.live_n::int;
    v_streams := v_parts.live_streams;
  ELSIF v_parts.removed_n <> v_parts.carried_n + v_parts.recorded_n
     OR v_parts.removed_lo <> v_parts.carried_lo # v_parts.recorded_lo
     OR v_parts.removed_hi <> v_parts.carried_hi # v_parts.recorded_hi THEN
    v_shape := 'unbalanced';
    v_events := (v_parts.removed_n - v_parts.carried_n - v_parts.recorded_n)::int;
  END IF;

  IF v_shape = 'none' THEN
    DELETE FROM __SCHEMA__.wh_removed_row_findings f
    WHERE f.origin_service_id = p_origin AND f.scope_tenant = p_tenant AND f.event_type = p_type;
    RETURN QUERY SELECT v_shape, 0, 0, ARRAY[]::BIGINT[], ARRAY[]::INTEGER[];
    RETURN;
  END IF;

  -- The candidate epochs: -1, and the epochs the held events' positions name (where a placement may have moved their
  -- part before the restore deleted its record); for an unbalanced group, every epoch holding a removed row. For each,
  -- the removed count no placement record explains.
  WITH held_epochs AS (
    SELECT DISTINCT __SCHEMA__.wh_epoch_of(COALESCE(es.supersede_slot_at,
                             CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END), v_width) AS epoch
    FROM __SCHEMA__.wh_stream_digests d
    JOIN __SCHEMA__.wh_event_store es ON es.stream_id = d.stream_id
    WHERE v_shape = 'held-live'
      AND d.origin_service_id = p_origin AND d.scope_tenant = p_tenant AND d.event_type = p_type AND d.carried_at IS NOT NULL
      AND COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) = p_origin
      AND COALESCE(es.scope ->> 't', '') = p_tenant
      AND __SCHEMA__._wh_stream_is_wholly_live(d.stream_id)
  ),
  epochs AS (
    SELECT -1::bigint AS epoch
    UNION
    SELECT h.epoch FROM held_epochs h WHERE h.epoch IS NOT NULL
    UNION
    SELECT r.epoch_id FROM __SCHEMA__.wh_digest_epoch_removed r
    WHERE v_shape = 'unbalanced' AND r.origin_service_id = p_origin AND r.scope_tenant = p_tenant AND r.event_type = p_type
  ),
  counted AS (
    SELECT e.epoch,
           COALESCE((SELECT r.removed_count FROM __SCHEMA__.wh_digest_epoch_removed r
                     WHERE r.origin_service_id = p_origin AND r.scope_tenant = p_tenant AND r.event_type = p_type
                       AND r.epoch_id = e.epoch), 0)
           - (SELECT COUNT(*) FROM __SCHEMA__.wh_unplaced_carried_events u
              WHERE u.origin_service_id = p_origin AND u.scope_tenant = p_tenant AND u.event_type = p_type
                AND CASE WHEN u.placed_position IS NULL THEN -1 ELSE __SCHEMA__.wh_epoch_of(u.placed_position, v_width) END = e.epoch) AS unrecorded
    FROM epochs e
  )
  SELECT array_agg(c.epoch ORDER BY c.epoch), array_agg(c.unrecorded::int ORDER BY c.epoch) INTO v_epochs, v_unrecorded
  FROM counted c;

  IF v_shape = 'unbalanced' THEN
    SELECT COUNT(DISTINCT d.stream_id)::int INTO v_streams
    FROM __SCHEMA__.wh_stream_digests d
    WHERE d.origin_service_id = p_origin AND d.scope_tenant = p_tenant AND d.event_type = p_type AND d.carried_at IS NOT NULL;
  END IF;

  INSERT INTO __SCHEMA__.wh_removed_row_findings AS f
    (origin_service_id, scope_tenant, event_type, shape, events, streams, candidate_epochs, unrecorded, found_at, updated_at)
  VALUES (p_origin, p_tenant, p_type, v_shape, v_events, v_streams, v_epochs, v_unrecorded, p_now, p_now)
  ON CONFLICT (origin_service_id, scope_tenant, event_type) DO UPDATE SET
    reported = f.reported AND f.shape = EXCLUDED.shape AND f.events = EXCLUDED.events,
    shape = EXCLUDED.shape, events = EXCLUDED.events, streams = EXCLUDED.streams,
    candidate_epochs = EXCLUDED.candidate_epochs, unrecorded = EXCLUDED.unrecorded, updated_at = EXCLUDED.updated_at;

  RETURN QUERY SELECT v_shape, v_events, v_streams, v_epochs, v_unrecorded;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_check_removed_row_group(UUID, TEXT, TEXT, TIMESTAMPTZ) IS
  '1319 (#3074): checks one group for a removed count with no event behind it: held-live (a carried part on a wholly live stream) or unbalanced (its removed rows do not sum to its carried parts and recorded events). Records or clears the finding; returns the shape (none when balanced), the count, the streams, the candidate epochs and each one''s removed count no placement record explains.';

-- ── wh_close_digest_epochs: last word 1441, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_NothingLeftToClose_CostFollowsTheLanesNotTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_FindsTheLocalLaneAndEveryReceivedLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_ReceivedLaneWithoutDigestBuckets_IsStillALaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_ARegisteredLane_IsVisitedFromItsFrontierAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_LocalEventsWithoutABucket_BecomeALaneOnceFoldedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_LedgerOnlyOrigin_GetsAFrontierRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_StarvedLane_GoesFirstUnderTheBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_ABudgetOfOne_ClosesOneEpoch_AndVisitsNoLaneAfterItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:Coordinator_ACycle_ReadsABlockedLaneOnce_ClosesTheOthers_AndTheNextCycleReadsItAgainAsync</tests>
-- <docs>resilience/stream-integrity#healing-epochs-that-drifted</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AClosureStatement_LeavesTheHealQueue_ToItsCycleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:ACycle_ThatClosesSeveralEpochs_HealsOnce_WithItsBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.OneRead.cs:CloseDigestEpochs_OnTheLocalLane_ReadsTheEpochOnce_ItsFoldAnswersWhetherItIsSettledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.OneRead.cs:CloseDigestEpochs_OnAConsumer_ReadsEachEpochOnce_ReceivedAndLocalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_FreshArrivalWithOldOriginSequence_BlocksThatEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_AFreshEventTheFoldDoesNotCount_StillBlocksItsEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_PermanentTrickle_StallEscapeClosesAnywayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsettledEpochAgreementTests.cs:TheClosureTheReadAndTheRecheck_GiveOneAnswer_ForAnEpochHoldingEachKindOfRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_close_digest_epochs(
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER,
  p_max_epochs     INTEGER,
  p_skip_lanes     UUID[] DEFAULT '{}',
  OUT closed        INTEGER,
  OUT blocked_lanes UUID[]
)
LANGUAGE plpgsql
AS $$
DECLARE
  c_zero CONSTANT UUID := __EMPTY_UUID__::uuid;
  v_default_width BIGINT;
  v_total   INTEGER := 0;
  v_reads   INTEGER := 0;
  v_lane    UUID;
  v_width   BIGINT;
  v_frontier BIGINT;
  v_settled_max BIGINT;
  v_target  BIGINT;
  v_epoch   BIGINT;
  v_max_stall INTEGER;
  v_stalled BOOLEAN;
  v_frontier_updated TIMESTAMPTZ;
  -- 1441 (#3158): the instant an arrival is unsettled from, from the one function every epoch's settledness reads.
  v_unsettled_from TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
BEGIN
  blocked_lanes := '{}';
  SELECT setting_value::bigint INTO v_default_width
  FROM __SCHEMA__.wh_settings WHERE setting_key = 'integrity_epoch_width';
  v_default_width := COALESCE(v_default_width, 100000);

  -- #515: stall escape window (settings table, live-tunable). A lane whose frontier has not
  -- advanced for longer than this closes its blocked epoch anyway: the verify sweep refolds
  -- on drift, so a late straggler is corrected by the existing backstop instead of pinning
  -- the lane forever. Non-positive disables the escape.
  SELECT setting_value::int INTO v_max_stall
  FROM __SCHEMA__.wh_settings WHERE setting_key = 'integrity_epoch_max_stall_seconds';
  v_max_stall := COALESCE(v_max_stall, 3600);

  -- #515: an origin with ledger history but no local events is the LOSS signature, and it must
  -- exist as a lane for the verify machinery to flag rather than vanish from the audit. Ordering
  -- is least-recently-advanced first (never-seen lanes lead), so the global closure budget
  -- round-robins across lanes over cycles instead of letting scan order starve the tail.
  --
  -- 193: every source is walked one index entry per lane, never row by row (see the header). Each
  -- walk is the same shape: the smallest lane, then repeatedly the smallest lane above the last,
  -- until there is none.
  FOR v_lane IN
    WITH RECURSIVE
    store_lanes AS (
      (SELECT es.origin_service_id AS lane
       FROM __SCHEMA__.wh_event_store es
       WHERE es.origin_service_id IS NOT NULL
       ORDER BY es.origin_service_id
       LIMIT 1)
      UNION ALL
      SELECT (SELECT es.origin_service_id
              FROM __SCHEMA__.wh_event_store es
              WHERE es.origin_service_id > sl.lane
              ORDER BY es.origin_service_id
              LIMIT 1)
      FROM store_lanes sl
      WHERE sl.lane IS NOT NULL
    ),
    digest_lanes AS (
      (SELECT d.origin_service_id AS lane
       FROM __SCHEMA__.wh_stream_digests d
       ORDER BY d.origin_service_id
       LIMIT 1)
      UNION ALL
      SELECT (SELECT d.origin_service_id
              FROM __SCHEMA__.wh_stream_digests d
              WHERE d.origin_service_id > dl.lane
              ORDER BY d.origin_service_id
              LIMIT 1)
      FROM digest_lanes dl
      WHERE dl.lane IS NOT NULL
    ),
    ledger_lanes AS (
      (SELECT il.origin_service_id AS lane
       FROM __SCHEMA__.wh_integrity_ledger il
       ORDER BY il.origin_service_id
       LIMIT 1)
      UNION ALL
      SELECT (SELECT il.origin_service_id
              FROM __SCHEMA__.wh_integrity_ledger il
              WHERE il.origin_service_id > ll.lane
              ORDER BY il.origin_service_id
              LIMIT 1)
      FROM ledger_lanes ll
      WHERE ll.lane IS NOT NULL
    )
    SELECT lanes.lane
    FROM (
      SELECT sl.lane FROM store_lanes sl WHERE sl.lane IS NOT NULL
      UNION
      SELECT dl.lane FROM digest_lanes dl WHERE dl.lane IS NOT NULL
      UNION
      SELECT ll.lane FROM ledger_lanes ll WHERE ll.lane IS NOT NULL
      UNION
      SELECT fr.origin_service_id FROM __SCHEMA__.wh_digest_epoch_frontiers fr
    ) lanes
    LEFT JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = lanes.lane
    ORDER BY f.updated_at ASC NULLS FIRST
  LOOP
    -- 1337 (#3087): a spent budget ends the call. The maintenance cycle closes one epoch per call, so the lanes after the
    -- one that took it are visited by the next call, never probed by this one. The budget counts epochs read: one found
    -- blocked was read whole to find it so.
    EXIT WHEN v_reads >= p_max_epochs;
    -- 1337 (#3087): a lane an earlier call of the cycle found blocked is not read again this cycle.
    CONTINUE WHEN v_lane = ANY(p_skip_lanes);

    -- Pin the width on first contact with this lane.
    INSERT INTO __SCHEMA__.wh_digest_epoch_frontiers
      (origin_service_id, closed_through_epoch, epoch_width, updated_at)
    VALUES (v_lane, -1, v_default_width, p_now)
    ON CONFLICT (origin_service_id) DO NOTHING;

    SELECT f.closed_through_epoch, f.epoch_width, f.updated_at INTO v_frontier, v_width, v_frontier_updated
    FROM __SCHEMA__.wh_digest_epoch_frontiers f
    WHERE f.origin_service_id = v_lane;
    v_stalled := v_max_stall > 0
      AND v_frontier_updated < p_now - make_interval(secs => v_max_stall);

    -- The lane's settled maximum. The epoch containing it stays open: the lane keeps appending
    -- into it, so only strictly lower epochs are closure candidates.
    IF v_lane = c_zero THEN
      SELECT MAX(es.commit_sequence) INTO v_settled_max
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id IS NULL
        AND es.commit_sequence IS NOT NULL
        AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_unsettled_from);
    ELSE
      SELECT MAX(es.origin_commit_sequence) INTO v_settled_max
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id = v_lane
        AND es.origin_commit_sequence IS NOT NULL
        AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_unsettled_from);
    END IF;

    CONTINUE WHEN v_settled_max IS NULL;
    v_target := (__SCHEMA__.wh_epoch_of(v_settled_max, v_width)) - 1;

    v_epoch := v_frontier + 1;
    WHILE v_epoch <= v_target AND v_reads < p_max_epochs LOOP
      -- The redelivery guard: any UNSETTLED event inside the range means the fold would be incomplete. The frontier is
      -- contiguous, so this lane stops here for now. 1329 (#3087): the write of the epoch's fold answers it from its own
      -- read of the range, and writes nothing when one is there.
      v_reads := v_reads + 1;
      IF NOT __SCHEMA__._wh_write_epoch_fold(
               v_lane, v_epoch, v_width, p_now, v_unsettled_from) THEN
        -- #515: a stalled lane forces its FIRST blocked epoch through (once per call: the escape is a trickle, not an
        -- open gate); an unstalled blocked lane waits as before. Only this escape reads the range a second time.
        -- 1337 (#3087): a lane that waits is answered as blocked, so the cycle's later calls skip it.
        IF NOT v_stalled THEN
          blocked_lanes := array_append(blocked_lanes, v_lane);
          EXIT;
        END IF;
        v_stalled := FALSE;
        PERFORM __SCHEMA__._wh_fold_digest_epoch(v_lane, v_epoch, v_width, p_now);
      END IF;

      UPDATE __SCHEMA__.wh_digest_epoch_frontiers f
      SET closed_through_epoch = v_epoch, updated_at = p_now
      WHERE f.origin_service_id = v_lane;

      v_total := v_total + 1;
      v_epoch := v_epoch + 1;
    END LOOP;
  END LOOP;

  -- 1337 (#3087): the drifted-epoch heal (593) is no longer run here. The maintenance cycle runs it once, in its own
  -- statement beside its closures (wh_heal_queued_digest_epochs with integrity_epoch_heal_per_cycle), since the cycle
  -- now closes one epoch per call and a heal in each call would drain its budget once per epoch.
  closed := v_total;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_close_digest_epochs(TIMESTAMPTZ, INTEGER, INTEGER, UUID[]) IS
'Advances each lane''s contiguous epoch frontier, folding closable epochs from the event store. An epoch closes only when the settled max lies beyond it AND no unsettled event sits in its range (redelivery can land a fresh event with an old origin sequence). Runs on the maintenance cadence; the emit chain is untouched. 193: lanes are found from the frontiers, the digest buckets, the integrity ledger and the lane index, one index entry per lane, never by reading the event store row by row. 593 (#2572): re-checked a bounded batch of queued sealed received epochs after closing, which 1337 (#3087) moved to its own statement, run once per maintenance cycle. 1329 (#3087): an epoch''s range is read once, by the write of its fold, which also answers whether an unsettled event sits in it. 1337 (#3087): a call stops at its budget, visiting no lane after it; the maintenance cycle calls it once per epoch. 1337 (#3087): the budget counts epochs read, closed or found blocked; lanes in p_skip_lanes are not visited, and the lanes found blocked are answered in blocked_lanes, so a maintenance cycle reads each once.';

-- ── _wh_cut_awaits_seal: last word 981, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- Whether a cut of the streams (at or below p_through_version; NULL: whole streams) must wait for the seal. Only when
-- integrity_cut_waits_for_seal is on. An event the digest counts must sit below its lane's sealed frontier; a received
-- one also below this service's verified seal for its origin, when it audits that origin (560: known, with a request
-- address); a local one, with integrity_cut_waits_for_consumers on, also below the lowest seal a consumer reported in the
-- last 7 days. 801: a received event with no origin position waits for it while its origin is audited here; from an
-- origin nothing audits it does not (557, 560). 981: "below" means at every lane position the row has: its stored
-- sequence and, for a row counted at an inherited place, that place.
-- <docs>resilience/stream-integrity#a-cut-waits-for-the-seal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutAtTheLanePositionSqlTests.cs:Archive_OfAReceivedRowCountedAboveTheSeal_WaitsForTheSeal_ThoughItIsStoredBelowItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutAtTheLanePositionSqlTests.cs:Truncate_OfALocalRowCountedAboveAConsumersSeal_WaitsForIt_ThoughItIsStoredBelowItAsync</tests>
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Archive_OfAReceivedEventWithNoPosition_FromAnAuditedOrigin_WaitsForIt_AndTheClosedWindowAnswersTheSameAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Archive_OfAReceivedEventWithNoPosition_FromAnOriginNothingAudits_IsNotHeld_AsItsSealIsNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Record_OfACutHeldForAPosition_NamesTheOrigin_StaysHeldOnAnUnknownAnswer_AndLetsGoOnceExcludedAsync</tests>
-- <docs>resilience/stream-integrity#a-cut-waits-for-the-seal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_OfAPositionedEventFromAnOriginThisServiceNeverAudits_IsNotHeldByItsSealAtZeroAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_OfAPositionedEventFromAnAuditedOrigin_IsStillHeldByItsSealAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_OfAPositionedEventFromAKnownOriginWithNoRequestAddress_IsNotHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_FromAnUnauditedOrigin_StillWaitsForItsLanesSealedFrontierAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnpositionedReceivedHistorySqlTests.cs:Truncate_OfReceivedHistoryWithNoOriginSequence_IsNotHeld_EvenWithNothingSealedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnpositionedReceivedHistorySqlTests.cs:Truncate_OfLocalHistoryTheStamperHasNotSequenced_IsStillHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Truncate_OfLocalHistory_WaitsForEveryConsumersReportedSeal_OnlyWhenThatSettingIsOnAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_cut_awaits_seal(p_stream_ids UUID[], p_through_version BIGINT)
RETURNS BOOLEAN AS $$
DECLARE
  v_gate BOOLEAN;
  v_consumers BOOLEAN;
  v_lowest_consumer BIGINT;
BEGIN
  SELECT (s.setting_value = 'true') INTO v_gate
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_cut_waits_for_seal';
  IF NOT COALESCE(v_gate, FALSE) THEN
    RETURN FALSE;
  END IF;

  SELECT (s.setting_value = 'true') INTO v_consumers
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_cut_waits_for_consumers';
  IF COALESCE(v_consumers, FALSE) THEN
    SELECT MIN(c.sealed_through) INTO v_lowest_consumer
    FROM __SCHEMA__.wh_integrity_consumer_seals c
    WHERE c.reported_at >= NOW() - INTERVAL '7 days';
  END IF;

  RETURN EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_digest_epoch_frontiers f
      ON f.origin_service_id = COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid)
    LEFT JOIN __SCHEMA__.wh_integrity_seals s ON s.origin_service_id = es.origin_service_id
    -- 560 (#2544): this service's seal for an origin counts only while this service audits that origin.
    LEFT JOIN __SCHEMA__.wh_integrity_known_origins k
      ON k.origin_service_id = es.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
    WHERE es.stream_id = ANY(p_stream_ids)
      AND (p_through_version IS NULL OR es.version <= p_through_version)
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (
        -- 801 (#2700): a received event with no origin position waits for it while its origin is audited here: the fill
        -- asks that origin, and a cut before the answer would leave every closed window the event belongs to short.
        (es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL AND k.origin_service_id IS NOT NULL)
        OR (
          -- 557 (#2529): otherwise it is never sealed, so the seal has nothing to wait for; its cut is carried and recorded.
          NOT (es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL)
          AND (
            f.origin_service_id IS NULL
            OR CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END IS NULL
            -- 981: at every lane position the row has, its stored sequence and the place it is counted at.
            OR GREATEST(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END,
                        es.supersede_slot_at)
                 >= __SCHEMA__.wh_epoch_start(f.closed_through_epoch + 1, f.epoch_width)
            OR (es.origin_service_id IS NOT NULL AND s.sealed_through IS NOT NULL AND k.origin_service_id IS NOT NULL
                AND GREATEST(es.origin_commit_sequence, es.supersede_slot_at) >= s.sealed_through)
            OR (es.origin_service_id IS NULL AND v_lowest_consumer IS NOT NULL
                AND GREATEST(es.commit_sequence, es.supersede_slot_at) >= v_lowest_consumer)))));
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_cut_awaits_seal(UUID[], BIGINT) IS
  '460 (#2363): whether a cut of the streams must wait: integrity_cut_waits_for_seal on and an event the digest counts at or above its lane''s sealed frontier, a received one at or above this service''s seal for its origin, or (integrity_cut_waits_for_consumers) a local one at or above the lowest seal a consumer reported in 7 days. 560 (#2544): the seal counts only for an origin this service audits. 801 (#2700): a received event with no origin position waits for it while its origin is audited here; from an origin nothing audits it never waits (557), and its cut is carried and recorded for placing. 981: a row is compared at its stored sequence and at the place it is counted at (supersede_slot_at), whichever is higher.';

-- ── _wh_fold_digest_epoch: last word 1329, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#a-rewrite-re-verifies-only-the-ranges-it-reached</docs>
-- <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ASealedEpochRefold_RecordsTheEpochsRange_ForTheTypesItChangedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:AnOwnEventMovedBackIntoASealedEpoch_RecordsOnlyItsTypeWithTheGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:ARefoldThatChangesNoBucket_NamesNoTypeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AnExplicitRefoldAfterTheChange_LeavesNothingForTheCommitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Refold_OfASealedLocalEpoch_NotesTheEpochsStartAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:ClosingANewEpoch_IsNoRewrite_AndNotesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_fold_digest_epoch(
  p_lane      UUID,
  p_epoch     BIGINT,
  p_width     BIGINT,
  p_closed_at TIMESTAMPTZ
) RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_old_rows  TEXT[];
  v_old_types TEXT[];
  v_new_rows  TEXT[];
  v_new_types TEXT[];
  v_changed   TEXT[];
BEGIN
  IF p_lane = __EMPTY_UUID__::uuid
     AND p_epoch <= (SELECT f.closed_through_epoch FROM __SCHEMA__.wh_digest_epoch_frontiers f WHERE f.origin_service_id = p_lane) THEN
    -- 1172 (#2964): the rows before and after, compared bucket for bucket.
    WITH gone AS (
      DELETE FROM __SCHEMA__.wh_digest_epochs
      WHERE origin_service_id = p_lane AND epoch_id = p_epoch
      RETURNING scope_tenant, event_type, digest_lo, digest_hi, event_count
    )
    SELECT array_agg((g.scope_tenant, g.event_type, g.digest_lo, g.digest_hi, g.event_count)::text), array_agg(g.event_type)
    INTO v_old_rows, v_old_types
    FROM gone g;

    WITH put AS (
      INSERT INTO __SCHEMA__.wh_digest_epochs
        (origin_service_id, scope_tenant, event_type, epoch_id, digest_lo, digest_hi, event_count, closed_at)
      SELECT p_lane, b.b_tenant, b.b_type, p_epoch, b.b_lo, b.b_hi, b.b_cnt, p_closed_at
      FROM __SCHEMA__._wh_epoch_buckets(p_lane, p_epoch, p_width) b
      RETURNING scope_tenant, event_type, digest_lo, digest_hi, event_count
    )
    SELECT array_agg((p.scope_tenant, p.event_type, p.digest_lo, p.digest_hi, p.event_count)::text), array_agg(p.event_type)
    INTO v_new_rows, v_new_types
    FROM put p;

    SELECT array_agg(DISTINCT d.t ORDER BY d.t) INTO v_changed
    FROM (
      (SELECT o.r, o.t FROM unnest(v_old_rows, v_old_types) AS o(r, t)
       EXCEPT SELECT n.r, n.t FROM unnest(v_new_rows, v_new_types) AS n(r, t))
      UNION
      (SELECT n.r, n.t FROM unnest(v_new_rows, v_new_types) AS n(r, t)
       EXCEPT SELECT o.r, o.t FROM unnest(v_old_rows, v_old_types) AS o(r, t))
    ) d;

    -- 1250 (#3024): over the epoch's range only; no bucket changed names no type (an empty array, not unknown types).
    PERFORM __SCHEMA__._wh_note_origin_rewrite_range(
      __SCHEMA__.wh_epoch_start(p_epoch, p_width), __SCHEMA__.wh_epoch_start(p_epoch + 1, p_width), COALESCE(v_changed, ARRAY[]::text[]));

    -- 592 (#2572): folded now, after every write of this transaction so far.
    DELETE FROM __SCHEMA__.wh_sealed_epoch_touches t
    WHERE t.txid = txid_current() AND t.origin_service_id = p_lane AND t.epoch_id = p_epoch;
  ELSE
    -- 1329 (#3087): the one write of an epoch's fold from one read of its range, which also clears the touch (592).
    PERFORM __SCHEMA__._wh_write_epoch_fold(p_lane, p_epoch, p_width, p_closed_at, NULL);
  END IF;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_fold_digest_epoch IS
'Internal: (re)writes one epoch''s bucket rows from the canonical fold (_wh_epoch_buckets). 408 (#2262): refolding a sealed epoch of the local lane notes its first position as rewritten. 592 (#2572): clears this transaction''s touch of the epoch, so its commit does not fold it again. 1172 (#2964): and notes the types whose bucket digest the refold changed, at that position. #3024: over the epoch''s range. 1329 (#3087): an epoch it does not refold as a rewrite is written by _wh_write_epoch_fold.';

-- ── _wh_forget_verified_placement: last word 1177, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- The placement follows its event. A held row that changes or goes loses its placement: the held totals get back what
-- the placement took (the held-fold trigger has just removed or re-added the row as it now stands), and the sealed epoch
-- that counted it refolds at commit.
-- -- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:APlacedEvent_ThatChanges_IsForgotten_ItsSealedEpochRefolds_AndTheHeldTotalsStayExactAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_forget_verified_placement() RETURNS TRIGGER AS $$
DECLARE
  v_origin UUID;
  v_tenant TEXT;
  v_type   TEXT;
  v_epoch  BIGINT;
  v_width  BIGINT;
BEGIN
  DELETE FROM __SCHEMA__.wh_verified_placements p WHERE p.event_id = OLD.event_id
  RETURNING p.origin_service_id, p.scope_tenant, p.event_type, p.epoch_id, p.epoch_width
  INTO v_origin, v_tenant, v_type, v_epoch, v_width;
  IF v_origin IS NULL THEN
    RETURN NULL;
  END IF;
  INSERT INTO __SCHEMA__.wh_unsequenced_digest_changes
    (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
  VALUES (v_origin, v_tenant, v_type, __SCHEMA__._wh_digest_lane(OLD.event_id, 0), __SCHEMA__._wh_digest_lane(OLD.event_id, 1), 1);
  PERFORM __SCHEMA__._wh_touch_sealed_epochs(ARRAY[v_origin], ARRAY[__SCHEMA__.wh_epoch_start(v_epoch, v_width)]);
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_forget_verified_placement() IS
'Internal (1176, #2979): the row trigger that forgets the placement of a held event that changed or went, gives the held totals back what the placement took, and touches its sealed epoch for the commit refold.';

-- ── wh_full_history_compare_start: last word 458, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- Where the full-history compare's ask to an origin starts.
-- <docs>resilience/stream-integrity#full-history-compare</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTableSqlTests.Slices.cs:TheAsksStart_IsTheOldestEpochSealedWithinTheLookback_NeverAboveTheSealAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_full_history_compare_start(
  p_origin UUID, p_lookback INTERVAL, p_epoch_width BIGINT, p_seal BIGINT
) RETURNS BIGINT
LANGUAGE sql STABLE
AS $$
  SELECT LEAST(p_seal, COALESCE(__SCHEMA__.wh_epoch_start(MIN(s.epoch_id), p_epoch_width), p_seal))
  FROM __SCHEMA__.wh_digest_epoch_seals s
  WHERE s.origin_service_id = p_origin AND s.sealed_at >= NOW() - p_lookback;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_full_history_compare_start(UUID, INTERVAL, BIGINT, BIGINT) IS
'#2361: the sequence the full-history compare asks an origin from: the oldest epoch of its lane sealed within the lookback, never above the seal.';

-- ── wh_give_back_unreturned_removed: last word 1319, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- One row per group it took: given-back (written), undecided (queued for the rebuild from the archive) or unbalanced
-- (the precondition failed: nothing written, the records kept). events = the group's recorded events.
-- <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:ADoubledEventCutWithoutItsPosition_IsGivenBackFromTheOpenWindow_NotFromTheEpochItsPositionNowNamesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:AGroupWhoseEpochsDecideByDigest_GivesEachEventBackWhereItsRemovalSits_AndVerifiesTheTotalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:AGroupItCannotDecide_IsRebuiltFromTheArchive_AndVerifiedBeforeItIsWrittenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_give_back_unreturned_removed(p_limit INTEGER, p_now TIMESTAMPTZ)
RETURNS TABLE(outcome TEXT, origin_service_id UUID, scope_tenant TEXT, event_type TEXT, events INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_group RECORD;
  v_parts RECORD;
  v_width BIGINT;
  v_outcome TEXT;
  v_n INTEGER;
  v_bad INTEGER;
  v_ids UUID[];        -- the plan: each recorded event, where its removal sits, and whether that was decided
  v_epochs BIGINT[];
  v_decided BOOLEAN[];
BEGIN
  FOR v_group IN
    SELECT g.o, g.t, g.ty
    FROM (
      SELECT DISTINCT u.origin_service_id AS o, u.scope_tenant AS t, u.event_type AS ty
      FROM __SCHEMA__.wh_unreturned_removed_events u
    ) g
    WHERE NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_doubled_digest_buckets m
        WHERE m.origin_service_id = g.o AND m.scope_tenant = g.t AND m.event_type = g.ty AND m.refused_reason IS NULL)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_removed_rebuilds b
        WHERE b.origin_service_id = g.o AND b.scope_tenant = g.t AND b.event_type = g.ty)
    ORDER BY g.o, g.t, g.ty
    LIMIT GREATEST(p_limit, 0)
  LOOP
    v_width := __SCHEMA__._wh_epoch_width(v_group.o);
    -- Every writer of the group's removed rows (a cut, a placement, a restore) waits while the group is decided.
    PERFORM 1 FROM __SCHEMA__.wh_digest_epoch_removed r
    WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty
    ORDER BY r.epoch_id
    FOR UPDATE;
    SELECT COUNT(*)::int INTO v_n FROM __SCHEMA__.wh_unreturned_removed_events u
    WHERE u.origin_service_id = v_group.o AND u.scope_tenant = v_group.t AND u.event_type = v_group.ty;

    SELECT * INTO v_parts FROM __SCHEMA__._wh_removed_group_parts(v_group.o, v_group.t, v_group.ty);
    IF v_parts.live_streams > 0
       OR v_parts.removed_n <> v_parts.carried_n + v_parts.recorded_n
       OR v_parts.removed_lo <> v_parts.carried_lo # v_parts.recorded_lo
       OR v_parts.removed_hi <> v_parts.carried_hi # v_parts.recorded_hi THEN
      RETURN QUERY SELECT 'unbalanced'::text, v_group.o, v_group.t, v_group.ty, v_n;
      CONTINUE;
    END IF;

    -- Where each recorded event's removal sits: decided per epoch its position names, by digest; an event with no
    -- position, or whose epoch's row is exactly its placement records, at -1.
    WITH ghosts AS (
      SELECT u.digest_id,
             __SCHEMA__.wh_epoch_of(COALESCE(es.supersede_slot_at,
                      CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END), v_width) AS epoch,
             es.event_id IS NOT NULL AS live
      FROM __SCHEMA__.wh_unreturned_removed_events u
      LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.event_id
      WHERE u.origin_service_id = v_group.o AND u.scope_tenant = v_group.t AND u.event_type = v_group.ty
    ),
    per_epoch AS (
      SELECT g.epoch,
             bit_xor(__SCHEMA__._wh_digest_lane(g.digest_id, 0)) AS lo, bit_xor(__SCHEMA__._wh_digest_lane(g.digest_id, 1)) AS hi,
             COUNT(*)::int AS n
      FROM ghosts g WHERE g.epoch IS NOT NULL GROUP BY 1
    ),
    decided AS (
      SELECT x.epoch,
             CASE
               WHEN (COALESCE(r.removed_lo, 0) # pl.lo) = x.lo AND (COALESCE(r.removed_hi, 0) # pl.hi) = x.hi
                    AND COALESCE(r.removed_count, 0) - pl.n = x.n THEN x.epoch
               WHEN COALESCE(r.removed_lo, 0) = pl.lo AND COALESCE(r.removed_hi, 0) = pl.hi
                    AND COALESCE(r.removed_count, 0) = pl.n THEN -1
             END AS sits_at
      FROM per_epoch x
      LEFT JOIN __SCHEMA__.wh_digest_epoch_removed r
        ON r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty AND r.epoch_id = x.epoch
      CROSS JOIN LATERAL (
        SELECT COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(c.digest_id, 0)), 0) AS lo,
               COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(c.digest_id, 1)), 0) AS hi,
               COUNT(*)::int AS n
        FROM __SCHEMA__.wh_unplaced_carried_events c
        WHERE c.origin_service_id = v_group.o AND c.scope_tenant = v_group.t AND c.event_type = v_group.ty
          AND c.placed_position IS NOT NULL AND __SCHEMA__.wh_epoch_of(c.placed_position, v_width) = x.epoch
      ) pl
    )
    SELECT array_agg(g.digest_id ORDER BY g.digest_id),
           array_agg(CASE WHEN g.epoch IS NULL THEN -1 ELSE d.sits_at END ORDER BY g.digest_id),
           array_agg(g.live AND (g.epoch IS NULL OR d.sits_at IS NOT NULL) ORDER BY g.digest_id)
      INTO v_ids, v_epochs, v_decided
    FROM ghosts g
    LEFT JOIN decided d ON d.epoch = g.epoch;

    -- Every epoch it takes from must then hold exactly what its records name: a placed epoch its placement records, epoch
    -- -1 the carried events not placed yet.
    SELECT COUNT(*)::int INTO v_bad
    FROM (
      SELECT p.epoch,
             bit_xor(__SCHEMA__._wh_digest_lane(p.digest_id, 0)) AS lo, bit_xor(__SCHEMA__._wh_digest_lane(p.digest_id, 1)) AS hi,
             COUNT(*)::int AS n
      FROM unnest(v_ids, v_epochs, v_decided) AS p(digest_id, epoch, decided)
      WHERE p.decided
      GROUP BY 1
    ) x
    LEFT JOIN __SCHEMA__.wh_digest_epoch_removed r
      ON r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty AND r.epoch_id = x.epoch
    CROSS JOIN LATERAL (
      SELECT COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(c.digest_id, 0)), 0) AS lo,
             COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(c.digest_id, 1)), 0) AS hi,
             COUNT(*)::int AS n
      FROM __SCHEMA__.wh_unplaced_carried_events c
      WHERE c.origin_service_id = v_group.o AND c.scope_tenant = v_group.t AND c.event_type = v_group.ty
        AND CASE WHEN c.placed_position IS NULL THEN -1 ELSE __SCHEMA__.wh_epoch_of(c.placed_position, v_width) END = x.epoch
    ) rec
    WHERE (COALESCE(r.removed_lo, 0) # x.lo) <> rec.lo OR (COALESCE(r.removed_hi, 0) # x.hi) <> rec.hi
       OR COALESCE(r.removed_count, 0) - x.n <> rec.n;

    IF false = ANY(v_decided) OR v_bad > 0 THEN
      INSERT INTO __SCHEMA__.wh_removed_rebuilds (origin_service_id, scope_tenant, event_type, queued_at)
      VALUES (v_group.o, v_group.t, v_group.ty, p_now)
      ON CONFLICT ON CONSTRAINT wh_removed_rebuilds_pkey DO NOTHING;
      RETURN QUERY SELECT 'undecided'::text, v_group.o, v_group.t, v_group.ty, v_n;
      CONTINUE;
    END IF;

    UPDATE __SCHEMA__.wh_digest_epoch_removed r
    SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n,
        updated_at = p_now
    FROM (
      SELECT p.epoch,
             bit_xor(__SCHEMA__._wh_digest_lane(p.digest_id, 0)) AS lo, bit_xor(__SCHEMA__._wh_digest_lane(p.digest_id, 1)) AS hi,
             COUNT(*)::int AS n
      FROM unnest(v_ids, v_epochs) AS p(digest_id, epoch) GROUP BY 1
    ) x
    WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty AND r.epoch_id = x.epoch;

    DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
    WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty
      AND r.removed_count <= 0 AND r.removed_lo = 0 AND r.removed_hi = 0;

    -- Each sealed epoch a removal left is refolded, as a placement or a restore refolds the epoch it changes.
    PERFORM __SCHEMA__._wh_refold_epoch_if_drifted(v_group.o, x.epoch, f.epoch_width, p_now)
    FROM (SELECT DISTINCT p.epoch FROM unnest(v_epochs) AS p(epoch) WHERE p.epoch >= 0) x
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = v_group.o
    WHERE x.epoch <= f.closed_through_epoch
    ORDER BY x.epoch;

    DELETE FROM __SCHEMA__.wh_unreturned_removed_events u
    WHERE u.origin_service_id = v_group.o AND u.scope_tenant = v_group.t AND u.event_type = v_group.ty;

    -- The group balances again: a finding it carried is cleared by the same check that recorded it.
    PERFORM 1 FROM __SCHEMA__.wh_check_removed_row_group(v_group.o, v_group.t, v_group.ty, p_now);

    RETURN QUERY SELECT 'given-back'::text, v_group.o, v_group.t, v_group.ty, v_n;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_give_back_unreturned_removed(INTEGER, TIMESTAMPTZ) IS
  '1319 (#3074): for at most p_limit groups whose recorded events (1312) wait and whose marked buckets are repaired: verifies the group balances, decides by digest where each recorded event''s removal sits (the epoch its position names, or -1), verifies every epoch it takes from then holds exactly what its records name, and only then takes them out, refolds the sealed epochs and deletes the records. Undecided groups are queued for the rebuild from the archive; unbalanced ones keep their records. One row per group taken.';

-- ── _wh_integrity_move_origins: last word 985, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ARowMovedToTheOwner_ReturnsToTheWriterItsFirstHopNames_AndForgetsTheOwnersUnknownAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WriterAnsweredOriginSqlTests.cs:ReturnDisowned_MovesWhatTheOwnerDisowned_ToItsAnswerer_AndNothingElseAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_move_origins(
  p_ids UUID[],
  p_streams UUID[],
  p_tenants TEXT[],
  p_types TEXT[],
  p_from UUID[],
  p_to UUID[],
  p_sequences BIGINT[],
  p_digested BOOLEAN[],
  p_marks BOOLEAN[]
) RETURNS VOID AS $$
DECLARE
  r_epoch RECORD;
BEGIN
  -- The streams' append locks, in the emit chain's order, so a concurrent fold of the same bucket waits for this one.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
  FROM (SELECT DISTINCT u.sid FROM unnest(p_streams) AS u(sid) ORDER BY 1) s;

  -- 985 (#2867): a fan-out child moved on its first hop's word keeps the mark (AnsweredByWriter, 512), so that word
  -- still counts once the move has forgotten the disowning answer.
  UPDATE __SCHEMA__.wh_event_store es
  SET origin_service_id = m.owner_id, origin_commit_sequence = NULL,
      flags = CASE WHEN m.mark THEN COALESCE(es.flags, 0) | 512 ELSE es.flags END
  FROM unnest(p_ids, p_to, p_marks) AS m(event_id, owner_id, mark)
  WHERE es.event_id = m.event_id;

  -- Digests: every lane leaves the wrong origin's bucket and joins the owner's, through the one fold helper.
  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(m.from_origin), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
    array_agg(m.event_id), 'unfold', now())
  FROM unnest(p_ids, p_streams, p_tenants, p_types, p_from, p_digested)
    AS m(event_id, stream_id, tenant_scope, event_type, from_origin, digested)
  WHERE m.digested;
  DELETE FROM __SCHEMA__.wh_stream_digests d
  USING (SELECT DISTINCT u.from_origin FROM unnest(p_from) AS u(from_origin)) f
  WHERE d.origin_service_id = f.from_origin
    AND d.event_count <= 0
    AND d.stream_id = ANY(p_streams);
  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(m.owner_id), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
    array_agg(m.event_id), 'fold', now())
  FROM unnest(p_ids, p_streams, p_tenants, p_types, p_to, p_digested)
    AS m(event_id, stream_id, tenant_scope, event_type, owner_id, digested)
  WHERE m.digested;

  -- The wrong origin's sealed epochs that held a moved event, each once, by its old origin sequence. The owner's lane
  -- holds the moved events without a sequence, so none of its epochs changed.
  FOR r_epoch IN
    SELECT DISTINCT m.from_origin AS lane, __SCHEMA__.wh_epoch_of(m.origin_sequence, f.epoch_width) AS epoch, f.epoch_width AS width
    FROM unnest(p_from, p_sequences, p_digested) AS m(from_origin, origin_sequence, digested)
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = m.from_origin
    WHERE m.digested AND m.origin_sequence IS NOT NULL AND m.origin_sequence >= 0
      AND __SCHEMA__.wh_epoch_of(m.origin_sequence, f.epoch_width) <= f.closed_through_epoch
    ORDER BY 1, 2
  LOOP
    PERFORM __SCHEMA__._wh_fold_digest_epoch(r_epoch.lane, r_epoch.epoch, r_epoch.width, now());
  END LOOP;

  -- Both lanes' ledger buckets the moved rows touched changed on this side: their ladders start afresh.
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET unhealable_at = NULL, exhausted_at = NULL, answer_pending_until = NULL, answered_at = NULL, repair_attempts = 0
  FROM (
    SELECT m.lane, m.tenant_scope, m.event_type, m.stream_id
    FROM unnest(p_to, p_tenants, p_types, p_streams) AS m(lane, tenant_scope, event_type, stream_id)
    UNION
    SELECT m.lane, m.tenant_scope, m.event_type, m.stream_id
    FROM unnest(p_from, p_tenants, p_types, p_streams) AS m(lane, tenant_scope, event_type, stream_id)
    UNION
    SELECT m.lane, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
    FROM unnest(p_to, p_tenants, p_types) AS m(lane, tenant_scope, event_type)
    UNION
    SELECT m.lane, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
    FROM unnest(p_from, p_tenants, p_types) AS m(lane, tenant_scope, event_type)
  ) k(lane, tenant_scope, event_type, stream_id)
  WHERE l.origin_service_id = k.lane AND l.tenant_scope = k.tenant_scope
    AND l.event_type = k.event_type AND l.stream_id = k.stream_id;
END;
$$ LANGUAGE plpgsql;

-- ── wh_integrity_reattribute_origins: last word 1254, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#re-attribution</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_ARowAnotherServiceOwns_TakesTheOwnerAsOrigin_AndItsDigestMovesLanesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_AFirstHopWithoutAServiceIdentity_FollowsOwnershipAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_AFirstHopNamingAThirdService_IsLeftAndCountedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_ATypeWithNoKnownOwner_IsCountedAsUnattributedAndLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_AnEphemeralRow_TakesItsOwnerWithoutTouchingDigestsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_ReArmsTheOwnersLedgerBucketsTheRowsLandIn_AndNoOthersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_IntoASealedLocalEpoch_RefoldsIt_AndAdvancesTheOriginGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_FromAStaleCursor_MovesNothingAndReportsNotAdvancedAsync</tests>
-- <docs>resilience/stream-integrity#events-written-here-stay-local</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Reattribute_AnEventWrittenHere_WhoseSlimRowRecordsNoService_StaysLocalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Reattribute_AnEventWrittenHere_WhoseStagedFormNamesThisService_IsLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Reattribute_AnEventWrittenHere_WhoseRouteNamesThisService_IsLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Reattribute_HistoryWhoseRouteNamesTheOwner_TakesTheOwnerAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:Reattribution_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_reattribute_origins(
  p_after BIGINT,
  p_through BIGINT,
  p_event_types TEXT[],
  p_owner_ids UUID[],
  p_owner_names TEXT[]
) RETURNS TABLE(reattributed_count INTEGER, hop_disagreement_count INTEGER, unattributed_count INTEGER, advanced BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  c_flag_ephemeral CONSTANT INTEGER := 8;      -- EventFlags.Ephemeral (1 << 3)
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  c_field_route_id CONSTANT TEXT := 'rid';    -- 285: the route id every route-stamping write path adds to the row
  c_unknown_service CONSTANT TEXT := 'unknown';  -- ServiceInstanceInfo.Unknown, lower-cased: no service identity
  v_moved INTEGER := 0;
  v_disagreed INTEGER := 0;
  v_unattributed INTEGER := 0;
  v_ids UUID[];
  v_streams UUID[];
  v_tenants TEXT[];
  v_types TEXT[];
  v_owners UUID[];
  v_sequences BIGINT[];
  v_digested BOOLEAN[];
  v_min BIGINT;
  v_max BIGINT;
  v_width BIGINT;
BEGIN
  IF cardinality(p_event_types) IS DISTINCT FROM cardinality(p_owner_ids)
     OR cardinality(p_event_types) IS DISTINCT FROM cardinality(p_owner_names) THEN
    RAISE EXCEPTION 'wh_integrity_reattribute_origins: % event types, % owner ids and % owner names must pair by position',
      cardinality(p_event_types), cardinality(p_owner_ids), cardinality(p_owner_names);
  END IF;

  -- The cursor compare-and-swap first: it also serializes overlapping passes on the state row.
  UPDATE __SCHEMA__.wh_integrity_reattribution r
  SET through_commit_sequence = p_through, updated_at = now()
  WHERE r.singleton AND r.through_commit_sequence = p_after AND p_through >= p_after;
  IF NOT FOUND THEN
    RETURN QUERY SELECT 0, 0, 0, false;
    RETURN;
  END IF;

  -- The batch's candidates, held in parallel arrays rather than a temp table: no catalog churn per call. Only the rows
  -- that move are kept; the left ones are only counted.
  SELECT
    COUNT(*) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    COUNT(*) FILTER (WHERE c.owner_id IS NOT NULL AND c.disagreed),
    COUNT(*) FILTER (WHERE c.owner_id IS NULL),
    array_agg(c.event_id) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.stream_id) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.tenant_scope) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.event_type) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.owner_id) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.local_sequence) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.digested) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here)
    INTO v_moved, v_disagreed, v_unattributed, v_ids, v_streams, v_tenants, v_types, v_owners, v_sequences, v_digested
  FROM (
    SELECT
      es.event_id,
      es.stream_id,
      COALESCE(es.scope ->> 't', '') AS tenant_scope,
      es.event_type,
      t.owner_id,
      es.commit_sequence AS local_sequence,
      COALESCE(fh.service IS NOT NULL AND fh.service <> c_unknown_service
               AND fh.service <> lower(btrim(t.owner_name)), false) AS disagreed,
      -- 594 (#2573): a row written by a route-stamping path whose first hop records no service anywhere is this
      -- service's own: left in the local lane, as a row of an owned type is.
      COALESCE(fh.service IS NULL AND fh.routed, false) AS written_here,
      __DIGEST_ELIGIBLE_V2__(es) AS digested
    FROM __SCHEMA__.wh_event_store es
    JOIN unnest(p_event_types, p_owner_ids, p_owner_names) AS t(event_type, owner_id, owner_name)
      ON t.event_type = es.event_type
    -- The first hop's service, read only for a row with a known owner to cross-check: a primary-key probe of the body.
    LEFT JOIN LATERAL (
      -- 594 (#2573): the first hop's service wherever it is kept (the row, its staged full form, its route), and whether
      -- the row was written by a path that stamps a route id: such a row recording no service was written here.
      SELECT __SCHEMA__._wh_first_hop_service(eb.event_id, eb.metadata) AS service,
             eb.metadata ? c_field_route_id AS routed
      FROM (SELECT eb0.event_id, eb0.metadata
            FROM __SCHEMA__.wh_event_body eb0
            WHERE eb0.event_id = es.event_id AND t.owner_id IS NOT NULL) eb
    ) fh ON true
    WHERE es.commit_sequence > p_after
      AND es.commit_sequence <= p_through
      AND es.origin_service_id IS NULL
  ) c;

  IF v_moved > 0 THEN
    -- The streams' append locks, in the emit chain's order, so a concurrent fold of the same bucket waits for this one.
    PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
    FROM (SELECT DISTINCT u.sid FROM unnest(v_streams) AS u(sid) ORDER BY 1) s;

    -- 1254 (#3046): where the moved rows sit above this service's sealed end, noted before they leave its lane; no
    -- epoch's refold records that part of the change.
    PERFORM __SCHEMA__._wh_note_local_rows_rewritten(v_ids);

    UPDATE __SCHEMA__.wh_event_store es
    SET origin_service_id = m.owner_id
    FROM unnest(v_ids, v_owners) AS m(event_id, owner_id)
    WHERE es.event_id = m.event_id;

    -- Digests: XOR is self-inverse, so a moved event's hash leaves the local bucket and joins its owner's.
    -- 336 (#2106): every lane leaves the local bucket and joins the owner's through the one fold helper.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(__EMPTY_UUID__::uuid), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
      array_agg(m.event_id), 'unfold', now())
    FROM unnest(v_ids, v_streams, v_tenants, v_types, v_digested) AS m(event_id, stream_id, tenant_scope, event_type, digested)
    WHERE m.digested;
    DELETE FROM __SCHEMA__.wh_stream_digests d
    WHERE d.origin_service_id = __EMPTY_UUID__::uuid
      AND d.event_count <= 0
      AND d.stream_id = ANY(v_streams);

    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(m.owner_id), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
      array_agg(m.event_id), 'fold', now())
    FROM unnest(v_ids, v_streams, v_tenants, v_types, v_owners, v_digested)
      AS m(event_id, stream_id, tenant_scope, event_type, owner_id, digested)
    WHERE m.digested;

    -- Sealed local epochs over the moved events, by local sequence. The owner's lane has no sequence for them.
    SELECT MIN(m.local_sequence), MAX(m.local_sequence) INTO v_min, v_max
    FROM unnest(v_sequences, v_digested) AS m(local_sequence, digested)
    WHERE m.digested AND m.local_sequence IS NOT NULL;
    SELECT f.epoch_width INTO v_width
    FROM __SCHEMA__.wh_digest_epoch_frontiers f
    WHERE f.origin_service_id = __EMPTY_UUID__::uuid;
    IF v_min IS NOT NULL AND v_width IS NOT NULL
       AND __SCHEMA__.refold_digest_epochs(__EMPTY_UUID__::uuid, __SCHEMA__.wh_epoch_of(v_min, v_width), __SCHEMA__.wh_epoch_of(v_max, v_width)) > 0 THEN
      PERFORM __SCHEMA__._wh_bump_origin_generation();
    END IF;
    -- 1254 (#3046): the generation records the note above when no sealed epoch was refolded; with nothing noted, it is left.
    PERFORM __SCHEMA__._wh_bump_origin_generation();

    -- The owner's ledger buckets the moved rows land in changed on this side: their ladder starts afresh.
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET unhealable_at = NULL, exhausted_at = NULL, answer_pending_until = NULL, answered_at = NULL, repair_attempts = 0
    FROM (
      SELECT m.owner_id, m.tenant_scope, m.event_type, m.stream_id
      FROM unnest(v_owners, v_tenants, v_types, v_streams) AS m(owner_id, tenant_scope, event_type, stream_id)
      UNION
      SELECT m.owner_id, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
      FROM unnest(v_owners, v_tenants, v_types) AS m(owner_id, tenant_scope, event_type)
    ) k(owner_id, tenant_scope, event_type, stream_id)
    WHERE l.origin_service_id = k.owner_id AND l.tenant_scope = k.tenant_scope
      AND l.event_type = k.event_type AND l.stream_id = k.stream_id;
  END IF;

  RETURN QUERY SELECT v_moved, v_disagreed, v_unattributed, true;
END;
$$ LANGUAGE plpgsql;

-- ── wh_integrity_seal_reading: last word 492, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_seal_reading');
-- The seal reading: per lane, the sealed-through sequence, the frontier's age and the events above it (bounded); on every
-- row the seal re-check's coverage, the origin generation and the carried buckets (bounded).
-- <docs>resilience/stream-integrity#integrity-instruments</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegritySealReadingSqlTests.cs:TheReading_IsEachLanesFrontierAndAge_AndTheRecheckCoverageAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegritySealReadingSqlTests.cs:WithNoLane_OneRowCarriesTheCoverage_AndNothingSealedInTheLookbackHasNoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegritySealReadingSqlTests.cs:TheReading_CountsEachLanesOpenWindow_ReadsTheGeneration_AndCountsCarriedBucketsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_seal_reading(
  p_lookback_seconds      BIGINT,
  p_recheck_every_seconds BIGINT,
  p_now                   TIMESTAMPTZ,
  p_cap                   INTEGER
)
RETURNS TABLE (
  origin_service_id  UUID,
  sealed_through     BIGINT,
  age_seconds        DOUBLE PRECISION,
  open_window_events BIGINT,
  open_window_capped BOOLEAN,
  recheck_coverage   DOUBLE PRECISION,
  origin_generation  BIGINT,
  carried_streams    BIGINT,
  carried_capped     BOOLEAN
)
LANGUAGE sql
STABLE
AS $$
  WITH coverage AS (
    SELECT CASE WHEN COUNT(*) = 0 THEN NULL
                ELSE (COUNT(*) FILTER (
                        WHERE s.rechecked_at >= p_now - make_interval(secs => p_recheck_every_seconds::DOUBLE PRECISION)
                      ))::DOUBLE PRECISION / COUNT(*)
           END AS ratio
    FROM __SCHEMA__.wh_digest_epoch_seals s
    WHERE s.sealed_at >= p_now - make_interval(secs => p_lookback_seconds::DOUBLE PRECISION)
  ),
  service AS (
    SELECT (SELECT g.setting_value::BIGINT FROM __SCHEMA__.wh_settings g
            WHERE g.setting_key = 'integrity_origin_generation') AS generation,
           (SELECT COUNT(*) FROM (
              SELECT 1 FROM __SCHEMA__.wh_stream_digests d
              WHERE d.carried_at IS NOT NULL AND d.carried_lo IS NOT NULL
              LIMIT GREATEST(p_cap, 1)::BIGINT + 1) x) AS carried
  ),
  lanes AS (
    SELECT f.origin_service_id AS lane, __SCHEMA__.wh_epoch_start(f.closed_through_epoch + 1, f.epoch_width) AS through, f.updated_at
    FROM __SCHEMA__.wh_digest_epoch_frontiers f
  )
  SELECT l.lane,
         l.through,
         GREATEST(0, EXTRACT(EPOCH FROM (p_now - l.updated_at)))::DOUBLE PRECISION,
         LEAST(w.n, GREATEST(p_cap, 1)::BIGINT),
         w.n > GREATEST(p_cap, 1),
         c.ratio,
         v.generation,
         LEAST(v.carried, GREATEST(p_cap, 1)::BIGINT),
         v.carried > GREATEST(p_cap, 1)
  FROM coverage c
  CROSS JOIN service v
  LEFT JOIN lanes l ON TRUE
  LEFT JOIN LATERAL (
    SELECT COUNT(*) AS n FROM (
      SELECT 1 FROM __SCHEMA__.wh_event_store es
      WHERE l.lane = __EMPTY_UUID__::uuid AND es.origin_service_id IS NULL AND es.commit_sequence >= l.through
      UNION ALL
      SELECT 1 FROM __SCHEMA__.wh_event_store es
      WHERE l.lane <> __EMPTY_UUID__::uuid AND es.origin_service_id = l.lane AND es.origin_commit_sequence >= l.through
      LIMIT GREATEST(p_cap, 1)::BIGINT + 1) y
  ) w ON l.lane IS NOT NULL
  ORDER BY 1;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_seal_reading(BIGINT, BIGINT, TIMESTAMPTZ, INTEGER) IS
'492 (#2365): the seal gauges'' reading. One row per lane of wh_digest_epoch_frontiers: the sequence below which every epoch is sealed, the seconds since the frontier last advanced, and the lane''s events at or above that sequence counted up to p_cap (open_window_capped when the count stopped there; the local lane by commit_sequence among events with no origin, an origin''s lane by origin_commit_sequence). On every row: the share of the epochs sealed within p_lookback_seconds re-checked within p_recheck_every_seconds (NULL when none), this service''s origin generation, and the stream digest buckets carrying a cut''s digest counted up to p_cap (carried_capped). With no lane, one row with a NULL lane carries the service-wide values. Read by the maintainer duty''s holder once per maintenance tick.';

-- ── _wh_note_local_rows_rewritten: last word 1303, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeHistoryWalkSqlTests.cs:TheWalk_ReadsTheTypeThroughItsIndex_NeverTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeHistoryWalkSqlTests.cs:TheWalk_AmongThousandsOfOtherSupersedingEvents_ReadsTheTypeThroughItsIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:RedeliveryReconcile_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:SupersedingHistoryWalk_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:ALocalRowNote_LeavesOutWhatIsSealed_AndWhatNoFoldCountsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:ALocalRowNote_OfNoRow_OrWithNothingSealed_RecordsAsMuchAsChangedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_note_local_rows_rewritten(p_event_ids UUID[])
RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_width BIGINT;
  v_through BIGINT;
  v_sealed_end BIGINT;
  v_froms BIGINT[];
  v_untils BIGINT[];
  v_types TEXT[];
  v_streams UUID[];   -- 1303: the changed rows' superseding keys, read by primary key
  v_groups TEXT[];
  v_keys TEXT[];
BEGIN
  IF COALESCE(cardinality(p_event_ids), 0) = 0 THEN
    RETURN;
  END IF;
  SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_through
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = __EMPTY_UUID__::uuid;
  v_sealed_end := CASE WHEN v_width IS NULL THEN 0 ELSE __SCHEMA__.wh_epoch_start(GREATEST(v_through, -1) + 1, v_width) END;

  -- 1303 (#3046): the changed rows' superseding keys, read by primary key: the filter names no superseding column, so
  -- no plan can answer it from the superseding group index instead.
  SELECT array_agg(es.stream_id) FILTER (WHERE es.supersede_key IS NOT NULL),
         array_agg(COALESCE(es.supersede_group, es.event_type)) FILTER (WHERE es.supersede_key IS NOT NULL),
         array_agg(es.supersede_key) FILTER (WHERE es.supersede_key IS NOT NULL)
    INTO v_streams, v_groups, v_keys
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids);

  WITH lane_rows AS (
    SELECT es.commit_sequence, es.supersede_slot_at, es.event_type, es.supersede_slot_type
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(p_event_ids) AND es.origin_service_id IS NULL AND __DIGEST_ELIGIBLE_V2__(es)
    UNION
    -- 1303 (#3046): the rows sharing those keys, in one scan of idx_event_store_superseding_group bounded by the keys'
    -- streams (its leading column) and the partial index's predicate. A join to the keys left a generic plan free to read
    -- the whole index once per changed row.
    SELECT k.commit_sequence, k.supersede_slot_at, k.event_type, k.supersede_slot_type
    FROM __SCHEMA__.wh_event_store k
    WHERE k.stream_id = ANY(v_streams)
      AND k.supersede_key IS NOT NULL
      AND (k.stream_id, COALESCE(k.supersede_group, k.event_type), k.supersede_key)
          IN (SELECT g.s, g.grp, g.k FROM unnest(v_streams, v_groups, v_keys) AS g(s, grp, k))
      AND k.origin_service_id IS NULL AND __DIGEST_ELIGIBLE_V2__(k)
  ),
  items AS (
    SELECT DISTINCT p.pos, t.ty
    FROM lane_rows r
    CROSS JOIN LATERAL (VALUES (r.commit_sequence), (r.supersede_slot_at)) AS p(pos)
    CROSS JOIN LATERAL (VALUES (r.event_type), (r.supersede_slot_type)) AS t(ty)
    WHERE p.pos IS NOT NULL AND t.ty IS NOT NULL AND p.pos >= v_sealed_end
  )
  SELECT array_agg(i.pos ORDER BY i.ty, i.pos), array_agg(i.pos + 1 ORDER BY i.ty, i.pos), array_agg(i.ty ORDER BY i.ty, i.pos)
    INTO v_froms, v_untils, v_types
  FROM items i;

  PERFORM __SCHEMA__._wh_note_origin_rewrite_ranges(v_froms, v_untils, v_types);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_note_local_rows_rewritten(UUID[]) IS
  'Internal (#3046): notes, for this transaction, the positions above the local lane''s sealed end that a change of the given events reaches: each given row in the local lane the rule counts, and each such row sharing a superseding key with one of them, at its position and its key''s place, for its type and its slot type. Called while the rows are in the lane. 1303: the keys are read by primary key, and the rows sharing them in one bounded scan of idx_event_store_superseding_group.';

-- ── _wh_place_carried_events: last word 1090, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Restore_OfPlacedAndUnplacedCarriedEvents_LeavesTheAnswerAsBeforeTheArchive_AndForgetsTheirRecordsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_place_carried_events(
  p_origin UUID, p_event_ids UUID[], p_sequences BIGINT[], p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  v_width BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_placed INTEGER;
  v_taken INTEGER;     -- the epoch -1 rows updated; read so the update runs
  v_epochs BIGINT[];
BEGIN
  WITH placed AS (
    UPDATE __SCHEMA__.wh_unplaced_carried_events u
    SET placed_position = m.seq, placed_at = p_now
    FROM unnest(p_event_ids, p_sequences) AS m(eid, seq)
    WHERE u.event_id = m.eid AND u.origin_service_id = p_origin AND u.placed_position IS NULL AND m.seq > 0
    RETURNING u.scope_tenant AS te, u.event_type AS ty, u.digest_id AS did, __SCHEMA__.wh_epoch_of(m.seq, v_width) AS epoch, m.seq AS seq
  ),
  taken AS (
    UPDATE __SCHEMA__.wh_digest_epoch_removed r
    SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n,
        updated_at = p_now
    FROM (
      SELECT p.te, p.ty, bit_xor(__SCHEMA__._wh_digest_lane(p.did, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(p.did, 1)) AS hi, COUNT(*)::int AS n
      FROM placed p GROUP BY 1, 2
    ) x
    WHERE r.origin_service_id = p_origin AND r.scope_tenant = x.te AND r.event_type = x.ty AND r.epoch_id = -1
    RETURNING 1
  ),
  given AS (
    INSERT INTO __SCHEMA__.wh_digest_epoch_removed AS r
      (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at,
       removed_from, removed_through)
    SELECT p_origin, p.te, p.ty, p.epoch,
           bit_xor(__SCHEMA__._wh_digest_lane(p.did, 0)), bit_xor(__SCHEMA__._wh_digest_lane(p.did, 1)), COUNT(*)::int, p_now,
           -- 1090 (#2961): the positions the placed events now sit at.
           MIN(p.seq), MAX(p.seq)
    FROM placed p
    GROUP BY 1, 2, 3, 4
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
      removed_lo = r.removed_lo # EXCLUDED.removed_lo,
      removed_hi = r.removed_hi # EXCLUDED.removed_hi,
      removed_count = r.removed_count + EXCLUDED.removed_count,
      -- 1090 (#2961): where the removed history sat. A row whose earlier positions were never recorded (a cut before
      -- 1090) stays unrecorded: its range is unknown, so nothing may be vouched for from it.
      removed_from = CASE WHEN r.removed_count > 0 AND r.removed_from IS NULL THEN NULL
                          ELSE LEAST(r.removed_from, EXCLUDED.removed_from) END,
      removed_through = CASE WHEN r.removed_count > 0 AND r.removed_through IS NULL THEN NULL
                             ELSE GREATEST(r.removed_through, EXCLUDED.removed_through) END,
      updated_at = EXCLUDED.updated_at
    RETURNING r.epoch_id
  )
  SELECT (SELECT COUNT(*) FROM placed)::int, (SELECT COUNT(*) FROM taken)::int,
         (SELECT array_agg(DISTINCT g.epoch_id) FROM given g)
    INTO v_placed, v_taken, v_epochs;

  DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
  WHERE r.origin_service_id = p_origin AND r.epoch_id = -1
    AND r.removed_count <= 0 AND r.removed_lo = 0 AND r.removed_hi = 0;

  PERFORM __SCHEMA__.refold_digest_epochs(p_origin, e.epoch, e.epoch)
  FROM unnest(v_epochs) AS e(epoch);
  RETURN v_placed;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_place_carried_events(UUID, UUID[], BIGINT[], TIMESTAMPTZ) IS
  '801 (#2700): places the carried events of an origin whose positions it answered: their part moves from the removed row at epoch -1 to their position''s epoch, refolded when sealed. Returns the events placed.';

-- ── _wh_placed_child_epoch_corrections: last word 1240, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- _wh_placed_child_epoch_corrections: the type-level folds' reader of the record. Per (tenant, type, epoch) of lane p_lane
-- in positions [p_since, p_until): the XOR that turns each recorded child's two hash lanes from its legacy id into its
-- origin's id (count 0), for
--   held     (p_live) a child still at the answered position, counting no superseding key, digest-eligible, of the types
--            given (NULL: every type) and stored before p_settled_before (NULL: whenever): _wh_placed_child_corrections's
--            rule; and
--   carried  a child whose row a cut removed (no row is stored under its id), with its bucket recorded and no exclusion
--            mark: a cut carries only digest-eligible events, so a child excluded before its cut was never carried. Its
--            epoch's removed row (wh_digest_epoch_removed) counts it under the legacy id, and a fold that counts that row
--            reads this with it. No settle wait: a removed row has none.
-- One read of the record's index over the range, each recorded child joined to its row by primary key.
-- <docs>resilience/stream-integrity#a-placed-child-archived-after-its-placement</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildArchivedAfterPlacement_IsStillKnown_AndEveryEpochRefoldedAfterTheCutFoldsTheOriginsIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildArchivedInAnOpenEpoch_IsReadUnderTheOriginsId_ByTheOpenWindowAndTheWindowedFoldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:ARestoredStream_IsCorrectedByItsRowsAgain_AndRefoldsAsBeforeTheCutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildRefoldChainSqlTests.cs:ADrainWriteIntoASealedEpoch_WritesNothingMore_AndReadsTheRecordAFixedNumberOfTimes_EmptyOrPopulatedAsync</tests>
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
            AND (p_settled_before IS NULL OR es.created_at < p_settled_before)
        END
  GROUP BY 1, 2, 3
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_placed_child_epoch_corrections(UUID, BIGINT, BIGINT, TEXT[], TIMESTAMPTZ, BOOLEAN) IS
'Internal (1240, #3035): the type-level folds'' reader of wh_placed_child_origin_ids. Per (tenant, type, epoch) of a lane''s range, the XOR that turns each recorded child''s hash lanes from its legacy id into its origin''s id (count 0): a child still held at its answered position (when p_live, _wh_placed_child_corrections''s rule), and a child a cut removed and carried. Read by the epoch fold and the epoch-served type folds with the removed rows they count; it writes nothing.';

-- ── _wh_read_epoch_buckets: last word 1441, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#a-placed-child-archived-after-its-placement</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildArchivedAfterPlacement_IsStillKnown_AndEveryEpochRefoldedAfterTheCutFoldsTheOriginsIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:ARestoredStream_IsCorrectedByItsRowsAgain_AndRefoldsAsBeforeTheCutAsync</tests>
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_IntoASealedEpoch_RefoldsItUnderTheOriginsId_AtCommitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:TheFold_IsAFunctionOfTheRows_NotOfHowOftenTheCorrectionIsReadOrRecordedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildRefoldChainSqlTests.cs:ADrainWriteIntoASealedEpoch_WritesNothingMore_AndReadsTheRecordAFixedNumberOfTimes_EmptyOrPopulatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyChildPlacementE2ETests.cs:TheNullGapShape_WithAnExcludedDuplicateChild_FoldsTheOriginsIds_AndTheSealPassesThemAsync</tests>
-- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:APlacedEvent_ThatChanges_IsForgotten_ItsSealedEpochRefolds_AndTheHeldTotalsStayExactAsync</tests>
-- <docs>resilience/stream-integrity#what-is-digested</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditDigestLaneSqlTests.cs:Reconciliation_AuditTraffic_OriginAndSubscriberAnswerTheSameAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:EpochRecheck_AfterACut_FindsNoDrift_AndStillFindsADamagedSealAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Refold_OfAnEpochACutTouched_KeepsTheRemovedPartInTheSealAsync</tests>
-- <docs>fundamentals/events/superseding-events#the-digest-counts-the-key</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingCountsTheKeySqlTests.cs:AfterAReap_TheHealAndTheSealRecheckFindNoDrift_AndStillFindALossAsync</tests>
-- <docs>resilience/stream-integrity</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.OneRead.cs:CloseDigestEpochs_OnTheLocalLane_ReadsTheEpochOnce_ItsFoldAnswersWhetherItIsSettledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.OneRead.cs:CloseDigestEpochs_OnAConsumer_ReadsEachEpochOnce_ReceivedAndLocalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_FreshArrivalWithOldOriginSequence_BlocksThatEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_AFreshEventTheFoldDoesNotCount_StillBlocksItsEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsettledEpochAgreementTests.cs:TheClosureTheReadAndTheRecheck_GiveOneAnswer_ForAnEpochHoldingEachKindOfRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_read_epoch_buckets(
  p_lane  UUID,
  p_epoch BIGINT,
  p_width BIGINT,
  p_unsettled_from TIMESTAMPTZ
) RETURNS TABLE (b_tenant TEXT, b_type TEXT, b_lo BIGINT, b_hi BIGINT, b_cnt INTEGER)
LANGUAGE plpgsql STABLE
-- The range is read through its index, never by a pass over the table: without the counting rule in its WHERE (every row
-- of the range is read, counted or not), a range that is a large part of a small table costs a sequential pass as cheap,
-- and the epoch's read would grow with the table. 077 sets the same for the same reason.
SET enable_seqscan = off
AS $$
DECLARE
  c_zero CONSTANT UUID := __EMPTY_UUID__;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_from  BIGINT := __SCHEMA__.wh_epoch_start(p_epoch, p_width);
  v_to    BIGINT := __SCHEMA__.wh_epoch_start(p_epoch + 1, p_width);   -- exclusive
BEGIN
  IF p_lane = c_zero THEN
    RETURN QUERY
    WITH direct AS (
      -- 1329 (#3087): the epoch's range read once. Its rows are grouped by whether the fold counts them, and the read
      -- also says whether any of them arrived at or after p_unsettled_from: what the closure asked apart before, every
      -- row of the range whether the fold counts it or not.
      SELECT r.counted, r.t, r.ty, bit_xor(r.lo) AS lo, bit_xor(r.hi) AS hi, count(*)::int AS n,
             bool_or(r.unsettled) AS unsettled
      FROM (
        -- 461 (#2364): a superseding key counts as its slot, once (its anchor), where its first copy sat: a row that
        -- inherited a place (supersede_slot_at) counts there, read through idx_event_store_slot_at, and nowhere else.
        SELECT (es.supersede_slot_at IS NULL
                AND __DIGEST_ELIGIBLE_V2__(es)  -- 216 (#1492)
                AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))) AS counted,
               COALESCE(es.scope ->> 't', '') AS t, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS ty,
               __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0) AS lo,
               __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1) AS hi,
               __SCHEMA__.wh_arrived_unsettled(es.created_at, p_unsettled_from) AS unsettled
        FROM __SCHEMA__.wh_event_store es
        WHERE es.origin_service_id IS NULL
          AND es.commit_sequence >= v_from AND es.commit_sequence < v_to
      ) r
      GROUP BY r.counted, r.t, r.ty
    )
    SELECT u.t, u.ty, bit_xor(u.lo), bit_xor(u.hi), SUM(u.n)::int
    FROM (
      SELECT d.t, d.ty, d.lo, d.hi, d.n FROM direct d WHERE d.counted
      UNION ALL
      SELECT COALESCE(es.scope ->> 't', ''), (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0),
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1),
             1
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id IS NULL
        AND es.supersede_slot_at >= v_from AND es.supersede_slot_at < v_to
        AND __DIGEST_ELIGIBLE_V2__(es)
        AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      UNION ALL
      -- 460 (#2363): what a cut removed from this epoch still counts in its fold.
      SELECT r.scope_tenant, r.event_type, r.removed_lo, r.removed_hi, r.removed_count
      FROM __SCHEMA__.wh_digest_epoch_removed r
      WHERE r.origin_service_id = p_lane AND r.epoch_id = p_epoch
    ) u
    GROUP BY 1, 2
    UNION ALL
    -- 1329 (#3087): asked whether the range is settled (p_unsettled_from given) and it is not: one row with no tenant and
    -- no type says so. Never a bucket: every bucket has a type.
    SELECT NULL::text, NULL::text, 0::bigint, 0::bigint, 0
    FROM direct d
    HAVING bool_or(d.unsettled);
  ELSE
    RETURN QUERY
    WITH direct AS (
      -- 1329 (#3087): the epoch's range read once. Its rows are grouped by whether the fold counts them, and the read
      -- also says whether any of them arrived at or after p_unsettled_from: what the closure asked apart before, every
      -- row of the range whether the fold counts it or not.
      SELECT r.counted, r.t, r.ty, bit_xor(r.lo) AS lo, bit_xor(r.hi) AS hi, count(*)::int AS n,
             bool_or(r.unsettled) AS unsettled
      FROM (
        -- 461 (#2364): a superseding key counts as its slot, once (its anchor), where its first copy sat: a row that
        -- inherited a place (supersede_slot_at) counts there, read through idx_event_store_slot_at, and nowhere else.
        SELECT (es.supersede_slot_at IS NULL
                AND __DIGEST_ELIGIBLE_V2__(es)  -- 216 (#1492)
                AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))) AS counted,
               COALESCE(es.scope ->> 't', '') AS t, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS ty,
               __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0) AS lo,
               __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1) AS hi,
               __SCHEMA__.wh_arrived_unsettled(es.created_at, p_unsettled_from) AS unsettled
        FROM __SCHEMA__.wh_event_store es
        WHERE es.origin_service_id = p_lane
          AND es.origin_commit_sequence >= v_from AND es.origin_commit_sequence < v_to
      ) r
      GROUP BY r.counted, r.t, r.ty
    )
    SELECT u.t, u.ty, bit_xor(u.lo), bit_xor(u.hi), SUM(u.n)::int
    FROM (
      SELECT d.t, d.ty, d.lo, d.hi, d.n FROM direct d WHERE d.counted
      UNION ALL
      SELECT COALESCE(es.scope ->> 't', ''), (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0),
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1),
             1
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id = p_lane
        AND es.supersede_slot_at >= v_from AND es.supersede_slot_at < v_to
        AND __DIGEST_ELIGIBLE_V2__(es)
        AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      UNION ALL
      -- 460 (#2363): what a cut removed from this epoch still counts in its fold.
      SELECT r.scope_tenant, r.event_type, r.removed_lo, r.removed_hi, r.removed_count
      FROM __SCHEMA__.wh_digest_epoch_removed r
      WHERE r.origin_service_id = p_lane AND r.epoch_id = p_epoch
      UNION ALL
      -- 1176 (#2979): the events this service placed in this epoch by verification, read through the one helper.
      SELECT v.b_tenant, v.b_type, v.b_lo, v.b_hi, v.b_cnt::int
      FROM __SCHEMA__._wh_verified_placed(p_lane, p_epoch, p_epoch, p_width, NULL, NULL) v
      UNION ALL
      -- 1192 (#2991): a composite child placed in this epoch by correspondence folds under the origin's id, not the legacy
      -- id it is held under: the helper gives its bucket the change from the one to the other (count 0). A read of the
      -- record's index bounded by the lane and the epoch; nothing is written. 1240 (#3035): the same one read also
      -- corrects a recorded child a cut removed from this epoch, which the removed row above still counts under its
      -- legacy id.
      SELECT c.c_tenant, c.c_type, c.c_l0, c.c_l1, 0
      FROM __SCHEMA__._wh_placed_child_epoch_corrections(p_lane, v_from, v_to, NULL, NULL, true) c
    ) u
    GROUP BY 1, 2
    UNION ALL
    -- 1329 (#3087): asked whether the range is settled (p_unsettled_from given) and it is not: one row with no tenant and
    -- no type says so. Never a bucket: every bucket has a type.
    SELECT NULL::text, NULL::text, 0::bigint, 0::bigint, 0
    FROM direct d
    HAVING bool_or(d.unsettled);
  END IF;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_read_epoch_buckets(UUID, BIGINT, BIGINT, TIMESTAMPTZ) IS
'1329 (#3087): one epoch''s buckets from one read of its range (the canonical fold, _wh_epoch_buckets'' body since 1329). Given p_unsettled_from, also one row with no tenant and no type when any event in the range, counted by the fold or not, arrived at or after it.';

-- ── wh_rebuild_removed_rows: last word 1320, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- One row per group it took: rebuilt (written), reading (objects still to be read back) or refused (kept with its
-- reason; nothing written). events = the group's recorded events.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:AGroupItCannotDecide_IsRebuiltFromTheArchive_AndVerifiedBeforeItIsWrittenAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Rebuild_AGroupItCannotDecide_IsReadBackFromItsObjects_AndRebuiltAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_rebuild_removed_rows(p_limit INTEGER, p_now TIMESTAMPTZ)
RETURNS TABLE(outcome TEXT, origin_service_id UUID, scope_tenant TEXT, event_type TEXT, events INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_flag_superseding CONSTANT INTEGER := 128;
  v_group RECORD;
  v_parts RECORD;
  v_lines RECORD;
  v_width BIGINT;
  v_reason TEXT;
  v_n INTEGER;
  v_epochs BIGINT[];   -- the rows the archive names, against the rows they replace
  v_los BIGINT[];
  v_his BIGINT[];
  v_ns INTEGER[];
  v_changed BOOLEAN[];
BEGIN
  FOR v_group IN
    SELECT b.origin_service_id AS o, b.scope_tenant AS t, b.event_type AS ty, b.listed
    FROM __SCHEMA__.wh_removed_rebuilds b
    WHERE b.refused_reason IS NULL
    ORDER BY b.queued_at, b.origin_service_id, b.scope_tenant, b.event_type
    LIMIT GREATEST(p_limit, 0)
    FOR UPDATE SKIP LOCKED
  LOOP
    v_width := __SCHEMA__._wh_epoch_width(v_group.o);
    v_reason := NULL;
    SELECT COUNT(*)::int INTO v_n FROM __SCHEMA__.wh_unreturned_removed_events u
    WHERE u.origin_service_id = v_group.o AND u.scope_tenant = v_group.t AND u.event_type = v_group.ty;

    IF NOT v_group.listed THEN
      -- The streams whose carried part an archive must hold: the group's buckets that carried something not live.
      WITH buckets AS (
        SELECT d.stream_id, d.event_count, d.digest_lo, d.digest_hi
        FROM __SCHEMA__.wh_stream_digests d
        WHERE d.origin_service_id = v_group.o AND d.scope_tenant = v_group.t AND d.event_type = v_group.ty
          AND d.carried_at IS NOT NULL
      ),
      held AS (
        SELECT es.stream_id, bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)) AS lo,
               bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)) AS hi, COUNT(*) AS n
        FROM __SCHEMA__.wh_event_store es
        WHERE es.stream_id IN (SELECT b.stream_id FROM buckets b)
          AND COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) = v_group.o
          AND COALESCE(es.scope ->> 't', '') = v_group.t AND es.event_type = v_group.ty
          AND __DIGEST_ELIGIBLE_V2__(es)
        GROUP BY 1
      ),
      carried AS (
        SELECT b.stream_id,
               CASE WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = b.stream_id) THEN 'table'
                    WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_manifest m WHERE m.stream_id = b.stream_id) THEN 'object'
               END AS source
        FROM buckets b LEFT JOIN held h ON h.stream_id = b.stream_id
        WHERE b.event_count - COALESCE(h.n, 0) <> 0 OR (b.digest_lo # COALESCE(h.lo, 0)) <> 0
           OR (b.digest_hi # COALESCE(h.hi, 0)) <> 0
      )
      INSERT INTO __SCHEMA__.wh_removed_rebuild_streams (origin_service_id, scope_tenant, event_type, stream_id, source)
      SELECT v_group.o, v_group.t, v_group.ty, c.stream_id, COALESCE(c.source, 'none')
      FROM carried c
      ORDER BY c.stream_id
      ON CONFLICT (origin_service_id, scope_tenant, event_type, stream_id) DO NOTHING;

      IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_removed_rebuild_streams s
                 WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
                   AND s.source = 'none') THEN
        v_reason := 'not-archived';
      ELSIF EXISTS (SELECT 1 FROM __SCHEMA__.wh_removed_rebuild_streams s
                    WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
                      AND __SCHEMA__._wh_stream_is_wholly_live(s.stream_id)) THEN
        v_reason := 'held-live';
      ELSE
        UPDATE __SCHEMA__.wh_archive_manifest m
        SET removed_rebuild_owed = true
        FROM __SCHEMA__.wh_removed_rebuild_streams s
        WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
          AND s.source = 'object' AND m.stream_id = s.stream_id;
        UPDATE __SCHEMA__.wh_removed_rebuilds b
        SET listed = true
        WHERE b.origin_service_id = v_group.o AND b.scope_tenant = v_group.t AND b.event_type = v_group.ty;
      END IF;
    END IF;

    IF v_reason IS NULL THEN
      -- The database archive is read here, each stream once.
      IF EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_removed_rebuild_streams s
        JOIN __SCHEMA__.wh_event_archive a ON a.stream_id = s.stream_id
        WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
          AND s.source = 'table' AND NOT s.read
          AND COALESCE(a.origin_service_id, __EMPTY_UUID__::uuid) = v_group.o
          AND COALESCE(a.scope ->> 't', '') = v_group.t AND a.event_type = v_group.ty
          AND COALESCE(a.flags, 0) & c_flag_superseding <> 0) THEN
        v_reason := 'superseding';
      ELSE
        INSERT INTO __SCHEMA__.wh_removed_rebuild_lines (origin_service_id, scope_tenant, event_type, digest_id, epoch)
        SELECT v_group.o, v_group.t, v_group.ty, a.event_id,
               CASE WHEN COALESCE(CASE WHEN a.origin_service_id IS NULL THEN a.commit_sequence ELSE a.origin_commit_sequence END, -1) >= 0
                      THEN __SCHEMA__.wh_epoch_of(CASE WHEN a.origin_service_id IS NULL THEN a.commit_sequence ELSE a.origin_commit_sequence END, v_width)
                    WHEN u.placed_position IS NOT NULL THEN __SCHEMA__.wh_epoch_of(u.placed_position, v_width)
                    ELSE -1 END
        FROM __SCHEMA__.wh_removed_rebuild_streams s
        JOIN __SCHEMA__.wh_event_archive a ON a.stream_id = s.stream_id
        LEFT JOIN __SCHEMA__.wh_unplaced_carried_events u ON u.event_id = a.event_id
        WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
          AND s.source = 'table' AND NOT s.read
          AND COALESCE(a.origin_service_id, __EMPTY_UUID__::uuid) = v_group.o
          AND COALESCE(a.scope ->> 't', '') = v_group.t AND a.event_type = v_group.ty
          AND __DIGEST_ELIGIBLE_V2__(a)
        ORDER BY 4
        ON CONFLICT (origin_service_id, scope_tenant, event_type, digest_id) DO NOTHING;
        UPDATE __SCHEMA__.wh_removed_rebuild_streams s
        SET read = true
        WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
          AND s.source = 'table' AND NOT s.read;
      END IF;
    END IF;

    IF v_reason IS NULL AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_removed_rebuild_streams s
        WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty AND NOT s.read) THEN
      RETURN QUERY SELECT 'reading'::text, v_group.o, v_group.t, v_group.ty, v_n;
      CONTINUE;
    END IF;

    IF v_reason IS NULL THEN
      -- Every writer of the group's removed rows waits while it is decided.
      PERFORM 1 FROM __SCHEMA__.wh_digest_epoch_removed r
      WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty
      ORDER BY r.epoch_id
      FOR UPDATE;
      SELECT * INTO v_parts FROM __SCHEMA__._wh_removed_group_parts(v_group.o, v_group.t, v_group.ty);
      SELECT COALESCE(SUM(1), 0)::bigint AS n,
             COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(l.digest_id, 0)), 0) AS lo,
             COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(l.digest_id, 1)), 0) AS hi
        INTO v_lines
      FROM __SCHEMA__.wh_removed_rebuild_lines l
      WHERE l.origin_service_id = v_group.o AND l.scope_tenant = v_group.t AND l.event_type = v_group.ty;
      -- What the archive holds must be exactly the carried parts, and what it replaces must differ from it by exactly the
      -- recorded events.
      IF v_parts.live_streams > 0
         OR v_lines.n <> v_parts.carried_n OR v_lines.lo <> v_parts.carried_lo OR v_lines.hi <> v_parts.carried_hi THEN
        v_reason := 'unverified';
      ELSIF v_parts.removed_n - v_lines.n <> v_parts.recorded_n
         OR (v_parts.removed_lo # v_lines.lo) <> v_parts.recorded_lo OR (v_parts.removed_hi # v_lines.hi) <> v_parts.recorded_hi THEN
        v_reason := 'unbalanced';
      END IF;
    END IF;

    IF v_reason IS NOT NULL THEN
      UPDATE __SCHEMA__.wh_removed_rebuilds b
      SET refused_reason = v_reason, refused_at = p_now
      WHERE b.origin_service_id = v_group.o AND b.scope_tenant = v_group.t AND b.event_type = v_group.ty;
      UPDATE __SCHEMA__.wh_archive_manifest m
      SET removed_rebuild_owed = false
      FROM __SCHEMA__.wh_removed_rebuild_streams s
      WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
        AND m.stream_id = s.stream_id AND m.removed_rebuild_owed
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_removed_rebuild_streams o
                        JOIN __SCHEMA__.wh_removed_rebuilds q
                          ON q.origin_service_id = o.origin_service_id AND q.scope_tenant = o.scope_tenant
                         AND q.event_type = o.event_type AND q.refused_reason IS NULL
                        WHERE o.stream_id = s.stream_id
                          AND (o.origin_service_id, o.scope_tenant, o.event_type) <> (v_group.o, v_group.t, v_group.ty));
      DELETE FROM __SCHEMA__.wh_removed_rebuild_lines l
      WHERE l.origin_service_id = v_group.o AND l.scope_tenant = v_group.t AND l.event_type = v_group.ty;
      DELETE FROM __SCHEMA__.wh_removed_rebuild_streams s
      WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty;
      RETURN QUERY SELECT 'refused'::text, v_group.o, v_group.t, v_group.ty, v_n;
      CONTINUE;
    END IF;

    -- The rows become what the archive holds, epoch by epoch; each sealed epoch whose row changed is refolded.
    SELECT array_agg(w.epoch ORDER BY w.epoch), array_agg(w.lo ORDER BY w.epoch), array_agg(w.hi ORDER BY w.epoch),
           array_agg(w.n ORDER BY w.epoch), array_agg(w.changed ORDER BY w.epoch)
      INTO v_epochs, v_los, v_his, v_ns, v_changed
    FROM (
    SELECT COALESCE(x.epoch, r.epoch_id) AS epoch, COALESCE(x.lo, 0) AS lo, COALESCE(x.hi, 0) AS hi, COALESCE(x.n, 0) AS n,
           r.epoch_id IS NULL OR x.epoch IS NULL OR r.removed_lo <> x.lo OR r.removed_hi <> x.hi OR r.removed_count <> x.n AS changed
    FROM (
      SELECT l.epoch, bit_xor(__SCHEMA__._wh_digest_lane(l.digest_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(l.digest_id, 1)) AS hi, COUNT(*)::int AS n
      FROM __SCHEMA__.wh_removed_rebuild_lines l
      WHERE l.origin_service_id = v_group.o AND l.scope_tenant = v_group.t AND l.event_type = v_group.ty
      GROUP BY 1
    ) x
    FULL JOIN (
      SELECT r.* FROM __SCHEMA__.wh_digest_epoch_removed r
      WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty
    ) r ON r.epoch_id = x.epoch
    ) w;

    DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
    USING unnest(v_epochs, v_ns) AS w(epoch, n)
    WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty
      AND r.epoch_id = w.epoch AND w.n = 0;
    INSERT INTO __SCHEMA__.wh_digest_epoch_removed AS r
      (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
    SELECT v_group.o, v_group.t, v_group.ty, w.epoch, w.lo, w.hi, w.n, p_now
    FROM unnest(v_epochs, v_los, v_his, v_ns, v_changed) AS w(epoch, lo, hi, n, changed)
    WHERE w.n > 0 AND w.changed
    ORDER BY w.epoch
    ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
      removed_lo = EXCLUDED.removed_lo, removed_hi = EXCLUDED.removed_hi, removed_count = EXCLUDED.removed_count,
      updated_at = EXCLUDED.updated_at;

    PERFORM __SCHEMA__._wh_refold_epoch_if_drifted(v_group.o, w.epoch, f.epoch_width, p_now)
    FROM unnest(v_epochs, v_changed) AS w(epoch, changed)
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = v_group.o
    WHERE w.changed AND w.epoch >= 0 AND w.epoch <= f.closed_through_epoch
    ORDER BY w.epoch;

    DELETE FROM __SCHEMA__.wh_unreturned_removed_events u
    WHERE u.origin_service_id = v_group.o AND u.scope_tenant = v_group.t AND u.event_type = v_group.ty;
    DELETE FROM __SCHEMA__.wh_removed_rebuild_lines l
    WHERE l.origin_service_id = v_group.o AND l.scope_tenant = v_group.t AND l.event_type = v_group.ty;
    DELETE FROM __SCHEMA__.wh_removed_rebuild_streams s
    WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty;
    DELETE FROM __SCHEMA__.wh_removed_rebuilds b
    WHERE b.origin_service_id = v_group.o AND b.scope_tenant = v_group.t AND b.event_type = v_group.ty;
    PERFORM 1 FROM __SCHEMA__.wh_check_removed_row_group(v_group.o, v_group.t, v_group.ty, p_now);

    RETURN QUERY SELECT 'rebuilt'::text, v_group.o, v_group.t, v_group.ty, v_n;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_rebuild_removed_rows(INTEGER, TIMESTAMPTZ) IS
  '1320 (#3074): for at most p_limit groups queued for the rebuild: lists the streams whose carried part an archive holds (refusing a group whose carried part no archive holds or is held live), reads the database archive''s lines, and once every object is read back decides: the lines must sum to the group''s carried parts and differ from the rows they replace by exactly the recorded events, by count and digest. Only then are the rows rewritten, the changed sealed epochs refolded and the records deleted. Anything else is refused with its reason, never written.';

-- ── wh_recompute_superseding_digests: last word 461, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- The one-time recompute: what a superseding type counts changed meaning (a key's slot, not each copy). The stored
-- digests of every stream holding a superseding row are recomputed by the heal, and every sealed epoch holding one is
-- refolded; a refold of this service's own lane notes the rewrite, so the generation is bumped once and consumers
-- re-verify from that point. Returns the epochs refolded.
-- <docs>fundamentals/events/superseding-events#the-digest-counts-the-key</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingCountsTheKeySqlTests.cs:TheUpgrade_RecountsStoredDigestsAndSealsByTheKey_AndBumpsTheGenerationOnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_recompute_superseding_digests() RETURNS INTEGER AS $$
DECLARE
  v_streams UUID[];
  v_lane UUID;
  v_epoch BIGINT;
  v_width BIGINT;
  v_refolded INTEGER := 0;
BEGIN
  SELECT array_agg(DISTINCT es.stream_id) INTO v_streams
  FROM __SCHEMA__.wh_event_store es WHERE es.supersede_key IS NOT NULL;
  IF v_streams IS NULL THEN
    RETURN 0;
  END IF;

  PERFORM 1 FROM __SCHEMA__._wh_heal_stream_digests(v_streams, INTERVAL '0 seconds', false);

  FOR v_lane, v_epoch, v_width IN
    SELECT DISTINCT f.origin_service_id,
           __SCHEMA__.wh_epoch_of(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END, f.epoch_width),
           f.epoch_width
    FROM __SCHEMA__.wh_event_store es
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f
      ON f.origin_service_id = COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid)
    WHERE es.supersede_key IS NOT NULL
      AND CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END IS NOT NULL
      AND __SCHEMA__.wh_epoch_of(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END, f.epoch_width)
          <= f.closed_through_epoch
    ORDER BY 1, 2
  LOOP
    PERFORM __SCHEMA__._wh_fold_digest_epoch(v_lane, v_epoch, v_width, NOW());
    v_refolded := v_refolded + 1;
  END LOOP;

  PERFORM __SCHEMA__._wh_bump_origin_generation();
  RETURN v_refolded;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_recompute_superseding_digests() IS
  '461 (#2364): once, on upgrade: heals the stored digests of every stream holding a superseding row and refolds the sealed epochs holding one, so both count a key''s slot; bumps the generation once when this service''s own epochs moved.';

-- ── wh_reconcile_redelivered_bundle_by_first_hop: last word 1285, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#pre-stamp-history-first-hop</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_EmptyingALocalBucket_ReadsOnlyTheBucketsItChanges_NotTheWholeLocalLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_WithoutTheOriginsName_AdoptsAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_ABlankOrUnknownOriginName_AdoptsAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_ServiceNamesCompareWithoutCase_AndAnotherServiceInAnyCaseIsRefusedAsync</tests>
-- <docs>resilience/stream-integrity#pre-stamp-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs:ARepairedEvent_OnAStreamWhoseEarlierHistoryWasTruncated_IsRefused_AndReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs:ARepairedEvent_DeduplicationRemembers_TheStoreLost_IsRestored_AndTheBucketHealsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_AnEventWhoseFirstHopNamesTheBundlesOrigin_AdoptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_AnEventWhoseFirstHopNamesThisService_IsRefusedAndStaysLocalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_AFirstHopWithoutAServiceIdentity_AdoptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_TheLegacyLongFormHop_IsReadAndComparedWithoutCaseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_EventsStoredWithoutAnOrigin_TakeTheBundlesOriginAndSequencesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_IntoSealedEpochs_RefoldsBothLanes_AndAdvancesTheOriginGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:ReconcileBundle_ASecondCallOnTheConnection_WritesNothingToTheSystemCatalogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:ReconcileBundle_TwiceInOneTransaction_StartsFromAnEmptyWorkingTableAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>resilience/stream-integrity#per-bundle-work-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:ReconcileBundle_AfterTheSessionIsReset_WritesNothingToTheSystemCatalogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryReconcileEquivalenceSqlTests.cs:ReconcileBundleByFirstHop_GivesWhatTheWorkTableVersionGaveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/PerCallFunctionsCreateNoTemporaryTableTests.cs:NoFunctionCreatesATemporaryTable_OutsideTheExemptOnesAsync</tests>
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:RedeliveryReconcile_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reconcile_redelivered_bundle_by_first_hop(
  p_origin_service_id UUID,
  p_origin_service_name TEXT,
  p_event_ids UUID[],
  p_commit_sequences BIGINT[]
) RETURNS TABLE(stream_id UUID, tenant_scope TEXT, event_type TEXT, present_count INTEGER, adopted_count INTEGER,
                refused_truncated_count INTEGER, refused_foreign_origin_count INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_flag_ephemeral CONSTANT INTEGER := 8;      -- EventFlags.Ephemeral (1 << 3)
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  c_field_hops CONSTANT TEXT := 'Hops';        -- EnvelopeMetadata.Hops, as the emit chain stores it (230)
  c_unknown_service CONSTANT TEXT := 'unknown';  -- ServiceInstanceInfo.Unknown, lower-cased: no service identity
  v_local_service_id UUID;
  v_adoptable BOOLEAN;
  v_origin_name TEXT;
  v_min BIGINT;
  v_max BIGINT;
  v_width BIGINT;
  v_leaving_streams UUID[];
  -- 420: the bundle's stored events, one element per event, in parallel arrays (was a temporary table).
  v_w_ids UUID[];
  v_w_streams UUID[];
  v_w_tenants TEXT[];
  v_w_types TEXT[];
  v_w_left_local BOOLEAN[];
  v_w_local_seqs BIGINT[];
  v_w_origin_seqs BIGINT[];
  v_w_adopted BOOLEAN[];
  v_w_refused BOOLEAN[];
  v_w_digested BOOLEAN[];
BEGIN
  IF cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_commit_sequences) THEN
    RAISE EXCEPTION 'wh_reconcile_redelivered_bundle_by_first_hop: % event ids but % commit sequences',
      cardinality(p_event_ids), cardinality(p_commit_sequences);
  END IF;

  -- The emit chain's normalization (087): the local service and the empty id are "locally originated".
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;
  v_adoptable := p_origin_service_id IS NOT NULL
    AND p_origin_service_id <> __EMPTY_UUID__::uuid
    AND p_origin_service_id IS DISTINCT FROM v_local_service_id;
  -- No name (or the Unknown sentinel) leaves the first-hop check nothing to compare.
  v_origin_name := NULLIF(NULLIF(lower(btrim(p_origin_service_name)), ''), c_unknown_service);

  -- The streams' append locks, in the emit chain's order, so a concurrent fold of the same bucket waits for this one.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
  FROM (
    SELECT DISTINCT es.stream_id AS sid
    FROM unnest(p_event_ids) AS u(eid)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
    ORDER BY 1
  ) s;

  -- 420 (#2181): the rows are gathered into arrays by one statement. 321 kept a temporary table per connection
  -- instead, but every session reset dropped it, and a pooled connection is reset each time it is handed out, so it
  -- was created again on almost every call: catalog rows written and deleted, an invalidation for every other
  -- session, fresh plans, and new statement-statistics entries per call. The bundle answer had the same fix in 369
  -- (#2179).
  SELECT array_agg(w.event_id), array_agg(w.stream_id), array_agg(w.tenant_scope), array_agg(w.event_type),
         array_agg(w.left_local_lane), array_agg(w.local_sequence), array_agg(w.origin_sequence),
         array_agg(w.adopted), array_agg(w.refused), array_agg(w.digested)
  INTO v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs, v_w_adopted,
       v_w_refused, v_w_digested
  FROM (
  SELECT
    c.event_id,
    c.stream_id,
    c.tenant_scope,
    c.event_type,
    c.fills_origin AND NOT c.refused,
    c.local_sequence,
    c.origin_sequence,
    (c.fills_origin AND NOT c.refused) OR c.fills_sequence,
    c.refused,
    c.digested
  FROM (
    SELECT
      es.event_id,
      es.stream_id,
      COALESCE(es.scope ->> 't', '') AS tenant_scope,
      es.event_type,
      v_adoptable AND es.origin_service_id IS NULL AS fills_origin,
      COALESCE(v_adoptable AND es.origin_service_id = p_origin_service_id AND es.origin_commit_sequence IS NULL
        AND COALESCE(m.seq, 0) > 0, false) AS fills_sequence,
      COALESCE(fh.service IS NOT NULL AND fh.service <> c_unknown_service AND fh.service <> v_origin_name, false) AS refused,
      es.commit_sequence AS local_sequence,
      COALESCE(es.origin_commit_sequence, NULLIF(m.seq, 0)) AS origin_sequence,
      __DIGEST_ELIGIBLE_V2__(es) AS digested
    FROM (SELECT DISTINCT ON (u.eid) u.eid, u.seq FROM unnest(p_event_ids, p_commit_sequences) AS u(eid, seq) ORDER BY u.eid) m
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = m.eid
    -- The first hop's service, read only for an event the bundle would give an origin, and only when there is a
    -- name to compare it with: the one-time catch-up, never an event that already carries its origin.
    LEFT JOIN LATERAL (
      SELECT NULLIF(lower(btrim(COALESCE(
               h.hop -> 'si' ->> 'sn',
               h.hop -> 'ServiceInstance' ->> 'ServiceName'))), '') AS service
      FROM (SELECT (eb.metadata -> c_field_hops) -> 0 AS hop
            FROM __SCHEMA__.wh_event_body eb
            WHERE eb.event_id = es.event_id
              AND v_adoptable AND v_origin_name IS NOT NULL AND es.origin_service_id IS NULL) h
    ) fh ON true
  ) c
  ) AS w(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence, adopted,
        refused, digested);

  -- 1285 (#3046): where the events leaving this service's lane sit above its sealed end, noted before they leave it; no
  -- epoch's refold records that part of the change.
  PERFORM __SCHEMA__._wh_note_local_rows_rewritten(array_agg(r.event_id))
  FROM unnest(v_w_ids, v_w_adopted, v_w_left_local) AS r(event_id, adopted, left_local_lane)
  WHERE r.adopted AND r.left_local_lane;

  UPDATE __SCHEMA__.wh_event_store es
  SET origin_service_id = p_origin_service_id, origin_commit_sequence = r.origin_sequence
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE es.event_id = r.event_id AND r.adopted;

  -- 301 (#2000): the local-lane statements below are driven by the streams the bundle moved, as an array the planner
  -- can see. Joined only against the temporary rows (which carry no statistics), the planner reached the digests
  -- through the primary key's leading column, which matches the whole local lane, and read every local bucket on
  -- every bundle. With the streams named, idx_stream_digests_stream finds the handful of buckets the bundle changes.
  SELECT array_agg(DISTINCT r.stream_id) INTO v_leaving_streams
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane;

  -- Digests: XOR is self-inverse, so an adopted event's hash leaves the local bucket and joins the origin's.
  -- 336 (#2106): every lane leaves through the one fold helper.
  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(__EMPTY_UUID__::uuid), array_agg(r.tenant_scope), array_agg(r.event_type), array_agg(r.stream_id),
    array_agg(r.event_id), 'unfold', now())
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane;
  DELETE FROM __SCHEMA__.wh_stream_digests d
  USING (SELECT DISTINCT r.tenant_scope, r.event_type, r.stream_id
         FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                       v_w_adopted, v_w_refused, v_w_digested)
                AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
                     adopted, refused, digested)
         WHERE r.adopted AND r.digested AND r.left_local_lane) l
  WHERE d.origin_service_id = __EMPTY_UUID__::uuid
    AND d.scope_tenant = l.tenant_scope AND d.event_type = l.event_type AND d.stream_id = l.stream_id
    AND d.stream_id = ANY(v_leaving_streams)
    AND d.event_count <= 0;

  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(p_origin_service_id), array_agg(r.tenant_scope), array_agg(r.event_type), array_agg(r.stream_id),
    array_agg(r.event_id), 'fold', now())
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane;

  -- Sealed epochs over the moved events: the origin's lane by origin sequence, the local lane by local sequence.
  SELECT MIN(r.origin_sequence), MAX(r.origin_sequence) INTO v_min, v_max
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE r.adopted AND r.digested AND r.origin_sequence IS NOT NULL;
  IF v_min IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_refold_epochs_covering(p_origin_service_id, v_min, v_max);
  END IF;

  SELECT MIN(r.local_sequence), MAX(r.local_sequence) INTO v_min, v_max
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane AND r.local_sequence IS NOT NULL;
  SELECT f.epoch_width INTO v_width
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = __EMPTY_UUID__::uuid;
  IF v_min IS NOT NULL AND v_width IS NOT NULL
     AND __SCHEMA__.refold_digest_epochs(__EMPTY_UUID__::uuid, __SCHEMA__.wh_epoch_of(v_min, v_width), __SCHEMA__.wh_epoch_of(v_max, v_width)) > 0 THEN
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
  -- 1285 (#3046): the generation records the note above when no sealed epoch was refolded; with nothing noted, it is left.
  PERFORM __SCHEMA__._wh_bump_origin_generation();

  RETURN QUERY
  SELECT b.sid, b.tenant, b.etype, SUM(b.present)::int, SUM(b.adopted)::int, SUM(b.truncated)::int, SUM(b.foreign_origin)::int
  FROM (
    SELECT r.stream_id AS sid, r.tenant_scope AS tenant, r.event_type AS etype, 1 AS present,
           r.adopted::int AS adopted, 0 AS truncated, r.refused::int AS foreign_origin
    FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                  v_w_adopted, v_w_refused, v_w_digested)
           AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
                adopted, refused, digested)
    UNION ALL
    -- 252: a child store_inbox_messages refused to restore, keyed as every digest fold keys it (the stream, the
    -- scope's tenant, the emit chain's normalized type).
    SELECT i.stream_id, COALESCE(i.scope ->> 't', ''), __SCHEMA__.normalize_event_type(i.message_type), 0, 0, 1, 0
    FROM __SCHEMA__.wh_inbox i
    JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = i.message_id
    WHERE i.message_id = ANY(p_event_ids)
      AND ist.error = __REPAIR_REFUSED_TRUNCATED__
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = i.message_id)
  ) b
  GROUP BY b.sid, b.tenant, b.etype
  ORDER BY b.sid, b.tenant, b.etype;
END;
$$ LANGUAGE plpgsql;

-- ── wh_reconcile_redelivered_bundle_counting_satisfied: last word 1285, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#pre-stamp-history-first-hop</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_EmptyingALocalBucket_ReadsOnlyTheBucketsItChanges_NotTheWholeLocalLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_WithoutTheOriginsName_AdoptsAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_ABlankOrUnknownOriginName_AdoptsAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_ServiceNamesCompareWithoutCase_AndAnotherServiceInAnyCaseIsRefusedAsync</tests>
-- <docs>resilience/stream-integrity#pre-stamp-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs:ARepairedEvent_OnAStreamWhoseEarlierHistoryWasTruncated_IsRefused_AndReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs:ARepairedEvent_DeduplicationRemembers_TheStoreLost_IsRestored_AndTheBucketHealsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_AnEventWhoseFirstHopNamesTheBundlesOrigin_AdoptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_AnEventWhoseFirstHopNamesThisService_IsRefusedAndStaysLocalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_AFirstHopWithoutAServiceIdentity_AdoptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_TheLegacyLongFormHop_IsReadAndComparedWithoutCaseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_EventsStoredWithoutAnOrigin_TakeTheBundlesOriginAndSequencesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs:Adopt_IntoSealedEpochs_RefoldsBothLanes_AndAdvancesTheOriginGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:ReconcileBundle_ASecondCallOnTheConnection_WritesNothingToTheSystemCatalogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:ReconcileBundle_TwiceInOneTransaction_StartsFromAnEmptyWorkingTableAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>resilience/stream-integrity#per-bundle-work-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:ReconcileBundle_AfterTheSessionIsReset_WritesNothingToTheSystemCatalogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryReconcileEquivalenceSqlTests.cs:ReconcileBundleCountingSatisfied_GivesWhatTheWorkTableVersionGave_WithNothingSatisfiedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/PerCallFunctionsCreateNoTemporaryTableTests.cs:NoFunctionCreatesATemporaryTable_OutsideTheExemptOnesAsync</tests>
-- <docs>resilience/stream-integrity#events-written-here-stay-local</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Adopt_AnEventWrittenHere_WhoseSlimRowRecordsNoService_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Adopt_AnEventWrittenHere_WhoseStagedFormNamesThisService_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Adopt_HistoryWhoseRouteNamesTheBundlesOrigin_AdoptsAsync</tests>
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:RedeliveryReconcile_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reconcile_redelivered_bundle_counting_satisfied(
  p_origin_service_id UUID,
  p_origin_service_name TEXT,
  p_event_ids UUID[],
  p_commit_sequences BIGINT[]
) RETURNS TABLE(stream_id UUID, tenant_scope TEXT, event_type TEXT, present_count INTEGER, adopted_count INTEGER,
                refused_truncated_count INTEGER, refused_foreign_origin_count INTEGER,
                superseded_satisfied_count INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_flag_ephemeral CONSTANT INTEGER := 8;      -- EventFlags.Ephemeral (1 << 3)
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  c_field_route_id CONSTANT TEXT := 'rid';    -- 285: the route id every route-stamping write path adds to the row
  c_unknown_service CONSTANT TEXT := 'unknown';  -- ServiceInstanceInfo.Unknown, lower-cased: no service identity
  v_local_service_id UUID;
  v_adoptable BOOLEAN;
  v_origin_name TEXT;
  v_min BIGINT;
  v_max BIGINT;
  v_width BIGINT;
  v_leaving_streams UUID[];
  -- 420: the bundle's stored events, one element per event, in parallel arrays (was a temporary table).
  v_w_ids UUID[];
  v_w_streams UUID[];
  v_w_tenants TEXT[];
  v_w_types TEXT[];
  v_w_left_local BOOLEAN[];
  v_w_local_seqs BIGINT[];
  v_w_origin_seqs BIGINT[];
  v_w_adopted BOOLEAN[];
  v_w_refused BOOLEAN[];
  v_w_digested BOOLEAN[];
BEGIN
  IF cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_commit_sequences) THEN
    RAISE EXCEPTION 'wh_reconcile_redelivered_bundle_counting_satisfied: % event ids but % commit sequences',
      cardinality(p_event_ids), cardinality(p_commit_sequences);
  END IF;

  -- The emit chain's normalization (087): the local service and the empty id are "locally originated".
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;
  v_adoptable := p_origin_service_id IS NOT NULL
    AND p_origin_service_id <> __EMPTY_UUID__::uuid
    AND p_origin_service_id IS DISTINCT FROM v_local_service_id;
  -- No name (or the Unknown sentinel) leaves the first-hop check nothing to compare.
  v_origin_name := NULLIF(NULLIF(lower(btrim(p_origin_service_name)), ''), c_unknown_service);

  -- The streams' append locks, in the emit chain's order, so a concurrent fold of the same bucket waits for this one.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
  FROM (
    SELECT DISTINCT es.stream_id AS sid
    FROM unnest(p_event_ids) AS u(eid)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
    ORDER BY 1
  ) s;

  -- 420 (#2181): the rows are gathered into arrays by one statement. 321 kept a temporary table per connection
  -- instead, but every session reset dropped it, and a pooled connection is reset each time it is handed out, so it
  -- was created again on almost every call: catalog rows written and deleted, an invalidation for every other
  -- session, fresh plans, and new statement-statistics entries per call. The bundle answer had the same fix in 369
  -- (#2179).
  SELECT array_agg(w.event_id), array_agg(w.stream_id), array_agg(w.tenant_scope), array_agg(w.event_type),
         array_agg(w.left_local_lane), array_agg(w.local_sequence), array_agg(w.origin_sequence),
         array_agg(w.adopted), array_agg(w.refused), array_agg(w.digested)
  INTO v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs, v_w_adopted,
       v_w_refused, v_w_digested
  FROM (
  SELECT
    c.event_id,
    c.stream_id,
    c.tenant_scope,
    c.event_type,
    c.fills_origin AND NOT c.refused,
    c.local_sequence,
    c.origin_sequence,
    (c.fills_origin AND NOT c.refused) OR c.fills_sequence,
    c.refused,
    c.digested
  FROM (
    SELECT
      es.event_id,
      es.stream_id,
      COALESCE(es.scope ->> 't', '') AS tenant_scope,
      es.event_type,
      v_adoptable AND es.origin_service_id IS NULL AS fills_origin,
      COALESCE(v_adoptable AND es.origin_service_id = p_origin_service_id AND es.origin_commit_sequence IS NULL
        AND COALESCE(m.seq, 0) > 0, false) AS fills_sequence,
      COALESCE((fh.service IS NOT NULL AND fh.service <> c_unknown_service AND fh.service <> v_origin_name)
               OR (fh.service IS NULL AND fh.routed), false) AS refused,
      es.commit_sequence AS local_sequence,
      COALESCE(es.origin_commit_sequence, NULLIF(m.seq, 0)) AS origin_sequence,
      __DIGEST_ELIGIBLE_V2__(es) AS digested
    FROM (SELECT DISTINCT ON (u.eid) u.eid, u.seq FROM unnest(p_event_ids, p_commit_sequences) AS u(eid, seq) ORDER BY u.eid) m
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = m.eid
    -- The first hop's service, read only for an event the bundle would give an origin, and only when there is a
    -- name to compare it with: the one-time catch-up, never an event that already carries its origin.
    LEFT JOIN LATERAL (
      -- 594 (#2573): the first hop's service wherever it is kept (the row, its staged full form, its route), and whether
      -- the row was written by a path that stamps a route id: such a row recording no service was written here.
      SELECT __SCHEMA__._wh_first_hop_service(eb.event_id, eb.metadata) AS service,
             eb.metadata ? c_field_route_id AS routed
      FROM (SELECT eb0.event_id, eb0.metadata
            FROM __SCHEMA__.wh_event_body eb0
            WHERE eb0.event_id = es.event_id
              AND v_adoptable AND v_origin_name IS NOT NULL AND es.origin_service_id IS NULL) eb
    ) fh ON true
  ) c
  ) AS w(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence, adopted,
        refused, digested);

  -- 1285 (#3046): where the events leaving this service's lane sit above its sealed end, noted before they leave it; no
  -- epoch's refold records that part of the change.
  PERFORM __SCHEMA__._wh_note_local_rows_rewritten(array_agg(r.event_id))
  FROM unnest(v_w_ids, v_w_adopted, v_w_left_local) AS r(event_id, adopted, left_local_lane)
  WHERE r.adopted AND r.left_local_lane;

  UPDATE __SCHEMA__.wh_event_store es
  SET origin_service_id = p_origin_service_id, origin_commit_sequence = r.origin_sequence
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE es.event_id = r.event_id AND r.adopted;

  -- 301 (#2000): the local-lane statements below are driven by the streams the bundle moved, as an array the planner
  -- can see. Joined only against the temporary rows (which carry no statistics), the planner reached the digests
  -- through the primary key's leading column, which matches the whole local lane, and read every local bucket on
  -- every bundle. With the streams named, idx_stream_digests_stream finds the handful of buckets the bundle changes.
  SELECT array_agg(DISTINCT r.stream_id) INTO v_leaving_streams
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane;

  -- Digests: XOR is self-inverse, so an adopted event's hash leaves the local bucket and joins the origin's.
  -- 336 (#2106): every lane leaves through the one fold helper.
  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(__EMPTY_UUID__::uuid), array_agg(r.tenant_scope), array_agg(r.event_type), array_agg(r.stream_id),
    array_agg(r.event_id), 'unfold', now())
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane;
  DELETE FROM __SCHEMA__.wh_stream_digests d
  USING (SELECT DISTINCT r.tenant_scope, r.event_type, r.stream_id
         FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                       v_w_adopted, v_w_refused, v_w_digested)
                AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
                     adopted, refused, digested)
         WHERE r.adopted AND r.digested AND r.left_local_lane) l
  WHERE d.origin_service_id = __EMPTY_UUID__::uuid
    AND d.scope_tenant = l.tenant_scope AND d.event_type = l.event_type AND d.stream_id = l.stream_id
    AND d.stream_id = ANY(v_leaving_streams)
    AND d.event_count <= 0;

  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(p_origin_service_id), array_agg(r.tenant_scope), array_agg(r.event_type), array_agg(r.stream_id),
    array_agg(r.event_id), 'fold', now())
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane;

  -- Sealed epochs over the moved events: the origin's lane by origin sequence, the local lane by local sequence.
  SELECT MIN(r.origin_sequence), MAX(r.origin_sequence) INTO v_min, v_max
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE r.adopted AND r.digested AND r.origin_sequence IS NOT NULL;
  IF v_min IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_refold_epochs_covering(p_origin_service_id, v_min, v_max);
  END IF;

  SELECT MIN(r.local_sequence), MAX(r.local_sequence) INTO v_min, v_max
  FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                v_w_adopted, v_w_refused, v_w_digested)
         AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
              adopted, refused, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane AND r.local_sequence IS NOT NULL;
  SELECT f.epoch_width INTO v_width
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = __EMPTY_UUID__::uuid;
  IF v_min IS NOT NULL AND v_width IS NOT NULL
     AND __SCHEMA__.refold_digest_epochs(__EMPTY_UUID__::uuid, __SCHEMA__.wh_epoch_of(v_min, v_width), __SCHEMA__.wh_epoch_of(v_max, v_width)) > 0 THEN
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
  -- 1285 (#3046): the generation records the note above when no sealed epoch was refolded; with nothing noted, it is left.
  PERFORM __SCHEMA__._wh_bump_origin_generation();

  RETURN QUERY
  SELECT b.sid, b.tenant, b.etype, SUM(b.present)::int, SUM(b.adopted)::int, SUM(b.truncated)::int, SUM(b.foreign_origin)::int,
         SUM(b.superseded)::int
  FROM (
    SELECT r.stream_id AS sid, r.tenant_scope AS tenant, r.event_type AS etype, 1 AS present,
           r.adopted::int AS adopted, 0 AS truncated, r.refused::int AS foreign_origin, 0 AS superseded
    FROM unnest(v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_left_local, v_w_local_seqs, v_w_origin_seqs,
                  v_w_adopted, v_w_refused, v_w_digested)
           AS r(event_id, stream_id, tenant_scope, event_type, left_local_lane, local_sequence, origin_sequence,
                adopted, refused, digested)
    UNION ALL
    -- 252: a child store_inbox_messages refused to restore, keyed as every digest fold keys it (the stream, the
    -- scope's tenant, the emit chain's normalized type).
    SELECT i.stream_id, COALESCE(i.scope ->> 't', ''), __SCHEMA__.normalize_event_type(i.message_type), 0, 0, 1, 0, 0
    FROM __SCHEMA__.wh_inbox i
    JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = i.message_id
    WHERE i.message_id = ANY(p_event_ids)
      AND ist.error = __REPAIR_REFUSED_TRUNCATED__
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = i.message_id)
    UNION ALL
    -- 454 (#2350): a child a newer held copy of its key supersedes is satisfied: present, and counted apart.
    SELECT i.stream_id, COALESCE(i.scope ->> 't', ''), __SCHEMA__.normalize_event_type(i.message_type), 1, 0, 0, 0, 1
    FROM __SCHEMA__.wh_inbox i
    JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = i.message_id
    WHERE i.message_id = ANY(p_event_ids)
      AND ist.error = __REPAIR_SATISFIED_SUPERSEDED__
  ) b
  GROUP BY b.sid, b.tenant, b.etype
  ORDER BY b.sid, b.tenant, b.etype;
END;
$$ LANGUAGE plpgsql;

-- ── wh_reconcile_redelivered_bundles: last word 1285, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#redelivery-reconciles-run-as-a-batch</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_RefoldsEachSealedEpochOnce_NotOncePerBundleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_FillsEverySequence_AsTheSingleBundleCallsWouldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_AnEventTwoBundlesName_AdoptsOnce_ForTheFirstBundleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_EventsThatAlreadyCarryTheirOrigin_AdoptNothing_AndRefoldNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_ReportsOriginsFilled_ApartFromSequencesFilledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_AFirstHopNamingAnotherService_IsRefused_AndALaterBundleOfThatServiceAdoptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_MovesDigestsFromTheLocalLane_AndRefoldsTheLocalLaneOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_ReportsTheChildrenTheStoreRefusedToRestore_PerBundleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_MismatchedArrays_AreRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_UnderAGenericPlan_FindsStoredEventsByKey_NotAStoreScanAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>resilience/stream-integrity#per-bundle-work-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:ReconcileBatch_AfterTheSessionIsReset_WritesNothingToTheSystemCatalogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryReconcileEquivalenceSqlTests.cs:ReconcileBundles_GivesWhatTheWorkTableVersionGaveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/PerCallFunctionsCreateNoTemporaryTableTests.cs:NoFunctionCreatesATemporaryTable_OutsideTheExemptOnesAsync</tests>
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:RedeliveryReconcile_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reconcile_redelivered_bundles(
  p_bundle_origins   UUID[],     -- per bundle, by position (1-based): the origin it was published by
  p_bundle_names     TEXT[],     -- per bundle: the origin's service name from its first hop, or NULL
  p_event_bundles    INTEGER[],  -- per event: the position of its bundle in p_bundle_origins
  p_event_ids        UUID[],     -- per event: its id
  p_commit_sequences BIGINT[]    -- per event: its origin sequence, or NULL / 0 when the origin did not stamp one
) RETURNS TABLE(bundle INTEGER, stream_id UUID, tenant_scope TEXT, event_type TEXT, present_count INTEGER,
                adopted_count INTEGER, origins_filled_count INTEGER, refused_truncated_count INTEGER,
                refused_foreign_origin_count INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_flag_ephemeral CONSTANT INTEGER := 8;        -- EventFlags.Ephemeral (1 << 3)
  c_flag_at_most_once CONSTANT INTEGER := 32;    -- EventFlags.AtMostOnce (1 << 5), 214
  c_field_hops CONSTANT TEXT := 'Hops';          -- EnvelopeMetadata.Hops, as the emit chain stores it (230)
  c_unknown_service CONSTANT TEXT := 'unknown';  -- ServiceInstanceInfo.Unknown, lower-cased: no service identity
  v_local_service_id UUID;
  v_ids UUID[];
  v_origins UUID[];
  v_sequences BIGINT[];
  v_leaving_streams UUID[];
  v_local_width BIGINT;
  v_local_refolded INTEGER := 0;
  r_epoch RECORD;
  -- 420: one element per (bundle, stored event), in parallel arrays (was a temporary table).
  v_w_bundles INTEGER[];
  v_w_ids UUID[];
  v_w_streams UUID[];
  v_w_tenants TEXT[];
  v_w_types TEXT[];
  v_w_origins UUID[];
  v_w_local_seqs BIGINT[];
  v_w_origin_seqs BIGINT[];
  v_w_adopted BOOLEAN[];
  v_w_left_local BOOLEAN[];
  v_w_refused BOOLEAN[];
  v_w_digested BOOLEAN[];
BEGIN
  IF cardinality(p_bundle_origins) IS DISTINCT FROM cardinality(p_bundle_names) THEN
    RAISE EXCEPTION 'wh_reconcile_redelivered_bundles: % bundle origins but % bundle names',
      cardinality(p_bundle_origins), cardinality(p_bundle_names);
  END IF;
  IF cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_event_bundles)
     OR cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_commit_sequences) THEN
    RAISE EXCEPTION 'wh_reconcile_redelivered_bundles: % event ids, % bundle positions and % commit sequences',
      cardinality(p_event_ids), cardinality(p_event_bundles), cardinality(p_commit_sequences);
  END IF;

  -- The emit chain's normalization (087): the local service and the empty id are "locally originated".
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;

  -- Every bundle's streams' append locks, once, in the emit chain's order.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
  FROM (
    SELECT DISTINCT es.stream_id AS sid
    FROM unnest(p_event_ids) AS u(eid)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
    ORDER BY 1
  ) s;

  -- One row per (bundle, stored event). Each event adopts for the first bundle that can fill it; the others count it
  -- present only, as a later single-bundle call would have found it already filled.
  -- 420 (#2181): the rows are gathered into arrays by one statement. The temporary table was dropped by every
  -- session reset, and a pooled connection is reset each time it is handed out, so it was created again on almost
  -- every call: catalog rows written and deleted, an invalidation for every other session, fresh plans, and new
  -- statement-statistics entries per call. The bundle answer had the same fix in 369 (#2179).
  SELECT array_agg(g.bundle), array_agg(g.event_id), array_agg(g.stream_id), array_agg(g.tenant_scope),
         array_agg(g.event_type), array_agg(g.origin_service_id), array_agg(g.local_sequence),
         array_agg(g.origin_sequence), array_agg(g.adopted), array_agg(g.left_local_lane), array_agg(g.refused),
         array_agg(g.digested)
  INTO v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs, v_w_origin_seqs,
       v_w_adopted, v_w_left_local, v_w_refused, v_w_digested
  FROM (
  WITH bundles AS (
    SELECT b.pos,
           b.origin,
           b.origin IS NOT NULL AND b.origin <> __EMPTY_UUID__::uuid
             AND b.origin IS DISTINCT FROM v_local_service_id AS adoptable,
           NULLIF(NULLIF(lower(btrim(b.name)), ''), c_unknown_service) AS origin_name
    FROM unnest(p_bundle_origins, p_bundle_names) WITH ORDINALITY AS b(origin, name, pos)
  ), events AS (
    SELECT DISTINCT ON (u.pos, u.eid) u.pos::int AS pos, u.eid, NULLIF(u.seq, 0) AS seq
    FROM unnest(p_event_bundles, p_event_ids, p_commit_sequences) AS u(pos, eid, seq)
    ORDER BY u.pos, u.eid, u.seq DESC NULLS LAST
  ), candidates AS (
    SELECT
      e.pos,
      es.event_id,
      es.stream_id,
      COALESCE(es.scope ->> 't', '') AS tenant_scope,
      es.event_type,
      b.origin,
      es.commit_sequence AS local_sequence,
      es.origin_commit_sequence AS stored_sequence,
      e.seq,
      b.adoptable AND es.origin_service_id IS NULL AS fills_origin,
      COALESCE(b.adoptable AND es.origin_service_id = b.origin AND es.origin_commit_sequence IS NULL
        AND e.seq IS NOT NULL, false) AS fills_sequence,
      COALESCE(fh.service IS NOT NULL AND fh.service <> c_unknown_service AND fh.service <> b.origin_name, false)
        AS refused,
      __DIGEST_ELIGIBLE_V2__(es) AS digested
    FROM events e
    JOIN bundles b ON b.pos = e.pos
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = e.eid
    -- The first hop's service, read only for an event the bundle would give an origin, and only when there is a
    -- name to compare it with: the one-time catch-up, never an event that already carries its origin.
    LEFT JOIN LATERAL (
      SELECT NULLIF(lower(btrim(COALESCE(
               h.hop -> 'si' ->> 'sn',
               h.hop -> 'ServiceInstance' ->> 'ServiceName'))), '') AS service
      FROM (SELECT (eb.metadata -> c_field_hops) -> 0 AS hop
            FROM __SCHEMA__.wh_event_body eb
            WHERE eb.event_id = es.event_id
              AND b.adoptable AND b.origin_name IS NOT NULL AND es.origin_service_id IS NULL) h
    ) fh ON true
  ), judged AS (
    SELECT c.*, (c.fills_origin AND NOT c.refused) OR c.fills_sequence AS can_adopt
    FROM candidates c
  ), winners AS (
    SELECT DISTINCT ON (j.event_id) j.event_id, j.pos, j.origin, j.can_adopt, j.fills_origin AND NOT j.refused AS fills_origin
    FROM judged j
    ORDER BY j.event_id, j.can_adopt DESC, j.pos
  )
  SELECT
    j.pos,
    j.event_id,
    j.stream_id,
    j.tenant_scope,
    j.event_type,
    CASE WHEN w.can_adopt THEN w.origin END,
    j.local_sequence,
    CASE WHEN w.can_adopt THEN COALESCE(j.stored_sequence, j.seq, (
      SELECT max(o.seq) FROM judged o WHERE o.event_id = j.event_id AND o.origin = w.origin)) END,
    w.can_adopt AND w.pos = j.pos,
    w.can_adopt AND w.pos = j.pos AND w.fills_origin,
    -- Refused as a single-bundle call would have refused it: before the bundle that filled it, or when none did.
    j.refused AND (NOT w.can_adopt OR j.pos < w.pos),
    j.digested
  FROM judged j
  JOIN winners w ON w.event_id = j.event_id
  ) AS g(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence, origin_sequence,
        adopted, left_local_lane, refused, digested);

  -- The fills, as arrays the planner can see, so each stored event is found by its key.
  SELECT array_agg(r.event_id ORDER BY r.event_id), array_agg(r.origin_service_id ORDER BY r.event_id),
         array_agg(r.origin_sequence ORDER BY r.event_id)
  INTO v_ids, v_origins, v_sequences
  FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
         AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
              origin_sequence, adopted, left_local_lane, refused, digested)
  WHERE r.adopted;

  -- 1285 (#3046): where the events leaving this service's lane sit above its sealed end, noted before they leave it; no
  -- epoch's refold records that part of the change.
  PERFORM __SCHEMA__._wh_note_local_rows_rewritten(array_agg(r.event_id))
  FROM unnest(v_w_ids, v_w_adopted, v_w_left_local) AS r(event_id, adopted, left_local_lane)
  WHERE r.adopted AND r.left_local_lane;

  IF v_ids IS NOT NULL THEN
    UPDATE __SCHEMA__.wh_event_store es
    SET origin_service_id = m.origin, origin_commit_sequence = m.seq
    FROM unnest(v_ids, v_origins, v_sequences) AS m(eid, origin, seq)
    WHERE es.event_id = m.eid;
  END IF;

  -- Digests: XOR is self-inverse, so an adopted event's hash leaves the local bucket and joins its origin's.
  SELECT array_agg(DISTINCT r.stream_id) INTO v_leaving_streams
  FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
         AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
              origin_sequence, adopted, left_local_lane, refused, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane;

  IF v_leaving_streams IS NOT NULL THEN
    -- 336 (#2106): every lane leaves through the one fold helper.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(__EMPTY_UUID__::uuid), array_agg(r.tenant_scope), array_agg(r.event_type), array_agg(r.stream_id),
      array_agg(r.event_id), 'unfold', now())
    FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                  v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
           AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                origin_sequence, adopted, left_local_lane, refused, digested)
    WHERE r.adopted AND r.digested AND r.left_local_lane;
    DELETE FROM __SCHEMA__.wh_stream_digests d
    USING (SELECT DISTINCT r.tenant_scope, r.event_type, r.stream_id
           FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                         v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
                  AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                       origin_sequence, adopted, left_local_lane, refused, digested)
           WHERE r.adopted AND r.digested AND r.left_local_lane) l
    WHERE d.origin_service_id = __EMPTY_UUID__::uuid
      AND d.scope_tenant = l.tenant_scope AND d.event_type = l.event_type AND d.stream_id = l.stream_id
      AND d.stream_id = ANY(v_leaving_streams)
      AND d.event_count <= 0;

    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(r.origin_service_id), array_agg(r.tenant_scope), array_agg(r.event_type), array_agg(r.stream_id),
      array_agg(r.event_id), 'fold', now())
    FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                  v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
           AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                origin_sequence, adopted, left_local_lane, refused, digested)
    WHERE r.adopted AND r.digested AND r.left_local_lane;
  END IF;

  -- The sealed epochs that hold a moved event, each once: the origins' lanes by origin sequence.
  FOR r_epoch IN
    SELECT DISTINCT r.origin_service_id AS lane, __SCHEMA__.wh_epoch_of(r.origin_sequence, f.epoch_width) AS epoch, f.epoch_width AS width
    FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                  v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
           AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                origin_sequence, adopted, left_local_lane, refused, digested)
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = r.origin_service_id
    WHERE r.adopted AND r.digested AND r.origin_sequence IS NOT NULL
      AND r.origin_sequence >= 0 AND __SCHEMA__.wh_epoch_of(r.origin_sequence, f.epoch_width) <= f.closed_through_epoch
    ORDER BY 1, 2
  LOOP
    PERFORM __SCHEMA__._wh_fold_digest_epoch(r_epoch.lane, r_epoch.epoch, r_epoch.width, NOW());
  END LOOP;

  -- The local lane by local sequence; a refold there moves the origin generation, once.
  SELECT f.epoch_width INTO v_local_width
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = __EMPTY_UUID__::uuid;
  IF v_local_width IS NOT NULL THEN
    FOR r_epoch IN
      SELECT DISTINCT __SCHEMA__.wh_epoch_of(r.local_sequence, v_local_width) AS epoch
      FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                    v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
             AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                  origin_sequence, adopted, left_local_lane, refused, digested)
      JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = __EMPTY_UUID__::uuid
      WHERE r.adopted AND r.digested AND r.left_local_lane AND r.local_sequence IS NOT NULL
        AND r.local_sequence >= 0 AND __SCHEMA__.wh_epoch_of(r.local_sequence, v_local_width) <= f.closed_through_epoch
      ORDER BY 1
    LOOP
      PERFORM __SCHEMA__._wh_fold_digest_epoch(__EMPTY_UUID__::uuid, r_epoch.epoch, v_local_width, NOW());
      v_local_refolded := v_local_refolded + 1;
    END LOOP;
    IF v_local_refolded > 0 THEN
      PERFORM __SCHEMA__._wh_bump_origin_generation();
    END IF;
  END IF;
  -- 1285 (#3046): the generation records the note above when no sealed epoch was refolded; with nothing noted, it is left.
  PERFORM __SCHEMA__._wh_bump_origin_generation();

  RETURN QUERY
  SELECT x.pos, x.sid, x.tenant, x.etype, SUM(x.present)::int, SUM(x.adopted)::int, SUM(x.filled)::int,
         SUM(x.truncated)::int, SUM(x.foreign_origin)::int
  FROM (
    SELECT r.bundle AS pos, r.stream_id AS sid, r.tenant_scope AS tenant, r.event_type AS etype, 1 AS present,
           r.adopted::int AS adopted, r.left_local_lane::int AS filled, 0 AS truncated, r.refused::int AS foreign_origin
    FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                  v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
           AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                origin_sequence, adopted, left_local_lane, refused, digested)
    UNION ALL
    -- 252: a child store_inbox_messages refused to restore, keyed as every digest fold keys it (the stream, the
    -- scope's tenant, the emit chain's normalized type), for each bundle that named it.
    SELECT u.pos::int, i.stream_id, COALESCE(i.scope ->> 't', ''), __SCHEMA__.normalize_event_type(i.message_type),
           0, 0, 0, 1, 0
    FROM (SELECT DISTINCT p.pos, p.eid FROM unnest(p_event_bundles, p_event_ids) AS p(pos, eid)) u
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = u.eid
    JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = i.message_id
    WHERE ist.error = __REPAIR_REFUSED_TRUNCATED__
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = i.message_id)
  ) x
  GROUP BY x.pos, x.sid, x.tenant, x.etype
  ORDER BY x.pos, x.sid, x.tenant, x.etype;
END;
$$ LANGUAGE plpgsql;

-- ── wh_reconcile_redelivered_bundles_counting_satisfied: last word 1285, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#redelivery-reconciles-run-as-a-batch</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_RefoldsEachSealedEpochOnce_NotOncePerBundleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_FillsEverySequence_AsTheSingleBundleCallsWouldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_AnEventTwoBundlesName_AdoptsOnce_ForTheFirstBundleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_EventsThatAlreadyCarryTheirOrigin_AdoptNothing_AndRefoldNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_ReportsOriginsFilled_ApartFromSequencesFilledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_AFirstHopNamingAnotherService_IsRefused_AndALaterBundleOfThatServiceAdoptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_MovesDigestsFromTheLocalLane_AndRefoldsTheLocalLaneOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_ReportsTheChildrenTheStoreRefusedToRestore_PerBundleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_MismatchedArrays_AreRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileSqlTests.cs:Batch_UnderAGenericPlan_FindsStoredEventsByKey_NotAStoreScanAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>resilience/stream-integrity#per-bundle-work-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:ReconcileBatch_AfterTheSessionIsReset_WritesNothingToTheSystemCatalogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryReconcileEquivalenceSqlTests.cs:ReconcileBundlesCountingSatisfied_GivesWhatTheWorkTableVersionGave_WithNothingSatisfiedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/PerCallFunctionsCreateNoTemporaryTableTests.cs:NoFunctionCreatesATemporaryTable_OutsideTheExemptOnesAsync</tests>
-- <docs>resilience/stream-integrity#events-written-here-stay-local</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Batch_AnEventWrittenHere_WhoseSlimRowRecordsNoService_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Batch_HistoryWhoseStagedFormNamesTheBundlesOrigin_AdoptsAsync</tests>
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:RedeliveryReconcile_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reconcile_redelivered_bundles_counting_satisfied(
  p_bundle_origins   UUID[],     -- per bundle, by position (1-based): the origin it was published by
  p_bundle_names     TEXT[],     -- per bundle: the origin's service name from its first hop, or NULL
  p_event_bundles    INTEGER[],  -- per event: the position of its bundle in p_bundle_origins
  p_event_ids        UUID[],     -- per event: its id
  p_commit_sequences BIGINT[]    -- per event: its origin sequence, or NULL / 0 when the origin did not stamp one
) RETURNS TABLE(bundle INTEGER, stream_id UUID, tenant_scope TEXT, event_type TEXT, present_count INTEGER,
                adopted_count INTEGER, origins_filled_count INTEGER, refused_truncated_count INTEGER,
                refused_foreign_origin_count INTEGER,
                superseded_satisfied_count INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_flag_ephemeral CONSTANT INTEGER := 8;        -- EventFlags.Ephemeral (1 << 3)
  c_flag_at_most_once CONSTANT INTEGER := 32;    -- EventFlags.AtMostOnce (1 << 5), 214
  c_field_route_id CONSTANT TEXT := 'rid';      -- 285: the route id every route-stamping write path adds to the row
  c_unknown_service CONSTANT TEXT := 'unknown';  -- ServiceInstanceInfo.Unknown, lower-cased: no service identity
  v_local_service_id UUID;
  v_ids UUID[];
  v_origins UUID[];
  v_sequences BIGINT[];
  v_leaving_streams UUID[];
  v_local_width BIGINT;
  v_local_refolded INTEGER := 0;
  r_epoch RECORD;
  -- 420: one element per (bundle, stored event), in parallel arrays (was a temporary table).
  v_w_bundles INTEGER[];
  v_w_ids UUID[];
  v_w_streams UUID[];
  v_w_tenants TEXT[];
  v_w_types TEXT[];
  v_w_origins UUID[];
  v_w_local_seqs BIGINT[];
  v_w_origin_seqs BIGINT[];
  v_w_adopted BOOLEAN[];
  v_w_left_local BOOLEAN[];
  v_w_refused BOOLEAN[];
  v_w_digested BOOLEAN[];
BEGIN
  IF cardinality(p_bundle_origins) IS DISTINCT FROM cardinality(p_bundle_names) THEN
    RAISE EXCEPTION 'wh_reconcile_redelivered_bundles_counting_satisfied: % bundle origins but % bundle names',
      cardinality(p_bundle_origins), cardinality(p_bundle_names);
  END IF;
  IF cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_event_bundles)
     OR cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_commit_sequences) THEN
    RAISE EXCEPTION 'wh_reconcile_redelivered_bundles_counting_satisfied: % event ids, % bundle positions and % commit sequences',
      cardinality(p_event_ids), cardinality(p_event_bundles), cardinality(p_commit_sequences);
  END IF;

  -- The emit chain's normalization (087): the local service and the empty id are "locally originated".
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;

  -- Every bundle's streams' append locks, once, in the emit chain's order.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
  FROM (
    SELECT DISTINCT es.stream_id AS sid
    FROM unnest(p_event_ids) AS u(eid)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
    ORDER BY 1
  ) s;

  -- One row per (bundle, stored event). Each event adopts for the first bundle that can fill it; the others count it
  -- present only, as a later single-bundle call would have found it already filled.
  -- 420 (#2181): the rows are gathered into arrays by one statement. The temporary table was dropped by every
  -- session reset, and a pooled connection is reset each time it is handed out, so it was created again on almost
  -- every call: catalog rows written and deleted, an invalidation for every other session, fresh plans, and new
  -- statement-statistics entries per call. The bundle answer had the same fix in 369 (#2179).
  SELECT array_agg(g.bundle), array_agg(g.event_id), array_agg(g.stream_id), array_agg(g.tenant_scope),
         array_agg(g.event_type), array_agg(g.origin_service_id), array_agg(g.local_sequence),
         array_agg(g.origin_sequence), array_agg(g.adopted), array_agg(g.left_local_lane), array_agg(g.refused),
         array_agg(g.digested)
  INTO v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs, v_w_origin_seqs,
       v_w_adopted, v_w_left_local, v_w_refused, v_w_digested
  FROM (
  WITH bundles AS (
    SELECT b.pos,
           b.origin,
           b.origin IS NOT NULL AND b.origin <> __EMPTY_UUID__::uuid
             AND b.origin IS DISTINCT FROM v_local_service_id AS adoptable,
           NULLIF(NULLIF(lower(btrim(b.name)), ''), c_unknown_service) AS origin_name
    FROM unnest(p_bundle_origins, p_bundle_names) WITH ORDINALITY AS b(origin, name, pos)
  ), events AS (
    SELECT DISTINCT ON (u.pos, u.eid) u.pos::int AS pos, u.eid, NULLIF(u.seq, 0) AS seq
    FROM unnest(p_event_bundles, p_event_ids, p_commit_sequences) AS u(pos, eid, seq)
    ORDER BY u.pos, u.eid, u.seq DESC NULLS LAST
  ), candidates AS (
    SELECT
      e.pos,
      es.event_id,
      es.stream_id,
      COALESCE(es.scope ->> 't', '') AS tenant_scope,
      es.event_type,
      b.origin,
      es.commit_sequence AS local_sequence,
      es.origin_commit_sequence AS stored_sequence,
      e.seq,
      b.adoptable AND es.origin_service_id IS NULL AS fills_origin,
      COALESCE(b.adoptable AND es.origin_service_id = b.origin AND es.origin_commit_sequence IS NULL
        AND e.seq IS NOT NULL, false) AS fills_sequence,
      COALESCE((fh.service IS NOT NULL AND fh.service <> c_unknown_service AND fh.service <> b.origin_name)
               OR (fh.service IS NULL AND fh.routed), false)
        AS refused,
      __DIGEST_ELIGIBLE_V2__(es) AS digested
    FROM events e
    JOIN bundles b ON b.pos = e.pos
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = e.eid
    -- The first hop's service, read only for an event the bundle would give an origin, and only when there is a
    -- name to compare it with: the one-time catch-up, never an event that already carries its origin.
    LEFT JOIN LATERAL (
      -- 594 (#2573): the first hop's service wherever it is kept (the row, its staged full form, its route), and whether
      -- the row was written by a path that stamps a route id: such a row recording no service was written here.
      SELECT __SCHEMA__._wh_first_hop_service(eb.event_id, eb.metadata) AS service,
             eb.metadata ? c_field_route_id AS routed
      FROM (SELECT eb0.event_id, eb0.metadata
            FROM __SCHEMA__.wh_event_body eb0
            WHERE eb0.event_id = es.event_id
              AND b.adoptable AND b.origin_name IS NOT NULL AND es.origin_service_id IS NULL) eb
    ) fh ON true
  ), judged AS (
    SELECT c.*, (c.fills_origin AND NOT c.refused) OR c.fills_sequence AS can_adopt
    FROM candidates c
  ), winners AS (
    SELECT DISTINCT ON (j.event_id) j.event_id, j.pos, j.origin, j.can_adopt, j.fills_origin AND NOT j.refused AS fills_origin
    FROM judged j
    ORDER BY j.event_id, j.can_adopt DESC, j.pos
  )
  SELECT
    j.pos,
    j.event_id,
    j.stream_id,
    j.tenant_scope,
    j.event_type,
    CASE WHEN w.can_adopt THEN w.origin END,
    j.local_sequence,
    CASE WHEN w.can_adopt THEN COALESCE(j.stored_sequence, j.seq, (
      SELECT max(o.seq) FROM judged o WHERE o.event_id = j.event_id AND o.origin = w.origin)) END,
    w.can_adopt AND w.pos = j.pos,
    w.can_adopt AND w.pos = j.pos AND w.fills_origin,
    -- Refused as a single-bundle call would have refused it: before the bundle that filled it, or when none did.
    j.refused AND (NOT w.can_adopt OR j.pos < w.pos),
    j.digested
  FROM judged j
  JOIN winners w ON w.event_id = j.event_id
  ) AS g(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence, origin_sequence,
        adopted, left_local_lane, refused, digested);

  -- The fills, as arrays the planner can see, so each stored event is found by its key.
  SELECT array_agg(r.event_id ORDER BY r.event_id), array_agg(r.origin_service_id ORDER BY r.event_id),
         array_agg(r.origin_sequence ORDER BY r.event_id)
  INTO v_ids, v_origins, v_sequences
  FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
         AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
              origin_sequence, adopted, left_local_lane, refused, digested)
  WHERE r.adopted;

  -- 1285 (#3046): where the events leaving this service's lane sit above its sealed end, noted before they leave it; no
  -- epoch's refold records that part of the change.
  PERFORM __SCHEMA__._wh_note_local_rows_rewritten(array_agg(r.event_id))
  FROM unnest(v_w_ids, v_w_adopted, v_w_left_local) AS r(event_id, adopted, left_local_lane)
  WHERE r.adopted AND r.left_local_lane;

  IF v_ids IS NOT NULL THEN
    UPDATE __SCHEMA__.wh_event_store es
    SET origin_service_id = m.origin, origin_commit_sequence = m.seq
    FROM unnest(v_ids, v_origins, v_sequences) AS m(eid, origin, seq)
    WHERE es.event_id = m.eid;
  END IF;

  -- Digests: XOR is self-inverse, so an adopted event's hash leaves the local bucket and joins its origin's.
  SELECT array_agg(DISTINCT r.stream_id) INTO v_leaving_streams
  FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
         AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
              origin_sequence, adopted, left_local_lane, refused, digested)
  WHERE r.adopted AND r.digested AND r.left_local_lane;

  IF v_leaving_streams IS NOT NULL THEN
    -- 336 (#2106): every lane leaves through the one fold helper.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(__EMPTY_UUID__::uuid), array_agg(r.tenant_scope), array_agg(r.event_type), array_agg(r.stream_id),
      array_agg(r.event_id), 'unfold', now())
    FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                  v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
           AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                origin_sequence, adopted, left_local_lane, refused, digested)
    WHERE r.adopted AND r.digested AND r.left_local_lane;
    DELETE FROM __SCHEMA__.wh_stream_digests d
    USING (SELECT DISTINCT r.tenant_scope, r.event_type, r.stream_id
           FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                         v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
                  AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                       origin_sequence, adopted, left_local_lane, refused, digested)
           WHERE r.adopted AND r.digested AND r.left_local_lane) l
    WHERE d.origin_service_id = __EMPTY_UUID__::uuid
      AND d.scope_tenant = l.tenant_scope AND d.event_type = l.event_type AND d.stream_id = l.stream_id
      AND d.stream_id = ANY(v_leaving_streams)
      AND d.event_count <= 0;

    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(r.origin_service_id), array_agg(r.tenant_scope), array_agg(r.event_type), array_agg(r.stream_id),
      array_agg(r.event_id), 'fold', now())
    FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                  v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
           AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                origin_sequence, adopted, left_local_lane, refused, digested)
    WHERE r.adopted AND r.digested AND r.left_local_lane;
  END IF;

  -- The sealed epochs that hold a moved event, each once: the origins' lanes by origin sequence.
  FOR r_epoch IN
    SELECT DISTINCT r.origin_service_id AS lane, __SCHEMA__.wh_epoch_of(r.origin_sequence, f.epoch_width) AS epoch, f.epoch_width AS width
    FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                  v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
           AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                origin_sequence, adopted, left_local_lane, refused, digested)
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = r.origin_service_id
    WHERE r.adopted AND r.digested AND r.origin_sequence IS NOT NULL
      AND r.origin_sequence >= 0 AND __SCHEMA__.wh_epoch_of(r.origin_sequence, f.epoch_width) <= f.closed_through_epoch
    ORDER BY 1, 2
  LOOP
    PERFORM __SCHEMA__._wh_fold_digest_epoch(r_epoch.lane, r_epoch.epoch, r_epoch.width, NOW());
  END LOOP;

  -- The local lane by local sequence; a refold there moves the origin generation, once.
  SELECT f.epoch_width INTO v_local_width
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = __EMPTY_UUID__::uuid;
  IF v_local_width IS NOT NULL THEN
    FOR r_epoch IN
      SELECT DISTINCT __SCHEMA__.wh_epoch_of(r.local_sequence, v_local_width) AS epoch
      FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                    v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
             AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                  origin_sequence, adopted, left_local_lane, refused, digested)
      JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = __EMPTY_UUID__::uuid
      WHERE r.adopted AND r.digested AND r.left_local_lane AND r.local_sequence IS NOT NULL
        AND r.local_sequence >= 0 AND __SCHEMA__.wh_epoch_of(r.local_sequence, v_local_width) <= f.closed_through_epoch
      ORDER BY 1
    LOOP
      PERFORM __SCHEMA__._wh_fold_digest_epoch(__EMPTY_UUID__::uuid, r_epoch.epoch, v_local_width, NOW());
      v_local_refolded := v_local_refolded + 1;
    END LOOP;
    IF v_local_refolded > 0 THEN
      PERFORM __SCHEMA__._wh_bump_origin_generation();
    END IF;
  END IF;
  -- 1285 (#3046): the generation records the note above when no sealed epoch was refolded; with nothing noted, it is left.
  PERFORM __SCHEMA__._wh_bump_origin_generation();

  RETURN QUERY
  SELECT x.pos, x.sid, x.tenant, x.etype, SUM(x.present)::int, SUM(x.adopted)::int, SUM(x.filled)::int,
         SUM(x.truncated)::int, SUM(x.foreign_origin)::int, SUM(x.superseded)::int
  FROM (
    SELECT r.bundle AS pos, r.stream_id AS sid, r.tenant_scope AS tenant, r.event_type AS etype, 1 AS present,
           r.adopted::int AS adopted, r.left_local_lane::int AS filled, 0 AS truncated, r.refused::int AS foreign_origin,
           0 AS superseded
    FROM unnest(v_w_bundles, v_w_ids, v_w_streams, v_w_tenants, v_w_types, v_w_origins, v_w_local_seqs,
                  v_w_origin_seqs, v_w_adopted, v_w_left_local, v_w_refused, v_w_digested)
           AS r(bundle, event_id, stream_id, tenant_scope, event_type, origin_service_id, local_sequence,
                origin_sequence, adopted, left_local_lane, refused, digested)
    UNION ALL
    -- 252: a child store_inbox_messages refused to restore, keyed as every digest fold keys it (the stream, the
    -- scope's tenant, the emit chain's normalized type), for each bundle that named it.
    SELECT u.pos::int, i.stream_id, COALESCE(i.scope ->> 't', ''), __SCHEMA__.normalize_event_type(i.message_type),
           0, 0, 0, 1, 0, 0
    FROM (SELECT DISTINCT p.pos, p.eid FROM unnest(p_event_bundles, p_event_ids) AS p(pos, eid)) u
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = u.eid
    JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = i.message_id
    WHERE ist.error = __REPAIR_REFUSED_TRUNCATED__
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = i.message_id)
    UNION ALL
    -- 454 (#2350): a child a newer held copy of its key supersedes is satisfied: present, and counted apart.
    SELECT u.pos::int, i.stream_id, COALESCE(i.scope ->> 't', ''), __SCHEMA__.normalize_event_type(i.message_type),
           1, 0, 0, 0, 0, 1
    FROM (SELECT DISTINCT p.pos, p.eid FROM unnest(p_event_bundles, p_event_ids) AS p(pos, eid)) u
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = u.eid
    JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = i.message_id
    WHERE ist.error = __REPAIR_SATISFIED_SUPERSEDED__
  ) x
  GROUP BY x.pos, x.sid, x.tenant, x.etype
  ORDER BY x.pos, x.sid, x.tenant, x.etype;
END;
$$ LANGUAGE plpgsql;

-- ── wh_record_removed_rebuild_lines: last word 1320, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- The read-back's record of one object (p_stream_id, p_first_version): each line, received or written here, for every
-- queued group that needs the stream, at the epoch its removal sits in. Returns whether the object was still owed.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Rebuild_AGroupItCannotDecide_IsReadBackFromItsObjects_AndRebuiltAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_removed_rebuild_lines(
  p_stream_id UUID,
  p_first_version BIGINT,
  p_event_ids UUID[],
  p_origins UUID[],
  p_scopes TEXT[],
  p_event_types TEXT[],
  p_flags INTEGER[],
  p_positions BIGINT[]
) RETURNS BOOLEAN AS $$
DECLARE
  c_flag_superseding CONSTANT INTEGER := 128;  -- EventFlags.Superseding (1 << 7)
  v_marked INTEGER;
BEGIN
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));

  UPDATE __SCHEMA__.wh_archive_manifest m
  SET removed_rebuild_owed = false
  WHERE m.stream_id = p_stream_id AND m.first_version = p_first_version AND m.removed_rebuild_owed;
  GET DIAGNOSTICS v_marked = ROW_COUNT;
  IF v_marked = 0 THEN
    RETURN false;
  END IF;

  -- A superseding event counts as its key's slot, which a line does not carry: its group cannot be rebuilt.
  UPDATE __SCHEMA__.wh_removed_rebuilds b
  SET refused_reason = 'superseding', refused_at = NOW()
  FROM unnest(p_origins, p_scopes, p_event_types, p_flags) AS e(origin, scope, event_type, flags)
  JOIN __SCHEMA__.wh_removed_rebuild_streams s
    ON s.stream_id = p_stream_id AND s.origin_service_id = COALESCE(e.origin, __EMPTY_UUID__::uuid)
   AND s.scope_tenant = COALESCE(e.scope::jsonb ->> 't', '') AND s.event_type = e.event_type
  WHERE COALESCE(e.flags, 0) & c_flag_superseding <> 0
    AND b.origin_service_id = s.origin_service_id AND b.scope_tenant = s.scope_tenant AND b.event_type = s.event_type
    AND b.refused_reason IS NULL;

  INSERT INTO __SCHEMA__.wh_removed_rebuild_lines (origin_service_id, scope_tenant, event_type, digest_id, epoch)
  SELECT s.origin_service_id, s.scope_tenant, s.event_type, e.event_id,
         CASE WHEN e.pos IS NOT NULL THEN __SCHEMA__.wh_epoch_of(e.pos, __SCHEMA__._wh_epoch_width(s.origin_service_id))
              WHEN u.placed_position IS NOT NULL THEN __SCHEMA__.wh_epoch_of(u.placed_position, __SCHEMA__._wh_epoch_width(s.origin_service_id))
              ELSE -1 END
  FROM unnest(p_event_ids, p_origins, p_scopes, p_event_types, p_flags, p_positions)
    AS e(event_id, origin, scope, event_type, flags, pos)
  JOIN __SCHEMA__.wh_removed_rebuild_streams s
    ON s.stream_id = p_stream_id AND s.origin_service_id = COALESCE(e.origin, __EMPTY_UUID__::uuid)
   AND s.scope_tenant = COALESCE(e.scope::jsonb ->> 't', '') AND s.event_type = e.event_type
  LEFT JOIN __SCHEMA__.wh_unplaced_carried_events u ON u.event_id = e.event_id
  WHERE __DIGEST_ELIGIBLE_V2__(e) AND COALESCE(e.flags, 0) & c_flag_superseding = 0
  ORDER BY 1, 2, 3, 4
  ON CONFLICT (origin_service_id, scope_tenant, event_type, digest_id) DO NOTHING;

  UPDATE __SCHEMA__.wh_removed_rebuild_streams s
  SET read = true
  WHERE s.stream_id = p_stream_id AND s.source = 'object'
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_manifest m WHERE m.stream_id = p_stream_id AND m.removed_rebuild_owed);
  RETURN true;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_removed_rebuild_lines(UUID, BIGINT, UUID[], UUID[], TEXT[], TEXT[], INTEGER[], BIGINT[]) IS
  '1320 (#3074): records the lines of one archived object for every group queued for the rebuild of its removed rows that needs the stream, each at the epoch its removal sits in (its position at the cut, else its placement record''s, else -1), and clears the object''s flag. FALSE when the object was no longer owed.';

-- ── wh_recount_mixed_lane_keys: last word 988, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:TheUpgrade_RecountsTheStreamsOfMixedLaneKeys_AndBumpsTheGenerationOnce_WhenThisServicesLaneIsAmongThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:TheUpgrade_OfReceivedLanesOnly_LeavesTheGenerationAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:TheUpgrade_WithNoMixedLaneKey_RecountsNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_recount_mixed_lane_keys() RETURNS INTEGER AS $$
DECLARE
  v_streams UUID[];
  v_lane UUID;
  v_epoch BIGINT;
  v_width BIGINT;
  v_local_from BIGINT;
BEGIN
  SELECT array_agg(DISTINCT m.stream_id) INTO v_streams
  FROM (
    SELECT es.stream_id
    FROM __SCHEMA__.wh_event_store es
    WHERE es.supersede_key IS NOT NULL
    GROUP BY es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key
    HAVING COUNT(DISTINCT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid)) > 1
  ) m;
  IF v_streams IS NULL THEN
    RETURN 0;
  END IF;

  PERFORM 1 FROM __SCHEMA__._wh_heal_stream_digests(v_streams, INTERVAL '0 seconds', false);

  FOR v_lane, v_epoch, v_width IN
    SELECT DISTINCT f.origin_service_id, __SCHEMA__.wh_epoch_of(p.pos, f.epoch_width), f.epoch_width
    FROM (
      SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane,
             COALESCE(es.supersede_slot_at,
                      CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS pos
      FROM __SCHEMA__.wh_event_store es
      WHERE es.stream_id = ANY(v_streams) AND es.supersede_key IS NOT NULL
    ) p
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = p.lane
    WHERE p.pos IS NOT NULL AND __SCHEMA__.wh_epoch_of(p.pos, f.epoch_width) <= f.closed_through_epoch
    ORDER BY 1, 2
  LOOP
    PERFORM __SCHEMA__._wh_fold_digest_epoch(v_lane, v_epoch, v_width, NOW());
  END LOOP;

  -- This service's own lane moved where it holds a copy of such a key: its consumers verify it again from there.
  SELECT MIN(COALESCE(es.supersede_slot_at, es.commit_sequence, 0)) INTO v_local_from
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = ANY(v_streams) AND es.supersede_key IS NOT NULL AND es.origin_service_id IS NULL;
  IF v_local_from IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_note_origin_rewrite(v_local_from);
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
  RETURN cardinality(v_streams);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_recount_mixed_lane_keys() IS
  '988 (#2865): heals the stored digests of every stream holding a superseding key in more than one lane, refolds the sealed epochs their copies sit in, and bumps the origin generation once (noting this service''s lane as rewritten from the lowest such position) when one of the copies is its own. Returns the streams recounted. Run once by this migration.';

-- ── _wh_refold_epochs_covering_types: last word 1250, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ARangeAboveTheSealedEnd_IsRecordedFromItsStartToItsEnd_WithoutTypesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ARangeAboveTheSealedEnd_IsRecordedForTheTypesTheCallerNamesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ARangeInSealedEpochs_IsRecordedByTheTypesItsRefoldsChangedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ARangeWithNoEndAndNoFrontier_IsRecordedFromItsStartWithNoEndAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_refold_epochs_covering_types(
  p_lane    UUID,
  p_min_seq BIGINT,
  p_max_seq BIGINT,
  p_types   TEXT[]
) RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_width BIGINT;
  v_through BIGINT;
  v_sealed_end BIGINT;
BEGIN
  SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_through
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = p_lane;

  IF p_lane = __EMPTY_UUID__::uuid THEN
    v_sealed_end := CASE WHEN v_width IS NULL THEN 0 ELSE __SCHEMA__.wh_epoch_start(GREATEST(v_through, -1) + 1, v_width) END;
    IF p_max_seq IS NULL OR p_max_seq >= GREATEST(p_min_seq, v_sealed_end) THEN
      PERFORM __SCHEMA__._wh_note_origin_rewrite_range(GREATEST(p_min_seq, v_sealed_end), p_max_seq + 1, p_types);
    END IF;
  END IF;

  IF v_width IS NULL THEN
    RETURN;
  END IF;
  PERFORM __SCHEMA__.refold_digest_epochs(p_lane, __SCHEMA__.wh_epoch_of(p_min_seq, v_width), COALESCE(__SCHEMA__.wh_epoch_of(p_max_seq, v_width), v_through));
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_refold_epochs_covering_types(UUID, BIGINT, BIGINT, TEXT[]) IS
  'Internal (#3046): refolds the sealed epochs of a lane a rewrite of [p_min_seq, p_max_seq] covered, the sealed part noted through each epoch''s refold, by the types whose bucket changed, and the part above the local lane''s sealed end over its range, for the types the caller changed (NULL: not known).';

-- ── wh_resolve_double_counted_slot: last word 991, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoubleCountedSlotSqlTests.cs:AKeyCountedTwice_IsRecognizedByTheOriginsDifference_AndCountedOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoubleCountedSlotSqlTests.cs:ADifferenceOfAnyOtherShape_TouchesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_resolve_double_counted_slot(
  p_lane UUID, p_tenant TEXT, p_type TEXT, p_stream_id UUID, p_lo BIGINT, p_hi BIGINT, p_now TIMESTAMPTZ)
RETURNS BOOLEAN AS $$
DECLARE
  v_copy RECORD;
  v_width BIGINT;
  v_closed BIGINT;
BEGIN
  IF NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_stream_digests d
    WHERE d.origin_service_id = p_lane AND d.scope_tenant = COALESCE(p_tenant, '') AND d.event_type = p_type
      AND d.stream_id = p_stream_id AND COALESCE(d.carried_count, 0) > 0) THEN
    RETURN FALSE;
  END IF;

  SELECT es.stream_id, COALESCE(es.supersede_group, es.event_type) AS grp, es.supersede_key AS k,
         COALESCE(es.supersede_slot_at,
                  CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS place
    INTO v_copy
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id AND es.supersede_key IS NOT NULL
    AND COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) = p_lane
    AND COALESCE(es.scope ->> 't', '') = COALESCE(p_tenant, '')
    AND COALESCE(es.supersede_slot_type, es.event_type) = p_type
    AND __SCHEMA__._wh_digest_lane(__SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key), 0) = p_lo
    AND __SCHEMA__._wh_digest_lane(__SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key), 1) = p_hi
    AND __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key,
                                     es.origin_service_id, es.origin_commit_sequence, es.version)
  LIMIT 1;
  IF v_copy IS NULL OR v_copy.k IS NULL THEN
    RETURN FALSE;
  END IF;

  INSERT INTO __SCHEMA__.wh_carried_slots (lane, stream_id, slot_group, slot_key, place, carried_at)
  VALUES (p_lane, v_copy.stream_id, v_copy.grp, v_copy.k, NULL, p_now)
  ON CONFLICT DO NOTHING;

  PERFORM 1 FROM __SCHEMA__._wh_heal_stream_digests(ARRAY[p_stream_id], INTERVAL '0 seconds', false);

  SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_closed
  FROM __SCHEMA__.wh_digest_epoch_frontiers f WHERE f.origin_service_id = p_lane;
  IF v_width IS NOT NULL AND v_copy.place IS NOT NULL AND __SCHEMA__.wh_epoch_of(v_copy.place, v_width) <= v_closed THEN
    PERFORM __SCHEMA__._wh_fold_digest_epoch(p_lane, __SCHEMA__.wh_epoch_of(v_copy.place, v_width), v_width, p_now);
  END IF;
  RETURN TRUE;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_resolve_double_counted_slot(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT, TIMESTAMPTZ) IS
  '991 (#2865): when a bucket that carries something differs from its origin''s by exactly one counted copy''s slot lanes, with one event more, records that copy''s key carried (it was counted twice), heals the stream''s digests and refolds the copy''s sealed epoch. Returns whether it did.';

-- ── wh_retire_event_types: last word 1252, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>fundamentals/events/retired-event-types#what-the-purge-does</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_RemovesEveryEventOfTheType_FromAMixedStream_AndTheOtherTypesStayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_UnfoldsTheTypeFromTheDigests_SoTheyEqualARecount_AndRefoldsAndBumpsOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_DropsWhatACutCarriedForTheType_AndItsRemovedEpochRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_TakesTheEventsCompanionRows_AndKeepsTheirDeduplicationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_AStreamAGateHolds_WaitsWhole_AndTheOthersAreRetiredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_TakesAtMostTheBatchOfStreams_AndTheNextBatchTakesTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_ASupersedingType_UnfoldsEachKeysSlotOnce_AndASlotSharedWithAStayingTypeIsHandedOnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_DebugMode_NoNames_OrNothingStored_ChangeNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_ACursorOnARetiredEvent_StepsBackToTheEventBeforeIt_AndTheStreamIsPurgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_ACursorWithNoEarlierEventToStepBackTo_KeepsTheStreamWaitingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_ACursorWithOtherWorkPendingBeforeIt_KeepsTheStreamWaitingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_TheStreamsFirstEvent_LeavesItsBusinessTimeOnTheLedgerAsync</tests>
-- <docs>resilience/stream-integrity#retired-event-types</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CleanupIntegrityMatrixTests.cs:CleanupAndIntegrity_Converge_AndAGenuineLossBesideTheCleanupIsStillRepairedAsync</tests>
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.cs:RetiredTypePurge_RecordsOnlyTheRetiredTypes_AboveTheSealedEndTooAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceRewriteTests.cs:RetiringATypeTheConsumerDoesNotConsume_LeavesItsSealWhereItWasAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_retire_event_types(p_names TEXT[], p_batch_streams INTEGER DEFAULT 500)
RETURNS TABLE(events_retired BIGINT, streams_retired INTEGER, streams_waiting INTEGER, status TEXT) AS $$
DECLARE
  v_debug BOOLEAN;
  v_stored TEXT[];
  v_streams UUID[];
  v_leaving UUID[];
  v_waiting UUID[];
  v_victims UUID[];
  v_done UUID[];
  v_held INTEGER := 0;
  v_lanes UUID[];
  v_mins BIGINT[];
  v_maxs BIGINT[];
  v_i INTEGER;
  v_deleted BIGINT := 0;
  v_rewritten_types TEXT[];
BEGIN
  IF COALESCE(cardinality(p_names), 0) = 0 THEN
    RETURN QUERY SELECT 0::BIGINT, 0, 0, 'ok'::TEXT;
    RETURN;
  END IF;

  -- debug_mode keeps every event for forensics, as every other reaper does.
  SELECT COALESCE(
    (SELECT s.setting_value::BOOLEAN FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'debug_mode'),
    FALSE
  ) INTO v_debug;
  IF v_debug THEN
    RETURN QUERY SELECT 0::BIGINT, 0, 0, 'skipped (debug_mode=true)'::TEXT;
    RETURN;
  END IF;

  SELECT array_agg(DISTINCT n.stored_name) INTO v_stored
  FROM __SCHEMA__.wh_retired_event_type_names(p_names) n
  WHERE n.stored_name IS NOT NULL;
  IF v_stored IS NULL THEN
    RETURN QUERY SELECT 0::BIGINT, 0, 0, 'ok'::TEXT;
    RETURN;
  END IF;

  -- The streams a gate holds wait whole: the stamper has not reached one of their retired events, a destruction hold
  -- is active on one, or a snapshot rests on one (a rewind restores a snapshot and moves the cursor onto its event).
  SELECT COUNT(DISTINCT g.stream_id)::INTEGER INTO v_held
  FROM __SCHEMA__.wh_event_store g
  WHERE g.event_type = ANY(v_stored)
    AND (g.commit_sequence IS NULL
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h WHERE h.event_id = g.event_id AND h.hold_until > NOW())
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_snapshots sn
                 WHERE sn.stream_id = g.stream_id AND sn.snapshot_event_id = g.event_id));

  -- The batch: streams holding a retired event, none of which a gate holds, in stream id order.
  SELECT array_agg(c.stream_id ORDER BY c.stream_id) INTO v_streams
  FROM (
    SELECT DISTINCT es.stream_id
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_type = ANY(v_stored)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store g
        WHERE g.stream_id = es.stream_id
          AND g.event_type = ANY(v_stored)
          AND (g.commit_sequence IS NULL
            OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h WHERE h.event_id = g.event_id AND h.hold_until > NOW())
            OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_snapshots sn
                       WHERE sn.stream_id = g.stream_id AND sn.snapshot_event_id = g.event_id)))
    ORDER BY es.stream_id
    LIMIT GREATEST(p_batch_streams, 1)
  ) c;
  IF v_streams IS NULL THEN
    RETURN QUERY SELECT 0::BIGINT, 0, v_held,
      CASE WHEN v_held > 0 THEN 'waiting (' || v_held || ' streams held)' ELSE 'ok' END;
    RETURN;
  END IF;

  -- The emit chains' per-stream locks, in stream id order, so nothing is appended to, truncated from or archived out of
  -- these streams while their events are judged and removed.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || u.sid::text))
  FROM unnest(v_streams) AS u(sid)
  ORDER BY u.sid;

  SELECT array_agg(es.event_id) INTO v_leaving
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = ANY(v_streams) AND es.event_type = ANY(v_stored);

  -- A cursor resting on a retired event steps back to the stream's last event before it, which its perspective applied
  -- too: the one hand-on every removal shares (538).
  PERFORM __SCHEMA__._wh_hand_on_cursors(v_leaving, v_streams, FALSE);

  -- Read again under the locks: a stream whose retired events a gate now holds, or a cursor still rests on, waits whole.
  SELECT COALESCE(array_agg(DISTINCT es.stream_id), ARRAY[]::UUID[]) INTO v_waiting
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(v_leaving)
    AND (es.commit_sequence IS NULL
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h WHERE h.event_id = es.event_id AND h.hold_until > NOW())
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_snapshots sn
                 WHERE sn.stream_id = es.stream_id AND sn.snapshot_event_id = es.event_id)
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_cursors cu
                 WHERE cu.stream_id = es.stream_id AND cu.last_event_id = es.event_id));

  SELECT array_agg(es.event_id), array_agg(DISTINCT es.stream_id) INTO v_victims, v_done
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(v_leaving) AND es.stream_id <> ALL(v_waiting);

  IF v_victims IS NOT NULL THEN
    -- 1252 (#3046): the types this purge changes, read before the victims go: the retired types, and those that share a
    -- superseding key with a victim (a slot is handed on to them below).
    v_rewritten_types := v_stored || __SCHEMA__._wh_rewritten_types_of(v_victims);

    -- The sequence range of the counted victims and of the retired types' removed-epoch rows, per lane, for the epoch
    -- refold after the delete (as 263). An epoch row's range is its epoch's.
    SELECT array_agg(t.lane), array_agg(t.mn), array_agg(t.mx)
    INTO v_lanes, v_mins, v_maxs
    FROM (
      SELECT r.lane, MIN(r.mn) AS mn, MAX(r.mx) AS mx
      FROM (
        SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane,
               CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END AS mn,
               CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END AS mx
        FROM __SCHEMA__.wh_event_store es
        WHERE es.event_id = ANY(v_victims)
          AND __DIGEST_ELIGIBLE_V2__(es)
        UNION ALL
        SELECT er.origin_service_id, __SCHEMA__.wh_epoch_start(er.epoch_id, __SCHEMA__._wh_epoch_width(er.origin_service_id)),
               __SCHEMA__.wh_epoch_start(er.epoch_id + 1, __SCHEMA__._wh_epoch_width(er.origin_service_id)) - 1
        FROM __SCHEMA__.wh_digest_epoch_removed er
        WHERE er.event_type = ANY(v_stored)
          AND er.epoch_id >= 0
      ) r
      WHERE r.mn IS NOT NULL
      GROUP BY r.lane
    ) t;

    -- Unfold the victims from their stream buckets through the one fold. A superseding copy counts as its key's slot
    -- through the key's anchor; the whole stream leaves, so each slot is unfolded once. A key whose copies of another
    -- type of its group stay keeps its slot: it is handed on to them below, not unfolded.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(COALESCE(es.scope ->> 't', '')),
      array_agg(es.event_type), array_agg(es.stream_id), array_agg(es.event_id), 'unfold', NOW())
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_victims)
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND NOT (es.supersede_key IS NOT NULL AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store k
        WHERE k.stream_id = es.stream_id
          AND COALESCE(k.supersede_group, k.event_type) = COALESCE(es.supersede_group, es.event_type)
          AND k.supersede_key = es.supersede_key
          AND k.event_id <> ALL(v_victims)));
    PERFORM __SCHEMA__._wh_hand_on_slots(v_victims);

    -- A retired type is counted by no digest: its buckets in these streams with no live part left go, with whatever cuts
    -- carried into them (460), and so do its removed-epoch rows. Any other bucket the unfold emptied goes too.
    DELETE FROM __SCHEMA__.wh_stream_digests d
    WHERE d.stream_id = ANY(v_done)
      AND (d.event_count <= 0
        OR (d.event_type = ANY(v_stored) AND d.event_count - COALESCE(d.carried_count, 0) <= 0));
    DELETE FROM __SCHEMA__.wh_digest_epoch_removed er WHERE er.event_type = ANY(v_stored);

    PERFORM __SCHEMA__._wh_keep_stream_start(v_victims);

    -- Each victim's companion rows go with it. Deduplication rows stay: a resend of a retired event is recognized as
    -- one, and the receive boundary turns away the type anyway.
    DELETE FROM __SCHEMA__.wh_perspective_events pe WHERE pe.event_id = ANY(v_victims);
    DELETE FROM __SCHEMA__.wh_perspective_applied pa WHERE pa.event_id = ANY(v_victims);
    DELETE FROM __SCHEMA__.wh_lifecycle_completions lc WHERE lc.event_id = ANY(v_victims);
    DELETE FROM __SCHEMA__.wh_event_destruction_hold h WHERE h.event_id = ANY(v_victims);
    DELETE FROM __SCHEMA__.wh_superseded_events q WHERE q.event_id = ANY(v_victims);

    -- Bodies first, then pointers.
    DELETE FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = ANY(v_victims);
    DELETE FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ANY(v_victims);
    GET DIAGNOSTICS v_deleted = ROW_COUNT;

    -- A retirement is a rule change: refold the sealed epochs the type sat in, then bump the generation once, floored at
    -- the lowest position touched, so consumers lower their seals that far and re-verify instead of alarming (093, 408).
    IF v_lanes IS NOT NULL THEN
      FOR v_i IN 1 .. array_length(v_lanes, 1) LOOP
        PERFORM __SCHEMA__._wh_refold_epochs_covering_types(v_lanes[v_i], v_mins[v_i], v_maxs[v_i], v_rewritten_types);
      END LOOP;
      PERFORM __SCHEMA__._wh_bump_origin_generation();
    END IF;
  END IF;

  v_held := v_held + COALESCE(cardinality(v_waiting), 0);
  RETURN QUERY SELECT v_deleted, COALESCE(cardinality(v_done), 0), v_held,
    CASE WHEN v_held > 0 THEN 'ok (' || v_held || ' streams waiting)' ELSE 'ok' END;
END;
$$ LANGUAGE plpgsql;

-- ── _wh_touch_sealed_epochs: last word 592, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AnExplicitRefoldAfterTheChange_LeavesNothingForTheCommitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AnIneligibleEvent_IntoASealedEpoch_IsNotRecordedAsATouchAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_touch_sealed_epochs(p_lanes UUID[], p_positions BIGINT[]) RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_sealed_epoch_touches (txid, origin_service_id, epoch_id)
  SELECT DISTINCT txid_current(), m.lane, __SCHEMA__.wh_epoch_of(m.pos, f.epoch_width)
  FROM unnest(p_lanes, p_positions) AS m(lane, pos)
  JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = m.lane
  WHERE m.pos IS NOT NULL AND m.pos >= 0
    AND __SCHEMA__.wh_epoch_of(m.pos, f.epoch_width) <= f.closed_through_epoch
  ORDER BY 2, 3
  ON CONFLICT DO NOTHING;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_touch_sealed_epochs(UUID[], BIGINT[]) IS
'Internal (#2572): records, for this transaction, the sealed epochs the (lane, position) pairs fall in, for the commit to refold.';

-- ── _wh_uncarry_restored: last word 1255, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Restore_OfAStreamWhoseCarriedDetailRolledOff_GivesItsEventsBackAndLeavesTheBucketAsItWasAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Restore_OfAStreamArchivedBeforeCutsCarried_FoldsItBackAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceScenarioTests.cs:Scenario_RunToItsFixedPoint_ReachesTheVerdictItRecordsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_uncarry_restored(p_event_ids UUID[], p_now TIMESTAMPTZ)
RETURNS BOOLEAN AS $$
DECLARE
  v_short BOOLEAN;
  v_buckets INTEGER;   -- the buckets and removed rows updated; read so both updates run
  v_epochs INTEGER;
  v_placed_ids UUID[];    -- 801: the restored events placed since their cut, and where
  v_placed_at BIGINT[];
BEGIN
  IF COALESCE(cardinality(p_event_ids), 0) = 0 THEN
    RETURN TRUE;
  END IF;

  -- 989: a restored copy is its lane's oldest again: the record of its carried key goes first, so it is judged an
  -- anchor and its count comes back out of what was carried.
  DELETE FROM __SCHEMA__.wh_carried_slots cs
  USING __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids) AND es.supersede_key IS NOT NULL
    AND cs.lane = COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AND cs.stream_id = es.stream_id
    AND cs.slot_group = COALESCE(es.supersede_group, es.event_type) AND cs.slot_key = es.supersede_key;

  -- 801 (#2700): a restored event is held again, and asked for as a held one; its carried record goes.
  WITH gone AS (
    DELETE FROM __SCHEMA__.wh_unplaced_carried_events u
    WHERE u.event_id = ANY(p_event_ids)
    RETURNING u.event_id, u.placed_position
  )
  SELECT COALESCE(array_agg(g.event_id ORDER BY g.event_id) FILTER (WHERE g.placed_position IS NOT NULL), ARRAY[]::UUID[]),
         COALESCE(array_agg(g.placed_position ORDER BY g.event_id) FILTER (WHERE g.placed_position IS NOT NULL), ARRAY[]::BIGINT[])
    INTO v_placed_ids, v_placed_at
  FROM gone g;

  SELECT EXISTS (
    SELECT 1
    FROM (
      SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane, COALESCE(es.scope ->> 't', '') AS tenant,
             CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty, es.stream_id AS s, COUNT(*)::int AS n
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(p_event_ids) AND __DIGEST_ELIGIBLE_V2__(es) AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      GROUP BY 1, 2, 3, 4
    ) b
    LEFT JOIN __SCHEMA__.wh_stream_digests d
      ON d.origin_service_id = b.lane AND d.scope_tenant = b.tenant AND d.event_type = b.ty AND d.stream_id = b.s
    -- 1255 (#3037): a bucket whose carried detail rolled off (wh_roll_off_carried_detail: the detail NULL, carried_at
    -- kept) carried these events all the same: its digest counts them and their epochs' removed rows hold them. It is
    -- not short. Its NULL detail stays NULL below (NULL # x is NULL), and its epochs give the events back.
    WHERE (d.carried_count IS NULL AND NOT (d.carried_lo IS NULL AND d.carried_at IS NOT NULL))
       OR d.carried_count < b.n) INTO v_short;
  IF v_short THEN
    RETURN FALSE;
  END IF;

  WITH ev AS (
    SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane, COALESCE(es.scope ->> 't', '') AS tenant,
           CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty, es.stream_id AS s, CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS event_id,
           COALESCE(es.supersede_slot_at,
                    CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END,
                    pl.pos) AS pos   -- 801: where a placed event's part now sits
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN unnest(v_placed_ids, v_placed_at) AS pl(eid, pos) ON pl.eid = es.event_id
    WHERE es.event_id = ANY(p_event_ids) AND __DIGEST_ELIGIBLE_V2__(es) AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
  ),
  buckets AS (
    UPDATE __SCHEMA__.wh_stream_digests d
    SET carried_lo = d.carried_lo # b.lo, carried_hi = d.carried_hi # b.hi, carried_count = d.carried_count - b.n,
        carried_id_lo = d.carried_id_lo # b.ilo, carried_id_hi = d.carried_id_hi # b.ihi
    FROM (
      SELECT e.lane, e.tenant, e.ty, e.s,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)) AS hi,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 2)) AS ilo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 3)) AS ihi,
             COUNT(*)::int AS n
      FROM ev e GROUP BY 1, 2, 3, 4
    ) b
    WHERE d.origin_service_id = b.lane AND d.scope_tenant = b.tenant AND d.event_type = b.ty AND d.stream_id = b.s
    RETURNING 1
  ),
  epochs AS (
    UPDATE __SCHEMA__.wh_digest_epoch_removed r
    SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n,
        updated_at = p_now
    FROM (
      SELECT e.lane, e.tenant, e.ty,
             CASE WHEN e.pos IS NULL THEN -1 ELSE __SCHEMA__.wh_epoch_of(e.pos, __SCHEMA__._wh_epoch_width(e.lane)) END AS epoch,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)) AS hi,
             COUNT(*)::int AS n
      FROM ev e GROUP BY 1, 2, 3, 4
    ) x
    WHERE r.origin_service_id = x.lane AND r.scope_tenant = x.tenant AND r.event_type = x.ty AND r.epoch_id = x.epoch
    RETURNING 1
  )
  SELECT (SELECT COUNT(*) FROM buckets)::int, (SELECT COUNT(*) FROM epochs)::int INTO v_buckets, v_epochs;

  DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
  WHERE r.removed_count <= 0 AND r.removed_lo = 0 AND r.removed_hi = 0;

  -- 801 (#2700): a placed event is back in the store without its position, so the sealed epoch it was placed in no longer
  -- holds it: refolded once each.
  PERFORM __SCHEMA__.refold_digest_epochs(x.lane, x.epoch, x.epoch)
  FROM (
    SELECT DISTINCT es.origin_service_id AS lane, __SCHEMA__.wh_epoch_of(pl.pos, __SCHEMA__._wh_epoch_width(es.origin_service_id)) AS epoch
    FROM unnest(v_placed_ids, v_placed_at) AS pl(eid, pos)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = pl.eid
  ) x;
  RETURN TRUE;
END;
$$ LANGUAGE plpgsql;


COMMENT ON FUNCTION __SCHEMA__._wh_uncarry_restored(UUID[], TIMESTAMPTZ) IS
  '1255 (#3037): takes restored events back out of their buckets'' carried part and their epochs'' removed rows; a bucket whose carried detail rolled off keeps its digest and NULL detail and gives the events back to their epochs. FALSE (the legacy fold-in) only for a bucket that carried nothing, as a stream archived before 460.';

-- ── _wh_uncarry_restored_by_bucket: last word 1321, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:Restore_OfAStreamArchivedAcrossTheCarryBoundary_GivesBackTheBucketsThatCarried_AndFoldsBackOnlyTheShortOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Restore_OfAStreamWhoseCarriedDetailRolledOff_GivesItsEventsBackAndLeavesTheBucketAsItWasAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Restore_OfAStreamArchivedBeforeCutsCarried_FoldsItBackAsBeforeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_uncarry_restored_by_bucket(p_event_ids UUID[], p_now TIMESTAMPTZ)
RETURNS UUID[] AS $$
DECLARE
  v_short UUID[];         -- the restored events of a bucket that carried nothing: returned to be folded back in
  v_given UUID[];         -- the rest: given back here
  v_buckets INTEGER;      -- the buckets and removed rows updated; read so both updates run
  v_epochs INTEGER;
  v_placed_ids UUID[];    -- 801: the given-back events placed since their cut, and where
  v_placed_at BIGINT[];
BEGIN
  IF COALESCE(cardinality(p_event_ids), 0) = 0 THEN
    RETURN ARRAY[]::UUID[];
  END IF;

  -- 989: a restored copy is its lane's oldest again: the record of its carried key goes first, so it is judged an
  -- anchor and its count comes back out of what was carried (or, for a short bucket, is folded back in as one).
  DELETE FROM __SCHEMA__.wh_carried_slots cs
  USING __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids) AND es.supersede_key IS NOT NULL
    AND cs.lane = COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AND cs.stream_id = es.stream_id
    AND cs.slot_group = COALESCE(es.supersede_group, es.event_type) AND cs.slot_key = es.supersede_key;

  -- Decided per bucket, before anything is deleted: a bucket is short when it carried nothing (no detail and no
  -- carried_at: archived before 460, its bucket removed outright) or carried fewer than the events restored to it. A
  -- bucket whose carried detail rolled off (1255: NULL detail, carried_at kept) carried them all the same.
  WITH ev AS (
    SELECT es.event_id, COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane, COALESCE(es.scope ->> 't', '') AS tenant,
           CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty,
           es.stream_id AS s
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(p_event_ids) AND __DIGEST_ELIGIBLE_V2__(es) AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
  ),
  short_buckets AS (
    SELECT b.lane, b.tenant, b.ty, b.s
    FROM (SELECT e.lane, e.tenant, e.ty, e.s, COUNT(*)::int AS n FROM ev e GROUP BY 1, 2, 3, 4) b
    LEFT JOIN __SCHEMA__.wh_stream_digests d
      ON d.origin_service_id = b.lane AND d.scope_tenant = b.tenant AND d.event_type = b.ty AND d.stream_id = b.s
    WHERE (d.carried_count IS NULL AND NOT (d.carried_lo IS NULL AND d.carried_at IS NOT NULL))
       OR d.carried_count < b.n
  )
  SELECT COALESCE(array_agg(e.event_id ORDER BY e.event_id) FILTER (WHERE sb.s IS NOT NULL), ARRAY[]::UUID[]),
         COALESCE(array_agg(e.event_id ORDER BY e.event_id) FILTER (WHERE sb.s IS NULL), ARRAY[]::UUID[])
    INTO v_short, v_given
  FROM ev e
  LEFT JOIN short_buckets sb ON sb.lane = e.lane AND sb.tenant = e.tenant AND sb.ty = e.ty AND sb.s = e.s;

  IF cardinality(v_given) = 0 THEN
    RETURN v_short;
  END IF;

  -- 801 (#2700): a given-back event is held again, and asked for as a held one; its carried record goes. A short bucket's
  -- events keep theirs: nothing of them is given back here.
  WITH gone AS (
    DELETE FROM __SCHEMA__.wh_unplaced_carried_events u
    WHERE u.event_id = ANY(v_given)
    RETURNING u.event_id, u.placed_position
  )
  SELECT COALESCE(array_agg(g.event_id ORDER BY g.event_id) FILTER (WHERE g.placed_position IS NOT NULL), ARRAY[]::UUID[]),
         COALESCE(array_agg(g.placed_position ORDER BY g.event_id) FILTER (WHERE g.placed_position IS NOT NULL), ARRAY[]::BIGINT[])
    INTO v_placed_ids, v_placed_at
  FROM gone g;

  WITH ev AS (
    SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane, COALESCE(es.scope ->> 't', '') AS tenant,
           CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty, es.stream_id AS s, CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS event_id,
           COALESCE(es.supersede_slot_at,
                    CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END,
                    pl.pos) AS pos   -- 801: where a placed event's part now sits
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN unnest(v_placed_ids, v_placed_at) AS pl(eid, pos) ON pl.eid = es.event_id
    WHERE es.event_id = ANY(v_given)
  ),
  buckets AS (
    UPDATE __SCHEMA__.wh_stream_digests d
    SET carried_lo = d.carried_lo # b.lo, carried_hi = d.carried_hi # b.hi, carried_count = d.carried_count - b.n,
        carried_id_lo = d.carried_id_lo # b.ilo, carried_id_hi = d.carried_id_hi # b.ihi
    FROM (
      SELECT e.lane, e.tenant, e.ty, e.s,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)) AS hi,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 2)) AS ilo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 3)) AS ihi,
             COUNT(*)::int AS n
      FROM ev e GROUP BY 1, 2, 3, 4
    ) b
    WHERE d.origin_service_id = b.lane AND d.scope_tenant = b.tenant AND d.event_type = b.ty AND d.stream_id = b.s
    RETURNING 1
  ),
  epochs AS (
    UPDATE __SCHEMA__.wh_digest_epoch_removed r
    SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n,
        updated_at = p_now
    FROM (
      SELECT e.lane, e.tenant, e.ty,
             CASE WHEN e.pos IS NULL THEN -1 ELSE __SCHEMA__.wh_epoch_of(e.pos, __SCHEMA__._wh_epoch_width(e.lane)) END AS epoch,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)) AS hi,
             COUNT(*)::int AS n
      FROM ev e GROUP BY 1, 2, 3, 4
    ) x
    WHERE r.origin_service_id = x.lane AND r.scope_tenant = x.tenant AND r.event_type = x.ty AND r.epoch_id = x.epoch
    RETURNING 1
  )
  SELECT (SELECT COUNT(*) FROM buckets)::int, (SELECT COUNT(*) FROM epochs)::int INTO v_buckets, v_epochs;

  DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
  WHERE r.removed_count <= 0 AND r.removed_lo = 0 AND r.removed_hi = 0;

  -- 801 (#2700): a placed event is back in the store without its position, so the sealed epoch it was placed in no longer
  -- holds it: refolded once each.
  PERFORM __SCHEMA__.refold_digest_epochs(x.lane, x.epoch, x.epoch)
  FROM (
    SELECT DISTINCT es.origin_service_id AS lane, __SCHEMA__.wh_epoch_of(pl.pos, __SCHEMA__._wh_epoch_width(es.origin_service_id)) AS epoch
    FROM unnest(v_placed_ids, v_placed_at) AS pl(eid, pos)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = pl.eid
  ) x;
  RETURN v_short;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_uncarry_restored_by_bucket(UUID[], TIMESTAMPTZ) IS
  '1321 (#3074): 1255''s _wh_uncarry_restored, decided per bucket: gives back the restored events of every bucket that carried them (their placement records, their bucket''s carried part, the removed row each sits in, each placed epoch refolded) and returns, untouched and with their placement records kept, the events of a bucket that carried nothing, for the caller to fold back in.';

-- ── wh_verified_placement_candidates: last word 1177, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- wh_verified_placement_candidates: the events to verify a placement of, grouped by (tenant, type, epoch). An event is a
-- candidate when it is held from the origin without a position, digest-eligible and not superseding, settled (received
-- before p_settled_before), answered unknown at least p_unknown_answers times, in a proven bucket, not placed yet, and its
-- positioned neighbours from the same origin by stream version both sit in one epoch of the lane. A group with an
-- outstanding ask (asked after p_asked_before) or one that did not verify recently (settled after p_failed_before) waits.
-- -- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Candidates_OfferOnlyAnEventOfAProvenStream_BetweenPositionedNeighboursOfOneEpoch_AnsweredUnknownToTheBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AnEpochThatDoesNotVerify_ChangesNothing_AndIsReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs:AStreamTheOriginPurgedBeforeItKeptPositions_IsProvenPlacedAndVerified_AndTheSealPassesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_candidates(
  p_origin          UUID,
  p_unknown_answers INTEGER,
  p_settled_before  TIMESTAMPTZ,
  p_asked_before    TIMESTAMPTZ,
  p_failed_before   TIMESTAMPTZ,
  p_limit           INTEGER
) RETURNS TABLE (scope_tenant TEXT, event_type TEXT, epoch_id BIGINT, epoch_width BIGINT, event_ids UUID[]) AS $$
#variable_conflict use_column
DECLARE
  v_width BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
BEGIN
  RETURN QUERY
  WITH held AS (
    SELECT es.event_id AS eid, es.stream_id AS s, es.version AS v, es.origin_stream_version AS ov, d.scope_tenant AS te,
           d.event_type AS ty
    FROM __SCHEMA__.wh_origin_position_unknown u
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.event_id
    JOIN __SCHEMA__.wh_stream_digests d
      ON d.origin_service_id = p_origin AND d.scope_tenant = COALESCE(es.scope ->> 't', '') AND d.event_type = es.event_type
     AND d.stream_id = es.stream_id
    JOIN __SCHEMA__.wh_verified_placement_proofs pr
      ON pr.origin_service_id = p_origin AND pr.scope_tenant = d.scope_tenant AND pr.event_type = d.event_type
     AND pr.stream_id = d.stream_id AND pr.digest_lo = d.digest_lo AND pr.digest_hi = d.digest_hi
     AND pr.event_count = d.event_count
    WHERE u.origin_service_id = p_origin AND u.answers >= p_unknown_answers
      AND es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL AND es.supersede_key IS NULL
      AND es.created_at < p_settled_before
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
  ),
  bounded AS (
    -- Within one stream the origin's commit order follows its stream version, so the event's position lies strictly
    -- between its neighbours'. The version is the one the origin appended at, when this service holds it (#2800), and
    -- otherwise the one this service stored at, which follows the order it received them in. The bound only chooses which
    -- epoch to ask about; the verification proves the placement, since an event placed in an epoch it does not belong to
    -- cannot make that epoch's fold equal the origin's.
    SELECT h.*,
           (SELECT n.origin_commit_sequence FROM __SCHEMA__.wh_event_store n
            WHERE n.stream_id = h.s AND n.origin_service_id = p_origin AND n.origin_commit_sequence IS NOT NULL
              AND CASE WHEN h.ov IS NULL THEN n.version < h.v ELSE n.origin_stream_version < h.ov END
            ORDER BY CASE WHEN h.ov IS NULL THEN n.version ELSE n.origin_stream_version END DESC LIMIT 1) AS below,
           (SELECT n.origin_commit_sequence FROM __SCHEMA__.wh_event_store n
            WHERE n.stream_id = h.s AND n.origin_service_id = p_origin AND n.origin_commit_sequence IS NOT NULL
              AND CASE WHEN h.ov IS NULL THEN n.version > h.v ELSE n.origin_stream_version > h.ov END
            ORDER BY CASE WHEN h.ov IS NULL THEN n.version ELSE n.origin_stream_version END ASC LIMIT 1) AS above
    FROM held h
  ),
  grouped AS (
    SELECT b.te, b.ty, __SCHEMA__.wh_epoch_of(b.below, v_width) AS epoch, array_agg(b.eid ORDER BY b.eid) AS ids
    FROM bounded b
    WHERE b.below IS NOT NULL AND b.above IS NOT NULL AND __SCHEMA__.wh_epoch_of(b.below, v_width) = __SCHEMA__.wh_epoch_of(b.above, v_width)
    GROUP BY 1, 2, 3
  )
  SELECT g.te, g.ty, g.epoch, v_width, g.ids
  FROM grouped g
  WHERE NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_verified_placement_asks a
    WHERE a.origin_service_id = p_origin AND a.scope_tenant = g.te AND a.event_type = g.ty AND a.epoch_id = g.epoch
      AND ((a.outcome = 'asked' AND a.asked_at > p_asked_before)
           OR (a.outcome = 'not_verified' AND a.settled_at > p_failed_before)))
  ORDER BY g.epoch, g.te, g.ty
  LIMIT GREATEST(p_limit, 0);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_candidates(UUID, INTEGER, TIMESTAMPTZ, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER) IS
'1176 (#2979): the held events of proven buckets, answered unknown to the bound, whose positioned neighbours by stream version sit in one epoch of the lane, grouped by (tenant, type, epoch); a group with an outstanding or recently failed ask waits.';

-- ── wh_verified_placement_place_subset: last word 1311, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_TheOneHeldEventTheDifferenceNames_IsPlacedInTheEpoch_AndTheOthersStayHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_AllButOneHeldEvent_IsPlacedByTheOneItLeavesOutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_NoSubsetTheDifferenceNames_PlacesNothing_AndRecordsWhyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_ADigestMatchOfAnotherSize_IsRejected_AndPlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_MoreCandidatesThanTheCap_PlacesNothing_AndRecordsWhyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_AWindowWiderThanOneEpoch_PlacesNothingAsync</tests>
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
  v_width    BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_settled  TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds);
  v_one      BOOLEAN := p_since >= 0 AND p_since = __SCHEMA__.wh_epoch_start(__SCHEMA__.wh_epoch_of(p_since, v_width), v_width) AND p_until = p_since + v_width;
  v_bucket   RECORD;
  v_ids      UUID[];
  v_los      BIGINT[];
  v_his      BIGINT[];
  v_mine_lo  BIGINT;
  v_mine_hi  BIGINT;
  v_mine_n   INTEGER;
  v_outcome  TEXT;
  v_picks    INTEGER[];
  v_placed   INTEGER;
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

      -- The candidates: 1220's held set of the bucket, of the events the origin can no longer position.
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
          AND es.created_at < v_settled
          AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
          AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
        ORDER BY es.event_id
        LIMIT GREATEST(p_max_candidates, 0) + 1
      ) x;

      IF v_bucket.n - v_mine_n <= 0 THEN
        v_outcome := 'no-deficit';
      ELSIF cardinality(v_ids) > p_max_candidates THEN
        v_outcome := 'candidates-over-cap';
      ELSE
        SELECT r.outcome, r.picks INTO v_outcome, v_picks
        FROM __SCHEMA__._wh_held_subset_match(v_los, v_his, v_bucket.lo # v_mine_lo, v_bucket.hi # v_mine_hi,
          v_bucket.n - v_mine_n, p_max_combinations) r;
        IF v_outcome = 'none' THEN
          v_outcome := 'no-match';
        ELSIF v_outcome = 'one' THEN
          v_outcome := 'placed';
          v_ids := ARRAY(SELECT v_ids[p] FROM unnest(v_picks) AS p);
        END IF;
      END IF;
    END IF;

    IF v_outcome = 'placed' THEN
      -- The picked subset's size is the deficit and its digest the difference: the epoch's fold here with it placed is the
      -- origin's, lanes and count, which is 1220's proof.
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
'1311 (#3071, #3075): for each bucket of a one-epoch window, places the one subset of the events held from the origin without its position (answered unknown to the bound) whose size is the deficit and whose digest is the difference, so the epoch''s fold here with it placed equals the origin''s; past a cap, with no match or with more than one, places nothing. Records each outcome and returns it with the events placed.';

-- ── wh_verified_placement_place_window: last word 1220, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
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
  v_settled  TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds);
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
    -- The held set the compare counted in, and how many of it the origin may still position.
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
      AND es.created_at < v_settled
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id);
    IF v_n = 0 OR v_open > 0 THEN
      RETURN 0;
    END IF;

    -- The epoch's fold here, as the aligned window answers it, must equal the origin's with the held set placed.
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
  -- The placed events leave the held-without-position totals (452): one -1 change each, as a leaving row writes.
  left_held AS (
    INSERT INTO __SCHEMA__.wh_unsequenced_digest_changes
      (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
    SELECT p_origin, p.scope_tenant, p.event_type, __SCHEMA__._wh_digest_lane(p.event_id, 0),
           __SCHEMA__._wh_digest_lane(p.event_id, 1), -1
    FROM placed p
    RETURNING 1
  )
  SELECT COUNT(*)::int INTO v_placed FROM left_held;

  -- A sealed epoch refolds at commit (592), now counting them through _wh_epoch_buckets.
  IF v_placed > 0 THEN
    PERFORM __SCHEMA__._wh_touch_sealed_epochs(ARRAY[p_origin], ARRAY[p_since]);
  END IF;
  RETURN v_placed;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_place_window(UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], INTEGER, INTEGER, TIMESTAMPTZ) IS
'1220 (#3014): places the events held from the origin without its position in the one epoch an audit window is, when the epoch''s fold here with them placed equals the origin''s digest of every bucket given, and every one of them was answered unknown to the bound; otherwise places nothing. Returns how many it placed.';

-- ── wh_verified_placement_settle: last word 1177, copied whole; 1442 reads the epoch grid through wh_epoch_of and wh_epoch_start ──
-- wh_verified_placement_settle: the answer to a verification ask, given as the answer's digests (p_tenants to p_counts)
-- and whether it is the whole answer (p_whole: one chunk). No row when p_request_id names no outstanding ask of the
-- origin (not a verification answer). Otherwise one row: placed (the epoch's fold here with the asked events still
-- placeable placed equals the origin's digest exactly, so they are placed), not_verified (another window was answered,
-- or the folds differ: nothing is placed, and the ask records why), nothing_left (no asked event is placeable any more),
-- or elsewhere (a chunk of a larger answer without the asked bucket: it decides nothing, and the ask stays outstanding).
-- -- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AnEpochThatDoesNotVerify_ChangesNothing_AndIsReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AnAnswerOverAnotherWindow_IsNotVerified_AndAnUnknownRequestIsNoPlacementAskAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AnEventThatLeftTheHeldSetSinceTheAsk_LeavesNothingToPlaceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AChunkWithoutTheAskedBucket_DecidesNothing_AndTheWholeAnswerWithoutItIsNotVerifiedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs:AStreamTheOriginPurgedBeforeItKeptPositions_IsProvenPlacedAndVerified_AndTheSealPassesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs:AnEpochTheConsumerIsShortIn_IsNotPlaced_AndStaysReportedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_settle(
  p_request_id     UUID,
  p_origin         UUID,
  p_since          BIGINT,
  p_until          BIGINT,
  p_tenants        TEXT[],
  p_types          TEXT[],
  p_lo             BIGINT[],
  p_hi             BIGINT[],
  p_counts         INTEGER[],
  p_whole          BOOLEAN,
  p_settle_seconds INTEGER,
  p_now            TIMESTAMPTZ
) RETURNS TABLE (outcome TEXT, scope_tenant TEXT, event_type TEXT, epoch_id BIGINT, placed INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_reason CONSTANT TEXT :=
    'purged by its origin before positions were kept: its stream matched the origin''s digest, it lies between positioned '
    'neighbours of this epoch, and the epoch''s fold with it placed equals the origin''s (#2979)';
  v_tenant  TEXT;
  v_type    TEXT;
  v_epoch   BIGINT;
  v_width   BIGINT;
  v_ids     UUID[];
  v_still   UUID[];
  v_lo      BIGINT;
  v_hi      BIGINT;
  v_n       INTEGER;
  v_mine_lo BIGINT;
  v_mine_hi BIGINT;
  v_mine_n  INTEGER;
  v_their_lo BIGINT;
  v_their_hi BIGINT;
  v_their_n  INTEGER;
  v_reason  TEXT;
BEGIN
  SELECT a.scope_tenant, a.event_type, a.epoch_id, a.epoch_width, a.event_ids
  INTO v_tenant, v_type, v_epoch, v_width, v_ids
  FROM __SCHEMA__.wh_verified_placement_asks a
  WHERE a.request_id = p_request_id AND a.origin_service_id = p_origin AND a.outcome = 'asked'
  FOR UPDATE;
  IF v_type IS NULL THEN
    RETURN;
  END IF;

  IF p_since <> __SCHEMA__.wh_epoch_start(v_epoch, v_width) OR p_until <> __SCHEMA__.wh_epoch_start(v_epoch + 1, v_width) THEN
    v_reason := 'the answer covers another window than the asked epoch';
  ELSE
    -- The asked events still placeable: held, eligible, unplaced, in the bucket that was asked.
    SELECT array_agg(es.event_id ORDER BY es.event_id),
           COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)), 0),
           COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)), 0),
           COUNT(*)::int
    INTO v_still, v_lo, v_hi, v_n
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_ids)
      AND es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL AND es.supersede_key IS NULL
      AND COALESCE(es.scope ->> 't', '') = v_tenant AND es.event_type = v_type
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id);
    IF v_n = 0 THEN
      DELETE FROM __SCHEMA__.wh_verified_placement_asks a WHERE a.request_id = p_request_id;
      RETURN QUERY SELECT 'nothing_left'::text, v_tenant, v_type, v_epoch, 0;
      RETURN;
    END IF;

    -- The origin's digest of the bucket. A chunk without it leaves the decision to the chunk that has it; the whole answer
    -- without it says the origin counts nothing there.
    SELECT m.lo, m.hi, m.n INTO v_their_lo, v_their_hi, v_their_n
    FROM unnest(p_tenants, p_types, p_lo, p_hi, p_counts) AS m(te, ty, lo, hi, n)
    WHERE COALESCE(m.te, '') = v_tenant AND m.ty = v_type
    LIMIT 1;
    IF v_their_n IS NULL THEN
      IF NOT p_whole THEN
        RETURN QUERY SELECT 'elsewhere'::text, v_tenant, v_type, v_epoch, 0;
        RETURN;
      END IF;
      v_their_lo := 0;
      v_their_hi := 0;
      v_their_n := 0;
    END IF;

    -- The epoch's fold here, as the aligned window answers it.
    SELECT COALESCE(bit_xor(w.digest_lo), 0), COALESCE(bit_xor(w.digest_hi), 0), COALESCE(SUM(w.event_count), 0)::int
    INTO v_mine_lo, v_mine_hi, v_mine_n
    FROM __SCHEMA__.compute_type_digests_epoch_window(p_origin, ARRAY[v_type], p_since, p_until, p_now, p_settle_seconds) w
    WHERE w.tenant = v_tenant AND w.event_type = v_type;

    IF v_mine_lo # v_lo = v_their_lo AND v_mine_hi # v_hi = v_their_hi AND v_mine_n + v_n = v_their_n THEN
      INSERT INTO __SCHEMA__.wh_verified_placements
        (event_id, origin_service_id, stream_id, scope_tenant, event_type, epoch_id, epoch_width, received_at, reason,
         verified_at, request_id)
      SELECT es.event_id, p_origin, es.stream_id, v_tenant, v_type, v_epoch, v_width, es.created_at, c_reason, p_now, p_request_id
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(v_still)
      ORDER BY es.event_id;
      -- The placed events leave the held-without-position totals (452): one -1 change each, as a leaving row writes.
      INSERT INTO __SCHEMA__.wh_unsequenced_digest_changes
        (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
      SELECT p_origin, v_tenant, v_type, __SCHEMA__._wh_digest_lane(s.id, 0), __SCHEMA__._wh_digest_lane(s.id, 1), -1
      FROM unnest(v_still) AS s(id);
      -- A sealed epoch refolds at commit (592), now counting them through _wh_epoch_buckets.
      PERFORM __SCHEMA__._wh_touch_sealed_epochs(ARRAY[p_origin], ARRAY[__SCHEMA__.wh_epoch_start(v_epoch, v_width)]);
      DELETE FROM __SCHEMA__.wh_verified_placement_asks a WHERE a.request_id = p_request_id;
      RETURN QUERY SELECT 'placed'::text, v_tenant, v_type, v_epoch, v_n;
      RETURN;
    END IF;
    v_reason := 'the epoch''s fold here with them placed differs from the origin''s digest of the epoch';
  END IF;

  UPDATE __SCHEMA__.wh_verified_placement_asks a
  SET outcome = 'not_verified', outcome_reason = v_reason, settled_at = p_now
  WHERE a.request_id = p_request_id;
  RETURN QUERY SELECT 'not_verified'::text, v_tenant, v_type, v_epoch, 0;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_settle(UUID, UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], BOOLEAN, INTEGER, TIMESTAMPTZ) IS
'1176 (#2979): settles a single-epoch verification answer: places the asked events only when the epoch''s fold here with them placed equals the origin''s digest exactly; otherwise places nothing and records why. No row for an answer that is not a verification.';
