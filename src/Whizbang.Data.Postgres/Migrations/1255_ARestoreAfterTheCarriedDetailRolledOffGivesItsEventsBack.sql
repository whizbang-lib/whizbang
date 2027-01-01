-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1255_ARestoreAfterTheCarriedDetailRolledOffGivesItsEventsBack.sql
-- Date: 2026-12-10
-- Description: A restore of a stream whose carried detail rolled off gives its events back to their epochs and leaves
--              the bucket as it was, as a restore within the resting period does (#3037).
--
--              A cut carries what it removes (460, #2363): the stream's bucket keeps its digest and records the removed
--              part as carried, and the epoch each removed event sat in records it in wh_digest_epoch_removed. After
--              the resting period wh_roll_off_carried_detail clears the bucket's carried columns (NULL) and keeps
--              carried_at; the bucket's digest still counts the events and the epochs still hold them (the rule #2927
--              accepted for every recomputed answer: the bucket without its live events is what the cut removed).
--
--              A restore takes the events back out of the carried part (_wh_uncarry_restored). It judged a bucket with
--              NULL detail short, as if the stream had been archived before cuts carried, and took the legacy path: it
--              folded the events into the bucket a second time (their hashes cancel, their count doubles), left them in
--              their epochs' removed rows, refolded the covering epochs (survivors and removed part, so the events
--              counted twice in each) and bumped the origin generation. A consumer that restored such a stream to take
--              a repair (#2993) then held every event, and still its type-level fold of the sealed epoch mismatched the
--              origin's while every stream-level window matched: the drill-down named no stream, nothing more was
--              asked, and its seal stayed below the epoch for good.
--
--                _wh_uncarry_restored  989's definition copied whole, with the delta: a bucket whose detail rolled off
--                                (carried_lo NULL, carried_at set) is not short. The restore leaves its digest and its
--                                NULL detail as they are and takes the events out of their epochs' removed rows, so
--                                no epoch is refolded and no generation bumped. A bucket with no carried detail and no
--                                carried_at (a stream archived before 460, its bucket removed outright) is still short
--                                and still folds back in, as before.
--
--              Cost: none added; the same probe reads two more columns of the rows it already reads. A restore is an
--              operator's or a repair's action, never on the emit, claim, inbox or apply path.
--
--              Rolling deploys: one definition in the database for every instance; a restore by an instance of any
--              release runs it.
--
--              Number 1255: 1255 to 1259 are this round's (#3037).
--
-- Reversal: reversible (the down file restores 989's definition)
-- Dependencies: 460 (the carried columns, wh_digest_epoch_removed, wh_roll_off_carried_detail), 989 (_wh_uncarry_restored)
-- Objects: _wh_uncarry_restored
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ── _wh_uncarry_restored: last word 989, copied whole; 1255: a bucket whose carried detail rolled off is not short ──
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


COMMENT ON FUNCTION __SCHEMA__._wh_uncarry_restored(UUID[], TIMESTAMPTZ) IS
  '1255 (#3037): takes restored events back out of their buckets'' carried part and their epochs'' removed rows; a bucket whose carried detail rolled off keeps its digest and NULL detail and gives the events back to their epochs. FALSE (the legacy fold-in) only for a bucket that carried nothing, as a stream archived before 460.';
