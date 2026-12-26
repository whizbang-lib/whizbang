-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1714_LapsedLeasesAreReleasedTableByTable.sql
-- Date: 2026-12-26
-- Description: The safety sweep releases lapsed leases table by table, each table's rows in one pass in the table's one order
--              (#3108).
--
--              wh_release_lapsed_leases released one holder at a time in one transaction: holder A's outbox, inbox,
--              perspective and ledger rows, then holder B's outbox rows, and so on. From the second holder on it asked for
--              rows out of the tables' order, and for outbox rows out of the outbox's own, while it held the first one's. A
--              completion waiting on one of those could close a cycle.
--
--                wh_release_lapsed_leases  copied from its last word (1141), with the delta: one statement a table over
--                                       every holder's lapsed rows, each locked in the table's order first (172, 1710),
--                                       written as wh_release_holder_leases writes them; then the ledger and the ring. The
--                                       re-stamp no longer needs its lock timeout: the rewrite never waits (1713). It also
--                                       runs one batch of a flip's unfinished rewrite.
--
--              Same rows released, same stamps, same doorbells. It runs once per maintenance interval, in map mode only.
--
--              Cost: one statement for each table instead of one for each holder and table, plus the read that listed the
--              holders.
--
-- Reversal: reversible (the down file restores 1141's definition verbatim)
-- Dependencies: 1141 (wh_release_lapsed_leases), 1140 (wh_release_holder_leases, whose writes it matches), 1713
--               (_wh_rewrite_intake_owner, wh_finish_intake_rewrites)
-- Objects: wh_release_lapsed_leases
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_release_lapsed_leases: copied from its last word (1141), with the 1714 delta: every holder's rows table by
-- table, each table's locked in one pass in its one order.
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LapsedLeaseReleaseLockOrderSqlTests.cs:TheSweep_LocksEachTableOnce_InItsOrder_WhoeverHeldTheRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LapsedLeaseReleaseLockOrderSqlTests.cs:TheSweep_WaitingOnTheFirstOutboxRow_HoldsNoOtherRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LapsedLeaseReleaseLockOrderSqlTests.cs:TheSweep_RingsEachOwnerOfAReleasedPartition_NeverTheHolderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_release_lapsed_leases(p_grace INTERVAL)
RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_cutoff TIMESTAMPTZ := clock_timestamp() - GREATEST(COALESCE(p_grace, INTERVAL '0'), INTERVAL '0');
  v_now TIMESTAMPTZ := NOW();
  v_released INTEGER := 0;
  v_count INTEGER;
  v_flip RECORD;
  -- 1714 (#3108): the (holder, partition) pairs released, for the ledger and the ring.
  v_holders UUID[] := ARRAY[]::UUID[];
  v_partitions INTEGER[] := ARRAY[]::INTEGER[];
  v_some_holders UUID[];
  v_some_partitions INTEGER[];
BEGIN
  -- Map mode only: there the partition's owner alone may claim a row, so a lease left on a partition its holder does not
  -- own is one a release missed, and nobody else would ever take it once the claims stop reading other holders' lapsed
  -- leases. In legacy mode every claim still reads them, so the sweep leaves them to the claims.
  IF __SCHEMA__.wh_partition_ownership_by_map() THEN
    -- 1714 (#3108): every holder's rows table by table, each table's in one pass in its one order (172, 1710). They were
    -- released holder by holder (wh_release_holder_leases), so the second holder's outbox rows were asked for with the
    -- first one's inbox, perspective and ledger rows held, and with outbox rows held that sort after them: a completion
    -- waiting on one of those closed a cycle.
    --
    -- Released: a lease that ran out before the cutoff on a partition its holder no longer owns, or on a row with no
    -- partition, which any claimer may take. A partition the holder owns, handing over or not, is left: the
    -- acknowledgement or the deadline sweep releases it. The rows are written as wh_release_holder_leases writes them for a
    -- holder that may have started them: the attempts stand, and a lapsed inbox lease is stamped (740).
    WITH locked AS MATERIALIZED (
      SELECT l.message_id, l.instance_id AS holder
      FROM __SCHEMA__.wh_outbox l
      WHERE l.lease_expiry < v_cutoff AND l.instance_id IS NOT NULL
        AND l.processed_at IS NULL AND l.published_at IS NULL
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_partition_ownership own
          WHERE own.partition_number = l.partition_number % 10000 AND own.owner_instance_id = l.instance_id)
      ORDER BY l.stream_id, l.created_at, l.message_id
      FOR UPDATE OF l
    ),
    released AS (
      UPDATE __SCHEMA__.wh_outbox o
      SET instance_id = NULL,
          lease_expiry = NULL
      FROM locked k
      WHERE o.message_id = k.message_id
      RETURNING k.holder, o.partition_number % 10000 AS partition_number
    ),
    pairs AS (SELECT r.holder, r.partition_number, count(*) AS released_rows FROM released r GROUP BY 1, 2)
    SELECT COALESCE(SUM(p.released_rows), 0), COALESCE(array_agg(p.holder), '{}'), COALESCE(array_agg(p.partition_number), '{}')
      INTO v_count, v_some_holders, v_some_partitions
    FROM pairs p;
    v_released := v_released + v_count;
    v_holders := v_holders || v_some_holders;
    v_partitions := v_partitions || v_some_partitions;

    WITH locked AS MATERIALIZED (
      SELECT l.message_id, l.instance_id AS holder
      FROM __SCHEMA__.wh_inbox_state l
      WHERE l.lease_expiry < v_cutoff AND l.instance_id IS NOT NULL AND l.processed_at IS NULL
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_partition_ownership own
          WHERE own.partition_number = l.partition_number % 10000 AND own.owner_instance_id = l.instance_id)
      ORDER BY l.message_id
      FOR UPDATE OF l
    ),
    released AS (
      UPDATE __SCHEMA__.wh_inbox_state s
      SET -- 740's stamp, word for word, as wh_release_holder_leases writes it: the attempt this lease belonged to ended
          -- without a reported outcome. Guarded on error IS NULL so a recorded failure is never papered over.
          failure_reason = CASE
            WHEN s.lease_expiry < v_now AND s.error IS NULL
            THEN 6  -- MessageFailureReason.LeaseExpired
            ELSE s.failure_reason
          END,
          error = CASE
            WHEN s.lease_expiry < v_now AND s.error IS NULL
            THEN 'Attempt ' || s.attempts || ' ended without a reported outcome: lease held by instance '
                 || s.instance_id::text || ' expired at ' || s.lease_expiry::text
                 || ' (process terminated mid-dispatch, or the handler outran its lease). '
                 || 'No dispatch failure was recorded for that attempt.'
            ELSE s.error
          END,
          instance_id = NULL,
          lease_expiry = NULL
      FROM locked k
      WHERE s.message_id = k.message_id
      RETURNING k.holder, s.partition_number % 10000 AS partition_number
    ),
    pairs AS (SELECT r.holder, r.partition_number, count(*) AS released_rows FROM released r GROUP BY 1, 2)
    SELECT COALESCE(SUM(p.released_rows), 0), COALESCE(array_agg(p.holder), '{}'), COALESCE(array_agg(p.partition_number), '{}')
      INTO v_count, v_some_holders, v_some_partitions
    FROM pairs p;
    v_released := v_released + v_count;
    v_holders := v_holders || v_some_holders;
    v_partitions := v_partitions || v_some_partitions;

    WITH locked AS MATERIALIZED (
      SELECT l.event_work_id, l.instance_id AS holder
      FROM __SCHEMA__.wh_perspective_events l
      WHERE l.lease_expiry < v_cutoff AND l.instance_id IS NOT NULL AND l.processed_at IS NULL
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_partition_ownership own
          WHERE own.partition_number = l.partition_number % 10000 AND own.owner_instance_id = l.instance_id)
      ORDER BY l.stream_id, l.perspective_name, l.event_id
      FOR UPDATE OF l
    ),
    released AS (
      UPDATE __SCHEMA__.wh_perspective_events pe
      SET instance_id = NULL,
          lease_expiry = NULL
      FROM locked k
      WHERE pe.event_work_id = k.event_work_id
      RETURNING k.holder, pe.partition_number % 10000 AS partition_number
    ),
    pairs AS (SELECT r.holder, r.partition_number, count(*) AS released_rows FROM released r GROUP BY 1, 2)
    SELECT COALESCE(SUM(p.released_rows), 0), COALESCE(array_agg(p.holder), '{}'), COALESCE(array_agg(p.partition_number), '{}')
      INTO v_count, v_some_holders, v_some_partitions
    FROM pairs p;
    v_released := v_released + v_count;
    v_holders := v_holders || v_some_holders;
    v_partitions := v_partitions || v_some_partitions;

    -- Then the ledger, in stream_id order (172): the lapsed stream leases of the holders released above, in the partitions
    -- they were released in.
    WITH locked AS MATERIALIZED (
      SELECT a.stream_id
      FROM __SCHEMA__.wh_active_streams a
      WHERE a.assigned_instance_id = ANY(v_holders)
        AND a.lease_expiry < v_cutoff
        AND EXISTS (
          SELECT 1 FROM unnest(v_holders, v_partitions) AS p(holder, partition_number)
          WHERE p.holder = a.assigned_instance_id AND p.partition_number IS NOT DISTINCT FROM a.partition_number % 10000)
      ORDER BY a.stream_id
      FOR UPDATE OF a
    )
    UPDATE __SCHEMA__.wh_active_streams ast
    SET assigned_instance_id = NULL,
        lease_expiry = NULL
    WHERE ast.stream_id = ANY(ARRAY(SELECT l.stream_id FROM locked l));

    -- One lossy wake per live instance that may now claim what was released (#2958), as wh_release_holder_leases rings it:
    -- the owner of each released partition, never for what the owner itself held.
    PERFORM __SCHEMA__._queue_doorbell('wh_work_i_' || t.target::text, 'orphan')
    FROM (
      SELECT DISTINCT own.owner_instance_id AS target
      FROM unnest(v_holders, v_partitions) AS p(holder, partition_number)
      JOIN __SCHEMA__.wh_partition_ownership own ON own.partition_number = p.partition_number
      WHERE own.owner_instance_id <> p.holder
        AND own.owner_instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
    ) t
    ORDER BY t.target;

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
      -- 1713 (#3004): the rewrite never waits, so it closes no cycle with a claim waiting on a row released above; a row
      -- another session holds is re-stamped on a later tick inside the two graces.
      PERFORM __SCHEMA__._wh_rewrite_intake_owner(v_flip.old_owner_instance_id, NULL, v_flip.flipped_at - INTERVAL '10 minutes');
    END LOOP;
    -- 1713 (#3004): a flip whose rewrite was not finished (its process died, or it runs an older build) is finished here, a
    -- batch a tick; the coordinator goes on with the rest right after, each batch a transaction of its own.
    PERFORM __SCHEMA__.wh_finish_intake_rewrites();
    DELETE FROM __SCHEMA__.wh_partition_flips f
    WHERE f.flipped_at < clock_timestamp() - INTERVAL '1 day' AND NOT f.rewrite_pending;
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
  '1714 (#3108): releases every lapsed holder''s rows table by table, each table''s rows locked in one pass in the table''s one order. '
  '1140 (#2958): the safety sweep. In map mode, releases through wh_release_holder_leases (attempts kept, lapsed inbox '
  'leases stamped, owners rung) every lease that ran out more than p_grace ago on a partition its holder does not own, '
  'or on a row with no partition; a holder''s lapsed lease on a partition it owns is left to its own renewal (462). '
  'Legacy mode releases nothing. Records that it ran in wh_settings (lapsed_lease_sweep_at, '
  'lapsed_lease_sweep_grace_seconds). Returns how many queue rows it released. The maintenance worker calls it on '
  'every tick of the maintainer, ahead of the idle gate, with the maintenance interval as the grace. 1141 (#2958): in map '
  'mode also re-stamps the intake owner of rows a store wrote under an instance whose partitions flipped away from it '
  'within the last two graces (received since ten minutes before the flip).';
