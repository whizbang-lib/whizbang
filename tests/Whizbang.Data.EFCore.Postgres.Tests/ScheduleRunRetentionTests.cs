// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3282: a schedule can keep its run history for a time of its own. The maintenance sweep of <c>wh_schedule_runs</c> uses
/// it in place of the service's window (<c>schedule_run_retention_days</c>, 30), and still never removes a schedule's
/// newest run.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#how-long-runs-are-kept</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1612_AScheduleKeepsItsRunsForItsOwnTime.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ScheduleRunRetentionTests : ScheduleEngineTestBase {
  private readonly string _key = "retention-" + NewId().ToString("N");
  private readonly Guid _instance = NewId();

  [Test]
  [Arguments(null, new[] { 1, 20 })]
  [Arguments(60, new[] { 1, 20, 40 })]
  [Arguments(7, new[] { 1 })]
  public async Task TheSweep_KeepsAScheduleRunsForItsOwnTime_OrTheServicesWhenItNamesNoneAsync(int? days, int[] kept) {
    await ManagerOf(_instance).CreateAsync(Hourly(_key) with { RunRetention = days is { } d ? TimeSpan.FromDays(d) : null });
    foreach (var age in (int[])[1, 20, 40, 90]) {
      await _runAsync(age);
    }

    await _sweepAsync();

    await Assert.That(await _agesAsync()).IsEquivalentTo(kept);
  }

  [Test]
  public async Task TheSweep_NeverRemovesTheNewestRun_HoweverShortTheTimeAsync() {
    await ManagerOf(_instance).CreateAsync(Hourly(_key) with { RunRetention = TimeSpan.FromHours(1) });
    await _runAsync(50);
    await _runAsync(45);

    await _sweepAsync();

    await Assert.That(await _agesAsync()).IsEquivalentTo([45]).Because("a dormant schedule keeps its last outcome");
  }

  [Test]
  public async Task RunsOfAScheduleThatIsNoLongerStored_AreKeptForTheServicesTimeAsync() {
    await ManagerOf(_instance).CreateAsync(Hourly(_key) with { RunRetention = TimeSpan.FromDays(365) });
    var schedule = (await ReadAsync(_key)).Id;
    await _runAsync(40);
    await _runAsync(1);
    await ExecuteAsync("DELETE FROM wh_schedules WHERE schedule_id = @schedule", (nameof(schedule), schedule));

    await _sweepAsync();

    await Assert.That(await ScalarAsync<long>("SELECT count(*) FROM wh_schedule_runs WHERE schedule_id = @schedule", (nameof(schedule), schedule)))
      .IsEqualTo(1L);
  }

  [Test]
  public async Task ANewRegistration_ChangesTheRetention_WithoutMovingTheNextFire_AndTheEarlierReleasesLeavesItAsync() {
    var stream = NewId();
    var definition = Hourly(_key, stream) with { RunRetention = TimeSpan.FromDays(60) };
    await ManagerOf(_instance).CreateAsync(definition);
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() + INTERVAL '5 minutes' WHERE schedule_key = @key", ("key", _key));
    var before = await ReadAsync(_key);

    await RegisterAsTheEarlierReleaseAsync(definition);
    await Assert.That(await _retentionDaysAsync()).IsEqualTo(60).Because("that release does not know the setting");

    await ManagerOf(_instance).CreateAsync(definition with { RunRetention = TimeSpan.FromDays(90) });
    await Assert.That(await _retentionDaysAsync()).IsEqualTo(90);
    await ManagerOf(_instance).CreateAsync(definition with { RunRetention = null });
    await Assert.That(await _retentionDaysAsync()).IsEqualTo(-1).Because("a definition that names none goes back to the service's");
    await Assert.That((await ReadAsync(_key)).NextFireAt).IsEqualTo(before.NextFireAt);
  }

  [Test]
  public async Task AnUpdate_SetsTheRetention_AndLeavesItAloneWhenNotNamedAsync() {
    var handle = await ManagerOf(_instance).CreateAsync(Hourly(_key));
    var update = new ScheduleUpdate { Kind = RecurrenceKind.Interval, Interval = TimeSpan.FromHours(1) };

    await ManagerOf(_instance).UpdateAsync(handle.ScheduleId, update with { RunRetention = TimeSpan.FromDays(3) });
    await Assert.That(await _retentionDaysAsync()).IsEqualTo(3);
    await ManagerOf(_instance).UpdateAsync(handle.ScheduleId, update);
    await Assert.That(await _retentionDaysAsync()).IsEqualTo(3);
  }

  [Test]
  [Arguments(0)]
  [Arguments(-1)]
  public async Task ARetentionThatIsNotPositive_IsRefusedAsync(int days) {
    var retention = TimeSpan.FromDays(days);

    await Assert.That(async () => await ManagerOf(_instance).CreateAsync(Hourly(_key) with { RunRetention = retention }))
      .Throws<ArgumentException>().WithMessageContaining("ScheduleDefinition.RunRetention");
    await Assert.That(async () => await ManagerOf(_instance).UpdateAsync(NewId(), new ScheduleUpdate { RunRetention = retention }))
      .Throws<ArgumentException>().WithMessageContaining("ScheduleUpdate.RunRetention");
  }

  private Task _runAsync(int ageDays) => ExecuteAsync("""
    INSERT INTO wh_schedule_runs (schedule_id, occurrence_id, fired_at, status)
    SELECT schedule_id, gen_random_uuid(), NOW() - make_interval(days => @ageDays), 0 FROM wh_schedules WHERE schedule_key = @key
    """, (nameof(ageDays), ageDays), ("key", _key));

  private Task _sweepAsync() => ExecuteAsync("SELECT count(*) FROM perform_maintenance()");

  private Task<int[]> _agesAsync() => ScalarAsync<int[]>("""
    SELECT COALESCE(array_agg(EXTRACT(DAY FROM NOW() - r.fired_at)::int), '{}')
    FROM wh_schedule_runs r JOIN wh_schedules s USING (schedule_id) WHERE s.schedule_key = @key
    """, ("key", _key));

  /// <summary>The stored retention in days, -1 when the schedule names none.</summary>
  private Task<int> _retentionDaysAsync() => ScalarAsync<int>(
    "SELECT COALESCE(run_retention_ms / 86400000, -1)::int FROM wh_schedules WHERE schedule_key = @key", ("key", _key));
}
