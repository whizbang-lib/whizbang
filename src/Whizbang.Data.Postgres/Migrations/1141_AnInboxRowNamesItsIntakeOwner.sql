-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1141_AnInboxRowNamesItsIntakeOwner.sql
-- Date: 2026-12-08
-- Description: In map mode each new inbox row records the instance its partition belongs to, so a claimer's intake can
--              read its own rows first (#2958, round 6 C7, option A).
--
--              * wh_inbox_state.intake_owner: the owner of the row's partition when it was stored (a partition handing
--                over is still its old owner's). NULL in legacy mode, from a writer before this migration, for a row
--                with no partition, and for a row renumbered since; a NULL owner is read by every claimer.
--              * store_inbox_messages: resolves the owner of each partition the delivery's new rows fall in once per
--                call (one probe per distinct partition, map mode only; a read) and writes it in the insert the row
--                already takes. No write is added. The ring to the owner of a stream that had no pending row rings
--                those same owners (notify_instance_owners_with_payload's new p_owner_ids), so nothing is resolved
--                twice.
--              * The flips (wh_acknowledge_handover, wh_complete_expired_handovers) rewrite the intake owner of every
--                pending inbox row of the partitions they flip, leased or not (a leased row released later must land
--                in the new owner's window), in the flip's transaction, and record the flip in wh_partition_flips.
--              * wh_release_lapsed_leases (the maintainer's sweep, every tick): re-stamps the rows a store wrote under
--                an instance whose partitions flipped away from it within the last two graces, received since ten
--                minutes before that flip: a store that read the old owner and committed after the flip.
--              * recompute_partition_numbers clears the intake owner of each inbox row it renumbers.
--              * _wh_rewrite_intake_owner: the rewrite both use, one statement per intake lane, each reading the former
--                owner's range of that lane's index.
--
--              The owner-led intake indexes are built after the migrations (ConcurrentIndexBuild), with the claim's
--              window that reads them; until then the rewrites read the lane indexes by arrival.
--
--              Rolling deploy: an older writer stores NULL, read by every claimer. An older claim ignores the column. The
--              new parameter of notify_instance_owners_with_payload is defaulted, so every older call resolves as before.
--
--              Cost: one read per store call in map mode (the owners of its partitions); nothing written that was not
--              written before. A flip writes the rows of the partitions it moves, which it already locks; the re-stamp
--              runs only in the two graces after a flip.
--
-- Reversal: reversible (the down file restores each function's previous last word and drops the helper, the table and
--           the column)
-- Dependencies: 1140 (wh_acknowledge_handover, wh_complete_expired_handovers, wh_release_lapsed_leases), 994
--               (store_inbox_messages), 566 (notify_instance_owners_with_payload), 162 (recompute_partition_numbers),
--               565 (wh_partition_ownership)
-- Objects: intake_owner, wh_partition_flips, _wh_rewrite_intake_owner, notify_instance_owners_with_payload,
--          store_inbox_messages, wh_acknowledge_handover, wh_complete_expired_handovers, wh_release_lapsed_leases,
--          recompute_partition_numbers
-- Constants: the double-underscore tokens in this file (for example __CATEGORY_INBOX__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_inbox_state.intake_owner
-- ---------------------------------------------------------------------------------------------
ALTER TABLE __SCHEMA__.wh_inbox_state ADD COLUMN IF NOT EXISTS intake_owner UUID;

COMMENT ON COLUMN __SCHEMA__.wh_inbox_state.intake_owner IS
  '1141 (#2958): in map mode, the owner of the row''s partition when it was stored, rewritten by each flip of that '
  'partition and re-stamped by the maintainer after one; the claim''s intake reads its own rows by it. NULL (legacy '
  'mode, an older writer, no partition, renumbered) is read by every claimer.';

-- ---------------------------------------------------------------------------------------------
-- wh_partition_flips: when each instance last lost a partition, for the re-stamp.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_partition_flips (
  old_owner_instance_id UUID PRIMARY KEY,
  flipped_at TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_partition_flips IS
  '1141 (#2958): the last time each instance''s partitions flipped away from it (wh_acknowledge_handover, '
  'wh_complete_expired_handovers). The maintainer''s re-stamp (wh_release_lapsed_leases) reads the rows a store wrote '
  'under that instance around then. Written only by a flip, never on a hot path; a row older than a day is removed by '
  'the next re-stamp.';

-- ---------------------------------------------------------------------------------------------
-- _wh_rewrite_intake_owner: a former owner's pending inbox rows take their partition's owner.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('_wh_rewrite_intake_owner');

-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:Ack_RewritesTheIntakeOwnerOfEveryPendingRowOfTheMovedPartitions_LeasedOrNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:AStoreThatCommitsAfterAFlip_LeavesItsRowUnderTheOldOwner_UntilTheMaintainersSweepReStampsItAsync</tests>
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

  RETURN v_rewritten;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_rewrite_intake_owner(UUID, INTEGER[], TIMESTAMPTZ) IS
  '1141 (#2958): p_from''s pending inbox rows (in p_partitions, received at or after p_since, each when given) whose '
  'partition p_from no longer owns take that partition''s owner as their intake owner, leased or not. One statement per '
  'intake lane, each read from p_from''s range of the lane''s index. Returns how many rows it rewrote. Called by the flips '
  'and the maintainer''s re-stamp; never on a hot path.';

-- ---------------------------------------------------------------------------------------------
-- notify_instance_owners_with_payload: copied from its last word (566), with the 1141 delta: the owners a caller resolved.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('notify_instance_owners_with_payload');

-- <docs>fundamentals/workers/instance-liveness</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveDoorbellCostSqlTests.cs:NotifyOwners_ManyOwners_JudgesLivenessOnceNotPerOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveDoorbellCostSqlTests.cs:NotifyOwners_ALiveOwnerDraining_IsSuppressed_ButADeadOneIsRungAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/NotifyKindAndPayloadSqlTests.cs:NotifyInstanceOwners_KindAndPayloadAreIndependent_PayloadReachesTheWire_KindKeysTheStateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LivenessRuleReadersSqlTests.cs:NotifyOwners_TargetsOnlyInstancesTheRuleCallsLiveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkQueueBacklogCostSqlTests.cs:CompletePerspective_ReadsWhatItsBatchHolds_NotTheBacklogAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:WakeUp_RingsThePartitionsOwner_NotTheStoredOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:WakeUp_ForAStreamTheLedgerNeverHeld_RingsTheOwnerOfItsComputedPartitionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ClaimPathsDecideThroughTheOwnershipTableGuardTests.cs:TheWakeUp_RoutesByTheOwnershipTableInMapModeAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerCharacterizationSqlTests.cs:Store_InMapMode_RingsThePartitionsOwnerOnce_AndNoOtherAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.notify_instance_owners_with_payload(
  p_kind TEXT,
  p_payload TEXT,
  p_stream_ids UUID[],
  -- 1141 (#2958): in map mode, the owners the caller already resolved for these streams (the inbox store resolves each
  -- new row's partition owner for its intake owner); rung as given instead of resolved again. NULL resolves as before.
  p_owner_ids UUID[] DEFAULT NULL
) RETURNS VOID AS $$
DECLARE
  v_unclaimed_streams UUID[];
  v_active_count INTEGER;
  v_debounce INTEGER;
  -- 369: the live instances in instance id order, read once; element n + 1 is the instance of rank n.
  v_live UUID[];
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
BEGIN
  SELECT COALESCE(
    (SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings
     WHERE setting_key = 'notify_debounce_seconds'), 7)
  INTO v_debounce;

  -- 369: one read of the liveness rule (317) for the whole call. The rule reads pg_locks, whose cost grows with the
  -- server's connection limit; judged per target, it was planned and run again for every owner rung.
  SELECT COALESCE(array_agg(l.instance_id ORDER BY l.instance_id), ARRAY[]::UUID[])
  INTO v_live
  FROM __SCHEMA__.wh_live_instance_ids() l;

  -- 566 (#2554): in map mode the wake-up goes to the instance the published map names for each stream's partition,
  -- the only instance that may claim it (wh_i_own): the ledger's number for a stream it holds, compute_partition for one
  -- it has never held, as below. A partition handing over is owned by its old owner until the flip, so it is rung. Every
  -- kind takes this path, signals included, and a partition with no owner (no map published yet) rings no one.
  IF v_map AND p_owner_ids IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_notify_debounced_for(t.owner_instance_id, p_kind, p_payload, v_debounce,
                                               t.owner_instance_id = ANY(v_live))
    FROM (SELECT DISTINCT o.owner_instance_id FROM unnest(p_owner_ids) AS o(owner_instance_id)
          WHERE o.owner_instance_id IS NOT NULL) t;
    RETURN;
  END IF;
  IF v_map THEN
    PERFORM __SCHEMA__._wh_notify_debounced_for(t.owner_instance_id, p_kind, p_payload, v_debounce,
                                               t.owner_instance_id = ANY(v_live))
    FROM (
      SELECT DISTINCT o.owner_instance_id
      FROM unnest(p_stream_ids) AS s
      JOIN __SCHEMA__.wh_partition_ownership o
        ON o.partition_number = COALESCE(
             (SELECT ast.partition_number FROM __SCHEMA__.wh_active_streams ast WHERE ast.stream_id = s),
             __SCHEMA__.compute_partition(s)) % 10000
    ) t;
    RETURN;
  END IF;

  -- Step 1 (unchanged targeting): per-owner notify for streams in wh_active_streams.
  PERFORM __SCHEMA__._wh_notify_debounced_for(a.assigned_instance_id, p_kind, p_payload, v_debounce,
                                             a.assigned_instance_id = ANY(v_live))
  FROM (
    SELECT DISTINCT assigned_instance_id
    FROM __SCHEMA__.wh_active_streams
    WHERE stream_id = ANY(p_stream_ids)
      AND assigned_instance_id IS NOT NULL
  ) a;

  -- Step 2 (unchanged targeting): deterministic-target notify for unclaimed streams.
  -- 536: one probe of each stream's ledger row (a NOT EXISTS here was planned as an anti join that hashed the whole
  -- ledger for a large batch).
  SELECT ARRAY_AGG(s) INTO v_unclaimed_streams
  FROM unnest(p_stream_ids) AS s
  LEFT JOIN LATERAL (
    SELECT 1 AS owned
    FROM __SCHEMA__.wh_active_streams a
    WHERE a.stream_id = s
      AND a.assigned_instance_id IS NOT NULL
    LIMIT 1
  ) c ON TRUE
  WHERE c.owned IS NULL;

  IF v_unclaimed_streams IS NULL OR cardinality(v_unclaimed_streams) = 0 THEN
    RETURN;
  END IF;

  v_active_count := cardinality(v_live);

  IF v_active_count = 0 THEN
    RETURN;
  END IF;

  -- The partition number is COMPUTED, never read from a queue table (see 317 and its predecessors): the stream
  -- ledger's number first, compute_partition only for a stream the ledger has never held, so the doorbell wakes the
  -- instance the claim itself routes the stream to. A doorbell kind other than these three (schedule) and a signal's
  -- wire name reach no branch, as before. Every target here is live by construction.
  -- 566 (#2554, #2558): the target is the partition's owner in the published map (wh_partition_ownership, written from
  -- the map with every publish), the instance the legacy claim's map-aware rank (wh_partition_in_share) routes the
  -- stream to, when that owner is live. Only a partition with no live owner in the map (none published yet, or its
  -- owner gone before the next publish) falls back to the live list's residue, the rank a claimer with no valid map
  -- takes. One primary-key probe per unclaimed stream.
  IF p_kind IN (__CATEGORY_OUTBOX__, __CATEGORY_INBOX__, __CATEGORY_PERSPECTIVE__) THEN
    PERFORM __SCHEMA__._wh_notify_debounced_for(targets.target_instance_id, p_kind, p_payload, v_debounce, true)
    FROM (
      SELECT DISTINCT COALESCE(o.owner_instance_id, v_live[1 + (sp.partition_number % v_active_count)]) AS target_instance_id
      FROM (
        SELECT COALESCE(
                 (SELECT ast.partition_number
                  FROM __SCHEMA__.wh_active_streams ast
                  WHERE ast.stream_id = s),
                 __SCHEMA__.compute_partition(s)) AS partition_number
        FROM unnest(v_unclaimed_streams) AS s
      ) AS sp
      LEFT JOIN __SCHEMA__.wh_partition_ownership o
        ON o.partition_number = sp.partition_number % 10000
       AND o.owner_instance_id = ANY(v_live)
    ) AS targets
    -- A number outside 0..count-1 (only a negative stored partition) matched no rank before and rings no one now.
    WHERE targets.target_instance_id IS NOT NULL;
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.notify_instance_owners_with_payload(TEXT, TEXT, UUID[], UUID[]) IS
'Instance-routed NOTIFY emission with doorbell debounce (slice 27 + v0.685 + 130, kind split from payload in 141). 369: the live instances are read once per call, and each target''s liveness and the deterministic rank come from that read (the rule reads pg_locks, so judging it per target cost a plan and a pg_locks read per owner). Per-owner for pinned streams; rank-deterministic for unclaimed outbox/inbox/perspective streams, where the partition number is the stream ledger''s, else computed through compute_partition, never read out of a queue table. Every emission goes through _wh_notify_debounced_for(instance, p_kind, p_payload, window, live). Signals call this form with their wire name as both, and reach only the per-owner path. 536: an unclaimed stream is found by one probe of its ledger row, never by a pass over the ledger. 566 (#2554, #2555): with the service''s switch on (wh_partition_ownership_by_map), decided through wh_i_own alone. 1141 (#2958): '
  'p_owner_ids, in map mode, are the owners the caller resolved (the inbox store''s intake owners), rung as given.';


-- ---------------------------------------------------------------------------------------------
-- store_inbox_messages: copied from its last word (994), with the 1141 delta: each new row names its intake owner.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/work-coordinator/handler-commit#lock-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CompositeCommitLockOrderSqlTests.cs:ConcurrentCompositeCommits_WhoseChildrenShareStreamsInOppositeOrders_BothCommitWithoutADeadlockAsync</tests>
-- <docs>resilience/stream-integrity#remembered-but-missing</docs>
-- <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DerivedIdCollisionSqlTests.cs:Inbox_ARedeliveryWithTheSameFingerprint_IsCountedAndSilentAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DerivedIdCollisionSqlTests.cs:Inbox_ADifferentEmissionUnderASeenId_IsDeadLettered_AndTheRestOfTheDeliveryIsStoredAsync</tests>
-- <docs>messaging/transports/transport-consumer#batch-handler</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStoreInboxMessagesTests.cs:SingleMessage_StoresInboxAndDedupAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStoreInboxMessagesTests.cs:DuplicateMessageId_SecondCallNoOpsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredDeadLetterReentrySqlTests.cs:ARecoveredMessage_IsStoredInTheSameWorkShapeAsADeliveryOfTheSameEnvelopeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDiscardedOnReceiveSqlTests.cs:AMessageDiscardedOnReceive_IsStoredSettled_WithItsReason_AndNeverClaimedOrCopiedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs:ARepairedEvent_DeduplicationRemembers_TheStoreLost_IsRestored_AndTheBucketHealsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs:ARestoredEvent_IsStoredStateOnly_SoTriggerReceptorsThatRanOnItsFirstArrivalDoNotRunAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs:ADuplicateOfAStoredEvent_IsStillDropped_EvenAsRepairTrafficAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs:OrdinaryTraffic_DeduplicationRemembers_TheStoreLost_IsDroppedAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs:ARepairedEvent_StillPendingInTheInbox_IsNotStoredTwiceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs:ARepairedEphemeralEvent_IsNotRestoredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs:ARepairedEvent_OnAStreamWhoseEarlierHistoryWasTruncated_IsRefused_AndReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDiscardedOnReceiveKeepsNoBodySqlTests.cs:AMessageDiscardedOnReceive_IsStoredWithoutItsBody_AndIsStillADuplicateOnRedeliveryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDiscardedOnReceiveKeepsNoBodySqlTests.cs:AMessageDiscardedOnReceive_RedeliveredForProcessing_IsStillADuplicate_AndNotDispatchedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDiscardedOnReceiveKeepsNoBodySqlTests.cs:AnOrdinaryArrival_KeepsItsBodyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDiscardedOnReceiveKeepsNoBodySqlTests.cs:ADiscardedRedelivery_OfAProcessedMessage_LeavesItsStoredBodyAloneAsync</tests>
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Purge_KeepsTheBucketCarried_AndARedeliveryOfThePurgedStreamIsRefusedAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapStoreSqlTests.cs:StoreInbox_InMapMode_RecordsTheStreamWithoutAnOwnerAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveOriginVersionSqlTests.cs:Store_RecordsTheOriginVersion_AndNoneFromAnOlderProducerAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#dispatch-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FetchInboxBatchStreamOrderSqlTests.cs:Commands_AreFetchedInTheOrderTheyArrived_NotByIdAsync</tests>
-- <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGapWaitSqlTests.cs:Store_RecordsThePredecessorAndTheWait_AndNothingForTheNormalFlowAsync</tests>
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:InboxAppend_ARepairChildOfAStreamArchivedUnderRefuse_IsSettledAsRefused_NotDeadLetteredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:InboxAppend_ARepairChildOfAStreamArchivedUnderAutoRestore_StillQueuesTheRestoreAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:Store_InMapMode_RecordsEachRowsPartitionOwner_AsItsIntakeOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:Store_InLegacyMode_RecordsNoIntakeOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerCharacterizationSqlTests.cs:Store_InMapMode_RingsThePartitionsOwnerOnce_AndNoOtherAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.store_inbox_messages(
  p_messages JSONB,
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER
) RETURNS TABLE(
  message_id UUID,
  stream_id UUID,
  was_newly_created BOOLEAN
) AS $$
#variable_conflict use_column
DECLARE
  c_field_flags CONSTANT TEXT := __ENVELOPE_FIELD_FLAGS__;
  v_msg RECORD;
  v_partition INTEGER;
  v_observations INTEGER;  -- 1 on first sight; N on the Nth redelivery
  v_probed_streams UUID[] := ARRAY[]::UUID[];
  v_empty_inbox_streams UUID[] := ARRAY[]::UUID[];
  v_notify_inbox_streams UUID[] := ARRAY[]::UUID[];
  v_is_new BOOLEAN;           -- 236: a first arrival, or a recovery that claimed its dead letter
  v_claimed INTEGER;          -- 236: rows the recovery claim or the message insert touched
  v_settled BOOLEAN;          -- 242: the consumer skipped it on receive, so the row is stored already settled
  -- 252 (#1843): the flags of events integrity never counts, so their absence from the store is no gap.
  c_flag_superseding CONSTANT INTEGER := 128;  -- 295: EventFlags.Superseding (1 << 7)
  c_flags_never_repaired CONSTANT INTEGER := 8 | 32;  -- EventFlags.Ephemeral (1 << 3) | EventFlags.AtMostOnce (1 << 5)
  v_restore BOOLEAN;          -- 252: repair traffic deduplication remembers and the store lost, stored again as state only
  v_refusal TEXT;             -- 252: why such a child is refused instead, stored settled with the reason
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  -- 576 (#2551): one arrival per element, in the order the delivery lists them.
  v_arrivals BIGINT[];
  -- 927/928 (#2832): the fingerprint the deduplication row was first written with, returned by its upsert.
  v_seen_fingerprint INTEGER;
  v_collision TEXT;
  -- 994 (#2896): the streams to pin, with the partition of the first message stored on each, written after the loop.
  v_pin_streams UUID[] := ARRAY[]::UUID[];
  v_pin_partitions INTEGER[] := ARRAY[]::INTEGER[];
  -- 1141 (#2958): in map mode, the owner of each partition this delivery's new rows fall in, read once per call, one
  -- probe per distinct partition: each row records it as its intake owner, and the ring targets the same owners.
  v_owner_partitions INTEGER[];
  v_owner_ids UUID[];
  v_intake_owner UUID;
  v_notify_owners UUID[] := ARRAY[]::UUID[];
BEGIN
  IF jsonb_array_length(p_messages) = 0 THEN RETURN; END IF;

  -- 576 (#2551): the delivery's arrivals, taken in its order before the inserts, which run in lock order.
  v_arrivals := ARRAY(
    SELECT nextval('__SCHEMA__.wh_inbox_arrival_seq') FROM generate_series(1, jsonb_array_length(p_messages)) AS g(n) ORDER BY g.n);

  -- 1141 (#2958): the intake owners, resolved once for the delivery (a read; the value rides the insert below). A
  -- message discarded on receive is stored settled and needs none.
  IF v_map THEN
    SELECT array_agg(o.partition_number), array_agg(o.owner_instance_id)
      INTO v_owner_partitions, v_owner_ids
    FROM __SCHEMA__.wh_partition_ownership o
    WHERE o.partition_number IN (
      SELECT DISTINCT __SCHEMA__.compute_partition((e.elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID, p_partition_count) % 10000
      FROM jsonb_array_elements(p_messages) AS e(elem)
      WHERE e.elem->>__ENVELOPE_FIELD_STREAM_ID__ IS NOT NULL
        AND NULLIF(e.elem->>'DiscardedOnReceive', '') IS NULL);
  END IF;

  FOR v_msg IN
    SELECT
      (elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID as msg_id,
      elem->>'HandlerName' as handler_name,
      elem->>'EnvelopeType' as envelope_type,
      elem->>'MessageType' as message_type,
      -- 368: a message the consumer discarded on receive keeps no body. Nothing reads a settled row's envelope or
      -- metadata (it is never claimed, copied, dispatched or dead-lettered, and deduplication is answered by
      -- wh_message_deduplication), so both are left unread here and stored empty by the COALESCE in the insert.
      CASE WHEN NULLIF(elem->>'DiscardedOnReceive', '') IS NULL THEN elem->'Envelope' END as envelope_data,
      CASE WHEN NULLIF(elem->>'DiscardedOnReceive', '') IS NULL THEN elem->'Metadata' END as metadata,
      elem->'Scope' as scope,
      (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID as stream_id,
      (elem->>'IsEvent')::BOOLEAN as is_event,
      -- 149: the effective priority the consumer classified; zero (undeclared) and an absent field read as standard.
      COALESCE(NULLIF((elem->>'Priority')::INTEGER, 0), 150) as priority,
      -- EventFlags (062): same read as store_outbox_messages so collective events delivered
      -- cross-service via the inbox also route to the __collective__ sink. 232 (#1612): every bit of a name list.
      CASE
        WHEN elem->>c_field_flags IS NULL OR elem->>c_field_flags = '' THEN 0
        WHEN elem->>c_field_flags ~ '^[0-9]+$' THEN (elem->>c_field_flags)::INTEGER
        ELSE __SCHEMA__._wh_event_flags_from_names(elem->>c_field_flags)
      END as flags,
      -- 146 (#727): a zero GUID is "unknown", not a producer; COALESCE below then falls back to this service.
      NULLIF((elem->>'SourceServiceId')::UUID, __EMPTY_UUID__::UUID) as source_service_id,
      (elem->>'SourceCommitSequence')::BIGINT as source_commit_sequence,
      -- 913 (#2800): the version the origin appended the event at; absent (an older producer or consumer build) and zero
      -- read as NULL: no origin version.
      NULLIF((elem->>'SourceStreamVersion')::BIGINT, 0) as source_stream_version,
      -- 852 (#1627): what an order-critical event waits for, as the consumer decided on receive: the producer's
      -- predecessor and the longest wait. Absent (the normal flow, an older consumer build) reads as NULL: no wait.
      NULLIF((elem->>'PredecessorCommitSequence')::BIGINT, 0) as source_predecessor_sequence,
      NULLIF((elem->>'PredecessorWaitMilliseconds')::INTEGER, 0) as predecessor_wait_ms,
      -- 236 (#1664): set only by dead-letter recovery, naming the dead-letter row the message re-enters from.
      (elem->>'RecoveredFromDeadLetterId')::UUID as recovered_from,
      -- 242 (#1720): set by a consumer that skipped the message on receive, naming why.
      NULLIF(elem->>'DiscardedOnReceive', '') as discarded_on_receive,
      -- 252 (#1843): set on the children of a redelivery that repair or an operator asked for.
      COALESCE((elem->>'RestoreIfMissing')::BOOLEAN, false) as restore_if_missing,
      -- 576 (#2551): the element's place in the delivery.
      listed.position as arrival_ordinal,
      -- 928 (#2832): the fingerprint of the inputs the id was derived from (the envelope's 'dfp'); NULL for a minted id
      -- and from a producer built before it. The element itself, for a dead letter.
      (elem->'Envelope'->>'dfp')::INTEGER as derivation_fingerprint,
      elem as element
    FROM jsonb_array_elements(p_messages) WITH ORDINALITY AS listed(elem, position)
    ORDER BY (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID NULLS FIRST, (elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID
  LOOP
    -- 236 (#1664): dead-letter recovery re-enters a message HERE, as one more arrival, so every arrival rule
    -- applies to it unchanged. Three things differ, and only for a row that names its dead letter:
    --   1. it claims that dead letter first (Recovering), in this transaction, so two recoveries of one row
    --      cannot both re-enter it, and a dead letter whose message is still in the inbox is left alone;
    --   2. a recovered id is usually already in wh_message_deduplication, so the observation is still counted
    --      below (poison bounding keeps working) but the message is not dropped as a duplicate;
    --   3. the work-state row carries the dead-letter id, so the completion settles the dead letter
    --      (process_inbox_completions) instead of recovery declaring it Recovered before anything ran.
    -- The attempts budget is refunded because the row is new: attempts starts at 0 as for every arrival.
    IF v_msg.recovered_from IS NOT NULL THEN
      UPDATE __SCHEMA__.wh_dead_letters dl
      SET recovery_status = 1,                  -- Recovering, until the inbox completes the message
          recovery_attempts = dl.recovery_attempts + 1,
          last_recovery_at = p_now
      WHERE dl.dead_letter_id = v_msg.recovered_from
        AND dl.source_id = v_msg.msg_id
        AND dl.recovery_status NOT IN (1, 2, 3, 4)  -- not already Recovering, HoldForReview, Recovered, PermanentlyFailed
        AND dl.recovered_at IS NULL
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_inbox i WHERE i.message_id = v_msg.msg_id);
      GET DIAGNOSTICS v_claimed = ROW_COUNT;
      IF v_claimed = 0 THEN
        CONTINUE;  -- claimed by another recovery, already settled, or the message is still in the inbox
      END IF;
    END IF;

    -- 121: DO UPDATE (was DO NOTHING) so a redelivery is COUNTED rather than silently swallowed.
    -- RETURNING gives the post-write count on both arms, so newness is read from the value
    -- (= 1) instead of from ROW_COUNT, which DO UPDATE would report as 1 either way.
    -- 928 (#2832): the first arrival's derivation fingerprint is written with the row, and the upsert returns the one the
    -- row holds, so a redelivery is compared at no extra read.
    INSERT INTO __SCHEMA__.wh_message_deduplication AS dedup
      (message_id, first_seen_at, observation_count, derivation_fingerprint)
    VALUES (v_msg.msg_id, p_now, 1, v_msg.derivation_fingerprint)
    ON CONFLICT ON CONSTRAINT wh_message_deduplication_pkey DO UPDATE
      SET observation_count = dedup.observation_count + 1
    RETURNING dedup.observation_count, dedup.derivation_fingerprint INTO v_observations, v_seen_fingerprint;

    -- 928 (#2832): an id seen before is a redelivery when its derivation fingerprint is the one first seen, and stays the
    -- counted, silent duplicate it was. A different fingerprint is another emission that derived the same id: dropping it
    -- as a duplicate would lose it, so it is dead-lettered (reason 34, DerivedIdCollision, held for review) and the rest
    -- of the delivery is stored. A delivery is never awaited, so nothing is raised. Either side without a fingerprint (a
    -- minted id, an older producer or consumer) is deduplicated as before, and so is a dead letter's recovery, which an
    -- operator asked for. The stored message's type is read only on a collision.
    IF v_observations > 1
       AND v_msg.recovered_from IS NULL
       AND v_msg.derivation_fingerprint IS NOT NULL
       AND v_seen_fingerprint IS NOT NULL
       AND v_seen_fingerprint <> v_msg.derivation_fingerprint THEN
      v_collision := __SCHEMA__._wh_derived_id_collision_text(
        v_msg.msg_id,
        COALESCE((SELECT i.message_type FROM __SCHEMA__.wh_inbox i WHERE i.message_id = v_msg.msg_id), 'a message already handled'),
        v_seen_fingerprint, v_msg.message_type, v_msg.derivation_fingerprint);
      PERFORM __SCHEMA__._wh_report_derived_id_collision(__CATEGORY_INBOX__, v_msg.msg_id, v_collision);
      PERFORM __SCHEMA__._wh_dead_letter_refused_collision('wh_inbox', v_msg.element, v_collision, p_instance_id);
      CONTINUE;
    END IF;

    -- 252 (#1843): for repair traffic deduplication is checked against the event store, not trusted alone. The
    -- deduplication row is written on receipt and the event-store row can be lost afterwards (a failed fan-out in an
    -- older version, manual cleanup, a store restored from an older backup while deduplication survived), and then
    -- every redelivery repair asked for was dropped here, so the bucket never healed and repair asked forever. A
    -- repair child whose id was seen, that is an event integrity counts, and that neither the event store nor the
    -- inbox holds, is stored again. Its envelope is marked state only: deduplication remembers the message, so the
    -- reactions to it had their chance, and repair restores state, never a second reaction. One case is refused: a
    -- stream whose lowest stored version is above 1 had its earlier history truncated here (wh_truncate_stream_prefix
    -- keeps a stream's deduplication rows precisely so a redelivered copy is not stored below the truncation point),
    -- and a lost event cannot be told from a truncated one. The refused child is stored settled with the reason,
    -- which the redelivery's reconciliation reads (wh_reconcile_redelivered_bundle) to report the bucket once as one
    -- repair cannot change. A child the store or the inbox still holds is a duplicate, as before.
    v_restore := FALSE;
    v_refusal := NULL;
    -- 454 (#2350): a copy of a superseding key that a newer copy already held here supersedes is never stored: stored,
    -- it would sit above the newest by version and be applied after it. It is settled as satisfied, the redelivery's
    -- reconciliation reads it as present, and nothing claims, copies or applies it. This holds for a copy arriving for
    -- the first time, by any path (a live receive out of the origin's order, an integrity or an operator redelivery),
    -- and for a repair child deduplication remembers and the store lost. Newer is the origin's order
    -- (_wh_supersedes); without the origin's sequence on both copies nothing is refused, as before.
    -- 460 (#2363): a purged stream stays purged. Its digest is carried and its purge marker is its tombstone, so a
    -- redelivered event of it (repair or operator traffic) is refused, settled with the reason, whether deduplication
    -- remembers it or not (the purge removed its deduplication rows).
    IF v_msg.restore_if_missing
       AND v_msg.recovered_from IS NULL
       AND v_msg.discarded_on_receive IS NULL
       AND COALESCE(v_msg.is_event, false)
       AND v_msg.stream_id IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = v_msg.msg_id)
       AND EXISTS (
         SELECT 1 FROM __SCHEMA__.wh_stream_purge_markers pm
         WHERE pm.stream_id = v_msg.stream_id AND pm.perspective_name = '*') THEN
      v_refusal := __REPAIR_REFUSED_PURGED__;
    -- 855 (#2722): a stream archived here under a type that refuses an append (AppendToArchived Refuse) cannot take a
    -- redelivered event either. The emit chain refused it later and dead-lettered it with StreamArchived for an operator
    -- to review, and the repair's answer read as a bucket that still had something to bring, so the row spent its
    -- attempts and ended exhausted while each attempt added dead letters. A repair child of such a stream is refused here,
    -- settled with the reason, which the answer record reads (wh_integrity_record_bundle_answer_healing_archived). The
    -- lifecycle probe is one primary-key read, and only repair children the store does not hold reach it. A type that
    -- restores on append (AutoRestore) keeps its path: the restore runs and the repair is appended after it.
    ELSIF v_msg.restore_if_missing
       AND v_msg.recovered_from IS NULL
       AND v_msg.discarded_on_receive IS NULL
       AND COALESCE(v_msg.is_event, false)
       AND v_msg.stream_id IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = v_msg.msg_id)
       AND EXISTS (
         SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle sl
         WHERE sl.stream_id = v_msg.stream_id AND sl.state = 'Archived' AND sl.sealed_at IS NULL)
       AND EXISTS (
         SELECT 1 FROM __SCHEMA__._wh_archived_stream_refusals(ARRAY[v_msg.msg_id], ARRAY[v_msg.stream_id]) ar
         WHERE ar.append_policy = 'Refuse') THEN
      v_refusal := __REPAIR_REFUSED_ARCHIVED__;
    ELSIF v_msg.recovered_from IS NULL
       AND v_msg.discarded_on_receive IS NULL
       AND COALESCE(v_msg.is_event, false)
       AND v_msg.stream_id IS NOT NULL
       AND COALESCE(v_msg.flags, 0) & c_flag_superseding <> 0
       AND v_msg.metadata ->> 'sk' IS NOT NULL
       AND (v_observations = 1
            OR (v_msg.restore_if_missing
                AND COALESCE(v_msg.flags, 0) & c_flags_never_repaired = 0
                AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = v_msg.msg_id)
                AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_inbox i WHERE i.message_id = v_msg.msg_id)))
       AND EXISTS (
         SELECT 1 FROM __SCHEMA__.wh_event_store n
         WHERE n.stream_id = v_msg.stream_id
           AND n.supersede_key = v_msg.metadata ->> 'sk'
           AND COALESCE(n.supersede_group, n.event_type)
               = COALESCE(v_msg.metadata ->> 'sg', __SCHEMA__.normalize_event_type(v_msg.message_type))
           AND __SCHEMA__._wh_supersedes(n.origin_service_id, n.origin_commit_sequence, n.version,
                                        v_msg.source_service_id, NULLIF(v_msg.source_commit_sequence, 0), 2147483647)) THEN
      v_refusal := __REPAIR_SATISFIED_SUPERSEDED__;
    ELSIF v_observations > 1
       AND v_msg.restore_if_missing
       AND v_msg.recovered_from IS NULL
       AND v_msg.discarded_on_receive IS NULL
       AND COALESCE(v_msg.is_event, false)
       AND v_msg.stream_id IS NOT NULL
       AND COALESCE(v_msg.flags, 0) & c_flags_never_repaired = 0
       AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = v_msg.msg_id)
       AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_inbox i WHERE i.message_id = v_msg.msg_id) THEN
      IF (SELECT MIN(es.version) FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = v_msg.stream_id) > 1 THEN
        v_refusal := __REPAIR_REFUSED_TRUNCATED__;
      ELSE
        v_restore := TRUE;
      END IF;
    END IF;

    -- 236: a recovery that claimed its dead letter stores the message whatever the count says.
    -- 252: and so does a repair child restored or refused above.
    v_is_new := v_observations = 1 OR v_msg.recovered_from IS NOT NULL OR v_restore OR v_refusal IS NOT NULL;
    -- 242 (#1720): a message the consumer skipped on receive (no local consumer, directed at another service, this
    -- service's own echo, an event of an unknown type) is stored like every arrival, so the skip is durable and
    -- inspectable, but already settled: processed, Stored and Published, the reason in its error column. Nothing
    -- claims, copies or dispatches a processed row, so it rings no doorbell, pins no stream and is not new work.
    -- 252: a refused repair child is stored settled the same way.
    v_settled := v_msg.discarded_on_receive IS NOT NULL OR v_refusal IS NOT NULL;
    IF v_is_new THEN
      IF v_msg.stream_id IS NOT NULL THEN
        v_partition := __SCHEMA__.compute_partition(v_msg.stream_id, p_partition_count);
      ELSE
        v_partition := NULL;
      END IF;
      -- 1141 (#2958): the owner of the row's partition (handing over: still its old owner, until the flip rewrites it).
      -- NULL in legacy mode and for a row with no partition, which every claimer reads.
      v_intake_owner := CASE WHEN v_map AND v_partition IS NOT NULL
                             THEN v_owner_ids[array_position(v_owner_partitions, v_partition % 10000)] END;

      -- 114: emptiness probe, see store_outbox_messages; inbox pending = not processed
      -- and schedule-eligible (the drain-fetch predicate minus the lease dimension).
      IF NOT v_settled AND v_msg.stream_id IS NOT NULL AND NOT (v_msg.stream_id = ANY(v_probed_streams)) THEN
        v_probed_streams := array_append(v_probed_streams, v_msg.stream_id);

        -- 162: all three columns are work state now, so the probe reads the narrow table.
        --
        -- The ORDER BY is the remedy from 160 and 161, applied here BEFORE it bites rather than
        -- after. This is the third instance of the same shape: an emptiness probe by stream id with
        -- processed_at IS NULL under a bare LIMIT 1. The planner prices a sequential scan as though
        -- the first row it reads will match, because that predicate is true of nearly every row in
        -- a table carrying a backlog, and on a stream whose work is all done there is no match at
        -- all, so it reads the whole table. Ordering by the index key removes that plan instead of
        -- out-costing it, and stream_id is pinned by the equality so it changes no result. received_at
        -- is in the clause because ordering by stream_id alone is dropped as redundant.
        PERFORM 1 FROM __SCHEMA__.wh_inbox_state ist
          WHERE ist.stream_id = v_msg.stream_id
            AND ist.processed_at IS NULL
            AND (ist.scheduled_for IS NULL OR ist.scheduled_for <= p_now)
          ORDER BY ist.stream_id, ist.received_at
          LIMIT 1
          FOR SHARE OF ist SKIP LOCKED;   -- 140: a locked pending row is being completed; treat as empty and ring
        IF NOT FOUND THEN
          v_empty_inbox_streams := array_append(v_empty_inbox_streams, v_msg.stream_id);
        END IF;
      END IF;

      -- 162: the message row and its claim state are two inserts now. Both carry a DO NOTHING
    -- conflict clause, so the pair is idempotent under the redelivery this function exists to
    -- absorb: a duplicate leaves the existing message AND its existing claim state untouched,
    -- rather than resetting a lease some instance is holding.
    INSERT INTO __SCHEMA__.wh_inbox (
      message_id,
      handler_name,
      message_type,
      event_data,
      metadata,
      scope,
      stream_id,
      is_event,
      flags,
      received_at,
      source_service_id,
      source_commit_sequence,
      priority,
      arrival_position,
      source_predecessor_sequence,
      predecessor_wait_ms,
      source_stream_version
    ) VALUES (
      v_msg.msg_id,
      v_msg.handler_name,
      v_msg.message_type,
      -- 252: a restored repair child is state only ('sto', the envelope's StateOnly on the wire).
      CASE WHEN v_restore
        THEN jsonb_set(COALESCE(v_msg.envelope_data, '{}'::jsonb), ARRAY['sto'], 'true'::jsonb)
        ELSE COALESCE(v_msg.envelope_data, '{}'::jsonb)
      END,
      COALESCE(v_msg.metadata, '{}'::jsonb),
      COALESCE(v_msg.scope, 'null'::jsonb),
      v_msg.stream_id,
      COALESCE(v_msg.is_event, false),
      COALESCE(v_msg.flags, 0),
      p_now,
      COALESCE(v_msg.source_service_id, (SELECT service_id FROM __SCHEMA__.wh_service_config LIMIT 1)),
      COALESCE(v_msg.source_commit_sequence, 0),
      v_msg.priority,
      v_arrivals[v_msg.arrival_ordinal],
      -- 852 (#1627): a wait needs both halves; a row with only one waits for nothing.
      CASE WHEN v_msg.predecessor_wait_ms > 0 THEN v_msg.source_predecessor_sequence END,
      CASE WHEN v_msg.source_predecessor_sequence IS NOT NULL THEN v_msg.predecessor_wait_ms END,
      -- 913 (#2800): written by the insert that already writes the row.
      v_msg.source_stream_version
    )
    ON CONFLICT ON CONSTRAINT wh_inbox_pkey DO NOTHING;
    -- 236: a recovery that lost the race to a concurrent arrival of the same id hands its dead letter back,
    -- so the dead letter is never left Recovering behind a row that does not name it.
    GET DIAGNOSTICS v_claimed = ROW_COUNT;
    IF v_claimed = 0 AND v_msg.recovered_from IS NOT NULL THEN
      UPDATE __SCHEMA__.wh_dead_letters dl
      SET recovery_status = 0
      WHERE dl.dead_letter_id = v_msg.recovered_from AND dl.recovery_status = 1;
      CONTINUE;
    END IF;
    -- 252: a restore that lost the race to a concurrent arrival of the same id leaves that arrival as it is.
    IF v_claimed = 0 AND v_restore THEN
      CONTINUE;
    END IF;

    -- The lease row, unleased and unattempted. A message with no lease row can never be claimed and
    -- would fail silently, so this insert is not optional bookkeeping: it is what makes the message
    -- visible to the claim at all.
    INSERT INTO __SCHEMA__.wh_inbox_state (
      message_id, stream_id, received_at, partition_number, priority, is_event,
      status, processed_at, instance_id, lease_expiry, attempts, recovered_from_dead_letter_id, error, intake_owner
    ) VALUES (
      v_msg.msg_id,
      v_msg.stream_id,
      p_now,
      v_partition,
      v_msg.priority,
      COALESCE(v_msg.is_event, false),
      CASE WHEN v_settled THEN 1 | 4 ELSE 1 END,  -- Stored flag; 242: and Published, for a row settled on receive
      CASE WHEN v_settled THEN p_now END,          -- 242: a settled row is processed as it arrives
      NULL,  -- No lease, immediately claimable by WorkCoordinatorPublisherWorker
      NULL,
      0,     -- Initial attempts
      v_msg.recovered_from,  -- 236: NULL for every arrival but a recovery
      -- 242: the reason a settled row records, on the column a processing failure would use; NULL otherwise.
      -- 252: a refused repair child records why it was refused.
      COALESCE(v_refusal, 'discarded on receive: ' || v_msg.discarded_on_receive),
      -- 1141 (#2958): in the insert the row already takes; a settled row is never claimed and names none.
      CASE WHEN v_settled THEN NULL ELSE v_intake_owner END
    )
    ON CONFLICT (message_id) DO NOTHING;

    IF v_settled THEN
      CONTINUE;  -- 242: no doorbell, no pin, not new work
    END IF;

      IF v_msg.stream_id IS NOT NULL
         AND v_msg.stream_id = ANY(v_empty_inbox_streams)
         AND NOT (v_msg.stream_id = ANY(v_notify_inbox_streams)) THEN
        v_notify_inbox_streams := array_append(v_notify_inbox_streams, v_msg.stream_id);
        v_notify_owners := array_append(v_notify_owners, v_intake_owner);
      END IF;

      -- Pinning is ownership/routing, unchanged by 114. 994 (#2896): the pin is collected here and written after the
      -- loop, so this function takes every message row before any stream pin, as store_outbox_messages does (216).
      -- Pinned here, a stream's pin sat after the rows of the messages before its first new one and before the rows of
      -- the rest, so two stores sharing a message on the stream (two repair answers carrying the same event) could
      -- each hold what the other waited on: one the pin and the other the shared message's rows.
      IF v_msg.stream_id IS NOT NULL AND p_instance_id IS NOT NULL THEN
        v_pin_streams := array_append(v_pin_streams, v_msg.stream_id);
        v_pin_partitions := array_append(v_pin_partitions, COALESCE(v_partition, 0));
      END IF;
      RETURN QUERY SELECT v_msg.msg_id AS message_id, v_msg.stream_id AS stream_id, TRUE AS was_newly_created;
    END IF;  -- end of the single-observation branch (236: or a claimed recovery)
  END LOOP;

  -- 994 (#2896): pin the streams collected above in one statement, sorted by stream id, so two stores pinning the same
  -- streams take them in one order, and after every message row. The first message stored on a stream names its
  -- partition, as the per-message insert did. Before the ring below, which reads each stream's pinned owner.
  IF cardinality(v_pin_streams) > 0 THEN
    INSERT INTO __SCHEMA__.wh_active_streams
      (stream_id, partition_number, assigned_instance_id, last_activity_at)
    -- 567 (#2555): in map mode the first writer is not the stream's owner; the partition's owner is named when it claims.
    SELECT DISTINCT ON (p.stream_id) p.stream_id, p.partition_number, CASE WHEN v_map THEN NULL ELSE p_instance_id END, p_now
    FROM unnest(v_pin_streams, v_pin_partitions) WITH ORDINALITY AS p(stream_id, partition_number, ord)
    ORDER BY p.stream_id, p.ord
    ON CONFLICT (stream_id) DO NOTHING;
  END IF;

  IF cardinality(v_notify_inbox_streams) > 0 THEN
    IF v_map THEN
      -- 1141 (#2958): ring the intake owners resolved above, so the store resolves each owner once.
      PERFORM __SCHEMA__.notify_instance_owners_with_payload(
        __CATEGORY_INBOX__, __CATEGORY_INBOX__, v_notify_inbox_streams, v_notify_owners);
    ELSE
      PERFORM __SCHEMA__.notify_instance_owners(__CATEGORY_INBOX__, v_notify_inbox_streams);
    END IF;
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.store_inbox_messages(JSONB, UUID, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER) IS
  'Stores received inbox messages with deduplication (121: every arrival counted), priority (149), the work-state row (162). 236 (#1664): a message recovered from a dead letter (RecoveredFromDeadLetterId) re-enters here as one more arrival: it claims its dead letter, is stored even though its id was seen, and its work-state row names the dead letter for the completion to settle. 242 (#1720): a message the consumer skipped on receive (DiscardedOnReceive) is stored settled: processed, Stored and Published, the reason in error, never claimed, copied or returned as new work. 368: and without its body (event_data and metadata stored empty), since nothing reads a settled row''s body and deduplication does not need it. 252 (#1843): a repair child (RestoreIfMissing) whose id was seen but which neither the event store nor the inbox holds is stored again as state only, or stored settled as refused when its stream had earlier history truncated. 460 (#2363): refuses a redelivered event of a purged stream, recording why in wh_inbox_state.error. 567 (#2555): with the service''s switch on, no stored owner is pinned or leased to; leased by partition (wh_i_own). 576 (#2551): records each message''s arrival (wh_inbox.arrival_position) in the order the delivery lists it. 852 (#1627): records what an order-critical event waits for (PredecessorCommitSequence, PredecessorWaitMilliseconds) on wh_inbox. 855 (#2722): refuses a redelivered event repair asked for on a stream archived here under a type whose AppendToArchived policy refuses, settled with the reason in wh_inbox_state.error instead of dead-lettered by the emit chain. 913 (#2800): records the version the origin appended an event at (SourceStreamVersion) on wh_inbox.source_stream_version. 928 (#2832): an id seen before whose derivation fingerprint (the envelope''s dfp) '
  'differs from the one first seen is dead-lettered (reason 34, DerivedIdCollision) instead of dropped as a duplicate. 994 (#2896): every stream is pinned (wh_active_streams) after every message row, in one statement sorted by stream id, so two stores sharing a message on a stream take their locks in one order and never deadlock. 1141 (#2958): in map mode each new row records the owner of its '
  'partition as its intake owner (wh_inbox_state.intake_owner), resolved once per call, in the insert it already makes, and the '
  'ring targets those owners; NULL in legacy mode.';

-- ---------------------------------------------------------------------------------------------
-- wh_acknowledge_handover: copied from its last word (1140), with the 1141 delta: the intake owner follows the flip.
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
-- wh_complete_expired_handovers: copied from its last word (1140), with the 1141 delta: the intake owner follows the flip.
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
-- wh_release_lapsed_leases: copied from its last word (1140), with the 1141 delta: the intake-owner re-stamp.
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
      PERFORM __SCHEMA__._wh_rewrite_intake_owner(v_flip.old_owner_instance_id, NULL, v_flip.flipped_at - INTERVAL '10 minutes');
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


-- ---------------------------------------------------------------------------------------------
-- recompute_partition_numbers: copied from its last word (162), with the 1141 delta: a renumbered row loses its intake owner.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('recompute_partition_numbers');

-- <docs>operations/infrastructure/partitioning</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorDeepPathTests.cs:RecomputePartitionNumbersAsync_MismatchedRows_RecomputesAllThreeTablesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/WorkTablesAreLockedInOneOrderTests.cs:NoFunctionLocksTheWorkTablesOutOfCanonicalOrderAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerSqlTests.cs:Recompute_ARenumberedRow_LosesItsIntakeOwner_SoEveryClaimerReadsItAsync</tests>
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
    SET partition_number = __SCHEMA__.compute_partition(stream_id, p_partition_count)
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
  'loses its intake owner, so every claimer reads it and its new partition''s owner claims it.';
