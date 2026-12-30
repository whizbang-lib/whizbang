// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// 1610 to 1614 can be reversed (#3282): their reverse scripts, run newest first, drop what they added and put back
/// functions the release before them registers, fires, triggers and sweeps schedules with.
/// </summary>
/// <docs>operations/infrastructure/migrations#how-a-migration-is-reversed</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1610_ARegisteredScheduleIsLeftAloneWhenItsDefinitionIsUnchanged.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1611_AScheduleCanSkipAFireWhileItsLastOneIsPending.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1612_AScheduleKeepsItsRunsForItsOwnTime.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1613_AScheduledEventHonorsItsEphemeralMode.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1614_AnOccurrenceFiresUnderItsTypesCurrentName.down.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ScheduleMigrationsReversalTests : ScheduleEngineTestBase {
  private static readonly string[] _newestFirst = [
    "1614_AnOccurrenceFiresUnderItsTypesCurrentName",
    "1613_AScheduledEventHonorsItsEphemeralMode",
    "1612_AScheduleKeepsItsRunsForItsOwnTime",
    "1611_AScheduleCanSkipAFireWhileItsLastOneIsPending",
    "1610_ARegisteredScheduleIsLeftAloneWhenItsDefinitionIsUnchanged",
  ];

  [Test]
  public async Task Reversed_TheReleaseBefore_RegistersFiresTriggersAndSweeps_OnTheSchemaItKnowsAsync() {
    var instance = NewId();
    var key = "reversal-" + NewId().ToString("N");
    await ManagerOf(instance).CreateAsync(Hourly(key) with { SkipWhilePending = true, RunRetention = TimeSpan.FromDays(60) });

    foreach (var script in _newestFirst) {
      await using var resource = typeof(PostgresMigrationProvider).Assembly.GetManifestResourceStream(
        $"Whizbang.Data.Postgres.MigrationReversals.{script}.down.sql") ?? throw new InvalidOperationException($"{script} ships its reverse");
      using var reader = new StreamReader(resource);
      await ExecuteAsync(MigrationConstants.Apply((await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal)));
    }

    await Assert.That(await ScalarAsync<long>("""
      SELECT count(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'wh_schedules' AND column_name IN
        ('start_at', 'skip_while_pending', 'run_retention_ms', 'event_flags', 'ephemeral_ttl_seconds', 'event_type_pinned_id', 'last_occurrence_id')
      """)).IsEqualTo(0L);
    await RegisterAsTheEarlierReleaseAsync(Hourly(key));
    await MakeDueAsync(key);
    await Assert.That(await ClaimAsync(instance)).IsEqualTo(1L);
    var schedule = await ReadAsync(key);
    await Assert.That(await ScalarAsync<bool>(
      "SELECT o_triggered FROM wh_trigger_schedule_now(@id, @instance, NOW() + INTERVAL '5 minutes', 10000)",
      ("id", schedule.Id), (nameof(instance), instance))).IsTrue();
    await ExecuteAsync("SELECT count(*) FROM perform_maintenance()");
    await Assert.That(await ScalarAsync<long>("SELECT count(*) FROM wh_outbox WHERE message_type = 'ScheduleEngineTick'")).IsEqualTo(2L);
  }
}
