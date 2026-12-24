-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1620_EveryChangeToWhatAnEpochFoldsRefoldsIt.sql
-- Date: 2026-12-23
-- Description: An update of any column of a stored event that a digest epoch's fold reads records a touch of the sealed
--              epochs it changed, so they are refolded at commit or through the deferred queue (#3236).
--
--              592 (#2572) put the touch on the store's own triggers, so a write path cannot forget it. Its update
--              trigger fired only when an event's origin or origin position changed. The fold (_wh_read_epoch_buckets,
--              1329) reads more of the row than that: the local commit sequence, the place a superseding copy holds
--              (supersede_slot_at), its key, group and slot type, the event type (its bucket, and whether it is an
--              exempt audit record), the tenant, the flags (whether the event is counted at all), and, through the
--              anchor rule (_wh_is_slot_anchor), the stream and version that decide which copy of a key is counted.
--              An update of any of those (the operator exclusion, the origin place apply, the refile, the resequence,
--              the superseding history apply, the hand-on of a slot, the type rename tool) changed a sealed epoch's
--              count or digest and recorded nothing, so the epoch kept its old fold. A consumer comparing against it
--              saw a deficit or a surplus the repair ladder cannot repair, so its seal stuck. A path that refolded
--              explicitly over a range missed a slot below that range the same way; the commit refold now has it.
--
--                the trigger    wh_event_store_touches_sealed_epochs_update_trg fires on every column the fold reads,
--                               and its condition compares each, so the touch runs only when one changed. A guard test
--                               reads the deployed fold and anchor rule and fails when either reads a column the
--                               trigger does not fire on (SealedEpochLateWriteSqlTests.FoldedColumns.cs).
--                the touch      _wh_touch_sealed_epochs_on_update (662's whole) records, as before, the epochs the row
--                               left and joined, by its own position and its slot. 1620 adds the epochs of the other
--                               copies of its key in its lane, on both sides of the change, when a change to a keyed
--                               copy's key, group, type, stream, version or position can change which copy is the
--                               lane's oldest: the count moves to a copy the update never wrote.
--
--              Cost: the stamp (stamp_pending_commit_sequences), the hot path that writes commit_sequence, gives an
--              unpositioned local event its first position from wh_commit_seq. That position is above every position
--              any row holds, and the local lane's frontier closes only epochs below the highest position (1442), so a
--              first position never lies in a sealed epoch: the condition skips a change from no position, and the
--              stamp never runs the touch (TheStamp_NeverRunsTheTouch_WhileAPositionThatMovesDoesAsync counts its calls).
--              A change of flags, type or tenant on a row with no position and no slot is skipped the same way: it is
--              in no epoch. Every other update the condition admits is a maintenance or operator path; each pays one
--              trigger call per row it changes, a lookup of the lane frontiers, and, for a keyed copy, one read of the
--              key's copies in its stream. Only a sealed epoch writes a touch row. No index changes.
--
--              Rolling deploys: the trigger and the function are store-side; an older instance's writes fire the new
--              trigger as well, which is the fix.
--
-- Reversal: reversible (the down file restores 662's _wh_touch_sealed_epochs_on_update and 592's trigger)
-- Dependencies: 592 (wh_sealed_epoch_touches, _wh_touch_sealed_epochs, the trigger), 662 (the function's last word),
--               1329 (_wh_read_epoch_buckets, the columns it reads), 989 (_wh_is_slot_anchor)
-- Objects: _wh_touch_sealed_epochs_on_update, wh_event_store_touches_sealed_epochs_update_trg
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ── _wh_touch_sealed_epochs_on_update: last word 662, copied whole; 1620: the other copies of a changed key ──
-- The touches of a row whose folded columns changed: the epochs it left and joined, and, for a keyed copy, the epochs the
-- other copies of its key in its lane are counted in.
-- <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AReattribution_MovingAPositionedEventBetweenLanes_RefoldsTheSealedEpochsOfBothAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:APositionWrittenByAnUpdate_IntoASealedEpoch_RefoldsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AnEventMovedIntoASealedLocalEpoch_RefoldsIt_AndAdvancesTheOriginGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.FoldedColumns.cs:ASlotPlaceWritten_MovesTheEventIntoAnotherSealedEpoch_AndRefoldsBothAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.FoldedColumns.cs:ACommitSequenceChange_MovesALocalEventBetweenSealedEpochs_RefoldsBoth_AndAdvancesTheGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.FoldedColumns.cs:AChangeToOneCopyOfAKey_RefoldsTheEpochItsOtherCopyIsCountedInAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.FoldedColumns.cs:AKeyedEventRefiledToAnotherStream_RefoldsItsSealedEpochAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEventTypeRenameToolSealedEpochTests.cs:TheRenameTool_RunOnASealedEpoch_LeavesItEqualToAFreshFoldAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_touch_sealed_epochs_on_update() RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
  PERFORM __SCHEMA__._wh_touch_sealed_epochs(
    ARRAY[COALESCE(OLD.origin_service_id, __EMPTY_UUID__::uuid), COALESCE(OLD.origin_service_id, __EMPTY_UUID__::uuid),
          COALESCE(NEW.origin_service_id, __EMPTY_UUID__::uuid), COALESCE(NEW.origin_service_id, __EMPTY_UUID__::uuid)],
    ARRAY[CASE WHEN __DIGEST_ELIGIBLE_V2__(OLD) THEN
            CASE WHEN OLD.origin_service_id IS NULL THEN OLD.commit_sequence ELSE OLD.origin_commit_sequence END END,
          CASE WHEN __DIGEST_ELIGIBLE_V2__(OLD) THEN OLD.supersede_slot_at END,
          CASE WHEN __DIGEST_ELIGIBLE_V2__(NEW) THEN
            CASE WHEN NEW.origin_service_id IS NULL THEN NEW.commit_sequence ELSE NEW.origin_commit_sequence END END,
          CASE WHEN __DIGEST_ELIGIBLE_V2__(NEW) THEN NEW.supersede_slot_at END]);

  -- 1620 (#3236): a key is counted once per lane, by its oldest copy (_wh_is_slot_anchor). A change to what makes a copy a
  -- copy of its key, or to what orders the copies, can hand the count to another copy, counted at its slot or its own
  -- position: that copy's epoch changed though this update never wrote it. The copies are read through the stream.
  IF (OLD.supersede_key IS NOT NULL OR NEW.supersede_key IS NOT NULL)
     AND (OLD.stream_id, COALESCE(OLD.supersede_group, OLD.event_type), OLD.supersede_key, OLD.origin_service_id,
          OLD.origin_commit_sequence, OLD.version)
         IS DISTINCT FROM
         (NEW.stream_id, COALESCE(NEW.supersede_group, NEW.event_type), NEW.supersede_key, NEW.origin_service_id,
          NEW.origin_commit_sequence, NEW.version) THEN
    PERFORM __SCHEMA__._wh_touch_sealed_epochs(array_agg(x.lane), array_agg(x.pos))
    FROM (
      SELECT COALESCE(o.origin_service_id, __EMPTY_UUID__::uuid) AS lane,
             COALESCE(o.supersede_slot_at,
                      CASE WHEN o.origin_service_id IS NULL THEN o.commit_sequence ELSE o.origin_commit_sequence END) AS pos
      FROM __SCHEMA__.wh_event_store o
      WHERE o.stream_id = OLD.stream_id AND o.supersede_key = OLD.supersede_key
        AND COALESCE(o.supersede_group, o.event_type) = COALESCE(OLD.supersede_group, OLD.event_type)
        AND o.origin_service_id IS NOT DISTINCT FROM OLD.origin_service_id
        AND o.event_id <> OLD.event_id
        AND __DIGEST_ELIGIBLE_V2__(o)
      UNION ALL
      SELECT COALESCE(o.origin_service_id, __EMPTY_UUID__::uuid),
             COALESCE(o.supersede_slot_at,
                      CASE WHEN o.origin_service_id IS NULL THEN o.commit_sequence ELSE o.origin_commit_sequence END)
      FROM __SCHEMA__.wh_event_store o
      WHERE o.stream_id = NEW.stream_id AND o.supersede_key = NEW.supersede_key
        AND COALESCE(o.supersede_group, o.event_type) = COALESCE(NEW.supersede_group, NEW.event_type)
        AND o.origin_service_id IS NOT DISTINCT FROM NEW.origin_service_id
        AND o.event_id <> NEW.event_id
        AND __DIGEST_ELIGIBLE_V2__(o)
    ) x
    WHERE x.pos IS NOT NULL
    HAVING count(*) > 0;
  END IF;
  RETURN NULL;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_touch_sealed_epochs_on_update() IS
'Internal (#2572, #3236): the row trigger that records the sealed epochs an update of an event''s folded columns left and joined, and, for a keyed copy, the epochs its key''s other copies in its lane are counted in.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The trigger: every column the fold reads (_wh_read_epoch_buckets and _wh_is_slot_anchor; created_at only says whether a
-- range has settled, never what it counts). The condition skips what can change no sealed epoch: a first local position
-- (the stamp's, above every sealed epoch), and a change of flags, type or tenant on a row with no position and no slot.
-- The key's columns are compared whatever the row's position, since its key's other copies may be counted elsewhere.
DROP TRIGGER IF EXISTS wh_event_store_touches_sealed_epochs_update_trg ON __SCHEMA__.wh_event_store;
CREATE TRIGGER wh_event_store_touches_sealed_epochs_update_trg
  AFTER UPDATE OF origin_service_id, origin_commit_sequence, commit_sequence, supersede_slot_at, supersede_key,
                  supersede_group, supersede_slot_type, flags, event_type, scope, stream_id, version, event_id
  ON __SCHEMA__.wh_event_store
  FOR EACH ROW
  WHEN (OLD.origin_service_id IS DISTINCT FROM NEW.origin_service_id
        OR OLD.origin_commit_sequence IS DISTINCT FROM NEW.origin_commit_sequence
        OR (OLD.commit_sequence IS NOT NULL AND OLD.commit_sequence IS DISTINCT FROM NEW.commit_sequence)
        OR OLD.supersede_slot_at IS DISTINCT FROM NEW.supersede_slot_at
        OR OLD.event_id IS DISTINCT FROM NEW.event_id
        OR ((OLD.supersede_key IS NOT NULL OR NEW.supersede_key IS NOT NULL)
            AND (OLD.supersede_key IS DISTINCT FROM NEW.supersede_key
                 OR OLD.supersede_group IS DISTINCT FROM NEW.supersede_group
                 OR OLD.supersede_slot_type IS DISTINCT FROM NEW.supersede_slot_type
                 OR OLD.event_type IS DISTINCT FROM NEW.event_type
                 OR OLD.stream_id IS DISTINCT FROM NEW.stream_id
                 OR OLD.version IS DISTINCT FROM NEW.version))
        OR (COALESCE(OLD.commit_sequence, OLD.origin_commit_sequence, OLD.supersede_slot_at) IS NOT NULL
            AND (OLD.flags IS DISTINCT FROM NEW.flags
                 OR OLD.event_type IS DISTINCT FROM NEW.event_type
                 OR OLD.scope ->> 't' IS DISTINCT FROM NEW.scope ->> 't')))
  EXECUTE FUNCTION __SCHEMA__._wh_touch_sealed_epochs_on_update();
