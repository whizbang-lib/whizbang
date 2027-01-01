// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// An accepted heartbeat says the instance's row exists, so the startup stage held since before it did, or since a
/// write was lost, is written then (#1636). A refused beat (the instance was evicted) says nothing of the kind.
/// </summary>
/// <docs>operations/startup/startup-status#startup-stages</docs>
/// <code-under-test>src/Whizbang.Core/Workers/HeartbeatWorker.cs</code-under-test>
[Category("Unit")]
public class HeartbeatWorkerStartupStageTests {
  [Test]
  public async Task AnAcceptedBeat_TellsTheStageReporterTheRowExistsAsync() {
    var (worker, stages) = _worker(accepted: true);

    await worker.TickForTestsAsync(CancellationToken.None);

    await Assert.That(stages.Calls).IsEquivalentTo(["Registered"]);
  }

  [Test]
  public async Task ARefusedBeat_TellsTheStageReporterNothingAsync() {
    var (worker, stages) = _worker(accepted: false);

    await worker.TickForTestsAsync(CancellationToken.None);

    await Assert.That(stages.Calls).IsEmpty()
      .Because("an evicted instance's row is gone, and nothing should be written to it");
  }

  /// <summary>
  /// #3478: the beat announces what the instance's perspectives read, so a row none of the fleet reads can be told from one
  /// only another release reads.
  /// </summary>
  [Test]
  public async Task ABeat_AnnouncesWhatTheInstancesPerspectivesReadAsync() {
    var coordinator = new BeatCoordinator(accepted: true);
    var registry = new ReadingRegistry();
    var (worker, _) = _worker(accepted: true, coordinator, registry);

    await worker.TickForTestsAsync(CancellationToken.None);

    await Assert.That(coordinator.Last!.PerspectiveReads).IsEqualTo(Whizbang.Core.Perspectives.PerspectiveReads.DigestOf(registry));
  }

  private sealed class ReadingRegistry : Whizbang.Core.Perspectives.IPerspectiveRunnerRegistry {
    public Whizbang.Core.Perspectives.IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;
    public IReadOnlyList<Whizbang.Core.Perspectives.PerspectiveRegistrationInfo> GetRegisteredPerspectives() =>
      [new("Probe.Orders", "global::Probe.Orders", "global::Probe.Order", ["Probe.Placed, Probe"])];
    public IReadOnlyList<Type> GetEventTypes() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }

  private static (HeartbeatWorker Worker, RecordingStageReporter Stages) _worker(
      bool accepted, BeatCoordinator? coordinator = null, Whizbang.Core.Perspectives.IPerspectiveRunnerRegistry? registry = null) {
    var stages = new RecordingStageReporter();
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator ?? new BeatCoordinator(accepted));
    if (registry is not null) {
      services.AddSingleton(registry);
    }
    services.AddSingleton<IStartupStageReporter>(stages);
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    var sp = services.BuildServiceProvider();
    var worker = new HeartbeatWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: sp.GetRequiredService<IServiceInstanceProvider>(),
      options: Options.Create(new HeartbeatWorkerOptions { IntervalSeconds = 30, SlowIntervalSeconds = 60 }),
      logger: NullLogger<HeartbeatWorker>.Instance,
      lifecycleState: HeartbeatTestDependencies.LifecycleState,
      libraryVersion: HeartbeatTestDependencies.Version,
      applicationVersion: HeartbeatTestDependencies.ApplicationVersion,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      aliveLockSource: NullInstanceAliveLockSource.Instance,
      signalBus: NullSignalBus.Instance,
      schemaReady: Whizbang.Core.Workers.SchemaReadyGate.AlreadyReady(), instanceExit: new Whizbang.Testing.Lifecycle.RecordingInstanceExit(),
      timeProvider: new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
    return (worker, stages);
  }

  private sealed class BeatCoordinator(bool accepted) : IWorkCoordinator {
    public HeartbeatRequest? Last { get; private set; }
    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) {
      Last = request;
      return Task.FromResult(accepted);
    }
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(int partitionCount, CancellationToken cancellationToken = default) => Task.FromResult(new PartitionRecomputeResult());
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }
}
