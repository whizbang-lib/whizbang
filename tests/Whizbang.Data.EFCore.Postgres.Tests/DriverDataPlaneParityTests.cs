// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Serialization;
using Whizbang.Data.Dapper.Postgres;
using Whizbang.Data.Postgres.Tests.Shared;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Parity guard (#3399): the messaging data plane behaves the same on both Postgres drivers. Each scenario (an outbox
/// publish that succeeds, one that fails and is retried, one dead-lettered at its attempt cap, an inbox message received
/// and dispatched, a receptor that fails, a lease renewed and then lost, two instances claiming the same streams) runs
/// on the EF Core coordinator and then on the Dapper coordinator, on one database, and what the two observed is compared
/// line by line: the streams each claim named, the rows each fetch returned with their attempts, statuses and errors,
/// and every count. The scenarios assert what must hold themselves, so two drivers that are wrong alike still fail.
/// </summary>
/// <remarks>
/// The composition side of the same guard (both drivers register the shared coordination and the Postgres notifications
/// alike) is <see cref="DriverCoordinationParityTests"/>. Design choice documented at
/// data/drivers#the-messaging-data-plane-on-dapper.
/// </remarks>
/// <docs>data/drivers#the-messaging-data-plane-on-dapper</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/ClaimWorkCall.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class DriverDataPlaneParityTests : EFCoreTestBase {
  public static IEnumerable<string> Scenarios() => MessagingDataPlaneScenarios.All.Keys;

  [Test]
  [MethodDataSource(nameof(Scenarios))]
  public async Task BothDrivers_ObserveTheSame_ThroughTheScenarioAsync(string scenario) {
    var run = MessagingDataPlaneScenarios.All[scenario];
    var json = JsonContextRegistry.CreateCombinedOptions();
    await using var first = CreateDbContext();
    await using var second = CreateDbContext();
    await using var deadLetters = CreateDbContext();

    var efCore = await _onAsync("EF Core", run, new MessagingDataPlaneScenarios.Plane(
      "plane-efcore",
      new EFCoreWorkCoordinator<WorkCoordinationDbContext>(first, json),
      new EFCoreWorkCoordinator<WorkCoordinationDbContext>(second, json),
      new EFCoreDeadLetterStore<WorkCoordinationDbContext>(deadLetters),
      ConnectionString));
    var dapper = await _onAsync("Dapper", run, new MessagingDataPlaneScenarios.Plane(
      "plane-dapper",
      new DapperWorkCoordinator(ConnectionString, json),
      new DapperWorkCoordinator(ConnectionString, json),
      new DapperDeadLetterStore(ConnectionString),
      ConnectionString));

    await Assert.That(efCore.Count).IsGreaterThan(2).Because("a positive control: the scenario observed its steps");
    await Assert.That(dapper).IsEquivalentTo(efCore, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the Dapper driver's data plane observes what the EF Core driver's does, step for step");
  }

  /// <summary>Runs the scenario on one driver, naming the driver when the scenario's own assertions fail.</summary>
  private static async Task<List<string>> _onAsync(
      string driver, Func<MessagingDataPlaneScenarios.Plane, Task<List<string>>> run, MessagingDataPlaneScenarios.Plane plane) {
    try {
      return await run(plane);
    } catch (Exception ex) {
      throw new InvalidOperationException($"The scenario failed on the {driver} driver: {ex.Message}", ex);
    }
  }
}
