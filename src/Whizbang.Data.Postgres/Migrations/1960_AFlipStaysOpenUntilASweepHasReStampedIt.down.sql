-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1960_AFlipStaysOpenUntilASweepHasReStampedIt.sql: restores each function as it stood before 1960, verbatim. A row stranded
-- meanwhile stays stranded, as before.

-- ---------------------------------------------------------------------------------------------
-- wh_release_lapsed_leases: restored from its last word before 1960 (1714), verbatim.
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

SELECT __SCHEMA__.drop_all_overloads('_wh_stranded_intake_owners');

-- ---------------------------------------------------------------------------------------------
-- wh_finish_intake_rewrites: restored from its last word before 1960 (1713), verbatim.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:Ack_ARowAnotherSessionHolds_IsPassedOverWithoutWaiting_AndRewrittenAfterwardsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:Ack_OfMoreRowsThanABatch_RewritesABatch_AndTheRestFollowsInBatchesOfItsOwnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:AFlipLeftUnfinished_IsFinishedByTheSafetySweep_ThroughTheCoordinatorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_finish_intake_rewrites() RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_flip RECORD;
  v_result RECORD;
BEGIN
  -- Two callers never do one flip's rewrite at once: the second passes over it. The rewrite waits for no row either, so
  -- this function holds nothing while it waits for anything.
  FOR v_flip IN
    SELECT f.old_owner_instance_id
    FROM __SCHEMA__.wh_partition_flips f
    WHERE f.rewrite_pending
    ORDER BY f.old_owner_instance_id
    FOR UPDATE OF f SKIP LOCKED
  LOOP
    SELECT r.rewritten, r.complete INTO v_result
    FROM __SCHEMA__._wh_rewrite_intake_owner(v_flip.old_owner_instance_id, NULL, NULL, __SCHEMA__._wh_bulk_batch_rows()) r;
    IF v_result.complete THEN
      UPDATE __SCHEMA__.wh_partition_flips f SET rewrite_pending = FALSE
      WHERE f.old_owner_instance_id = v_flip.old_owner_instance_id;
    END IF;
    IF v_result.rewritten > 0 THEN
      RETURN v_result.rewritten;
    END IF;
  END LOOP;
  RETURN 0;
END;
$$;
COMMENT ON FUNCTION __SCHEMA__.wh_finish_intake_rewrites() IS
  '1713 (#3004): goes on with the intake-owner rewrite of the flips that did not finish theirs, one batch '
  '(_wh_bulk_batch_rows) a call, and returns how many rows it rewrote. The caller calls it, each time in a transaction of '
  'its own, until it returns 0: nothing is left, or what is left is held by another session and waits for the next safety '
  'sweep.';

-- ---------------------------------------------------------------------------------------------
-- _wh_rewrite_intake_owner: restored from its last word before 1960 (1713), verbatim.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('_wh_rewrite_intake_owner');

-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:Ack_RewritesTheIntakeOwnerOfEveryPendingRowOfTheMovedPartitions_LeasedOrNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:AStoreThatCommitsAfterAFlip_LeavesItsRowUnderTheOldOwner_UntilTheMaintainersSweepReStampsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerQueuesSqlTests.cs:Ack_RewritesTheIntakeOwnerOfTheOutboxAndPerspectiveRowsOfTheMovedPartitionsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerQueuesSqlTests.cs:TheReStamp_CorrectsAnOutboxAndAPerspectiveRowWrittenUnderTheFormerOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:Ack_ARowAnotherSessionHolds_IsPassedOverWithoutWaiting_AndRewrittenAfterwardsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:Ack_OfMoreRowsThanABatch_RewritesABatch_AndTheRestFollowsInBatchesOfItsOwnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:TheRewrite_LocksEachTablesRowsInItsOrder_BeforeItWritesThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:TheRewrite_OfNoInstance_RewritesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_rewrite_intake_owner(
  p_from UUID,
  -- The partitions (below 10,000) to rewrite in; NULL: every partition p_from no longer owns.
  p_partitions INTEGER[],
  -- Only rows received at or after it; NULL: every pending row.
  p_since TIMESTAMPTZ,
  -- 1713 (#3004): the most rows this call rewrites, over the three tables; NULL: every one.
  p_max_rows INTEGER DEFAULT NULL,
  OUT rewritten INTEGER,
  -- 1713 (#3004): FALSE when the bound was reached or a row was passed over because another session held it.
  OUT complete BOOLEAN
)
LANGUAGE plpgsql
AS $$
DECLARE
  -- 1713: how many rows were chosen and how many could be locked, per table.
  v_picked INTEGER;
  v_count INTEGER;
BEGIN
  rewritten := 0;
  complete := TRUE;
  IF p_from IS NULL THEN
    RETURN;
  END IF;

  -- 1713 (#3004): each table's rows are chosen first (at most what the bound leaves, read from p_from's range of the intake
  -- index), locked in the table's one order (172, 1710), and only the rows locked are written. SKIP LOCKED: the flips call
  -- this holding rows of every work table and the ledger, so a wait here for an earlier table's row could close a cycle with
  -- a completion or a claim. A row passed over is rewritten by the next call (wh_finish_intake_rewrites). The bare
  -- statements it replaces took the rows, leased ones among them, in the order the plan read them, waiting on each.
  --
  -- 1143 (#2958): the outbox's intake rows first (its intake index's predicate), in the work tables' canonical order:
  -- outbox, inbox, perspective.
  WITH picked AS MATERIALIZED (
    SELECT s.message_id, o.owner_instance_id AS new_owner
    FROM __SCHEMA__.wh_outbox s
    JOIN __SCHEMA__.wh_partition_ownership o ON o.partition_number = s.partition_number % 10000
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.coalesce_group IS NULL
      AND (p_since IS NULL OR s.created_at >= p_since)
      AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
      AND o.owner_instance_id IS DISTINCT FROM p_from
    LIMIT p_max_rows
  ),
  locked AS MATERIALIZED (
    SELECT l.message_id, k.new_owner
    FROM picked k
    JOIN __SCHEMA__.wh_outbox l ON l.message_id = k.message_id
    WHERE l.intake_owner = p_from AND l.processed_at IS NULL AND l.coalesce_group IS NULL
    ORDER BY l.stream_id, l.created_at, l.message_id
    FOR UPDATE OF l SKIP LOCKED
  ),
  written AS (
    UPDATE __SCHEMA__.wh_outbox s SET intake_owner = l.new_owner
    FROM locked l
    WHERE s.message_id = l.message_id
    RETURNING 1
  )
  SELECT (SELECT count(*) FROM picked), (SELECT count(*) FROM written) INTO v_picked, v_count;
  rewritten := rewritten + v_count;
  complete := complete AND v_picked = v_count;

  -- The inbox: one read per intake lane, each naming its lane's band predicate as the literal its index carries, so each
  -- reads its own index from (intake_owner = p_from), the former owner's range, and never the whole inbox. Together the
  -- lanes cover every pending row once (an interactive command is in the first). A row takes the owner
  -- of its partition now, whatever its lease: a leased row released later must land in that window.
  -- 1713 (#3004): one statement for all lanes, so the inbox's rows are locked in one message_id pass.
  WITH lanes AS (
    SELECT s.message_id, s.partition_number FROM __SCHEMA__.wh_inbox_state s
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.priority <= 99
      AND (p_since IS NULL OR s.received_at >= p_since)
    UNION ALL
    SELECT s.message_id, s.partition_number FROM __SCHEMA__.wh_inbox_state s
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = TRUE AND s.priority >= 100 AND s.priority <= 199
      AND (p_since IS NULL OR s.received_at >= p_since)
    UNION ALL
    SELECT s.message_id, s.partition_number FROM __SCHEMA__.wh_inbox_state s
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = TRUE AND s.priority > 199 AND s.priority <= 399
      AND (p_since IS NULL OR s.received_at >= p_since)
    UNION ALL
    SELECT s.message_id, s.partition_number FROM __SCHEMA__.wh_inbox_state s
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = TRUE AND s.priority > 399
      AND (p_since IS NULL OR s.received_at >= p_since)
    UNION ALL
    SELECT s.message_id, s.partition_number FROM __SCHEMA__.wh_inbox_state s
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = FALSE AND s.priority > 99
      AND (p_since IS NULL OR s.received_at >= p_since)
  ),
  picked AS MATERIALIZED (
    SELECT n.message_id, o.owner_instance_id AS new_owner
    FROM lanes n
    JOIN __SCHEMA__.wh_partition_ownership o ON o.partition_number = n.partition_number % 10000
    WHERE (p_partitions IS NULL OR n.partition_number % 10000 = ANY(p_partitions))
      AND o.owner_instance_id IS DISTINCT FROM p_from
    LIMIT p_max_rows - rewritten
  ),
  locked AS MATERIALIZED (
    SELECT l.message_id, k.new_owner
    FROM picked k
    JOIN __SCHEMA__.wh_inbox_state l ON l.message_id = k.message_id
    WHERE l.intake_owner = p_from AND l.processed_at IS NULL
    ORDER BY l.message_id
    FOR UPDATE OF l SKIP LOCKED
  ),
  written AS (
    UPDATE __SCHEMA__.wh_inbox_state s SET intake_owner = l.new_owner
    FROM locked l
    WHERE s.message_id = l.message_id
    RETURNING 1
  )
  SELECT (SELECT count(*) FROM picked), (SELECT count(*) FROM written) INTO v_picked, v_count;
  rewritten := rewritten + v_count;
  complete := complete AND v_picked = v_count;

  -- 1143 (#2958): then the perspective work (the work tables' canonical order: outbox, inbox, perspective).
  WITH picked AS MATERIALIZED (
    SELECT s.event_work_id, o.owner_instance_id AS new_owner
    FROM __SCHEMA__.wh_perspective_events s
    JOIN __SCHEMA__.wh_partition_ownership o ON o.partition_number = s.partition_number % 10000
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL
      AND (p_since IS NULL OR s.created_at >= p_since)
      AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
      AND o.owner_instance_id IS DISTINCT FROM p_from
    LIMIT p_max_rows - rewritten
  ),
  locked AS MATERIALIZED (
    SELECT l.event_work_id, k.new_owner
    FROM picked k
    JOIN __SCHEMA__.wh_perspective_events l ON l.event_work_id = k.event_work_id
    WHERE l.intake_owner = p_from AND l.processed_at IS NULL
    ORDER BY l.stream_id, l.perspective_name, l.event_id
    FOR UPDATE OF l SKIP LOCKED
  ),
  written AS (
    UPDATE __SCHEMA__.wh_perspective_events s SET intake_owner = l.new_owner
    FROM locked l
    WHERE s.event_work_id = l.event_work_id
    RETURNING 1
  )
  SELECT (SELECT count(*) FROM picked), (SELECT count(*) FROM written) INTO v_picked, v_count;
  rewritten := rewritten + v_count;
  -- At the bound there may be more: the next call looks.
  complete := complete AND v_picked = v_count AND (p_max_rows IS NULL OR rewritten < p_max_rows);
END;
$$;
COMMENT ON FUNCTION __SCHEMA__._wh_rewrite_intake_owner(UUID, INTEGER[], TIMESTAMPTZ, INTEGER) IS
  '1713 (#3004): locks each table''s rows in the table''s one order, SKIP LOCKED, before it writes them, at most p_max_rows, and says whether it finished. '
  '1141 (#2958): p_from''s pending inbox rows (in p_partitions, received at or after p_since, each when given) whose '
  'partition p_from no longer owns take that partition''s owner as their intake owner, leased or not. One statement per '
  'intake lane, each read from p_from''s range of the lane''s index. Returns how many rows it rewrote. Called by the flips '
  'and the maintainer''s re-stamp; never on a hot path. 1143 (#2958): the outbox''s intake rows and the perspective work '
  'too, each by its write time (created_at).';

-- RECLAIM: not required, wh_partition_flips holds one short-lived row per instance that lost a partition.
ALTER TABLE __SCHEMA__.wh_partition_flips DROP COLUMN IF EXISTS restamp_due_to;
-- RECLAIM: not required, wh_partition_flips holds one short-lived row per instance that lost a partition.
ALTER TABLE __SCHEMA__.wh_partition_flips DROP COLUMN IF EXISTS restamped_to;
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key LIKE 'intake\_check\_after\_%';
