-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1620_EveryChangeToWhatAnEpochFoldsRefoldsIt.sql (#3236): restores 662's
-- _wh_touch_sealed_epochs_on_update and 592's update trigger, which fires only when an event's origin or origin position
-- changes. Epochs refolded meanwhile stay refolded, which is correct.
-- Objects: _wh_touch_sealed_epochs_on_update, wh_event_store_touches_sealed_epochs_update_trg

-- <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AReattribution_MovingAPositionedEventBetweenLanes_RefoldsTheSealedEpochsOfBothAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:APositionWrittenByAnUpdate_IntoASealedEpoch_RefoldsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AnEventMovedIntoASealedLocalEpoch_RefoldsIt_AndAdvancesTheOriginGenerationAsync</tests>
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
  RETURN NULL;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_touch_sealed_epochs_on_update() IS
'Internal (#2572): the row trigger that records the sealed epochs a change of an event''s origin or origin position left and joined.';

DROP TRIGGER IF EXISTS wh_event_store_touches_sealed_epochs_update_trg ON __SCHEMA__.wh_event_store;
CREATE TRIGGER wh_event_store_touches_sealed_epochs_update_trg
  AFTER UPDATE OF origin_service_id, origin_commit_sequence ON __SCHEMA__.wh_event_store
  FOR EACH ROW
  WHEN (OLD.origin_service_id IS DISTINCT FROM NEW.origin_service_id
        OR OLD.origin_commit_sequence IS DISTINCT FROM NEW.origin_commit_sequence)
  EXECUTE FUNCTION __SCHEMA__._wh_touch_sealed_epochs_on_update();
