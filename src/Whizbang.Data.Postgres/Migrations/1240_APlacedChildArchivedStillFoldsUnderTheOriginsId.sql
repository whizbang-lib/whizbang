-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1240_APlacedChildArchivedStillFoldsUnderTheOriginsId.sql
-- Date: 2026-12-10
-- Description: A composite child placed by correspondence (1192, #2991) and later removed by a cut (an archive, a prefix
--              truncate, a purge) still folds under its origin's id in every epoch the cut carried it into (#3035).
--
--              A cut carries what it removes (460): the stream's bucket keeps its digest, and the epoch the event sat in
--              records it in wh_digest_epoch_removed, both under the id the event is held under. For a placed child that is
--              its legacy id. 1192's correction is read from the event's row, which the cut removed, so an epoch refolded
--              after the cut (a later write in it, a seal re-check) read the legacy id again, its window differed from the
--              origin's, and the seal stopped there for good.
--
--                the record     wh_placed_child_origin_ids gains scope_tenant, event_type and stream_id: the child's
--                               bucket, written by the fill with the rest of the record and backfilled here for the
--                               children still stored. A superseding event keeps no type (its digest counts its key's
--                               slot, never itself), so no cut of it is ever corrected.
--                recording      wh_record_placed_child_origin_ids writes the bucket.
--                the helper     _wh_placed_child_epoch_corrections (new), the type-level folds' reader: per (tenant,
--                               type, epoch), 1192's correction of each child still held, and the same correction of each
--                               recorded child whose row a cut removed, with its bucket recorded and no exclusion mark (a
--                               cut carries only digest-eligible events). One read of the record's index per range, as
--                               1192's helper reads it; nothing is written.
--                the folds      _wh_epoch_buckets and compute_type_digests_epoch read it in place of 1192's helper, for
--                               the same range, so a carried child is corrected with the removed row they count;
--                               compute_type_digests_epoch_window reads it, carried children only, for each removed row
--                               its window counts, and keeps 1192's helper for its live ranges. The windowed stream folds
--                               count no removed row, and keep 1192's helper.
--
--              A restore puts the rows back and takes their part out of the removed rows (_wh_uncarry_restored): the child
--              is corrected by its row again, and never twice.
--
--              Known limit: a child whose row a cut removed after 1192 and before this migration has no bucket recorded
--              (the backfill reads the rows still stored), so it is not corrected; its window is reported, never sealed
--              over.
--
--              Cost: the emit, claim and inbox store paths are unchanged and never read the record. The epoch fold reads
--              it once per fold, as under 1192 (the left join replaces the inner one); the window reads it once per removed
--              row it counts outside its sealed run.
--
--              Number 1240: 1240 to 1244 are #3035's.
--
-- Reversal: lossy (the down file restores 1192's definitions, drops the helper and the bucket columns; a carried child
--           folds under its legacy id again)
-- Dependencies: 1192 (wh_placed_child_origin_ids, wh_record_placed_child_origin_ids, _wh_epoch_buckets,
--               compute_type_digests_epoch, compute_type_digests_epoch_window, copied with the delta), 460
--               (wh_digest_epoch_removed, the carry), 1090 (removed_from, removed_through), 663 (wh_integrity_exclusions),
--               336 (_wh_digest_lane)
-- Objects: wh_placed_child_origin_ids (scope_tenant, event_type, stream_id), _wh_placed_child_epoch_corrections,
--          wh_record_placed_child_origin_ids, _wh_epoch_buckets, compute_type_digests_epoch, compute_type_digests_epoch_window
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_placed_child_origin_ids ADD COLUMN IF NOT EXISTS scope_tenant TEXT;
ALTER TABLE __SCHEMA__.wh_placed_child_origin_ids ADD COLUMN IF NOT EXISTS event_type TEXT;
ALTER TABLE __SCHEMA__.wh_placed_child_origin_ids ADD COLUMN IF NOT EXISTS stream_id UUID;

COMMENT ON COLUMN __SCHEMA__.wh_placed_child_origin_ids.scope_tenant IS
'1240 (#3035): the child''s tenant (its scope''s t, or empty), recorded with the origin''s id, so a child a cut removes is still known by its bucket.';
COMMENT ON COLUMN __SCHEMA__.wh_placed_child_origin_ids.event_type IS
'1240 (#3035): the child''s stored type; NULL for a superseding event (its digest counts its key''s slot) and for a child recorded before 1240 whose row was gone when 1240 ran.';
COMMENT ON COLUMN __SCHEMA__.wh_placed_child_origin_ids.stream_id IS
'1240 (#3035): the child''s stream.';

-- The children recorded before this migration and still stored. Bounded by the record (the children derived before
-- #2266), each joined to its row by primary key.
UPDATE __SCHEMA__.wh_placed_child_origin_ids p
SET scope_tenant = COALESCE(es.scope ->> 't', ''),
    event_type = CASE WHEN es.supersede_key IS NULL THEN es.event_type END,
    stream_id = es.stream_id
FROM __SCHEMA__.wh_event_store es
WHERE es.event_id = p.event_id
  AND p.stream_id IS NULL;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_placed_child_epoch_corrections');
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
         p.origin_commit_sequence / __SCHEMA__._wh_epoch_width(p_lane),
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

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_record_placed_child_origin_ids');
-- wh_record_placed_child_origin_ids: the fill's record of the origin's ids. Called after wh_fill_origin_positions in the
-- same transaction, it records each event of the answer now at the answered position of that origin with the origin's id
-- (an id other than its own), and touches the sealed epochs they sit in, so the commit refolds them with the record in
-- place. Returns how many it recorded. 1240 (#3035): each record also keeps the child's bucket (tenant, type, stream), so a
-- child a cut later removes is still known by the bucket its carried digest sits in.
-- <docs>resilience/stream-integrity#a-placed-child-archived-after-its-placement</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildArchivedAfterPlacement_IsStillKnown_AndEveryEpochRefoldedAfterTheCutFoldsTheOriginsIdAsync</tests>
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_ThatNamesTheOriginsId_RecordsIt_AndEveryWindowedFoldFoldsTheOriginsIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:AFill_IntoASealedEpoch_RefoldsItUnderTheOriginsId_AtCommitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:TheRecord_AndTheFill_AreOneTransactionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildOriginIdSqlTests.cs:TheFold_IsAFunctionOfTheRows_NotOfHowOftenTheCorrectionIsReadOrRecordedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_placed_child_origin_ids(
  p_origin           UUID,
  p_event_ids        UUID[],
  p_origin_event_ids UUID[],
  p_sequences        BIGINT[],
  p_now              TIMESTAMPTZ
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_recorded  INTEGER;
  v_lanes     UUID[];
  v_positions BIGINT[];
BEGIN
  IF cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_origin_event_ids)
     OR cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_sequences) THEN
    RAISE EXCEPTION 'wh_record_placed_child_origin_ids: % event ids, % origin ids and % sequences must pair by position',
      cardinality(p_event_ids), cardinality(p_origin_event_ids), cardinality(p_sequences);
  END IF;

  WITH recorded AS (
    INSERT INTO __SCHEMA__.wh_placed_child_origin_ids AS r
      (event_id, origin_service_id, origin_event_id, origin_commit_sequence, recorded_at, scope_tenant, event_type, stream_id)
    SELECT es.event_id, p_origin, m.origin_id, m.seq, p_now,
           -- 1240 (#3035): the bucket; a superseding event counts its key's slot, never itself, so it keeps none.
           COALESCE(es.scope ->> 't', ''), CASE WHEN es.supersede_key IS NULL THEN es.event_type END, es.stream_id
    FROM unnest(p_event_ids, p_origin_event_ids, p_sequences) AS m(eid, origin_id, seq)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = m.eid
    WHERE es.origin_service_id = p_origin
      AND es.origin_commit_sequence = m.seq
      AND m.origin_id IS NOT NULL
      AND m.origin_id <> m.eid
    ORDER BY es.event_id
    ON CONFLICT (event_id) DO UPDATE SET
      origin_service_id = EXCLUDED.origin_service_id,
      origin_event_id = EXCLUDED.origin_event_id,
      origin_commit_sequence = EXCLUDED.origin_commit_sequence,
      recorded_at = EXCLUDED.recorded_at,
      scope_tenant = EXCLUDED.scope_tenant,
      event_type = EXCLUDED.event_type,
      stream_id = EXCLUDED.stream_id
    RETURNING r.origin_service_id, r.origin_commit_sequence
  )
  SELECT count(*)::int, array_agg(x.origin_service_id), array_agg(x.origin_commit_sequence)
  INTO v_recorded, v_lanes, v_positions
  FROM recorded x;

  IF v_recorded > 0 THEN
    PERFORM __SCHEMA__._wh_touch_sealed_epochs(v_lanes, v_positions);
  END IF;
  RETURN v_recorded;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_record_placed_child_origin_ids(UUID, UUID[], UUID[], BIGINT[], TIMESTAMPTZ) IS
'1240 (#3035): also keeps each child''s bucket (tenant, type, stream), so a child a cut removes is still known. 1192 (#2991): records the origin''s id of each child a position answer placed, in the fill''s transaction, and touches the sealed epochs they sit in so the commit refolds them.';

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

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── compute_type_digests_epoch: last word 1192, copied whole; 1240 also folds a placed child the open window's cut carried under the origin's id ──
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

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── compute_type_digests_epoch_window: last word 1192, copied whole; 1240 folds a placed child of a carried epoch it counts under the origin's id ──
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
      FROM __SCHEMA__._wh_placed_child_epoch_corrections(v_lane, r.epoch_id * v_pwidth, (r.epoch_id + 1) * v_pwidth,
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
           OR l.lane_seq < v_e_lo * v_width
           OR l.lane_seq >= (v_e_hi + 1) * v_width)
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
    FROM __SCHEMA__._wh_verified_placed(v_lane, GREATEST((p_since + v_pwidth - 1) / v_pwidth, v_open),
                                         p_until / v_pwidth - 1, v_pwidth, v_types,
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
