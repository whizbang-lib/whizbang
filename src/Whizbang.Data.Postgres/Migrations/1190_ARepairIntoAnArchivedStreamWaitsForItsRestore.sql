-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1190_ARepairIntoAnArchivedStreamWaitsForItsRestore.sql
-- Date: 2026-12-09
-- Description: A repair into a stream this service archived waits for the stream's restore and is stored after it,
--              whatever the AppendToArchived policy of the stream's type (#2993).
--
--              A repair (an integrity redelivery) brings history this service never received. When this service had
--              archived the stream, 855 (#2722) refused the repair under a type that refuses an append (the default),
--              settled with 'repair refused: stream archived', and the answer record healed the row only when the stored
--              digest of the whole stream already matched the origin's. Otherwise the row stayed answered and the next
--              audit found the same gap, at every audit: nothing gave up, and the consumer's seal against that origin
--              could never pass it. Under a type that starts a new generation the repair could be appended as a new
--              generation at the stream's last version, which is not where earlier history belongs.
--
--                the receive   store_inbox_messages: 1141's, copied whole with the delta. A repair child of a stream
--                              archived here (not sealed) that neither the event store nor the database archive holds is
--                              stored settled and dead-lettered AwaitingRestore (27), and the stream's restore request is
--                              queued, in the same transaction, whatever the type's policy. One the database archive holds
--                              is not missing: it is settled with the 855 reason as before, so the answer record still heals
--                              its row by the stored digest and the stream is not restored for it.
--                the refusal   _wh_refuse_archived_stream_inbox_events: 271's, copied whole with the delta: a fifth
--                              argument, p_restore_whatever_the_policy (default false, so the inbox emit chain's calls are
--                              unchanged), makes every event it is given wait for its stream's restore, read from the
--                              stream's lifecycle row, worded as a repair.
--
--              What follows is the existing path an AutoRestore append takes: the maintenance step restores the stream
--              (ArchiveRestoreRequestStep, at most 20 requests a cycle, under the maintainer duty, one request per stream
--              however many repairs wait on it), the restore makes the waiting dead letters due, the dead-letter recovery
--              worker redrives each into the inbox and the drain stores it in the restored stream, and the stream's end of
--              life archives it again. A stream waiting for a replay is not archived again before it lands (900), and a
--              stream restored MaxRestoresForWaitingAppends times for the same waiting appends is held for review (900).
--              Until the repair is stored, the answer record reads it as absent: the row is answered, never healed or
--              marked as one repair cannot change, and the audit that finds the stream whole heals it.
--
--                the redrive   store_inbox_messages, same copy: a recovered message whose inbox row an archived stream
--                              refused (failure reason 26 or 27) and completed in place claims its dead letter and replaces
--                              that row. The recovery claim took any row of the same id for a concurrent arrival and left
--                              the dead letter due, so a restored stream's waiting append (a repair, or any AutoRestore
--                              append the drain refused) landed only after the completed purge removed the row: deferred
--                              while the service is busy, never under debug mode, and each try spent a recovery attempt
--                              until the dead letter was held for review. A pending row of the same id is still left alone.
--
--              Rolling deploy: the store's signature is unchanged and every instance of the service runs this definition
--              once it is applied. An instance of the previous release redrives an AwaitingRestore dead letter as it always
--              has. Nothing changes on the wire.
--
--              Cost: two primary-key probes for a repair child of an archived stream the store does not hold (the lifecycle
--              probe was there; the archive probe is new, and the policy lookup it replaces is gone); a parked child writes
--              its dead letter and one request upsert per stream, as an AutoRestore append's drain does. No other path
--              changes.
--
--              Number 1190: 1190 to 1199 are integrity round 9's.
--
-- Reversal: reversible (the down file restores 1141's store_inbox_messages and 271's _wh_refuse_archived_stream_inbox_events;
--           dead letters and restore requests already written stay and complete as any AutoRestore append's do)
-- Dependencies: 1141 (store_inbox_messages, copied with the delta above), 271 (_wh_refuse_archived_stream_inbox_events,
--               _wh_queue_archive_restores, wh_archive_restore_requests), 855 (the archived refusal at receipt), 900 (the
--               restore loop guard and the replay hold), 085 (wh_event_archive)
-- Objects: store_inbox_messages, _wh_refuse_archived_stream_inbox_events
-- Constants: the double-underscore tokens in this file (for example __REPAIR_REFUSED_ARCHIVED__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_refuse_archived_stream_inbox_events');


-- ---------------------------------------------------------------------------------------------
-- _wh_refuse_archived_stream_inbox_events: copied from its last word (271), with the 1190 delta: p_restore_whatever_the_policy.
-- ---------------------------------------------------------------------------------------------
-- The inbox: called by the inbox emit chain inside claim_work, after the seal's refusal, so like 266's it never locks
-- wh_inbox: the dead letter is recorded from a read of the message row and the lease row is completed in place. 1190
-- (#2993): and by store_inbox_messages for a repair child of a stream archived here, which waits for the stream's restore
-- whatever its type's policy (p_restore_whatever_the_policy): reason 27, the request queued, the repair's own wording.
-- <docs>fundamentals/events/archive-store#appending-to-an-archived-stream</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:InboxAppend_Refuse_DeadLettersTheRow_AndStoresTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:InboxAppend_AutoRestore_DeadLettersAwaitingRestore_AndQueuesTheRequestAsync</tests>
-- <docs>resilience/stream-integrity#a-repair-into-an-archived-stream-waits-for-its-restore</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:InboxAppend_ARepairChildOfAStreamArchivedHere_WaitsForTheStreamsRestore_WhateverItsTypesPolicyAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_refuse_archived_stream_inbox_events(
  p_event_ids UUID[],
  p_stream_ids UUID[],
  p_instance_id UUID,
  p_now TIMESTAMPTZ,
  p_restore_whatever_the_policy BOOLEAN DEFAULT false
) RETURNS UUID[] AS $$
DECLARE
  c_reason_archived CONSTANT INTEGER := 26;   -- MessageFailureReason.StreamArchived
  c_reason_awaiting CONSTANT INTEGER := 27;   -- MessageFailureReason.AwaitingRestore
  c_flag_failed CONSTANT INTEGER := 32768;    -- MessageProcessingStatus.Failed (1 << 15)
  c_generation CONSTANT TEXT := 'whizbang/event-store-copy';  -- see _wh_refuse_archived_stream_outbox_events
  v_ids UUID[];
  v_streams UUID[];
  v_reasons INTEGER[];
  v_texts TEXT[];
  v_restore_streams UUID[];
BEGIN
  -- 1190 (#2993): a repair child waits for its stream's restore whatever the policy, worded as the repair it is. Read from
  -- the lifecycle row directly: the policy finder leaves out a stream whose type would start a new generation, and a
  -- repair is earlier history, never a new generation.
  SELECT array_agg(r.refused_event_id), array_agg(r.refused_stream_id),
         array_agg(CASE WHEN r.restores THEN c_reason_awaiting ELSE c_reason_archived END),
         array_agg(r.refusal_text),
         array_agg(r.refused_stream_id) FILTER (WHERE r.restores)
    INTO v_ids, v_streams, v_reasons, v_texts, v_restore_streams
  FROM (SELECT a.refused_event_id, a.refused_stream_id, a.refusal_text, a.append_policy = 'AutoRestore' AS restores
        FROM __SCHEMA__._wh_archived_stream_refusals(p_event_ids, p_stream_ids) a
        WHERE NOT p_restore_whatever_the_policy
        UNION ALL
        SELECT c.event_id, c.stream_id,
               format('Stream %s is archived through version %s; the repair waits for its restore.', c.stream_id, l.last_version),
               TRUE
        FROM unnest(p_event_ids, p_stream_ids) AS c(event_id, stream_id)
        JOIN __SCHEMA__.wh_stream_lifecycle l ON l.stream_id = c.stream_id
        WHERE p_restore_whatever_the_policy
          AND l.state = 'Archived'
          AND l.sealed_at IS NULL) r;

  IF v_ids IS NULL THEN
    RETURN ARRAY[]::UUID[];
  END IF;

  -- The requests first, so each AwaitingRestore dead letter below is held by its request's state.
  IF v_restore_streams IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_queue_archive_restores(v_restore_streams, p_now);
  END IF;

  -- The dead letter, with the columns 266's inbox refusal records, read from the message and lease rows without
  -- locking either. The retry budget is the message's, cumulative within the generation (#518).
  INSERT INTO __SCHEMA__.wh_dead_letters (
    dead_letter_id, source_table, source_id, stream_id, message_type, destination, perspective_name,
    envelope, metadata, failure_reason, error_text, error_fingerprint, error_fingerprint_version,
    attempts_when_dlq, dead_lettered_by, generation, recovery_attempts, recovery_status, operator_disposition
  )
  SELECT gen_random_uuid(),
         s.snap_source_table,
         s.snap_message_id,
         s.snap_stream_id,
         s.snap_message_type,
         NULL,
         NULL,
         s.snap_envelope,
         s.snap_metadata,
         r.reason,
         r.refusal_text,
         __SCHEMA__.compute_dead_letter_fingerprint(r.refusal_text),
         __SCHEMA__.current_dead_letter_fingerprint_version(),
         ist.attempts,
         p_instance_id,
         c_generation,
         COALESCE((
           SELECT SUM(d.recovery_attempts)::INTEGER
           FROM __SCHEMA__.wh_dead_letters d
           WHERE d.source_table = s.snap_source_table
             AND d.source_id = s.snap_message_id
             AND d.generation = c_generation
         ), 0),
         CASE WHEN r.reason = c_reason_awaiting THEN 2 ELSE 0 END,                      -- HoldForReview while awaiting
         CASE WHEN r.reason = c_reason_awaiting AND rq.state IN ('Pending', 'Restoring') THEN 2 ELSE 0 END
  FROM unnest(v_ids, v_streams, v_reasons, v_texts) AS r(message_id, stream_id, reason, refusal_text)
  JOIN __SCHEMA__._wh_inbox_dead_letter_snapshot(v_ids) s ON s.snap_message_id = r.message_id
  JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = r.message_id
  LEFT JOIN __SCHEMA__.wh_archive_restore_requests rq ON rq.stream_id = r.stream_id;

  -- Completed where it stands: the claim no longer offers it, the copy no longer reads it, nothing dispatches it.
  UPDATE __SCHEMA__.wh_inbox_state ist
  SET processed_at = p_now,
      chain_emitted_at = p_now,
      status = ist.status | c_flag_failed,
      failure_reason = r.reason,
      error = r.refusal_text
  FROM unnest(v_ids, v_reasons, v_texts) AS r(message_id, reason, refusal_text)
  WHERE ist.message_id = r.message_id;

  RETURN v_ids;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_refuse_archived_stream_inbox_events(UUID[], UUID[], UUID, TIMESTAMPTZ, BOOLEAN) IS
  'Refuses the received events an archived stream refuses (#1738): records each in wh_dead_letters (26 under Refuse, 27 '
  'under AutoRestore, held by the stream''s restore request, which is queued here) and completes its lease row in place, '
  'without locking the message row, so the inbox emit chain keeps the canonical lock order inside claim_work. Returns '
  'the refused message ids. 1190 (#2993): with p_restore_whatever_the_policy (a repair child, from store_inbox_messages) '
  'every one waits for its stream''s restore (27, the request queued) whatever its type''s policy, worded as a repair.';

-- ---------------------------------------------------------------------------------------------
-- store_inbox_messages: copied from its last word (1141), with the 1190 delta: a repair child of a stream archived here
-- waits for the stream's restore, whatever its type's policy.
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:InboxAppend_ARepairChildOfAStreamArchivedHere_WaitsForTheStreamsRestore_WhateverItsTypesPolicyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:InboxAppend_ARepairChildArrivingTwice_WaitsForTheRestoreOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:ARefusedAppend_IsRestored_RedrivenAndStoredInTheStream_WhileItsRefusedRowIsStillHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:ARedrive_OfAMessageStillPendingInTheInbox_StillLeavesItsDeadLetterAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityArchivedStreamRepairSqlTests.cs:ARepairOfHistoryAStreamArchivedHereNeverHad_WaitsForTheRestore_AndTheRowIsAnswered_NotHealedNorMarkedAsync</tests>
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
  v_park BOOLEAN;             -- 1190 (#2993): a repair child of a stream archived here, which waits for the stream's restore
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
        -- 1190 (#2993): a row an archived stream refused (26, 27), completed in place, is this message's own refusal, not a
        -- concurrent arrival: the redrive replaces it below. Until the completed purge took it (deferred while the service is
        -- busy, never under debug mode) every redrive of a restored stream's append found it and left the dead letter due.
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_inbox i
          JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = i.message_id
          WHERE i.message_id = v_msg.msg_id
            AND NOT (ist.processed_at IS NOT NULL AND ist.failure_reason IN (26, 27)));
      GET DIAGNOSTICS v_claimed = ROW_COUNT;
      IF v_claimed = 0 THEN
        CONTINUE;  -- claimed by another recovery, already settled, or the message is still in the inbox
      END IF;
      -- 1190: the refused row goes as the completed purge would take it (its state row with it, ON DELETE CASCADE). One
      -- primary-key delete, on the recovery path only.
      DELETE FROM __SCHEMA__.wh_inbox i
      USING __SCHEMA__.wh_inbox_state ist
      WHERE i.message_id = v_msg.msg_id
        AND ist.message_id = i.message_id
        AND ist.processed_at IS NOT NULL
        AND ist.failure_reason IN (26, 27);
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
    v_park := FALSE;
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
    -- 855 (#2722): a repair child of a stream archived here was refused, settled with the reason the answer record reads.
    -- 1190 (#2993): a repair is history this service never received, and refusing it left the stream's gap at every audit for
    -- good. It now waits for the stream's restore whatever the AppendToArchived policy of the stream's type: dead-lettered
    -- AwaitingRestore with the stream's restore request queued (_wh_refuse_archived_stream_inbox_events, restoring whatever
    -- the policy), as an AutoRestore type's append is. The restore step restores the stream (a bounded batch a cycle), the
    -- recovery worker redrives the child into it, and the stream's end of life archives it again. One the database archive
    -- holds is not missing: it is settled with the 855 reason, which the answer record heals by the stored digest, and the
    -- stream is not restored for it. The lifecycle probe and the archive probe are primary-key reads, and only repair
    -- children the store does not hold reach them.
    ELSIF v_msg.restore_if_missing
       AND v_msg.recovered_from IS NULL
       AND v_msg.discarded_on_receive IS NULL
       AND COALESCE(v_msg.is_event, false)
       AND v_msg.stream_id IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = v_msg.msg_id)
       AND EXISTS (
         SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle sl
         WHERE sl.stream_id = v_msg.stream_id AND sl.state = 'Archived' AND sl.sealed_at IS NULL) THEN
      IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive ea WHERE ea.event_id = v_msg.msg_id) THEN
        v_refusal := __REPAIR_REFUSED_ARCHIVED__;
      ELSE
        v_park := TRUE;
      END IF;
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
    -- 1190: and so does a repair child parked for its stream's restore.
    v_is_new := v_observations = 1 OR v_msg.recovered_from IS NOT NULL OR v_restore OR v_refusal IS NOT NULL OR v_park;
    -- 242 (#1720): a message the consumer skipped on receive (no local consumer, directed at another service, this
    -- service's own echo, an event of an unknown type) is stored like every arrival, so the skip is durable and
    -- inspectable, but already settled: processed, Stored and Published, the reason in its error column. Nothing
    -- claims, copies or dispatches a processed row, so it rings no doorbell, pins no stream and is not new work.
    -- 252: a refused repair child is stored settled the same way.
    -- 1190: a parked repair child too: its dead letter is what is redriven once the stream is back.
    v_settled := v_msg.discarded_on_receive IS NOT NULL OR v_refusal IS NOT NULL OR v_park;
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
    -- 1190: and so does a parked child: the arrival that stored the row parked it.
    IF v_claimed = 0 AND v_park THEN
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
      -- 1190 (#2993): a parked repair child's dead letter and its stream's restore request, read from the rows just stored.
      IF v_park THEN
        PERFORM __SCHEMA__._wh_refuse_archived_stream_inbox_events(
          ARRAY[v_msg.msg_id], ARRAY[v_msg.stream_id], p_instance_id, p_now, p_restore_whatever_the_policy => TRUE);
      END IF;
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
      PERFORM __SCHEMA__._wh_notify_owners(__CATEGORY_INBOX__, __CATEGORY_INBOX__, v_notify_owners);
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
  'ring targets those owners; NULL in legacy mode. 1190 (#2993): a repair child of a stream archived here that neither the '
  'store nor the database archive holds waits for the stream''s restore whatever its type''s AppendToArchived policy: '
  'dead-lettered AwaitingRestore (27) with the stream''s restore request queued, its row settled; one the database archive '
  'holds is settled with the 855 reason as before. A recovery of a message whose inbox row an archived stream refused (26, 27) '
  'and completed in place replaces that row instead of leaving its dead letter due until the completed purge takes it.';
