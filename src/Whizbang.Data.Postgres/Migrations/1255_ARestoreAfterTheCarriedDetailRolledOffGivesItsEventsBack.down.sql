-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1255_ARestoreAfterTheCarriedDetailRolledOffGivesItsEventsBack.sql (#3037): _wh_uncarry_restored goes
-- back to its 989 definition, which judges a bucket whose carried detail rolled off short again.
-- Objects: _wh_uncarry_restored
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ── _wh_uncarry_restored: back to 989 ──
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:ANewCopyAfterACutCarriedItsKey_IsNotCountedAgain_AndLaterCutsOfItMoveNothingAsync</tests>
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
    WHERE d.carried_count IS NULL OR d.carried_count < b.n) INTO v_short;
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
             CASE WHEN e.pos IS NULL THEN -1 ELSE e.pos / __SCHEMA__._wh_epoch_width(e.lane) END AS epoch,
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
    SELECT DISTINCT es.origin_service_id AS lane, pl.pos / __SCHEMA__._wh_epoch_width(es.origin_service_id) AS epoch
    FROM unnest(v_placed_ids, v_placed_at) AS pl(eid, pos)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = pl.eid
  ) x;
  RETURN TRUE;
END;
$$ LANGUAGE plpgsql;

