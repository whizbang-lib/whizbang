-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1178_AFiredOccurrenceCarriesAReadableEnvelope.sql (#3018): restores 214's _wh_spawn_occurrence, whose
-- occurrence envelope the outbox drain reads as having no payload, so a fired occurrence reaches no receptor again.
-- Objects: _wh_spawn_occurrence
-- Constants: the double-underscore tokens in this file (for example __ENVELOPE_FIELD_MESSAGE_ID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- _wh_spawn_occurrence: 214's definition, restored verbatim.
-- <docs>fundamentals/temporal/temporal-engine</docs>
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
    -- Envelope carries the event under 'Payload' (what _emit_event_store_chain extracts into
    -- wh_event_store.event_data), plus the message id + empty hop list.
    'Envelope', jsonb_build_object(
      'Payload', COALESCE(p_event_data, '{}'::jsonb),
      'id', p_occurrence_id,
      'hops', '[]'::jsonb),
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
  'at-most-once occurrence carries EventFlags.AtMostOnce (32) in its flags.';
