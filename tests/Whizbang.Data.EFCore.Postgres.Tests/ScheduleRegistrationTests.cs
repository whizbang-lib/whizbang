// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3282: what a registration under an existing key does. Every instance registers its schedules at every start, so a
/// recurring schedule whose definition is unchanged is left as it is (its next fire included), a changed one takes effect,
/// and a paused one stays paused either way. A one-shot keeps the contract saga deadlines and scheduled erasures rely on:
/// registering it again re-arms it at the time given.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#registering-a-schedule-again</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1610_ARegisteredScheduleIsLeftAloneWhenItsDefinitionIsUnchanged.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgScheduleManager.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ScheduleRegistrationTests : ScheduleEngineTestBase {
  private readonly string _key = "registration-" + NewId().ToString("N");

  [Test]
  public async Task AnUnchangedRecurringSchedule_KeepsItsNextFire_AndIsNotWrittenAsync() {
    var definition = Hourly(_key);
    var first = await ManagerOf(NewId()).CreateAsync(definition);
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() + INTERVAL '5 minutes' WHERE schedule_key = @key", ("key", _key));
    var before = await ReadAsync(_key);

    var again = await ManagerOf(NewId()).CreateAsync(definition);

    var after = await ReadAsync(_key);
    await Assert.That(after).IsEqualTo(before)
      .Because("a restart registers the same definition: the row, its version and its next fire stay as they were");
    await Assert.That(again.ScheduleId).IsEqualTo(first.ScheduleId);
    await Assert.That(again.WasCreated).IsFalse();
    await Assert.That(again.NextFireAt).IsEqualTo(before.NextFireAt).Because("the handle answers the fire that will happen");
  }

  [Test]
  public async Task AnUnchangedCronSchedule_WithAFixedStart_KeepsItsNextFireAsync() {
    var definition = Hourly(_key) with {
      Kind = RecurrenceKind.Cron,
      Interval = null,
      Cron = "0 9 * * *",
      StartAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
    };
    await ManagerOf(NewId()).CreateAsync(definition);
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() + INTERVAL '5 minutes' WHERE schedule_key = @key", ("key", _key));
    var before = await ReadAsync(_key);

    await ManagerOf(NewId()).CreateAsync(definition with { TimeZone = "UTC" });

    await Assert.That((await ReadAsync(_key)).NextFireAt).IsEqualTo(before.NextFireAt)
      .Because("the start is part of the definition and is unchanged, and no time zone means UTC");
  }

  [Test]
  public async Task InstancesRegisteringInTurn_EachUnderItsOwnPrincipal_NeverMoveTheNextFireAsync() {
    // Every instance runs as itself, so the principal differs each time: it is taken, but it is no reason to move a fire.
    var stream = NewId();
    await ManagerOf(NewId()).CreateAsync(Hourly(_key, stream));
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() + INTERVAL '5 minutes' WHERE schedule_key = @key", ("key", _key));
    var before = await ReadAsync(_key);

    var principal = Guid.Empty;
    for (var instance = 0; instance < 3; instance++) {
      principal = NewId();
      await ManagerOf(NewId()).CreateAsync(Hourly(_key, stream, principal));
    }

    var after = await ReadAsync(_key);
    await Assert.That(after.NextFireAt).IsEqualTo(before.NextFireAt)
      .Because("instances restarting less than an interval apart must not keep pushing the next fire back");
    await Assert.That(after.Authority).IsEqualTo(principal).Because("a changed principal takes effect on the next fire");
  }

  [Test]
  public async Task AChangedPayload_TakesEffect_WithoutMovingTheNextFireAsync() {
    var definition = Hourly(_key);
    await ManagerOf(NewId()).CreateAsync(definition);
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() + INTERVAL '5 minutes' WHERE schedule_key = @key", ("key", _key));
    var before = await ReadAsync(_key);

    await ManagerOf(NewId()).CreateAsync(definition with { EventDataJson = """{"v": 2}""" });

    var after = await ReadAsync(_key);
    await Assert.That(after.EventData).IsEqualTo("""{"v": 2}""");
    await Assert.That(after.Version).IsEqualTo(before.Version + 1);
    await Assert.That(after.NextFireAt).IsEqualTo(before.NextFireAt).Because("when it fires did not change");
  }

  [Test]
  public async Task AChangedInterval_IsRecomputedFromNowAsync() {
    var definition = Hourly(_key);
    await ManagerOf(NewId()).CreateAsync(definition);

    var changed = await ManagerOf(NewId()).CreateAsync(definition with { Interval = TimeSpan.FromHours(3) });

    var secondsOut = await ScalarAsync<double>(
      "SELECT EXTRACT(EPOCH FROM next_fire_at - NOW())::float8 FROM wh_schedules WHERE schedule_key = @key", ("key", _key));
    await Assert.That(secondsOut).IsGreaterThan(2 * 3600d).Because("the new interval counts from the registration");
    await Assert.That(changed.NextFireAt).IsEqualTo((await ReadAsync(_key)).NextFireAt);
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task APausedSchedule_StaysPaused_AndAChangedDefinitionIsStillTakenAsync(bool changed) {
    var manager = ManagerOf(NewId());
    var definition = Hourly(_key) with { Kind = RecurrenceKind.Cron, Interval = null, Cron = "0 9 * * *" };
    var handle = await manager.CreateAsync(definition);
    await Assert.That(await manager.PauseAsync(handle.ScheduleId)).IsTrue();

    await ManagerOf(NewId()).CreateAsync(changed ? definition with { Cron = "30 14 * * *" } : definition);

    var after = await ReadAsync(_key);
    await Assert.That(after.Status).IsEqualTo(PAUSED).Because("only a resume ends a pause, never a restart");
    await Assert.That(after.Cron).IsEqualTo(changed ? "30 14 * * *" : "0 9 * * *");
    await Assert.That(after.NextFireAt.UtcDateTime.Hour).IsEqualTo(changed ? 14 : 9).Because("resumed, it fires on the definition in force");
  }

  [Test]
  public async Task APausedOneShot_StaysPaused_AndTakesItsNewTimeAsync() {
    var manager = ManagerOf(NewId());
    var definition = Hourly(_key) with { Kind = RecurrenceKind.OneShot, Interval = null, StartAt = _future(1) };
    var handle = await manager.CreateAsync(definition);
    await manager.PauseAsync(handle.ScheduleId);

    await manager.CreateAsync(definition with { StartAt = _future(2) });

    var after = await ReadAsync(_key);
    await Assert.That(after.Status).IsEqualTo(PAUSED);
    await Assert.That(after.NextFireAt).IsEqualTo(_future(2));
  }

  [Test]
  public async Task ACanceledRecurringSchedule_RegisteredAgainUnchanged_IsActive_AndStartsAfreshAsync() {
    // What turning a framework check off and on again does: the cancel is the application's own, so registering undoes it.
    var manager = ManagerOf(NewId());
    var definition = Hourly(_key);
    await manager.CreateAsync(definition);
    await MakeDueAsync(_key, "3 days");
    await manager.CancelByKeyAsync(_key);

    await manager.CreateAsync(definition);

    await Assert.That((await ReadAsync(_key)).Status).IsEqualTo(ACTIVE);
    await Assert.That(await ScalarAsync<bool>("SELECT next_fire_at > NOW() FROM wh_schedules WHERE schedule_key = @key", ("key", _key))).IsTrue()
      .Because("the fires it missed while canceled are not owed");
  }

  [Test]
  public async Task ACompletedRecurringSchedule_StaysCompletedUnchanged_AndIsReopenedByAChangedBoundAsync() {
    var instance = NewId();
    var definition = Hourly(_key) with { MaxOccurrences = 1 };
    await ManagerOf(instance).CreateAsync(definition);
    await MakeDueAsync(_key);
    await Assert.That(await ClaimAsync(instance)).IsEqualTo(1L);
    await Assert.That((await ReadAsync(_key)).Status).IsEqualTo(COMPLETED);

    await ManagerOf(NewId()).CreateAsync(definition);
    await Assert.That((await ReadAsync(_key)).Status).IsEqualTo(COMPLETED)
      .Because("a restart must not fire a schedule once more past its bound");

    await ManagerOf(NewId()).CreateAsync(definition with { MaxOccurrences = 5 });
    await Assert.That((await ReadAsync(_key)).Status).IsEqualTo(ACTIVE);
    await Assert.That(await ScalarAsync<bool>("SELECT next_fire_at > NOW() FROM wh_schedules WHERE schedule_key = @key", ("key", _key))).IsTrue();
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task ASagaDeadline_SetAgainAfterItFiredOrWasCanceled_IsArmedAtTheNewTimeAsync(bool fired) {
    var instance = NewId();
    var deadlines = new SagaDeadlineScheduler(ManagerOf(instance));
    var (saga, authority) = (NewId(), NewId());
    var key = $"saga:{saga:N}:pay";
    await deadlines.SetDeadlineAsync(saga, "pay", _future(1), "DeadlineReached", authority);
    if (fired) {
      await MakeDueAsync(key);
      await Assert.That(await ClaimAsync(instance)).IsEqualTo(1L);
      await Assert.That((await ReadAsync(key)).Status).IsEqualTo(COMPLETED);
    } else {
      await deadlines.CancelDeadlineAsync(saga, "pay");
      await Assert.That((await ReadAsync(key)).Status).IsEqualTo(CANCELED);
    }

    var handle = await deadlines.SetDeadlineAsync(saga, "pay", _future(2), "DeadlineReached", authority);

    var after = await ReadAsync(key);
    await Assert.That(after.Status).IsEqualTo(ACTIVE).Because("setting a deadline arms it, whatever became of the last one");
    await Assert.That(after.NextFireAt).IsEqualTo(_future(2));
    await Assert.That(handle.NextFireAt).IsEqualTo(_future(2));
  }

  [Test]
  public async Task ManyInstances_RegisteringANewKeyAtOnce_CreateItOnceAsync() {
    var definition = Hourly(_key);

    var handles = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ManagerOf(NewId()).CreateAsync(definition)));

    await Assert.That(handles.Count(h => h.WasCreated)).IsEqualTo(1);
    await Assert.That(handles.Select(h => h.ScheduleId).Distinct().Count()).IsEqualTo(1);
    await Assert.That(handles.Select(h => h.NextFireAt).Distinct().Count()).IsEqualTo(1);
    await Assert.That((await ReadAsync(_key)).Version).IsEqualTo(0L).Because("the seven that found it unchanged wrote nothing");
  }

  [Test]
  public async Task ADefinitionSetByAnUpdate_IsWhatTheNextRegistrationIsComparedWithAsync() {
    var manager = ManagerOf(NewId());
    var anchor = _future(1);
    var handle = await manager.CreateAsync(Hourly(_key));
    await manager.UpdateAsync(handle.ScheduleId, new ScheduleUpdate {
      Kind = RecurrenceKind.Interval,
      Interval = TimeSpan.FromHours(2),
      StartAt = anchor,
      EventDataJson = """{"v": 1}""",
    });
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() + INTERVAL '5 minutes' WHERE schedule_key = @key", ("key", _key));
    var before = await ReadAsync(_key);

    await manager.CreateAsync(Hourly(_key) with { Interval = TimeSpan.FromHours(2), StartAt = anchor });

    await Assert.That((await ReadAsync(_key)).NextFireAt).IsEqualTo(before.NextFireAt);
  }

  [Test]
  public async Task DuringARollingDeploy_TheEarlierReleasesRegistrations_FollowTheSameRulesAsync() {
    // The migration runs once and every instance calls the same function, so an instance of the release before it neither
    // pushes the fire back nor undoes a pause.
    var stream = NewId();
    var handle = await ManagerOf(NewId()).CreateAsync(Hourly(_key, stream));
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() + INTERVAL '5 minutes' WHERE schedule_key = @key", ("key", _key));
    var before = await ReadAsync(_key);

    await RegisterAsTheEarlierReleaseAsync(Hourly(_key, stream));
    await Assert.That((await ReadAsync(_key)).NextFireAt).IsEqualTo(before.NextFireAt);

    await ManagerOf(NewId()).PauseAsync(handle.ScheduleId);
    await RegisterAsTheEarlierReleaseAsync(Hourly(_key, stream));
    await Assert.That((await ReadAsync(_key)).Status).IsEqualTo(PAUSED);
  }

  [Test]
  public async Task TheIntegritySweep_RegisteredByEachInstanceInTurn_IsWrittenOnceAsync() {
    await _startSweepAsync();
    var before = await ReadAsync("wh-integrity-sweep");

    await _startSweepAsync();
    await _startSweepAsync();

    await Assert.That(await ReadAsync("wh-integrity-sweep")).IsEqualTo(before)
      .Because("the check runs as the framework, the same principal on every instance, so a restart changes nothing");
  }

  private async Task _startSweepAsync() {
    var instance = NewId();
    await using var services = new ServiceCollection()
      .AddSingleton<IScheduleManager>(ManagerOf(instance))
      .AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(instance, "schedule-svc", "schedule-host", processId: 1))
      .BuildServiceProvider();
    await new IntegritySweepScheduler(
      services, Options.Create(new StreamIntegrityOptions { FullHistoryCompare = { Enabled = true, Schedule = "0 3 * * *" } }),
      NullLogger<IntegritySweepScheduler>.Instance).StartAsync(CancellationToken.None);
  }

  private static DateTimeOffset _future(int years) => new(2100 + years, 1, 1, 0, 0, 0, TimeSpan.Zero);
}
