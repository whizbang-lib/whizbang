-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1505_TheSealedEpochRefoldQueueDrainsWhereverItFills.sql (#3219): drains the whole sealed-epoch refold
-- queue, then restores 1480's wh_refold_queued_sealed_epochs and wh_heal_queued_digest_epochs and drops
-- wh_drain_sealed_epoch_refolds.
--
-- The drain comes first, and is complete, because the reverse of 1480 (which cannot be changed) drops the queue without
-- draining it: a schema rollback runs every reverse newest first in one transaction, so this one runs before it. The
-- table lock keeps any commit from queuing a refold until the rollback commits (by then 1480's reverse has restored the
-- refold that waits for the lock at commit); a commit that already holds an epoch's lock and waits on the table is a
-- deadlock PostgreSQL breaks by aborting one side, never a refold lost. Each queued epoch is refolded under its lock,
-- waited for, and the origin generation moves once if a local sealed epoch was rewritten.
-- Objects: wh_sealed_epoch_refold_queue, wh_drain_sealed_epoch_refolds, wh_refold_queued_sealed_epochs,
--          wh_heal_queued_digest_epochs

LOCK TABLE __SCHEMA__.wh_sealed_epoch_refold_queue IN EXCLUSIVE MODE;

DO $$
DECLARE
  r       RECORD;
  v_local BOOLEAN := FALSE;
BEGIN
  FOR r IN
    SELECT DISTINCT q.origin_service_id AS lane, q.epoch_id AS epoch, f.epoch_width AS width,
           f.closed_through_epoch AS through
    FROM __SCHEMA__.wh_sealed_epoch_refold_queue q
    LEFT JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = q.origin_service_id
    ORDER BY 1, 2
  LOOP
    CONTINUE WHEN r.width IS NULL OR r.epoch > r.through;
    IF __SCHEMA__._wh_refold_epoch_if_drifted(r.lane, r.epoch, r.width, NOW()) THEN
      v_local := v_local OR r.lane = __EMPTY_UUID__::uuid;
    END IF;
  END LOOP;
  DELETE FROM __SCHEMA__.wh_sealed_epoch_refold_queue;
  IF v_local THEN
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
END;
$$;

COMMENT ON TABLE __SCHEMA__.wh_sealed_epoch_refold_queue IS
  '1480 (#3205): sealed digest epochs touched by commits that saw the epoch advisory lock held elsewhere; drained once per epoch by wh_refold_queued_sealed_epochs.';

SELECT __SCHEMA__.drop_all_overloads('wh_drain_sealed_epoch_refolds');

-- 1480's definition restored verbatim.
SELECT __SCHEMA__.drop_all_overloads('wh_refold_queued_sealed_epochs');

-- Drains distinct (origin_service_id, epoch_id) entries from wh_sealed_epoch_refold_queue up to p_max, taking
-- pg_try_advisory_xact_lock per epoch and clearing committed queue rows before reading the fold so zero drift is
-- missed; bumps the origin generation once if any local sealed epoch was rewritten.
-- <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Concurrency.cs:ConcurrentBatches_IntoOneHeldSealedEpoch_NeverHitLockTimeout_AndDrainToExactFoldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Concurrency.cs:ConcurrentWrites_IntoOneHeldLocalSealedEpoch_QueueAndBumpOriginGenerationWhenDrainedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_refold_queued_sealed_epochs(
  p_now TIMESTAMPTZ,
  p_max INTEGER DEFAULT 64
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_lane     UUID;
  v_epoch    BIGINT;
  v_width    BIGINT;
  v_through  BIGINT;
  v_refolded INTEGER := 0;
  v_local    BOOLEAN := FALSE;
BEGIN
  FOR v_lane, v_epoch IN
    SELECT DISTINCT q.origin_service_id, q.epoch_id
    FROM __SCHEMA__.wh_sealed_epoch_refold_queue q
    ORDER BY q.origin_service_id, q.epoch_id
    LIMIT GREATEST(COALESCE(p_max, 64), 0)
  LOOP
    -- Leave the queue rows intact if another transaction is actively refolding this epoch right now.
    CONTINUE WHEN NOT pg_try_advisory_xact_lock(__SCHEMA__._wh_digest_epoch_lock_key(v_lane, v_epoch));

    -- Delete committed queue rows BEFORE reading _wh_epoch_buckets: any concurrent commit whose
    -- queue insert commits after this snapshot remains in the table for the next pass.
    DELETE FROM __SCHEMA__.wh_sealed_epoch_refold_queue q
    WHERE q.origin_service_id = v_lane AND q.epoch_id = v_epoch;

    SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_through
    FROM __SCHEMA__.wh_digest_epoch_frontiers f
    WHERE f.origin_service_id = v_lane;
    CONTINUE WHEN v_width IS NULL OR v_epoch > v_through;

    IF __SCHEMA__._wh_refold_epoch_if_drifted(v_lane, v_epoch, v_width, p_now) THEN
      v_refolded := v_refolded + 1;
      v_local := v_local OR v_lane = __EMPTY_UUID__::uuid;
    END IF;
  END LOOP;

  IF v_local THEN
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
  RETURN v_refolded;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_refold_queued_sealed_epochs(TIMESTAMPTZ, INTEGER) IS
  '1480 (#3205): refolds queued sealed digest epochs under non-blocking pg_try_advisory_xact_lock, once per distinct epoch, bumping the origin generation when a local sealed epoch was rewritten.';

-- 1480's definition restored verbatim.
SELECT __SCHEMA__.drop_all_overloads('wh_heal_queued_digest_epochs');

-- 593's definition whole, plus draining wh_sealed_epoch_refold_queue via wh_refold_queued_sealed_epochs.
-- <docs>resilience/stream-integrity#healing-epochs-that-drifted</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:TheHeal_RefoldsADriftedEpoch_LeavesAnUndriftedOne_AndDrainsTheQueueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:TheHeal_TakesTheLowestEpochsFirst_WithinItsBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:TheHeal_DropsAQueuedEpochItsLaneNoLongerSealsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Concurrency.cs:ConcurrentBatches_IntoOneHeldSealedEpoch_NeverHitLockTimeout_AndDrainToExactFoldAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_heal_queued_digest_epochs(p_now TIMESTAMPTZ, p_max INTEGER)
RETURNS TABLE(epochs_checked INTEGER, epochs_refolded INTEGER)
LANGUAGE plpgsql
AS $$
DECLARE
  r RECORD;
  v_checked INTEGER := 0;
  v_refolded INTEGER := 0;
BEGIN
  -- 1480 (#3205): drain contended commit-time refolds queued in wh_sealed_epoch_refold_queue.
  PERFORM __SCHEMA__.wh_refold_queued_sealed_epochs(p_now, 64);

  FOR r IN
    WITH taken AS (
      SELECT q.epoch_id, q.origin_service_id
      FROM __SCHEMA__.wh_digest_epoch_heal_queue q
      ORDER BY q.epoch_id, q.origin_service_id
      LIMIT GREATEST(p_max, 0)
      FOR UPDATE SKIP LOCKED
    ),
    gone AS (
      DELETE FROM __SCHEMA__.wh_digest_epoch_heal_queue q
      USING taken t
      WHERE q.epoch_id = t.epoch_id AND q.origin_service_id = t.origin_service_id
      RETURNING q.epoch_id, q.origin_service_id
    )
    SELECT g.origin_service_id AS lane, g.epoch_id AS epoch, f.epoch_width AS width
    FROM gone g
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = g.origin_service_id
    WHERE g.epoch_id <= f.closed_through_epoch
    ORDER BY g.origin_service_id, g.epoch_id
  LOOP
    v_checked := v_checked + 1;
    IF __SCHEMA__._wh_refold_epoch_if_drifted(r.lane, r.epoch, r.width, p_now) THEN
      v_refolded := v_refolded + 1;
    END IF;
  END LOOP;

  IF v_refolded > 0 THEN
    INSERT INTO __SCHEMA__.wh_settings AS s (setting_key, setting_value, value_type, description)
    VALUES ('integrity_epoch_heal_refolded', v_refolded::text, 'integer',
            '593 (#2572): sealed received epochs the one-off re-check found drifted and refolded.')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = ((s.setting_value)::bigint + v_refolded)::text;
  END IF;

  RETURN QUERY SELECT v_checked, v_refolded;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_heal_queued_digest_epochs(TIMESTAMPTZ, INTEGER) IS
  '593 (#2572), 1480 (#3205): drains any deferred commit-time refolds from wh_sealed_epoch_refold_queue, then re-checks at most p_max queued sealed received epochs from wh_digest_epoch_heal_queue, lowest first.';
