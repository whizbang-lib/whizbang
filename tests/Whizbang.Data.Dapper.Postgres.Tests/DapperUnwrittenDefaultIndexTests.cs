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

  private async Task _runAsync(Func<SqueezeScenarios.Host, Task> scenario) {
    var logger = new CapturingLogger();
    var coordinator = new DapperWorkCoordinator(ConnectionString, JsonContextRegistry.CreateCombinedOptions(), logger) {
      SqueezePrerequisitesUnmet = (_, _) => null,
    };
    await scenario(new SqueezeScenarios.Host(ConnectionString, coordinator, logger.Messages));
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
  public Task ASqueezeThatDamagesAnIndex_WithARowStoredTwice_LeavesTheRepairToTheCycleAsync() =>
    _runAsync(SqueezeScenarios.ASqueezeThatDamagesAnIndex_WithARowStoredTwice_LeavesTheRepairToTheCycleAsync);
}
