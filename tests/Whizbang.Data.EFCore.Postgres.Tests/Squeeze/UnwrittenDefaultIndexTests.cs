// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Core;
using Whizbang.Core.Serialization;
using Whizbang.Data.Postgres.Tests.Shared;

namespace Whizbang.Data.EFCore.Postgres.Tests.Squeeze;

/// <summary>
/// The EF Core coordinator never lets pg_squeeze leave blank index entries, and repairs those an earlier squeeze left
/// (#3442). The scenarios, and why a stand-in for pg_squeeze shows the same damage, are in <see cref="SqueezeScenarios"/>.
/// </summary>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/UnwrittenDefaultIndexes.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class UnwrittenDefaultIndexTests : EFCoreTestBase {
  private sealed class CapturingLogger : ILogger<EFCoreWorkCoordinator<WorkCoordinationDbContext>> {
    public List<string> Messages { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Messages.Add(formatter(state, exception));
  }

  private static SqueezeScenarios.Host _host(WorkCoordinationDbContext context, string connectionString) {
    var logger = new CapturingLogger();
    return new SqueezeScenarios.Host(connectionString,
      new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions(), logger) {
        SqueezePrerequisitesUnmet = (_, _) => null,
      }, logger.Messages);
  }

  private async Task _runAsync(Func<SqueezeScenarios.Host, Task> scenario) {
    await using var context = CreateDbContext();
    await scenario(_host(context, ConnectionString));
  }

  [Test]
  public Task ATableWithAnUnwrittenDefault_StaysSoundThroughEverySqueezeAsync() =>
    _runAsync(SqueezeScenarios.ATableWithAnUnwrittenDefault_StaysSoundThroughEverySqueezeAsync);

  [Test]
  public Task ATableWithEveryValueWritten_IsSqueezedAsItIsAsync() =>
    _runAsync(SqueezeScenarios.ATableWithEveryValueWritten_IsSqueezedAsItIsAsync);

  [Test]
  public Task ATableWhoseLockIsNotHad_IsLeftForALaterCycleAsync() =>
    _runAsync(SqueezeScenarios.ATableWhoseLockIsNotHad_IsLeftForALaterCycleAsync);

  [Test]
  public Task ASqueezeThatStillDamagesAnIndex_IsRepaired_AndNotRepeatedAsync() =>
    _runAsync(SqueezeScenarios.ASqueezeThatStillDamagesAnIndex_IsRepaired_AndNotRepeatedAsync);

  [Test]
  public Task ASqueezeThatDidNotRun_KeepsTheRequest_AndVouchesForNoIndexAsync() =>
    _runAsync(SqueezeScenarios.ASqueezeThatDidNotRun_KeepsTheRequest_AndVouchesForNoIndexAsync);

  [Test]
  public Task TheGuard_AddsOneColumnOnce_HoweverOftenTheTableIsSqueezedAsync() =>
    _runAsync(SqueezeScenarios.TheGuard_AddsOneColumnOnce_HoweverOftenTheTableIsSqueezedAsync);

  [Test]
  public Task AServerThatRefusesThePlugin_IsReportedWithWhatToSetAsync() =>
    _runAsync(SqueezeScenarios.AServerThatRefusesThePlugin_IsReportedWithWhatToSetAsync);

  [Test]
  public Task RowsOfOneStreamUnderDifferentKeys_AreNotDuplicatesAsync() =>
    _runAsync(SqueezeScenarios.RowsOfOneStreamUnderDifferentKeys_AreNotDuplicatesAsync);

  [Test]
  public Task RowsUnderOneKey_AreReadFromTheTable_WhateverPlanTheSessionPrefersAsync() =>
    _runAsync(SqueezeScenarios.RowsUnderOneKey_AreReadFromTheTable_WhateverPlanTheSessionPrefersAsync);

  [Test]
  public Task ASqueezeThatDamagesAnIndex_WithARowStoredTwice_LeavesTheRepairToTheCycleAsync() =>
    _runAsync(SqueezeScenarios.ASqueezeThatDamagesAnIndex_WithARowStoredTwice_LeavesTheRepairToTheCycleAsync);

  [Test]
  public Task DamagedIndexes_AreFound_AndASoundOneIsReadOnceAsync() =>
    _runAsync(SqueezeScenarios.DamagedIndexes_AreFound_AndASoundOneIsReadOnceAsync);

  [Test]
  public Task AnIndexThePlannerPassesOver_IsNotTakenAsSoundAsync() =>
    _runAsync(SqueezeScenarios.AnIndexThePlannerPassesOver_IsNotTakenAsSoundAsync);

  [Test]
  public Task ADamagedIndex_IsRebuilt_AndIsNoLongerReportedAsync() =>
    _runAsync(SqueezeScenarios.ADamagedIndex_IsRebuilt_AndIsNoLongerReportedAsync);

  [Test]
  public Task RowsUnderOneKey_AreListed_AndTheRowWrittenLastIsLeftAsync() =>
    _runAsync(SqueezeScenarios.RowsUnderOneKey_AreListed_AndTheRowWrittenLastIsLeftAsync);

  [Test]
  public Task RowsOfDifferentRecordsUnderOneKey_AreNeverRemovedAsync() =>
    _runAsync(SqueezeScenarios.RowsOfDifferentRecordsUnderOneKey_AreNeverRemovedAsync);

  [Test]
  public Task ARebuildRefusedForARowStoredTwice_LeavesNoCopyBehindAsync() =>
    _runAsync(SqueezeScenarios.ARebuildRefusedForARowStoredTwice_LeavesNoCopyBehindAsync);

  [Test]
  public Task ARebuildBehindAnOpenTransaction_GivesUp_AndTheNextOneCleansUpAsync() =>
    _runAsync(SqueezeScenarios.ARebuildBehindAnOpenTransaction_GivesUp_AndTheNextOneCleansUpAsync);

  [Test]
  public async Task ATableTheRoleDoesNotOwn_IsReportedAndLeftAsync() {
    await _runAsync(host => SqueezeScenarios.ATableTheRoleDoesNotOwn_IsReportedAndLeftAsync(host, connectionString => _host(
      new WorkCoordinationDbContext(new DbContextOptionsBuilder<WorkCoordinationDbContext>().UseNpgsql(connectionString)
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning)).Options), connectionString)));
  }

  /// <summary>
  /// With a schema-initialization connection configured, the indexes are read and rebuilt on it: the application's own role
  /// here may do neither.
  /// </summary>
  [Test]
  public async Task WithASchemaInitConnection_TheRepairRunsOnItAsync() {
    await using var admin = new NpgsqlConnection(ConnectionString);
    await admin.OpenAsync();
    var role = "app_" + Guid.NewGuid().ToString("N");
    var secret = Guid.NewGuid().ToString("N");
    await using (var create = new NpgsqlCommand($"CREATE ROLE {role} LOGIN PASSWORD '{secret}'", admin)) {
      await create.ExecuteNonQueryAsync();
    }
    var application = new NpgsqlConnectionStringBuilder(ConnectionString) { Username = role, Password = secret }.ConnectionString;
    var services = new ServiceCollection();
    services.AddKeyedSingleton<SchemaInitConnection>(typeof(WorkCoordinationDbContext), new SchemaInitConnection(ConnectionString));
    await using var provider = services.BuildServiceProvider();
    await using var context = new WorkCoordinationDbContext(new DbContextOptionsBuilder<WorkCoordinationDbContext>()
      .UseNpgsql(application)
      .UseApplicationServiceProvider(provider)
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

    await SqueezeScenarios.ADamagedIndex_IsRebuilt_AndIsNoLongerReportedAsync(_host(context, ConnectionString));
  }
}
