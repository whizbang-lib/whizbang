-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1178_AFiredOccurrenceCarriesAReadableEnvelope.sql
-- Date: 2026-12-09
-- Description: An occurrence the temporal engine fires carries its payload where the workers read it (#3018, #3009).
--
--              The engine fires a schedule by writing one occurrence into the outbox (_wh_spawn_occurrence). It wrote
--              the occurrence's envelope with the payload under 'Payload' and the hops under 'hops'. The message
--              envelope is stored, and read by every worker, with the payload under 'p' and the hops under 'h', so the
--              outbox drain read an occurrence as an envelope with no payload, could not hand it to a receptor, and
--              reported the row published. A schedule fired, was logged as run, and nothing it was for happened: a
--              scheduled erasure erased nothing, a scheduled prefix truncate truncated nothing, a scheduled integrity
--              check checked nothing.
--
--              1. _wh_spawn_occurrence: 214's definition copied whole, with the delta: the envelope is built as
--                 { p, id, h }. Nothing else changes: the metadata (schedule, occurrence number, delivery guarantee,
--                 run-as authority), the scope, the flags and the run log are as before.
--
--              Rolling deploys: the SQL that extracts an event's payload from the outbox already reads 'p' first and
--              'Payload' as the earlier form, so an occurrence in either form is stored in the event store alike. An
--              occurrence an earlier release wrote and has not drained yet is still in the earlier form and is drained
--              as before (published, no receptor); occurrences fired from this migration on are delivered.
--
--              Cost: none; the function builds the same object under other keys.
--
-- Reversal: reversible (the down file restores 214's definition)
-- Dependencies: 214 (_wh_spawn_occurrence, copied with the delta above)
-- Objects: _wh_spawn_occurrence
-- Constants: the double-underscore tokens in this file (for example __ENVELOPE_FIELD_MESSAGE_ID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
-- <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/HostedScheduledErasureTests.cs:TheHostsScheduleWorker_FiresTheOccurrence_ThePipelineDeliversIt_AndTheSubjectIsErasedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AtMostOnceOccurrenceIntegrityTests.cs:AtMostOnceOccurrence_StoredByTheEmitChain_CarriesTheAtMostOnceFlagAsync</tests>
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
BEGIN
  v_message := jsonb_build_array(jsonb_build_object(
    __ENVELOPE_FIELD_MESSAGE_ID__, p_occurrence_id,
    'MessageType', p_event_type,
    -- 1178: the envelope in the form the message envelope is stored in and every worker reads: the payload under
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
      'authorityClaims', p_authority_claims),
    'Scope', COALESCE(p_scope, 'null'::jsonb),
    __ENVELOPE_FIELD_STREAM_ID__, p_stream_id,
    'IsEvent', true,
    -- 214 (#1484): an at-most-once occurrence carries EventFlags.AtMostOnce. store_outbox_messages writes it to
    -- wh_outbox.flags and the emit chain copies it to wh_event_store.flags, where every exclusion reads it.
    __ENVELOPE_FIELD_FLAGS__, CASE WHEN p_delivery_guarantee = 1 THEN c_flag_at_most_once ELSE 0 END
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
  'at-most-once occurrence carries EventFlags.AtMostOnce (32) in its flags. 1178: its envelope is written in the stored '
  'envelope form (p, id, h), which the outbox drain reads.';
