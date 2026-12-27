-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1714_LapsedLeasesAreReleasedTableByTable.sql: restores each function as it stood before 1714, verbatim.

-- ---------------------------------------------------------------------------------------------
-- wh_release_lapsed_leases: restored from its last word before 1714 (1141), verbatim.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_release_lapsed_leases');

-- <docs>fundamentals/work-coordinator/claim-loop#the-safety-sweep</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:TheMaintenanceSweep_ReleasesALeaseExpiredPastTheGrace_WithTheLeaseExpiredStampAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:TheMaintenanceSweep_AFlipWhoseReleaseWasSkipped_IsRecoveredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:TheMaintenanceSweep_LeavesALeaseThatRanOutWithinTheGrace_OneStillRunning_AndOneInItsHoldersOwnPartitionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:TheMaintenanceSweep_InLegacyMode_ReleasesNothing_TheClaimsStillReadEveryLapsedLeaseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:ARowReleasedByTheSweep_IsClaimedWithTheAttemptsAndStampOfTheLapsedLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:TheSweep_RecordsThatItRan_EvenInLegacyModeAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:AStoreThatCommitsAfterAFlip_LeavesItsRowUnderTheOldOwner_UntilTheMaintainersSweepReStampsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:TheReStamp_ReadsOnlyRowsReceivedSinceTenMinutesBeforeTheFlipAwayFromTheirOwnerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_release_lapsed_leases(p_grace INTERVAL)
RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_cutoff TIMESTAMPTZ := clock_timestamp() - GREATEST(COALESCE(p_grace, INTERVAL '0'), INTERVAL '0');
  v_released INTEGER := 0;
  v_holder RECORD;
  v_flip RECORD;
BEGIN
  -- Map mode only: there the partition's owner alone may claim a row, so a lease left on a partition its holder does not
  -- own is one a release missed, and nobody else would ever take it once the claims stop reading other holders' lapsed
  -- leases. In legacy mode every claim still reads them, so the sweep leaves them to the claims.
  IF __SCHEMA__.wh_partition_ownership_by_map() THEN
    FOR v_holder IN
      WITH lapsed AS (
        SELECT o.instance_id AS holder, o.partition_number % 10000 AS partition_number
        FROM __SCHEMA__.wh_outbox o
        WHERE o.lease_expiry < v_cutoff AND o.instance_id IS NOT NULL
          AND o.processed_at IS NULL AND o.published_at IS NULL
        UNION
        SELECT s.instance_id, s.partition_number % 10000
        FROM __SCHEMA__.wh_inbox_state s
        WHERE s.lease_expiry < v_cutoff AND s.instance_id IS NOT NULL AND s.processed_at IS NULL
        UNION
        SELECT pe.instance_id, pe.partition_number % 10000
        FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.lease_expiry < v_cutoff AND pe.instance_id IS NOT NULL AND pe.processed_at IS NULL
      )
      -- A partition its holder no longer owns (or a row with no partition, which any claimer may take). A partition
      -- the holder owns, handing over or not, is left: the acknowledgement or the deadline sweep releases it.
      SELECT l.holder, array_agg(DISTINCT l.partition_number) AS partitions
      FROM lapsed l
      LEFT JOIN __SCHEMA__.wh_partition_ownership own ON own.partition_number = l.partition_number
      WHERE l.partition_number IS NULL OR own.owner_instance_id IS DISTINCT FROM l.holder
      GROUP BY l.holder
      ORDER BY l.holder
    LOOP
      -- The holder may have started these rows, so their attempts stand and a lapsed inbox lease is stamped.
      v_released := v_released + __SCHEMA__.wh_release_holder_leases(
        v_holder.holder, v_holder.partitions, FALSE, TRUE, v_cutoff, TRUE);
    END LOOP;

    -- 1141 (#2958): the intake-owner re-stamp. A store that read a partition's owner before a flip and committed after
    -- it wrote the old owner, which the flip could not see. For each instance that lost partitions within the last two
    -- graces, its rows received since ten minutes before that flip (a store's clock is the caller's) take their
    -- partition's owner, read from that instance's range of each intake lane. Any other stale owner the flips left is
    -- caught the same way after the next flip away from it.
    FOR v_flip IN
      SELECT f.old_owner_instance_id, f.flipped_at
      FROM __SCHEMA__.wh_partition_flips f
      WHERE f.flipped_at > clock_timestamp() - 2 * GREATEST(COALESCE(p_grace, INTERVAL '0'), INTERVAL '0')
      ORDER BY f.old_owner_instance_id
    LOOP
      -- Never waits: a row a claim holds is re-stamped on a later tick inside the two graces. A wait here, after the
      -- releases above took ledger rows, could close a cycle with a claim waiting on one of them; 100 ms is far below
      -- deadlock_timeout, so the re-stamp gives way first, rolled back alone in its subtransaction.
      BEGIN
        PERFORM set_config('lock_timeout', '100ms', true);
        PERFORM __SCHEMA__._wh_rewrite_intake_owner(v_flip.old_owner_instance_id, NULL, v_flip.flipped_at - INTERVAL '10 minutes');
      EXCEPTION WHEN lock_not_available OR deadlock_detected THEN
        RAISE NOTICE 'whizbang.intake_restamp_deferred=%', v_flip.old_owner_instance_id;
      END;
    END LOOP;
    DELETE FROM __SCHEMA__.wh_partition_flips f WHERE f.flipped_at < clock_timestamp() - INTERVAL '1 day';
  END IF;

  -- That a sweep ran, and the grace it ran with, whatever it found: a claim trusts the sweep only while this is fresh
  -- (wh_lapsed_lease_sweep_is_fresh). The maintenance path, never a hot one.
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES
    ('lapsed_lease_sweep_at', clock_timestamp()::text, 'string',
     '1140 (#2958): when the safety sweep (wh_release_lapsed_leases) last ran.', clock_timestamp(), 'wh_release_lapsed_leases'),
    ('lapsed_lease_sweep_grace_seconds', CEIL(EXTRACT(EPOCH FROM GREATEST(COALESCE(p_grace, INTERVAL '0'), INTERVAL '0')))::BIGINT::text, 'integer',
     '1140 (#2958): the grace the safety sweep last ran with: a lease that ran out longer ago than this is released.',
     clock_timestamp(), 'wh_release_lapsed_leases')
  ON CONFLICT (setting_key) DO UPDATE SET
    setting_value = EXCLUDED.setting_value,
    updated_at = EXCLUDED.updated_at,
    updated_by = EXCLUDED.updated_by;

  RETURN v_released;
END;
$$;
COMMENT ON FUNCTION __SCHEMA__.wh_release_lapsed_leases(INTERVAL) IS
  '1140 (#2958): the safety sweep. In map mode, releases through wh_release_holder_leases (attempts kept, lapsed inbox '
  'leases stamped, owners rung) every lease that ran out more than p_grace ago on a partition its holder does not own, '
  'or on a row with no partition; a holder''s lapsed lease on a partition it owns is left to its own renewal (462). '
  'Legacy mode releases nothing. Records that it ran in wh_settings (lapsed_lease_sweep_at, '
  'lapsed_lease_sweep_grace_seconds). Returns how many queue rows it released. The maintenance worker calls it on '
  'every tick of the maintainer, ahead of the idle gate, with the maintenance interval as the grace. 1141 (#2958): in map '
  'mode also re-stamps the intake owner of rows a store wrote under an instance whose partitions flipped away from it '
  'within the last two graces (received since ten minutes before the flip).';
