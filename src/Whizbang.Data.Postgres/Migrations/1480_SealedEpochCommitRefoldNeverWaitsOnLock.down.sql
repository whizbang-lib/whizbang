-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1480_SealedEpochCommitRefoldNeverWaitsOnLock.sql (#3205): restores 592's
-- _wh_refold_touched_epochs and 593's wh_heal_queued_digest_epochs, and drops wh_refold_queued_sealed_epochs
-- and wh_sealed_epoch_refold_queue.
-- Objects: wh_heal_queued_digest_epochs, _wh_refold_touched_epochs, wh_refold_queued_sealed_epochs,
--          wh_sealed_epoch_refold_queue

SELECT __SCHEMA__.drop_all_overloads('wh_heal_queued_digest_epochs');

-- 593's definition restored verbatim.
-- <docs>resilience/stream-integrity#healing-epochs-that-drifted</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:TheHeal_RefoldsADriftedEpoch_LeavesAnUndriftedOne_AndDrainsTheQueueAsync</tests>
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
  '593 (#2572): re-checks at most p_max queued sealed received epochs, lowest first, refolding each whose fold differs from the store (under its lock); drops an epoch its lane no longer seals. Returns the epochs checked and refolded.';

SELECT __SCHEMA__.drop_all_overloads('_wh_refold_touched_epochs');

-- 592's definition restored verbatim.
-- <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:ADirectInsert_IntoASealedEpochOfAReceivedLane_RefoldsItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_refold_touched_epochs() RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_lanes  UUID[];
  v_epochs BIGINT[];
  v_width  BIGINT;
  v_through BIGINT;
  v_i      INTEGER;
  v_refolded INTEGER := 0;
  v_local  BOOLEAN := FALSE;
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

    IF __SCHEMA__._wh_refold_epoch_if_drifted(v_lanes[v_i], v_epochs[v_i], v_width, NOW()) THEN
      v_refolded := v_refolded + 1;
      v_local := v_local OR v_lanes[v_i] = __EMPTY_UUID__::uuid;
    END IF;
  END LOOP;

  IF v_local THEN
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
  RETURN v_refolded;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_refold_touched_epochs() IS
  'Internal (#2572): refolds, once each and in (lane, epoch) order, the still-sealed epochs this transaction''s writes touched whose folds no longer match the store, and bumps the origin generation once when a local epoch was rewritten. Runs at commit; returns the epochs rewritten.';

SELECT __SCHEMA__.drop_all_overloads('wh_refold_queued_sealed_epochs');
DROP TABLE IF EXISTS __SCHEMA__.wh_sealed_epoch_refold_queue;
