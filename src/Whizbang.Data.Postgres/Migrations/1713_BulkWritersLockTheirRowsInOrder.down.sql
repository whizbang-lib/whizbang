-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1713_BulkWritersLockTheirRowsInOrder.sql: restores each function as it stood before 1713, verbatim.

-- ---------------------------------------------------------------------------------------------
-- _wh_rewrite_intake_owner: restored from its last word before 1713 (1143), verbatim.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('_wh_rewrite_intake_owner');

-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:Ack_RewritesTheIntakeOwnerOfEveryPendingRowOfTheMovedPartitions_LeasedOrNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:AStoreThatCommitsAfterAFlip_LeavesItsRowUnderTheOldOwner_UntilTheMaintainersSweepReStampsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerQueuesSqlTests.cs:Ack_RewritesTheIntakeOwnerOfTheOutboxAndPerspectiveRowsOfTheMovedPartitionsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerQueuesSqlTests.cs:TheReStamp_CorrectsAnOutboxAndAPerspectiveRowWrittenUnderTheFormerOwnerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_rewrite_intake_owner(
  p_from UUID,
  -- The partitions (below 10,000) to rewrite in; NULL: every partition p_from no longer owns.
  p_partitions INTEGER[],
  -- Only rows received at or after it; NULL: every pending row.
  p_since TIMESTAMPTZ
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_rewritten INTEGER := 0;
  v_count INTEGER;
BEGIN
  IF p_from IS NULL THEN
    RETURN 0;
  END IF;
  -- 1143 (#2958): the outbox's intake rows first (its intake index's predicate, read from p_from's range of it), in the
  -- work tables' canonical order: outbox, inbox, perspective.
  UPDATE __SCHEMA__.wh_outbox s SET intake_owner = o.owner_instance_id
  FROM __SCHEMA__.wh_partition_ownership o
  WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.coalesce_group IS NULL
    AND (p_since IS NULL OR s.created_at >= p_since)
    AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
    AND o.partition_number = s.partition_number % 10000 AND o.owner_instance_id IS DISTINCT FROM p_from;
  GET DIAGNOSTICS v_count = ROW_COUNT;
  v_rewritten := v_rewritten + v_count;

  -- One statement per intake lane, each naming its lane's band predicate as the literal its index carries, so each
  -- reads its own index from (intake_owner = p_from), the former owner's range, and never the whole inbox. Together
  -- the lanes cover every pending row (interactive and commands overlap; the second pass finds them rewritten). A row
  -- takes the owner of its partition now, whatever its lease: a leased row released later must land in that window.
  UPDATE __SCHEMA__.wh_inbox_state s SET intake_owner = o.owner_instance_id
  FROM __SCHEMA__.wh_partition_ownership o
  WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.priority <= 99
    AND (p_since IS NULL OR s.received_at >= p_since)
    AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
    AND o.partition_number = s.partition_number % 10000 AND o.owner_instance_id IS DISTINCT FROM p_from;
  GET DIAGNOSTICS v_count = ROW_COUNT;
  v_rewritten := v_rewritten + v_count;

  UPDATE __SCHEMA__.wh_inbox_state s SET intake_owner = o.owner_instance_id
  FROM __SCHEMA__.wh_partition_ownership o
  WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = TRUE AND s.priority >= 100 AND s.priority <= 199
    AND (p_since IS NULL OR s.received_at >= p_since)
    AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
    AND o.partition_number = s.partition_number % 10000 AND o.owner_instance_id IS DISTINCT FROM p_from;
  GET DIAGNOSTICS v_count = ROW_COUNT;
  v_rewritten := v_rewritten + v_count;

  UPDATE __SCHEMA__.wh_inbox_state s SET intake_owner = o.owner_instance_id
  FROM __SCHEMA__.wh_partition_ownership o
  WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = TRUE AND s.priority > 199 AND s.priority <= 399
    AND (p_since IS NULL OR s.received_at >= p_since)
    AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
    AND o.partition_number = s.partition_number % 10000 AND o.owner_instance_id IS DISTINCT FROM p_from;
  GET DIAGNOSTICS v_count = ROW_COUNT;
  v_rewritten := v_rewritten + v_count;

  UPDATE __SCHEMA__.wh_inbox_state s SET intake_owner = o.owner_instance_id
  FROM __SCHEMA__.wh_partition_ownership o
  WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = TRUE AND s.priority > 399
    AND (p_since IS NULL OR s.received_at >= p_since)
    AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
    AND o.partition_number = s.partition_number % 10000 AND o.owner_instance_id IS DISTINCT FROM p_from;
  GET DIAGNOSTICS v_count = ROW_COUNT;
  v_rewritten := v_rewritten + v_count;

  UPDATE __SCHEMA__.wh_inbox_state s SET intake_owner = o.owner_instance_id
  FROM __SCHEMA__.wh_partition_ownership o
  WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = FALSE
    AND (p_since IS NULL OR s.received_at >= p_since)
    AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
    AND o.partition_number = s.partition_number % 10000 AND o.owner_instance_id IS DISTINCT FROM p_from;
  GET DIAGNOSTICS v_count = ROW_COUNT;
  v_rewritten := v_rewritten + v_count;

  -- 1143 (#2958): then the perspective work (the work tables' canonical order: outbox, inbox, perspective).
  UPDATE __SCHEMA__.wh_perspective_events s SET intake_owner = o.owner_instance_id
  FROM __SCHEMA__.wh_partition_ownership o
  WHERE s.intake_owner = p_from AND s.processed_at IS NULL
    AND (p_since IS NULL OR s.created_at >= p_since)
    AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
    AND o.partition_number = s.partition_number % 10000 AND o.owner_instance_id IS DISTINCT FROM p_from;
  GET DIAGNOSTICS v_count = ROW_COUNT;
  v_rewritten := v_rewritten + v_count;

  RETURN v_rewritten;
END;
$$;
COMMENT ON FUNCTION __SCHEMA__._wh_rewrite_intake_owner(UUID, INTEGER[], TIMESTAMPTZ) IS
  '1141 (#2958): p_from''s pending inbox rows (in p_partitions, received at or after p_since, each when given) whose '
  'partition p_from no longer owns take that partition''s owner as their intake owner, leased or not. One statement per '
  'intake lane, each read from p_from''s range of the lane''s index. Returns how many rows it rewrote. Called by the flips '
  'and the maintainer''s re-stamp; never on a hot path. 1143 (#2958): the outbox''s intake rows and the perspective work '
  'too, each by its write time (created_at).';

-- ---------------------------------------------------------------------------------------------
-- wh_acknowledge_handover: restored from its last word before 1713 (1141), verbatim.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_acknowledge_handover');

-- <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Ack_FlipsToTheNextOwnerAtEpochPlusOne_AndReleasesTheOldOwnersUnstartedRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Ack_UnderAStaleEpoch_OrByAnInstanceThatIsNotTheOwner_FlipsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Ack_OfAnActivePartition_FlipsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Order_TheNewOwnerTakesTheStreamAfterTheOldOwnersCompletedEvent_AndNotBeforeAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#write-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FlipLockOrderSqlTests.cs:AnAcknowledgement_AgainstAWriterHoldingTheEarlierPartition_FlipsTheOtherWithoutWaiting_AndTheHeldOneWhenReAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStreamWriteOrderSqlTests.cs:Acknowledgement_AgainstACallerHoldingItsPartitionsOutOfOrder_NeverDeadlocks_AndFlipsWhatIsFreeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionEpochKeySqlTests.cs:AWriterOnThePreviousRelease_HoldingForShare_IsNeverFlippedUnder_AndItsPartitionMovesOnceItCommitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCharacterizationSqlTests.cs:Ack_ReleasesTheOldOwnersRowsOnEveryQueueInTheFlippedPartitions_WithTheAttemptRefundedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Ack_ARowRefundedBackToNoClaim_UnrecordsItsDerivationSchemeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Ack_RingsTheNewOwnerOnce_AndNeverTheOldOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:Ack_WithNothingHeld_StillRingsTheNewOwner_ForWhatArrivedWhileNobodyCouldClaimAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:Ack_RewritesTheIntakeOwnerOfEveryPendingRowOfTheMovedPartitions_LeasedOrNotAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_acknowledge_handover(
  p_instance_id UUID,
  p_partitions INTEGER[],
  p_epochs BIGINT[]
) RETURNS TABLE(partition_number INTEGER, epoch BIGINT, owner_instance_id UUID)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
#variable_conflict use_column
DECLARE
  v_partitions INTEGER[];
  v_epochs BIGINT[];
  v_owners UUID[];
  -- 610 (#2577): the partitions this call could lock, and so flips.
  v_free INTEGER[];
BEGIN
  -- 581 (#2557): the rows are locked in partition order first. 610 (#2577): FOR UPDATE SKIP LOCKED, so the flip never
  -- waits while it holds a partition: one a writer holds (FOR KEY SHARE, held until its transaction ends, in whatever
  -- order a caller's own transaction writes) is skipped and stays handing over, and the old owner's handover worker asks
  -- again on its next pass. A writer can wait for this flip, but this flip waits for nothing, so no cycle can form.
  SELECT array_agg(f.partition_number ORDER BY f.partition_number) INTO v_free
  FROM (
    SELECT o.partition_number
    FROM __SCHEMA__.wh_partition_ownership o
    JOIN unnest(p_partitions, p_epochs) AS a(p, e) ON o.partition_number = a.p
    WHERE o.epoch = a.e
      AND o.owner_instance_id = p_instance_id
      AND o.state = 'handing_over'
    ORDER BY o.partition_number
    FOR UPDATE OF o SKIP LOCKED
  ) f;

  IF v_free IS NULL THEN
    RETURN;
  END IF;

  -- The flip, fenced on the old epoch and the caller's ownership: only a partition this instance still owns, handing
  -- over at exactly the epoch it names, moves. The ownership rows are written first, then the work rows, the order the
  -- expiry uses too.
  WITH flipped AS (
    UPDATE __SCHEMA__.wh_partition_ownership o
    SET owner_instance_id = o.next_owner_instance_id,
        epoch = o.epoch + 1,
        state = 'active',
        next_owner_instance_id = NULL,
        handover_deadline = NULL
    FROM unnest(p_partitions, p_epochs) AS a(p, e)
    WHERE o.partition_number = a.p
      AND o.partition_number = ANY(v_free)
      AND o.epoch = a.e
      AND o.owner_instance_id = p_instance_id
      AND o.state = 'handing_over'
    RETURNING o.partition_number, o.epoch, o.owner_instance_id
  )
  SELECT array_agg(f.partition_number ORDER BY f.partition_number), array_agg(f.epoch ORDER BY f.partition_number),
         array_agg(f.owner_instance_id ORDER BY f.partition_number)
    INTO v_partitions, v_epochs, v_owners
  FROM flipped f;

  -- What the old owner still holds there was never started (it finished its in-flight batch before acknowledging), so
  -- it goes back with its attempt refunded, to be claimed by the new owner.
  -- 1140 (#2958): through the one release function (a row refunded back to no claim un-records its derivation scheme),
  -- which queues a doorbell for the new owner of each flipped partition. Only when something flipped: the function reads
  -- no partitions as all of them.
  IF v_partitions IS NOT NULL THEN
    PERFORM __SCHEMA__.wh_release_holder_leases(p_instance_id, v_partitions, TRUE, FALSE, NULL, TRUE);
    -- 1141 (#2958): every pending inbox row there takes the new owner as its intake owner, in the flip's transaction,
    -- and the flip is recorded for the maintainer's re-stamp of a row a store commits under the old owner after it.
    PERFORM __SCHEMA__._wh_rewrite_intake_owner(p_instance_id, v_partitions, NULL);
    INSERT INTO __SCHEMA__.wh_partition_flips (old_owner_instance_id, flipped_at)
    VALUES (p_instance_id, clock_timestamp())
    ON CONFLICT (old_owner_instance_id) DO UPDATE SET flipped_at = EXCLUDED.flipped_at;
  END IF;

  RETURN QUERY
  SELECT u.p, u.e, u.o FROM unnest(v_partitions, v_epochs, v_owners) AS u(p, e, o);
END;
$$;
COMMENT ON FUNCTION __SCHEMA__.wh_acknowledge_handover(UUID, INTEGER[], BIGINT[]) IS
  '571 (#2557): the old owner acknowledges the handover of the partitions it has finished: each one it owns, handing '
  'over at the epoch named for it, flips to its next owner at epoch + 1, and the caller''s unstarted rows there are '
  'released (attempt refunded). Returns the partitions flipped with their new epoch and owner; anything else flips nothing. 610 (#2577): '
  'flips only what no writer holds (FOR UPDATE SKIP LOCKED) and never waits; the rest stays handing over for the next ask. '
  '1140 (#2958): releases through wh_release_holder_leases (a row refunded back to no claim un-records its derivation '
  'scheme) and queues a doorbell for the new owner of each partition it flipped. 1141 (#2958): rewrites the intake owner '
  'of every pending inbox row there to the new owner, and records the flip in wh_partition_flips.';

-- ---------------------------------------------------------------------------------------------
-- wh_complete_expired_handovers: restored from its last word before 1713 (1141), verbatim.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_complete_expired_handovers');

-- <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:ExpiredHandover_PastTheDeadline_TheAssignerFlips_AndReleasesTheOldOwnersRowsWithoutRefundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:ExpiredHandover_BeforeTheDeadline_FlipsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:ExpiredHandover_ByADeposedAssigner_IsRefusedAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#write-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionEpochKeySqlTests.cs:TheDeadlineSweep_AgainstAWriterHoldingOnePartition_FlipsTheOtherWithoutWaiting_AndTheHeldOneOnTheNextTickAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStreamWriteOrderSqlTests.cs:DeadlineSweep_AgainstACallerHoldingItsPartitionsOutOfOrder_NeverDeadlocks_AndFlipsWhatIsFreeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionHandoverSqlTests.cs:Publish_InMapMode_AMovedPartitionWhoseOwnerIsNotLive_HandsOverWithAnImmediateDeadline_AndTheSweepFlipsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCharacterizationSqlTests.cs:DeadlineSweep_ReleasesTheOldOwnersRowsOnEveryQueueInTheFlippedPartitions_KeepingTheAttemptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:DeadlineSweep_AnInboxRowWhoseLeaseRanOut_IsStampedAs740sLapsedLaneStampsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseSqlTests.cs:DeadlineSweep_RingsTheNewOwnerOnceAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:DeadlineSweep_RewritesTheIntakeOwnerOfThePartitionsItFlipsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_complete_expired_handovers(
  p_role TEXT,
  p_instance_id UUID,
  p_epoch BIGINT
) RETURNS INTEGER
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_flipped INTEGER := 0;
  v_old RECORD;
BEGIN
  -- Only the current holder of the role, at the epoch it was granted, completes a handover (WHF01 otherwise).
  PERFORM __SCHEMA__.wh_assert_role_epoch(p_role, p_instance_id, p_epoch);

  FOR v_old IN
    -- 610 (#2577): SKIP LOCKED, so the sweep never waits while it holds a partition: one a writer holds (FOR KEY SHARE,
    -- held until its transaction ends) is skipped and flipped on a later tick. MATERIALIZED, so the rows are locked once,
    -- before the update.
    WITH expired AS MATERIALIZED (
      SELECT x.partition_number, x.owner_instance_id AS old_owner
      FROM __SCHEMA__.wh_partition_ownership x
      WHERE x.state = 'handing_over'
        AND x.handover_deadline <= clock_timestamp()
      ORDER BY x.partition_number
      FOR UPDATE OF x SKIP LOCKED
    ), flipped AS (
      UPDATE __SCHEMA__.wh_partition_ownership o
      SET owner_instance_id = o.next_owner_instance_id,
          epoch = o.epoch + 1,
          state = 'active',
          next_owner_instance_id = NULL,
          handover_deadline = NULL
      FROM expired e
      WHERE o.partition_number = e.partition_number
      RETURNING e.partition_number, e.old_owner
    )
    SELECT f.old_owner, array_agg(f.partition_number ORDER BY f.partition_number) AS partitions
    FROM flipped f
    GROUP BY f.old_owner
    ORDER BY f.old_owner
  LOOP
    -- The old owner may have started these rows, so their attempts stand; its held models are dropped on its side.
    -- 1140 (#2958): through the one release function, which stamps an inbox row whose lease had run out and queues a
    -- doorbell for the new owner of each flipped partition.
    PERFORM __SCHEMA__.wh_release_holder_leases(v_old.old_owner, v_old.partitions, FALSE, TRUE, NULL, TRUE);
    -- 1141 (#2958): the intake owner follows the flip, and the flip is recorded for the maintainer's re-stamp.
    PERFORM __SCHEMA__._wh_rewrite_intake_owner(v_old.old_owner, v_old.partitions, NULL);
    INSERT INTO __SCHEMA__.wh_partition_flips (old_owner_instance_id, flipped_at)
    VALUES (v_old.old_owner, clock_timestamp())
    ON CONFLICT (old_owner_instance_id) DO UPDATE SET flipped_at = EXCLUDED.flipped_at;
    v_flipped := v_flipped + cardinality(v_old.partitions);
  END LOOP;

  RETURN v_flipped;
END;
$$;
COMMENT ON FUNCTION __SCHEMA__.wh_complete_expired_handovers(TEXT, UUID, BIGINT) IS
  '571 (#2557): the partition assigner, fenced by its role epoch, flips every partition whose handover deadline has '
  'passed on the database''s clock to its next owner at epoch + 1 and releases what the old owner held there (attempts '
  'kept). Returns how many partitions it flipped. 610 (#2577): flips '
  'only what no writer holds (FOR UPDATE SKIP LOCKED) and never waits; the rest is flipped on a later tick. 1140 (#2958): '
  'releases through wh_release_holder_leases (a lapsed inbox lease stamped) and queues a doorbell for the new owner of '
  'each partition it flipped. 1141 (#2958): rewrites the intake owner of every pending inbox row there to the new owner, '
  'and records the flip in wh_partition_flips.';

-- ---------------------------------------------------------------------------------------------
-- recompute_partition_numbers: restored from its last word before 1713 (1143), verbatim.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('recompute_partition_numbers');

-- <docs>operations/infrastructure/partitioning</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorDeepPathTests.cs:RecomputePartitionNumbersAsync_MismatchedRows_RecomputesAllThreeTablesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/WorkTablesAreLockedInOneOrderTests.cs:NoFunctionLocksTheWorkTablesOutOfCanonicalOrderAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:Recompute_ARenumberedRow_LosesItsIntakeOwner_SoEveryClaimerReadsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerQueuesSqlTests.cs:Recompute_ARenumberedOutboxRow_LosesItsIntakeOwnerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.recompute_partition_numbers(
  p_partition_count INTEGER
) RETURNS TABLE(
  table_name TEXT,
  rows_recomputed BIGINT
) AS $$
DECLARE
  v_inbox_count BIGINT;
  v_outbox_count BIGINT;
  v_active_streams_count BIGINT;
BEGIN
  IF p_partition_count IS NULL OR p_partition_count <= 0 THEN
    RAISE EXCEPTION 'recompute_partition_numbers: p_partition_count must be a positive integer (got %)', p_partition_count;
  END IF;

  -- wh_outbox goes FIRST, and the order is the whole point rather than a preference. This
  -- function is the only multi-table writer that took the work tables in a different order from
  -- the rest: it locked wh_inbox_state before wh_outbox, while renew_leases, deregister_instance
  -- and cleanup_stale_instances all lock wh_outbox before wh_inbox_state. Two transactions that
  -- take the same two tables in opposite orders deadlock the moment their row sets overlap, and
  -- these do overlap at exactly the worst moment: a partition recompute is triggered by the same
  -- scale event that runs a deregistration and a stale-instance sweep. The victim is reported
  -- waiting on a wh_outbox row lock, which says nothing about which pair caused it.
  --
  -- The two statements are independent -- separate tables, separate counters, and the report is
  -- built from a fixed VALUES list below -- so the order is free to be the canonical one:
  -- wh_outbox, wh_inbox, wh_inbox_state, wh_perspective_events, wh_active_streams.
  WITH updated AS (
    UPDATE __SCHEMA__.wh_outbox
    SET partition_number = __SCHEMA__.compute_partition(stream_id, p_partition_count),
        -- 1143 (#2958): as an inbox row (1141): cleared, the row is in the window every claimer reads.
        intake_owner = NULL
    WHERE stream_id IS NOT NULL
      AND processed_at IS NULL
      AND partition_number IS DISTINCT FROM __SCHEMA__.compute_partition(stream_id, p_partition_count)
    RETURNING 1
  )
  SELECT COUNT(*) INTO v_outbox_count FROM updated;

  -- wh_inbox: only recompute rows that have a stream binding AND whose stored
  -- partition_number disagrees with the canonical value. NULL partition_number
  -- (no stream binding) is the explicitly-tolerated fallback path in claim_orphaned_inbox
  -- and must not be touched.
  WITH updated AS (
    -- 162: this is the function that makes partition_number MUTABLE, and therefore the reason it
    -- had to move rather than be copied. It looks like static routing data derived from the stream
    -- id, and it is rewritten whenever the partition count changes. Every column here is on the
    -- state table, so the update never touches the message row.
    UPDATE __SCHEMA__.wh_inbox_state
    SET partition_number = __SCHEMA__.compute_partition(stream_id, p_partition_count),
        -- 1141 (#2958): the owner the row was stored under is its old partition's; cleared, the row is in the window
        -- every claimer reads, and the new partition's owner claims it.
        intake_owner = NULL
    WHERE stream_id IS NOT NULL
      AND processed_at IS NULL
      AND partition_number IS DISTINCT FROM __SCHEMA__.compute_partition(stream_id, p_partition_count)
    RETURNING 1
  )
  SELECT COUNT(*) INTO v_inbox_count FROM updated;

  -- wh_active_streams: refresh stale partition_numbers. Lease/ownership are untouched ,
  -- a recompute does not change who currently owns a stream, only the partition_number
  -- column used by claim_orphaned_inbox/_outbox modulo routing.
  WITH updated AS (
    UPDATE __SCHEMA__.wh_active_streams
    SET partition_number = __SCHEMA__.compute_partition(stream_id, p_partition_count)
    WHERE partition_number IS DISTINCT FROM __SCHEMA__.compute_partition(stream_id, p_partition_count)
    RETURNING 1
  )
  SELECT COUNT(*) INTO v_active_streams_count FROM updated;

  RETURN QUERY VALUES
    ('wh_inbox'::TEXT, v_inbox_count),
    ('wh_outbox'::TEXT, v_outbox_count),
    ('wh_active_streams'::TEXT, v_active_streams_count);
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.recompute_partition_numbers(INTEGER) IS
  'Recomputes the stored partition number of every pending outbox and inbox row and every ledger row whose number '
  'disagrees with p_partition_count (041), the work tables in canonical order (162). 1141 (#2958): a renumbered inbox row '
  'loses its intake owner, so every claimer reads it and its new partition''s owner claims it. 1143 (#2958): so does a '
  'renumbered outbox row.';

-- ---------------------------------------------------------------------------------------------
-- wh_purge_streams: restored from its last word before 1713 (1351), verbatim.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_purge_streams');

-- <docs>operations/infrastructure/purging-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStreamPathsSqlTests.cs:APurge_RemovesTheStreamsArchivedDeletedRecords_AndADryRunOnlyCountsThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStreamPathsSqlTests.cs:UnderArchive_PurgingTheArchivedStream_RemovesTheArchivedDeletedRecordsItTookAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperArchivedLivesTests.cs:AnOperatorsPurge_RemovesTheStreamsArchivedRecordsAsync</tests>
-- <docs>resilience/stream-integrity#a-purged-event-keeps-its-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_ByPolicy_KeepsEachOwnEventsPosition_SoTheOriginStillPlacesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_KeepsNoPositionForAReceivedEvent_OrOneWithoutASequenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_AsADryRun_KeepsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServicePurgedStreamPositionsTests.cs:AConsumerHoldingEventsOfAStreamTheOriginPurgedByPolicy_PlacesThemAtTheOriginsPositionsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamPurgeTests.cs:Purge_RemovesEveryRowOfTheStreams_AndLeavesOthersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamPurgeTests.cs:DryRun_CountsWhatWouldGo_AndChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Purge_AnArchivedStream_TakesItsArchiveParkedCursorsAndTombstoneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_purge_streams(
  p_stream_ids UUID[],
  p_dry_run BOOLEAN,
  p_purge_id UUID,
  p_batch_index INTEGER,
  p_requested_by TEXT,
  p_reason TEXT
) RETURNS TABLE(purged_table TEXT, purged_rows BIGINT) AS $$
DECLARE
  v_ids UUID[];
  v_event_ids UUID[];
  v_message_ids UUID[];
  v_schema TEXT;
  v_table TEXT;
  v_n BIGINT;
  v_counts JSONB := '{}'::jsonb;
BEGIN
  -- The empty stream id is "no stream": purging it would reach every streamless row.
  IF __EMPTY_UUID__::uuid = ANY(p_stream_ids) THEN
    RAISE EXCEPTION 'wh_purge_streams: the empty stream id cannot be purged';
  END IF;

  SELECT COALESCE(array_agg(DISTINCT s), ARRAY[]::uuid[]) INTO v_ids FROM unnest(p_stream_ids) s;

  -- Ids the indirect tables are keyed by, read before anything is deleted.
  SELECT COALESCE(array_agg(es.event_id), ARRAY[]::uuid[]) INTO v_event_ids
  FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = ANY(v_ids);
  SELECT v_event_ids || COALESCE(array_agg(i.message_id), ARRAY[]::uuid[]) INTO v_message_ids
  FROM __SCHEMA__.wh_inbox i WHERE i.stream_id = ANY(v_ids);

  -- Work tables, in the canonical lock order.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_outbox o WHERE o.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_outbox o WHERE o.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_outbox'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Counted before the inbox delete that removes them by cascade.
  SELECT count(*) INTO v_n
  FROM __SCHEMA__.wh_inbox_state st
  JOIN __SCHEMA__.wh_inbox i ON i.message_id = st.message_id
  WHERE i.stream_id = ANY(v_ids);
  purged_table := 'wh_inbox_state'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_inbox i WHERE i.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_inbox i WHERE i.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_inbox'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_events pe WHERE pe.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_events pe WHERE pe.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_events'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_active_streams a WHERE a.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_active_streams a WHERE a.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_active_streams'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Deduplication entries of the stream's messages: its events and its inbox messages.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_message_deduplication d WHERE d.message_id = ANY(v_message_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_message_deduplication d WHERE d.message_id = ANY(v_message_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_message_deduplication'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Before the events: fk_perspective_cursors_event is ON DELETE RESTRICT.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_cursors c WHERE c.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_cursors c WHERE c.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_cursors'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_snapshots sn WHERE sn.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_snapshots sn WHERE sn.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_snapshots'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_applied pa WHERE pa.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_applied pa WHERE pa.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_applied'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Every perspective's row for the streams. The registry names the tables; one it names that does not
  -- exist yet is skipped. Going through regclass resolves this function's own schema whichever way the
  -- runner substituted it (see 105).
  SELECT n.nspname INTO v_schema
  FROM pg_catalog.pg_class c
  JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
  WHERE c.oid = '__SCHEMA__.wh_event_store'::regclass;

  FOR v_table IN
    SELECT DISTINCT r.table_name FROM __SCHEMA__.wh_perspective_registry r ORDER BY r.table_name
  LOOP
    CONTINUE WHEN to_regclass(format('%I.%I', v_schema, v_table)) IS NULL;
    IF p_dry_run THEN
      EXECUTE format('SELECT count(*) FROM %I.%I WHERE id = ANY($1)', v_schema, v_table) INTO v_n USING v_ids;
    ELSE
      EXECUTE format('DELETE FROM %I.%I WHERE id = ANY($1)', v_schema, v_table) USING v_ids;
      GET DIAGNOSTICS v_n = ROW_COUNT;
    END IF;
    purged_table := v_table; purged_rows := v_n; RETURN NEXT;
    v_counts := v_counts || jsonb_build_object(purged_table, v_n);
  END LOOP;

  -- 1351 (#3063): the streams' deleted records archived apart from them go with the records in their tables.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_archived_lives pal WHERE pal.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_archived_lives pal WHERE pal.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_archived_lives'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_row_hold h WHERE h.row_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_row_hold h WHERE h.row_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_row_hold'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_row_eviction_journal j WHERE j.row_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_row_eviction_journal j WHERE j.row_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_row_eviction_journal'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- 460 (#2363): the streams' counted events are carried, not removed from the digest: their buckets stay, carrying all
  -- of it, and the epochs record it as removed, so the service still answers what it received and the purge reads as
  -- nothing to another service. The buckets are the purged streams' tombstone, with their purge markers below; a
  -- redelivered event of a purged stream is refused at the inbox. A purge is the operator's decision, made in the
  -- operator's transaction, so it never waits for the seal. Before 460 the buckets were deleted, the covering epochs
  -- refolded and the generation bumped.
  IF NOT p_dry_run THEN
    PERFORM __SCHEMA__._wh_carry_cut(v_ids, NULL, NOW());
  END IF;
  purged_table := 'wh_stream_digests'; purged_rows := 0; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, 0);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_integrity_ledger il WHERE il.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_integrity_ledger il WHERE il.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_integrity_ledger'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = ANY(v_event_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = ANY(v_event_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_event_body'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_destruction_hold dh WHERE dh.event_id = ANY(v_event_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_event_destruction_hold dh WHERE dh.event_id = ANY(v_event_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_event_destruction_hold'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_lifecycle_completions lc WHERE lc.event_id = ANY(v_event_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_lifecycle_completions lc WHERE lc.event_id = ANY(v_event_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_lifecycle_completions'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_archive ea WHERE ea.stream_id = ANY(v_ids);
  ELSE
    -- 1175 (#2967): the delete keeps the position of each event written here that it removes.
    WITH gone AS (
      DELETE FROM __SCHEMA__.wh_event_archive ea WHERE ea.stream_id = ANY(v_ids)
      RETURNING ea.event_id, ea.stream_id, ea.commit_sequence, ea.scope, ea.event_type, ea.origin_service_id
    ),
    kept AS (
      INSERT INTO __SCHEMA__.wh_purged_event_positions (event_id, stream_id, commit_sequence, tenant_scope, event_type, purged_at)
      SELECT g.event_id, g.stream_id, g.commit_sequence, g.scope ->> 't', g.event_type::text, NOW()
      FROM gone g
      WHERE g.origin_service_id IS NULL AND g.commit_sequence IS NOT NULL
      ON CONFLICT (event_id) DO NOTHING
    )
    SELECT count(*) INTO v_n FROM gone;
  END IF;
  purged_table := 'wh_event_archive'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- 262 (#1736): the cursors a whole-stream archive parked for its restore; a purged stream is never restored.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_archive_cursors ac WHERE ac.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_event_archive_cursors ac WHERE ac.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_event_archive_cursors'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_apply_fold_watermarks fw WHERE fw.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_apply_fold_watermarks fw WHERE fw.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_apply_fold_watermarks'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = ANY(v_ids);
  ELSE
    -- 1175 (#2967): the delete keeps the position of each event written here that it removes: the stream's digest stays
    -- carried (460), so its consumers still count these events, and one that holds them without this service's position
    -- asks for it (wh_origin_positions_of answers it from here).
    WITH gone AS (
      DELETE FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = ANY(v_ids)
      RETURNING es.event_id, es.stream_id, es.commit_sequence, es.scope, es.event_type, es.origin_service_id
    ),
    kept AS (
      INSERT INTO __SCHEMA__.wh_purged_event_positions (event_id, stream_id, commit_sequence, tenant_scope, event_type, purged_at)
      SELECT g.event_id, g.stream_id, g.commit_sequence, g.scope ->> 't', g.event_type, NOW()
      FROM gone g
      WHERE g.origin_service_id IS NULL AND g.commit_sequence IS NOT NULL
      ON CONFLICT (event_id) DO NOTHING
    )
    SELECT count(*) INTO v_n FROM gone;
  END IF;
  purged_table := 'wh_event_store'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- 260 (#1732): the stream's lifecycle row goes with its events, after them, in the order the emit chain writes the
  -- two tables. A purged stream is gone, not archived: no row is left for an end-of-life sweep to act on.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_stream_lifecycle sl WHERE sl.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_stream_lifecycle sl WHERE sl.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_stream_lifecycle'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- A purged stream stays purged: mark it for every perspective, so a later event is skipped, not applied.
  v_n := COALESCE(array_length(v_ids, 1), 0);
  IF NOT p_dry_run THEN
    INSERT INTO __SCHEMA__.wh_stream_purge_markers (stream_id, perspective_name, purged_at, purge_event_id, purge_id)
    SELECT s, '*', NOW(), NULL, p_purge_id FROM unnest(v_ids) s
    ON CONFLICT (stream_id, perspective_name) DO UPDATE
      SET purged_at = EXCLUDED.purged_at, purge_event_id = NULL, purge_id = EXCLUDED.purge_id;

    INSERT INTO __SCHEMA__.wh_stream_purge_audit (purge_id, batch_index, requested_by, reason, stream_ids, row_counts)
    VALUES (p_purge_id, p_batch_index, p_requested_by, p_reason, v_ids, v_counts || jsonb_build_object('wh_stream_purge_markers', v_n))
    ON CONFLICT (purge_id, batch_index) DO NOTHING;
  END IF;
  purged_table := 'wh_stream_purge_markers'; purged_rows := v_n; RETURN NEXT;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.wh_purge_streams IS
'1351 (#3063): and the streams'' deleted records archived apart from them (wh_perspective_archived_lives). 1175 (#2967): keeps the position of each event written here that it removes (wh_purged_event_positions). Operator stream purge (#1030): removes every row of the listed streams from this service''s store in the caller''s transaction, marks them purged for every perspective, and audits the batch. p_dry_run counts the same rows and changes nothing. Returns one row per table. 214: the refolded epoch range leaves out at-most-once events (flags & 32), which no epoch holds. 260: and the streams'' wh_stream_lifecycle rows (#1732). 262: and the cursors a whole-stream archive parked (#1736). 460 (#2363): carries the streams'' digests and keeps their buckets (reported as 0 rows), refolding and bumping nothing; never waits for the seal. 463: wh_receptor_processing is gone, so nothing of it is purged.';

SELECT __SCHEMA__.drop_all_overloads('wh_finish_intake_rewrites');
SELECT __SCHEMA__.drop_all_overloads('wh_recompute_partition_batch');
SELECT __SCHEMA__.drop_all_overloads('_wh_bulk_batch_rows');
-- RECLAIM: not required: the table holds one small row for each instance that ever lost a partition.
ALTER TABLE __SCHEMA__.wh_partition_flips DROP COLUMN IF EXISTS rewrite_pending;
