-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 988_MixedLaneKeysAreRecountedOnce.sql
-- Date: 2026-12-06
-- Description: Once, on upgrade to rule semantics 4 (987, #2865): the streams holding a superseding key in more than one
--              lane are recounted, and this service's consumers re-verify its own lane when it moved.
--
--              Before 987 such a key was counted only in its oldest copy's lane, so the stored digests, and the sealed
--              epochs, of those streams count it once where 987 counts it once per lane. wh_recount_mixed_lane_keys heals
--              the stored digests of exactly those streams, refolds every sealed epoch (of any lane) a copy of theirs sits
--              in, and, when one of their copies is this service's own, notes this service's lane as rewritten from the
--              lowest such position and bumps the origin generation once, so every consumer lowers its seal there and
--              verifies it again under version 4. Received lanes need no bump: their origins' answers are recomputed on
--              their side, and a consumer's own folds are healed here.
--
--              What it cannot recount: a copy that inherited a place from a copy of another lane before 987 keeps that
--              place; the deleted copy, and which lane it was of, are gone. Such a key is found by the audit like any
--              other difference.
--
--              Cost: one grouped read of the superseding rows (idx_event_store_superseding_group), the heal of the streams
--              found, one refold per sealed epoch they reach. Run once (wh_settings 'mixed_lane_keys_recounted').
--
-- Reversal: lossy (the function and the setting go; the recounted digests stay, as 987's rule counts them)
-- Dependencies: 987 (the per-lane rule), 446 (_wh_heal_stream_digests), 592 (_wh_fold_digest_epoch), 408
--               (_wh_note_origin_rewrite, _wh_bump_origin_generation)
-- Objects: wh_recount_mixed_lane_keys
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_recount_mixed_lane_keys');

-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:TheUpgrade_RecountsTheStreamsOfMixedLaneKeys_AndBumpsTheGenerationOnce_WhenThisServicesLaneIsAmongThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:TheUpgrade_OfReceivedLanesOnly_LeavesTheGenerationAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:TheUpgrade_WithNoMixedLaneKey_RecountsNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_recount_mixed_lane_keys() RETURNS INTEGER AS $$
DECLARE
  v_streams UUID[];
  v_lane UUID;
  v_epoch BIGINT;
  v_width BIGINT;
  v_local_from BIGINT;
BEGIN
  SELECT array_agg(DISTINCT m.stream_id) INTO v_streams
  FROM (
    SELECT es.stream_id
    FROM __SCHEMA__.wh_event_store es
    WHERE es.supersede_key IS NOT NULL
    GROUP BY es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key
    HAVING COUNT(DISTINCT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid)) > 1
  ) m;
  IF v_streams IS NULL THEN
    RETURN 0;
  END IF;

  PERFORM 1 FROM __SCHEMA__._wh_heal_stream_digests(v_streams, INTERVAL '0 seconds', false);

  FOR v_lane, v_epoch, v_width IN
    SELECT DISTINCT f.origin_service_id, p.pos / f.epoch_width, f.epoch_width
    FROM (
      SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane,
             COALESCE(es.supersede_slot_at,
                      CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS pos
      FROM __SCHEMA__.wh_event_store es
      WHERE es.stream_id = ANY(v_streams) AND es.supersede_key IS NOT NULL
    ) p
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = p.lane
    WHERE p.pos IS NOT NULL AND p.pos / f.epoch_width <= f.closed_through_epoch
    ORDER BY 1, 2
  LOOP
    PERFORM __SCHEMA__._wh_fold_digest_epoch(v_lane, v_epoch, v_width, NOW());
  END LOOP;

  -- This service's own lane moved where it holds a copy of such a key: its consumers verify it again from there.
  SELECT MIN(COALESCE(es.supersede_slot_at, es.commit_sequence, 0)) INTO v_local_from
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = ANY(v_streams) AND es.supersede_key IS NOT NULL AND es.origin_service_id IS NULL;
  IF v_local_from IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_note_origin_rewrite(v_local_from);
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
  RETURN cardinality(v_streams);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_recount_mixed_lane_keys() IS
  '988 (#2865): heals the stored digests of every stream holding a superseding key in more than one lane, refolds the sealed epochs their copies sit in, and bumps the origin generation once (noting this service''s lane as rewritten from the lowest such position) when one of the copies is its own. Returns the streams recounted. Run once by this migration.';

DO $once$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'mixed_lane_keys_recounted') THEN
    PERFORM __SCHEMA__.wh_recount_mixed_lane_keys();
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES ('mixed_lane_keys_recounted', 'true', 'boolean',
            'Set when migration 988 recounted superseding keys held in more than one lane under rule semantics 4 (#2865). Gates that one-time recount.',
            NOW(), 'migration:988_MixedLaneKeysAreRecountedOnce')
    ON CONFLICT (setting_key) DO NOTHING;
  END IF;
END
$once$;
