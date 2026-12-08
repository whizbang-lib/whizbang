// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Core.Tests.Startup;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The maintainer runs the safety sweep (#2958) on every tick, ahead of the sweep's idle gate, with the maintenance
/// interval as the grace: a lease a release missed matters most while the service is busy, which is exactly when the
/// gated sweep waits. Only the maintainer sweeps (fleet-wide work on shared rows). Best-effort: a failed sweep is logged
/// and the tick goes on; cancellation propagates.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#the-safety-sweep</docs>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
[NotInParallel("WhizbangBackgroundServiceTests")]
public class MaintenanceWorkerLapsedLeaseSweepTests {
  private sealed class SweepCoordinator(ServiceBacklog? backlog, Exception? sweepThrows = null, int released = 0) : IWorkCoordinator {
    public List<TimeSpan> Sweeps { get; } = [];
    public int MaintenanceCount { get; private set; }

    public Task<int> ReleaseLapsedLeasesAsync(TimeSpan grace, CancellationToken cancellationToken = default) {
      Sweeps.Add(grace);
      return sweepThrows is null ? Task.FromResult(released) : Task.FromException<int>(sweepThrows);
    }

    public ValueTask<ServiceBacklog?> CountServiceBacklogAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(backlog);

    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default) {
      MaintenanceCount++;
      return Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);
    }

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class ListLogger : ILogger<MaintenanceWorker> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  private static MaintenanceWorker _build(
      SweepCoordinator coordinator, ILogger<MaintenanceWorker>? logger = null, DutyHolderWorker? holder = null, int intervalMinutes = 7) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    if (holder is not null) {
      services.AddSingleton(holder);
    }
    var sp = services.BuildServiceProvider();
    return new MaintenanceWorker(
      sp.GetRequiredService<IServiceScopeFactory>(), Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = intervalMinutes }),
      logger ?? NullLogger<MaintenanceWorker>.Instance, metrics: null,
      housekeeping: new HousekeepingCoordinator(new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero }));
  }

  [Test]
  public async Task EveryTick_TheMaintainerSweeps_WithTheIntervalAsTheGrace_EvenWhenTheSweepIsDeferredAsync() {
    var busy = new SweepCoordinator(new ServiceBacklog { UnprocessedInboxRows = 5_000, ActiveLeasedRows = 300 });
    var worker = _build(busy, intervalMinutes: 7);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);
    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(busy.MaintenanceCount).IsEqualTo(0).Because("the service is draining, so the gated sweep waits");
    await Assert.That(busy.Sweeps).IsEquivalentTo([TimeSpan.FromMinutes(7), TimeSpan.FromMinutes(7)])
      .Because("a lapsed lease matters most while the service is busy, so the safety sweep runs ahead of the idle gate");
  }

  [Test]
  public async Task AnInstanceWithoutTheMaintainersTurn_DoesNotSweepAsync() {
    var coordinator = new SweepCoordinator(new ServiceBacklog());
    var worker = _build(coordinator, holder: await MaintainerDutyHolders.ElectedAsync(grants: false));

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Sweeps).IsEmpty().Because("the sweep is fleet-wide work on shared rows: the maintainer's alone");
  }

  [Test]
  public async Task ASweepThatReleasedRows_SaysHowManyAsync() {
    var coordinator = new SweepCoordinator(new ServiceBacklog(), released: 3);
    var logger = new ListLogger();
    var worker = _build(coordinator, logger);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Information && e.Message.Contains("released 3", StringComparison.Ordinal)))
      .IsTrue().Because("a lease a release missed is a fact worth seeing");
  }

  [Test]
  public async Task AFailedSweep_IsLogged_AndTheCycleRunsOnAsync() {
    var coordinator = new SweepCoordinator(new ServiceBacklog(), new InvalidOperationException("connection refused"));
    var logger = new ListLogger();
    var worker = _build(coordinator, logger);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.MaintenanceCount).IsEqualTo(1).Because("a failed sweep is retried on the next tick; it is no reason to lose this one");
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("lapsed", StringComparison.Ordinal)))
      .IsTrue().Because("the warning says which step failed");
  }

  [Test]
  public async Task Cancellation_Propagates_FromTheSweepAsync() {
    var coordinator = new SweepCoordinator(new ServiceBacklog(), new OperationCanceledException());
    var worker = _build(coordinator);

    await Assert.That(async () => await worker.RunMaintenanceOnceAsync(CancellationToken.None)).Throws<OperationCanceledException>();
  }
}
