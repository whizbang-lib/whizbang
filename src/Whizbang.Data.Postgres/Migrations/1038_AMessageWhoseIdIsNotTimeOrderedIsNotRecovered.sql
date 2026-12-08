-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1038_AMessageWhoseIdIsNotTimeOrderedIsNotRecovered.sql
-- Date: 2026-12-08
-- Description: An outbox dead letter whose message id is not a UUIDv7 is settled PermanentlyFailed, not re-entered
--              (#2949).
--
--              A schedule occurrence claimed before #2599 (626) carries the id its claim minted then,
--              md5(schedule_id:occurrence)::uuid, a UUIDv7 one time in sixteen. Dispatch refuses every other version
--              (MessageId is strict and grandfathers nothing), so the drain dead-lettered such an occurrence on its first
--              attempt. Recovery re-entered it under the same id, the drain refused it again, and the failure repeated
--              for as long as recovery kept trying: a new dead letter each time, held for review, probed again.
--
--                wh_recover_dead_letter  241's definition copied whole, with the delta: an outbox dead letter whose
--                                 source id is not a UUIDv7 (its version digit is not 7) is settled PermanentlyFailed
--                                 with the reason in operator_notes, raises the notice
--                                 whizbang.dead_letter_unrecoverable_id {dead letter} {message id}, which the recovery
--                                 service logs once, and returns false without re-entering it.
--
--              Why settle rather than re-enter under a derived UUIDv7: an occurrence id of that era encodes no time, so
--              a derived id's timestamp would be invented, and its dedupe would hold only while every recovery derives the
--              same one; the occurrence it would deliver was never deliverable on this release line, and a schedule's
--              next fire carries its own UUIDv7. Settling is exact: nothing on this release can dispatch the message.
--
--              Rolling deploys: an instance on an earlier release re-enters such a dead letter as before, and the drain
--              dead-letters it again as before; the first recovery on this release settles the newest one, and
--              PermanentlyFailed is excluded by every release's recovery. A UUIDv7 dead letter is re-entered as before.
--
--              Number 1038: in the range reserved for round 5A (1034 to 1049).
--
-- Reversal: reversible (the down file restores 241's definition)
-- Dependencies: 241 (wh_recover_dead_letter, copied with the delta above), 626 (occurrence ids are UUIDv7)
-- Objects: wh_recover_dead_letter
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- wh_recover_dead_letter: last word 241, copied whole; 1038: a message whose id is not a UUIDv7 is settled, not re-entered.
-- 241: recover_dead_letter's body (last word 236), re-entering an outbox or perspective dead letter
-- through its store (#1722) with the partition count arrivals are stored with. A function of its own rather than a
-- second argument on recover_dead_letter: a new arity adds an overload, and the earlier files that comment on the
-- function by its bare name would raise 42725 when the ledger re-runs them.
-- <docs>operations/dead-letter-queue/recovery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredDeadLetterReentrySqlTests.cs:RecoverDeadLetter_OfAnInboxOrBrokerRow_LeavesItForReentryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDlqRecoverySqlTests.cs:RecoverDeadLetter_OutboxSource_ReturnsToOutboxAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredWorkReentrySqlTests.cs:ARecoveredOutboxMessage_IsStoredInTheShapeItWasStoredInAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredWorkReentrySqlTests.cs:ARecoveredPerspectiveEvent_NoLongerInTheEventStore_IsHeldForReview_AndNotReEnteredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredOutboxDeadLetterPublishTests.cs:AnOutboxDeadLetterCapturedBeforeItKeptTheEnvelopeType_IsPublishedUnderTheNameItsStoreWritesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PreTimeOrderedOccurrenceRecoveryTests.cs:AnOccurrenceDeadLetteredWithAnIdThatIsNotAUuidV7_IsSettled_NotReEntered_AndStaysSettledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PreTimeOrderedOccurrenceRecoveryTests.cs:AnOccurrenceDeadLetteredWithAUuidV7Id_IsReEnteredAsBeforeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_recover_dead_letter(
  p_dead_letter_id UUID,
  p_partition_count INTEGER
) RETURNS BOOLEAN AS $$
DECLARE
  v_dead RECORD;
  v_envelope JSONB;
  v_stream_id UUID;
  v_event_id UUID;
  v_event_flags INTEGER;      -- a pre-241 capture's event, when the event store holds it
  v_event_scope JSONB;
  v_has_event BOOLEAN := FALSE;
  v_stored BOOLEAN;
BEGIN
  -- Only an outbox or perspective dead letter re-enters here. 236 (#1664): an inbox or broker dead letter re-enters
  -- through store_inbox_messages, from the recovery worker; it, and a row from any other source, is left untouched
  -- and due. 241: the row is read, not claimed. The store it re-enters through claims it atomically (Recovering) as
  -- it stores the row, so a row another recovery claimed, or one already settled, is not re-entered twice.
  SELECT dl.source_table, dl.source_id, dl.stream_id, dl.message_type, dl.destination, dl.perspective_name, dl.envelope
  INTO v_dead
  FROM __SCHEMA__.wh_dead_letters dl
  WHERE dl.dead_letter_id = p_dead_letter_id
    AND dl.source_table IN ('wh_outbox', 'wh_perspective_events')
    AND dl.recovery_status NOT IN (1, 2, 3, 4)  -- not already Recovering, HoldForReview, Recovered, PermanentlyFailed
    AND dl.recovered_at IS NULL;
  IF NOT FOUND THEN
    RETURN FALSE;
  END IF;

  v_envelope := COALESCE(v_dead.envelope, '{}'::jsonb);
  -- v0.657 slice 4: a Guid.Empty stream (a producer bug before the storage-time guard) is the singleton-stream marker.
  v_stream_id := NULLIF(v_dead.stream_id, __EMPTY_UUID__::uuid);

  IF v_dead.source_table = 'wh_outbox' THEN
    -- 1038 (#2949): a message whose id is not a UUIDv7 can never be dispatched: MessageId refuses any other version, so
    -- the drain dead-letters it again on its first attempt, and every recovery repeated the failure. The only such
    -- outbox messages are schedule occurrences claimed before #2599 (626) gave every occurrence a UUIDv7 id. It is
    -- settled PermanentlyFailed with the reason, raises the notice the recovery service logs once, and is not re-entered.
    IF substr(v_dead.source_id::text, 15, 1) <> '7' THEN
      UPDATE __SCHEMA__.wh_dead_letters dl
      SET recovery_status = 4,                  -- PermanentlyFailed
          operator_notes = COALESCE(dl.operator_notes || E'\n', '')
            || format('recovery cannot re-enter this message: its id %s is not a UUIDv7, which dispatch refuses (#2949)',
                      v_dead.source_id)
      WHERE dl.dead_letter_id = p_dead_letter_id;
      RAISE NOTICE USING MESSAGE = format('whizbang.dead_letter_unrecoverable_id %s %s', p_dead_letter_id, v_dead.source_id);
      RETURN FALSE;
    END IF;

    -- A dead letter captured before 241 kept the body and the metadata only. Its event flag, flags and scope are its
    -- event's when the event store holds it (an outbox event with a stream is appended as it is stored), and its
    -- envelope type is the one its message type names (EnvelopeSerializer's form).
    IF NOT (v_envelope ? 'is_event') THEN
      SELECT es.flags, to_jsonb(es.scope) INTO v_event_flags, v_event_scope
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = v_dead.source_id;
      v_has_event := FOUND;
    END IF;

    SELECT EXISTS (
      SELECT 1
      FROM __SCHEMA__.store_outbox_messages(
        jsonb_build_array(jsonb_build_object(
          __ENVELOPE_FIELD_MESSAGE_ID__, v_dead.source_id,
          'Destination', v_dead.destination,
          'MessageType', v_dead.message_type,
          'EnvelopeType', COALESCE(
            v_envelope->>'envelope_type',
            'Whizbang.Core.Observability.MessageEnvelope`1[[' || v_dead.message_type || ']], Whizbang.Core'),
          'Envelope', v_envelope->'event_data',
          'Metadata', v_envelope->'metadata',
          'Scope', CASE WHEN v_envelope ? 'scope' THEN v_envelope->'scope'
                        ELSE v_event_scope END,
          __ENVELOPE_FIELD_STREAM_ID__, v_stream_id,
          'IsEvent', COALESCE((v_envelope->>'is_event')::BOOLEAN, v_has_event),
          __ENVELOPE_FIELD_FLAGS__, COALESCE((v_envelope->>'flags')::INTEGER, v_event_flags, 0),
          -- A dead letter captured before 241 keeps no priority; it re-enters in the band recovery used to give it.
          'Priority', COALESCE((v_envelope->>'priority')::INTEGER, __PRIORITY_BACKGROUND__),
          'ScheduledFor', v_envelope->>'scheduled_for',
          'CoalesceGroup', v_envelope->>'coalesce_group',
          'RecoveredFromDeadLetterId', p_dead_letter_id)),
        NULL,   -- no instance: the row is left unleased for the claim
        NULL,
        NOW(),
        p_partition_count) stored
      WHERE stored.was_newly_created
    ) INTO v_stored;
    RETURN v_stored;
  END IF;

  -- A perspective dead letter.
  v_event_id := (v_envelope->>'event_id')::UUID;
  -- Work for an event the event store no longer holds (its stream was purged) can never apply anything, so it is
  -- held for review with the reason instead of being re-driven until its budget runs out.
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = v_event_id) THEN
    UPDATE __SCHEMA__.wh_dead_letters dl
    SET recovery_status = 2,                  -- HoldForReview
        operator_notes = COALESCE(dl.operator_notes || E'\n', '')
          || format('recovery cannot re-enter this work: event %s is no longer in the event store', v_event_id)
    WHERE dl.dead_letter_id = p_dead_letter_id
      AND dl.recovery_status NOT IN (1, 2, 3, 4)
      AND dl.recovered_at IS NULL;
    RETURN FALSE;
  END IF;

  SELECT EXISTS (
    SELECT 1
    FROM __SCHEMA__.store_perspective_events(
      jsonb_build_array(jsonb_build_object(
        __ENVELOPE_FIELD_STREAM_ID__, v_stream_id,
        'PerspectiveName', v_dead.perspective_name,
        'EventId', v_event_id,
        'EventWorkId', v_dead.source_id,
        -- A dead letter captured before 241 keeps no priority; it re-enters in the band recovery used to give it.
        'Priority', COALESCE((v_envelope->>'priority')::INTEGER, __PRIORITY_BACKGROUND__),
        'RecoveredFromDeadLetterId', p_dead_letter_id)),
      NULL,   -- no instance: the row is left unleased for the claim
      NULL,
      NOW(),
      p_partition_count) stored
    WHERE stored.was_newly_created
  ) INTO v_stored;
  RETURN v_stored;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_recover_dead_letter(UUID, INTEGER) IS
  'Re-enters an outbox or perspective dead letter through its store (241, #1722): store_outbox_messages or '
  'store_perspective_events, which claims the dead letter (Recovering) and stores the row naming it; the completion '
  'settles it Recovered once the message is published or the event applied. Returns whether the row re-entered. Takes '
  'the partition count arrivals are stored with. A perspective dead letter whose event the event store no longer holds '
  'is held for review with the reason. 236 (#1664): an inbox or broker dead letter, or one from any other source, is '
  'declined and left due. 1038 (#2949): an outbox dead letter whose message id is not a UUIDv7 is settled '
  'PermanentlyFailed with the reason and the notice whizbang.dead_letter_unrecoverable_id {dead letter} {message id}, '
  'and is not re-entered: dispatch refuses any other version.';
