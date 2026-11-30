// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Execution;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Tests.Lifecycle;
using Whizbang.Core.Tracing;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Options;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2661 on the perspectives path without a lifecycle coordinator: the PrePerspectiveDetached stage the batch starts
/// runs on past the batch, so it is never handed the batch's token.
/// </summary>
public partial class PerspectiveWorkerDeepPathChannelTests {

  /// <summary>Runs one batch with no lifecycle coordinator and waits for the detached stage it started.</summary>
  private static async Task _runOneBatchWithoutACoordinatorAsync(IReceptorInvoker invoker, EventIdSignalingLogger<PerspectiveWorker> logger,
      Microsoft.Extensions.Hosting.IHostApplicationLifetime? host, CancellationToken cancellationToken,
      Action<IServiceCollection>? configure = null, Func<Task>? beforeDrain = null) {
    // Arrange — no ILifecycleCoordinator, so PrePerspective takes the direct-invocation fallback
    // and fires PrePerspectiveDetached as fire-and-forget, from inside the batch.
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    const string perspectiveName = "Deep.DetachedStageToken";

    var coordinator = new RecordingWorkCoordinator();
    var instanceProvider = new FakeInstanceProvider();
    var runner = new RecordingRunner();
    var registry = new SingleRunnerRegistry(perspectiveName, runner, [typeof(DeepChannelEvent)]);
    var eventStore = new SequencedEventStore();
    eventStore.EnqueueResponse([_envelope(eventId, new DeepChannelEvent("detached-token"))]);

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IServiceInstanceProvider>(instanceProvider);
    services.AddSingleton<IEventStore>(eventStore);
    services.AddSingleton<IReceptorInvoker>(invoker);
    services.AddLogging();
    configure?.Invoke(services);
    if (host is not null) {
      services.AddSingleton(host);
      // No grace period: the stop cancels the detached stage at once (#2683 covers the grace itself)
      services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:DetachedStages:ShutdownGracePeriod"] = "00:00:00" })
        .Build());
    }
    var serviceProvider = services.BuildServiceProvider();

    var harness = new PerspectiveWorkerTestHarness();
    var worker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(new PerspectiveWorkerOptions { PollingIntervalMilliseconds = 50 }),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new InstantCompletionStrategy(logger: NullLogger<InstantCompletionStrategy>.Instance),
      eventTypeProvider: new ListEventTypeProvider([typeof(DeepChannelEvent)]),
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: new SyncEventTracker(),
      logger: logger,
      snapshotStore: NullPerspectiveSnapshotStore.Instance,
      streamLocker: NullPerspectiveStreamLocker.Instance,
      streamLockOptions: Options.Create(new PerspectiveStreamLockOptions()),
      streamAffinityOptions: Options.Create(new PerspectiveStreamAffinityOptions()),
      processedEventCacheObserver: NullProcessedEventCacheObserver.Instance,
      workChannelWriter: new WorkChannelWriter(),
      rewindOptions: Options.Create(new PerspectiveRewindOptions()),
      perspectiveChannelWriter: harness.ChannelWriter,
      perspectiveCompletionChannel: harness.CompletionCapture,
      failureChannel: harness.FailureCapture,
      leaseRenewalChannel: new CapturingLeaseRenewalChannel(),
      perspectiveDrainChannel: harness.DrainChannel,
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      perspectiveNotificationListener: new NoOpWorkNotificationListener(),
      governor: PerspectiveWorker.CreateDefaultGovernor((Options.Create(new PerspectiveWorkerOptions { PollingIntervalMilliseconds = 50 })).Value));

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueWorkAsync(new PerspectiveWork {
      WorkId = Guid.CreateVersion7(),
      StreamId = streamId,
      PerspectiveName = perspectiveName,
      LastProcessedEventId = null,
      PartitionNumber = 1
    }, cts.Token);

    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    if (beforeDrain is not null) {
      await beforeDrain();
    }
    // Deterministic join on the fire-and-forget task itself — the handler under test runs inside it.
    await worker.DrainDetachedAsync();
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

  }

  [Test]
  [Timeout(30000)]
  public async Task Worker_WithoutACoordinator_ADetachedPrePerspectiveStageNeverRunsOnTheBatchsTokenAsync(CancellationToken cancellationToken) {
    var invoker = DetachedStageTokenProbe.Released(LifecycleStage.PrePerspectiveDetached);

    await _runOneBatchWithoutACoordinatorAsync(invoker, new EventIdSignalingLogger<PerspectiveWorker>(), host: null, cancellationToken);

    // Assert — the stage ran, and on no token of the batch's
    await Assert.That(invoker.Finished.Task.IsCompletedSuccessfully).IsTrue();
    await Assert.That((await invoker.Finished.Task).CanBeCanceled).IsFalse()
      .Because("a detached stage outlives the batch that started it; with no host to stop it, it never stops");
  }

  [Test]
  [Timeout(30000)]
  public async Task Worker_WithoutACoordinator_ADetachedPrePerspectiveStageTheHostsStopEnds_IsLoggedAsync(CancellationToken cancellationToken) {
    var invoker = DetachedStageTokenProbe.Released(LifecycleStage.PrePerspectiveDetached, throwWhenCanceled: true);
    var logger = new EventIdSignalingLogger<PerspectiveWorker>();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await _runOneBatchWithoutACoordinatorAsync(invoker, logger, new StoppingHostLifetime(stopping.Token), cancellationToken);

    await Assert.That(logger.Lines.Any(l => l.Level == LogLevel.Information
        && l.Message.Contains(nameof(LifecycleStage.PrePerspectiveDetached), StringComparison.Ordinal)
        && l.Message.Contains("host is stopping", StringComparison.Ordinal))).IsTrue()
      .Because("a detached stage the host's stop ended did not finish, and that is recorded rather than swallowed");
  }

  [Test]
  [Timeout(30000)]
  public async Task Worker_WithoutACoordinator_ADetachedPrePerspectiveStageInFlightAtStop_RunsOutTheGraceThenIsLoggedAsync(CancellationToken cancellationToken) {
    var environment = new DetachedStageGraceEnvironment();
    var probe = new GraceProbe(LifecycleStage.PrePerspectiveDetached);
    var logger = new EventIdSignalingLogger<PerspectiveWorker>();

    await _runOneBatchWithoutACoordinatorAsync(probe, logger, host: null, cancellationToken,
      configure: s => environment.AddTo(s),
      beforeDrain: async () => await environment.StopAndRunOutTheGraceAsync(await probe.Started.Task.WaitAsync(cancellationToken)));

    await Assert.That(logger.Lines.Any(l => l.Level == LogLevel.Information
        && l.Message.Contains(nameof(LifecycleStage.PrePerspectiveDetached), StringComparison.Ordinal)
        && l.Message.Contains("host is stopping", StringComparison.Ordinal))).IsTrue();
  }
}
