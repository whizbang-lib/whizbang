-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1965_AVerifiedPlacementIsCarriedIntoItsEpoch.sql (#3416): restores 1442's _wh_carry_cut and
-- _wh_uncarry_restored_by_bucket, drops _wh_verified_place and _wh_return_verified_placements, and drops the two columns
-- holding the placements cuts took. An event already cut with its placement stays recorded as placed by verification in its
-- epoch, as 1574 records one; a restore gives its part back and holds it again without a placement, to be verified again.
-- Objects: wh_unplaced_carried_events, _wh_verified_place, _wh_carry_cut, _wh_return_verified_placements,
--          _wh_uncarry_restored_by_bucket
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ── _wh_carry_cut: 1442's definition ──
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

COMMENT ON FUNCTION __SCHEMA__._wh_carry_cut(UUID[], BIGINT, TIMESTAMPTZ) IS
  '460 (#2363): moves the digest contribution of the counted events a cut is about to remove into their buckets'' carried part and their epochs'' removed rows. The bucket''s digest is unchanged. Returns the buckets carried into.';

-- ── _wh_uncarry_restored_by_bucket: 1442's definition ──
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

SELECT __SCHEMA__.drop_all_overloads('_wh_return_verified_placements');
SELECT __SCHEMA__.drop_all_overloads('_wh_verified_place');

-- RECLAIM: not required. Only the rows of events cut with a verified placement hold a value, and they are few.
ALTER TABLE __SCHEMA__.wh_unplaced_carried_events DROP COLUMN IF EXISTS placement_request_id;
-- RECLAIM: not required, as above.
ALTER TABLE __SCHEMA__.wh_unplaced_carried_events DROP COLUMN IF EXISTS placement_reason;
