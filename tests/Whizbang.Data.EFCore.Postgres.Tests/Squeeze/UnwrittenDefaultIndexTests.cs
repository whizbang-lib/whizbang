// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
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

  private async Task _runAsync(Func<SqueezeScenarios.Host, Task> scenario) {
    var logger = new CapturingLogger();
    await using var context = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions(), logger) {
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
