-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1480_SealedEpochCommitRefoldNeverWaitsOnLock.sql
-- Date: 2026-12-18
-- Description: Commits writing into a sealed digest epoch never wait on pg_advisory_xact_lock (#3205).
--
--              _wh_refold_touched_epochs (592, #2572) called _wh_refold_epoch_if_drifted for every sealed epoch a
--              transaction touched, taking pg_advisory_xact_lock unconditionally inside the commit trigger. A burst of
--              concurrent batches (for example inbox drain batches writing audited events into a sealed epoch)
--              serialized on that advisory lock, each queuing a full-epoch fold behind the active holder and exceeding
--              lock_timeout (55P03).
--
--              1. wh_sealed_epoch_refold_queue (new): per-transaction deferred refold markers keyed by
--                 (origin_service_id, epoch_id, txid). Because txid is unique per transaction, concurrent commits
--                 never contend on a queue row lock.
--              2. _wh_refold_touched_epochs (updated): acquires pg_try_advisory_xact_lock at commit instead of waiting.
--                 When acquired, it removes any committed queue rows for that (lane, epoch) before reading the epoch
--                 fold and refolds if drifted. When held elsewhere, it inserts (lane, epoch, txid_current()) into
--                 wh_sealed_epoch_refold_queue and commits immediately with zero lock wait.
--              3. wh_refold_queued_sealed_epochs (new): drains distinct queued (origin_service_id, epoch_id) entries
--                 under pg_try_advisory_xact_lock, removing committed queue rows before reading the fold so concurrent
--                 commits that arrived after the snapshot keep their markers, refolding drifted epochs once, and
--                 bumping the origin generation when a local sealed epoch was rewritten.
--              4. wh_heal_queued_digest_epochs (updated): calls wh_refold_queued_sealed_epochs so every maintenance
--                 closure cycle drains contended commit refolds without affecting the one-off 593 heal budget.
--
-- Reversal: reversible (1480_SealedEpochCommitRefoldNeverWaitsOnLock.down.sql restores 592's
--           _wh_refold_touched_epochs and 593's wh_heal_queued_digest_epochs, and drops the new function and queue).
-- Dependencies: 592 (_wh_refold_epoch_if_drifted, _wh_refold_touched_epochs, _wh_digest_epoch_lock_key),
--               593 (wh_heal_queued_digest_epochs), 408 (_wh_bump_origin_generation)
-- Objects: wh_sealed_epoch_refold_queue, wh_refold_queued_sealed_epochs, _wh_refold_touched_epochs,
--          wh_heal_queued_digest_epochs
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_sealed_epoch_refold_queue (
  origin_service_id UUID        NOT NULL,
  epoch_id          BIGINT      NOT NULL,
  txid              BIGINT      NOT NULL DEFAULT txid_current(),
  queued_at         TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  PRIMARY KEY (origin_service_id, epoch_id, txid)
);

COMMENT ON TABLE __SCHEMA__.wh_sealed_epoch_refold_queue IS
  '1480 (#3205): sealed digest epochs touched by commits that saw the epoch advisory lock held elsewhere; drained once per epoch by wh_refold_queued_sealed_epochs.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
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

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_refold_touched_epochs');

-- 592's definition updated so commit never waits on pg_advisory_xact_lock: acquires with pg_try_advisory_xact_lock
-- when uncontended (clearing prior committed queue rows first), and records in wh_sealed_epoch_refold_queue when held.
-- <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:ADirectInsert_IntoASealedEpochOfAReceivedLane_RefoldsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AnEventMovedIntoASealedLocalEpoch_RefoldsIt_AndAdvancesTheOriginGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:ATouchedEpochTheFrontierFellBelow_IsLeftForClosureAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AnExplicitRefoldAfterTheChange_LeavesNothingForTheCommitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Concurrency.cs:ConcurrentBatches_IntoOneHeldSealedEpoch_NeverHitLockTimeout_AndDrainToExactFoldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Concurrency.cs:ConcurrentWrites_IntoOneHeldLocalSealedEpoch_QueueAndBumpOriginGenerationWhenDrainedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_refold_touched_epochs() RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_lanes    UUID[];
  v_epochs   BIGINT[];
  v_width    BIGINT;
  v_through  BIGINT;
  v_i        INTEGER;
  v_refolded INTEGER := 0;
  v_local    BOOLEAN := FALSE;
BEGIN
  WITH gone AS (
    DELETE FROM __SCHEMA__.wh_sealed_epoch_touches t
    WHERE t.txid = txid_current()
    RETURNING t.origin_service_id, t.epoch_id
  )
  SELECT array_agg(g.origin_service_id ORDER BY g.origin_service_id, g.epoch_id),
         array_agg(g.epoch_id ORDER BY g.origin_service_id, g.epoch_id)
  INTO v_lanes, v_epochs
  FROM gone g;

  IF v_lanes IS NULL THEN
    RETURN 0;
  END IF;

  FOR v_i IN 1 .. cardinality(v_lanes) LOOP
    SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_through
    FROM __SCHEMA__.wh_digest_epoch_frontiers f
    WHERE f.origin_service_id = v_lanes[v_i];
    CONTINUE WHEN v_width IS NULL OR v_epochs[v_i] > v_through;

    IF pg_try_advisory_xact_lock(__SCHEMA__._wh_digest_epoch_lock_key(v_lanes[v_i], v_epochs[v_i])) THEN
      DELETE FROM __SCHEMA__.wh_sealed_epoch_refold_queue q
      WHERE q.origin_service_id = v_lanes[v_i] AND q.epoch_id = v_epochs[v_i];

      IF __SCHEMA__._wh_refold_epoch_if_drifted(v_lanes[v_i], v_epochs[v_i], v_width, NOW()) THEN
        v_refolded := v_refolded + 1;
        v_local := v_local OR v_lanes[v_i] = __EMPTY_UUID__::uuid;
      END IF;
    ELSE
      INSERT INTO __SCHEMA__.wh_sealed_epoch_refold_queue (origin_service_id, epoch_id, txid)
      VALUES (v_lanes[v_i], v_epochs[v_i], txid_current())
      ON CONFLICT DO NOTHING;
    END IF;
  END LOOP;

  IF v_local THEN
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
  RETURN v_refolded;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_refold_touched_epochs() IS
  'Internal (#2572, #3205): refolds or queues the still-sealed epochs this transaction''s writes touched without blocking on pg_advisory_xact_lock at commit; bumps the origin generation once when a local epoch was rewritten.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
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
