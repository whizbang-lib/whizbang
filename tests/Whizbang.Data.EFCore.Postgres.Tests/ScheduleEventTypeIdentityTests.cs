// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Temporal;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3282: a schedule records its event type's pinned id, so the schedules of a type are found whatever it is called now,
/// and each occurrence is stored under the name the type has in the release that fires it.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#an-event-type-that-is-renamed</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1614_AnOccurrenceFiresUnderItsTypesCurrentName.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgScheduleManager.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgScheduleClaimer.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ScheduleEventTypeIdentityTests : ScheduleEngineTestBase {
  private const string BEFORE = "Orders.ReminderElapsed, Orders.Contracts";
  private static readonly Guid _pinnedId = Guid.Parse("6c0b5d1e-93a7-4f28-b1c4-2e7f8d9a0b36");
  private static readonly string _now = TypeNameFormatter.Format(typeof(RenamedReminderDue));
  private readonly string _key = "identity-" + NewId().ToString("N");
  private readonly Guid _instance = NewId();

  [Test]
  public async Task TheSchedulesOfAnEventType_AreFoundByItsPinnedId_WithTheirIdKeyAndStatusAsync() {
    var manager = _the<PgScheduleManager>();
    var before = await manager.CreateAsync(Hourly("b") with { EventType = BEFORE });
    var paused = await manager.CreateAsync(Hourly("c") with { EventType = _now });
    await manager.PauseAsync(paused.ScheduleId);
    var canceled = await manager.CreateAsync(Hourly("a") with { EventType = _now });
    await manager.CancelAsync(canceled.ScheduleId);
    var once = await manager.CreateAsync(new ScheduleDefinition {
      EventType = _now,
      StreamId = NewId(),
      AuthorityPrincipalId = NewId(),
      StartAt = DateTimeOffset.UnixEpoch,
    });
    await ClaimAsync(_instance);
    await manager.CreateAsync(Hourly("other"));

    var found = await manager.FindByEventTypeAsync(_pinnedId);

    await Assert.That(found).IsEquivalentTo([
      new ScheduleSummary(canceled.ScheduleId, "a", ScheduleStatus.Canceled),
      new ScheduleSummary(before.ScheduleId, "b", ScheduleStatus.Active),
      new ScheduleSummary(paused.ScheduleId, "c", ScheduleStatus.Paused),
      new ScheduleSummary(once.ScheduleId, null, ScheduleStatus.Completed),
    ], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the one registered under the type's former name is the type's too, and a schedule of another type is not");
    await Assert.That(await manager.FindByEventTypeAsync(NewId())).IsEmpty();
  }

  [Test]
  public async Task WithNoConnection_TheQuestionIsNotAnsweredEmptyAsync() {
    var manager = new PgScheduleManager(
      Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build(),
      new ServiceInstanceProvider(_instance, "schedule-svc", "schedule-host", processId: 1),
      Options.Create(new ClaimWorkerOptions()), Options.Create(new TemporalOptions()), NullLogger<PgScheduleManager>.Instance);

    await Assert.That(async () => await manager.FindByEventTypeAsync(_pinnedId)).Throws<InvalidOperationException>()
      .Because("a caller that cancels what it does not find configured must not read 'none' into 'could not look'");
  }

  [Test]
  public async Task AScheduleTheEarlierReleaseStored_IsFoundOnceItIsRegisteredAgain_AndKeepsItsIdThroughARollingDeployAsync() {
    var definition = Hourly(_key) with { EventType = _now };
    await RegisterAsTheEarlierReleaseAsync(definition);
    await Assert.That(await _foundAsync()).IsFalse().Because("that release records no pinned id");

    await _the<PgScheduleManager>().CreateAsync(definition);
    await Assert.That(await _foundAsync()).IsTrue();

    await RegisterAsTheEarlierReleaseAsync(definition);
    await Assert.That(await _foundAsync()).IsTrue().Because("its registration of the same type leaves the id alone");

    await RegisterAsTheEarlierReleaseAsync(definition with { EventType = "Orders.SomethingElse, Orders.Contracts" });
    await Assert.That(await _foundAsync()).IsFalse().Because("the schedule now fires another type");
  }

  [Test]
  public async Task AFire_StoresItsOccurrenceUnderTheNameTheTypeHasNowAsync() {
    await _the<PgScheduleManager>().CreateAsync(Hourly(_key) with { EventType = BEFORE });
    await MakeDueAsync(_key);

    await Assert.That(await _the<PgScheduleClaimer>().ClaimDueSchedulesAsync(100)).IsEqualTo(1);

    await Assert.That(await _storedNamesAsync()).IsEqualTo((_now, _now))
      .Because("the perspectives of the type are registered under its current name");
  }

  [Test]
  public async Task AFireOfARenamedType_ReachesThePerspectivesOfTheTypeAsync() {
    // The emit chain queues an event's perspectives by its stored name, and they are registered under the current one.
    await ExecuteAsync("""
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
      VALUES (gen_random_uuid(), @type, 'perspective', 'Reminders', 'schedule-svc', @type, NOW(), NOW())
      """, ("type", _now));
    await _the<PgScheduleManager>().CreateAsync(Hourly(_key) with { EventType = BEFORE });
    await MakeDueAsync(_key);

    await _the<PgScheduleClaimer>().ClaimDueSchedulesAsync(100);

    await Assert.That(await ScalarAsync<long>("SELECT count(*) FROM wh_perspective_events WHERE perspective_name = 'Reminders'")).IsEqualTo(1L);
  }

  [Test]
  public async Task AManualTrigger_DoesTheSameAsync() {
    var handle = await _the<PgScheduleManager>().CreateAsync(Hourly(_key) with { EventType = BEFORE });

    await _the<PgScheduleManager>().TriggerNowAsync(handle.ScheduleId);

    await Assert.That(await _storedNamesAsync()).IsEqualTo((_now, _now));
  }

  [Test]
  public async Task AnInstanceThatDoesNotKnowTheRename_FiresUnderTheStoredNameAsync() {
    // During the rollout of the rename: the type is still called what the schedule says there.
    await _the<PgScheduleManager>().CreateAsync(Hourly(_key) with { EventType = BEFORE });
    await MakeDueAsync(_key);

    await ClaimAsync(_instance);

    await Assert.That(await _storedNamesAsync()).IsEqualTo((BEFORE, BEFORE));
  }

  [Test]
  public async Task AScheduleWithNoPinnedId_FiresUnderTheStoredNameAsync() {
    await RegisterAsTheEarlierReleaseAsync(Hourly(_key) with { EventType = BEFORE });
    await MakeDueAsync(_key);

    await _the<PgScheduleClaimer>().ClaimDueSchedulesAsync(100);

    await Assert.That(await _storedNamesAsync()).IsEqualTo((BEFORE, BEFORE)).Because("it works as it did before the id was recorded");
  }

  [Test]
  public async Task TheFrameworksOwnSchedules_CarryTheirTypesPinnedIdAsync() {
    // The occurrence types the framework schedules itself, from the catalog a service gets: each must be found by its id.
    Type[] ticks = [
      typeof(ScheduledIntegritySweep), typeof(Whizbang.Core.Archival.ScheduledPrefixTruncate),
      typeof(Whizbang.Core.DataProtection.ScheduledSubjectErasure),
    ];
    var entries = new Whizbang.Core.Generated.GeneratedMessageTypeCatalog().GetAll();

    foreach (var tick in ticks) {
      await Assert.That(entries.Single(e => e.Type == tick).PinnedId).IsNotNull().Because($"{tick.Name} is a type schedules are found by");
    }
  }

  // ── helpers ──────────────────────────────────────────────────────────────────────────────

  private async Task<bool> _foundAsync() =>
    (await _the<PgScheduleManager>().FindByEventTypeAsync(_pinnedId)).Any(s => s.Key == _key);

  /// <summary>The type name of the one occurrence stored: of its outbox row and of its event.</summary>
  private async Task<(string Outbox, string Stored)> _storedNamesAsync() => (
    await ScalarAsync<string>("SELECT message_type FROM wh_outbox"), await ScalarAsync<string>("SELECT event_type FROM wh_event_store"));

  /// <summary>A service of the container as a host builds it: the catalog of the release that renamed the type is in it.</summary>
  private TService _the<TService>() => ActivatorUtilities.CreateInstance<TService>(new ServiceCollection()
    .AddSingleton(Options.Create(new WhizbangNotificationOptions { DirectConnectionString = ConnectionString }))
    .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
    .AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(_instance, "schedule-svc", "schedule-host", processId: 1))
    .AddSingleton(Options.Create(new ClaimWorkerOptions()))
    .AddSingleton(Options.Create(new TemporalOptions()))
    .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
    .AddSingleton<IMessageTypeCatalog>(new AfterTheRename())
    .BuildServiceProvider());

  private sealed class AfterTheRename : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [
      new(typeof(RenamedReminderDue), TypeNameFormatter.FormatClrTypeName(typeof(RenamedReminderDue)), "event", _pinnedId.ToString()) {
        FormerNames = [BEFORE],
      },
    ];
  }
}
