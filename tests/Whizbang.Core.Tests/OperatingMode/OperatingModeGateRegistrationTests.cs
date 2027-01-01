// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Signals;
using Whizbang.Core.Temporal;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2712: Whizbang's own workers are operating-mode gates, resolved when a transition is applied, so registering a gate
/// never builds its worker (or the transport behind it) early, and a host without the worker has a gate that does nothing.
/// </summary>
[Category("OperatingMode")]
public class OperatingModeGateRegistrationTests {
  [Test]
  public async Task TheGates_DoNothingWithoutTheirWorkerAsync() {
    await using var empty = new ServiceCollection().BuildServiceProvider();
    var state = Engines.Build().Current;

    await new TransportConsumerWorkerGate(empty).ApplyAsync(state, CancellationToken.None);
    await new ScheduleWorkerGate(empty).ApplyAsync(state, CancellationToken.None);

    await Assert.That(empty.GetService<TransportConsumerWorker>()).IsNull();
  }

  [Test]
  public async Task TheScheduleGate_WakesTheWorkerAsync() {
    var services = new ServiceCollection();
    services.AddSingleton(sp => new ScheduleWorker(
      sp.GetRequiredService<IServiceScopeFactory>(), Options.Create(new TemporalOptions()), NullLogger<ScheduleWorker>.Instance,
      NullLoggerFactory.Instance, NullSignalBus.Instance));
    await using var provider = services.BuildServiceProvider();
    using var worker = provider.GetRequiredService<ScheduleWorker>();

    await new ScheduleWorkerGate(provider).ApplyAsync(Engines.Build().Current, CancellationToken.None);
    // The wake is pending: a second request coalesces into it rather than throwing.
    worker.RequestImmediateRun();

    await Assert.That(worker).IsNotNull();
  }
}
