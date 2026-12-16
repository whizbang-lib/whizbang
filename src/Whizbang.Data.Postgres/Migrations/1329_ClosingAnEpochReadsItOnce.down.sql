-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1329_ClosingAnEpochReadsItOnce.sql (#3087): 1240's _wh_epoch_buckets, 1250's _wh_fold_digest_epoch and
-- 593's close_digest_epochs come back, so the closure asks whether an epoch is settled apart from its fold again, and
-- the two functions 1329 added go.
-- Objects: _wh_epoch_buckets, _wh_fold_digest_epoch, close_digest_epochs, _wh_read_epoch_buckets, _wh_write_epoch_fold
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── _wh_epoch_buckets: last word 1192, copied whole; 1240 also folds a placed child a cut carried under the origin's id ──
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
    GROUP BY 1, 2;
  END IF;
END;
$$;

-- 1172's definition whole, with the range: the types whose bucket changed are noted over the epoch,
-- [epoch * width, (epoch + 1) * width). No bucket changed notes 408's floor of all only, as before.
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
      p_epoch * p_width, (p_epoch + 1) * p_width, COALESCE(v_changed, ARRAY[]::text[]));
  ELSE
    DELETE FROM __SCHEMA__.wh_digest_epochs
    WHERE origin_service_id = p_lane AND epoch_id = p_epoch;

    INSERT INTO __SCHEMA__.wh_digest_epochs
      (origin_service_id, scope_tenant, event_type, epoch_id, digest_lo, digest_hi, event_count, closed_at)
    SELECT p_lane, b.b_tenant, b.b_type, p_epoch, b.b_lo, b.b_hi, b.b_cnt, p_closed_at
    FROM __SCHEMA__._wh_epoch_buckets(p_lane, p_epoch, p_width) b;
  END IF;

  -- 592 (#2572): folded now, after every write of this transaction so far.
  DELETE FROM __SCHEMA__.wh_sealed_epoch_touches t
  WHERE t.txid = txid_current() AND t.origin_service_id = p_lane AND t.epoch_id = p_epoch;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_fold_digest_epoch IS
'Internal: (re)writes one epoch''s bucket rows from the canonical fold (_wh_epoch_buckets). 408 (#2262): refolding a sealed epoch of the local lane notes its first position as rewritten. 592 (#2572): clears this transaction''s touch of the epoch, so its commit does not fold it again. 1172 (#2964): and notes the types whose bucket digest the refold changed, at that position. #3024: over the epoch''s range.';

-- 193's definition whole, plus the heal: after closing, the next integrity_epoch_heal_per_cycle queued epochs.
-- <docs>resilience/stream-integrity</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_NothingLeftToClose_CostFollowsTheLanesNotTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_FindsTheLocalLaneAndEveryReceivedLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_ReceivedLaneWithoutDigestBuckets_IsStillALaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_ARegisteredLane_IsVisitedFromItsFrontierAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochLaneDiscoverySqlTests.cs:CloseDigestEpochs_LocalEventsWithoutABucket_BecomeALaneOnceFoldedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_LedgerOnlyOrigin_GetsAFrontierRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:CloseDigestEpochs_StarvedLane_GoesFirstUnderTheBudgetAsync</tests>
-- <docs>resilience/stream-integrity#healing-epochs-that-drifted</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:Closing_HealsTheQueue_WithTheConfiguredBudget_BesideTheEpochsItClosesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.close_digest_epochs(
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER,
  p_max_epochs     INTEGER
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  c_zero CONSTANT UUID := __EMPTY_UUID__::uuid;
  v_default_width BIGINT;
  v_total   INTEGER := 0;
  v_lane    UUID;
  v_width   BIGINT;
  v_frontier BIGINT;
  v_settled_max BIGINT;
  v_target  BIGINT;
  v_epoch   BIGINT;
  v_blocked BOOLEAN;
  v_max_stall INTEGER;
  v_stalled BOOLEAN;
  v_frontier_updated TIMESTAMPTZ;
  v_heal_per_cycle INTEGER;
BEGIN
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
        AND es.created_at < p_now - make_interval(secs => p_settle_seconds);
    ELSE
      SELECT MAX(es.origin_commit_sequence) INTO v_settled_max
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id = v_lane
        AND es.origin_commit_sequence IS NOT NULL
        AND es.created_at < p_now - make_interval(secs => p_settle_seconds);
    END IF;

    CONTINUE WHEN v_settled_max IS NULL;
    v_target := (v_settled_max / v_width) - 1;

    v_epoch := v_frontier + 1;
    WHILE v_epoch <= v_target AND v_total < p_max_epochs LOOP
      -- The redelivery guard: any UNSETTLED event inside the range means the fold would be
      -- incomplete. The frontier is contiguous, so this lane stops here for now.
      IF v_lane = c_zero THEN
        SELECT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_event_store es
          WHERE es.origin_service_id IS NULL
            AND es.commit_sequence >= v_epoch * v_width AND es.commit_sequence < (v_epoch + 1) * v_width
            AND es.created_at >= p_now - make_interval(secs => p_settle_seconds)
        ) INTO v_blocked;
      ELSE
        SELECT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_event_store es
          WHERE es.origin_service_id = v_lane
            AND es.origin_commit_sequence >= v_epoch * v_width AND es.origin_commit_sequence < (v_epoch + 1) * v_width
            AND es.created_at >= p_now - make_interval(secs => p_settle_seconds)
        ) INTO v_blocked;
      END IF;
      -- #515: a stalled lane forces its FIRST blocked epoch through (once per call: the
      -- escape is a trickle, not an open gate); an unstalled blocked lane waits as before.
      EXIT WHEN v_blocked AND NOT v_stalled;
      IF v_blocked THEN
        v_stalled := FALSE;
      END IF;

      PERFORM __SCHEMA__._wh_fold_digest_epoch(v_lane, v_epoch, v_width, p_now);

      UPDATE __SCHEMA__.wh_digest_epoch_frontiers f
      SET closed_through_epoch = v_epoch, updated_at = p_now
      WHERE f.origin_service_id = v_lane;

      v_total := v_total + 1;
      v_epoch := v_epoch + 1;
    END LOOP;
  END LOOP;

  -- 593 (#2572): the one-off re-check of sealed received epochs, a bounded batch per cycle until its queue is drained.
  -- Its own budget, so a closure backlog never starves it and it never takes the closures' share.
  SELECT setting_value::int INTO v_heal_per_cycle
  FROM __SCHEMA__.wh_settings WHERE setting_key = 'integrity_epoch_heal_per_cycle';
  PERFORM 1 FROM __SCHEMA__.wh_heal_queued_digest_epochs(p_now, COALESCE(v_heal_per_cycle, 8));

  RETURN v_total;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.close_digest_epochs(TIMESTAMPTZ, INTEGER, INTEGER) IS
'Advances each lane''s contiguous epoch frontier, folding closable epochs from the event store. An epoch closes only when the settled max lies beyond it AND no unsettled event sits in its range (redelivery can land a fresh event with an old origin sequence). Runs on the maintenance cadence; the emit chain is untouched. 193: lanes are found from the frontiers, the digest buckets, the integrity ledger and the lane index, one index entry per lane, never by reading the event store row by row. 593 (#2572): then re-checks a bounded batch of queued sealed received epochs (integrity_epoch_heal_per_cycle), refolding those that drifted.';

SELECT __SCHEMA__.drop_all_overloads('_wh_write_epoch_fold');
SELECT __SCHEMA__.drop_all_overloads('_wh_read_epoch_buckets');
