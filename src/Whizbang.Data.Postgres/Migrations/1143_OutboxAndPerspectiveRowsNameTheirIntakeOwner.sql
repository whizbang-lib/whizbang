-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1143_OutboxAndPerspectiveRowsNameTheirIntakeOwner.sql
-- Date: 2026-12-08
-- Description: Outbox rows and perspective work name their partition's owner as their intake owner, as inbox rows do
--              since 1141, so every queue's intake can read a claimer's own rows first (#2958, round 6 C7, extended).
--
--              * wh_outbox.intake_owner and wh_perspective_events.intake_owner: in map mode, the owner of the row's
--                partition when it was written (a partition handing over is still its old owner's). NULL in legacy mode,
--                from a writer before this migration, for a row with no partition, for a renumbered outbox row, and for
--                the work a rewind or a resequence queues again and an outbox row a dead-letter recovery writes: every
--                claimer reads a NULL owner.
--              * store_outbox_messages resolves the owner of each partition its rows fall in once per call (a read, one
--                probe per distinct partition) and writes it in the insert each row already takes, leased or not.
--              * _emit_event_store_chain, _wh_emit_received_events (the inbox store pass) and store_perspective_events write the owner of
--                each work row's partition in the insert they already make (one primary-key probe per row, beside the
--                wh_i_own each already computes).
--              * _wh_rewrite_intake_owner (the flips, and the maintainer's re-stamp) rewrites the outbox's intake rows and
--                the perspective work too; recompute_partition_numbers clears a renumbered outbox row's.
--
--              The owner-led intake indexes are built after the migrations (ConcurrentIndexBuild), with the claim windows
--              that read them.
--
--              Rolling deploy: an older writer writes NULL, which every claimer reads; an older claim ignores the column.
--              No signature changes.
--
--              Cost: reads only, riding writes the rows already take; nothing written that was not written before.
--
-- Reversal: reversible (the down file restores each function's previous last word and drops the two columns)
-- Dependencies: 1141 (_wh_rewrite_intake_owner, recompute_partition_numbers), 1142 (_wh_emit_received_events),
--               992 (_emit_event_store_chain), 927 (store_outbox_messages), 922 (store_perspective_events)
-- Objects: intake_owner, _wh_rewrite_intake_owner, store_outbox_messages, _emit_event_store_chain,
--          _wh_emit_received_events, store_perspective_events, recompute_partition_numbers
-- Constants: the double-underscore tokens in this file (for example __ENVELOPE_FIELD_STREAM_ID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_outbox ADD COLUMN IF NOT EXISTS intake_owner UUID;
ALTER TABLE __SCHEMA__.wh_perspective_events ADD COLUMN IF NOT EXISTS intake_owner UUID;

COMMENT ON COLUMN __SCHEMA__.wh_outbox.intake_owner IS
  '1143 (#2958): in map mode, the owner of the row''s partition when it was stored, rewritten by each flip of that '
  'partition and re-stamped by the maintainer after one; the claim''s outbox intake reads its own rows by it. NULL '
  '(legacy mode, an older writer, no partition, renumbered, a dead-letter recovery) is read by every claimer.';
COMMENT ON COLUMN __SCHEMA__.wh_perspective_events.intake_owner IS
  '1143 (#2958): in map mode, the owner of the work''s partition when it was queued, rewritten by each flip of that '
  'partition and re-stamped by the maintainer after one; the claim''s perspective intake reads its own rows by it. NULL '
  '(legacy mode, an older writer, work a rewind or resequence queued again) is read by every claimer.';

-- ---------------------------------------------------------------------------------------------
-- _wh_rewrite_intake_owner: copied from its last word (1141), with the 1143 delta: the outbox and perspective work too.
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
-- store_outbox_messages: copied from its last word (927), with the 1143 delta: each row names its intake owner. 927:
-- a conflict on a derived id is compared,
-- and the chain's refusal of an awaited event is raised.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/events/system-events#audit</docs>
-- <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DerivedIdCollisionSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperDerivedIdCollisionTests.cs</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <docs>fundamentals/messaging/sequence-integrity#how-the-hold-works</docs>
-- <docs>fundamentals/event-store/version-ordering#emission-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditRecordStreamPositionSqlTests.cs:Store_EventAndItsAuditTogether_RecordCarriesTheEventsVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/EFCoreCollectiveOrderingHeadTests.cs:StoreOutboxMessagesAsync_TwoCoordinators_LinkTheSecondToTheFirstAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedStreamGuardSqlTests.cs:Store_RefusedEventInABatch_LeavesTheOtherStreamsStoredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StringEventFlagsStoreTests.cs:StoreOutbox_FlagsWrittenAsNames_KeepsEveryBitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredWorkReentrySqlTests.cs:ARecoveredOutboxMessage_IsStoredInTheShapeItWasStoredInAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredWorkReentrySqlTests.cs:ARecovery_OfAnOutboxMessageStillInTheOutbox_LeavesItsDeadLetterDueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredOutboxDeadLetterPublishTests.cs:ARecoveredOutboxEvent_IsPublishedAsTheEventItWasStoredAs_AndReadsRecoveredOncePublishedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamSealingSqlTests.cs:StoreOutboxMessages_AnAwaitedWriteToASealedStream_ThrowsStreamSealedException_AndStoresNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamSealingSqlTests.cs:StoreOutboxMessages_TheSameWriteNotAwaited_IsDeadLettered_AndAnAwaitedWriteToAnOpenStreamIsStoredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:StoreOutboxMessages_AnAwaitedWrite_Refuse_ThrowsStreamArchivedException_AndStoresNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveAppendPolicySqlTests.cs:StoreOutboxMessages_AnAwaitedWrite_AutoRestore_RaisesTheRestoreStateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapStoreSqlTests.cs:StoreOutbox_InMapMode_RecordsTheStreamWithoutAnOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapStoreSqlTests.cs:StoreOutbox_SwitchOff_PinsTheFirstWriter_AsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Store_WritesEachModesHoldOntoAnEventsRow_AndNeverOntoACommandsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmissionOrderVersioningSqlTests.cs:Store_ACauseAndItsDerivedEffectInOneBatch_TheCauseTakesTheLowerVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmissionOrderVersioningSqlTests.cs:CommitHandlerResult_ACauseAndItsDerivedEffect_TheCauseTakesTheLowerVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedStreamGuardSqlTests.cs:Store_FirstWriteMixesBothKinds_KeepsTheFirstKindAndDeadLettersTheOtherAsync</tests>
-- <docs>fundamentals/event-store/optimistic-concurrency</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamVersionCheckSqlTests.cs</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerQueuesSqlTests.cs:StoreOutbox_InMapMode_RecordsEachRowsPartitionOwner_LeasedOrNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerQueuesSqlTests.cs:StoreOutbox_InLegacyMode_RecordsNoIntakeOwnerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.store_outbox_messages(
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
  v_msg RECORD;
  v_partition INTEGER;
  v_was_new BOOLEAN;
  v_inserted_event_ids UUID[] := ARRAY[]::UUID[];
  -- 216: streams this call pins, written after the audit position fill so the work tables stay in canonical lock order.
  v_pin_streams UUID[] := ARRAY[]::UUID[];
  v_pin_partitions INTEGER[] := ARRAY[]::INTEGER[];
  -- 114 edge-notify state: streams probed once per call (first encounter, BEFORE this
  -- call inserts for them), the probed-empty subsets per category, and the notify sets.
  v_probed_streams UUID[] := ARRAY[]::UUID[];
  v_empty_outbox_streams UUID[] := ARRAY[]::UUID[];
  v_empty_persp_streams UUID[] := ARRAY[]::UUID[];
  v_notify_outbox_streams UUID[] := ARRAY[]::UUID[];
  v_notify_persp_streams UUID[] := ARRAY[]::UUID[];
  -- 190: the outbox envelope as stored, with a keyed collective's predecessor link written into its payload.
  v_envelope JSONB;
  v_predecessor_id UUID;
  v_predecessor_type TEXT;
  -- 216 (#1485): the audit records this call stores, and the event each one audits, for the position fill below.
  v_audit_record_ids UUID[] := ARRAY[]::UUID[];
  v_audited_event_ids UUID[] := ARRAY[]::UUID[];
  v_audited_event_text TEXT;
  -- 228 (#1546): the stream, flags and type of each event in v_inserted_event_ids (same positions), the events whose
  -- refusal is raised to the caller, and the events the refusal dead-lettered.
  v_inserted_event_streams UUID[] := ARRAY[]::UUID[];
  v_inserted_event_flags INTEGER[] := ARRAY[]::INTEGER[];
  v_inserted_event_types TEXT[] := ARRAY[]::TEXT[];
  -- 573 (#2551): each inserted event's position in p_messages (same positions as v_inserted_event_ids), the order the
  -- producer emitted the batch in.
  v_inserted_event_positions BIGINT[] := ARRAY[]::BIGINT[];
  v_raise_event_ids UUID[] := ARRAY[]::UUID[];
  v_refused_event_ids UUID[];
  v_claimed INTEGER;          -- 241: rows the recovery claim touched
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  -- 579 (#2551): one emission position per element, in the order the producer emitted them.
  v_emissions BIGINT[];
  -- 840 (#2659): the inserted events whose append names the stream version its unit of work read, and those versions.
  v_expected_event_ids UUID[] := ARRAY[]::UUID[];
  v_expected_versions BIGINT[] := ARRAY[]::BIGINT[];
  -- 927 (#2832): what the outbox already holds under an id this call found taken, read only on that conflict.
  v_stored_type TEXT;
  v_stored_fingerprint INTEGER;
  v_collision TEXT;
  -- 1143 (#2958): in map mode, the owner of each partition this batch's rows fall in, read once per call, one probe per
  -- distinct partition; each row records it as its intake owner, in the insert it already takes.
  v_owner_partitions INTEGER[];
  v_owner_ids UUID[];
BEGIN
  IF jsonb_array_length(p_messages) = 0 THEN RETURN; END IF;

  -- 579 (#2551): the batch's emission positions, taken in its order before the inserts, which run in lock order.
  v_emissions := ARRAY(
    SELECT nextval('__SCHEMA__.wh_outbox_emission_seq') FROM generate_series(1, jsonb_array_length(p_messages)) AS g(n) ORDER BY g.n);

  -- 1143 (#2958): the intake owners, resolved once for the batch (a read; the value rides the insert below).
  IF v_map THEN
    SELECT array_agg(o.partition_number), array_agg(o.owner_instance_id)
      INTO v_owner_partitions, v_owner_ids
    FROM __SCHEMA__.wh_partition_ownership o
    WHERE o.partition_number IN (
      SELECT DISTINCT __SCHEMA__.compute_partition((e.elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID, p_partition_count) % 10000
      FROM jsonb_array_elements(p_messages) AS e(elem)
      WHERE e.elem->>__ENVELOPE_FIELD_STREAM_ID__ IS NOT NULL);
  END IF;

  FOR v_msg IN
    SELECT
      (elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID as msg_id,
      elem->>'Destination' as destination,
      elem->>'MessageType' as message_type,
      elem->>'EnvelopeType' as envelope_type,
      elem->'Envelope' as envelope_data,
      elem->'Metadata' as metadata,
      elem->'Scope' as scope,
      (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID as stream_id,
      (elem->>'IsEvent')::BOOLEAN as is_event,
      -- 149: the priority the producer declared; zero (undeclared) and an absent field read as standard.
      COALESCE(NULLIF((elem->>'Priority')::INTEGER, 0), 150) as priority,
      -- 559 (#2542): the hold the origin decided for the event, in milliseconds: 0 none, -1 until stamped.
      COALESCE((elem->>'SequenceHoldMilliseconds')::INTEGER, 0) as sequence_hold_ms,
      -- EventFlags (062): persisted so migration 061's collective routing can see (flags & 1). 232 (#1612): the
      -- number (what the framework writes) is read here; a name list is read bit by bit by _wh_event_flags_from_names,
      -- which raises on a name it does not know rather than store the event as Sourced.
      CASE
        WHEN elem->>__ENVELOPE_FIELD_FLAGS__ IS NULL OR elem->>__ENVELOPE_FIELD_FLAGS__ = '' THEN 0
        WHEN elem->>__ENVELOPE_FIELD_FLAGS__ ~ '^[0-9]+$' THEN (elem->>__ENVELOPE_FIELD_FLAGS__)::INTEGER
        ELSE __SCHEMA__._wh_event_flags_from_names(elem->>__ENVELOPE_FIELD_FLAGS__)
      END as flags,
      NULLIF(elem->>'ScheduledFor', '')::TIMESTAMPTZ as scheduled_for,
      -- 115 tag-bound coalescing: the group a pending single belongs to (NULL for normal rows).
      NULLIF(elem->>'CoalesceGroup', '') as coalesce_group,
      -- 190: set only on a collective with an ordering key; the type its successor names as its predecessor.
      NULLIF(elem->>'CollectiveLinkType', '') as collective_link_type,
      -- 228 (#1546): set by a write its caller awaits; a refusal of this event is raised instead of dead-lettered.
      COALESCE((elem->>'RaiseOnMixedStream')::BOOLEAN, false) as raise_on_mixed_stream,
      -- 840 (#2659): the stream version the event's unit of work read, honored only on a write its caller awaits (the
      -- flag above): a background write carries many callers' messages, and one caller's conflict must not roll it back.
      CASE WHEN COALESCE((elem->>'RaiseOnMixedStream')::BOOLEAN, false)
           THEN (elem->>'ExpectedStreamVersion')::BIGINT END as expected_stream_version,
      -- 241 (#1722): set only by dead-letter recovery, naming the dead-letter row the message re-enters from.
      (elem->>'RecoveredFromDeadLetterId')::UUID as recovered_from,
      -- 573 (#2551): the element's position in the batch, which is the order the producer emitted it in.
      listed.position as emission_position,
      -- 927 (#2832): the fingerprint of the inputs the id was derived from (the envelope's 'dfp'); NULL for a minted id
      -- and from a producer built before it, which is deduplicated as before. The element itself, for a dead letter.
      (elem->'Envelope'->>'dfp')::INTEGER as derivation_fingerprint,
      elem as element
    FROM jsonb_array_elements(p_messages) WITH ORDINALITY AS listed(elem, position)
    -- Inserted in stream and id order, the canonical lock order of the rows this loop writes; the order the events are
    -- versioned in is their emission position, collected below.
    ORDER BY (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID NULLS FIRST, (elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID
  LOOP
    -- 241 (#1722): dead-letter recovery re-enters a message HERE, as one more arrival, so every rule below applies to
    -- it unchanged. A row that names its dead letter claims it first (Recovering), in this transaction, so two
    -- recoveries of one row cannot both re-enter it, and a dead letter whose message the outbox still holds is left
    -- alone. The row then carries the dead-letter id, and complete_outbox_published settles it once published.
    IF v_msg.recovered_from IS NOT NULL THEN
      UPDATE __SCHEMA__.wh_dead_letters dl
      SET recovery_status = 1,                  -- Recovering, until the message is published
          recovery_attempts = dl.recovery_attempts + 1,
          last_recovery_at = p_now
      WHERE dl.dead_letter_id = v_msg.recovered_from
        AND dl.source_id = v_msg.msg_id
        AND dl.recovery_status NOT IN (1, 2, 3, 4)  -- not already Recovering, HoldForReview, Recovered, PermanentlyFailed
        AND dl.recovered_at IS NULL
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_outbox o WHERE o.message_id = v_msg.msg_id);
      GET DIAGNOSTICS v_claimed = ROW_COUNT;
      IF v_claimed = 0 THEN
        CONTINUE;  -- claimed by another recovery, already settled, or the message is still in the outbox
      END IF;
    END IF;

    IF v_msg.stream_id IS NOT NULL THEN
      v_partition := __SCHEMA__.compute_partition(v_msg.stream_id, p_partition_count);
    ELSE
      v_partition := NULL;
    END IF;

    -- 114: emptiness probe, once per distinct stream per call, BEFORE this call's first
    -- insert for that stream (the loop is stream-ordered, so first encounter precedes all
    -- of the stream's inserts). FOR SHARE serializes against an in-flight completion of
    -- the last pending row; see the header's MVCC lost-wakeup guard.
    IF v_msg.stream_id IS NOT NULL AND NOT (v_msg.stream_id = ANY(v_probed_streams)) THEN
      v_probed_streams := array_append(v_probed_streams, v_msg.stream_id);

      PERFORM 1 FROM __SCHEMA__.wh_outbox o
        WHERE o.stream_id = v_msg.stream_id
          AND o.processed_at IS NULL
          AND o.published_at IS NULL
          AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now)
        LIMIT 1
        FOR SHARE OF o SKIP LOCKED;   -- 140: a locked pending row is being completed; treat as empty and ring
      IF NOT FOUND THEN
        v_empty_outbox_streams := array_append(v_empty_outbox_streams, v_msg.stream_id);
      END IF;

      PERFORM 1 FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.stream_id = v_msg.stream_id
          AND pe.processed_at IS NULL
        -- 161: the ORDER BY is what makes the index reachable, and it is the whole fix. Under a
        -- bare LIMIT 1 the planner prices a sequential scan as though the first row it reads will
        -- match, because processed_at IS NULL is true of nearly every row; on a stream whose work
        -- is all done there is no match at all, so it scans to exhaustion. An index alone does not
        -- change that choice and neither do extended statistics, both measured. Ordering by the
        -- index's own key removes the bad plan instead of out-costing it: a sequential scan would
        -- have to sort before it could answer. stream_id is pinned by the equality above, so the
        -- clause changes no result -- order by that column alone is dropped as redundant, which is
        -- why a second key of the index is here too. 573 (#2551): the second key is perspective_name, the next column
        -- of uq_perspective_event (stream_id, perspective_name, event_id), not the event id: the probe asks only whether
        -- a row exists, and nothing is ordered by id.
        ORDER BY pe.stream_id, pe.perspective_name
        LIMIT 1
        FOR SHARE OF pe SKIP LOCKED;  -- 140: same rule for the perspective doorbell
      IF NOT FOUND THEN
        v_empty_persp_streams := array_append(v_empty_persp_streams, v_msg.stream_id);
      END IF;
    END IF;

    -- 190: a keyed collective is linked to the one stored before it on its key (its stream), in this
    -- transaction, and the key's head moves to it. The head row is locked until commit, so publishers on one
    -- key, on any instance, take turns and form one chain. A message already stored (a retry's republish, or
    -- a scheduled row stored again when due) is not linked again: that would move the head backward.
    v_envelope := COALESCE(v_msg.envelope_data, '{}'::jsonb);
    IF v_msg.collective_link_type IS NOT NULL
       AND v_msg.stream_id IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_outbox o WHERE o.message_id = v_msg.msg_id)
       AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = v_msg.msg_id) THEN
      SELECT l.predecessor_id, l.predecessor_type
        INTO v_predecessor_id, v_predecessor_type
        FROM __SCHEMA__.wh_link_collective_predecessor(v_msg.stream_id, v_msg.msg_id, v_msg.collective_link_type, p_now) l;
      IF v_predecessor_id IS NOT NULL
         AND jsonb_typeof(v_envelope -> 'p') = 'object'
         AND v_envelope #>> __COLLECTIVE_PREDECESSOR_ID_PATH__ IS NULL THEN
        v_envelope := jsonb_set(
          jsonb_set(v_envelope, __COLLECTIVE_PREDECESSOR_ID_PATH__, to_jsonb(v_predecessor_id::TEXT)),
          __COLLECTIVE_PREDECESSOR_TYPE_PATH__, to_jsonb(v_predecessor_type));
      END IF;
    END IF;

    INSERT INTO __SCHEMA__.wh_outbox (
      message_id,
      destination,
      message_type,
      envelope_type,
      event_data,
      metadata,
      scope,
      stream_id,
      partition_number,
      is_event,
      flags,
      status,
      attempts,
      created_at,
      instance_id,
      lease_expiry,
      scheduled_for,
      coalesce_group,
      priority,
      recovered_from_dead_letter_id,
      sequence_hold_until,
      emission_position,
      intake_owner
    ) VALUES (
      v_msg.msg_id,
      v_msg.destination,
      v_msg.message_type,
      v_msg.envelope_type,
      v_envelope,
      COALESCE(v_msg.metadata, '{}'::jsonb),
      COALESCE(v_msg.scope, 'null'::jsonb),
      v_msg.stream_id,
      v_partition,
      COALESCE(v_msg.is_event, false),
      COALESCE(v_msg.flags, 0),
      1,  -- Stored flag
      0,  -- Initial attempts
      p_now,
      p_instance_id,  -- Immediate lease
      p_lease_expiry,
      v_msg.scheduled_for,
      v_msg.coalesce_group,
      v_msg.priority,
      v_msg.recovered_from,  -- 241: NULL for every arrival but a recovery
      -- 559 (#2542): only an event that is published is stamped and held. The deadline is taken from the store's own
      -- clock, the one created_at is, so a bounded hold lasts what the origin asked for however late the row is fetched.
      CASE
        WHEN NOT COALESCE(v_msg.is_event, false) OR v_msg.destination IS NULL OR v_msg.sequence_hold_ms = 0 THEN NULL
        WHEN v_msg.sequence_hold_ms < 0 THEN 'infinity'::TIMESTAMPTZ
        ELSE p_now + v_msg.sequence_hold_ms * INTERVAL '1 millisecond'
      END,
      -- 579 (#2551): the row's place in its stream, the order the producer emitted it in.
      v_emissions[v_msg.emission_position],
      -- 1143 (#2958): the owner of the row's partition, leased or not (a row released later lands in that window);
      -- NULL in legacy mode and for a row with no partition, which every claimer reads.
      CASE WHEN v_map AND v_partition IS NOT NULL THEN v_owner_ids[array_position(v_owner_partitions, v_partition % 10000)] END
    )
    ON CONFLICT ON CONSTRAINT wh_outbox_pkey DO NOTHING;

    GET DIAGNOSTICS v_was_new = ROW_COUNT;

    -- 241: a recovery that lost the race to a concurrent store of the same id hands its dead letter back, so the dead
    -- letter is never left Recovering behind a row that does not name it.
    IF NOT v_was_new AND v_msg.recovered_from IS NOT NULL THEN
      UPDATE __SCHEMA__.wh_dead_letters dl
      SET recovery_status = 0
      WHERE dl.dead_letter_id = v_msg.recovered_from AND dl.recovery_status = 1;
      CONTINUE;
    END IF;

    -- 927 (#2832): the id was taken. A message whose id was derived is compared with the one the outbox holds, read by
    -- its primary key, only here: the same fingerprint is a retry and stays the silent no-op it was; another one is a
    -- different emission that derived the same id. A caller that awaits the write gets SQLSTATE WHD01
    -- (DerivedIdCollisionException) and the whole call rolls back; a background write dead-letters the refused message
    -- (reason 34, DerivedIdCollision) and stores the rest. Either side without a fingerprint is deduplicated as before.
    IF NOT v_was_new AND v_msg.derivation_fingerprint IS NOT NULL THEN
      SELECT o.message_type, (o.event_data ->> 'dfp')::INTEGER
        INTO v_stored_type, v_stored_fingerprint
      FROM __SCHEMA__.wh_outbox o
      WHERE o.message_id = v_msg.msg_id;
      IF v_stored_fingerprint IS NOT NULL AND v_stored_fingerprint <> v_msg.derivation_fingerprint THEN
        v_collision := __SCHEMA__._wh_derived_id_collision_text(
          v_msg.msg_id, v_stored_type, v_stored_fingerprint, v_msg.message_type, v_msg.derivation_fingerprint);
        PERFORM __SCHEMA__._wh_report_derived_id_collision(__CATEGORY_OUTBOX__, v_msg.msg_id, v_collision);
        IF v_msg.raise_on_mixed_stream THEN
          RAISE EXCEPTION USING
            ERRCODE = 'WHD01',
            MESSAGE = v_collision,
            HINT = 'Two different emissions derived one id; the second was refused rather than dropped as a duplicate.';
        END IF;
        PERFORM __SCHEMA__._wh_dead_letter_refused_collision('wh_outbox', v_msg.element, v_collision, p_instance_id);
      END IF;
    END IF;

    -- 216 (#1485): an audit record built on the outbox path names the event it audits but carries position 0,
    -- because that event has no version until the emit chain stores it. Collected here and filled in below,
    -- after the chain has run. Matched by type, so no other message's payload is ever touched, and by a
    -- well-formed id, so a malformed payload is left alone rather than failing the batch.
    IF v_was_new
       AND NOT COALESCE(v_msg.is_event, false)
       AND split_part(v_msg.message_type, ',', 1) = __AUDIT_RECORD_TYPE__
       AND jsonb_typeof(v_envelope #> __AUDIT_ORIGINAL_STREAM_POSITION_PATH__) = 'number' THEN
      v_audited_event_text := v_envelope #>> __AUDIT_ORIGINAL_EVENT_ID_PATH__;
      IF v_audited_event_text ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$' THEN
        v_audit_record_ids := array_append(v_audit_record_ids, v_msg.msg_id);
        v_audited_event_ids := array_append(v_audited_event_ids, v_audited_event_text::UUID);
      END IF;
    END IF;

    IF v_was_new AND COALESCE(v_msg.is_event, false) AND v_msg.stream_id IS NOT NULL THEN
      v_inserted_event_ids := array_append(v_inserted_event_ids, v_msg.msg_id);
      v_inserted_event_streams := array_append(v_inserted_event_streams, v_msg.stream_id);
      v_inserted_event_flags := array_append(v_inserted_event_flags, COALESCE(v_msg.flags, 0));
      v_inserted_event_types := array_append(v_inserted_event_types, v_msg.message_type);
      v_inserted_event_positions := array_append(v_inserted_event_positions, v_msg.emission_position);
      IF v_msg.raise_on_mixed_stream THEN
        v_raise_event_ids := array_append(v_raise_event_ids, v_msg.msg_id);
      END IF;
      IF v_msg.expected_stream_version IS NOT NULL THEN
        v_expected_event_ids := array_append(v_expected_event_ids, v_msg.msg_id);
        v_expected_versions := array_append(v_expected_versions, v_msg.expected_stream_version);
      END IF;
    END IF;

    -- 114: a genuinely-new, drainable-now row on a probed-empty stream is the
    -- empty→non-empty edge. Future-scheduled rows are not drainable now, so they
    -- do not ring (they surface via the scheduled-retry NOTIFY / poll when due).
    IF v_was_new AND v_msg.stream_id IS NOT NULL
       AND (v_msg.scheduled_for IS NULL OR v_msg.scheduled_for <= p_now)
       AND v_msg.stream_id = ANY(v_empty_outbox_streams)
       AND NOT (v_msg.stream_id = ANY(v_notify_outbox_streams)) THEN
      v_notify_outbox_streams := array_append(v_notify_outbox_streams, v_msg.stream_id);
    END IF;

    -- Pinning is ownership/routing, unchanged by 114 (the cold-notify tracking that
    -- used to ride this block is gone; the notify decision now keys on queue state).
    -- 216: the pin is collected here and written after the audit position fill below, so this function
    -- locks wh_outbox before wh_active_streams. The emit chain reads a stream's pinned owner and falls back
    -- to p_instance_id when none is pinned, which is the owner the pin would have named.
    IF v_was_new AND v_msg.stream_id IS NOT NULL AND p_instance_id IS NOT NULL THEN
      v_pin_streams := array_append(v_pin_streams, v_msg.stream_id);
      v_pin_partitions := array_append(v_pin_partitions, COALESCE(v_partition, 0));
    END IF;

    RETURN QUERY SELECT v_msg.msg_id AS message_id, v_msg.stream_id AS stream_id, v_was_new AS was_newly_created;
  END LOOP;

  -- 573 (#2551): the inserted events are handed on in the order the producer emitted them (their position in
  -- p_messages), not in the loop's lock order, which sorts them by stream and id. The refusals judge "first" and
  -- "after" by position in these arrays, and the chain numbers each stream in their order: an id is time-ordered,
  -- never stream position.
  IF cardinality(v_inserted_event_ids) > 1 THEN
    SELECT array_agg(k.id ORDER BY k.pos), array_agg(k.sid ORDER BY k.pos), array_agg(k.bits ORDER BY k.pos),
           array_agg(k.type_name ORDER BY k.pos)
      INTO v_inserted_event_ids, v_inserted_event_streams, v_inserted_event_flags, v_inserted_event_types
    FROM unnest(v_inserted_event_ids, v_inserted_event_streams, v_inserted_event_flags, v_inserted_event_types,
                v_inserted_event_positions) AS k(id, sid, bits, type_name, pos);
  END IF;

  -- 228 (#1546): an event that would make its stream hold both ephemeral and Sourced events is refused before the
  -- copy. A refusal the caller awaits raises (the whole call rolls back); any other is dead-lettered, which moves its
  -- outbox row out of the queue, and is left out of the copy so the rest of the write is stored.
  -- 266 (#1733): an event the caller awaits that a sealed stream refuses raises SQLSTATE WHS01 (StreamSealedException)
  -- and the whole call rolls back, as the mixed-stream refusal raises for it. Checked first, so an awaited event that is
  -- both is reported as sealed. Every other refused event is dead-lettered by the emit chain, which stores the rest.
  -- 271 (#1738): then one the caller awaits that an archived stream refuses raises SQLSTATE WHA01 (Refuse) or WHA02
  -- (AutoRestore: the caller restores the stream and retries once), and the whole call rolls back. After the seal, so a
  -- sealed archived stream is reported as sealed. Every other refused event is dead-lettered by the emit chain.
  IF cardinality(v_raise_event_ids) > 0 THEN
    PERFORM __SCHEMA__._wh_raise_sealed_stream_outbox_events(
      v_inserted_event_ids, v_inserted_event_streams, v_inserted_event_flags, v_inserted_event_types, v_raise_event_ids, p_now);
    PERFORM __SCHEMA__._wh_raise_archived_stream_outbox_events(
      v_inserted_event_ids, v_inserted_event_streams, v_raise_event_ids);
  END IF;

  IF cardinality(v_inserted_event_ids) > 0 THEN
    v_refused_event_ids := __SCHEMA__._wh_refuse_mixed_stream_outbox_events(
      v_inserted_event_ids, v_inserted_event_streams, v_inserted_event_flags, v_inserted_event_types,
      v_raise_event_ids, p_instance_id);
    IF cardinality(v_refused_event_ids) > 0 THEN
      v_inserted_event_ids := ARRAY(
        SELECT kept.id FROM unnest(v_inserted_event_ids) WITH ORDINALITY AS kept(id, ord)
        WHERE kept.id <> ALL(v_refused_event_ids) ORDER BY kept.ord);
    END IF;
  END IF;

  IF cardinality(v_inserted_event_ids) > 0 THEN
    -- 840 (#2659): the versions the chain's append checks, handed over in a transaction-local setting so the chain keeps
    -- its signature (a replay of an older definition must replace it, never add an overload beside it). Set only when a
    -- write names one, cleared after the call; a raise rolls the setting back with everything else.
    IF cardinality(v_expected_event_ids) > 0 THEN
      PERFORM set_config('whizbang.expected_stream_versions',
        (SELECT jsonb_agg(jsonb_build_object('event_id', e.event_id, 'version', e.version))
         FROM unnest(v_expected_event_ids, v_expected_versions) AS e(event_id, version))::TEXT,
        true);
    END IF;
    PERFORM __SCHEMA__._emit_event_store_chain(
      v_inserted_event_ids,
      p_instance_id,
      p_lease_expiry,
      p_now,
      p_partition_count
    );
    IF cardinality(v_expected_event_ids) > 0 THEN
      PERFORM set_config('whizbang.expected_stream_versions', '', true);
    END IF;
    -- 927 (#2832): the chain dead-lettered an event the event store already held for another emission, and noted it in
    -- a transaction-local setting it writes only then. An event whose caller awaits the write is raised instead
    -- (SQLSTATE WHD01) and the whole call, the dead letter with it, rolls back. One setting read on an awaited write.
    IF cardinality(v_raise_event_ids) > 0 THEN
      SELECT c.value INTO v_collision
      FROM jsonb_each_text(COALESCE(NULLIF(current_setting('whizbang.derived_id_collisions', true), ''), '{}')::jsonb) c
      WHERE c.key::UUID = ANY(v_raise_event_ids)
      ORDER BY c.key
      LIMIT 1;
      IF FOUND THEN
        RAISE EXCEPTION USING
          ERRCODE = 'WHD01',
          MESSAGE = v_collision,
          HINT = 'Two different emissions derived one id; the second was refused rather than dropped as a duplicate.';
      END IF;
    END IF;

    -- 114: the perspective edge is decided AFTER the emit chain, so it rings only for
    -- streams whose perspective queue was empty before this call AND for which this
    -- call actually created work items (our own inserts are visible in-transaction).
    -- Association-less event types create no work and therefore never ring here.
    IF cardinality(v_empty_persp_streams) > 0 THEN
      SELECT COALESCE(array_agg(DISTINCT pe.stream_id), ARRAY[]::UUID[])
        INTO v_notify_persp_streams
        FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.stream_id = ANY(v_empty_persp_streams)
          AND pe.processed_at IS NULL;
    END IF;
  END IF;

  -- 216 (#1485): each audit record stored by this call takes its event's version, read by primary key. The
  -- chain above has stored the events this call carried; an event stored by an earlier call is found too. An
  -- event not yet stored (its write is still to come) leaves the record at 0.
  IF cardinality(v_audit_record_ids) > 0 THEN
    UPDATE __SCHEMA__.wh_outbox o
    SET event_data = jsonb_set(o.event_data::jsonb, __AUDIT_ORIGINAL_STREAM_POSITION_PATH__, to_jsonb(es.version::BIGINT))
    FROM unnest(v_audit_record_ids, v_audited_event_ids) AS a(record_id, audited_event_id)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = a.audited_event_id
    WHERE o.message_id = a.record_id;
  END IF;

  -- Pin the streams collected above: the first message of a stream names its partition, as the per-message
  -- insert did. Sorted by stream id, so two calls pinning the same streams take them in one order.
  IF cardinality(v_pin_streams) > 0 THEN
    INSERT INTO __SCHEMA__.wh_active_streams
      (stream_id, partition_number, assigned_instance_id, last_activity_at)
    -- 567 (#2555): in map mode the first writer is not the stream's owner; the row records the stream and its
    -- partition, and the partition's owner is named when it claims.
    SELECT DISTINCT ON (p.stream_id) p.stream_id, p.partition_number, CASE WHEN v_map THEN NULL ELSE p_instance_id END, p_now
    FROM unnest(v_pin_streams, v_pin_partitions) WITH ORDINALITY AS p(stream_id, partition_number, ord)
    ORDER BY p.stream_id, p.ord
    ON CONFLICT (stream_id) DO NOTHING;
  END IF;

  IF cardinality(v_notify_outbox_streams) > 0 THEN
    PERFORM __SCHEMA__.notify_instance_owners(__CATEGORY_OUTBOX__, v_notify_outbox_streams);
  END IF;
  IF cardinality(v_notify_persp_streams) > 0 THEN
    PERFORM __SCHEMA__.notify_instance_owners(__CATEGORY_PERSPECTIVE__, v_notify_persp_streams);
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.store_outbox_messages(JSONB, UUID, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER) IS
  'Stores new outbox messages (149, 161), links each keyed collective to the one stored before it on its key '
  '(190, #1003), and fills each audit record''s stream position from its stored event (216, #1485), in the same '
  'transaction. 228: refuses an event that would make its stream hold both ephemeral and Sourced events (WHIZ133, '
  '#1546), raising when the element asks for it and dead-lettering the row otherwise. 232: reads every bit of flags '
  'written as a name list, and raises 22P02 on a name EventFlags does not define (#1612). 241 (#1722): a message '
  'recovered from a dead letter (RecoveredFromDeadLetterId) re-enters here as one more arrival: it claims its dead '
  'letter and its row names it for complete_outbox_published to settle. 266: raises SQLSTATE WHS01 '
  '(StreamSealedException) for an event the caller awaits on a sealed stream (#1733). 271: and SQLSTATE WHA01 or WHA02 '
  '(StreamArchivedException) for one on an archived stream, by its type''s AppendToArchived policy (#1738). 559: writes '
  'the hold the origin decided for a published event (SequenceHoldMilliseconds) as sequence_hold_until (#2542). '
  '567 (#2555): with the service''s switch on, no stored owner is pinned or leased to; leased by partition (wh_i_own). 573 (#2551): hands the events it inserted to the refusals and the emit chain in the order the producer emitted them (their position in p_messages), never sorted by id. '
  '840 (#2659): an event of a write its caller awaits that names ExpectedStreamVersion is checked by the emit chain''s '
  'append, which raises SQLSTATE WHV01 (StreamVersionConflictException) when the stream moved since the version was read. '
  '927 (#2832): a message whose derived id the outbox or the event store already holds for another emission (a different '
  'derivation fingerprint, the envelope''s dfp) raises SQLSTATE WHD01 (DerivedIdCollisionException) when its caller awaits '
  'the write and is dead-lettered (reason 34) otherwise; the same fingerprint, or none, is deduplicated as before. 1143 (#2958): in map mode each row records the owner of its partition '
  'as its intake owner (wh_outbox.intake_owner), resolved once per call, in the insert it already makes.';

-- ── _emit_event_store_chain: last word 992, copied whole; 1143: its perspective work names its intake owner ──
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:ANewCopyAfterACutCarriedItsKey_IsNotCountedAgain_AndLaterCutsOfItMoveNothingAsync</tests>
-- <docs>fundamentals/security/subject-data-protection#how-it-works</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedEventsEndToEndTests.cs:AProtectedEvent_IsStoredAndSentAsCiphertext_TaggedWithItsSubjects_AndAPerspectiveAppliesPlaintextAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/DapperProtectedEventsTests.cs:AnOutboxCopy_IsStoredTaggedWithTheSubjectsItsMetadataCarriesAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerQueuesSqlTests.cs:TheOutboxChain_InMapMode_QueuesPerspectiveWorkNamingThePartitionsOwner_EvenWhenAnotherInstanceWroteItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._emit_event_store_chain(
  p_outbox_message_ids UUID[],
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER DEFAULT 10000
) RETURNS INTEGER AS $$
DECLARE
  v_stored_event_ids UUID[];
  v_count INTEGER;
  c_field_message_id CONSTANT TEXT := __ENVELOPE_FIELD_MESSAGE_ID__;  -- NOSONAR S1192: the field name recurs per function; PL/pgSQL has no file-level constants
  c_field_hops CONSTANT TEXT := 'Hops';
  c_source_perspective CONSTANT TEXT := __CATEGORY_PERSPECTIVE__;
  -- Migration 061: collective routing sink + flag bit (EventFlags.Collective = 1 << 0).
  c_collective_sink CONSTANT TEXT := '__collective__';
  c_flag_collective CONSTANT INTEGER := 1;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  -- 260: EventFlags.Ephemeral (1 << 3) | EventFlags.Compacted (1 << 4), the events the lifecycle ledger does not count.
  c_flags_off_the_ledger CONSTANT INTEGER := 24;
  c_flag_terminal CONSTANT INTEGER := 64;  -- 266: EventFlags.Terminal (1 << 6)
  c_flag_superseding CONSTANT INTEGER := 128;  -- 295: EventFlags.Superseding (1 << 7)
  v_superseding_ids UUID[];                -- 295: the stored events that carry a superseding key
  v_streams UUID[];                        -- 266: the batch's streams, in lock order
  v_ends_a_stream BOOLEAN;                 -- 266: the batch carries a terminal event
  v_any_sealed BOOLEAN;                    -- 271: a stream of the batch is sealed
  v_any_archived BOOLEAN;                  -- 271: a stream of the batch is archived (and not sealed)
  v_write_form TEXT;                       -- 285: Full, Slim or Linked
  v_full_for TEXT[];                       -- 285: the type names and namespaces kept full
  v_trim BOOLEAN;                          -- 537: the trim gate is open (wh_settings metadata_trim_row_values)
  v_pack BOOLEAN;                          -- 720: the packing gate is open (the packed-vectors conversion is journaled)
  v_keep_all BOOLEAN;                      -- 285: debug mode or the Full form keeps every row full
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  -- 927 (#2832): the events this call would copy, so a copy that stored fewer is known without a read.
  v_candidate_count INTEGER;
BEGIN
  IF p_outbox_message_ids IS NULL OR cardinality(p_outbox_message_ids) = 0 THEN
    RETURN 0;
  END IF;

  -- Per-stream advisory locks. Without these, two concurrent transactions can both
  -- read MAX(version)=N from wh_event_store and both attempt INSERT at version=N+1,
  -- violating idx_event_store_stream UNIQUE(stream_id, version) (PG error 23505). The
  -- legacy process_work_batch ran serially through one ProcessWorkBatchAsync call so
  -- the race didn't exist; the new path lets parallel handlers / strategy flushes
  -- target the same stream concurrently.
  --
  -- Lock order is the stream id, sorted ascending, which keeps the nesting deadlock-free between
  -- any pair of transactions touching overlapping stream sets.
  -- pg_advisory_xact_lock auto-releases at commit/rollback.
  -- 266 (#1733): the read that finds the batch's streams also notes whether the batch ends one, so the sealing check
  -- below costs no second read of the batch.
  SELECT array_agg(b.sid ORDER BY b.sid), COALESCE(bool_or(b.ends_stream), false)
    INTO v_streams, v_ends_a_stream
  FROM (
    SELECT o.stream_id AS sid,
           bool_or(COALESCE(o.flags, 0) & c_flag_terminal <> 0
                   AND COALESCE(o.flags, 0) & c_flags_off_the_ledger = 0) AS ends_stream
    FROM __SCHEMA__.wh_outbox o
    WHERE o.message_id = ANY(p_outbox_message_ids)
      AND o.is_event = true
      AND o.stream_id IS NOT NULL
    GROUP BY o.stream_id
  ) AS b;

  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || streams_to_lock.sid::text))
  FROM (
    SELECT u.sid FROM unnest(v_streams) AS u(sid) ORDER BY u.sid
  ) AS streams_to_lock;

  -- 266 (#1733): a sealed stream refuses every append. The refused event alone is dead-lettered, with the refusal as
  -- its error text, and the copy below stores the rest of the batch; a raise here would fail every stream in the batch
  -- for one sealed stream. Under the locks taken above, so a seal cannot land between this check and the copy.
  -- 271 (#1738): so does an archived stream, by its type's AppendToArchived policy, after the seal (a sealed stream's
  -- refusal is the seal's). One probe per stream of idx_stream_lifecycle_closed, which holds only the sealed and the
  -- archived streams, answers both, so the common case (none of either, no terminal event) costs what 266's probe cost.
  SELECT COALESCE(bool_or(l.sealed_at IS NOT NULL), false),
         COALESCE(bool_or(l.sealed_at IS NULL AND l.state = 'Archived'), false)
    INTO v_any_sealed, v_any_archived
  FROM __SCHEMA__.wh_stream_lifecycle l
  WHERE l.stream_id = ANY(v_streams)
    AND (l.sealed_at IS NOT NULL OR l.state = 'Archived');
  IF v_ends_a_stream OR v_any_sealed THEN
    PERFORM __SCHEMA__._wh_refuse_sealed_stream_outbox_events(p_outbox_message_ids, p_instance_id, p_now);
  END IF;
  IF v_any_archived THEN
    PERFORM __SCHEMA__._wh_refuse_archived_stream_outbox_events(p_outbox_message_ids, p_instance_id, p_now);
    -- 296 (#1734): the archived streams the refusal left alone start their new generation.
    PERFORM __SCHEMA__._wh_start_new_generations(v_streams);
  END IF;

  -- 285 (#1725): the stored-metadata settings, read once for the whole batch.
  SELECT s.write_form, s.full_for, s.keep_all INTO v_write_form, v_full_for, v_keep_all
  FROM __SCHEMA__._wh_metadata_write_settings() s;
  -- 537 (#2323): the trim gate, read once for the whole batch, beside the settings.
  v_trim := __SCHEMA__._wh_metadata_trim_on();
  -- 720 (#2625): the packing gate, read once for the whole batch, beside the trim gate.
  v_pack := __SCHEMA__._wh_vector_packing_on();

  -- Phase 4.5A-equivalent: store outbox events into wh_event_store with sequential versioning.
  -- 573 (#2551): a stream's events are numbered in the order the batch lists them, which is the order the producer
  -- emitted them (store_outbox_messages hands them over in that order), never by id. An id is time-ordered and says
  -- nothing about stream position: a derived id sorts at its cause, so an effect derived from a cause can sort before
  -- it. An id listed twice keeps its first position.
  -- Phase H step 10 slice 3: version is computed via a correlated subquery rather than a
  -- pre-materialized CTE. Inside the per-stream advisory lock the values are equivalent, but
  -- the per-row form is defensive, if a future refactor weakens or bypasses the lock, the
  -- per-row MAX read still picks up any concurrent commits.
  -- Migration 061: o.flags carried into wh_event_store.flags (was dropped here previously).
  WITH outbox_events AS (
    SELECT
      o.message_id,
      o.stream_id,
      o.message_type,
      o.event_data,
      o.metadata,
      o.scope,
      o.flags,
      o.created_at,
      ROW_NUMBER() OVER (PARTITION BY o.stream_id ORDER BY batch.position) AS row_num,
      -- 840 (#2659): the stream version the event's unit of work read, when its append names one.
      expected.version AS expected_version
    FROM (
      SELECT listed.message_id, min(listed.position) AS position
      FROM unnest(p_outbox_message_ids) WITH ORDINALITY AS listed(message_id, position)
      GROUP BY listed.message_id
    ) AS batch
    JOIN __SCHEMA__.wh_outbox o ON o.message_id = batch.message_id
    -- 840 (#2659): the versions store_outbox_messages names for this call, in a transaction-local setting it sets only
    -- when a write names one and clears after the call. Read once per statement; unset or empty, nothing is joined.
    LEFT JOIN jsonb_to_recordset(NULLIF(current_setting('whizbang.expected_stream_versions', true), '')::jsonb)
      AS expected(event_id UUID, version BIGINT)
      ON expected.event_id = o.message_id
    WHERE o.message_id = ANY(p_outbox_message_ids)
      AND o.is_event = true
      AND o.stream_id IS NOT NULL
  ),
  -- Migration 072: materialize the extracted payload + built metadata ONCE, so the pointer INSERT
  -- and the ephemeral body offload read identical values without recomputing the JSON extraction.
  computed_full AS (
    SELECT
      oe.message_id,
      oe.stream_id,
      SPLIT_PART(__SCHEMA__.normalize_event_type(oe.message_type), ',', 1) AS aggregate_type,
      __SCHEMA__.normalize_event_type(oe.message_type) AS event_type,
      -- 720 (#2625): once the packing gate is open, the stored body holds the vectors of a type with registered paths
      -- packed binary32. The wire form (oe.event_data) is unchanged. An event of a type with no paths runs nothing new.
      CASE WHEN vp.paths IS NULL THEN COALESCE(oe.event_data::jsonb -> 'p', oe.event_data::jsonb -> 'Payload', oe.event_data::jsonb -> 'payload')
           ELSE __SCHEMA__._wh_pack_vectors(COALESCE(oe.event_data::jsonb -> 'p', oe.event_data::jsonb -> 'Payload', oe.event_data::jsonb -> 'payload'), vp.paths)
      END AS body_data,
      COALESCE(oe.event_data::jsonb -> 'h', oe.event_data::jsonb -> c_field_hops, oe.event_data::jsonb -> 'hops', '[]'::jsonb) AS hops,
      jsonb_build_object(
        c_field_message_id, COALESCE(oe.event_data::jsonb -> 'id', oe.event_data::jsonb -> c_field_message_id, oe.event_data::jsonb -> 'messageId'),
        c_field_hops, COALESCE(oe.event_data::jsonb -> 'h', oe.event_data::jsonb -> c_field_hops, oe.event_data::jsonb -> 'hops', '[]'::jsonb)
      ) || CASE
        WHEN oe.metadata IS NOT NULL
             AND jsonb_typeof(oe.metadata::jsonb -> 'ett') = 'number'
        THEN jsonb_build_object('ephemeral_expires_at',
               p_now + ((oe.metadata::jsonb ->> 'ett')::int * INTERVAL '1 second'))
        ELSE '{}'::jsonb
      END AS full_meta,
      oe.scope,
      oe.row_num,
      oe.expected_version,
      oe.flags,
      -- 927 (#2832): the fingerprint of the inputs the event's id was derived from, from the envelope (wire 'dfp'); NULL
      -- for a minted id and from a producer built before it.
      (oe.event_data::jsonb ->> 'dfp')::INTEGER AS derivation_fingerprint,
      -- 295 (#1729): a superseding event's key, from the metadata the dispatch or receive path stamped it in. Only
      -- a row carrying the flag gets one, so a stray 'sk' on another event is never read.
      CASE WHEN COALESCE(oe.flags, 0) & c_flag_superseding <> 0 THEN oe.metadata::jsonb ->> 'sk' END AS supersede_key,
      -- 352 (#2124): and its superseding group, beside the key, on a flagged row only.
      CASE WHEN COALESCE(oe.flags, 0) & c_flag_superseding <> 0 THEN oe.metadata::jsonb ->> 'sg' END AS supersede_group,
      -- 932 (#2850): the subjects a protected event's values belong to, stamped in its metadata ('ds') at dispatch.
      __SCHEMA__._wh_subject_ids(oe.metadata::jsonb) AS subject_ids
    FROM outbox_events oe
    -- 720 (#2625): the type's vector paths, read only while the gate is open (a one-time filter: closed, no scan).
    LEFT JOIN LATERAL (
      SELECT p.paths FROM __SCHEMA__.wh_event_vector_paths p
      WHERE v_pack AND p.event_type = __SCHEMA__.normalize_event_type(oe.message_type)
    ) vp ON true
  ),
  -- 285 (#1725): each event's route id, and the metadata its row keeps: the full form (plus the route id) under debug
  -- mode, under the Full form or for a listed type, otherwise the slim form. Pure CPU on values already in hand.
  -- Materialized, so each event's route id is computed once however many times the next step reads it.
  computed_routes AS MATERIALIZED (
    SELECT cf.*, __SCHEMA__._wh_route_id(split_part(cf.event_type, ',', 1), cf.hops) AS route_id
    FROM computed_full cf
  ),
  computed AS (
    SELECT cr.*,
      CASE
        WHEN v_keep_all OR __SCHEMA__._wh_metadata_kept_full(split_part(cr.event_type, ',', 1), v_full_for)
        THEN cr.full_meta || jsonb_build_object('rid', cr.route_id)
        -- 537 (#2323): once the trim gate is open, less what the row holds in its own columns, its event id and scope.
        WHEN v_trim THEN __SCHEMA__._wh_trim_row_values(
               __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id), cr.message_id, cr.scope::jsonb)
        ELSE __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id)
      END AS body_meta
    FROM computed_routes cr
  ),
  stored_events AS (
    INSERT INTO __SCHEMA__.wh_event_store (
      event_id, stream_id, aggregate_id, aggregate_type, event_type,
      scope, version, created_at, flags, supersede_key, supersede_group, derivation_fingerprint, subject_ids
    )
    SELECT
      c.message_id,
      c.stream_id,
      c.stream_id,
      c.aggregate_type,
      c.event_type,
      c.scope,
      -- 840 (#2659): an event whose append names the version its unit of work read is checked against the head this
      -- statement numbers from, under the per-stream locks taken above, in this same statement: no other read, no write.
      -- The check raises SQLSTATE WHV01 and the whole call rolls back when the stream moved since the read.
      CASE
        WHEN c.expected_version IS NULL THEN head.version + c.row_num
        -- The check either passes or raises; the event is numbered from the append's own head either way.
        WHEN __SCHEMA__._wh_checked_stream_version(c.stream_id, c.message_id, c.expected_version, head.hot_version, c.row_num)
          THEN head.version + c.row_num
      END,
      p_now,
      c.flags,
      c.supersede_key,
      c.supersede_group,
      -- 927 (#2832): written by the insert that writes the row.
      c.derivation_fingerprint,
      -- 932 (#2850): and the subjects, by the same insert.
      c.subject_ids
    FROM computed c
    -- 296 (#1734): a stream with nothing hot in a batch that held an archived stream may be a new generation, which
    -- continues from its ledger row's last version; any other batch reads nothing more. 840: read once per row as before,
    -- as a lateral so the check above compares against the same head the version is numbered from.
    -- The highest stored version is kept apart (hot_version) for the check, which reads wh_stream_head only when it is null.
    CROSS JOIN LATERAL (
      SELECT hot.version AS hot_version,
             COALESCE(hot.version,
                      CASE WHEN v_any_archived THEN
                        (SELECT l.last_version FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = c.stream_id)
                      END,
                      0) AS version
      FROM (SELECT MAX(es.version) AS version FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = c.stream_id) AS hot
    ) AS head
    -- Phase H step 10 slice 4: DO NOTHING with NO constraint specifier so PG handles BOTH the
    -- event_id PK conflict (idempotent re-store) AND the idx_event_store_stream (stream_id, version)
    -- UNIQUE conflict gracefully. Conflicting rows are silently skipped; the next claim_work cycle
    -- re-attempts them with a fresh MAX(version) snapshot.
    ON CONFLICT DO NOTHING
    RETURNING event_id, stream_id, version, supersede_key
  ),
  -- Migration 077 (full split): offload EVERY body. Joined to stored_events so only events actually
  -- stored this call get a body row; ON CONFLICT keeps re-store idempotent.
  stored_bodies AS (
    INSERT INTO __SCHEMA__.wh_event_body (event_id, event_data, metadata)
    SELECT c.message_id, c.body_data, c.body_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    -- Constraint-LESS form (event_id PK is wh_event_body's only constraint, so semantics are
    -- identical), keeps the emit-chain source free of constraint-specific ON CONFLICT forms,
    -- which the version-ordering regression lock forbids (a specific-constraint form on
    -- wh_event_store once let idx_event_store_stream conflicts bubble up as PG 23505).
    ON CONFLICT DO NOTHING
    RETURNING event_id
  ),
  -- 285 (#1725): under the Linked form, the full form is appended to the staging table for maintenance to distill into
  -- routes and traces. Append-only: the key is new for every stored event, so there is nothing to check.
  staged_metadata AS (
    INSERT INTO __SCHEMA__.wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata)
    SELECT c.message_id, p_now, c.route_id, split_part(c.event_type, ',', 1), c.full_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE v_write_form = 'Linked'
  ),
  -- Migration 087 (A1c): incrementally fold the just-stored events into wh_stream_digests.
  -- Bucket + predicates mirror ComputeStreamDigestsAsync (the full-sweep recompute) exactly:
  -- ephemeral (flags & 8) and at-most-once occurrences are excluded; XOR is self-inverse, so
  -- ON CONFLICT folds new hashes in by XOR. Joined to stored_events so an idempotent re-store
  -- (ON CONFLICT DO NOTHING above) never double-folds. Bucket conflicts across concurrent
  -- transactions are impossible here: the bucket key contains stream_id and the per-stream
  -- advisory locks serialize same-stream emits; ORDER BY is belt-and-suspenders lock ordering.
  -- The zero-uuid origin bucket = locally-originated events; a non-zero origin = events
  -- received FROM that origin (inbox flavor only).
  digest_folds AS (
    -- 336 (#2106): every lane, through the one fold helper. Referenced by the statement's final SELECT, so it
    -- always runs (a CTE that writes nothing runs only when read).
    SELECT __SCHEMA__._wh_fold_stream_digests(
      array_agg(__EMPTY_UUID__::uuid), array_agg(COALESCE(c.scope::jsonb ->> 't', '')), array_agg(c.event_type),
      array_agg(c.stream_id),
      -- 461 (#2364): a superseding copy counts as its key's slot, once: only when the store holds no copy of its key yet,
      -- and only the first such copy of this batch. The slot is passed already: the rows this statement stores are not
      -- visible to it, so the helper could not read them back.
      array_agg(CASE WHEN c.supersede_key IS NULL THEN c.message_id
                     ELSE __SCHEMA__._wh_slot_id(c.stream_id, COALESCE(c.supersede_group, c.event_type), c.supersede_key) END),
      'fold', p_now, TRUE) AS folded
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE __DIGEST_ELIGIBLE_V2__(c)
      AND (c.supersede_key IS NULL
           OR (NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_event_store o
                 WHERE o.stream_id = c.stream_id
                   AND COALESCE(o.supersede_group, o.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND o.supersede_key = c.supersede_key
                   -- 987: in this service's own lane; a received copy of the key is counted in its origin's lane.
                   AND o.origin_service_id IS NULL)
               -- 989: nor a key a cut carried for this lane, which stands for its oldest copy.
               AND NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_carried_slots cs
                 WHERE cs.lane = __EMPTY_UUID__::uuid AND cs.stream_id = c.stream_id
                   AND cs.slot_group = COALESCE(c.supersede_group, c.event_type) AND cs.slot_key = c.supersede_key)
               AND NOT EXISTS (
                 SELECT 1 FROM computed c2
                 JOIN stored_events se2 ON se2.event_id = c2.message_id
                 WHERE c2.stream_id = c.stream_id
                   AND COALESCE(c2.supersede_group, c2.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND c2.supersede_key = c.supersede_key
                   AND se2.version < se.version)))
  ),
  -- 260 (#1732): the stream lifecycle ledger. One row per stream this call stored a Sourced event on, in the same
  -- statement as the copy: one set-based upsert per batch, grouped by stream (never a write per event), in stream id
  -- order under the per-stream advisory locks taken above, so it can wait only on a batch that holds the same stream.
  -- An event that is ephemeral or a compaction origin (flags & 24) does not count, and neither does a stream-less event:
  -- an ephemeral stream is reaped by its time to live and never reaches end of life. The update touches no indexed
  -- column (last_version, approx_bytes, and a bucket that changes only when the UTC hour does), so it stays heap-only.
  -- 266 (#1733): a terminal event among them seals the stream in this statement, so the event and the seal commit
  -- together; every other append writes state, sealed_at and sealed_reason back unchanged, which keeps it heap-only.
  lifecycle_upsert AS (
    INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
      (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes,
       state, sealed_at, sealed_reason)
    SELECT
      se.stream_id,
      (array_agg(c.aggregate_type ORDER BY se.version))[1],
      (array_agg(c.scope::jsonb ->> 't' ORDER BY se.version))[1],
      p_now,
      date_trunc('hour', p_now, 'UTC'),
      MAX(se.version),
      SUM(COALESCE(pg_column_size(c.body_data), 0) + COALESCE(pg_column_size(c.body_meta), 0)),
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN 'Sealed' ELSE 'Active' END,
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN p_now END,
      (array_agg(__SCHEMA__._wh_terminal_seal_reason(c.aggregate_type, c.message_id) ORDER BY se.version)
         FILTER (WHERE COALESCE(c.flags, 0) & c_flag_terminal <> 0))[1]
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE COALESCE(c.flags, 0) & c_flags_off_the_ledger = 0
      AND se.stream_id <> __EMPTY_UUID__::uuid
    GROUP BY se.stream_id
    ORDER BY se.stream_id
    ON CONFLICT (stream_id) DO UPDATE SET
      last_version = GREATEST(l.last_version, EXCLUDED.last_version),
      approx_bytes = l.approx_bytes + EXCLUDED.approx_bytes,
      last_appended_bucket = GREATEST(l.last_appended_bucket, EXCLUDED.last_appended_bucket),
      state = CASE WHEN EXCLUDED.sealed_at IS NOT NULL AND l.sealed_at IS NULL AND l.state = 'Active'
                   THEN 'Sealed' ELSE l.state END,
      sealed_reason = CASE WHEN l.sealed_at IS NULL THEN EXCLUDED.sealed_reason ELSE l.sealed_reason END,
      sealed_at = COALESCE(l.sealed_at, EXCLUDED.sealed_at)
  )
  -- 927 (#2832): and how many events the copy was given, counted over the rows already computed (no read).
  SELECT array_agg(event_id), array_agg(event_id) FILTER (WHERE supersede_key IS NOT NULL),
         (SELECT count(*) FROM computed)
    INTO v_stored_event_ids, v_superseding_ids, v_candidate_count
  FROM stored_events CROSS JOIN digest_folds;
  v_stored_event_ids := COALESCE(v_stored_event_ids, '{}');
  v_count := cardinality(v_stored_event_ids);

  -- 927 (#2832): an event the copy skipped was already stored (ON CONFLICT DO NOTHING), or lost a version race. Only then
  -- is the store read again, to tell a retry (the same fingerprint, a silent no-op as before) from another emission
  -- that derived the same id (refused: dead-lettered, and raised to an awaiting caller by store_outbox_messages). An
  -- ordinary batch stores every event and reads nothing more.
  IF v_count < v_candidate_count THEN
    PERFORM __SCHEMA__._wh_refuse_outbox_derived_id_collisions(p_outbox_message_ids, v_stored_event_ids, p_instance_id);
  END IF;

  -- 295 (#1729): a stored superseding event queues the older events of its stream, type and key for the reaper. A
  -- separate statement, so it sees every event this batch stored as well as the ones before it. Skipped outright when
  -- the batch stored none, so an ordinary batch pays nothing; otherwise one probe of idx_event_store_superseding per
  -- superseding event.
  IF v_superseding_ids IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_queue_superseded_events(v_superseding_ids, p_now);
  END IF;

  IF v_count = 0 THEN
    RETURN 0;
  END IF;

  -- Phase 4.6-equivalent: auto-create perspective events for matching event types.
  -- Phase H step 6 slice 2: populate partition_number via compute_partition(stream_id, p_partition_count)
  -- so claim_orphaned_perspective_events can apply partition-modulo load balancing symmetric
  -- with the outbox / inbox claim paths.
  -- Slice 26.14: route the lease through wh_active_streams. When a live owner is pinned for
  -- the stream, lease to that owner regardless of which instance ran the commit, eliminates
  -- the cross-instance saga race (different instances commit to the same stream, each
  -- selfishly leasing to themselves, drainer races) that produced the residual ~1000 cursor
  -- inversions in a production run. When no live owner is pinned yet (new stream OR stale owner),
  -- fall back to the commit instance so sync paths (UI waiting on a perspective checkpoint)
  -- don't pay claim_orphaned-polling-interval latency on first-event-per-stream.
  INSERT INTO __SCHEMA__.wh_perspective_events (
    event_work_id, stream_id, perspective_name, event_id,
    partition_number, status, attempts, created_at, instance_id, lease_expiry, priority, stream_version, intake_owner
  )
  SELECT DISTINCT
    gen_random_uuid(),
    es.stream_id,
    ma.target_name,
    es.event_id,
    __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
    1,                  -- Stored flag
    0,
    p_now,
    -- Slice 26.14: when caller is actively leasing (p_lease_expiry IS NOT NULL),
    -- route through wh_active_streams to the stream's pinned owner. When caller passed
    -- NULL p_lease_expiry / NULL p_instance_id (strategy-flush path, "leave unleased so
    -- claim_orphaned picks it up"), preserve that contract; otherwise we'd land in
    -- instance_id-set-but-lease-NULL purgatory that claim_orphaned's filter excludes.
    -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
    -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
    CASE WHEN p_lease_expiry IS NULL THEN NULL
         WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
         ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
    CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
    COALESCE(src.priority, 150),  -- 149: the projection is scheduled with the source row's number
    es.version,                   -- 922 (#2800): the claim orders and blocks the stream's work by it
    -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
    CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po WHERE po.partition_number = __SCHEMA__.compute_partition(es.stream_id, p_partition_count) % 10000) END
  FROM __SCHEMA__.wh_event_store es
  LEFT JOIN __SCHEMA__.wh_outbox src ON src.message_id = es.event_id
  INNER JOIN __SCHEMA__.wh_message_associations ma
    ON es.event_type = ma.normalized_message_type
    AND ma.association_type = c_source_perspective
  LEFT JOIN LATERAL (
    SELECT ast.assigned_instance_id
    FROM __SCHEMA__.wh_active_streams ast
    WHERE ast.stream_id = es.stream_id
      AND ast.assigned_instance_id IS NOT NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_service_instances si
        WHERE si.instance_id = ast.assigned_instance_id
      )
      -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
      AND NOT v_map
  ) owner ON TRUE
  WHERE es.event_id = ANY(v_stored_event_ids)
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
      WHERE pe_check.stream_id = es.stream_id
        AND pe_check.perspective_name = ma.target_name
        AND pe_check.event_id = es.event_id
    )
  ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;

  -- Migration 061: collective-event routing. A collective event carries no perspective
  -- association, route it to the single fixed __collective__ sink so the perspective worker
  -- dispatches it via ICollectiveDispatcher exactly once (the dispatcher fans out to every
  -- matching model handler internally). One sink row per collective event, driven by the
  -- flag bit, independent of associations. Same partition / owner-lease / dedupe semantics as
  -- the association branch above.
  INSERT INTO __SCHEMA__.wh_perspective_events (
    event_work_id, stream_id, perspective_name, event_id,
    partition_number, status, attempts, created_at, instance_id, lease_expiry, priority, stream_version, intake_owner
  )
  SELECT DISTINCT
    gen_random_uuid(),
    es.stream_id,
    c_collective_sink,
    es.event_id,
    __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
    1,                  -- Stored flag
    0,
    p_now,
    -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
    -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
    CASE WHEN p_lease_expiry IS NULL THEN NULL
         WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
         ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
    CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
    COALESCE(src.priority, 150),  -- 149: the projection is scheduled with the source row's number
    es.version,                   -- 922 (#2800): the claim orders and blocks the stream's work by it
    -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
    CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po WHERE po.partition_number = __SCHEMA__.compute_partition(es.stream_id, p_partition_count) % 10000) END
  FROM __SCHEMA__.wh_event_store es
  LEFT JOIN __SCHEMA__.wh_outbox src ON src.message_id = es.event_id
  LEFT JOIN LATERAL (
    SELECT ast.assigned_instance_id
    FROM __SCHEMA__.wh_active_streams ast
    WHERE ast.stream_id = es.stream_id
      AND ast.assigned_instance_id IS NOT NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_service_instances si
        WHERE si.instance_id = ast.assigned_instance_id
      )
      -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
      AND NOT v_map
  ) owner ON TRUE
  WHERE es.event_id = ANY(v_stored_event_ids)
    AND (es.flags & c_flag_collective) = c_flag_collective
    -- 391 (#2145): only a type a handler on this service applies, once every service registered here gates.
    AND __SCHEMA__._wh_collective_row_wanted(es.event_type)
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
      WHERE pe_check.stream_id = es.stream_id
        AND pe_check.perspective_name = c_collective_sink
        AND pe_check.event_id = es.event_id
    )
  ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;

  -- Slice 26.4: wake the commit-order stamper. PG buffers NOTIFY until COMMIT and
  -- dedups (channel, payload) within the transaction, so a tx storing 10k events
  -- delivers exactly one wh_committed notification to each LISTEN-er. The stamper
  -- is the only listener; on wake it runs stamp_pending_commit_sequences within ~1ms
  -- instead of waiting for its polling tick.
  PERFORM __SCHEMA__._queue_doorbell('wh_committed', '');

  RETURN v_count;
END;
$$ LANGUAGE plpgsql;


COMMENT ON FUNCTION __SCHEMA__._emit_event_store_chain(UUID[], UUID, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER) IS
  'Copies the given outbox events into the event store and queues their perspective work (the outbox emit chain). '
  '1143 (#2958): each work row records the owner of its partition as its intake owner in map mode.';

-- ── _wh_emit_received_events: last word 1142, copied whole; 1143: its perspective work names its intake owner ──
SELECT __SCHEMA__.drop_all_overloads('_wh_emit_received_events');

-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:ANewCopyAfterACutCarriedItsKey_IsNotCountedAgain_AndLaterCutsOfItMoveNothingAsync</tests>
-- <docs>fundamentals/security/subject-data-protection#how-it-works</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedEventsEndToEndTests.cs:AProtectedEvent_IsStoredAndSentAsCiphertext_TaggedWithItsSubjects_AndAPerspectiveAppliesPlaintextAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/DapperProtectedEventsTests.cs:AnOutboxCopy_IsStoredTaggedWithTheSubjectsItsMetadataCarriesAsync</tests>
-- <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveOriginVersionSqlTests.cs:APositionedVersionedEvent_ArrivingAfterUnpositionedUnversionedOnesWithHigherIds_DeclaresWhatTheReplayNeedsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceiveOriginVersionSqlTests.cs:TheMarks_DeclareWhenTheReplayNeedsIt_WithVersionsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.cs:TheMarks_DeclareExactlyWhenTheReplayNeedsIt_AndAs898sWalkDoesAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerQueuesSqlTests.cs:TheInboxChain_InMapMode_QueuesPerspectiveWorkNamingThePartitionsOwnerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_emit_received_events(
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER DEFAULT 10000,
  -- 1142 (#2958): the streams to store; NULL stores every stream the instance holds, as the claim's pass does.
  p_stream_ids UUID[] DEFAULT NULL
) RETURNS INTEGER AS $$
DECLARE
  v_stored_event_ids UUID[];
  v_count INTEGER;
  v_local_service_id UUID;
  c_field_message_id CONSTANT TEXT := __ENVELOPE_FIELD_MESSAGE_ID__;
  c_field_hops CONSTANT TEXT := 'Hops';
  c_source_perspective CONSTANT TEXT := __CATEGORY_PERSPECTIVE__;
  -- Migration 061: collective routing sink + flag bit (EventFlags.Collective = 1 << 0).
  c_collective_sink CONSTANT TEXT := '__collective__';
  c_flag_collective CONSTANT INTEGER := 1;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  -- 260: EventFlags.Ephemeral (1 << 3) | EventFlags.Compacted (1 << 4), the events the lifecycle ledger does not count.
  c_flags_off_the_ledger CONSTANT INTEGER := 24;
  -- 228 (#1546): the rows this pass would copy, for the refusal before the copy.
  v_candidate_ids UUID[];
  v_candidate_streams UUID[];
  v_candidate_flags INTEGER[];
  v_candidate_types TEXT[];
  c_flag_terminal CONSTANT INTEGER := 64;  -- 266: EventFlags.Terminal (1 << 6)
  c_flag_superseding CONSTANT INTEGER := 128;  -- 295: EventFlags.Superseding (1 << 7)
  v_superseding_ids UUID[];                -- 295: the stored events that carry a superseding key
  v_sealed_refused UUID[];                 -- 266: the rows a sealed stream refused
  v_any_sealed BOOLEAN;                    -- 271: a candidate's stream is sealed
  v_any_archived BOOLEAN;                  -- 271: a candidate's stream is archived (and not sealed)
  v_archived_refused UUID[];               -- 271: the rows an archived stream refused
  v_write_form TEXT;                       -- 285: Full, Slim or Linked
  v_full_for TEXT[];                       -- 285: the type names and namespaces kept full
  v_trim BOOLEAN;                          -- 537: the trim gate is open (wh_settings metadata_trim_row_values)
  v_pack BOOLEAN;                          -- 720: the packing gate is open (the packed-vectors conversion is journaled)
  v_keep_all BOOLEAN;                      -- 285: debug mode or the Full form keeps every row full
  v_any_collective BOOLEAN;                -- 367: an event this pass stored carries the collective flag
  -- 551 (#1630): the failure reasons a held-back row's state is read and written with (MessageFailureReason).
  c_reason_awaiting_stream_head CONSTANT INTEGER := 30;  -- AwaitingStreamHead
  c_reason_lease_expired CONSTANT INTEGER := 6;          -- LeaseExpired, as the claim's lapsed-lease branch records it
  c_reason_unknown CONSTANT INTEGER := 99;               -- Unknown, the column's default: a row that has not failed
  -- 853 (#1627): an order-critical event waiting, for a bounded time, for its predecessor (AwaitingPredecessor), and the
  -- rows this pass held back for that reason.
  c_reason_awaiting_predecessor CONSTANT INTEGER := 32;
  v_gap_waiting UUID[];
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  -- 928 (#2832): rows a stamp marked finished; more than this pass stored means some event was already in the store.
  v_stamped INTEGER;
BEGIN
  -- Migration 087: resolve the LOCAL service id once. store_inbox_messages (062) COALESCEs a
  -- missing envelope SourceServiceId to the local id, so a wh_inbox row attributed to SELF (or
  -- zero) is a locally-originated event (loopback), its origin_service_id must stay NULL,
  -- matching the 046 contract ("NULL for locally-originated events").
  SELECT service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config LIMIT 1;

  -- Phase H step 10 slice 2: per-stream advisory locks. Mirrors _emit_event_store_chain (lines
  -- 311-329). Without these, two concurrent claim_work calls (e.g., NOTIFY-driven wake racing
  -- a heartbeat-driven poll) can both read MAX(version)=N from wh_event_store for the same
  -- stream and both attempt INSERT at version=N+1, violating idx_event_store_stream
  -- UNIQUE(stream_id, version) (PG error 23505). Reproduced in production on a consumer's
  -- service during job creation. Lock order is hashtext(stream_id::text), sorted ASC,
  -- ensures deadlock-free nesting between any pair of transactions touching overlapping stream
  -- sets. pg_advisory_xact_lock auto-releases at commit/rollback.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || sid::text))
  FROM (
    -- 162: every column this pass reads is on wh_inbox_state, so the lock pass never touches the
    -- wide message row at all. chain_emitted_at moved here precisely so this predicate stays on one
    -- table and one partial index can cover it; see idx_inbox_state_chain_pending.
    SELECT DISTINCT ist.stream_id AS sid
    FROM __SCHEMA__.wh_inbox_state ist
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      -- 158: only rows this chain has never read (idx_inbox_state_chain_pending); every held row was
      -- read against the event store on every poll before, twice.
      AND ist.chain_emitted_at IS NULL
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
    ORDER BY ist.stream_id
  ) AS streams_to_lock;

  -- 367: no candidate, nothing to copy. The lock pass selects by the same predicate as every later read of this pass
  -- (the refusals' candidates, the copy's inbox_events), so when it locks nothing they find nothing, and only the stamp
  -- below has work: rows whose event is already stored. Each statement skipped is one not planned, and this function
  -- inherits claim_work's force_custom_plan. A row a concurrent claim commits after this read is not lost: it is still
  -- unstamped, so the next claim's guard runs this pass for it, as it would have after any pass that missed it.
  IF NOT FOUND THEN
    UPDATE __SCHEMA__.wh_inbox_state ist
    SET chain_emitted_at = p_now,
        -- 551 (#1630): a row that waited for its stream's head and is now stored no longer waits.
        -- 853 (#1627): so does a row that waited for its predecessor.
        failure_reason = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                              THEN c_reason_unknown ELSE ist.failure_reason END,
        error = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                     THEN NULL ELSE ist.error END
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      );
    -- 928 (#2832): every row stamped here found its id already stored; each is compared with the stored event.
    GET DIAGNOSTICS v_stamped = ROW_COUNT;
    IF v_stamped > 0 THEN
      PERFORM __SCHEMA__._wh_refuse_inbox_derived_id_collisions(p_instance_id, p_now, ARRAY[]::UUID[]);
    END IF;
    RETURN 0;
  END IF;

  -- 228 (#1546): a received event that would make its stream hold both ephemeral and Sourced events is refused
  -- before the copy. Nobody awaits a claim, so every refusal here is dead-lettered: recorded in wh_dead_letters and
  -- its lease row completed in place, so the copy below no longer sees it and the claim never offers it again. The
  -- message row is not touched here: this runs inside claim_work after the stream ledger, and wh_inbox comes first
  -- in the canonical lock order. The rows are the ones the copy reads, by the same predicate, under the locks taken
  -- above.
  --
  -- 574 (#2551): the candidates are listed in RECEIVE ORDER, the order this pass versions each stream in and the order
  -- the refusals judge "first" and "after" by (their position in these arrays). Never by id: an id is time-ordered,
  -- never stream position. Receive order is the order a replay folds the stream in (ReplayEventOrder, #2257), so what
  -- is stored and what a replay folds agree:
  --   * each origin's events in the origin's order: its commit sequence (the origin position the event carries);
  --   * an origin's event that carries no position (0: a fan-out child, or a redelivery that lost it) goes before the
  --     first of its origin's positioned events, in origin order, whose id sorts after its own, and after them all when
  --     none does. This is the replay's rule for it (#2379) and the one fallback to an id: nothing positional exists;
  --   * between origins, the arrival order: each origin's events are dealt, in the origin's order, into the arrival
  --     slots that origin holds (received_at, then origin, then the origin's own order breaking a tie).
  -- A received event of this service, or one with no origin, is one origin (the empty id), as the copy files it.
  WITH cand AS (
    SELECT ist.message_id, ist.stream_id, i.flags, i.message_type, ist.received_at,
           CASE WHEN i.source_service_id IS NULL OR i.source_service_id = __EMPTY_UUID__::uuid
                     OR i.source_service_id = v_local_service_id
                THEN __EMPTY_UUID__::uuid ELSE i.source_service_id END AS origin,
           NULLIF(i.source_commit_sequence, 0) AS origin_seq,
           -- 913 (#2800): the origin stream version, the position of an event published before its stamp.
           i.source_stream_version AS origin_ver
    FROM __SCHEMA__.wh_inbox_state ist
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = ist.message_id
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
  ),
  -- The origin-order key: a positioned event's own (position, id); for an unpositioned event, the (position, id) of the
  -- positioned event it goes just before (#2379), and none when it goes after them all. 913 (#2800): it goes before a
  -- positioned event by their origin stream versions when both carry one, and by id only otherwise.
  keyed AS (
    SELECT k.*,
           COALESCE(k.origin_seq, nx.origin_seq) AS origin_key,
           CASE WHEN k.origin_seq IS NOT NULL THEN k.message_id ELSE nx.message_id END AS origin_key_id
    FROM cand k
    LEFT JOIN LATERAL (
      SELECT p.origin_seq, p.message_id FROM cand p
      WHERE p.stream_id = k.stream_id AND p.origin = k.origin AND p.origin_seq IS NOT NULL
        AND CASE WHEN k.origin_ver IS NOT NULL AND p.origin_ver IS NOT NULL THEN p.origin_ver > k.origin_ver
                 ELSE p.message_id > k.message_id END
      ORDER BY p.origin_seq, p.message_id
      LIMIT 1
    ) AS nx ON k.origin_seq IS NULL
  ),
  -- The event's rank in its origin's order: by the key, an unpositioned event just before the positioned one whose key it
  -- took, the id breaking what is left (the replay's tie-break). 913 (#2800): unpositioned events of one key go those
  -- without an origin version first, then by version, then by id (ReplayEventOrder).
  ranked AS (
    SELECT r.*,
           row_number() OVER (PARTITION BY r.stream_id, r.origin
                              ORDER BY r.origin_key NULLS LAST, r.origin_key_id, (r.origin_seq IS NOT NULL),
                                       (r.origin_ver IS NOT NULL), r.origin_ver, r.message_id)
             AS origin_rank
    FROM keyed r
  ),
  -- The arrival slots, and each slot's rank among its origin's slots.
  slotted AS (
    SELECT s.*,
           row_number() OVER (PARTITION BY s.stream_id ORDER BY s.received_at, s.origin, s.origin_rank) AS slot
    FROM ranked s
  ),
  -- The event of origin rank n takes its origin's n-th slot. Each side is numbered over the whole batch in (stream,
  -- origin, rank) order, so the n-th event and the n-th slot of an origin share one number and the two meet on a single
  -- key: a join on (stream, origin) with the rank as a filter compared every pair of an origin's rows.
  events AS (
    SELECT e.message_id, e.stream_id, e.flags, e.message_type,
           row_number() OVER (ORDER BY e.stream_id, e.origin, e.origin_rank) AS pair
    FROM slotted e
  ),
  slots AS (
    SELECT p.slot, row_number() OVER (ORDER BY p.stream_id, p.origin, p.slot) AS pair
    FROM slotted p
  )
  SELECT array_agg(e.message_id ORDER BY e.stream_id, place.slot), array_agg(e.stream_id ORDER BY e.stream_id, place.slot),
         array_agg(e.flags ORDER BY e.stream_id, place.slot), array_agg(e.message_type ORDER BY e.stream_id, place.slot)
    INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
  FROM events e
  JOIN slots place ON place.pair = e.pair;
  -- 266 (#1733): a sealed stream refuses every append, so its rows are dead-lettered and completed in place first, as
  -- the mixed-stream refusal does, and leave the candidates.
  -- 271 (#1738): so does an archived stream, by its type's AppendToArchived policy, after the seal. One probe per stream
  -- of idx_stream_lifecycle_closed, which holds only the sealed and the archived streams, answers both, so the common
  -- case (none of either, no terminal event) costs what 266's probe cost.
  IF v_candidate_ids IS NOT NULL THEN
    SELECT COALESCE(bool_or(l.sealed_at IS NOT NULL), false),
           COALESCE(bool_or(l.sealed_at IS NULL AND l.state = 'Archived'), false)
      INTO v_any_sealed, v_any_archived
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.stream_id = ANY(v_candidate_streams)
      AND (l.sealed_at IS NOT NULL OR l.state = 'Archived');
    IF v_any_sealed OR EXISTS (
         SELECT 1 FROM unnest(v_candidate_flags) AS f(bits)
         WHERE COALESCE(f.bits, 0) & c_flag_terminal <> 0
           AND COALESCE(f.bits, 0) & c_flags_off_the_ledger = 0) THEN
      v_sealed_refused := __SCHEMA__._wh_refuse_sealed_stream_inbox_events(
        v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types, p_instance_id, p_now);
      IF cardinality(v_sealed_refused) > 0 THEN
        SELECT array_agg(k.id ORDER BY k.ord), array_agg(k.sid ORDER BY k.ord), array_agg(k.bits ORDER BY k.ord),
               array_agg(k.type_name ORDER BY k.ord)
          INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
        FROM unnest(v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types)
               WITH ORDINALITY AS k(id, sid, bits, type_name, ord)
        WHERE k.id <> ALL(v_sealed_refused);
      END IF;
    END IF;
    IF v_any_archived AND v_candidate_ids IS NOT NULL THEN
      v_archived_refused := __SCHEMA__._wh_refuse_archived_stream_inbox_events(
        v_candidate_ids, v_candidate_streams, p_instance_id, p_now);
      IF cardinality(v_archived_refused) > 0 THEN
        SELECT array_agg(k.id ORDER BY k.ord), array_agg(k.sid ORDER BY k.ord), array_agg(k.bits ORDER BY k.ord),
               array_agg(k.type_name ORDER BY k.ord)
          INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
        FROM unnest(v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types)
               WITH ORDINALITY AS k(id, sid, bits, type_name, ord)
        WHERE k.id <> ALL(v_archived_refused);
      END IF;
      -- 296 (#1734): the archived streams the refusal left alone start their new generation.
      IF v_candidate_ids IS NOT NULL THEN
        PERFORM __SCHEMA__._wh_start_new_generations(v_candidate_streams);
      END IF;
    END IF;
  END IF;
  IF v_candidate_ids IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_refuse_mixed_stream_inbox_events(
      v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types, p_instance_id, p_now);
  END IF;

  -- 285 (#1725): the stored-metadata settings, read once for the whole batch.
  SELECT s.write_form, s.full_for, s.keep_all INTO v_write_form, v_full_for, v_keep_all
  FROM __SCHEMA__._wh_metadata_write_settings() s;
  -- 537 (#2323): the trim gate, read once for the whole batch, beside the settings.
  v_trim := __SCHEMA__._wh_metadata_trim_on();
  -- 720 (#2625): the packing gate, read once for the whole batch, beside the trim gate.
  v_pack := __SCHEMA__._wh_vector_packing_on();

  -- Auto-create event_store rows for inbox rows owned by this instance that:
  --   - are events (is_event = true)
  --   - have a stream_id
  --   - aren't yet in wh_event_store (idempotent, ON CONFLICT swallows duplicates)
  -- Bounded by lease ownership so we don't scan the whole inbox every tick.
  -- 574 (#2551): versions follow the candidates' receive order (their position in v_candidate_ids), never the id.
  -- Migration 061: i.flags carried into wh_event_store.flags (was dropped here previously).
  WITH inbox_events AS (
    SELECT
      i.message_id,
      ist.stream_id,
      i.message_type,
      i.event_data,
      i.metadata,
      i.scope,
      i.flags,
      i.source_service_id,
      i.source_commit_sequence,
      -- 913 (#2800): the origin stream version, stored with the event and a tie-break of the receive-order key.
      i.source_stream_version,
      -- 928 (#2832): the fingerprint of the inputs the event's id was derived from, from the stored envelope.
      (i.event_data::jsonb ->> 'dfp')::INTEGER AS derivation_fingerprint,
      -- 853 (#1627): what an order-critical event waits for (852); NULL for every other row.
      i.source_predecessor_sequence,
      i.predecessor_wait_ms,
      ist.received_at,
      -- 574 (#2551): the event's place in receive order, and its receive-order key (arrival, origin, origin position;
      -- an unpositioned event sorts after its origin's positioned events of the same arrival, then by id, the one
      -- fallback where nothing positional exists), which the hold-back below compares with a row this pass does not hold.
      cand.position AS receive_position,
      CASE WHEN i.source_service_id IS NULL OR i.source_service_id = __EMPTY_UUID__::uuid
                OR i.source_service_id = v_local_service_id
           THEN __EMPTY_UUID__::uuid ELSE i.source_service_id END AS receive_origin,
      COALESCE(NULLIF(i.source_commit_sequence, 0), 9223372036854775807) AS receive_seq,
      COALESCE(i.source_stream_version, 9223372036854775807) AS receive_ver
    -- 162: this pass needs the message body, so both tables. The LEASE table drives the join, so
    -- selection happens on the narrow table and the wide row is fetched only for the rows that
    -- survive it, which is the opposite of scanning the wide row to apply the same predicate.
    -- 574: a row the candidates do not list (committed by a concurrent claim after they were read) is left for the
    -- next pass, unstamped, as a row that pass would have missed.
    FROM __SCHEMA__.wh_inbox_state ist
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = ist.message_id
    JOIN unnest(v_candidate_ids) WITH ORDINALITY AS cand(message_id, position) ON cand.message_id = ist.message_id
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL  -- 158: see the lock pass above
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
  ),
  -- 230 (#1607): a received stream is stored in its receive order, however many claims carry it. A claim numbers
  -- the rows it holds after the stream's tail, so a claim that holds a stream's later events and reaches this pass
  -- first would number them ahead of the head another claim leased earlier and has not stored yet. The head is visible
  -- here as a pending event of the stream that this pass does not hold: not yet in the event store, and not leased to
  -- this instance under a live lease (a peer's lease, an expired one, none, or a lease a concurrent claim has not
  -- committed). A row of this batch waits when such an event comes before it, and so does every row after it in the
  -- batch's receive order: it is not stored and not stamped, so the next claim re-reads it, and fetch_inbox_batch does
  -- not hand it to the dispatcher before it is stored. Rows before it are stored now, so the head never waits.
  --
  -- 574 (#2551): "comes before" is the receive-order key (arrival, origin, origin position, then the id for an
  -- unpositioned event), never the id alone. The key is a strict total order, so two claims of one stream can never
  -- each wait for the other. An event of another origin that arrived after this row is never its head: between origins
  -- the arrival order stands.
  --
  -- One probe per stream, over idx_inbox_state_stream_order (stream_id, received_at, message_id), bounded by the
  -- batch: only rows received no later than the batch's newest row can hold it back. In a stream's FIFO backlog that
  -- range is the batch and the rows before it, never the rows queued behind it, and the lease test is answered from the
  -- index, so only a row this pass does not hold reads the heap (and its message row, for the origin). No index is
  -- added: wh_inbox_state's index count is a gated design property (InboxStateWriteCostScenarioTests).
  batch_streams AS (
    SELECT ie.stream_id, MAX(ie.received_at) AS newest_received_at
    FROM inbox_events ie
    GROUP BY ie.stream_id
  ),
  held_back_from AS (
    SELECT s.stream_id, h.received_at, h.origin, h.seq, h.ver, h.message_id
    FROM batch_streams s
    CROSS JOIN LATERAL (
      SELECT b.received_at,
             CASE WHEN bi.source_service_id IS NULL OR bi.source_service_id = __EMPTY_UUID__::uuid
                       OR bi.source_service_id = v_local_service_id
                  THEN __EMPTY_UUID__::uuid ELSE bi.source_service_id END AS origin,
             COALESCE(NULLIF(bi.source_commit_sequence, 0), 9223372036854775807) AS seq,
             -- 913 (#2800): then the origin version, read from the message row this probe already joins.
             COALESCE(bi.source_stream_version, 9223372036854775807) AS ver,
             b.message_id
      FROM __SCHEMA__.wh_inbox_state b
      JOIN __SCHEMA__.wh_inbox bi ON bi.message_id = b.message_id
      WHERE b.stream_id = s.stream_id
        AND b.processed_at IS NULL
        AND b.received_at <= s.newest_received_at
        AND NOT COALESCE(b.instance_id = p_instance_id AND b.lease_expiry > p_now, false)
        AND b.is_event = true
        AND b.chain_emitted_at IS NULL
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = b.message_id
        )
      ORDER BY b.received_at, 2, 3, 4, b.message_id
      LIMIT 1
    ) AS h
  ),
  -- 853 (#1627): an order-critical event whose predecessor (an event of its origin, at the position the producer named,
  -- of a type this service consumes) is not stored yet waits for it, until its wait runs out (received_at plus
  -- predecessor_wait_ms, against this claim's clock). The predecessor ends the wait once it is stored, or when this pass
  -- stores it ahead of the event (an earlier row of the same origin and stream at that position: the batch is ranked in
  -- origin order, so it comes first). A row of another origin at the same number is not it: positions number one
  -- origin's commits. Only a row that recorded a predecessor is tested at all, so the normal flow reads nothing new; for
  -- such a row, one probe of idx_event_store_origin_lane (origin_service_id, origin_commit_sequence). At the bound the
  -- event is stored, and when the predecessor arrives later the rewind declared below corrects the read model, so a lost,
  -- at-most-once or filtered predecessor never stalls the stream. A received event of this service (the empty origin)
  -- never waits.
  gap_waiting AS (
    SELECT ie.stream_id, ie.receive_position, ie.message_id
    FROM inbox_events ie
    WHERE ie.source_predecessor_sequence IS NOT NULL
      AND ie.predecessor_wait_ms IS NOT NULL
      AND ie.receive_origin <> __EMPTY_UUID__::uuid
      AND ie.received_at + ie.predecessor_wait_ms * INTERVAL '1 millisecond' > p_now
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store pe
        WHERE pe.origin_service_id = ie.receive_origin
          AND pe.origin_commit_sequence = ie.source_predecessor_sequence
      )
      AND NOT EXISTS (
        SELECT 1 FROM inbox_events pb
        WHERE pb.stream_id = ie.stream_id
          AND pb.receive_origin = ie.receive_origin
          AND pb.receive_seq = ie.source_predecessor_sequence
          AND pb.receive_position < ie.receive_position
      )
  ),
  -- Per stream, the first row (in receive order) that the unheld head comes before, or (853) that waits for its
  -- predecessor; it and every row after it wait.
  first_waiting AS (
    SELECT w.stream_id, MIN(w.position) AS position
    FROM (
      SELECT ie.stream_id, ie.receive_position AS position
      FROM inbox_events ie
      JOIN held_back_from h ON h.stream_id = ie.stream_id
      WHERE (h.received_at, h.origin, h.seq, h.ver, h.message_id)
            < (ie.received_at, ie.receive_origin, ie.receive_seq, ie.receive_ver, ie.message_id)
      UNION ALL
      SELECT g.stream_id, g.receive_position
      FROM gap_waiting g
    ) w
    GROUP BY w.stream_id
  ),
  storable_events AS (
    SELECT ie.*,
           ROW_NUMBER() OVER (PARTITION BY ie.stream_id ORDER BY ie.receive_position) AS row_num
    FROM inbox_events ie
    LEFT JOIN first_waiting w ON w.stream_id = ie.stream_id
    WHERE w.position IS NULL OR ie.receive_position < w.position
  ),
  -- Phase H step 10 slice 3: version computed via correlated subquery rather than a
  -- pre-materialized CTE. Inside the per-stream advisory lock the values are equivalent, but
  -- the per-row form is defensive, see _emit_event_store_chain above for the rationale.
  -- Migration 072: materialize the extracted payload + built metadata ONCE (see outbox fn above).
  computed_full AS (
    SELECT
      ie.message_id,
      ie.stream_id,
      SPLIT_PART(__SCHEMA__.normalize_event_type(ie.message_type), ',', 1) AS aggregate_type,
      __SCHEMA__.normalize_event_type(ie.message_type) AS event_type,
      -- 720 (#2625): once the packing gate is open, the stored body holds the vectors of a type with registered paths
      -- packed binary32. The wire form (ie.event_data) is unchanged. An event of a type with no paths runs nothing new.
      CASE WHEN vp.paths IS NULL THEN COALESCE(ie.event_data::jsonb -> 'p', ie.event_data::jsonb -> 'Payload', ie.event_data::jsonb -> 'payload')
           ELSE __SCHEMA__._wh_pack_vectors(COALESCE(ie.event_data::jsonb -> 'p', ie.event_data::jsonb -> 'Payload', ie.event_data::jsonb -> 'payload'), vp.paths)
      END AS body_data,
      COALESCE(ie.event_data::jsonb -> 'h', ie.event_data::jsonb -> c_field_hops, ie.event_data::jsonb -> 'hops', '[]'::jsonb) AS hops,
      jsonb_build_object(
        c_field_message_id, COALESCE(ie.event_data::jsonb -> 'id', ie.event_data::jsonb -> c_field_message_id, ie.event_data::jsonb -> 'messageId'),
        c_field_hops, COALESCE(ie.event_data::jsonb -> 'h', ie.event_data::jsonb -> c_field_hops, ie.event_data::jsonb -> 'hops', '[]'::jsonb)
      ) || CASE
        WHEN ie.metadata IS NOT NULL
             AND jsonb_typeof(ie.metadata::jsonb -> 'ett') = 'number'
        THEN jsonb_build_object('ephemeral_expires_at',
               p_now + ((ie.metadata::jsonb ->> 'ett')::int * INTERVAL '1 second'))
        ELSE '{}'::jsonb
      END AS full_meta,
      ie.scope,
      ie.row_num,
      ie.flags,
      -- 295 (#1729): a superseding event's key, from the metadata the dispatch or receive path stamped it in. Only
      -- a row carrying the flag gets one, so a stray 'sk' on another event is never read.
      CASE WHEN COALESCE(ie.flags, 0) & c_flag_superseding <> 0 THEN ie.metadata::jsonb ->> 'sk' END AS supersede_key,
      -- 352 (#2124): and the superseding group the receive path stamped beside the key, on a flagged row only.
      CASE WHEN COALESCE(ie.flags, 0) & c_flag_superseding <> 0 THEN ie.metadata::jsonb ->> 'sg' END AS supersede_group,
      -- Migration 087: normalize the received origin, self/zero means locally-originated (NULL).
      CASE
        WHEN ie.source_service_id IS NULL
             OR ie.source_service_id = __EMPTY_UUID__::uuid
             OR ie.source_service_id = v_local_service_id
        THEN NULL
        ELSE ie.source_service_id
      END AS origin_service_id,
      NULLIF(ie.source_commit_sequence, 0) AS origin_commit_sequence,
      ie.source_stream_version AS origin_stream_version,
      ie.derivation_fingerprint,
      -- 932 (#2850): the subjects a protected event's values belong to, stamped in its metadata ('ds') on receipt.
      __SCHEMA__._wh_subject_ids(ie.metadata::jsonb) AS subject_ids
    FROM storable_events ie
    -- 720 (#2625): the type's vector paths, read only while the gate is open (a one-time filter: closed, no scan).
    LEFT JOIN LATERAL (
      SELECT p.paths FROM __SCHEMA__.wh_event_vector_paths p
      WHERE v_pack AND p.event_type = __SCHEMA__.normalize_event_type(ie.message_type)
    ) vp ON true
  ),
  -- 285 (#1725): each event's route id, and the metadata its row keeps: the full form (plus the route id) under debug
  -- mode, under the Full form or for a listed type, otherwise the slim form. Pure CPU on values already in hand.
  -- Materialized, so each event's route id is computed once however many times the next step reads it.
  computed_routes AS MATERIALIZED (
    SELECT cf.*, __SCHEMA__._wh_route_id(split_part(cf.event_type, ',', 1), cf.hops) AS route_id
    FROM computed_full cf
  ),
  computed AS (
    SELECT cr.*,
      CASE
        WHEN v_keep_all OR __SCHEMA__._wh_metadata_kept_full(split_part(cr.event_type, ',', 1), v_full_for)
        THEN cr.full_meta || jsonb_build_object('rid', cr.route_id)
        -- 537 (#2323): once the trim gate is open, less what the row holds in its own columns, its event id and scope.
        WHEN v_trim THEN __SCHEMA__._wh_trim_row_values(
               __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id), cr.message_id, cr.scope::jsonb)
        ELSE __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id)
      END AS body_meta
    FROM computed_routes cr
  ),
  stored_events AS (
    INSERT INTO __SCHEMA__.wh_event_store (
      event_id, stream_id, aggregate_id, aggregate_type, event_type,
      scope, version, created_at, flags, origin_service_id, origin_commit_sequence, supersede_key, supersede_group,
      origin_stream_version, derivation_fingerprint, subject_ids
    )
    SELECT
      c.message_id,
      c.stream_id,
      c.stream_id,
      c.aggregate_type,
      c.event_type,
      c.scope,
      -- 296 (#1734): see _emit_event_store_chain.
      COALESCE((SELECT MAX(es.version) FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = c.stream_id),
               CASE WHEN v_any_archived THEN
                 (SELECT l.last_version FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = c.stream_id)
               END,
               0) + c.row_num,
      p_now,
      c.flags,
      -- Migration 087: stamp the origin identity the transport delivered (046 columns were never
      -- populated by the emit chain before this, consumer-side origin-keyed verification needs them).
      c.origin_service_id,
      CASE WHEN c.origin_service_id IS NULL THEN NULL ELSE c.origin_commit_sequence END,
      c.supersede_key,
      c.supersede_group,
      -- 913 (#2800): the origin's version of a received event; a local one keeps none (its own version is the origin's).
      CASE WHEN c.origin_service_id IS NULL THEN NULL ELSE c.origin_stream_version END,
      -- 928 (#2832): written by the insert that writes the row.
      c.derivation_fingerprint,
      -- 932 (#2850): and the subjects, by the same insert.
      c.subject_ids
    FROM computed c
    -- Phase H step 10 slice 4: DO NOTHING with NO constraint specifier so PG handles BOTH the
    -- event_id PK conflict (idempotent re-store) AND the idx_event_store_stream (stream_id, version)
    -- UNIQUE conflict gracefully. Conflicting rows are silently skipped; the next claim_work cycle
    -- re-attempts them with a fresh MAX(version) snapshot.
    ON CONFLICT DO NOTHING
    RETURNING event_id, stream_id, version, supersede_key, flags
  ),
  -- Migration 077 (full split): offload EVERY body (see outbox fn above).
  stored_bodies AS (
    INSERT INTO __SCHEMA__.wh_event_body (event_id, event_data, metadata)
    SELECT c.message_id, c.body_data, c.body_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    -- Constraint-LESS form (event_id PK is wh_event_body's only constraint, so semantics are
    -- identical), keeps the emit-chain source free of constraint-specific ON CONFLICT forms,
    -- which the version-ordering regression lock forbids (a specific-constraint form on
    -- wh_event_store once let idx_event_store_stream conflicts bubble up as PG 23505).
    ON CONFLICT DO NOTHING
    RETURNING event_id
  ),
  -- 285 (#1725): under the Linked form, the full form is appended to the staging table for maintenance to distill into
  -- routes and traces. Append-only: the key is new for every stored event, so there is nothing to check.
  staged_metadata AS (
    INSERT INTO __SCHEMA__.wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata)
    SELECT c.message_id, p_now, c.route_id, split_part(c.event_type, ',', 1), c.full_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE v_write_form = 'Linked'
  ),
  -- Migration 087 (A1c): incrementally fold the just-stored events into wh_stream_digests.
  -- Bucket + predicates mirror ComputeStreamDigestsAsync (the full-sweep recompute) exactly:
  -- ephemeral (flags & 8) and at-most-once occurrences are excluded; XOR is self-inverse, so
  -- ON CONFLICT folds new hashes in by XOR. Joined to stored_events so an idempotent re-store
  -- (ON CONFLICT DO NOTHING above) never double-folds. Bucket conflicts across concurrent
  -- transactions are impossible here: the bucket key contains stream_id and the per-stream
  -- advisory locks serialize same-stream emits; ORDER BY is belt-and-suspenders lock ordering.
  -- The zero-uuid origin bucket = locally-originated events; a non-zero origin = events
  -- received FROM that origin (inbox flavor only).
  digest_folds AS (
    -- 336 (#2106): every lane, through the one fold helper. Referenced by the statement's final SELECT, so it
    -- always runs (a CTE that writes nothing runs only when read).
    SELECT __SCHEMA__._wh_fold_stream_digests(
      array_agg(COALESCE(c.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(COALESCE(c.scope::jsonb ->> 't', '')), array_agg(c.event_type),
      array_agg(c.stream_id),
      -- 461 (#2364): a superseding copy counts as its key's slot, once: only when the store holds no copy of its key yet,
      -- and only the first such copy of this batch. The slot is passed already: the rows this statement stores are not
      -- visible to it, so the helper could not read them back.
      array_agg(CASE WHEN c.supersede_key IS NULL THEN c.message_id
                     ELSE __SCHEMA__._wh_slot_id(c.stream_id, COALESCE(c.supersede_group, c.event_type), c.supersede_key) END),
      'fold', p_now, TRUE) AS folded
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE __DIGEST_ELIGIBLE_V2__(c)
      AND (c.supersede_key IS NULL
           OR (NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_event_store o
                 WHERE o.stream_id = c.stream_id
                   AND COALESCE(o.supersede_group, o.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND o.supersede_key = c.supersede_key
                   -- 987: in the copy's own lane; a copy of another lane is counted in that lane.
                   AND o.origin_service_id IS NOT DISTINCT FROM c.origin_service_id)
               -- 989: nor a key a cut carried for this lane, which stands for its oldest copy.
               AND NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_carried_slots cs
                 WHERE cs.lane = COALESCE(c.origin_service_id, __EMPTY_UUID__::uuid) AND cs.stream_id = c.stream_id
                   AND cs.slot_group = COALESCE(c.supersede_group, c.event_type) AND cs.slot_key = c.supersede_key)
               AND NOT EXISTS (
                 SELECT 1 FROM computed c2
                 JOIN stored_events se2 ON se2.event_id = c2.message_id
                 WHERE c2.stream_id = c.stream_id
                   AND COALESCE(c2.supersede_group, c2.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND c2.supersede_key = c.supersede_key
                   AND c2.origin_service_id IS NOT DISTINCT FROM c.origin_service_id
                   AND se2.version < se.version)))
  ),
  -- 260 (#1732): the stream lifecycle ledger. One row per stream this call stored a Sourced event on, in the same
  -- statement as the copy: one set-based upsert per batch, grouped by stream (never a write per event), in stream id
  -- order under the per-stream advisory locks taken above, so it can wait only on a batch that holds the same stream.
  -- An event that is ephemeral or a compaction origin (flags & 24) does not count, and neither does a stream-less event:
  -- an ephemeral stream is reaped by its time to live and never reaches end of life. The update touches no indexed
  -- column (last_version, approx_bytes, and a bucket that changes only when the UTC hour does), so it stays heap-only.
  -- 266 (#1733): a terminal event among them seals the stream in this statement (see _emit_event_store_chain).
  lifecycle_upsert AS (
    INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
      (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes,
       state, sealed_at, sealed_reason)
    SELECT
      se.stream_id,
      (array_agg(c.aggregate_type ORDER BY se.version))[1],
      (array_agg(c.scope::jsonb ->> 't' ORDER BY se.version))[1],
      p_now,
      date_trunc('hour', p_now, 'UTC'),
      MAX(se.version),
      SUM(COALESCE(pg_column_size(c.body_data), 0) + COALESCE(pg_column_size(c.body_meta), 0)),
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN 'Sealed' ELSE 'Active' END,
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN p_now END,
      (array_agg(__SCHEMA__._wh_terminal_seal_reason(c.aggregate_type, c.message_id) ORDER BY se.version)
         FILTER (WHERE COALESCE(c.flags, 0) & c_flag_terminal <> 0))[1]
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE COALESCE(c.flags, 0) & c_flags_off_the_ledger = 0
      AND se.stream_id <> __EMPTY_UUID__::uuid
    GROUP BY se.stream_id
    ORDER BY se.stream_id
    ON CONFLICT (stream_id) DO UPDATE SET
      last_version = GREATEST(l.last_version, EXCLUDED.last_version),
      approx_bytes = l.approx_bytes + EXCLUDED.approx_bytes,
      last_appended_bucket = GREATEST(l.last_appended_bucket, EXCLUDED.last_appended_bucket),
      state = CASE WHEN EXCLUDED.sealed_at IS NOT NULL AND l.sealed_at IS NULL AND l.state = 'Active'
                   THEN 'Sealed' ELSE l.state END,
      sealed_reason = CASE WHEN l.sealed_at IS NULL THEN EXCLUDED.sealed_reason ELSE l.sealed_reason END,
      sealed_at = COALESCE(l.sealed_at, EXCLUDED.sealed_at)
  )
  SELECT array_agg(event_id), array_agg(event_id) FILTER (WHERE supersede_key IS NOT NULL),
         -- 367: whether the collective routing below has anything to route, from the rows this statement stored.
         COALESCE(bool_or((COALESCE(flags, 0) & c_flag_collective) = c_flag_collective), false),
         -- 853 (#1627): the rows held back for their predecessor, for the state the refund below records.
         (SELECT array_agg(g.message_id) FROM gap_waiting g)
    INTO v_stored_event_ids, v_superseding_ids, v_any_collective, v_gap_waiting
  FROM stored_events CROSS JOIN digest_folds;
  v_stored_event_ids := COALESCE(v_stored_event_ids, '{}');
  v_count := cardinality(v_stored_event_ids);

  -- 295 (#1729): a stored superseding event queues the older events of its stream, type and key for the reaper. A
  -- separate statement, so it sees every event this batch stored as well as the ones before it. Skipped outright when
  -- the batch stored none, so an ordinary batch pays nothing; otherwise one probe of idx_event_store_superseding per
  -- superseding event.
  IF v_superseding_ids IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_queue_superseded_events(v_superseding_ids, p_now);
  END IF;

  -- 158: stamp the held rows the chain is finished with, so the next poll reads none of them.
  -- "Finished" is the row's event being in the event store: either this pass inserted it, or it was
  -- already there and the pass above excluded the row for exactly that reason. A row whose insert hit
  -- ON CONFLICT DO NOTHING has no event-store row, so it stays unstamped and the next poll re-attempts
  -- it with a fresh version snapshot, which is the contract that conflict clause states. The stamp runs
  -- before the nothing-was-stored return below, because that return is the steady state of a busy
  -- instance (every held event already chained) and the case the stamp exists for. The stamp and the
  -- inserts share this transaction, so a failure leaves both undone.
  -- 162: the stamp is the write this migration helps most. It used to rewrite a row carrying the
  -- whole message body across twenty-four indexes to set one timestamp, measured at about 41 blocks
  -- per row stamped with only 30 of those spent finding the rows. It now writes the narrow table,
  -- and the predicate that finds them is local to it.
  UPDATE __SCHEMA__.wh_inbox_state ist
  SET chain_emitted_at = p_now,
      -- 551 (#1630): a row that waited for its stream's head and is now stored no longer waits.
      -- 853 (#1627): so does a row that waited for its predecessor.
      failure_reason = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                            THEN c_reason_unknown ELSE ist.failure_reason END,
      error = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                   THEN NULL ELSE ist.error END
  WHERE ist.instance_id = p_instance_id
    -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
    AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
    AND ist.lease_expiry > p_now
    AND ist.processed_at IS NULL
    AND ist.is_event = true
    AND ist.stream_id IS NOT NULL
    AND ist.chain_emitted_at IS NULL
    AND EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
    );
  -- 928 (#2832): a row stamped beyond those this pass stored found its event already in the store: the copy above left it
  -- out for that reason. Only then is it compared with the stored event: the same fingerprint (a redelivery the
  -- deduplication no longer remembered) stays the silent duplicate it was; a different one is another emission that
  -- derived the same id, dead-lettered (reason 34) and completed in place, never dispatched as if it were stored.
  GET DIAGNOSTICS v_stamped = ROW_COUNT;
  IF v_stamped > v_count THEN
    PERFORM __SCHEMA__._wh_refuse_inbox_derived_id_collisions(p_instance_id, p_now, v_stored_event_ids);
  END IF;

  -- 411 (#2120): a row this claim leased (its lease is the one this claim set) that the pass above held back keeps the
  -- attempt the claim counted for it. The claim charges an attempt to every row it acquires (claim_orphaned_inbox), but
  -- a held-back row is not stored, so the re-offer never hands it to the drain (349) and the attempt bought nothing:
  -- waiting behind an earlier event its stream needs first is not failing. Only rows this claim acquired are refunded; a
  -- row held back since an earlier claim was refunded by that claim's pass.
  UPDATE __SCHEMA__.wh_inbox_state ist
  -- 551 (#1630): and shows that it waits for its stream's head (MessageFailureReason.AwaitingStreamHead), so a waiting row
  -- is told apart from a fresh one and from a failing one. The error names the stream and when the wait began; a row
  -- already waiting keeps the time it began, however many claims re-lease it. The state replaces the claim's lapsed-lease
  -- record (an unstored row was never dispatched, so a lease that ran out on it was a wait, not a dispatch cut off), and
  -- nothing else a row recorded: that failure is the better diagnostic. Once a row shows it waits, the claim's
  -- lapsed-lease branch (guarded on error IS NULL) leaves it as it is. The stamps above clear the state when the row is
  -- stored. The same statement as the refund, on the same rows: no extra read.
  SET attempts = GREATEST(ist.attempts - 1, 0),
      -- 853 (#1627): a row held back for its own predecessor shows that wait instead (AwaitingPredecessor), naming the
      -- position and when the wait ends; a row behind it shows the stream-head wait, as before. Its predecessor is read
      -- only for such a row.
      failure_reason = CASE
        WHEN ist.message_id = ANY(v_gap_waiting)
             AND (ist.error IS NULL
                  OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_stream_head, c_reason_awaiting_predecessor))
        THEN c_reason_awaiting_predecessor
        WHEN ist.error IS NULL
             OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
        THEN c_reason_awaiting_stream_head
        ELSE ist.failure_reason
      END,
      error = CASE
        WHEN ist.message_id = ANY(v_gap_waiting) AND ist.failure_reason = c_reason_awaiting_predecessor THEN ist.error
        WHEN ist.message_id = ANY(v_gap_waiting)
             AND (ist.error IS NULL OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_stream_head))
        THEN (SELECT 'Waiting for its predecessor since ' || p_now::text || ': the event of origin '
                     || i.source_service_id::text || ' at position ' || i.source_predecessor_sequence::text
                     || ', of a type this service consumes, is not yet stored, so this event is held back, unstored and'
                     || ' undispatched, until it is or until '
                     || (i.received_at + i.predecessor_wait_ms * INTERVAL '1 millisecond')::text
                     || '. The wait is not charged an attempt.'
              FROM __SCHEMA__.wh_inbox i WHERE i.message_id = ist.message_id)
        WHEN ist.failure_reason = c_reason_awaiting_stream_head THEN ist.error
        WHEN ist.error IS NULL OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_predecessor)
        THEN 'Waiting for the stream head since ' || p_now::text || ': an earlier event of stream '
             || ist.stream_id::text || ' is not yet stored and is not held by this instance, so this event is held back,'
             || ' unstored and undispatched, until it is. The wait is not charged an attempt.'
        ELSE ist.error
      END
  WHERE ist.instance_id = p_instance_id
    -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
    AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
    AND ist.lease_expiry = p_lease_expiry
    AND ist.processed_at IS NULL
    AND ist.is_event = true
    AND ist.stream_id IS NOT NULL
    AND ist.chain_emitted_at IS NULL
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
    );

  IF v_count = 0 THEN
    RETURN 0;
  END IF;

  -- Auto-create perspective_events for the newly-stored events.
  -- Phase H step 6 slice 2: populate partition_number for symmetric load balancing.
  -- Slice 26.14: route the lease through wh_active_streams (live owner wins; fall back to
  -- commit instance when no live owner). Mirror of the outbox-side change in
  -- _emit_event_store_chain.
  INSERT INTO __SCHEMA__.wh_perspective_events (
    event_work_id, stream_id, perspective_name, event_id,
    partition_number, status, attempts, created_at, instance_id, lease_expiry, priority, stream_version, intake_owner
  )
  SELECT DISTINCT
    gen_random_uuid(),
    es.stream_id,
    ma.target_name,
    es.event_id,
    __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
    1,                  -- Stored flag
    0,
    p_now,
    -- Slice 26.14: when caller is actively leasing (p_lease_expiry IS NOT NULL),
    -- route through wh_active_streams to the stream's pinned owner. When caller passed
    -- NULL p_lease_expiry / NULL p_instance_id (strategy-flush path, "leave unleased so
    -- claim_orphaned picks it up"), preserve that contract; otherwise we'd land in
    -- instance_id-set-but-lease-NULL purgatory that claim_orphaned's filter excludes.
    -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
    -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
    CASE WHEN p_lease_expiry IS NULL THEN NULL
         WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
         ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
    CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
    COALESCE(src.priority, 150),  -- 149: the projection is scheduled with the source row's number
    es.version,                   -- 922 (#2800): the claim orders and blocks the stream's work by it
    -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
    CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po WHERE po.partition_number = __SCHEMA__.compute_partition(es.stream_id, p_partition_count) % 10000) END
  FROM __SCHEMA__.wh_event_store es
  LEFT JOIN __SCHEMA__.wh_inbox src ON src.message_id = es.event_id
  INNER JOIN __SCHEMA__.wh_message_associations ma
    ON es.event_type = ma.normalized_message_type
    AND ma.association_type = c_source_perspective
  LEFT JOIN LATERAL (
    SELECT ast.assigned_instance_id
    FROM __SCHEMA__.wh_active_streams ast
    WHERE ast.stream_id = es.stream_id
      AND ast.assigned_instance_id IS NOT NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_service_instances si
        WHERE si.instance_id = ast.assigned_instance_id
      )
      -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
      AND NOT v_map
  ) owner ON TRUE
  WHERE es.event_id = ANY(v_stored_event_ids)
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
      WHERE pe_check.stream_id = es.stream_id
        AND pe_check.perspective_name = ma.target_name
        AND pe_check.event_id = es.event_id
    )
  ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;

  -- 100: reconcile self-declares the rewind. Any of THIS invocation's fresh work items that
  -- slots BELOW its cursor's last-applied event is a straggler by construction: its fresh local
  -- commit_sequence sits above the cursor and hides it from the runtime inversion detector forever.
  -- Flag the cursor RewindRequired with the earliest straggler as trigger (min-merge with any
  -- existing trigger); the worker's existing rewind routing replays the stream through the
  -- corrected order.
  -- 574 (#2551): "below the cursor" is the replay's order, never the id. A stored event is appended after everything
  -- the cursor applied, and a replay moves it only within its own origin's slots (#2257), so it is a straggler exactly
  -- when its origin had already delivered a later event the cursor applied: the origin's latest event at or below the
  -- cursor's version comes after it in the origin's order (origin sequence). 901 (#2788): when either carries none, the
  -- replay's rule for an unpositioned event (#2379), applied to every event of the origin at or below the cursor: one
  -- of them comes after it. A local event, or another origin's, keeps its place and is never one. The earliest straggler, and the earlier of it and an existing trigger, are by stream version; the worker judges
  -- the replay floor from the trigger in the replay's order (ReplayFloor).
  UPDATE __SCHEMA__.wh_perspective_cursors pc
  SET status = pc.status | 32,  -- RewindRequired flag (1 << 5)
      rewind_trigger_event_id = CASE
        WHEN pc.rewind_trigger_event_id IS NULL THEN s.straggler_event_id
        WHEN s.straggler_version < COALESCE(
               (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = pc.rewind_trigger_event_id),
               9223372036854775807)
          THEN s.straggler_event_id
        ELSE pc.rewind_trigger_event_id
      END,
      rewind_flagged_at = p_now,
      rewind_first_flagged_at = COALESCE(pc.rewind_first_flagged_at, p_now)
  FROM (
    SELECT pe.stream_id, pe.perspective_name,
           (array_agg(pe.event_id ORDER BY se.version))[1] AS straggler_event_id,
           MIN(se.version) AS straggler_version
    FROM __SCHEMA__.wh_perspective_events pe
    JOIN __SCHEMA__.wh_perspective_cursors c
      ON c.stream_id = pe.stream_id AND c.perspective_name = pe.perspective_name
    JOIN __SCHEMA__.wh_event_store se ON se.event_id = pe.event_id
    -- The cursor's position: the stream version of its last applied event (a bound on the stream, never a judgment of
    -- which copy of a superseding key is newer, which _wh_supersedes alone decides).
    -- 903 (#2788): read only for a cursor whose origin marks are not complete (901's walk); one with complete marks
    -- decides from its own row.
    LEFT JOIN LATERAL (
      SELECT ce.version AS through_version FROM __SCHEMA__.wh_event_store ce
      WHERE ce.event_id = c.last_event_id AND NOT COALESCE(c.marks_complete, FALSE)
    ) AS cursor_at ON TRUE
    LEFT JOIN LATERAL (
      -- The origin's latest event at or below the cursor's version: one backward probe of idx_event_store_stream.
      SELECT a.event_id, a.origin_commit_sequence, a.origin_stream_version
      FROM __SCHEMA__.wh_event_store a
      WHERE a.stream_id = se.stream_id
        AND a.origin_service_id = se.origin_service_id
        AND a.version <= cursor_at.through_version
      ORDER BY a.version DESC
      LIMIT 1
    ) AS applied ON TRUE
    -- 903 (#2788): the newcomer's origin's marks, from the cursor row: its fixed columns, or its entry in the map.
    CROSS JOIN LATERAL (
      SELECT CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_position
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'p')::BIGINT END AS pos,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'i')::UUID END AS id,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_unpositioned_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'u')::UUID END AS uid,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_positioned_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'q')::UUID END AS pid,
             -- 913 (#2800): the highest applied origin version, and the highest applied positioned id without a version,
             -- kept in the map for every origin.
             (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'w')::BIGINT AS ver,
             -- No version mark yet: every applied positioned event of the origin has no version, so the positioned mark is it.
             CASE WHEN (c.mark_other_origins -> (se.origin_service_id::TEXT)) ? 'w'
                  THEN (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'r')::UUID
                  WHEN c.mark_origin = se.origin_service_id THEN c.mark_positioned_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'q')::UUID END AS rid
    ) AS mk
    WHERE pe.event_id = ANY(v_stored_event_ids)
      AND pe.processed_at IS NULL
      AND c.last_event_id IS NOT NULL
      AND se.origin_service_id IS NOT NULL
      AND CASE
               -- 903 (#2788): complete marks decide by the replay's rule from the cursor row. A positioned newcomer is a
               -- straggler when an applied position is after its own, or when an applied unpositioned event's id sorts
               -- above both its own and every applied positioned id (the replay then places that event after it); an
               -- unpositioned one, when any applied id of its origin sorts above its own.
               -- 913 (#2800): a newcomer with an origin version is placed by it among the origin's versioned events and by
               -- its id among the positioned ones without a version: a straggler when an applied position or an applied
               -- origin version is after its own, or an applied positioned id without a version is above its id (that
               -- event, or one placed before it, then follows it). A newcomer without one keeps 903's rule, and is also
               -- judged late once any versioned event of its origin was applied, which the id cannot place.
               -- 1053 (#2945): a newcomer with a position and a version is also a straggler when an applied event of its
               -- origin carries neither and sorts above it: the replay places that event by id, after it. The marks keep
               -- only the highest applied unpositioned id, versioned or not, so the walk confirms one without a version,
               -- and runs only when that mark is above the newcomer's id.
               WHEN COALESCE(c.marks_complete, FALSE) THEN
                 CASE WHEN se.origin_stream_version IS NOT NULL
                      THEN COALESCE(mk.pos > se.origin_commit_sequence, FALSE) OR COALESCE(mk.ver > se.origin_stream_version, FALSE)
                        OR COALESCE(mk.rid > se.event_id, FALSE)
                        OR (se.origin_commit_sequence IS NOT NULL AND COALESCE(mk.uid > se.event_id, FALSE) AND EXISTS (
                              SELECT 1
                              FROM __SCHEMA__.wh_event_store o
                              WHERE o.stream_id = se.stream_id
                                AND o.origin_service_id = se.origin_service_id
                                AND o.origin_commit_sequence IS NULL
                                AND o.origin_stream_version IS NULL
                                AND o.event_id > se.event_id
                                AND o.version <= (SELECT ce.version FROM __SCHEMA__.wh_event_store ce WHERE ce.event_id = c.last_event_id)))
                      WHEN se.origin_commit_sequence IS NOT NULL
                      THEN mk.pos > se.origin_commit_sequence
                        OR (mk.uid > se.event_id AND (mk.uid > mk.pid OR mk.pid IS NULL OR mk.ver IS NOT NULL))
                      ELSE mk.id > se.event_id OR mk.ver IS NOT NULL
                 END
               WHEN applied.event_id IS NULL THEN FALSE
               -- 913 (#2800): both versioned, by the origin's own order of them, the last applied event's.
               WHEN se.origin_stream_version IS NOT NULL AND applied.origin_stream_version IS NOT NULL
               THEN se.origin_stream_version < applied.origin_stream_version
                 OR COALESCE(se.origin_commit_sequence < applied.origin_commit_sequence, FALSE)
               WHEN se.origin_commit_sequence IS NOT NULL AND applied.origin_commit_sequence IS NOT NULL
               THEN se.origin_commit_sequence < applied.origin_commit_sequence
               -- 901 (#2788): when either side has no position, the replay merges the unpositioned events among all of
               -- the origin's events by id (#2379), so the late event is compared with every event of its origin at or
               -- below the cursor, never with the last one alone: it is a straggler when any of them comes after it in
               -- the replay (a later position, both positioned; else a higher id). The walk stops at the first.
               ELSE EXISTS (
                 SELECT 1
                 FROM __SCHEMA__.wh_event_store o
                 WHERE o.stream_id = se.stream_id
                   AND o.origin_service_id = se.origin_service_id
                   AND o.version <= cursor_at.through_version
                   AND CASE WHEN se.origin_commit_sequence IS NOT NULL AND o.origin_commit_sequence IS NOT NULL
                            THEN o.origin_commit_sequence > se.origin_commit_sequence
                            -- 913 (#2800): by the origin versions when both carry one; a versioned event of the origin
                            -- is after a newcomer that carries none.
                            WHEN se.origin_stream_version IS NOT NULL AND o.origin_stream_version IS NOT NULL
                            THEN o.origin_stream_version > se.origin_stream_version
                            WHEN o.origin_stream_version IS NOT NULL THEN se.origin_stream_version IS NULL
                            ELSE o.event_id > se.event_id
                       END
               )
          END
    GROUP BY pe.stream_id, pe.perspective_name
  ) s
  WHERE pc.stream_id = s.stream_id AND pc.perspective_name = s.perspective_name;

  -- 367: only when an event this pass stored is collective; v_any_collective is read from the stored rows themselves.
  IF v_any_collective THEN
    -- Migration 061: collective-event routing (inbox path). See _emit_event_store_chain above.
    INSERT INTO __SCHEMA__.wh_perspective_events (
      event_work_id, stream_id, perspective_name, event_id,
      partition_number, status, attempts, created_at, instance_id, lease_expiry, priority, stream_version, intake_owner
    )
    SELECT DISTINCT
      gen_random_uuid(),
      es.stream_id,
      c_collective_sink,
      es.event_id,
      __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
      1,                  -- Stored flag
      0,
      p_now,
      -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
      -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
      CASE WHEN p_lease_expiry IS NULL THEN NULL
           WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
           ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
      CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
      COALESCE(src.priority, 150),  -- 149: the projection is scheduled with the source row's number
      es.version,                   -- 922 (#2800): the claim orders and blocks the stream's work by it
      -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
      CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po WHERE po.partition_number = __SCHEMA__.compute_partition(es.stream_id, p_partition_count) % 10000) END
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_inbox src ON src.message_id = es.event_id
    LEFT JOIN LATERAL (
      SELECT ast.assigned_instance_id
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = es.stream_id
        AND ast.assigned_instance_id IS NOT NULL
        AND EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_service_instances si
          WHERE si.instance_id = ast.assigned_instance_id
        )
        -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
        AND NOT v_map
    ) owner ON TRUE
    WHERE es.event_id = ANY(v_stored_event_ids)
      AND (es.flags & c_flag_collective) = c_flag_collective
      -- 391 (#2145): only a type a handler on this service applies, once every service registered here gates.
      AND __SCHEMA__._wh_collective_row_wanted(es.event_type)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
        WHERE pe_check.stream_id = es.stream_id
          AND pe_check.perspective_name = c_collective_sink
          AND pe_check.event_id = es.event_id
      )
    ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;
  END IF;

  -- Slice 26.4: wake the commit-order stamper. See _emit_event_store_chain above for
  -- the rationale and dedup semantics. Inbox backfill is generally a smaller fan-in
  -- than outbox-emit, but the NOTIFY is just as cheap and keeps the stamper hot path
  -- responsive whether events arrive locally or via transport.
  PERFORM __SCHEMA__._queue_doorbell('wh_committed', '');

  RETURN v_count;
END;
$$ LANGUAGE plpgsql;



COMMENT ON FUNCTION __SCHEMA__._wh_emit_received_events(UUID, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, UUID[]) IS
  'Copies the received events an instance holds into the event store in receive order and queues their perspective '
  'work (the store pass); 1142 (#2958): only the named streams when given. 1143 (#2958): each work row records the '
  'owner of its partition as its intake owner in map mode.';

-- ---------------------------------------------------------------------------------------------
-- store_perspective_events: copied from its last word (922), with the 1143 delta: the work names its intake owner.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('store_perspective_events');

-- store_perspective_events: last word 022, redefined as the perspective work store with the event-store chain's
-- rules (partition, Stored status, priority, the lease routing, the rewind of a late event and the doorbell), and with
-- dead-letter recovery as one more arrival (#1722). Signature unchanged.
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveEventsPartitionSqlTests.cs:StorePerspectiveEvents_PopulatesPartitionNumberAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredWorkReentrySqlTests.cs:ARecoveredPerspectiveWorkRow_IsStoredInTheShapeTheEventStoreChainStoresItInAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredWorkReentrySqlTests.cs:ARecoveredPerspectiveEvent_BehindItsCursor_FlagsTheCursorForRewindAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#reads</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredWorkReentrySqlTests.cs:ARecoveredPerspectiveEvent_BehindItsCursorInStreamOrder_ThoughItsIdSortsAfter_FlagsTheRewindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredWorkReentrySqlTests.cs:ARecoveredPerspectiveEvent_AheadOfItsCursorInStreamOrder_ThoughItsIdSortsBefore_IsNotARewindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredPerspectiveDeadLetterApplyTests.cs:ARecoveredPerspectiveWorkRow_IsApplied_AndReadsRecoveredOnceAppliedAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapStoreSqlTests.cs:StorePerspectiveEvents_InMapMode_LeasesToTheCallerOnlyOnAPartitionItOwnsAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkStreamVersionSqlTests.cs:ThePerspectiveWorkStore_QueuesAStoredEvent_AtItsVersion_AndAnUnknownOneWithoutAnyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/QueuedPerspectiveWorkCarriesItsStreamVersionGuardTests.cs:EveryFunctionThatQueuesPerspectiveWork_WritesItsEventsStreamVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/StreamOrderNeverByIdGuardTests.cs:NoStoreReceiveOrReplayFunction_OrdersAStreamById_InItsLatestDefinitionAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerQueuesSqlTests.cs:StorePerspectiveEvents_InMapMode_RecordsThePartitionsOwnerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.store_perspective_events(
  p_events JSONB,
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER DEFAULT 10000
) RETURNS TABLE(
  event_work_id UUID,
  stream_id UUID,
  perspective_name VARCHAR(200),
  was_newly_created BOOLEAN
) AS $$
DECLARE
  v_event RECORD;
  v_was_new BOOLEAN;
  v_work_id UUID;
  v_lease_instance UUID;
  -- 922 (#2800): the event's version in its stream, read once and both queued with the work and judged for lateness.
  v_version BIGINT;
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  v_claimed INTEGER;
  -- The doorbell, as store_outbox_messages rings it: streams probed once per call before this call inserts for them,
  -- the probed-empty ones, and those this call gave new work.
  v_probed_streams UUID[] := ARRAY[]::UUID[];
  v_empty_streams UUID[] := ARRAY[]::UUID[];
  v_notify_streams UUID[] := ARRAY[]::UUID[];
BEGIN
  IF jsonb_array_length(p_events) = 0 THEN RETURN; END IF;

  FOR v_event IN
    SELECT
      (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID AS ev_stream_id,
      (elem->>'PerspectiveName')::VARCHAR(200) AS ev_perspective_name,
      (elem->>'EventId')::UUID AS ev_event_id,
      -- 241: the work id to store the row under; a new one when absent. Recovery keeps the dead letter's, so a row
      -- dead-lettered again is recognized as the same work.
      (elem->>'EventWorkId')::UUID AS ev_work_id,
      -- The chain schedules work with its source row's priority; zero (undeclared) and an absent field read as standard.
      COALESCE(NULLIF((elem->>'Priority')::INTEGER, 0), 150) AS ev_priority,
      -- 241 (#1722): set only by dead-letter recovery, naming the dead-letter row the work re-enters from.
      (elem->>'RecoveredFromDeadLetterId')::UUID AS ev_recovered_from
    FROM jsonb_array_elements(p_events) AS elem
    ORDER BY (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID, (elem->>'EventId')::UUID
  LOOP
    -- 241 (#1722): a recovery claims its dead letter first (Recovering), in this transaction, so two recoveries of one
    -- row cannot both re-enter it, and a dead letter whose work is still queued is left alone.
    IF v_event.ev_recovered_from IS NOT NULL THEN
      UPDATE __SCHEMA__.wh_dead_letters dl
      SET recovery_status = 1,                  -- Recovering, until the event is applied
          recovery_attempts = dl.recovery_attempts + 1,
          last_recovery_at = p_now
      WHERE dl.dead_letter_id = v_event.ev_recovered_from
        AND dl.source_id = v_event.ev_work_id
        AND dl.recovery_status NOT IN (1, 2, 3, 4)  -- not already Recovering, HoldForReview, Recovered, PermanentlyFailed
        AND dl.recovered_at IS NULL
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_perspective_events queued
          WHERE queued.stream_id = v_event.ev_stream_id
            AND queued.perspective_name = v_event.ev_perspective_name
            AND queued.event_id = v_event.ev_event_id);
      GET DIAGNOSTICS v_claimed = ROW_COUNT;
      IF v_claimed = 0 THEN
        CONTINUE;  -- claimed by another recovery, already settled, or the work is still queued
      END IF;
    END IF;

    -- Emptiness probe, once per stream per call, before this call's first insert for it (the loop is stream-ordered).
    -- 140: a locked pending row is being completed, so it reads as empty and rings. 161: ordered by the index key so
    -- the probe never scans a stream whose work is all done.
    IF NOT (v_event.ev_stream_id = ANY(v_probed_streams)) THEN
      v_probed_streams := array_append(v_probed_streams, v_event.ev_stream_id);
      -- 922 (#2800): ordered by the stream alone, which every index led by the stream serves; any pending row answers.
      PERFORM 1 FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.stream_id = v_event.ev_stream_id
          AND pe.processed_at IS NULL
        ORDER BY pe.stream_id
        LIMIT 1
        FOR SHARE OF pe SKIP LOCKED;
      IF NOT FOUND THEN
        v_empty_streams := array_append(v_empty_streams, v_event.ev_stream_id);
      END IF;
    END IF;

    -- The chain's lease routing (Slice 26.14): a leasing caller leases to the stream's live pinned owner, falling back
    -- to itself; a caller passing no lease expiry leaves the row for the claim.
    v_lease_instance := NULL;
    -- 567 (#2555): in map mode the row is leased to the caller only when it owns the stream's partition; otherwise it is
    -- left unleased for the partition's owner to claim. Never to a stored owner.
    IF p_lease_expiry IS NOT NULL AND v_map THEN
      IF __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(v_event.ev_stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN
        v_lease_instance := p_instance_id;
      END IF;
    ELSIF p_lease_expiry IS NOT NULL THEN
      SELECT ast.assigned_instance_id INTO v_lease_instance
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = v_event.ev_stream_id
        AND ast.assigned_instance_id IS NOT NULL
        AND EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_service_instances si
          WHERE si.instance_id = ast.assigned_instance_id);
      v_lease_instance := COALESCE(v_lease_instance, p_instance_id);
    END IF;

    v_work_id := COALESCE(v_event.ev_work_id, gen_random_uuid());
    -- 922 (#2800): one primary-key probe, the one the lateness test below made; NULL for an event the store does not hold,
    -- which the claim places before the stream's versioned work, as it places an older instance's.
    v_version := (SELECT se.version FROM __SCHEMA__.wh_event_store se WHERE se.event_id = v_event.ev_event_id);
    INSERT INTO __SCHEMA__.wh_perspective_events (
      event_work_id, stream_id, perspective_name, event_id,
      partition_number, status, attempts, created_at, instance_id, lease_expiry, priority,
      recovered_from_dead_letter_id, stream_version, intake_owner
    ) VALUES (
      v_work_id,
      v_event.ev_stream_id,
      v_event.ev_perspective_name,
      v_event.ev_event_id,
      __SCHEMA__.compute_partition(v_event.ev_stream_id, p_partition_count),
      1,                  -- Stored flag
      0,                  -- Initial attempts
      p_now,
      v_lease_instance,
      CASE WHEN v_map AND v_lease_instance IS NULL THEN NULL ELSE p_lease_expiry END,
      v_event.ev_priority,
      v_event.ev_recovered_from,  -- 241: NULL for every arrival but a recovery
      v_version,
      -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
      CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po
                            WHERE po.partition_number = __SCHEMA__.compute_partition(v_event.ev_stream_id, p_partition_count) % 10000) END
    )
    -- Constraint-less, so a work id that is already taken is a conflict as well as the (stream, perspective, event) key.
    ON CONFLICT DO NOTHING;
    GET DIAGNOSTICS v_was_new = ROW_COUNT;

    IF NOT v_was_new THEN
      -- 241: a recovery that lost the race to a concurrent store of the same work hands its dead letter back, so the
      -- dead letter is never left Recovering behind a row that does not name it.
      IF v_event.ev_recovered_from IS NOT NULL THEN
        UPDATE __SCHEMA__.wh_dead_letters dl
        SET recovery_status = 0
        WHERE dl.dead_letter_id = v_event.ev_recovered_from AND dl.recovery_status = 1;
        CONTINUE;
      END IF;
      -- The work is already queued: answer with its id.
      SELECT pe.event_work_id INTO v_work_id
      FROM __SCHEMA__.wh_perspective_events pe
      WHERE pe.stream_id = v_event.ev_stream_id
        AND pe.perspective_name = v_event.ev_perspective_name
        AND pe.event_id = v_event.ev_event_id;
    ELSE
      -- A late event (behind its cursor's last applied event) is applied by replaying the stream in order: the cursor
      -- is flagged RewindRequired with the earliest such event as its trigger, exactly as the chain flags it (100).
      -- 578 (#2551): "behind" and "earliest" are stream order, never the id: the event's stream version against the
      -- version of the cursor's last applied event, and against the version of an existing trigger. An event the store
      -- holds no version for has no place a replay could put it, and is not flagged. Two primary-key probes.
      UPDATE __SCHEMA__.wh_perspective_cursors pc
      SET status = pc.status | 32,  -- RewindRequired flag (1 << 5)
          rewind_trigger_event_id = CASE
            WHEN pc.rewind_trigger_event_id IS NULL THEN v_event.ev_event_id
            WHEN v_version < COALESCE(
                   (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = pc.rewind_trigger_event_id),
                   9223372036854775807)
              THEN v_event.ev_event_id
            ELSE pc.rewind_trigger_event_id
          END,
          rewind_flagged_at = p_now,
          rewind_first_flagged_at = COALESCE(pc.rewind_first_flagged_at, p_now)
      WHERE pc.stream_id = v_event.ev_stream_id
        AND pc.perspective_name = v_event.ev_perspective_name
        AND pc.last_event_id IS NOT NULL
        AND v_version < (SELECT ce.version FROM __SCHEMA__.wh_event_store ce WHERE ce.event_id = pc.last_event_id);

      IF v_event.ev_stream_id = ANY(v_empty_streams)
         AND NOT (v_event.ev_stream_id = ANY(v_notify_streams)) THEN
        v_notify_streams := array_append(v_notify_streams, v_event.ev_stream_id);
      END IF;
    END IF;

    RETURN QUERY SELECT v_work_id, v_event.ev_stream_id, v_event.ev_perspective_name, v_was_new;
  END LOOP;

  IF cardinality(v_notify_streams) > 0 THEN
    PERFORM __SCHEMA__.notify_instance_owners(__CATEGORY_PERSPECTIVE__, v_notify_streams);
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.store_perspective_events(JSONB, UUID, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER) IS
  'Stores perspective work rows (022) with the event-store chain''s rules (241): partition from the stream, Stored, the '
  'given priority, leased to the stream''s live owner (or the caller) when a lease expiry is given, the cursor flagged '
  'RewindRequired for an event behind it, and the perspective doorbell rung for a stream that had no pending work. '
  'Unique on (stream, perspective, event). 241 (#1722): work recovered from a dead letter (RecoveredFromDeadLetterId) '
  're-enters here: it claims its dead letter and its row names it for process_perspective_event_completions to settle. 567 (#2555): with the service''s switch on, no stored owner is pinned or leased to; leased by partition (wh_i_own). 578 (#2551): a late event is behind its cursor in stream order (its version), never by id. 922 (#2800): the work is queued with its event''s stream version, read by the probe the lateness test makes. 1143 (#2958): in map mode the work records the owner of its partition as its intake owner.';

-- ---------------------------------------------------------------------------------------------
-- recompute_partition_numbers: copied from its last word (1141), with the 1143 delta: a renumbered outbox row too.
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
