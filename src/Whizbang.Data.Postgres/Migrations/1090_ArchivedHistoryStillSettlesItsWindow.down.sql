-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT
-- Down migration for 1090_ArchivedHistoryStillSettlesItsWindow.sql (#2961): restores 989's _wh_carry_cut, 801's
-- _wh_place_carried_events, 092's integrity_settled_max and 1037's compute_type_digests_epoch_window, copied verbatim,
-- then drops the two columns 1090 added to wh_digest_epoch_removed.
-- Objects: wh_digest_epoch_removed, _wh_carry_cut, _wh_place_carried_events, integrity_settled_max,
--          compute_type_digests_epoch_window
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ── _wh_carry_cut: last word 989, copied whole ──
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:ANewCopyAfterACutCarriedItsKey_IsNotCountedAgain_AndLaterCutsOfItMoveNothingAsync</tests>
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
      (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
    SELECT e.lane, e.tenant, e.ty,
           CASE WHEN e.pos IS NULL THEN -1 ELSE e.pos / __SCHEMA__._wh_epoch_width(e.lane) END,
           bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)), bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)),
           COUNT(*)::int, p_now
    FROM ev e
    GROUP BY 1, 2, 3, 4
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
      removed_lo = r.removed_lo # EXCLUDED.removed_lo,
      removed_hi = r.removed_hi # EXCLUDED.removed_hi,
      removed_count = r.removed_count + EXCLUDED.removed_count,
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

-- ── _wh_place_carried_events: last word 801, copied whole ──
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
    RETURNING u.scope_tenant AS te, u.event_type AS ty, u.digest_id AS did, m.seq / v_width AS epoch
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
      (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
    SELECT p_origin, p.te, p.ty, p.epoch,
           bit_xor(__SCHEMA__._wh_digest_lane(p.did, 0)), bit_xor(__SCHEMA__._wh_digest_lane(p.did, 1)), COUNT(*)::int, p_now
    FROM placed p
    GROUP BY 1, 2, 3, 4
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
      removed_lo = r.removed_lo # EXCLUDED.removed_lo,
      removed_hi = r.removed_hi # EXCLUDED.removed_hi,
      removed_count = r.removed_count + EXCLUDED.removed_count,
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

-- ── integrity_settled_max: last word 092, copied whole ──
-- <docs>resilience/stream-integrity#windowed-manifests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceIntegrityConvergenceTests.cs:RepeatedAudits_WithEventsHeldWithoutASequence_AnswerCorrectly_AndTheChangeLogStaysFlatAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.integrity_settled_max(
  p_origin_lane    UUID,          -- NULL = the local lane
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS BIGINT
LANGUAGE plpgsql STABLE
AS $$
DECLARE
  v_max BIGINT;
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
  RETURN v_max;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.integrity_settled_max IS
'Settled maximum sequence for a lane — the ceiling every negotiated-scope answer''s watermark is capped at.';

-- ── compute_type_digests_epoch_window: last word 1037, copied whole ──
-- <docs>resilience/stream-integrity#windowed-manifests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WindowedDigestLaneReadTests.cs:TypeDigestWindow_ReadsTheWindow_NotTheLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditDigestLaneSqlTests.cs:Reconciliation_AuditTraffic_OriginAndSubscriberAnswerTheSameAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>fundamentals/events/superseding-events#the-digest-counts-the-key</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingCountsTheKeySqlTests.cs:Reap_DeletesOlderCopies_AndLeavesTheDigestTheSealsAndTheGenerationAsTheyWereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeDigestWindowOverSealedEpochsReadTests.cs:AnAlignedWindowOverSealedEpochs_ReadsNoEventsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeDigestWindowOverSealedEpochsReadTests.cs:AnUnalignedWindowOverSealedEpochs_ReadsOnlyItsFringesAsync</tests>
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
  FROM (SELECT * FROM sealed UNION ALL SELECT * FROM live_fold) u
  GROUP BY 1, 2
  ORDER BY 1, 2;
END;
$$;

-- RECLAIM: not required: wh_digest_epoch_removed holds one row per lane, tenant, type and epoch, never one per event.
ALTER TABLE __SCHEMA__.wh_digest_epoch_removed
  DROP COLUMN IF EXISTS removed_from,
  DROP COLUMN IF EXISTS removed_through;
