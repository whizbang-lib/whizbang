-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1505_TheSealedEpochRefoldQueueDrainsWhereverItFills.sql
-- Date: 2026-12-19
-- Description: The sealed-epoch refold queue (1480, #3205) is drained by its own statement on every maintenance tick,
--              whatever the integrity options and however busy the service is, and every drain reports what it did
--              (#3219).
--
--              1480 drained wh_sealed_epoch_refold_queue only from wh_heal_queued_digest_epochs, which the maintenance
--              cycle reaches only with sealing on and only once the housekeeping gate lets the cycle run: a host with
--              sealing off kept queuing refolds (the commit queues whenever a frontier exists) and never drained them,
--              and a busy host, the one whose contention fills the queue, deferred the drain. The drain's result was
--              discarded (PERFORM), so a queue that stopped draining was invisible.
--
--              1. wh_drain_sealed_epoch_refolds (new): drains up to p_max distinct queued (lane, epoch) entries, oldest
--                 first, each under a non-blocking pg_try_advisory_xact_lock as 1480's drain did (committed queue rows
--                 are removed before the fold is read, so a commit that queues after the snapshot keeps its marker),
--                 refolds the drifted ones once, and bumps the origin generation once when a local sealed epoch was
--                 rewritten. It returns the epochs it drained and refolded, the epochs still waiting, the age of the
--                 oldest waiting entry, and the waiting epochs queued longer ago than p_stale_after; that last count is
--                 recorded as the service's health fact sealed_epoch_refolds_undrained (wh_integrity_health_facts), so
--                 a queue that is not draining makes the integrity health report unhealthy. The fact is written when
--                 it is above zero or was recorded before (so it clears), never on a store that never queued.
--              2. wh_heal_queued_digest_epochs (updated): 593's definition whole again; the drain is no longer hidden
--                 inside the heal, so it is one statement whose result is read.
--              3. wh_refold_queued_sealed_epochs (dropped): its one caller was the heal; the drain above replaces it.
--
--              Rolling deploys: an older release's maintenance cycle calls wh_heal_queued_digest_epochs, which keeps its
--              signature and still heals; it no longer drains the refold queue, which every instance of this release
--              drains on every tick, ahead of the maintainer check. No commit-time object changes: the commit still
--              never waits on the epoch lock and writes nothing new.
--
-- Reversal: reversible (1505_TheSealedEpochRefoldQueueDrainsWhereverItFills.down.sql drains the whole queue under a
--           table lock and blocking epoch locks before it restores 1480's heal and drain, so 1480's reverse, which
--           drops the queue, finds it empty and no refold queued meanwhile)
-- Dependencies: 1480 (wh_sealed_epoch_refold_queue, wh_refold_queued_sealed_epochs, wh_heal_queued_digest_epochs),
--               592 (_wh_refold_epoch_if_drifted, _wh_digest_epoch_lock_key), 408 (_wh_bump_origin_generation),
--               1420 (wh_integrity_health_facts, wh_integrity_record_health_fact)
-- Objects: wh_drain_sealed_epoch_refolds, wh_heal_queued_digest_epochs, wh_refold_queued_sealed_epochs,
--          wh_sealed_epoch_refold_queue
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

COMMENT ON TABLE __SCHEMA__.wh_sealed_epoch_refold_queue IS
  '1480 (#3205), 1505 (#3219): sealed digest epochs touched by commits that saw the epoch advisory lock held elsewhere; drained once per epoch, oldest first, by wh_drain_sealed_epoch_refolds on every maintenance tick.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_drain_sealed_epoch_refolds');

-- Drains up to p_max distinct queued (lane, epoch) entries, oldest first, under non-blocking epoch locks; refolds the
-- drifted ones once; bumps the origin generation once for a rewritten local epoch; reports what it drained and what
-- still waits, and records the waiting epochs older than p_stale_after as the sealed_epoch_refolds_undrained fact.
-- <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Drain.cs:TheDrain_RefoldsAQueuedReceivedEpoch_AndReportsWhatItDrainedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Drain.cs:TheDrain_TakesTheOldestEpochsFirst_WithinItsBudget_AndReportsWhatStillWaitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Drain.cs:TheDrain_LeavesAnEpochLockedElsewhere_QueuedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Drain.cs:TheDrain_DropsAQueuedEpochItsLaneNoLongerSealsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Drain.cs:AQueueThatIsNotDraining_IsAnUnhealthyHealthFact_ThatClearsOnceDrainedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Drain.cs:AnEmptyQueue_RecordsNoFactAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Concurrency.cs:ConcurrentWrites_IntoOneHeldLocalSealedEpoch_QueueAndBumpOriginGenerationWhenDrainedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_drain_sealed_epoch_refolds(
  p_max         INTEGER,
  p_stale_after INTERVAL
) RETURNS TABLE(epochs_drained INTEGER, epochs_refolded INTEGER, epochs_waiting BIGINT,
                oldest_age_seconds DOUBLE PRECISION, epochs_undrained BIGINT)
LANGUAGE plpgsql
AS $$
DECLARE
  v_lane      UUID;
  v_epoch     BIGINT;
  v_width     BIGINT;
  v_through   BIGINT;
  v_drained   INTEGER := 0;
  v_refolded  INTEGER := 0;
  v_local     BOOLEAN := FALSE;
  v_waiting   BIGINT;
  v_oldest    TIMESTAMPTZ;
  v_undrained BIGINT;
BEGIN
  -- Oldest first, so an epoch over the budget is drained on a later tick instead of waiting behind newer ones forever.
  FOR v_lane, v_epoch IN
    SELECT q.origin_service_id, q.epoch_id
    FROM __SCHEMA__.wh_sealed_epoch_refold_queue q
    GROUP BY q.origin_service_id, q.epoch_id
    ORDER BY MIN(q.queued_at), q.origin_service_id, q.epoch_id
    LIMIT GREATEST(COALESCE(p_max, 0), 0)
  LOOP
    -- Leave the queue rows intact if another transaction is refolding this epoch right now.
    CONTINUE WHEN NOT pg_try_advisory_xact_lock(__SCHEMA__._wh_digest_epoch_lock_key(v_lane, v_epoch));

    -- Delete committed queue rows BEFORE reading the fold: a commit whose queue insert commits after this snapshot
    -- remains in the table for the next pass.
    DELETE FROM __SCHEMA__.wh_sealed_epoch_refold_queue q
    WHERE q.origin_service_id = v_lane AND q.epoch_id = v_epoch;
    v_drained := v_drained + 1;

    SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_through
    FROM __SCHEMA__.wh_digest_epoch_frontiers f
    WHERE f.origin_service_id = v_lane;
    CONTINUE WHEN v_width IS NULL OR v_epoch > v_through;

    IF __SCHEMA__._wh_refold_epoch_if_drifted(v_lane, v_epoch, v_width, NOW()) THEN
      v_refolded := v_refolded + 1;
      v_local := v_local OR v_lane = __EMPTY_UUID__::uuid;
    END IF;
  END LOOP;

  IF v_local THEN
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;

  SELECT count(*), MIN(w.first_at), count(*) FILTER (WHERE w.first_at < NOW() - p_stale_after)
  INTO v_waiting, v_oldest, v_undrained
  FROM (
    SELECT MIN(q.queued_at) AS first_at
    FROM __SCHEMA__.wh_sealed_epoch_refold_queue q
    GROUP BY q.origin_service_id, q.epoch_id
  ) w;

  -- The health fact: written when there is something to state, or to clear what was stated before.
  IF v_undrained > 0 OR EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_integrity_health_facts f
    WHERE f.origin_service_id = __EMPTY_UUID__::uuid AND f.fact = 'sealed_epoch_refolds_undrained'
  ) THEN
    PERFORM __SCHEMA__.wh_integrity_record_health_fact(
      __EMPTY_UUID__::uuid, 'sealed_epoch_refolds_undrained', v_undrained, NOW());
  END IF;

  RETURN QUERY SELECT v_drained, v_refolded, v_waiting,
    CASE WHEN v_oldest IS NOT NULL THEN GREATEST(0, EXTRACT(EPOCH FROM (NOW() - v_oldest)))::DOUBLE PRECISION END,
    v_undrained;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_drain_sealed_epoch_refolds(INTEGER, INTERVAL) IS
  '1505 (#3219): drains up to p_max queued sealed digest epochs, oldest first, under non-blocking epoch locks, refolding the drifted ones once and bumping the origin generation for a rewritten local epoch; returns the epochs drained, refolded and still waiting, the oldest wait in seconds, and the waiting epochs older than p_stale_after, which it records as the service health fact sealed_epoch_refolds_undrained.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_heal_queued_digest_epochs');

-- 593's definition whole: the refold queue is drained by wh_drain_sealed_epoch_refolds in its own statement.
-- <docs>resilience/stream-integrity#healing-epochs-that-drifted</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:TheHeal_RefoldsADriftedEpoch_LeavesAnUndriftedOne_AndDrainsTheQueueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:TheHeal_TakesTheLowestEpochsFirst_WithinItsBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:TheHeal_DropsAQueuedEpochItsLaneNoLongerSealsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Drain.cs:TheHeal_LeavesTheRefoldQueue_ToItsOwnDrainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_heal_queued_digest_epochs(p_now TIMESTAMPTZ, p_max INTEGER)
RETURNS TABLE(epochs_checked INTEGER, epochs_refolded INTEGER)
LANGUAGE plpgsql
AS $$
DECLARE
  r RECORD;
  v_checked INTEGER := 0;
  v_refolded INTEGER := 0;
BEGIN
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
  '593 (#2572), 1505 (#3219): re-checks at most p_max queued sealed received epochs, lowest first, refolding each whose fold differs from the store (under its lock); drops an epoch its lane no longer seals. Returns the epochs checked and refolded. The commit-time refold queue is drained by wh_drain_sealed_epoch_refolds.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- 1480's drain had one caller, the heal above; wh_drain_sealed_epoch_refolds replaces it.
SELECT __SCHEMA__.drop_all_overloads('wh_refold_queued_sealed_epochs');
