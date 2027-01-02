// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Execution;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Security;
using Whizbang.Core.Tracing;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Options;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Tests for PerspectiveWorker drain mode processing.
/// Verifies that when WorkBatch.PerspectiveStreamIds is populated,
/// the worker batch-fetches events and uses RunWithEventsAsync.
/// </summary>
public partial class PerspectiveWorkerDrainModeTests {

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_LegacyPathSkipped_WhenPerspectiveStreamIdsPopulated_Async(CancellationToken cancellationToken) {
    // Arrange — coordinator returns PerspectiveStreamIds (drain mode) with no PerspectiveWork (legacy)
    var coordinator = new DrainModeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var registry = new DrainModePerspectiveRunnerRegistry();
    var harness = new PerspectiveWorkerTestHarness();

    var streamId = Guid.NewGuid();
    var eventId = Guid.NewGuid();

    // Channel-mode (post commit C): drain stream IDs come via harness.DrainChannel after StartAsync.
    coordinator.StreamEventsToReturn = [
      new StreamEventData {
        StreamId = streamId,
        EventId = eventId,
        EventType = TypeNameFormatter.Format(typeof(DrainModeTestEvent)),
        EventData = JsonSerializer.Serialize(new DrainModeTestEvent("drain-test")),
        Metadata = null,
        Scope = null,
        EventWorkId = Guid.NewGuid()
      }
    ];

    var eventStore = new DrainModeEventStore {
      DeserializedEventsToReturn = [
        new MessageEnvelope<IEvent> {
          MessageId = new MessageId(eventId),
          Payload = new DrainModeTestEvent("drain-test"),
          Hops = [
            new MessageHop {
              Type = HopType.Current,
              Timestamp = DateTimeOffset.UtcNow,
              CorrelationId = CorrelationId.New(),
              CausationId = MessageId.New(),
              ServiceInstance = new ServiceInstanceInfo {
                InstanceId = Guid.NewGuid(),
                ServiceName = "TestService",
                HostName = "test-host",
                ProcessId = 1234
              }
            }
          ],
          DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
        }
      ]
    };

    var eventTypeProvider = new FakeEventTypeProvider([typeof(DrainModeTestEvent)]);

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IServiceInstanceProvider>(instanceProvider);
    services.AddSingleton<IEventStore>(eventStore);
    services.AddSingleton<IEventTypeProvider>(eventTypeProvider);
    services.AddLogging();

    var serviceProvider = services.BuildServiceProvider();

    var worker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(new PerspectiveWorkerOptions { PollingIntervalMilliseconds = 50 }),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new InstantCompletionStrategy(logger: NullLogger<InstantCompletionStrategy>.Instance),
      eventTypeProvider: eventTypeProvider,
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: new SyncEventTracker(),
      logger: NullLogger<PerspectiveWorker>.Instance,
      snapshotStore: NullPerspectiveSnapshotStore.Instance,
      streamLocker: NullPerspectiveStreamLocker.Instance,
      streamLockOptions: Options.Create(new PerspectiveStreamLockOptions()),
      streamAffinityOptions: Options.Create(new PerspectiveStreamAffinityOptions()),
      processedEventCacheObserver: NullProcessedEventCacheObserver.Instance,
      workChannelWriter: new WorkChannelWriter(),
      rewindOptions: Options.Create(new PerspectiveRewindOptions()),
      // null — lazy-resolved from DI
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
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.WaitForCompletionReportedAsync(cancellationToken);
    await cts.CancelAsync();
    // Await the worker BODY, not StartAsync's task: BackgroundService.StartAsync hands back
    // Task.CompletedTask as soon as ExecuteAsync is queued, so awaiting it was no barrier at all
    // and the assertions below could read counters the drain consumer had not finished writing.
    // SuppressThrowing because a body leaving through a cancellation catch settles
    // RanToCompletion or Canceled depending on thread-pool timing, and either is a clean stop.
    await worker.ExecuteTask!.WaitAsync(cancellationToken)
      .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    // Assert — drain mode should have been used
    await Assert.That(coordinator.GetStreamEventsCallCount).IsGreaterThanOrEqualTo(1)
      .Because("Drain mode should call GetStreamEventsAsync for batch-fetching");
    await Assert.That(eventStore.DeserializeStreamEventsCallCount).IsGreaterThanOrEqualTo(1)
      .Because("Drain mode should call DeserializeStreamEvents for type resolution");
    await Assert.That(registry.RunWithEventsCallCount).IsGreaterThanOrEqualTo(1)
      .Because("Drain mode should use RunWithEventsAsync, not RunAsync");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_EmptyJoin_ReapsExhaustedOrphansOnContactAsync(CancellationToken cancellationToken) {
    // #679 reactive: when the drainer fetches a leased stream and the inner join returns
    // NOTHING, the stream's rows may be orphaned (source event absent). Rather than return
    // and let them re-claim forever, the drainer disposes exhausted orphans ON CONTACT via
    // ReapExhaustedOrphanedPerspectiveRowsAsync, keyed on MaxPerspectiveEventAttempts.
    var coordinator = new DrainModeWorkCoordinator {
      StreamEventsToReturn = [],   // empty join — the orphan signature
      ReapReturns = 3,
    };
    var instanceProvider = new FakeServiceInstanceProvider();
    var harness = new PerspectiveWorkerTestHarness();
    var streamId = Guid.NewGuid();

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IPerspectiveRunnerRegistry>(new DrainModePerspectiveRunnerRegistry());
    services.AddSingleton<IServiceInstanceProvider>(instanceProvider);
    services.AddSingleton<IEventStore>(new DrainModeEventStore());
    services.AddSingleton<IEventTypeProvider>(new FakeEventTypeProvider([typeof(DrainModeTestEvent)]));
    services.AddLogging();
    var serviceProvider = services.BuildServiceProvider();

    var worker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 50,
        MaxPerspectiveEventAttempts = 10,
      }),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new InstantCompletionStrategy(logger: NullLogger<InstantCompletionStrategy>.Instance),
      eventTypeProvider: serviceProvider.GetRequiredService<IEventTypeProvider>(),
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: new SyncEventTracker(),
      logger: NullLogger<PerspectiveWorker>.Instance,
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
      governor: PerspectiveWorker.CreateDefaultGovernor((Options.Create(new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 50,
        MaxPerspectiveEventAttempts = 10,
      })).Value));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.WaitForReapAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken)
      .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    (Guid InstanceId, List<Guid> StreamIds, int MaxAttempts)[] calls;
    lock (coordinator.ReapCalls) { calls = [.. coordinator.ReapCalls]; }
    await Assert.That(calls.Length).IsGreaterThanOrEqualTo(1)
      .Because("an empty join for a leased stream must trigger reactive orphan disposal, not a "
             + "silent return that leaves the rows to re-claim forever");
    await Assert.That(calls[0].StreamIds).Contains(streamId);
    await Assert.That(calls[0].MaxAttempts).IsEqualTo(10)
      .Because("disposal is keyed on the same attempt cap the joined-row path uses");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_EmptyJoinReapWithDeadLetterMetrics_CountsTheReapedRowsAsync(CancellationToken cancellationToken) {
    // The reaped rows are dead-lettered in the database without passing through the dead-letter store, so
    // this counter is the only place the meter learns of them.
    var coordinator = new DrainModeWorkCoordinator {
      StreamEventsToReturn = [],   // empty join — the orphan signature
      ReapReturns = 3,
    };
    var instanceProvider = new FakeServiceInstanceProvider();
    var harness = new PerspectiveWorkerTestHarness();
    var streamId = Guid.NewGuid();
    using var meterFactory = new Whizbang.Core.Tests.Observability.TestMeterFactory();
    var deadLetterMetrics = new DeadLetterMetrics(new WhizbangMetrics(meterFactory));
    using var meters = new Whizbang.Core.Tests.Observability.MetricAssertionHelper(meterFactory.CreatedMeters[0]);

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IPerspectiveRunnerRegistry>(new DrainModePerspectiveRunnerRegistry());
    services.AddSingleton<IServiceInstanceProvider>(instanceProvider);
    services.AddSingleton<IEventStore>(new DrainModeEventStore());
    services.AddSingleton<IEventTypeProvider>(new FakeEventTypeProvider([typeof(DrainModeTestEvent)]));
    services.AddLogging();
    var serviceProvider = services.BuildServiceProvider();

    var options = new PerspectiveWorkerOptions {
      PollingIntervalMilliseconds = 50,
      MaxPerspectiveEventAttempts = 10,
      MaxConcurrentDrainConsumers = 1,
    };
    var worker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(options),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new InstantCompletionStrategy(logger: NullLogger<InstantCompletionStrategy>.Instance),
      eventTypeProvider: serviceProvider.GetRequiredService<IEventTypeProvider>(),
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: new SyncEventTracker(),
      logger: NullLogger<PerspectiveWorker>.Instance,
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
      governor: PerspectiveWorker.CreateDefaultGovernor(options),
      deadLetterMetrics: deadLetterMetrics);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.WaitForReapAsync(cancellationToken);
    await cts.CancelAsync();
    // The counter moves after the reap returns, inside the same batch: the body has to have finished.
    await worker.ExecuteTask!.WaitAsync(cancellationToken)
      .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    int reapCalls;
    lock (coordinator.ReapCalls) { reapCalls = coordinator.ReapCalls.Count; }
    var counted = meters.GetByName("whizbang.dead_letters.added")
      .Where(m => m.Tags.GetValueOrDefault("source_table") == DeadLetterSourceTable.PERSPECTIVE_EVENTS
        && m.Tags.GetValueOrDefault("reason") == "PerspectiveSourceEventMissing")
      .Sum(m => m.Value);
    await Assert.That(reapCalls).IsGreaterThanOrEqualTo(1);
    await Assert.That(counted).IsEqualTo(3d * reapCalls)
      .Because("every reaped orphan is a dead letter, counted under the perspective-events table and the "
        + "missing-source-event reason");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ManyConsumers_StopWithoutFaultingTheWorkerAsync(CancellationToken cancellationToken) {
    // More than one consumer loop takes the fan-out path, where the loops are awaited together.
    // On shutdown every loop ends by cancellation, so the await sees an OperationCanceledException
    // that is the normal way out and must not surface as a faulted worker: a host that stops would
    // otherwise log a crash on every clean shutdown.
    var coordinator = new DrainModeWorkCoordinator {
      StreamEventsToReturn = [],   // empty join — the orphan signature
      ReapReturns = 3,
    };
    var instanceProvider = new FakeServiceInstanceProvider();
    var harness = new PerspectiveWorkerTestHarness();
    var streamId = Guid.NewGuid();

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IPerspectiveRunnerRegistry>(new DrainModePerspectiveRunnerRegistry());
    services.AddSingleton<IServiceInstanceProvider>(instanceProvider);
    services.AddSingleton<IEventStore>(new DrainModeEventStore());
    services.AddSingleton<IEventTypeProvider>(new FakeEventTypeProvider([typeof(DrainModeTestEvent)]));
    services.AddLogging();
    var serviceProvider = services.BuildServiceProvider();

    var worker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 50,
        MaxPerspectiveEventAttempts = 10,
        MaxConcurrentDrainConsumers = 3,
      }),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new InstantCompletionStrategy(logger: NullLogger<InstantCompletionStrategy>.Instance),
      eventTypeProvider: serviceProvider.GetRequiredService<IEventTypeProvider>(),
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: new SyncEventTracker(),
      logger: NullLogger<PerspectiveWorker>.Instance,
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
      governor: PerspectiveWorker.CreateDefaultGovernor((Options.Create(new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 50,
        MaxPerspectiveEventAttempts = 10,
        MaxConcurrentDrainConsumers = 3,
      })).Value));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.WaitForReapAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken)
      .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(worker.ExecuteTask.IsFaulted).IsFalse()
      .Because("every consumer loop ends by cancellation on shutdown, which is the normal way out, not a fault");
    await Assert.That(worker.ExecuteTask.IsCompleted).IsTrue()
      .Because("the worker must finish once its loops and watchdog have ended, so a host's StopAsync returns");
    (Guid InstanceId, List<Guid> StreamIds, int MaxAttempts)[] calls;
    lock (coordinator.ReapCalls) { calls = [.. coordinator.ReapCalls]; }
    await Assert.That(calls.Length).IsGreaterThanOrEqualTo(1)
      .Because("a consumer loop reached the stream before the stop, so the loops really were running when it came");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ReapThatThrows_IsLoggedAndTheDrainSurvivesAsync(CancellationToken cancellationToken) {
    // The reactive disposal can fail (the store is unreachable, the row set changed under it). That
    // failure must not take the drain loop down: it is logged, and the periodic maintenance sweep
    // remains the backstop for the orphaned rows.
    var coordinator = new DrainModeWorkCoordinator {
      StreamEventsToReturn = [],   // empty join — the orphan signature
      ReapReturns = 3,
      ReapThrows = true,
    };
    var instanceProvider = new FakeServiceInstanceProvider();
    var harness = new PerspectiveWorkerTestHarness();
    var streamId = Guid.NewGuid();

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IPerspectiveRunnerRegistry>(new DrainModePerspectiveRunnerRegistry());
    services.AddSingleton<IServiceInstanceProvider>(instanceProvider);
    services.AddSingleton<IEventStore>(new DrainModeEventStore());
    services.AddSingleton<IEventTypeProvider>(new FakeEventTypeProvider([typeof(DrainModeTestEvent)]));
    services.AddLogging();
    var serviceProvider = services.BuildServiceProvider();

    var worker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 50,
        MaxPerspectiveEventAttempts = 10,
      }),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new InstantCompletionStrategy(logger: NullLogger<InstantCompletionStrategy>.Instance),
      eventTypeProvider: serviceProvider.GetRequiredService<IEventTypeProvider>(),
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: new SyncEventTracker(),
      logger: NullLogger<PerspectiveWorker>.Instance,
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
      governor: PerspectiveWorker.CreateDefaultGovernor((Options.Create(new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 50,
        MaxPerspectiveEventAttempts = 10,
      })).Value));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.WaitForReapAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken)
      .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(worker.ExecuteTask.IsFaulted).IsFalse()
      .Because("a failed orphan disposal is a warning with the maintenance sweep as backstop, not a dead worker");
    (Guid InstanceId, List<Guid> StreamIds, int MaxAttempts)[] calls;
    lock (coordinator.ReapCalls) { calls = [.. coordinator.ReapCalls]; }
    await Assert.That(calls.Length).IsGreaterThanOrEqualTo(1)
      .Because("the disposal was attempted before it failed");
  }

  #region Test Event

  private sealed record DrainModeTestEvent(string Data) : IEvent;

  #endregion

  #region Test Fakes

  private sealed class DrainModeWorkCoordinator : IWorkCoordinator {
    private readonly TaskCompletionSource _completionReported = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<Guid> StreamIdsToReturn { get; set; } = [];
    public List<StreamEventData> StreamEventsToReturn { get; set; } = [];
    public int GetStreamEventsCallCount { get; private set; }

    public Task WaitForCompletionReportedAsync(CancellationToken cancellationToken) =>
      _completionReported.Task.WaitAsync(cancellationToken);

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
      var streamIds = new List<Guid>(StreamIdsToReturn);
      StreamIdsToReturn.Clear();

      return Task.FromResult(new WorkBatch {
        OutboxWork = [],
        InboxWork = [],
        PerspectiveWork = [], // NO legacy work — drain mode only
        PerspectiveStreamIds = streamIds
      });
    }

    public Task<List<StreamEventData>> GetStreamEventsAsync(Guid instanceId, Guid[] streamIds, CancellationToken cancellationToken = default) {
      GetStreamEventsCallCount++;
      return Task.FromResult(new List<StreamEventData>(StreamEventsToReturn));
    }

    private readonly TaskCompletionSource _reapCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<(Guid InstanceId, List<Guid> StreamIds, int MaxAttempts)> ReapCalls { get; } = [];
    public int ReapReturns { get; set; }
    public bool ReapThrows { get; set; }
    public Task<int> ReapExhaustedOrphanedPerspectiveRowsAsync(
        Guid instanceId, IReadOnlyList<Guid> streamIds, int maxAttempts, CancellationToken cancellationToken = default) {
      lock (ReapCalls) { ReapCalls.Add((instanceId, [.. streamIds], maxAttempts)); }
      _reapCalled.TrySetResult();
      return ReapThrows
        ? Task.FromException<int>(new InvalidOperationException("simulated disposal failure"))
        : Task.FromResult(ReapReturns);
    }
    public Task WaitForReapAsync(CancellationToken cancellationToken) =>
      _reapCalled.Task.WaitAsync(cancellationToken);

    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) {
      _completionReported.TrySetResult();
      return Task.CompletedTask;
    }

    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default)
      => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class DrainModeEventStore : IEventStore {
    public List<MessageEnvelope<IEvent>> DeserializedEventsToReturn { get; set; } = [];

    /// <summary>The batched read (#2246), when the store reads streams in batches; null for the interface default.</summary>
    public Func<IReadOnlyList<(Guid StreamId, Guid? FromEventId)>, IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>>? ReadMany { get; set; }
    public List<IReadOnlyList<(Guid StreamId, Guid? FromEventId)>> ManyReads { get; } = [];

    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?> ReadPolymorphicManyAsync(
        IReadOnlyList<(Guid StreamId, Guid? FromEventId)> streams, IReadOnlyList<Type> eventTypes,
        CancellationToken cancellationToken = default) {
      if (ReadMany is null) {
        return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?>(null);
      }
      lock (ManyReads) {
        ManyReads.Add(streams);
      }
      return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?>(ReadMany(streams));
    }
    public int DeserializeStreamEventsCallCount { get; private set; }

    public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(
        IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) {
      DeserializeStreamEventsCallCount++;
      return [.. DeserializedEventsToReturn];
    }

    // IEventStore stubs — not used in drain mode
    public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull => Task.CompletedTask;
    public async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, long fromSequence, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
    public async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, Guid? fromEventId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
    public async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
    public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) => Task.FromResult(new List<MessageEnvelope<IEvent>>());
    public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default) => Task.FromResult(new List<MessageEnvelope<TMessage>>());
    public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(-1L);
  }

  private sealed class FakeEventTypeProvider(IReadOnlyList<Type> eventTypes) : IEventTypeProvider {
    public IReadOnlyList<Type> GetEventTypes() => eventTypes;
  }

  private sealed class DrainModePerspectiveRunnerRegistry : IPerspectiveRunnerRegistry {
    private int _runWithEventsCount;
    public int RunWithEventsCallCount => Volatile.Read(ref _runWithEventsCount);

    /// <summary>The ambient activity while the runner applied: what an apply span of the runner is parented under.</summary>
    public System.Diagnostics.Activity? ActivityWhileApplying { get; set; }

    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) =>
      new DrainModePerspectiveRunner(this);

    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() =>
      [new PerspectiveRegistrationInfo(
        "Test.DrainPerspective",
        "global::Test.DrainPerspective",
        "global::Test.DrainModel",
        [TypeNameFormatter.Format(typeof(DrainModeTestEvent))])];

    public IReadOnlyList<Type> GetEventTypes() => [typeof(DrainModeTestEvent)];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();

    private sealed class DrainModePerspectiveRunner(DrainModePerspectiveRunnerRegistry registry) : IPerspectiveRunner {
      public Type PerspectiveType => typeof(object);

      public Task<PerspectiveCursorCompletion> RunAsync(Guid streamId, string perspectiveName, Guid? lastProcessedEventId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new PerspectiveCursorCompletion { StreamId = streamId, PerspectiveName = perspectiveName, LastEventId = Guid.NewGuid(), Status = PerspectiveProcessingStatus.Completed });

      public Task<PerspectiveCursorCompletion> RunWithEventsAsync(Guid streamId, string perspectiveName, Guid? lastProcessedEventId, IReadOnlyList<MessageEnvelope<IEvent>> events, CancellationToken cancellationToken = default) {
        Interlocked.Increment(ref registry._runWithEventsCount);
        registry.ActivityWhileApplying = System.Diagnostics.Activity.Current;
        return Task.FromResult(new PerspectiveCursorCompletion { StreamId = streamId, PerspectiveName = perspectiveName, LastEventId = Guid.NewGuid(), Status = PerspectiveProcessingStatus.Completed });
      }

      public Task<PerspectiveCursorCompletion> RewindAndRunAsync(Guid streamId, string perspectiveName, Guid triggeringEventId, CancellationToken cancellationToken = default) =>
        RunAsync(streamId, perspectiveName, null, cancellationToken);

      public Task BootstrapSnapshotAsync(Guid streamId, string perspectiveName, Guid lastProcessedEventId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
  }

  private sealed class FakeServiceInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = Guid.NewGuid();
    public string ServiceName { get; } = "TestService";
    public string HostName { get; } = "test-host";
    public int ProcessId { get; } = 12345;
    public ServiceInstanceInfo ToInfo() => new() { ServiceName = ServiceName, InstanceId = InstanceId, HostName = HostName, ProcessId = ProcessId };
  }
  #endregion
}
