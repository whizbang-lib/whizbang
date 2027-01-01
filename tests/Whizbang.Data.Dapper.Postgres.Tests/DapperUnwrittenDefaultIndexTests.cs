// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Core;
using Whizbang.Core.Serialization;
using Whizbang.Data.Postgres.Tests.Shared;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The Dapper coordinator never lets pg_squeeze leave blank index entries, and repairs those an earlier squeeze left
/// (#3442). The scenarios, and why a stand-in for pg_squeeze shows the same damage, are in <see cref="SqueezeScenarios"/>.
/// </summary>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/UnwrittenDefaultIndexes.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.TableMaintenance.cs</code-under-test>
[Category("Integration")]
public class DapperUnwrittenDefaultIndexTests : PostgresTestBase {
  private sealed class CapturingLogger : ILogger<DapperWorkCoordinator> {
    public List<string> Messages { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Messages.Add(formatter(state, exception));
  }

  private static SqueezeScenarios.Host _host(string connectionString) {
    var logger = new CapturingLogger();
    return new SqueezeScenarios.Host(connectionString,
      new DapperWorkCoordinator(connectionString, JsonContextRegistry.CreateCombinedOptions(), logger) {
        SqueezePrerequisitesUnmet = (_, _) => null,
      }, logger.Messages);
  }

  private Task _runAsync(Func<SqueezeScenarios.Host, Task> scenario) => scenario(_host(ConnectionString));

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
    await _runAsync(host => SqueezeScenarios.ATableTheRoleDoesNotOwn_IsReportedAndLeftAsync(host, _host));
  }
}
