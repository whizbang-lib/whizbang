-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1177_AnEventPurgedBeforeItsPositionWasKeptIsPlacedByVerification.sql (shipped as 1176_) (#2979): restores each
-- redefined function's last word (662, 976, 1090), drops the triggers and helpers, and drops the placement tables. Lossy:
-- the placements are lost, and the events they settled wait again. The held totals are rebuilt from the rows afterwards,
-- so they count those events again.
-- Objects: wh_verified_placements, wh_verified_placement_proofs, wh_verified_placement_asks,
--          wh_verified_placement_proof_asks, _wh_verified_placed, wh_verified_placement_record_proofs,
--          wh_verified_placement_unproven_types, wh_verified_placement_candidates, wh_verified_placement_ask,
--          wh_verified_placement_settle, _wh_forget_verified_placement, _wh_clear_verified_placements,
--          wh_event_store_forgets_verified_placement_update_trg, wh_event_store_forgets_verified_placement_delete_trg,
--          wh_event_store_clears_verified_placements_trg, wh_rebuild_unsequenced_digests, _wh_epoch_buckets,
--          compute_type_digests_epoch, compute_type_digests_epoch_window, wh_origin_position_ask
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

DROP TRIGGER IF EXISTS wh_event_store_forgets_verified_placement_update_trg ON __SCHEMA__.wh_event_store;
DROP TRIGGER IF EXISTS wh_event_store_forgets_verified_placement_delete_trg ON __SCHEMA__.wh_event_store;
DROP TRIGGER IF EXISTS wh_event_store_clears_verified_placements_trg ON __SCHEMA__.wh_event_store;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_rebuild_unsequenced_digests: last word 452, copied whole; the eligibility rule is version 2 ──
-- Recomputes the totals from the rows. The SHARE lock keeps writers out while it reads, so no change is missed or
-- counted twice; readers are not blocked.
-- <docs>resilience/stream-integrity#the-held-fold-is-maintained-as-rows-change</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedHeldFoldCostSqlTests.cs:ARebuild_FoldsTheRowsTheTrackingNeverSaw_AndAnswersAsTheRowsDoAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_rebuild_unsequenced_digests() RETURNS BIGINT AS $$
DECLARE
  v_rows BIGINT;
BEGIN
  LOCK TABLE __SCHEMA__.wh_event_store IN SHARE MODE;
  DELETE FROM __SCHEMA__.wh_unsequenced_digest_changes;
  DELETE FROM __SCHEMA__.wh_unsequenced_digest_totals;
  INSERT INTO __SCHEMA__.wh_unsequenced_digest_totals
    (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
  SELECT es.origin_service_id, COALESCE(es.scope ->> 't', ''), es.event_type,
         bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)), bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)),
         COUNT(*)
  FROM __SCHEMA__.wh_event_store es
  WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
    AND __DIGEST_ELIGIBLE_V2__(es)
  GROUP BY 1, 2, 3;
  GET DIAGNOSTICS v_rows = ROW_COUNT;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── _wh_epoch_buckets: last word 461, copied whole; the eligibility rule is version 2 ──
-- <docs>resilience/stream-integrity#what-is-digested</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditDigestLaneSqlTests.cs:Reconciliation_AuditTraffic_OriginAndSubscriberAnswerTheSameAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:EpochRecheck_AfterACut_FindsNoDrift_AndStillFindsADamagedSealAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Refold_OfAnEpochACutTouched_KeepsTheRemovedPartInTheSealAsync</tests>
-- <docs>fundamentals/events/superseding-events#the-digest-counts-the-key</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingCountsTheKeySqlTests.cs:AfterAReap_TheHealAndTheSealRecheckFindNoDrift_AndStillFindALossAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_epoch_buckets(
  p_lane  UUID,
  p_epoch BIGINT,
  p_width BIGINT
) RETURNS TABLE (b_tenant TEXT, b_type TEXT, b_lo BIGINT, b_hi BIGINT, b_cnt INTEGER)
LANGUAGE plpgsql STABLE
AS $$
DECLARE
  c_zero CONSTANT UUID := __EMPTY_UUID__;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_from  BIGINT := p_epoch * p_width;
  v_to    BIGINT := (p_epoch + 1) * p_width;   -- exclusive
BEGIN
  IF p_lane = c_zero THEN
    RETURN QUERY
    SELECT u.t, u.ty, bit_xor(u.lo), bit_xor(u.hi), SUM(u.n)::int
    FROM (
      -- 461 (#2364): a superseding key counts as its slot, once (its anchor), where its first copy sat: a row that
      -- inherited a place (supersede_slot_at) counts there, read through idx_event_store_slot_at, and nowhere else.
      SELECT COALESCE(es.scope ->> 't', '') AS t, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS ty,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0) AS lo,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1) AS hi,
             1 AS n
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id IS NULL
        AND es.commit_sequence >= v_from AND es.commit_sequence < v_to
        AND es.supersede_slot_at IS NULL
        AND __DIGEST_ELIGIBLE_V2__(es)  -- 216 (#1492)
        AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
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
    GROUP BY 1, 2;
  ELSE
    RETURN QUERY
    SELECT u.t, u.ty, bit_xor(u.lo), bit_xor(u.hi), SUM(u.n)::int
    FROM (
      -- 461 (#2364): a superseding key counts as its slot, once (its anchor), where its first copy sat: a row that
      -- inherited a place (supersede_slot_at) counts there, read through idx_event_store_slot_at, and nowhere else.
      SELECT COALESCE(es.scope ->> 't', '') AS t, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS ty,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0) AS lo,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1) AS hi,
             1 AS n
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id = p_lane
        AND es.origin_commit_sequence >= v_from AND es.origin_commit_sequence < v_to
        AND es.supersede_slot_at IS NULL
        AND __DIGEST_ELIGIBLE_V2__(es)  -- 216 (#1492)
        AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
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
    ) u
    GROUP BY 1, 2;
  END IF;
END;
$$;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── compute_type_digests_epoch: last word 461, copied whole; the eligibility rule is version 2 ──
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
    v_open_from := (v_frontier + 1) * v_width;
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
  )
  SELECT u.b_tenant, u.b_type, bit_xor(u.lo), bit_xor(u.hi), SUM(u.cnt)::int
  FROM (SELECT * FROM sealed UNION ALL SELECT * FROM open_fold UNION ALL SELECT * FROM open_removed) u
  GROUP BY 1, 2
  ORDER BY 1, 2;
END;
$$;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── compute_type_digests_epoch_window: last word 1037, copied whole; 1090 counts removed history no seal answers for ──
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
    v_e_lo := (p_since + v_width - 1) / v_width;
    v_e_hi := LEAST(p_until / v_width - 1, v_frontier);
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
    v_r1_hi := GREATEST(p_since, v_e_lo * v_width);
    v_r2_lo := LEAST(p_until, (v_e_hi + 1) * v_width);
    v_r2_hi := p_until;
  END IF;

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
    SELECT r.scope_tenant AS b_tenant, r.event_type AS b_type,
           bit_xor(r.removed_lo) AS lo, bit_xor(r.removed_hi) AS hi, SUM(r.removed_count)::bigint AS cnt
    FROM __SCHEMA__.wh_digest_epoch_removed r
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
           OR l.lane_seq < v_e_lo * v_width
           OR l.lane_seq >= (v_e_hi + 1) * v_width)
      AND (v_types IS NULL OR CASE WHEN l.supersede_key IS NULL THEN l.event_type ELSE COALESCE(l.supersede_slot_type, l.event_type) END = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(l)  -- 216 (#1492)
      AND (l.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(l.event_id, l.stream_id, COALESCE(l.supersede_group, l.event_type), l.supersede_key, l.origin_service_id, l.origin_commit_sequence, l.version))
      AND l.created_at < p_now - make_interval(secs => p_settle_seconds)
    GROUP BY 1, 2
  )
  SELECT u.b_tenant, u.b_type, bit_xor(u.lo), bit_xor(u.hi), SUM(u.cnt)::int
  FROM (SELECT * FROM sealed UNION ALL SELECT * FROM live_fold UNION ALL SELECT * FROM removed) u
  GROUP BY 1, 2
  ORDER BY 1, 2;
END;
$$;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');

-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_AsksOnlyEventsADigestCounts_AndPassesTheRestUnaskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_ReadsPastRowsItDoesNotAsk_UpToItsReadBound_SoABatchIsNotSpentOnThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_ABoundReachedBeforeAnyAskableRow_AdvancesPastWhatItReadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_WalksOneOriginInBoundedBatches_AndRestartsTheLapOnlyAfterThePauseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_ServesTheOriginServedLeastRecently_AndLeavesOutUnknownAnswersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_AnUnknownAnswerOlderThanTheRecheck_IsAskedOnceMore_AndWaitsTheIntervalAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_OnALargeStore_ReadsOnlyItsBatchOfTheHeldIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_WithoutARecheck_NeverAsksAnUnknownAnswerAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACarriedEventAnsweredUnknown_IsAskedAgainAfterTheRecheckInterval_ButNeverByThePreviousReleasesFormAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/DuplicateOverloadSweepTests.cs:Initialize_OnACleanDatabase_DoesNotTriggerTheSweepAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ,
  p_unknown_recheck INTERVAL DEFAULT NULL,
  p_max_read INTEGER DEFAULT NULL
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN, passed_unknown INTEGER, passed_ineligible INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_batch INTEGER := GREATEST(p_batch_size, 1);
  v_bound INTEGER := GREATEST(p_batch_size, COALESCE(p_max_read, p_batch_size), 1);
  v_origin UUID;
  v_after_at TIMESTAMPTZ;
  v_after_id UUID;
  v_ids UUID[];
  v_read INTEGER;
  v_consumed INTEGER;
  v_unknown INTEGER;
  v_ineligible INTEGER;
  v_last_at TIMESTAMPTZ;
  v_last_id UUID;
  v_lap_ended BOOLEAN;
BEGIN
  -- Every origin holding a row without its position, one index probe per origin (a skip scan of the held index).
  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  -- 801 (#2700): and every origin with a carried event still waiting for a position, one probe of the partial index each.
  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
     WHERE u.placed_position IS NULL ORDER BY u.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
            WHERE u.placed_position IS NULL AND u.origin_service_id > o.id
            ORDER BY u.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT w.origin_service_id, w.after_created_at, w.after_event_id INTO v_origin, v_after_at, v_after_id
  FROM __SCHEMA__.wh_origin_position_walk w
  WHERE w.next_lap_at IS NULL OR w.next_lap_at <= p_now
  ORDER BY w.updated_at ASC NULLS FIRST, w.origin_service_id
  LIMIT 1
  FOR UPDATE SKIP LOCKED;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  -- 976 (#2862): up to v_bound rows in the walk's order, each marked counted (the rule) and askable (counted, and not
  -- answered unknown within the recheck interval); the batch consumes every row up to its v_batch-th askable one.
  WITH r AS (
    SELECT z.event_id, z.created_at, z.counted,
           z.counted AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
                                     WHERE u.event_id = z.event_id
                                       -- 800 (#2701): an unknown answer at least p_unknown_recheck old is asked again.
                                       AND (p_unknown_recheck IS NULL OR u.recorded_at > p_now - p_unknown_recheck)) AS askable
    FROM (
      (SELECT es.event_id, es.created_at, __DIGEST_ELIGIBLE_V2__(es) AS counted
       FROM __SCHEMA__.wh_event_store es
       WHERE es.origin_service_id = v_origin
         AND es.origin_commit_sequence IS NULL
         AND (v_after_at IS NULL OR (es.created_at, es.event_id) > (v_after_at, v_after_id))
       ORDER BY es.created_at, es.event_id
       LIMIT v_bound)
      UNION ALL
      (-- 801 (#2700): the carried events still waiting, after the same cursor; a cut carries only counted events
       SELECT u.event_id, u.created_at, TRUE
       FROM __SCHEMA__.wh_unplaced_carried_events u
       WHERE u.origin_service_id = v_origin
         AND u.placed_position IS NULL
         AND (v_after_at IS NULL OR (u.created_at, u.event_id) > (v_after_at, v_after_id))
       ORDER BY u.created_at, u.event_id
       LIMIT v_bound)
    ) z
    ORDER BY z.created_at, z.event_id
    LIMIT v_bound
  ),
  n AS (
    SELECT r.*, count(*) FILTER (WHERE r.askable) OVER (ORDER BY r.created_at, r.event_id ROWS UNBOUNDED PRECEDING) AS taken
    FROM r
  ),
  b AS (
    SELECT n.* FROM n WHERE n.taken < v_batch OR (n.askable AND n.taken = v_batch)
  )
  SELECT COALESCE(array_agg(b.event_id ORDER BY b.created_at, b.event_id) FILTER (WHERE b.askable), ARRAY[]::UUID[]),
         count(*)::int,
         (count(*) FILTER (WHERE b.counted AND NOT b.askable))::int,
         (count(*) FILTER (WHERE NOT b.counted))::int,
         (array_agg(b.created_at ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (array_agg(b.event_id ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (SELECT count(*)::int FROM r)
    INTO v_ids, v_consumed, v_unknown, v_ineligible, v_last_at, v_last_id, v_read
  FROM b;

  -- 800 (#2701): an unknown answer asked again waits the whole interval before the next time.
  IF p_unknown_recheck IS NOT NULL AND cardinality(v_ids) > 0 THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = p_now
    WHERE u.event_id = ANY(v_ids);
  END IF;

  v_lap_ended := v_read < v_bound AND v_consumed = v_read;
  IF v_lap_ended THEN
    -- The lap reached the end: start over after the pause, so an event the origin has not stamped yet is asked again.
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, next_lap_at = p_now + p_lap_pause, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  ELSE
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = v_last_at, after_event_id = v_last_id, next_lap_at = NULL, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  END IF;

  RETURN QUERY SELECT v_origin, v_ids, v_lap_ended, v_unknown, v_ineligible;
END;
$$ LANGUAGE plpgsql;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_settle');
SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_ask');
SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_candidates');
SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_unproven_types');
SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_record_proofs');
SELECT __SCHEMA__.drop_all_overloads('_wh_verified_placed');
DROP FUNCTION IF EXISTS __SCHEMA__._wh_forget_verified_placement();
DROP FUNCTION IF EXISTS __SCHEMA__._wh_clear_verified_placements();
DROP TABLE IF EXISTS __SCHEMA__.wh_verified_placement_proof_asks;
DROP TABLE IF EXISTS __SCHEMA__.wh_verified_placement_asks;
DROP TABLE IF EXISTS __SCHEMA__.wh_verified_placement_proofs;
DROP TABLE IF EXISTS __SCHEMA__.wh_verified_placements;

-- The held totals counted the placed events out; folded again from the rows, they count them in.
SELECT __SCHEMA__.wh_rebuild_unsequenced_digests();
