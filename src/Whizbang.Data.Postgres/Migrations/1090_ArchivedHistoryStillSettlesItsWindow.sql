-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT
-- Migration: 1090_ArchivedHistoryStillSettlesItsWindow.sql
-- Date: 2026-12-08
-- Description: History that lives only in an archive still settles the window it sits in, on either side of a pair
--              (#2961).
--
--              A windowed answer is capped at the lane's settled head (integrity_settled_max, 092: "an answer must
--              never claim coverage of an unsettled sequence, or the asker could seal over an in-flight delivery"),
--              which read only the live event store. A cut keeps the digest of what it removes (460, #2363): the
--              stream's bucket carries it and the epoch it sat in records it in wh_digest_epoch_removed, so a sealed
--              epoch's fold still counts it. But an archive or a truncate that took a lane's newest history out of the
--              live store took its settledness with it: an origin that archived every stream it held answered every
--              windowed ask with "nothing settled above" (the type-level answer of #2349), and a consumer's seal never
--              passed history the origin itself had announced. And the window's fold counted removed history only
--              through sealed epochs: what a cut removed from an epoch above the sealed frontier was counted nowhere.
--              The same holds on the consumer's own lanes, so a consumer that archived its copy of a stream before
--              its seal reached it read the origin's stream as missing and asked for it again. Removed history is
--              settled by definition (it was stored and stamped, then cut) and keeps its positions; the fix records
--              them and lets the window see them, without ever reaching an unsettled event.
--
--                wh_digest_epoch_removed  two columns: removed_from and removed_through, the lowest and highest position
--                                 a cut removed from the epoch. NULL on a row written before 1090, and at epoch -1
--                                 (removed events that had no position): such a row vouches for nothing.
--                _wh_carry_cut    989's definition copied whole, with the delta: it records the positions it removes
--                                 per epoch, widening a row's range when a later cut adds to it; a row whose range was
--                                 never recorded stays unrecorded.
--                _wh_place_carried_events  801's definition copied whole, with the delta: an event placed at its
--                                 position widens its epoch's range the same way.
--                integrity_settled_max  092's definition copied whole, with the delta: the head also reaches the highest
--                                 recorded removed position of the lane, but stops just below the lowest unsettled event
--                                 of the lane above the live head. Unchanged when the lane has no recorded removed
--                                 position above its live head.
--                compute_type_digests_epoch_window  1037's definition copied whole, with the delta: an epoch's removed
--                                 row outside the sealed run is counted when every position it removed lies inside the
--                                 window; a sealed epoch's own fold already counts what was removed from it.
--
--              Not changed, on purpose: _wh_uncarry_restored leaves a row's range as it was when a restore takes events
--              back out of it; the range is then wider than what remains, which is still true (every position it holds
--              lies inside it), so a window counts the row only where it would have counted the wider one. The epoch
--              closer keeps its own live settled head: an epoch closes on live history, and what a cut removed from an
--              open epoch is counted by the window instead.
--
--              Cost: integrity_settled_max adds one read of the lane's removed rows (bounded by tenants, types and
--              epochs, never by events) and, only when a recorded removed position lies above the live head, one range
--              scan of the lane's positions between the two. The window fold adds one read of the lane's removed rows.
--              A cut writes two more columns on rows it already writes. Nothing on the emit chain or the claim.
--
--              Rolling deploys: one definition in the database for every instance. An origin on this release answers
--              windows over its archived history; a consumer on an earlier release compares them as any answer.
--
--              Number 1090: clear of round 5B's reserved range (1052 to 1069); renumber before merge if a round range
--              is assigned.
--
-- Reversal: lossy (the down file restores each function's last word and drops the two columns; the recorded positions
--           are lost, and history removed before the downgrade is again counted only through sealed epochs)
-- Dependencies: 092 (integrity_settled_max), 460 (wh_digest_epoch_removed), 801 (_wh_place_carried_events),
--               989 (_wh_carry_cut), 1037 (compute_type_digests_epoch_window)
-- Objects: wh_digest_epoch_removed, _wh_carry_cut, _wh_place_carried_events, integrity_settled_max,
--          compute_type_digests_epoch_window
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_digest_epoch_removed
  ADD COLUMN IF NOT EXISTS removed_from BIGINT,
  ADD COLUMN IF NOT EXISTS removed_through BIGINT;

COMMENT ON COLUMN __SCHEMA__.wh_digest_epoch_removed.removed_from IS
  '1090 (#2961): the lowest position a cut removed from the epoch; NULL when it was never recorded (a cut before 1090) and at epoch -1.';
COMMENT ON COLUMN __SCHEMA__.wh_digest_epoch_removed.removed_through IS
  '1090 (#2961): the highest position a cut removed from the epoch; NULL when it was never recorded (a cut before 1090) and at epoch -1.';

-- ── _wh_carry_cut: last word 989, copied whole; 1090 records the positions it removes ──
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
           CASE WHEN e.pos IS NULL THEN -1 ELSE e.pos / __SCHEMA__._wh_epoch_width(e.lane) END,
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

-- ── _wh_place_carried_events: last word 801, copied whole; 1090 records where the placed events sit ──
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
    RETURNING u.scope_tenant AS te, u.event_type AS ty, u.digest_id AS did, m.seq / v_width AS epoch, m.seq AS seq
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

-- ── integrity_settled_max: last word 092, copied whole; 1090 reaches recorded removed history ──
-- <docs>resilience/stream-integrity#windowed-manifests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryWindowSqlTests.cs:ASettledHead_ReachesHistoryOnlyAnArchiveHolds_AndTheWindowCountsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryWindowSqlTests.cs:ASettledHead_StopsBelowAnUnsettledEventOfTheLane_EvenWhenArchivedHistorySitsAboveItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryWindowSqlTests.cs:ARemovedRowWithNoRecordedPositions_IsNeverVouchedForAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ThreeServiceTwoOriginsTests.cs:AnOriginThatArchivedEveryStreamItHolds_IsSealedPastTheHistoryItAnnouncedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.integrity_settled_max(
  p_origin_lane    UUID,          -- NULL = the local lane
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS BIGINT
LANGUAGE plpgsql STABLE
AS $$
DECLARE
  v_max BIGINT;
  v_removed BIGINT;     -- 1090 (#2961): the highest position a cut removed from the lane, where one is recorded
  v_unsettled BIGINT;   -- 1090: the lowest unsettled position of the lane between the live head and it
BEGIN
  IF p_origin_lane IS NULL THEN
    SELECT MAX(es.commit_sequence) INTO v_max
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id IS NULL
      AND es.commit_sequence IS NOT NULL
      AND es.created_at < p_now - make_interval(secs => p_settle_seconds);
  ELSE
    SELECT MAX(es.origin_commit_sequence) INTO v_max
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id = p_origin_lane
      AND es.origin_commit_sequence IS NOT NULL
      AND es.created_at < p_now - make_interval(secs => p_settle_seconds);
  END IF;

  -- 1090 (#2961): history a cut removed was settled and keeps its position; an archive or a truncate that emptied the
  -- live store of a lane's newest history must not take its settledness with it, or a windowed answer never covers it
  -- again. The head reaches the highest recorded removed position, but never an unsettled event of the lane: it stops
  -- just below the lowest one above the live head. A removed row whose positions were never recorded (a cut before
  -- 1090) vouches for nothing.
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
      AND es.created_at >= p_now - make_interval(secs => p_settle_seconds);
  ELSE
    SELECT MIN(es.origin_commit_sequence) INTO v_unsettled
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id = p_origin_lane
      AND es.origin_commit_sequence > COALESCE(v_max, -1)
      AND es.origin_commit_sequence <= v_removed
      AND es.created_at >= p_now - make_interval(secs => p_settle_seconds);
  END IF;
  RETURN CASE WHEN v_unsettled IS NULL THEN v_removed ELSE GREATEST(v_max, v_unsettled - 1) END;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.integrity_settled_max IS
'Settled maximum sequence for a lane: the ceiling every negotiated-scope answer''s watermark is capped at. 1090 (#2961): also history a cut removed, at its recorded positions, never past an unsettled event of the lane.';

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
