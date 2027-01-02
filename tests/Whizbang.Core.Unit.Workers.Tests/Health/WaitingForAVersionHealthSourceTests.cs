// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Health;

/// <summary>
/// #3375: messages that wait for a version this service doesn't have are said in its health, and are a warning only once they
/// have waited longer than a service deployed after its senders should take.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Health/WaitingForAVersionHealthSource.cs</code-under-test>
[Category("Core")]
[Category("Health")]
public class WaitingForAVersionHealthSourceTests {
  private static readonly DateTimeOffset _now = new(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);

  private static async Task<ComponentHealth> _reportAsync(MessagesWaitingForAVersion? waiting, int? warningMinutes = null) {
    var options = new DeadLetterRecoveryOptions();
    options.WaitingForAVersionWarningMinutes = warningMinutes ?? options.WaitingForAVersionWarningMinutes;
    var source = new WaitingForAVersionHealthSource(new WaitingForAVersionState { Waiting = waiting }, Options.Create(options), new FakeTimeProvider(_now));
    await Assert.That(source.Component).IsEqualTo("message-versions");
    return await source.ReportAsync(CancellationToken.None);
  }

  [Test]
  public async Task NothingWaiting_IsOperational_AndSaysNothingAsync() =>
    await Assert.That(await _reportAsync(null)).IsEqualTo(new ComponentHealth(ComponentState.Operational));

  [Test]
  [Arguments(1_439, null, ComponentState.Operational)]
  [Arguments(1_440, null, ComponentState.Degraded)]
  [Arguments(29, 30, ComponentState.Operational)]
  [Arguments(30, 30, ComponentState.Degraded)]
  [Arguments(1_000_000, 0, ComponentState.Operational)]
  public async Task AWait_IsSaid_AndIsAWarningOnceItIsLongAsync(int waitedMinutes, int? warningMinutes, ComponentState state) {
    var oldest = _now.AddMinutes(-waitedMinutes);

    var health = await _reportAsync(new(3, oldest, "Shop.Orders.OrderPlaced, Shop.Contracts"), warningMinutes);

    await Assert.That(health).IsEqualTo(new ComponentHealth(state,
      "3 message(s) wait for a version this service doesn't have, the oldest (Shop.Orders.OrderPlaced, Shop.Contracts) since "
      + $"{oldest.UtcDateTime:u}. They are handled when a build of this service that has the version starts"));
  }

  /// <summary>
  /// Given no clock, it reads the system's. Whatever that says, it is past 1970 and before the last instant there is, so both
  /// answers are the same on every run.
  /// </summary>
  [Test]
  public async Task WithoutAClockOfItsOwn_ItReadsTheSystemsAsync() {
    var options = Options.Create(new DeadLetterRecoveryOptions { WaitingForAVersionWarningMinutes = 1 });
    ValueTask<ComponentHealth> reportAsync(DateTimeOffset oldest) => new WaitingForAVersionHealthSource(
      new WaitingForAVersionState { Waiting = new(1, oldest, "Shop.Orders.OrderPlaced, Shop.Contracts") }, options).ReportAsync(CancellationToken.None);

    await Assert.That((await reportAsync(DateTimeOffset.UnixEpoch)).State).IsEqualTo(ComponentState.Degraded);
    await Assert.That((await reportAsync(DateTimeOffset.MaxValue)).State).IsEqualTo(ComponentState.Operational)
      .Because("nothing has waited since a time that is yet to come");
  }

  [Test]
  public async Task TheWorkerPipeline_ReportsWhatTheRecoveryWorkerFindsAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();
    var source = provider.GetServices<IWhizbangHealthSource>().OfType<WaitingForAVersionHealthSource>().Single();

    provider.GetRequiredService<WaitingForAVersionState>().Waiting = new(1, DateTimeOffset.UnixEpoch, "Shop.Orders.OrderPlaced, Shop.Contracts");

    await Assert.That((await source.ReportAsync(CancellationToken.None)).State).IsEqualTo(ComponentState.Degraded);
  }
}
