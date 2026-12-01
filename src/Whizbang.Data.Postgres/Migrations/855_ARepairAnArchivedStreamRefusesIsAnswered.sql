-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 855_ARepairAnArchivedStreamRefusesIsAnswered.sql
-- Date: 2026-12-01
-- Description: A repair of a stream this service archived is answered instead of dead-lettered, and heals when this
--              service's stored digest of the whole stream equals the origin's (#2722).
--
--              A receiver that archived a stream keeps the stream's digest (the archive carries it) but not its events.
--              An event received without its origin position before the archive kept positions was carried to the open
--              window only, so a closed window reads it as missing for good, and the per-stream ledger row reports the
--              stream short though its whole-stream digest equals the origin's. The origin answers the repair; the
--              archived stream refused every redelivered event, the emit chain dead-lettered each with StreamArchived,
--              the answer counted it as an event the bundle would store, and the row spent its attempts and ended
--              exhausted. Each attempt added dead letters.
--
--              1. store_inbox_messages (852's, copied whole): a redelivered event repair asked for (RestoreIfMissing),
--                 which the store does not hold, on a stream archived here under a type whose AppendToArchived policy
--                 refuses, is stored settled with __REPAIR_REFUSED_ARCHIVED__ in wh_inbox_state.error, as 460 refuses a
--                 purged stream's. Nothing claims, copies or dead-letters a settled row. A type that restores on append
--                 keeps its path.
--              2. wh_integrity_record_bundle_answer_healing_archived (new): 798's wh_integrity_record_bundle_answer_
--                 with_heals, then, for each per-stream row of a bucket with a child refused that way, folds this
--                 service's stored digest of the whole stream again (_wh_integrity_local_matches_origin) and removes the
--                 row as healed when it equals the origin digest the row recorded, window or not: a whole-stream digest
--                 equal to the origin's digest of a window means this service holds exactly that window's events, so
--                 nothing in it is missing. Same result as 798's, which keeps its name for a release that calls it.
--              3. wh_integrity_stored_digests_match (new): the same equality for a list of origin digests, read by a
--                 ledger re-check (#2722: a re-check heals a per-stream row whose stored whole-stream digest equals the
--                 answered digest, even when the row carries a window).
--
--              Cost: the receive path adds, for a repair child the store does not hold, one primary-key probe of
--              wh_stream_lifecycle (and the policy read only for an archived stream). Ordinary traffic reads nothing new.
--              The answer record adds one read of the bundle's inbox rows (by primary key), and a fold only for a bucket
--              with such a refusal.
--
--              Number 855: 853 is the highest on develop, and 854 is #2726's, on the same branch.
--
-- Reversal: reversible (the down file restores 852's store_inbox_messages and drops the two new functions; a refused
--           child stays settled, and a healed row stays healed until a comparison reports it again)
-- Dependencies: 087 (wh_stream_digests), 090 (wh_integrity_ledger), 271 (_wh_archived_stream_refusals, AppendToArchived),
--               460 (the refused-and-settled shape), 573 (last word of _wh_archived_stream_refusals), 852 (last word of
--               store_inbox_messages), 798 (_wh_integrity_local_matches_origin, wh_integrity_record_bundle_answer_with_heals)
-- Objects: store_inbox_messages, wh_integrity_record_bundle_answer_healing_archived, wh_integrity_stored_digests_match
-- Constants: the double-underscore tokens in this file (for example __REPAIR_REFUSED_ARCHIVED__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- store_inbox_messages: copied from its last word (852), refusing a repair of a stream archived here (855).
-- ---------------------------------------------------------------------------------------------
-- <docs>resilience/stream-integrity#remembered-but-missing</docs>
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
-- <docs>fundamentals/event-store/version-ordering#dispatch-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FetchInboxBatchStreamOrderSqlTests.cs:Commands_AreFetchedInTheOrderTheyArrived_NotByIdAsync</tests>
-- <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGapWaitSqlTests.cs:Store_RecordsThePredecessorAndTheWait_AndNothingForTheNormalFlowAsync</tests>
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:InboxAppend_ARepairChildOfAStreamArchivedUnderRefuse_IsSettledAsRefused_NotDeadLetteredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:InboxAppend_ARepairChildOfAStreamArchivedUnderAutoRestore_StillQueuesTheRestoreAsync</tests>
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
BEGIN
  IF jsonb_array_length(p_messages) = 0 THEN RETURN; END IF;

  -- 576 (#2551): the delivery's arrivals, taken in its order before the inserts, which run in lock order.
  v_arrivals := ARRAY(
    SELECT nextval('__SCHEMA__.wh_inbox_arrival_seq') FROM generate_series(1, jsonb_array_length(p_messages)) AS g(n) ORDER BY g.n);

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
      listed.position as arrival_ordinal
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
    INSERT INTO __SCHEMA__.wh_message_deduplication AS dedup
      (message_id, first_seen_at, observation_count)
    VALUES (v_msg.msg_id, p_now, 1)
    ON CONFLICT ON CONSTRAINT wh_message_deduplication_pkey DO UPDATE
      SET observation_count = dedup.observation_count + 1
    RETURNING dedup.observation_count INTO v_observations;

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
      predecessor_wait_ms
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
      CASE WHEN v_msg.source_predecessor_sequence IS NOT NULL THEN v_msg.predecessor_wait_ms END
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
      status, processed_at, instance_id, lease_expiry, attempts, recovered_from_dead_letter_id, error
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
      COALESCE(v_refusal, 'discarded on receive: ' || v_msg.discarded_on_receive)
    )
    ON CONFLICT (message_id) DO NOTHING;

    IF v_settled THEN
      CONTINUE;  -- 242: no doorbell, no pin, not new work
    END IF;

      IF v_msg.stream_id IS NOT NULL
         AND v_msg.stream_id = ANY(v_empty_inbox_streams)
         AND NOT (v_msg.stream_id = ANY(v_notify_inbox_streams)) THEN
        v_notify_inbox_streams := array_append(v_notify_inbox_streams, v_msg.stream_id);
      END IF;

      -- Pinning is ownership/routing, unchanged by 114.
      IF v_msg.stream_id IS NOT NULL AND p_instance_id IS NOT NULL THEN
        INSERT INTO __SCHEMA__.wh_active_streams
          (stream_id, partition_number, assigned_instance_id, last_activity_at)
        VALUES
          -- 567 (#2555): in map mode the first writer is not the stream's owner; the partition's owner is named when
          -- it claims.
          (v_msg.stream_id, COALESCE(v_partition, 0), CASE WHEN v_map THEN NULL ELSE p_instance_id END, p_now)
        ON CONFLICT (stream_id) DO NOTHING;
      END IF;
      RETURN QUERY SELECT v_msg.msg_id AS message_id, v_msg.stream_id AS stream_id, TRUE AS was_newly_created;
    END IF;  -- end of the single-observation branch (236: or a claimed recovery)
  END LOOP;

  IF cardinality(v_notify_inbox_streams) > 0 THEN
    PERFORM __SCHEMA__.notify_instance_owners(__CATEGORY_INBOX__, v_notify_inbox_streams);
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.store_inbox_messages(JSONB, UUID, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER) IS
  'Stores received inbox messages with deduplication (121: every arrival counted), priority (149), the work-state row (162). 236 (#1664): a message recovered from a dead letter (RecoveredFromDeadLetterId) re-enters here as one more arrival: it claims its dead letter, is stored even though its id was seen, and its work-state row names the dead letter for the completion to settle. 242 (#1720): a message the consumer skipped on receive (DiscardedOnReceive) is stored settled: processed, Stored and Published, the reason in error, never claimed, copied or returned as new work. 368: and without its body (event_data and metadata stored empty), since nothing reads a settled row''s body and deduplication does not need it. 252 (#1843): a repair child (RestoreIfMissing) whose id was seen but which neither the event store nor the inbox holds is stored again as state only, or stored settled as refused when its stream had earlier history truncated. 460 (#2363): refuses a redelivered event of a purged stream, recording why in wh_inbox_state.error. 567 (#2555): with the service''s switch on, no stored owner is pinned or leased to; leased by partition (wh_i_own). 576 (#2551): records each message''s arrival (wh_inbox.arrival_position) in the order the delivery lists it. 852 (#1627): records what an order-critical event waits for (PredecessorCommitSequence, PredecessorWaitMilliseconds) on wh_inbox. 855 (#2722): refuses a redelivered event repair asked for on a stream archived here under a type whose AppendToArchived policy refuses, settled with the reason in wh_inbox_state.error instead of dead-lettered by the emit chain.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_record_bundle_answer_healing_archived: 798's answer record, then the heal of an archived stream (855).
-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_bundle_answer_healing_archived');

-- Records a committed redelivery bundle's answer exactly as wh_integrity_record_bundle_answer_with_heals (798) does, with
-- the same arguments and result. Then, for each per-stream ledger row of a bucket the bundle carried a child of that the
-- receive refused because the stream is archived here (wh_inbox_state.error = __REPAIR_REFUSED_ARCHIVED__), it compares
-- this service's stored digest of the whole stream with the origin digest the row recorded, and removes the row as healed
-- when they are equal, whatever window the row carries. The rows are locked in primary key order and the equality is
-- checked again under the lock. healed on the bucket's result row says the row was removed: true when it was still open
-- (one close), false when a mark had already closed it. A bundle with no such child reads the bundle's inbox rows once
-- and writes nothing more.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityArchivedStreamRepairSqlTests.cs:ARepairOfAStreamArchivedHere_IsNotDeadLettered_AndHealsTheWindowedRowWhoseStoredDigestMatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityArchivedStreamRepairSqlTests.cs:ARepairOfAStreamArchivedHere_WhoseStoredDigestDiffers_IsAnswered_NotHealedNorMarkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_APerStreamRowComparedOverTheWholeHistory_IsHealedWhenItsFoldMatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordBundleAnswer_ABundleWhoseEventsWereAllStoredAlready_MarksTheBucketAtCommitAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_bundle_answer_healing_archived(
  p_origin_service_id UUID,
  p_event_ids         UUID[],
  p_commit_sequences  BIGINT[],
  p_now               TIMESTAMPTZ,
  p_answer_window_known BOOLEAN DEFAULT false,
  p_answer_from       BIGINT DEFAULT NULL,
  p_answer_to         BIGINT DEFAULT NULL,
  p_partial_streams   UUID[] DEFAULT NULL,
  p_answer_continues  BOOLEAN DEFAULT false,
  p_answer_id         UUID DEFAULT NULL,
  p_bundle_index      INTEGER DEFAULT NULL,
  p_bundle_count      INTEGER DEFAULT NULL,
  p_answers_whole_type BOOLEAN DEFAULT false
) RETURNS TABLE(stream_id UUID, tenant_scope TEXT, event_type TEXT, present_count INTEGER, absent_count INTEGER,
                refused_truncated_count INTEGER, adoptable_count INTEGER, marked TEXT, healed BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  v_r_streams   UUID[];
  v_r_tenants   TEXT[];
  v_r_types     TEXT[];
  v_r_present   INTEGER[];
  v_r_absent    INTEGER[];
  v_r_refused   INTEGER[];
  v_r_adoptable INTEGER[];
  v_r_marked    TEXT[];
  v_r_healed    BOOLEAN[];
  v_a_tenants   TEXT[];
  v_a_types     TEXT[];
  v_a_streams   UUID[];
  v_c_tenants   TEXT[];
  v_c_types     TEXT[];
  v_c_streams   UUID[];
  v_c_open      BOOLEAN[];
BEGIN
  -- The answer, as 798 records it.
  SELECT array_agg(r.sid ORDER BY r.n), array_agg(r.tenant ORDER BY r.n), array_agg(r.etype ORDER BY r.n),
         array_agg(r.present ORDER BY r.n), array_agg(r.absent ORDER BY r.n), array_agg(r.refused ORDER BY r.n),
         array_agg(r.adoptable ORDER BY r.n), array_agg(r.mark ORDER BY r.n), array_agg(r.cured ORDER BY r.n)
  INTO v_r_streams, v_r_tenants, v_r_types, v_r_present, v_r_absent, v_r_refused, v_r_adoptable, v_r_marked, v_r_healed
  FROM __SCHEMA__.wh_integrity_record_bundle_answer_with_heals(
         p_origin_service_id, p_event_ids, p_commit_sequences, p_now, p_answer_window_known, p_answer_from, p_answer_to,
         p_partial_streams, p_answer_continues, p_answer_id, p_bundle_index, p_bundle_count, p_answers_whole_type)
       WITH ORDINALITY AS r(sid, tenant, etype, present, absent, refused, adoptable, mark, cured, n);

  -- The rows of the buckets whose child the archived stream refused, and whose stored whole-stream digest equals the
  -- origin digest the row recorded. Keyed as every digest fold keys the inbox row (798).
  SELECT array_agg(l.tenant_scope), array_agg(l.event_type), array_agg(l.stream_id)
  INTO v_a_tenants, v_a_types, v_a_streams
  FROM (SELECT DISTINCT COALESCE(i.scope ->> 't', '') AS tenant, __SCHEMA__.normalize_event_type(i.message_type) AS etype,
               i.stream_id AS sid
        FROM unnest(p_event_ids) AS e(eid)
        JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = e.eid
        JOIN __SCHEMA__.wh_inbox i ON i.message_id = e.eid
        WHERE ist.error = __REPAIR_REFUSED_ARCHIVED__
          AND i.stream_id IS NOT NULL AND i.stream_id <> __EMPTY_UUID__::uuid) b
  JOIN __SCHEMA__.wh_integrity_ledger l
    ON l.origin_service_id = p_origin_service_id
   AND l.tenant_scope = b.tenant AND l.event_type = b.etype AND l.stream_id = b.sid
  WHERE __SCHEMA__._wh_integrity_local_matches_origin(
          p_origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.origin_lo, l.origin_hi);

  IF v_a_streams IS NOT NULL THEN
    -- Locked in primary key order, as 798 locks the rows it writes, and checked again under the lock.
    PERFORM COUNT(*) FROM (
      SELECT 1
      FROM unnest(v_a_tenants, v_a_types, v_a_streams) AS h(tenant_scope, event_type, sid)
      JOIN __SCHEMA__.wh_integrity_ledger l
        ON l.origin_service_id = p_origin_service_id
       AND l.tenant_scope = h.tenant_scope AND l.event_type = h.event_type AND l.stream_id = h.sid
      ORDER BY l.tenant_scope, l.event_type, l.stream_id
      FOR UPDATE OF l
    ) cured_locked;

    WITH cured AS (
      DELETE FROM __SCHEMA__.wh_integrity_ledger l
      USING unnest(v_a_tenants, v_a_types, v_a_streams) AS h(tenant_scope, event_type, sid)
      WHERE l.origin_service_id = p_origin_service_id
        AND l.tenant_scope = h.tenant_scope AND l.event_type = h.event_type AND l.stream_id = h.sid
        AND __SCHEMA__._wh_integrity_local_matches_origin(
              p_origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.origin_lo, l.origin_hi)
      RETURNING l.tenant_scope AS tenant, l.event_type AS etype, l.stream_id AS sid, l.unhealable_at IS NULL AS was_open
    )
    SELECT array_agg(c.tenant), array_agg(c.etype), array_agg(c.sid), array_agg(c.was_open)
    INTO v_c_tenants, v_c_types, v_c_streams, v_c_open
    FROM cured c;
  END IF;

  RETURN QUERY
  SELECT r.sid, r.tenant, r.etype, r.present, r.absent, r.refused, r.adoptable, r.mark, COALESCE(c.was_open, r.cured)
  FROM unnest(v_r_streams, v_r_tenants, v_r_types, v_r_present, v_r_absent, v_r_refused, v_r_adoptable, v_r_marked, v_r_healed)
         WITH ORDINALITY AS r(sid, tenant, etype, present, absent, refused, adoptable, mark, cured, n)
  LEFT JOIN unnest(v_c_tenants, v_c_types, v_c_streams, v_c_open) AS c(tenant, etype, sid, was_open)
    ON c.sid = r.sid AND c.tenant = r.tenant AND c.etype = r.etype
  ORDER BY r.n;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_bundle_answer_healing_archived(UUID, UUID[], BIGINT[], TIMESTAMPTZ, BOOLEAN, BIGINT, BIGINT, UUID[], BOOLEAN, UUID, INTEGER, INTEGER, BOOLEAN) IS
'855 (#2722): records a redelivery bundle''s answer as wh_integrity_record_bundle_answer_with_heals (798) does, same arguments and result; then removes as healed each per-stream row of a bucket whose child the receive refused because the stream is archived here (the archived-stream refusal reason in wh_inbox_state.error) when this service''s stored digest of the whole stream equals the origin digest the row recorded, window or not (healed: true when the row was still open, false when a mark had already closed it).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stored_digests_match: the stored whole-stream equality, for a re-check (855).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stored_digests_match');

-- One flag per given origin digest, in order: whether this service's stored digest of that stream bucket, over the
-- stream's whole history, equals it (_wh_integrity_local_matches_origin). The empty stream id (a type lane) is never a
-- stream bucket here and answers false, as does an origin digest of zero. Reads wh_stream_digests by primary key only.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityArchivedStreamRepairSqlTests.cs:StoredDigestsMatch_AnswersPerBucket_ByTheStoredWholeStreamDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityArchivedStreamRepairSqlTests.cs:StoredDigestsMatch_WithNoBuckets_AnswersNoneWithoutAskingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_stored_digests_match(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_origin_los        BIGINT[],
  p_origin_his        BIGINT[]
) RETURNS BOOLEAN[]
LANGUAGE sql STABLE
AS $$
  SELECT COALESCE(array_agg(
           k.sid <> __EMPTY_UUID__::uuid
           AND COALESCE(__SCHEMA__._wh_integrity_local_matches_origin(
                 p_origin_service_id, COALESCE(k.tenant, ''), k.etype, k.sid, k.lo, k.hi), false)
           ORDER BY k.n), ARRAY[]::boolean[])
  FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids, p_origin_los, p_origin_his)
         WITH ORDINALITY AS k(tenant, etype, sid, lo, hi, n);
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stored_digests_match(UUID, TEXT[], TEXT[], UUID[], BIGINT[], BIGINT[]) IS
'855 (#2722): one flag per origin digest, in order: whether this service''s stored digest of the stream bucket over its whole history equals it. A type lane (the empty stream) and an origin digest of zero answer false. Reads only.';
