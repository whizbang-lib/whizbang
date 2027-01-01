-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1960_AFlipStaysOpenUntilASweepHasReStampedIt.sql
-- Date: 2026-12-31
-- Description: A row stored while its partition changes owner is re-stamped whenever the maintainer next sweeps (#3440).
--
--              A store that read a partition's owner before a flip and committed after it leaves its row under the former
--              owner, whom no claimer but that instance reads. The sweep re-stamped such rows for two graces after the
--              flip. With no sweep in that time nothing ever did, and the row waited for good.
--
--                wh_partition_flips     two columns. restamped_to: every transaction older than this has been looked at, so
--                                       a flip is open while it is later than that. restamp_due_to: a sweep asked for a
--                                       re-stamp, which settles the flip up to that time once it has finished.
--                _wh_rewrite_intake_owner  copied from its last word (1713), with the delta: it can leave the rows under a
--                                       running lease to their holder, and then says it is not complete.
--                wh_finish_intake_rewrites  copied from its last word (1713), with the delta: it carries out the re-stamps
--                                       the sweep asked for too, in the same batches.
--                _wh_stranded_intake_owners  new: the former owners a waiting row still names, found by a bounded check.
--                wh_release_lapsed_leases  copied from its last word (1714), with the delta: it asks for a re-stamp of every
--                                       open flip, and of what the check found.
--
--              The check recovers the rows already stranded, those whose flip record was removed after a day included, and
--              any an instance of an earlier release still strands during the deployment.
--
--              Cost: nothing on a store, claim, completion or flip. A sweep reads one row per owner in each owner-led intake
--              index and the next intake_check_rows rows (5000 by default) of each work table by primary key; it reads a
--              former owner's range only while one of its flips is open or a stranded row was found.
--
--              Rolling deploy: the flips are not changed and write no new column; an open flip is one the new sweep has not
--              settled. An instance of an earlier release calls the same functions with the same arguments.
--
-- Reversal: reversible (the down file restores each function's last word before 1960, verbatim, and drops the new function
--           and the columns)
-- Dependencies: 1713 (_wh_rewrite_intake_owner, wh_finish_intake_rewrites), 1714 (wh_release_lapsed_leases), 1141
--               (wh_partition_flips), 565 (wh_partition_ownership)
-- Objects: wh_partition_flips, _wh_rewrite_intake_owner, wh_finish_intake_rewrites, _wh_stranded_intake_owners, wh_release_lapsed_leases
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_partition_flips: how far each former owner's rows have been re-stamped.
-- ---------------------------------------------------------------------------------------------
ALTER TABLE __SCHEMA__.wh_partition_flips ADD COLUMN IF NOT EXISTS restamped_to TIMESTAMPTZ;
ALTER TABLE __SCHEMA__.wh_partition_flips ADD COLUMN IF NOT EXISTS restamp_due_to TIMESTAMPTZ;
COMMENT ON COLUMN __SCHEMA__.wh_partition_flips.restamped_to IS
  '1960 (#3440): the finished re-stamps cover every store that began before this, so a flip at or before it is settled and a '
  'later one is open. NULL: none has finished. -infinity: a stranded row was found, so its whole range is re-stamped.';
COMMENT ON COLUMN __SCHEMA__.wh_partition_flips.restamp_due_to IS
  '1960 (#3440): the safety sweep asked for a re-stamp, which moves restamped_to here once it has finished '
  '(wh_finish_intake_rewrites). NULL: none is due.';

-- ---------------------------------------------------------------------------------------------
-- _wh_rewrite_intake_owner: copied from its last word (1713), with the 1960 delta: rows under a running lease can be left
-- to their holder.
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:ARowUnderALiveLease_IsLeftToItsHolder_AndReStampedOnceTheLeaseIsOverAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:AStoreThatCommitsAfterAFlip_IsReStampedAndClaimed_HoweverLateTheFirstSweepRunsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_rewrite_intake_owner(
  p_from UUID,
  -- The partitions (below 10,000) to rewrite in; NULL: every partition p_from no longer owns.
  p_partitions INTEGER[],
  -- Only rows received at or after it; NULL: every pending row.
  p_since TIMESTAMPTZ,
  -- 1713 (#3004): the most rows this call rewrites, over the three tables; NULL: every one.
  p_max_rows INTEGER DEFAULT NULL,
  -- 1960 (#3440): TRUE leaves a row under a running lease to its holder, and the call is then not complete.
  p_skip_leased BOOLEAN DEFAULT FALSE,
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
  -- 1960 (#3440): a lease that ends after this is running.
  v_now TIMESTAMPTZ := clock_timestamp();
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
      AND (NOT p_skip_leased OR s.instance_id IS NULL OR s.lease_expiry IS NULL OR s.lease_expiry <= v_now)
    LIMIT p_max_rows
  ),
  locked AS MATERIALIZED (
    SELECT l.message_id, k.new_owner
    FROM picked k
    JOIN __SCHEMA__.wh_outbox l ON l.message_id = k.message_id
    WHERE l.intake_owner = p_from AND l.processed_at IS NULL AND l.coalesce_group IS NULL
      AND (NOT p_skip_leased OR l.instance_id IS NULL OR l.lease_expiry IS NULL OR l.lease_expiry <= v_now)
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
    SELECT s.message_id, s.partition_number, s.instance_id, s.lease_expiry FROM __SCHEMA__.wh_inbox_state s
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.priority <= 99
      AND (p_since IS NULL OR s.received_at >= p_since)
    UNION ALL
    SELECT s.message_id, s.partition_number, s.instance_id, s.lease_expiry FROM __SCHEMA__.wh_inbox_state s
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = TRUE AND s.priority >= 100 AND s.priority <= 199
      AND (p_since IS NULL OR s.received_at >= p_since)
    UNION ALL
    SELECT s.message_id, s.partition_number, s.instance_id, s.lease_expiry FROM __SCHEMA__.wh_inbox_state s
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = TRUE AND s.priority > 199 AND s.priority <= 399
      AND (p_since IS NULL OR s.received_at >= p_since)
    UNION ALL
    SELECT s.message_id, s.partition_number, s.instance_id, s.lease_expiry FROM __SCHEMA__.wh_inbox_state s
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = TRUE AND s.priority > 399
      AND (p_since IS NULL OR s.received_at >= p_since)
    UNION ALL
    SELECT s.message_id, s.partition_number, s.instance_id, s.lease_expiry FROM __SCHEMA__.wh_inbox_state s
    WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.is_event = FALSE AND s.priority > 99
      AND (p_since IS NULL OR s.received_at >= p_since)
  ),
  picked AS MATERIALIZED (
    SELECT n.message_id, o.owner_instance_id AS new_owner
    FROM lanes n
    JOIN __SCHEMA__.wh_partition_ownership o ON o.partition_number = n.partition_number % 10000
    WHERE (p_partitions IS NULL OR n.partition_number % 10000 = ANY(p_partitions))
      AND o.owner_instance_id IS DISTINCT FROM p_from
      AND (NOT p_skip_leased OR n.instance_id IS NULL OR n.lease_expiry IS NULL OR n.lease_expiry <= v_now)
    LIMIT p_max_rows - rewritten
  ),
  locked AS MATERIALIZED (
    SELECT l.message_id, k.new_owner
    FROM picked k
    JOIN __SCHEMA__.wh_inbox_state l ON l.message_id = k.message_id
    WHERE l.intake_owner = p_from AND l.processed_at IS NULL
      AND (NOT p_skip_leased OR l.instance_id IS NULL OR l.lease_expiry IS NULL OR l.lease_expiry <= v_now)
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
      AND (NOT p_skip_leased OR s.instance_id IS NULL OR s.lease_expiry IS NULL OR s.lease_expiry <= v_now)
    LIMIT p_max_rows - rewritten
  ),
  locked AS MATERIALIZED (
    SELECT l.event_work_id, k.new_owner
    FROM picked k
    JOIN __SCHEMA__.wh_perspective_events l ON l.event_work_id = k.event_work_id
    WHERE l.intake_owner = p_from AND l.processed_at IS NULL
      AND (NOT p_skip_leased OR l.instance_id IS NULL OR l.lease_expiry IS NULL OR l.lease_expiry <= v_now)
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

  -- 1960 (#3440): a row left to its holder may be released under its former owner, so the call is not complete while one is.
  IF p_skip_leased AND complete THEN
    complete := NOT (EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_outbox s
        JOIN __SCHEMA__.wh_partition_ownership o ON o.partition_number = s.partition_number % 10000
        WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.coalesce_group IS NULL AND s.instance_id IS NOT NULL AND s.lease_expiry > v_now
          AND (p_since IS NULL OR s.created_at >= p_since)
          AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
          AND o.owner_instance_id IS DISTINCT FROM p_from)
      OR EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_inbox_state s
        JOIN __SCHEMA__.wh_partition_ownership o ON o.partition_number = s.partition_number % 10000
        WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.instance_id IS NOT NULL AND s.lease_expiry > v_now
          AND (p_since IS NULL OR s.received_at >= p_since)
          AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
          AND o.owner_instance_id IS DISTINCT FROM p_from)
      OR EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_events s
        JOIN __SCHEMA__.wh_partition_ownership o ON o.partition_number = s.partition_number % 10000
        WHERE s.intake_owner = p_from AND s.processed_at IS NULL AND s.instance_id IS NOT NULL AND s.lease_expiry > v_now
          AND (p_since IS NULL OR s.created_at >= p_since)
          AND (p_partitions IS NULL OR s.partition_number % 10000 = ANY(p_partitions))
          AND o.owner_instance_id IS DISTINCT FROM p_from));
  END IF;
END;
$$;
COMMENT ON FUNCTION __SCHEMA__._wh_rewrite_intake_owner(UUID, INTEGER[], TIMESTAMPTZ, INTEGER, BOOLEAN) IS
  '1960 (#3440): with p_skip_leased, leaves a row under a running lease to its holder, and is not complete while it did. '
  '1713 (#3004): locks each table''s rows in the table''s one order, SKIP LOCKED, before it writes them, at most p_max_rows, and says whether it finished. '
  '1141 (#2958): p_from''s pending inbox rows (in p_partitions, received at or after p_since, each when given) whose '
  'partition p_from no longer owns take that partition''s owner as their intake owner, leased or not. One statement per '
  'intake lane, each read from p_from''s range of the lane''s index. Returns how many rows it rewrote. Called by the flips '
  'and the maintainer''s re-stamp; never on a hot path. 1143 (#2958): the outbox''s intake rows and the perspective work '
  'too, each by its write time (created_at).';

-- ---------------------------------------------------------------------------------------------
-- wh_finish_intake_rewrites: copied from its last word (1713), with the 1960 delta: the re-stamps the sweep asked for.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:Ack_ARowAnotherSessionHolds_IsPassedOverWithoutWaiting_AndRewrittenAfterwardsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:Ack_OfMoreRowsThanABatch_RewritesABatch_AndTheRestFollowsInBatchesOfItsOwnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:AFlipLeftUnfinished_IsFinishedByTheSafetySweep_ThroughTheCoordinatorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:AFlip_StaysOpenThroughASweepWithinTheGrace_AndIsSettledByTheFirstOneAfterItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:AnotherSessionsRow_IsNotWaitedFor_AndTheNextSweepReStampsItAsync</tests>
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
    SELECT f.old_owner_instance_id, f.rewrite_pending, f.flipped_at, f.restamped_to
    FROM __SCHEMA__.wh_partition_flips f
    WHERE f.rewrite_pending OR f.restamp_due_to IS NOT NULL
    ORDER BY f.old_owner_instance_id
    FOR UPDATE OF f SKIP LOCKED
  LOOP
    -- 1960 (#3440): a flip's own rewrite takes every row, as 1713 wrote it. A re-stamp the sweep asked for takes what was
    -- written since the last one that finished (before the first: since the flip), ten minutes earlier still because a
    -- store's clock is its caller's, and leaves a row under a running lease to its holder.
    SELECT r.rewritten, r.complete INTO v_result
    FROM __SCHEMA__._wh_rewrite_intake_owner(
      v_flip.old_owner_instance_id, NULL,
      CASE WHEN NOT v_flip.rewrite_pending THEN COALESCE(v_flip.restamped_to, v_flip.flipped_at) - INTERVAL '10 minutes' END,
      __SCHEMA__._wh_bulk_batch_rows(), NOT v_flip.rewrite_pending) r;
    IF v_result.complete THEN
      UPDATE __SCHEMA__.wh_partition_flips f
      SET rewrite_pending = FALSE,
          restamped_to = COALESCE(f.restamp_due_to, f.restamped_to),
          restamp_due_to = NULL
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
  '1960 (#3440): also carries out the re-stamps the safety sweep asked for (restamp_due_to), passing over rows under a '
  'running lease. '
  '1713 (#3004): goes on with the intake-owner rewrite of the flips that did not finish theirs, one batch '
  '(_wh_bulk_batch_rows) a call, and returns how many rows it rewrote. The caller calls it, each time in a transaction of '
  'its own, until it returns 0: nothing is left, or what is left is held by another session and waits for the next safety '
  'sweep.';

-- ---------------------------------------------------------------------------------------------
-- _wh_stranded_intake_owners: the former owners a waiting row still names.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('_wh_stranded_intake_owners');

-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:ARowWhoseFormerOwnerHasNoFlipRecord_IsRecoveredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:ARowNamingALiveFormerOwner_WithNoFlipRecord_IsRecoveredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:AGoneOwnersRow_BehindMoreRowsThanTheCheckReads_IsFoundThroughTheOwnerIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:TheCheck_GoesOnWhereItStopped_SoItReachesEveryRow_AndStartsAgainAtTheEndAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:ASweepWithNothingStranded_DoesNotReadTheBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperIntakeRestampTests.cs:ARowWhoseFormerOwnerHasNoFlipRecord_IsRecoveredAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_stranded_intake_owners() RETURNS UUID[]
LANGUAGE plpgsql
AS $$
DECLARE
  v_rows INTEGER := GREATEST(COALESCE(
    (SELECT s.setting_value::INTEGER FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'intake_check_rows'), 5000), 1);
  v_owners UUID[] := ARRAY(SELECT DISTINCT o.owner_instance_id FROM __SCHEMA__.wh_partition_ownership o);
  v_found UUID[] := ARRAY[]::UUID[];
  v_lane RECORD;
  v_owner UUID;
  v_setting TEXT;
  v_after UUID;
  v_next UUID;
  v_page UUID[];
BEGIN
  -- An instance that owns no partition: every row in its range is stranded, so its name alone says so. The names are read
  -- by stepping from each owner to the next in the owner-led index, one row a step. The predicates are the indexes' own
  -- (ConcurrentIndexBuild). An index that is not built is not read: without it a step would read the whole queue.
  FOR v_lane IN
    SELECT * FROM (VALUES
      ('idx_outbox_owner_intake', 'wh_outbox', 'coalesce_group IS NULL'),
      ('idx_inbox_state_owner_intake_standard', 'wh_inbox_state', 'is_event = TRUE AND priority >= 100 AND priority <= 199'),
      ('idx_inbox_state_owner_intake_background', 'wh_inbox_state', 'is_event = true AND priority > 199 AND priority <= 399'),
      ('idx_inbox_state_owner_intake_idle', 'wh_inbox_state', 'is_event = true AND priority > 399'),
      ('idx_perspective_event_owner_intake', 'wh_perspective_events', 'TRUE')
    ) AS lanes(index_name, table_name, lane)
    WHERE EXISTS (
      SELECT 1 FROM pg_index i WHERE i.indexrelid = to_regclass('__SCHEMA__.' || lanes.index_name) AND i.indisvalid)
  LOOP
    v_owner := __EMPTY_UUID__::UUID;
    LOOP
      EXECUTE format(
        'SELECT s.intake_owner FROM __SCHEMA__.%I s WHERE s.processed_at IS NULL AND %s AND s.intake_owner > $1 ORDER BY s.intake_owner LIMIT 1',
        v_lane.table_name, v_lane.lane)
      INTO v_owner USING v_owner;
      EXIT WHEN v_owner IS NULL;
      IF v_owner <> ALL(v_owners) THEN
        v_found := v_found || v_owner;
      END IF;
    END LOOP;
  END LOOP;

  -- Any other stranded row (one that names an instance which still owns other partitions, one in an inbox lane with no
  -- owner-led index, any row where those indexes are not built): the next intake_check_rows rows of each table by primary
  -- key, going on where the last sweep stopped and starting again at the end. So every row is looked at in turn, and a
  -- sweep reads the same bound however long the queue is. A row under a running lease is its holder's.
  FOR v_lane IN
    SELECT * FROM (VALUES
      ('wh_outbox', 'message_id', 'l.coalesce_group IS NULL'),
      ('wh_inbox_state', 'message_id', 'TRUE'),
      ('wh_perspective_events', 'event_work_id', 'TRUE')
    ) AS tables(table_name, key_column, intake)
  LOOP
    v_setting := 'intake_check_after_' || v_lane.table_name;
    v_after := COALESCE(
      (SELECT s.setting_value::UUID FROM __SCHEMA__.wh_settings s WHERE s.setting_key = v_setting), __EMPTY_UUID__::UUID);
    EXECUTE format(
      'WITH page AS MATERIALIZED ('
      '  SELECT l.%1$I AS id, l.intake_owner, l.partition_number %% 10000 AS partition_number,'
      '         l.processed_at IS NULL AND %2$s AND (l.instance_id IS NULL OR l.lease_expiry IS NULL OR l.lease_expiry <= clock_timestamp()) AS waiting'
      '  FROM __SCHEMA__.%3$I l WHERE l.%1$I > $1 ORDER BY l.%1$I LIMIT $2)'
      ' SELECT (SELECT p.id FROM page p ORDER BY p.id OFFSET $2 - 1 LIMIT 1),'
      '        ARRAY(SELECT DISTINCT p.intake_owner FROM page p JOIN __SCHEMA__.wh_partition_ownership o ON o.partition_number = p.partition_number'
      '              WHERE p.waiting AND p.intake_owner <> o.owner_instance_id)',
      v_lane.key_column, v_lane.intake, v_lane.table_name)
    INTO v_next, v_page USING v_after, v_rows;
    v_found := v_found || v_page;
    -- A page short of its bound reached the end: the next sweep starts at the first row again.
    v_next := COALESCE(v_next, __EMPTY_UUID__::UUID);
    IF v_next <> v_after THEN
      INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
      VALUES (v_setting, v_next::TEXT, 'string',
              '1960 (#3440): the last row the safety sweep''s check for stranded rows read; the next one goes on after it.',
              clock_timestamp(), '_wh_stranded_intake_owners')
      ON CONFLICT (setting_key) DO UPDATE SET
        setting_value = EXCLUDED.setting_value, updated_at = EXCLUDED.updated_at, updated_by = EXCLUDED.updated_by;
    END IF;
  END LOOP;

  RETURN ARRAY(SELECT DISTINCT u.owner FROM unnest(v_found) AS u(owner) ORDER BY u.owner);
END;
$$;
COMMENT ON FUNCTION __SCHEMA__._wh_stranded_intake_owners() IS
  '1960 (#3440): the instances some waiting row names as its intake owner although its partition is another''s. Found in two '
  'bounded ways: an instance that owns no partition by stepping through the owners of each owner-led intake index (one row '
  'each), and any other by the next intake_check_rows rows (setting, 5000 when it is not set) of each work table by primary '
  'key, going on where the last call stopped. Never reads a backlog. Called by wh_release_lapsed_leases only.';

-- ---------------------------------------------------------------------------------------------
-- wh_release_lapsed_leases: copied from its last word (1714), with the 1960 delta: a flip stays open until it is settled,
-- and stranded rows with no open flip are found.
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:AStoreThatCommitsAfterAFlip_IsReStampedAndClaimed_HoweverLateTheFirstSweepRunsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:AnOpenFlip_ReachesItsRow_WithoutTheBoundedCheckFindingItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:AFlipOlderThanADay_IsReStampedBeforeItsRecordIsRemovedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:AFlipInProgress_IsNotWaitedForAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeRestampSqlTests.cs:ASweepWithNothingStranded_DoesNotReadTheBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperIntakeRestampTests.cs:AStoreThatCommitsAfterAFlip_IsReStampedAndClaimed_HoweverLateTheFirstSweepRunsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_release_lapsed_leases(p_grace INTERVAL)
RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_cutoff TIMESTAMPTZ := clock_timestamp() - GREATEST(COALESCE(p_grace, INTERVAL '0'), INTERVAL '0');
  v_now TIMESTAMPTZ := NOW();
  v_released INTEGER := 0;
  v_count INTEGER;
  -- 1960 (#3440): the former owners some waiting row still names.
  v_stranded UUID[];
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
    -- it wrote the old owner, which the flip could not see.
    -- 1960 (#3440): a flip stays open until one re-stamp asked for a grace after it has finished, however late that is: by
    -- then every store that read the former owner has ended. It was looked at for two graces only, so with no sweep in
    -- them (workers paused over a long migration) the row was never taken. A record the flip itself holds is passed
    -- over, never waited for, with the rows released above held: that flip is newer than this sweep.
    UPDATE __SCHEMA__.wh_partition_flips f SET restamp_due_to = v_cutoff
    WHERE f.old_owner_instance_id = ANY(ARRAY(
      SELECT l.old_owner_instance_id FROM __SCHEMA__.wh_partition_flips l
      WHERE COALESCE(l.restamped_to, '-infinity') < l.flipped_at
      ORDER BY l.old_owner_instance_id
      FOR UPDATE OF l SKIP LOCKED));
    -- 1960 (#3440): and a former owner a waiting row names with no open flip to lead to it (its record was removed, or an
    -- earlier release settled it too soon): its whole range is re-stamped. A new record says no flip is known.
    v_stranded := __SCHEMA__._wh_stranded_intake_owners();
    UPDATE __SCHEMA__.wh_partition_flips f SET restamped_to = '-infinity', restamp_due_to = v_cutoff
    WHERE f.old_owner_instance_id = ANY(ARRAY(
      SELECT l.old_owner_instance_id FROM __SCHEMA__.wh_partition_flips l
      WHERE l.old_owner_instance_id = ANY(v_stranded)
      ORDER BY l.old_owner_instance_id
      FOR UPDATE OF l SKIP LOCKED));
    INSERT INTO __SCHEMA__.wh_partition_flips (old_owner_instance_id, flipped_at, restamped_to, restamp_due_to)
    SELECT u.owner, '-infinity', '-infinity', v_cutoff FROM unnest(v_stranded) AS u(owner) ORDER BY u.owner
    ON CONFLICT (old_owner_instance_id) DO NOTHING;
    -- 1713 (#3004): a flip whose rewrite was not finished (its process died, or it runs an older build) is finished here, a
    -- batch a tick; the coordinator goes on with the rest right after, each batch a transaction of its own. 1960 (#3440):
    -- so are the re-stamps asked for above.
    PERFORM __SCHEMA__.wh_finish_intake_rewrites();
    DELETE FROM __SCHEMA__.wh_partition_flips f
    WHERE f.old_owner_instance_id = ANY(ARRAY(
      SELECT l.old_owner_instance_id FROM __SCHEMA__.wh_partition_flips l
      WHERE l.flipped_at < clock_timestamp() - INTERVAL '1 day' AND NOT l.rewrite_pending
        AND l.restamp_due_to IS NULL AND l.restamped_to >= l.flipped_at
      ORDER BY l.old_owner_instance_id
      FOR UPDATE OF l SKIP LOCKED));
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
  'mode also re-stamps the intake owner of rows a store wrote under an instance whose partitions flipped away from it. '
  '1960 (#3440): however long after the flip, until one re-stamp asked for a grace after it has finished; and the rows of a '
  'former owner no open flip leads to, found by a bounded check (_wh_stranded_intake_owners).';
