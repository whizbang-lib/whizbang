-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 991_AKeyCountedTwiceIsRecognized.sql
-- Date: 2026-12-06
-- Description: A superseding key a lane counts twice, its carried copy and a newer copy stored before 989 recorded
--              carried keys, is recognized by the stream-level compare and counted once (#2865).
--
--              Before 989 a newer copy of a key a cut had carried was counted again. Nothing in the store records which
--              keys a cut carried before 989, and the carried part of a bucket is a fold, so the store alone cannot find
--              such a key. The compare with the origin can: two equal slots cancel in the digest lanes, so this
--              service's bucket differs from the origin's by exactly that slot's lanes while counting one event more.
--              wh_resolve_double_counted_slot takes that difference: when the bucket carries something, and a copy this
--              service counts in it is exactly that slot, the key is recorded carried (wh_carried_slots, 989), so that
--              copy stops counting; the stream's stored digests are healed and the sealed epoch the copy sat in is
--              refolded. The bucket then matches the origin's, and nothing else is ever touched: a difference of any
--              other shape is left to the audit's usual taxonomy.
--
--              Cost: one read of the bucket's row and of the stream's superseding copies of the lane, per bucket whose
--              count is one above the origin's.
--
-- Reversal: reversible (the function goes; keys it recorded stay recorded, as 989 counts them)
-- Dependencies: 989 (wh_carried_slots, the anchor rule), 336 (_wh_digest_lane), 446 (_wh_heal_stream_digests), 592
--               (_wh_fold_digest_epoch)
-- Objects: wh_resolve_double_counted_slot
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_resolve_double_counted_slot');

-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoubleCountedSlotSqlTests.cs:AKeyCountedTwice_IsRecognizedByTheOriginsDifference_AndCountedOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoubleCountedSlotSqlTests.cs:ADifferenceOfAnyOtherShape_TouchesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_resolve_double_counted_slot(
  p_lane UUID, p_tenant TEXT, p_type TEXT, p_stream_id UUID, p_lo BIGINT, p_hi BIGINT, p_now TIMESTAMPTZ)
RETURNS BOOLEAN AS $$
DECLARE
  v_copy RECORD;
  v_width BIGINT;
  v_closed BIGINT;
BEGIN
  IF NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_stream_digests d
    WHERE d.origin_service_id = p_lane AND d.scope_tenant = COALESCE(p_tenant, '') AND d.event_type = p_type
      AND d.stream_id = p_stream_id AND COALESCE(d.carried_count, 0) > 0) THEN
    RETURN FALSE;
  END IF;

  SELECT es.stream_id, COALESCE(es.supersede_group, es.event_type) AS grp, es.supersede_key AS k,
         COALESCE(es.supersede_slot_at,
                  CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS place
    INTO v_copy
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id AND es.supersede_key IS NOT NULL
    AND COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) = p_lane
    AND COALESCE(es.scope ->> 't', '') = COALESCE(p_tenant, '')
    AND COALESCE(es.supersede_slot_type, es.event_type) = p_type
    AND __SCHEMA__._wh_digest_lane(__SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key), 0) = p_lo
    AND __SCHEMA__._wh_digest_lane(__SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key), 1) = p_hi
    AND __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key,
                                     es.origin_service_id, es.origin_commit_sequence, es.version)
  LIMIT 1;
  IF v_copy IS NULL OR v_copy.k IS NULL THEN
    RETURN FALSE;
  END IF;

  INSERT INTO __SCHEMA__.wh_carried_slots (lane, stream_id, slot_group, slot_key, place, carried_at)
  VALUES (p_lane, v_copy.stream_id, v_copy.grp, v_copy.k, NULL, p_now)
  ON CONFLICT DO NOTHING;

  PERFORM 1 FROM __SCHEMA__._wh_heal_stream_digests(ARRAY[p_stream_id], INTERVAL '0 seconds', false);

  SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_closed
  FROM __SCHEMA__.wh_digest_epoch_frontiers f WHERE f.origin_service_id = p_lane;
  IF v_width IS NOT NULL AND v_copy.place IS NOT NULL AND v_copy.place / v_width <= v_closed THEN
    PERFORM __SCHEMA__._wh_fold_digest_epoch(p_lane, v_copy.place / v_width, v_width, p_now);
  END IF;
  RETURN TRUE;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_resolve_double_counted_slot(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT, TIMESTAMPTZ) IS
  '991 (#2865): when a bucket that carries something differs from its origin''s by exactly one counted copy''s slot lanes, with one event more, records that copy''s key carried (it was counted twice), heals the stream''s digests and refolds the copy''s sealed epoch. Returns whether it did.';
