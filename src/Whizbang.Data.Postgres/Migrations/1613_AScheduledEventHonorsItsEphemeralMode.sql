-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1613_AScheduledEventHonorsItsEphemeralMode.sql
-- Date: 2026-12-22
-- Description: An occurrence of an ephemeral event type is stored ephemeral, so its body is removed once it is handled
--              (#3282).
--
--              The dispatcher marks an event EventFlags.Ephemeral when its type says so. The temporal engine writes an
--              occurrence into the outbox itself (_wh_spawn_occurrence), and wrote only the at-most-once flag, so every
--              tick of every schedule was stored for good.
--
--              The database has no event types to ask, so the mark is decided when a schedule is registered and travels on
--              its row (wh_schedules.event_flags and ephemeral_ttl_seconds, 1610). A row an earlier release stored carries
--              none and goes on firing permanent occurrences until it is registered again.
--
--              _wh_spawn_occurrence: 1307's definition copied whole; the delta reads the two off the schedule and adds the
--              flags to the occurrence's, and the time to live to its metadata under the dispatcher's key ('ett'). The
--              cadence fire and the manual trigger both store through it. Its signature is unchanged on purpose: 1307 and
--              the definitions before it replace the function without dropping other overloads, so a replay of one beside a
--              new signature would leave two, and every call ambiguous.
--
--              Cost: one primary-key read of the schedule per fire, a row the caller already holds. No write. An ephemeral
--              occurrence's body is deleted by the maintenance that already removes consumed ephemeral bodies.
--
-- Reversal: reversible (the down file restores 1307's definition). An ephemeral schedule then fires permanent occurrences
--           on a stream that holds ephemeral ones, which are refused (WHIZ133) until the older release registers it: the
--           framework's own checks go back to their earlier control stream when that release starts.
-- Dependencies: 1307 (_wh_spawn_occurrence), 1610 (event_flags, ephemeral_ttl_seconds), 080 (the emit chain reads 'ett')
-- Objects: _wh_spawn_occurrence
-- Constants: the double-underscore tokens in this file (for example __ENVELOPE_FIELD_MESSAGE_ID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
-- <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/HostedScheduledErasureTests.cs:TheHostsScheduleWorker_FiresTheOccurrence_ThePipelineDeliversIt_AndTheSubjectIsErasedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AtMostOnceOccurrenceIntegrityTests.cs:AtMostOnceOccurrence_StoredByTheEmitChain_CarriesTheAtMostOnceFlagAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#ephemeral-occurrences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralScheduleTests.cs:AnOccurrenceOfAnEphemeralType_IsStoredEphemeral_AndItsBodyIsRemovedOnceHandledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralScheduleTests.cs:AnOccurrenceOfAPermanentType_IsStoredPermanent_AndKeepsItsBodyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralScheduleTests.cs:ATypeWithATimeToLive_KeepsItsBodyForThatLongAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralScheduleTests.cs:AManualTrigger_StoresAnEphemeralOccurrenceTooAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralScheduleTests.cs:AnAtMostOnceOccurrence_CarriesBothMarksAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_spawn_occurrence(
  p_schedule_id UUID,
  p_occurrence_id UUID,
  p_occurrence_number BIGINT,
  p_event_type TEXT,
  p_event_data JSONB,
  p_scope JSONB,
  p_stream_id UUID,
  p_delivery_guarantee SMALLINT,
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER,
  p_run_status SMALLINT,
  p_authority_principal_id UUID DEFAULT NULL,
  p_authority_claims JSONB DEFAULT NULL
) RETURNS VOID
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_message JSONB;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_flags INTEGER;
  v_ttl INTEGER;
BEGIN
  -- 1613 (#3282): the marking the schedule was registered with, by its primary key: the row both callers hold locked.
  SELECT s.event_flags, s.ephemeral_ttl_seconds INTO v_flags, v_ttl
  FROM __SCHEMA__.wh_schedules s WHERE s.schedule_id = p_schedule_id;

  v_message := jsonb_build_array(jsonb_build_object(
    __ENVELOPE_FIELD_MESSAGE_ID__, p_occurrence_id,
    'MessageType', p_event_type,
    -- 1307: the envelope in the form the message envelope is stored in and every worker reads: the payload under
    -- 'p' (what _emit_event_store_chain extracts into wh_event_store.event_data), the message id under 'id' and the
    -- (empty) hop list under 'h'. It was written as 'Payload' and 'hops', which the outbox drain reads as an envelope
    -- with no payload, so the occurrence reached no receptor.
    'Envelope', jsonb_build_object(
      'p', COALESCE(p_event_data, '{}'::jsonb),
      'id', p_occurrence_id,
      'h', '[]'::jsonb),
    -- The occurrence carries its schedule linkage, delivery dial, and the SNAPSHOT run-as authority, so
    -- the pre-fire gate can check/refresh the security context before the job actually runs.
    'Metadata', jsonb_build_object(
      'scheduleId', p_schedule_id,
      'occurrence', p_occurrence_number,
      'deliveryGuarantee', p_delivery_guarantee,
      'authorityPrincipalId', p_authority_principal_id,
      'authorityClaims', p_authority_claims)
      -- 1613 (#3282): the time to live under the key the dispatcher writes it, which the emit chain dates the body's
      -- expiry from. Absent otherwise.
      || CASE WHEN v_ttl IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('ett', v_ttl) END,
    'Scope', COALESCE(p_scope, 'null'::jsonb),
    __ENVELOPE_FIELD_STREAM_ID__, p_stream_id,
    'IsEvent', true,
    -- 214 (#1484): an at-most-once occurrence carries EventFlags.AtMostOnce. store_outbox_messages writes it to
    -- wh_outbox.flags and the emit chain copies it to wh_event_store.flags, where every exclusion reads it.
    -- 1613 (#3282): with the flags the schedule carries (EventFlags.Ephemeral, or none).
    __ENVELOPE_FIELD_FLAGS__, COALESCE(v_flags, 0) | CASE WHEN p_delivery_guarantee = 1 THEN c_flag_at_most_once ELSE 0 END
  ));
  PERFORM __SCHEMA__.store_outbox_messages(
    v_message, p_instance_id, p_lease_expiry, p_now, p_partition_count);

  INSERT INTO __SCHEMA__.wh_schedule_runs
    (schedule_id, occurrence_id, fired_at, status, instance_id)
  VALUES (p_schedule_id, p_occurrence_id, p_now, p_run_status, p_instance_id);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_spawn_occurrence IS
  'Emits one schedule occurrence through the normal outbox/event-store chain and logs a wh_schedule_runs '
  'row. Shared by the scheduled fire (status 0) and trigger-now (status 3 TriggeredEarly). 214: an '
  'at-most-once occurrence carries EventFlags.AtMostOnce (32) in its flags. 1307: its envelope is written in the stored '
  'envelope form (p, id, h), which the outbox drain reads. 1613 (#3282): it also carries the flags of its schedule '
  '(EventFlags.Ephemeral, 8) and its time to live, so an ephemeral type''s occurrence is stored as the dispatcher stores it.';
