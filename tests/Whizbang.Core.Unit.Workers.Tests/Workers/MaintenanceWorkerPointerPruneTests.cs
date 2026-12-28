// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Locks the tier-2 deep-maintenance wiring (E1 #13b3b): every maintenance tick also invokes the
/// coordinator's ancient-ephemeral-pointer prune. The heavy lifting (opt-in flag, monthly self-gate,
/// keep-newest-per-stream) lives in the backing SQL, so the worker calls it unconditionally each cycle —
/// it is a cheap no-op when disabled or not due. Engines without support inherit the "unsupported" default.
/// </summary>
/// <docs>fundamentals/events/ephemeral-events</docs>
public class MaintenanceWorkerPointerPruneTests {
  private sealed class FakeCoordinator : IWorkCoordinator {
    public int PruneCallCount { get; private set; }
    public EphemeralPointerPruneResult PruneResult { get; init; } = new(0, "disabled");

    public Task<EphemeralPointerPruneResult> PruneAncientEphemeralPointersAsync(CancellationToken cancellationToken = default) {
      PruneCallCount++;
      return Task.FromResult(PruneResult);
    }

    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default)
      => Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);

    // Unused IWorkCoordinator surface for this test.
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(int partitionCount, CancellationToken cancellationToken = default) => Task.FromResult(new PartitionRecomputeResult());
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private static MaintenanceWorker _buildWorker(FakeCoordinator coord) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    return new MaintenanceWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 1, StuckRowSentinelEnabled = false }),
      NullLogger<MaintenanceWorker>.Instance);
  }

  [Test]
  public async Task RunMaintenanceOnce_InvokesPointerPruneEachCycleAsync() {
    var coord = new FakeCoordinator();

    await _buildWorker(coord).RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.PruneCallCount).IsEqualTo(1)
      .Because("Every maintenance tick invokes the tier-2 pointer prune; the SQL self-gates on the opt-in flag and the monthly interval, so the call is a cheap no-op when disabled or not due.");
  }

  [Test]
  public async Task RunMaintenanceOnce_PruneThrows_DoesNotFailTheCycleAsync() {
    // A prune failure must never take down the rest of the maintenance cycle (tier-1 reap, purges).
    var coord = new ThrowingPruneCoordinator();

    await _buildWorker2(coord).RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.MaintenanceRan).IsTrue()
      .Because("The tier-2 prune is best-effort: its failure is logged, and perform_maintenance still runs.");
  }

  // #3354: a drain with more to read is called again within the cycle, for as long as the configured budget.
  [Test]
  public async Task RunMaintenanceOnce_ADrainUnderWay_GoesOnWithinTheConfiguredBudget_AndReportsWhatItRemovedAsync() {
    var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
    var more = new EphemeralPointerPruneResult(5, EphemeralPointerPruneResult.MORE_DUE);
    var coord = new EphemeralPointerPruneDrainTests.PruneCoordinator([], more, more, more) { OnCall = _ => clock.Advance(TimeSpan.FromSeconds(5)) };
    var logs = new Microsoft.Extensions.Logging.Testing.FakeLogger<MaintenanceWorker>();

    await _drainWorker(coord, logs, clock, admission: null).RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Calls).IsEqualTo(2).Because("two calls of five seconds spend the configured ten");
    await Assert.That(logs.Collector.GetSnapshot().Any(r => r.Message.Contains("pruned 10 ancient", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task RunMaintenanceOnce_AServerTooBusy_SaysTheDrainIsPutOffAsync() {
    var more = new EphemeralPointerPruneResult(0, EphemeralPointerPruneResult.MORE_DUE);
    var coord = new EphemeralPointerPruneDrainTests.PruneCoordinator([], more);
    var logs = new Microsoft.Extensions.Logging.Testing.FakeLogger<MaintenanceWorker>();

    await _drainWorker(coord, logs, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), new BusyServer()).RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Calls).IsEqualTo(1);
    await Assert.That(logs.Collector.GetSnapshot().Any(r => r.Message.Contains("ephemeral-pointer-prune", StringComparison.Ordinal))).IsTrue();
  }

  private sealed class BusyServer : IHeavyWorkAdmission {
    public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) =>
      Task.FromResult<IAsyncDisposable?>(null);
  }

  private static MaintenanceWorker _drainWorker(
      IWorkCoordinator coord, Microsoft.Extensions.Logging.ILogger<MaintenanceWorker> logs, TimeProvider clock, IHeavyWorkAdmission? admission) {
    var services = new ServiceCollection();
    services.AddSingleton(coord);
    services.AddSingleton(clock);
    services.AddSingleton(Options.Create(new Whizbang.Core.Configuration.EphemeralOptions {
      PointerPrune = new Whizbang.Core.Configuration.EphemeralPointerPruneOptions { CycleBudget = TimeSpan.FromSeconds(10) },
    }));
    if (admission is not null) {
      services.AddSingleton(admission);
    }
    return new MaintenanceWorker(
      services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 1, StuckRowSentinelEnabled = false }),
      logs);
  }

  private sealed class ThrowingPruneCoordinator : IWorkCoordinator {
    public bool MaintenanceRan { get; private set; }

    public Task<EphemeralPointerPruneResult> PruneAncientEphemeralPointersAsync(CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException("prune blew up");

    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default) {
      MaintenanceRan = true;
      return Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);
    }

    // Unused IWorkCoordinator surface for this test.
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(int partitionCount, CancellationToken cancellationToken = default) => Task.FromResult(new PartitionRecomputeResult());
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private static MaintenanceWorker _buildWorker2(ThrowingPruneCoordinator coord) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    return new MaintenanceWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 1, StuckRowSentinelEnabled = false }),
      NullLogger<MaintenanceWorker>.Instance);
  }
}
