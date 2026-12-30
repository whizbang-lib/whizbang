-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1860_AFiredOccurrenceCanBeAddressedAndRunAsTheSystem.sql
-- Date: 2026-12-29
-- Description: A schedule can say where its occurrences are sent, and that they run as the system (#3412).
--
--              The temporal engine fires a schedule by writing one occurrence into the outbox (_wh_spawn_occurrence)
--              with no destination, and the outbox drain delivers it to this service's own receptors. A saga's deadline
--              is handled by the receptor that receives the saga's own events from the inbox, and it is published as
--              the system for all tenants, so a deadline could not be a schedule: its occurrence reached no receptor
--              that handles it, and a schedule had to name a principal.
--
--                wh_schedules.destination   new. Where an occurrence of the schedule is sent: the destination an event of
--                                 its type is published to. NULL (every schedule stored before this) sends it nowhere:
--                                 the drain delivers it here, as before.
--                wh_schedules.target        new. The service the occurrence is addressed to (the envelope's target), so
--                                 every other subscriber of the destination stores it settled. NULL addresses no one.
--                wh_schedules.run_as        new. 0: the principal authority_principal_id names (every schedule stored
--                                 before this). 1: the system for all tenants; the schedule then names no principal.
--                wh_set_schedule_delivery   new. States the three on a schedule, in the statement that creates or
--                                 registers it. A system schedule's authority_principal_id and claims are cleared.
--                _wh_address_fired_occurrence   new, a row trigger on wh_schedule_runs. The run row is written by
--                                 _wh_spawn_occurrence right after the occurrence's outbox row, in one transaction, for a
--                                 cadence fire (status 0) and a manual trigger (status 3) alike. For a schedule with a
--                                 destination or a system run-as the trigger completes that outbox row: its destination,
--                                 its envelope's type and target ('tgt') and 'runAs' in its metadata. From then on an addressed
--                                 occurrence is an ordinary sent message.
--
--              Why a trigger and not a new _wh_spawn_occurrence: the function is replaced whole by every migration that
--              changes it, and another change to it is in flight. Two whole copies, each made from the same earlier
--              definition, would silently undo one another in whichever order they are applied. The trigger reads the
--              schedule and leaves the function alone, as wh_set_schedule_delivery leaves wh_create_schedule alone.
--
--              What still holds for an addressed occurrence. The pre-fire hook and the run-as context are applied by the
--              outbox drain before the row is sent, from the same metadata. Its run row is the same one row; it is
--              recorded succeeded when the row is completed, which for a sent message is when it was published. An
--              at-most-once occurrence carries its flag as before. Canceling the schedule cancels the occurrence while
--              it is still in the outbox and no instance holds it; once published it is a message in flight, as any
--              other.
--
--              Rolling deploys: the columns default to what every stored schedule already is, and the functions an
--              earlier release calls are unchanged, so a schedule it creates or fires is as before. An occurrence of an
--              addressed schedule fired by an instance of an earlier release is completed by the trigger all the same,
--              since the trigger is in the database. An earlier release's drain publishes it with its principal's
--              context; it does not know 'runAs', so a system occurrence it sends carries no context.
--
--              Cost: per fire, one primary-key read of the schedule, a row the caller holds locked; for a schedule with
--              a destination or a system run-as, one update of the outbox row the same transaction just inserted. Per
--              registration, one primary-key update of the schedule, skipped when nothing differs. Nothing on the claim,
--              completion or failure paths of the outbox.
--
-- Reversal: reversible (the down file drops the trigger, the two functions and the three columns: every schedule fires
--           unaddressed occurrences again, and a system schedule's occurrences run as no one, since it names no principal)
-- Dependencies: 066 (wh_schedules, wh_schedule_runs), 1307 (_wh_spawn_occurrence writes the outbox row, then the run row),
--               1833 (run status 0 Fired and 3 TriggeredEarly are what a spawn writes)
-- Objects: wh_schedules.destination, wh_schedules.target, wh_schedules.run_as, wh_set_schedule_delivery,
--          _wh_address_fired_occurrence, trg_wh_schedule_runs_address_fired_occurrence

ALTER TABLE __SCHEMA__.wh_schedules
  ADD COLUMN IF NOT EXISTS destination TEXT,
  ADD COLUMN IF NOT EXISTS target TEXT,
  ADD COLUMN IF NOT EXISTS run_as SMALLINT NOT NULL DEFAULT 0;

COMMENT ON COLUMN __SCHEMA__.wh_schedules.destination IS
  '1860 (#3412): where an occurrence of the schedule is sent. NULL: nowhere; the outbox drain delivers it to this service.';
COMMENT ON COLUMN __SCHEMA__.wh_schedules.target IS
  '1860 (#3412): the service an occurrence is addressed to (the envelope''s target). NULL: no one in particular.';
COMMENT ON COLUMN __SCHEMA__.wh_schedules.run_as IS
  '1860 (#3412): whose authority an occurrence runs under. 0: the principal authority_principal_id names. 1: the system, for all tenants.';

SELECT __SCHEMA__.drop_all_overloads('wh_set_schedule_delivery');

-- <docs>fundamentals/temporal/temporal-engine#addressed-occurrences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceAddressingTests.cs:AnAddressedSchedule_StoresItsAddress_AndItsOccurrenceIsWrittenAddressedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceAddressingTests.cs:ASystemSchedule_StoresNoPrincipal_AndItsOccurrenceSaysItRunsAsTheSystemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceAddressingTests.cs:RegisteringAgainByKey_TakesTheNewDefinitionsAddressAndRunAsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceAddressingTests.cs:TheDeliveryFunction_RefusesATargetWithNoDestination_AndARunAsItDoesNotKnow_AndIgnoresAScheduleThatIsNotThereAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_set_schedule_delivery(
  p_schedule_id UUID,
  p_destination TEXT,
  p_target TEXT,
  p_run_as SMALLINT
) RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_run_as SMALLINT := COALESCE(p_run_as, 0);
BEGIN
  IF p_target IS NOT NULL AND p_destination IS NULL THEN
    RAISE EXCEPTION 'A schedule that names a target needs a destination to send its occurrences to.';
  END IF;
  IF v_run_as NOT IN (0, 1) THEN
    RAISE EXCEPTION 'Unknown schedule run-as % (0 = its principal, 1 = the system for all tenants).', v_run_as;
  END IF;

  -- The system is not a principal: a system schedule names none, whatever the registration that created the row was
  -- given. Skipped when nothing differs, so registering an unchanged schedule again writes nothing here.
  UPDATE __SCHEMA__.wh_schedules s
  SET destination = p_destination,
      target = p_target,
      run_as = v_run_as,
      authority_principal_id = CASE WHEN v_run_as = 1 THEN NULL ELSE s.authority_principal_id END,
      authority_claims = CASE WHEN v_run_as = 1 THEN NULL ELSE s.authority_claims END
  WHERE s.schedule_id = p_schedule_id
    AND (s.destination IS DISTINCT FROM p_destination
         OR s.target IS DISTINCT FROM p_target
         OR s.run_as <> v_run_as
         OR (v_run_as = 1 AND (s.authority_principal_id IS NOT NULL OR s.authority_claims IS NOT NULL)));
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_set_schedule_delivery(UUID, TEXT, TEXT, SMALLINT) IS
  '1860 (#3412): states where a schedule''s occurrences are sent (destination, target) and whose authority they run '
  'under (0 its principal, 1 the system for all tenants, which clears the principal). Called in the statement that '
  'creates or registers the schedule.';

-- Replaced in place, never dropped first: on a re-run the trigger below already depends on it.
-- <docs>fundamentals/temporal/temporal-engine#addressed-occurrences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceAddressingTests.cs:AnAddressedSchedule_StoresItsAddress_AndItsOccurrenceIsWrittenAddressedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceAddressingTests.cs:ADestinationWithNoTarget_SendsTheOccurrenceToEverySubscriberAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceAddressingTests.cs:ASchedule_ThatSaysNeither_FiresWhatItFiredBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceAddressingTests.cs:ATriggeredOccurrence_OfAnAddressedSchedule_IsAddressedTooAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceAddressingTests.cs:ASystemSchedule_CanBeAddressedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceAddressingTests.cs:AnAddressedOccurrence_NamesItsEnvelopesType_AsASentMessageDoes_AndOneDeliveredHereNamesNoneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_address_fired_occurrence() RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_destination TEXT;
  v_target TEXT;
  v_run_as SMALLINT;
BEGIN
  SELECT s.destination, s.target, s.run_as INTO v_destination, v_target, v_run_as
  FROM __SCHEMA__.wh_schedules s WHERE s.schedule_id = NEW.schedule_id;

  -- Nearly every schedule: delivered here as its principal. Its outbox row is left as the spawn wrote it.
  IF v_destination IS NULL AND COALESCE(v_run_as, 0) = 0 THEN
    RETURN NULL;
  END IF;

  -- A message that is sent names its envelope's type, which a receiver resolves the payload from; the spawn writes none,
  -- since the drain delivers an occurrence here without it. Built as 241 and 1038 build it for a recovered message.
  UPDATE __SCHEMA__.wh_outbox o
  SET destination = v_destination,
      envelope_type = CASE
        WHEN v_destination IS NULL THEN o.envelope_type
        ELSE COALESCE(o.envelope_type, 'Whizbang.Core.Observability.MessageEnvelope`1[[' || o.message_type || ']], Whizbang.Core')
      END,
      event_data = CASE WHEN v_target IS NULL THEN o.event_data ELSE jsonb_set(o.event_data, '{tgt}', to_jsonb(v_target)) END,
      metadata = CASE WHEN v_run_as = 0 THEN o.metadata ELSE o.metadata || jsonb_build_object('runAs', v_run_as) END
  WHERE o.message_id = NEW.occurrence_id;
  RETURN NULL;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_address_fired_occurrence() IS
  '1860 (#3412): row trigger on wh_schedule_runs. When a spawn records a fired occurrence (status 0 or 3), completes the '
  'outbox row it just wrote from the schedule: its destination, its envelope''s type and target (tgt), and runAs in its metadata. '
  'A schedule with no destination that runs as its principal is left alone.';

DROP TRIGGER IF EXISTS trg_wh_schedule_runs_address_fired_occurrence ON __SCHEMA__.wh_schedule_runs;
CREATE TRIGGER trg_wh_schedule_runs_address_fired_occurrence
  AFTER INSERT ON __SCHEMA__.wh_schedule_runs
  FOR EACH ROW WHEN (NEW.status IN (0, 3))
  EXECUTE FUNCTION __SCHEMA__._wh_address_fired_occurrence();
