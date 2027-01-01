-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1965_AVerifiedPlacementIsCarriedIntoItsEpoch.sql
-- Date: 2026-12-31
-- Description: A cut carries an event placed by verification into the epoch it was verified in, and a restore puts the
--              placement back (#3416).
--
--              A received event its origin cannot position is placed in an epoch by verification (1177): the placement says
--              the epoch, never a position, and the epoch's digest counts the event through it. A cut carries what it
--              removes by position, and an event without one went into the removed row at epoch -1, which only the open
--              window adds back. Cutting a placed event so would have left its closed epoch short by it for good, with
--              nothing more for the origin to send. The cut gate (1506) never let that happen: it held the stream for a
--              position nothing asks for. 1966 opens the gate; this file makes the cut right first. A purge never asks the gate, so a
--              purged stream did leave the epoch short.
--
--              _wh_verified_place   (new) where verification placed an event: its epoch under the lane's width now, the
--                       epoch's first and last positions, and the placement's reason, time and ask. No row for an event
--                       not placed, or placed under another width: a placement counts only under the width it was verified
--                       at (1177), so under another the event has no place. What the gate, the holders and the cut read.
--              _wh_carry_cut   (last word 1442, replaced) an event with no position and a verified place is carried into
--                       the removed row of that epoch, whose recorded range takes in the whole epoch (where in it the
--                       event sat is unknown). It is recorded in wh_unplaced_carried_events as placed already
--                       (placed_verified, at the epoch's first position), the record 1574 keeps of a carried event placed
--                       by its digest. So the walk never asks for it, the read-back of an object archive does not take it
--                       for one waiting for a position, and the give-back, the removed-row check and the rebuild all find
--                       its removal where it is.
--              placement_reason, placement_request_id   (new columns of wh_unplaced_carried_events) the placement the cut
--                       took, beside placed_at. Null for an event that had none.
--              _wh_return_verified_placements   (new) puts the kept placements of restored events back in
--                       wh_verified_placements, and takes the events out of the held-without-position totals, as a
--                       placement does.
--              _wh_uncarry_restored_by_bucket   (last word 1442, replaced) calls it. The removed row gives the event back
--                       and the placement counts it again, so the epoch's digest is the same before the cut, after it and
--                       after the restore.
--
--              _wh_forget_verified_placement (1442) is unchanged: the cut's DELETE drops the placement and refolds its
--              sealed epoch at commit, which now finds the event in the removed row and changes nothing.
--              _wh_uncarry_restored (1442), which no function calls since 1321, is unchanged too: it reads the epoch a
--              carried event was placed in from the same record.
--
--              Cost: a cut probes the placements' primary key per event it removes, and writes the record row it already
--              wrote for an event without a position. Nothing on the emit, claim, inbox or apply path.
--
--              Rolling deploys: one definition in the database serves every instance, and every signature is kept, so an
--              instance of an earlier release cuts and restores by the same rule.
--
-- Reversal: lossy (the kept placements go with their columns; an event cut with its placement stays counted in its epoch,
--           and a restore after the reverse holds it again without one, to be verified again)
-- Dependencies: 1177 (wh_verified_placements), 1442 (_wh_carry_cut, _wh_uncarry_restored_by_bucket, wh_epoch_of, wh_epoch_start),
--               1574 (placed_verified)
-- Objects: wh_unplaced_carried_events, _wh_verified_place, _wh_carry_cut, _wh_return_verified_placements,
--          _wh_uncarry_restored_by_bucket
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_unplaced_carried_events ADD COLUMN IF NOT EXISTS placement_reason TEXT NULL;
ALTER TABLE __SCHEMA__.wh_unplaced_carried_events ADD COLUMN IF NOT EXISTS placement_request_id UUID NULL;

COMMENT ON COLUMN __SCHEMA__.wh_unplaced_carried_events.placement_reason IS
  '1965 (#3416): the reason of the verified placement the event had when its cut carried it; a restore puts that placement back. Null for an event that had none, one placed only after its cut (1574) included.';
COMMENT ON COLUMN __SCHEMA__.wh_unplaced_carried_events.placement_request_id IS
  '1965 (#3416): the verification ask whose answer placed the event before its cut, when an ask did.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_verified_place');
-- Where verification placed an event, or no row: the epoch, the first and last positions it spans, and the placement's
-- record. Only a placement at the lane's width now counts, as in _wh_verified_placed, the digests' reader.
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:Archive_OfAnEventPlacedInASealedEpoch_IsCut_AndTheEpochsDigestStaysAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:ACutWithTheGateOff_OfAnEventPlacedUnderAnotherEpochWidth_CarriesItUnplacedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_verified_place(p_event_id UUID)
RETURNS TABLE(epoch_id BIGINT, first_position BIGINT, last_position BIGINT, reason TEXT, verified_at TIMESTAMPTZ, request_id UUID) AS $$
  SELECT p.epoch_id, __SCHEMA__.wh_epoch_start(p.epoch_id, p.epoch_width), __SCHEMA__.wh_epoch_start(p.epoch_id + 1, p.epoch_width) - 1,
         p.reason, p.verified_at, p.request_id
  FROM __SCHEMA__.wh_verified_placements p
  WHERE p.event_id = p_event_id
    AND p.epoch_width = __SCHEMA__._wh_epoch_width(p.origin_service_id)
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_verified_place(UUID) IS
  'Internal (1965, #3416): the epoch verification placed an event in, with the epoch''s first and last positions and the placement''s reason, time and ask; no row for an event not placed, or placed under an epoch width the lane no longer has. What the cut gate and the cut read for an event without a position.';

-- ── _wh_carry_cut: last word 1442, copied whole; 1965 carries an event placed by verification into its epoch ──
-- Carries the events of the streams (at or below p_through_version; NULL: whole streams) that the digest counts, which
-- the caller is about to remove: their contribution moves into their buckets' carried part and into the removed row of the
-- epoch each sat in: by its position, else the epoch it was verified in (1965), else -1. Each received event carried
-- without a position is recorded in wh_unplaced_carried_events. Returns the buckets it carried into. Call it while the
-- rows are still stored.
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:Archive_OfAnEventPlacedInASealedEpoch_IsCut_AndTheEpochsDigestStaysAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:Truncate_OfAPrefixHoldingAPlacedEvent_KeepsTheEpochsDigest_AndTheRestOfTheStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:Purge_OfAStreamHoldingAPlacedEvent_KeepsTheEpochsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:ACutWithTheGateOff_OfAnEventPlacedUnderAnotherEpochWidth_CarriesItUnplacedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:ACutOfAPlacedEvent_AStaleCarriedRecordSaysIsUnplaced_RecordsWhereItSitsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:AnEventPlacedByVerification_IsArchivedInItsEpoch_AndRestoredIntoItAsync</tests>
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
           es.event_id AS stored_id, es.created_at AS received_at,
           -- 1965 (#3416): the epoch verification placed a received event in, which is its place while it has no position.
           vp.epoch_id AS placed_epoch, vp.first_position AS placed_from, vp.last_position AS placed_through,
           vp.reason AS placed_reason, vp.verified_at AS placed_at, vp.request_id AS placed_request
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN LATERAL __SCHEMA__._wh_verified_place(es.event_id) vp ON true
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
           COALESCE(__SCHEMA__.wh_epoch_of(e.pos, __SCHEMA__._wh_epoch_width(e.lane)), e.placed_epoch, -1),
           bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)), bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)),
           COUNT(*)::int, p_now,
           -- 1090 (#2961): the lowest and highest position it removed from the epoch (none at epoch -1). 1965 (#3416): the
           -- whole epoch for an event placed by verification, since where in it the event sat is unknown.
           MIN(COALESCE(e.pos, e.placed_from)), MAX(COALESCE(e.pos, e.placed_through))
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
    -- 801 (#2700): a received event carried without a position, recorded so the fill can place it in its epoch. 1965 (#3416):
    -- one placed by verification is recorded as placed already, at its epoch's first position as 1574 records it, so nothing
    -- asks for it and every reader of a carried event's place finds the epoch its removal sits in; its placement is kept
    -- for a restore. It overwrites a record an earlier restore left behind (1321 keeps those of a short bucket).
    INSERT INTO __SCHEMA__.wh_unplaced_carried_events
      (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at,
       placed_position, placed_at, placed_verified, placement_reason, placement_request_id)
    SELECT e.stored_id, e.event_id, e.lane, e.tenant, e.ty, e.s, COALESCE(e.received_at, p_now), p_now,
           e.placed_from, e.placed_at, e.placed_epoch IS NOT NULL, e.placed_reason, e.placed_request
    FROM ev e
    WHERE e.pos IS NULL AND e.lane <> __EMPTY_UUID__::uuid
    ORDER BY e.stored_id
    ON CONFLICT (event_id) DO UPDATE SET
      digest_id = EXCLUDED.digest_id, scope_tenant = EXCLUDED.scope_tenant, event_type = EXCLUDED.event_type,
      carried_at = EXCLUDED.carried_at, placed_position = EXCLUDED.placed_position, placed_at = EXCLUDED.placed_at,
      placed_verified = EXCLUDED.placed_verified, placement_reason = EXCLUDED.placement_reason,
      placement_request_id = EXCLUDED.placement_request_id
    WHERE EXCLUDED.placed_verified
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

COMMENT ON FUNCTION __SCHEMA__._wh_carry_cut(UUID[], BIGINT, TIMESTAMPTZ) IS
  '460 (#2363): moves what a cut is about to remove into its buckets'' carried part and into the removed row of the epoch each event sat in. 801 (#2700): a received event without a position goes to epoch -1 and is recorded in wh_unplaced_carried_events to be placed. 1965 (#3416): one placed by verification goes to its verified epoch, recorded as placed there with its placement. Returns the buckets it carried into.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_return_verified_placements');
-- Puts back the placements the cut of these events took (1965), for those back in the store without a position and still
-- counted. Call it once the events are stored again and before their carried records go. Returns the placements put back.
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:Restore_OfAnArchivedPlacedEvent_PutsItsPlacementBack_AndCountsItOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:Restore_OfAnEventPlacedOnlyAfterItsCut_GivesItsPartBack_AndMakesNoPlacementAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:AnEventPlacedByVerification_IsArchivedInItsEpoch_AndRestoredIntoItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_return_verified_placements(p_event_ids UUID[])
RETURNS INTEGER AS $$
DECLARE
  v_returned INTEGER;
BEGIN
  WITH back AS (
    INSERT INTO __SCHEMA__.wh_verified_placements
      (event_id, origin_service_id, stream_id, scope_tenant, event_type, epoch_id, epoch_width, received_at, reason, verified_at, request_id)
    SELECT es.event_id, u.origin_service_id, es.stream_id, u.scope_tenant, u.event_type,
           __SCHEMA__.wh_epoch_of(u.placed_position, w.width), w.width, es.created_at, u.placement_reason, u.placed_at,
           u.placement_request_id
    FROM __SCHEMA__.wh_unplaced_carried_events u
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.event_id AND es.origin_service_id = u.origin_service_id
    CROSS JOIN LATERAL (SELECT __SCHEMA__._wh_epoch_width(u.origin_service_id) AS width) w
    WHERE u.event_id = ANY(p_event_ids)
      AND u.placement_reason IS NOT NULL
      AND es.origin_commit_sequence IS NULL
      AND __DIGEST_ELIGIBLE_V2__(es)
    ORDER BY es.event_id
    ON CONFLICT (event_id) DO NOTHING
    RETURNING origin_service_id, scope_tenant, event_type, event_id
  ),
  left_held AS (
    -- The placed events leave the held-without-position totals (452), which the restore's insert just added them to.
    INSERT INTO __SCHEMA__.wh_unsequenced_digest_changes
      (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
    SELECT b.origin_service_id, b.scope_tenant, b.event_type, __SCHEMA__._wh_digest_lane(b.event_id, 0),
           __SCHEMA__._wh_digest_lane(b.event_id, 1), -1
    FROM back b
    RETURNING 1
  )
  SELECT COUNT(*)::int INTO v_returned FROM left_held;
  RETURN v_returned;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_return_verified_placements(UUID[]) IS
  'Internal (1965, #3416): puts back the verified placements a cut took from these restored events (placement_reason of wh_unplaced_carried_events) and takes the events out of the held-without-position totals. An event placed only after its cut (1574) had none. Returns the placements put back.';

-- ── _wh_uncarry_restored_by_bucket: last word 1442, copied whole; 1965 puts back the placement a cut took ──
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:Restore_OfAnArchivedPlacedEvent_PutsItsPlacementBack_AndCountsItOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:Restore_OfAnEventPlacedOnlyAfterItsCut_GivesItsPartBack_AndMakesNoPlacementAsync</tests>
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

  -- 1965 (#3416): an event cut with its verified placement gets the placement back before its record goes.
  PERFORM __SCHEMA__._wh_return_verified_placements(v_given);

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
  -- holds it: refolded once each. 1965 (#3416): one whose placement came back still counts there, through the placement.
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
  '1321 (#3074): 1255''s _wh_uncarry_restored, decided per bucket: gives back the restored events of every bucket that carried them (their placement records, their bucket''s carried part, the removed row each sits in, each placed epoch refolded) and returns, untouched and with their placement records kept, the events of a bucket that carried nothing, for the caller to fold back in. 1965 (#3416): an event cut with its verified placement gets the placement back, so its epoch keeps its digest.';
