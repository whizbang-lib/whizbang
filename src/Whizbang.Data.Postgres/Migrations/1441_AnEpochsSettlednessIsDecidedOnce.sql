-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1441_AnEpochsSettlednessIsDecidedOnce.sql
-- Date: 2026-12-16
-- Description: Whether a digest epoch is still unsettled is decided by one rule (#3158).
--
--              The rule (an arrival is unsettled when it was stored at or after the settle instant, p_now less the
--              settle window, and an epoch is unsettled while any event the store holds at a position in its range is)
--              was written three times: in the sealed-history re-check (450, inline on created_at, in an EXISTS probe of
--              the range), in the fold's read (_wh_read_epoch_buckets, 1329, given the instant) and in the closure's
--              settled maximum (wh_close_digest_epochs, 1337). They agree: UnsettledEpochAgreementTests asks the three
--              of an epoch holding each kind of row, and none counts carried or placed rows. History a cut carried away
--              (wh_digest_epoch_removed) has no arrival of its own and is settled by definition (1090); an event placed
--              by verification (wh_verified_placements) is placed only once it has settled (its candidates and both
--              placing calls require created_at before the settle instant), so its epoch never waits on it.
--                wh_unsettled_from     (new) the settle instant, once: an arrival at or after it is unsettled.
--                wh_arrived_unsettled  (new) whether one arrival is unsettled, once: at or after the instant.
--                                      Both are inlinable SQL functions (LANGUAGE sql, one expression, no SET clause), so
--                                      each caller's plan holds the expression itself and nothing calls them at run time.
--                _wh_read_epoch_buckets  1329's definition copied whole, asking wh_arrived_unsettled of each row of the
--                                      range.
--                wh_close_digest_epochs  1337's definition copied whole: the instant from wh_unsettled_from, the settled
--                                      maximum through wh_arrived_unsettled, and the fold's read asked with the same
--                                      instant.
--                wh_recheck_digest_epochs  450's definition copied whole: an epoch is read once, through the fold's read
--                                      the closure asks, which answers whether an unsettled arrival sits in it beside the
--                                      epoch's buckets. The EXISTS probe and its copy of the rule are gone.
--              UnsettledEpochGuardTests fails on the settle instant computed inline, or an arrival compared with it inline,
--              outside these.
--
--              What is decided is unchanged: the same rows, the same instant, the same direction (NOT (created_at >=
--              instant) is created_at < instant, the closure's earlier text; created_at is NOT NULL).
--
--              Cost: the closure and the fold's read are unchanged (the two functions are inlined; EXPLAIN shows the
--              expression and no call). The re-check reads a settled epoch once where it read it twice (the probe walked
--              the whole range to find nothing, then the buckets read it again); an epoch it finds blocked, which needs a
--              fresh arrival in sealed history, is read whole where the probe stopped at the first fresh row. Nothing on
--              the claim, inbox, outbox or emit paths; no index, table or write is added.
--
--              Rolling deploys: one definition of each function in the database for every instance, and the callers'
--              signatures are unchanged.
--
--              Number 1441: 1440 to 1449 reserved for #3156 to #3159.
--
-- Reversal: reversible (the down file restores 1329's _wh_read_epoch_buckets, 1337's wh_close_digest_epochs and 450's
--           wh_recheck_digest_epochs, and drops the two functions)
-- Dependencies: 450 (wh_recheck_digest_epochs), 1329 (_wh_read_epoch_buckets), 1337 (wh_close_digest_epochs)
-- Objects: wh_unsettled_from, wh_arrived_unsettled, _wh_read_epoch_buckets, wh_close_digest_epochs, wh_recheck_digest_epochs
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_unsettled_from (new): the settle instant ──
-- <docs>resilience/stream-integrity#seal-re-check</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsettledEpochAgreementTests.cs:TheClosureTheReadAndTheRecheck_GiveOneAnswer_ForAnEpochHoldingEachKindOfRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/UnsettledEpochGuardTests.cs:TheClosureTheReadAndTheRecheck_EachReadTheOneRuleAsync</tests>
-- Inlinable by design: LANGUAGE sql, one expression, not STRICT, no SET clause. STABLE: subtracting an interval from a
-- timestamptz depends on the session's time zone, and a STABLE function is always inlined (see wh_arrived_unsettled).
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unsettled_from(p_now TIMESTAMPTZ, p_settle_seconds INTEGER)
RETURNS TIMESTAMPTZ AS $$
  SELECT p_now - make_interval(secs => p_settle_seconds)
$$ LANGUAGE sql STABLE PARALLEL SAFE;

COMMENT ON FUNCTION __SCHEMA__.wh_unsettled_from(TIMESTAMPTZ, INTEGER) IS
'#3158: the instant an arrival is unsettled from: p_now less the settle window. An event stored at or after it is unsettled (wh_arrived_unsettled), and an epoch holding one at a position in its range neither closes nor is re-checked. Inlined into every caller.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_arrived_unsettled (new): whether one arrival is unsettled ──
-- <docs>resilience/stream-integrity#seal-re-check</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsettledEpochAgreementTests.cs:TheClosureTheReadAndTheRecheck_GiveOneAnswer_ForAnEpochHoldingEachKindOfRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/UnsettledEpochGuardTests.cs:TheClosureTheReadAndTheRecheck_EachReadTheOneRuleAsync</tests>
-- STABLE, not IMMUTABLE, on purpose: the planner calls an IMMUTABLE function whose arguments are all constants (as
-- PL/pgSQL's first plans of a statement bind its variables) to fold it, reading the function's SQL anew each time; a
-- STABLE one is always inlined, and its arithmetic then folds with no call. Keep it LANGUAGE sql, one expression, not
-- STRICT, with no SET clause: any of those changed makes every caller call it.
-- A caller asking for a settled arrival writes NOT of it, which the planner turns back into created_at < instant.
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_arrived_unsettled(p_created_at TIMESTAMPTZ, p_unsettled_from TIMESTAMPTZ)
RETURNS BOOLEAN AS $$
  SELECT p_created_at >= p_unsettled_from
$$ LANGUAGE sql STABLE PARALLEL SAFE;

COMMENT ON FUNCTION __SCHEMA__.wh_arrived_unsettled(TIMESTAMPTZ, TIMESTAMPTZ) IS
'#3158: whether an event stored at p_created_at is unsettled: at or after the instant wh_unsettled_from gives. The one SQL statement of the direction; inlined into every caller.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── _wh_read_epoch_buckets: last word 1329, copied whole; 1441 asks wh_arrived_unsettled of each row ──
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
  v_from  BIGINT := p_epoch * p_width;
  v_to    BIGINT := (p_epoch + 1) * p_width;   -- exclusive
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

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_close_digest_epochs: last word 1337, copied whole; 1441 reads the instant and each arrival through the one function ──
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
    v_target := (v_settled_max / v_width) - 1;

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

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_recheck_digest_epochs: last word 450, copied whole; 1441 reads the epoch once, through the fold's read ──
-- The sealed-history re-check. Candidates are the epochs sealed at or after p_now - p_lookback_seconds (every epoch
-- when NULL) that were never re-checked or were last re-checked before p_now - p_every_seconds, least recently
-- re-checked first. An epoch holding an UNSETTLED arrival (a fresh redelivery into a sealed range) is skipped whole,
-- exactly as closure skips it, and stays first in line for the next call. A drifted epoch is refolded when p_refold,
-- and is only counted otherwise. Returns the epochs recomputed and how many of them drifted.
-- <docs>resilience/stream-integrity#seal-re-check</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealRecheckRotationSqlTests.cs:Recheck_ResumesPastWhatItChecked_NeverRestartingAtTheFirstEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealRecheckRotationSqlTests.cs:Recheck_LeavesEpochsSealedBeforeTheLookbackAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealRecheckRotationSqlTests.cs:Recheck_ChecksAnEpochAtMostOncePerInterval_ThenAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealRecheckRotationSqlTests.cs:Recheck_ADriftedEpoch_IsRefoldedOrOnlyReported_AsAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealRecheckRotationSqlTests.cs:Recheck_AnEpochWithAnUnsettledArrival_IsSkippedAndStaysFirstAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealRecheckRotationSqlTests.cs:Coordinator_RecheckDigestEpochsAsync_DrivesTheSqlFunctionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsettledEpochAgreementTests.cs:TheClosureTheReadAndTheRecheck_GiveOneAnswer_ForAnEpochHoldingEachKindOfRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_recheck_digest_epochs(
  p_now              TIMESTAMPTZ,
  p_settle_seconds   INTEGER,
  p_max_epochs       INTEGER,
  p_lookback_seconds BIGINT,
  p_every_seconds    BIGINT,
  p_refold           BOOLEAN
) RETURNS TABLE (epochs_checked INTEGER, epochs_drifted INTEGER)
LANGUAGE plpgsql
AS $$
DECLARE
  v_lane    UUID;
  v_epoch   BIGINT;
  v_width   BIGINT;
  v_blocked BOOLEAN;
  v_stored  TEXT[];
  v_fresh   TEXT[];
  v_checked INTEGER := 0;
  v_drifted INTEGER := 0;
  -- 1441 (#3158): the instant an arrival is unsettled from, from the one function every epoch's settledness reads.
  v_unsettled_from TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
BEGIN
  FOR v_lane, v_epoch, v_width IN
    SELECT s.origin_service_id, s.epoch_id, f.epoch_width
    FROM __SCHEMA__.wh_digest_epoch_seals s
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = s.origin_service_id
    WHERE s.epoch_id <= f.closed_through_epoch
      AND (p_lookback_seconds IS NULL OR s.sealed_at >= p_now - make_interval(secs => p_lookback_seconds))
      AND (s.rechecked_at IS NULL OR s.rechecked_at <= p_now - make_interval(secs => GREATEST(p_every_seconds, 0)))
    ORDER BY s.rechecked_at NULLS FIRST, s.sealed_at, s.origin_service_id, s.epoch_id
  LOOP
    EXIT WHEN v_checked >= p_max_epochs;

    -- 1441 (#3158): the epoch's range is read once, by the fold's read the closure asks too, which answers whether an
    -- unsettled arrival sits in it (a row with no type) beside the epoch's buckets. Before, an EXISTS probe asked it apart
    -- with its own copy of the rule and the buckets were read after it: two reads of a settled epoch, now one.
    SELECT COALESCE(bool_or(b.b_type IS NULL), FALSE),
           array_agg((b.b_tenant, b.b_type, b.b_lo, b.b_hi, b.b_cnt)::text ORDER BY b.b_tenant, b.b_type)
             FILTER (WHERE b.b_type IS NOT NULL)
    INTO v_blocked, v_fresh
    FROM __SCHEMA__._wh_read_epoch_buckets(v_lane, v_epoch, v_width, v_unsettled_from) b;
    CONTINUE WHEN v_blocked;

    SELECT array_agg((de.scope_tenant, de.event_type, de.digest_lo, de.digest_hi, de.event_count)::text
                     ORDER BY de.scope_tenant, de.event_type)
    INTO v_stored
    FROM __SCHEMA__.wh_digest_epochs de
    WHERE de.origin_service_id = v_lane AND de.epoch_id = v_epoch;

    IF v_stored IS DISTINCT FROM v_fresh THEN
      IF p_refold THEN
        PERFORM __SCHEMA__._wh_fold_digest_epoch(v_lane, v_epoch, v_width, p_now);
      END IF;
      v_drifted := v_drifted + 1;
    END IF;

    UPDATE __SCHEMA__.wh_digest_epoch_seals s
    SET rechecked_at = p_now
    WHERE s.origin_service_id = v_lane AND s.epoch_id = v_epoch;
    v_checked := v_checked + 1;
  END LOOP;

  RETURN QUERY SELECT v_checked, v_drifted;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_recheck_digest_epochs(TIMESTAMPTZ, INTEGER, INTEGER, BIGINT, BIGINT, BOOLEAN) IS
'Issue #2353: the sealed-history re-check. Recomputes sealed epochs within a lookback, each at most once per interval, least recently re-checked first, up to a cap; refolds or reports drift. Non-zero drift means an unaccounted write path.';
