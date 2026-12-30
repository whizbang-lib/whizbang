// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3412: a schedule can say where its occurrences are sent and that they run as the system, through the real
/// <c>PgScheduleManager</c> and the engine's own claim. An addressed schedule's occurrence is written into the outbox
/// with the schedule's destination and its envelope addressed to the schedule's target, so from there it is an ordinary
/// sent message. A schedule that says neither fires exactly what it fired before.
/// </summary>
/// <remarks>Every time is an offset of the database's <c>NOW()</c>, so the host's clock decides nothing.</remarks>
/// <docs>fundamentals/temporal/temporal-engine#addressed-occurrences</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1860_AFiredOccurrenceCanBeAddressedAndRunAsTheSystem.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class ScheduleOccurrenceAddressingTests : TemporalEngineTestBase {
  private const string MIGRATION = "1860_AFiredOccurrenceCanBeAddressedAndRunAsTheSystem";
  private const string TOPIC = "saga-events";
  private const string SERVICE = "temporal-svc";

  // Far from due, so a test fires exactly the schedule it means to (_fireAsync), however many it created.
  private static readonly DateTimeOffset _notDue = new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

  private static ScheduleDefinition _oneShot() => Hourly(NewKey()) with { Kind = RecurrenceKind.OneShot, Interval = null, StartAt = _notDue };

  private async Task<Guid> _fireAsync(Guid instance, Guid schedule) {
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() - INTERVAL '1 second' WHERE schedule_id = @id", ("id", schedule));
    return await ScalarAsync<Guid>(
      "SELECT o_occurrence_id FROM wh_claim_due_schedules(@instance, NOW() + INTERVAL '5 minutes', 10000)", (nameof(instance), instance));
  }

  // destination | envelope target | runAs in the metadata | the metadata's principal | leased to | payload version
  private Task<string> _occurrenceAsync(Guid occurrence) =>
    ScalarAsync<string>("""
      SELECT COALESCE(destination, '-') || '|' || COALESCE(event_data ->> 'tgt', '-') || '|' || COALESCE(metadata ->> 'runAs', '-')
             || '|' || COALESCE(metadata ->> 'authorityPrincipalId', '-') || '|' || COALESCE(instance_id::text, '-')
             || '|' || (event_data -> 'p' ->> 'v')
      FROM wh_outbox WHERE message_id = @id
      """, ("id", occurrence));

  // destination | target | run_as | principal
  private Task<string> _scheduleAsync(Guid schedule) =>
    ScalarAsync<string>("""
      SELECT COALESCE(destination, '-') || '|' || COALESCE(target, '-') || '|' || run_as || '|' || COALESCE(authority_principal_id::text, '-')
      FROM wh_schedules WHERE schedule_id = @id
      """, ("id", schedule));

  [Test]
  public async Task AnAddressedSchedule_StoresItsAddress_AndItsOccurrenceIsWrittenAddressedAsync() {
    var instance = await RegisterInstanceAsync();
    var definition = _oneShot() with { Destination = TOPIC, Target = SERVICE };
    var handle = await ManagerOf(instance).CreateAsync(definition);

    var occurrence = await _fireAsync(instance, handle.ScheduleId);

    await Assert.That(await _scheduleAsync(handle.ScheduleId)).IsEqualTo($"{TOPIC}|{SERVICE}|0|{definition.AuthorityPrincipalId}");
    await Assert.That(await _occurrenceAsync(occurrence)).IsEqualTo($"{TOPIC}|{SERVICE}|-|{definition.AuthorityPrincipalId}|{instance}|1")
      .Because("the occurrence is in the outbox with the schedule's destination, addressed to its target, leased to the instance that fired it");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(((short)ScheduleRunStatus.Fired).ToString(System.Globalization.CultureInfo.InvariantCulture))
      .Because("one run row, as for any occurrence");
  }

  [Test]
  public async Task AnAddressedOccurrence_NamesItsEnvelopesType_AsASentMessageDoes_AndOneDeliveredHereNamesNoneAsync() {
    var instance = await RegisterInstanceAsync();
    var addressed = await ManagerOf(instance).CreateAsync(_oneShot() with { Destination = TOPIC, Target = SERVICE });
    var system = await ManagerOf(instance).CreateAsync(
      _oneShot() with { AuthorityPrincipalId = Guid.Empty, RunAs = ScheduleRunAs.SystemForAllTenants });

    var sent = await _fireAsync(instance, addressed.ScheduleId);
    var deliveredHere = await _fireAsync(instance, system.ScheduleId);

    await Assert.That(await ScalarAsync<string>("SELECT envelope_type FROM wh_outbox WHERE message_id = @id", ("id", sent)))
      .IsEqualTo(Whizbang.Core.Messaging.EnvelopeTypeNameHelper.Format(EVENT_TYPE))
      .Because("a receiver resolves the payload of a sent message from its envelope's type");
    await Assert.That(await ScalarAsync<bool>("SELECT envelope_type IS NULL FROM wh_outbox WHERE message_id = @id", ("id", deliveredHere)))
      .IsTrue().Because("an occurrence the drain delivers here is as the spawn wrote it, but for its run-as mark");
  }

  [Test]
  public async Task ADestinationWithNoTarget_SendsTheOccurrenceToEverySubscriberAsync() {
    var instance = await RegisterInstanceAsync();
    var definition = _oneShot() with { Destination = TOPIC };
    var handle = await ManagerOf(instance).CreateAsync(definition);

    var occurrence = await _fireAsync(instance, handle.ScheduleId);

    await Assert.That(await _occurrenceAsync(occurrence)).IsEqualTo($"{TOPIC}|-|-|{definition.AuthorityPrincipalId}|{instance}|1")
      .Because("with no target the envelope names none, as a published event's names none");
  }

  [Test]
  public async Task ASchedule_ThatSaysNeither_FiresWhatItFiredBeforeAsync() {
    var instance = await RegisterInstanceAsync();
    var definition = _oneShot();
    var handle = await ManagerOf(instance).CreateAsync(definition);

    var occurrence = await _fireAsync(instance, handle.ScheduleId);

    await Assert.That(await _scheduleAsync(handle.ScheduleId)).IsEqualTo($"-|-|0|{definition.AuthorityPrincipalId}");
    await Assert.That(await _occurrenceAsync(occurrence)).IsEqualTo($"-|-|-|{definition.AuthorityPrincipalId}|{instance}|1")
      .Because("no destination, no target and no run-as mark: the drain delivers it here, as before");
  }

  [Test]
  public async Task ATriggeredOccurrence_OfAnAddressedSchedule_IsAddressedTooAsync() {
    var instance = await RegisterInstanceAsync();
    var definition = Hourly(NewKey()) with { Destination = TOPIC, Target = SERVICE };
    var handle = await ManagerOf(instance).CreateAsync(definition);

    var occurrence = await ManagerOf(instance).TriggerNowAsync(handle.ScheduleId);

    await Assert.That(await _occurrenceAsync(occurrence!.Value)).IsEqualTo($"{TOPIC}|{SERVICE}|-|{definition.AuthorityPrincipalId}|{instance}|1");
  }

  [Test]
  public async Task ASystemSchedule_StoresNoPrincipal_AndItsOccurrenceSaysItRunsAsTheSystemAsync() {
    var instance = await RegisterInstanceAsync();
    var definition = _oneShot() with { AuthorityPrincipalId = Guid.Empty, AuthorityClaimsJson = null, RunAs = ScheduleRunAs.SystemForAllTenants };
    var handle = await ManagerOf(instance).CreateAsync(definition);

    var occurrence = await _fireAsync(instance, handle.ScheduleId);

    await Assert.That(await _scheduleAsync(handle.ScheduleId)).IsEqualTo("-|-|1|-")
      .Because("the system is stated on the schedule, and no principal id stands in for it");
    await Assert.That(await _occurrenceAsync(occurrence)).IsEqualTo($"-|-|1|-|{instance}|1")
      .Because("the occurrence says it runs as the system and names no principal; with no destination it is delivered here");
  }

  [Test]
  public async Task ASystemSchedule_CanBeAddressedAsync() {
    var instance = await RegisterInstanceAsync();
    var definition = _oneShot() with {
      AuthorityPrincipalId = Guid.Empty,
      RunAs = ScheduleRunAs.SystemForAllTenants,
      Destination = TOPIC,
      Target = SERVICE,
    };
    var handle = await ManagerOf(instance).CreateAsync(definition);

    var occurrence = await _fireAsync(instance, handle.ScheduleId);

    await Assert.That(await _scheduleAsync(handle.ScheduleId)).IsEqualTo($"{TOPIC}|{SERVICE}|1|-");
    await Assert.That(await _occurrenceAsync(occurrence)).IsEqualTo($"{TOPIC}|{SERVICE}|1|-|{instance}|1");
  }

  [Test]
  public async Task RegisteringAgainByKey_TakesTheNewDefinitionsAddressAndRunAsAsync() {
    var instance = await RegisterInstanceAsync();
    var system = _oneShot() with {
      AuthorityPrincipalId = Guid.Empty,
      RunAs = ScheduleRunAs.SystemForAllTenants,
      Destination = TOPIC,
      Target = SERVICE,
    };
    var principal = NewId();
    var handle = await ManagerOf(instance).CreateAsync(system);
    var asSystem = await _scheduleAsync(handle.ScheduleId);

    var again = await ManagerOf(instance).CreateAsync(system);
    var asSystemAgain = await _scheduleAsync(handle.ScheduleId);
    _ = await ManagerOf(instance).CreateAsync(system with { AuthorityPrincipalId = principal, RunAs = ScheduleRunAs.Principal, Destination = null, Target = null });
    var asPrincipal = await _scheduleAsync(handle.ScheduleId);
    var occurrence = await _fireAsync(instance, handle.ScheduleId);

    await Assert.That(again.WasCreated).IsFalse();
    await Assert.That(asSystem).IsEqualTo($"{TOPIC}|{SERVICE}|1|-");
    await Assert.That(asSystemAgain).IsEqualTo(asSystem).Because("registering a system schedule again leaves it a system schedule with no principal");
    await Assert.That(asPrincipal).IsEqualTo($"-|-|0|{principal}")
      .Because("the definition registered last decides: no address, and its principal");
    await Assert.That(await _occurrenceAsync(occurrence)).IsEqualTo($"-|-|-|{principal}|{instance}|1");
  }

  [Test]
  public async Task ADefinition_ThatStatesASystemRunAsAndAPrincipal_OrNeither_OrATargetWithNoDestination_IsRefusedAsync() {
    var instance = await RegisterInstanceAsync();
    var manager = ManagerOf(instance);
    var before = await ScalarAsync<long>("SELECT count(*) FROM wh_schedules");

    var both = await Assert.That(async () => await manager.CreateAsync(_oneShot() with { RunAs = ScheduleRunAs.SystemForAllTenants }))
      .Throws<ArgumentException>();
    var neither = await Assert.That(async () => await manager.CreateAsync(_oneShot() with { AuthorityPrincipalId = Guid.Empty }))
      .Throws<ArgumentException>();
    var targetOnly = await Assert.That(async () => await manager.CreateAsync(_oneShot() with { Target = SERVICE }))
      .Throws<ArgumentException>();
    var blankDestination = await Assert.That(async () => await manager.CreateAsync(_oneShot() with { Destination = " " }))
      .Throws<ArgumentException>();
    var blankTarget = await Assert.That(async () => await manager.CreateAsync(_oneShot() with { Destination = TOPIC, Target = "" }))
      .Throws<ArgumentException>();

    await Assert.That(both!.Message).Contains("SystemForAllTenants");
    await Assert.That(neither!.Message).Contains("AuthorityPrincipalId");
    await Assert.That(targetOnly!.Message).Contains("Destination");
    await Assert.That(blankDestination!.Message).Contains("Destination");
    await Assert.That(blankTarget!.Message).Contains("Target");
    await Assert.That(await ScalarAsync<long>("SELECT count(*) FROM wh_schedules")).IsEqualTo(before).Because("a refused definition stores nothing");
  }

  [Test]
  public async Task TheDeliveryFunction_RefusesATargetWithNoDestination_AndARunAsItDoesNotKnow_AndIgnoresAScheduleThatIsNotThereAsync() {
    var instance = await RegisterInstanceAsync();
    var handle = await ManagerOf(instance).CreateAsync(_oneShot());

    var targetOnly = await Assert.That(async () => await ExecuteAsync(
        "SELECT wh_set_schedule_delivery(@id, NULL, 'svc', 0::smallint)", ("id", handle.ScheduleId))).Throws<PostgresException>();
    var unknownRunAs = await Assert.That(async () => await ExecuteAsync(
        "SELECT wh_set_schedule_delivery(@id, NULL, NULL, 2::smallint)", ("id", handle.ScheduleId))).Throws<PostgresException>();
    await ExecuteAsync("SELECT wh_set_schedule_delivery(@id, 'a-topic', NULL, NULL)", ("id", NewId()));
    await ExecuteAsync("SELECT wh_set_schedule_delivery(@id, 'a-topic', NULL, NULL)", ("id", handle.ScheduleId));

    await Assert.That(targetOnly!.MessageText).Contains("destination");
    await Assert.That(unknownRunAs!.MessageText).Contains("run-as");
    await Assert.That(await ScalarAsync<string>(
        "SELECT destination || '|' || run_as || '|' || (authority_principal_id IS NOT NULL) FROM wh_schedules WHERE schedule_id = @id", ("id", handle.ScheduleId)))
      .IsEqualTo("a-topic|0|true").Because("a NULL run-as is the principal's, and the principal is kept");
  }

  [Test]
  public async Task CancelingAnAddressedSchedule_CancelsItsOccurrenceNotYetSent_AndRecordsItCanceledAsync() {
    var instance = await RegisterInstanceAsync();
    var manager = ManagerOf(instance);
    var handle = await manager.CreateAsync(_oneShot() with { Destination = TOPIC, Target = SERVICE });
    var occurrence = await _fireAsync(instance, handle.ScheduleId);
    await ExpireLeaseAsync(occurrence);   // nobody holds it: it waits to be picked up and sent

    var canceled = await manager.CancelAsync(handle.ScheduleId);

    await Assert.That(canceled).IsTrue();
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L).Because("an addressed occurrence not sent yet is canceled with its schedule, as any other");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(((short)ScheduleRunStatus.Canceled).ToString(System.Globalization.CultureInfo.InvariantCulture));
  }

  [Test]
  public async Task TheReverseScript_FiresEveryOccurrenceUnaddressed_AndAppliedAgainTheAddressIsBackAsync() {
    var instance = await RegisterInstanceAsync();
    var manager = ManagerOf(instance);
    var definition = Hourly(NewKey()) with { Destination = TOPIC, Target = SERVICE };
    var handle = await manager.CreateAsync(definition);

    await ExecuteAsync(Script($"MigrationReversals.{MIGRATION}.down.sql"));
    var columnsAfterReversal = await ScalarAsync<long>("""
      SELECT count(*) FROM information_schema.columns
      WHERE table_name = 'wh_schedules' AND column_name IN ('destination', 'target', 'run_as')
      """);
    var functionsAfterReversal = await ScalarAsync<long>(
      "SELECT count(*) FROM pg_proc WHERE proname IN ('wh_set_schedule_delivery', '_wh_address_fired_occurrence')");
    var unaddressed = await _fireAsync(instance, handle.ScheduleId);
    var unaddressedRow = await ScalarAsync<string>(
      "SELECT COALESCE(destination, '-') || '|' || COALESCE(event_data ->> 'tgt', '-') FROM wh_outbox WHERE message_id = @id", ("id", unaddressed));
    await ExecuteAsync(Script($"Migrations.{MIGRATION}.sql"));
    _ = await manager.CreateAsync(definition);
    var addressed = await _fireAsync(instance, handle.ScheduleId);

    await Assert.That(columnsAfterReversal).IsEqualTo(0L);
    await Assert.That(functionsAfterReversal).IsEqualTo(0L);
    await Assert.That(unaddressedRow).IsEqualTo("-|-").Because("the release before 1860 fires every occurrence with no destination");
    await Assert.That(await _occurrenceAsync(addressed)).IsEqualTo($"{TOPIC}|{SERVICE}|-|{definition.AuthorityPrincipalId}|{instance}|1");
  }
}
