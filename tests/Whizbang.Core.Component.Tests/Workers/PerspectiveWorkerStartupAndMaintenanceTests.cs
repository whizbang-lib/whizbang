// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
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
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Tracing;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Options;

namespace Whizbang.Core.Tests.Workers;

#pragma warning disable CA1707, IDE1006

/// <summary>
/// Startup-reconciler and periodic-maintenance coverage for <see cref="PerspectiveWorker"/>:
/// <list type="bullet">
/// <item><description>_reconcileOrphanedLifecyclesAsync — replay of orphaned PostLifecycle events,
/// per-orphan error isolation, skip when no perspectives registered, outer catch</description></item>
/// <item><description>_scanAndRepairRewindsOnStartupAsync — clean scan, Background mode,
/// Blocking mode starts the consumer loops and holds only the read-model barrier, disabled scan, error swallow</description></item>
/// <item><description>_periodicGatherStatisticsAsync — 60-cycle cadence + failure swallow</description></item>
/// <item><description>_periodicStaleTrackingCleanup — 10-cycle cadence + cleaned&gt;0 branch</description></item>
/// <item><description>NOTIFY listener subscribe on start / unsubscribe on StopAsync + signal coalescing</description></item>
/// </list>
/// All waits are signal-based (TCS / SemaphoreSlim / OnBatchCycleComplete) — no polling.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.cs</code-under-test>
[NotInParallel("PerspectiveChannelModeTests")]
public partial class PerspectiveWorkerStartupAndMaintenanceTests {

  // ============================================================
  // Test doubles
  // ============================================================

  private sealed class InstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "startup-test-svc";
    public string HostName => "startup-test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId,
    };
  }

  private sealed class Registry(IReadOnlyList<PerspectiveRegistrationInfo> perspectives) : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => perspectives;
    public IReadOnlyList<Type> GetEventTypes() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }

  private static Registry _registryWithOnePerspective() => new([
    new PerspectiveRegistrationInfo(
      ClrTypeName: "Test.Perspectives.OrderPerspective",
      FullyQualifiedName: "global::Test.Perspectives.OrderPerspective",
      ModelType: "global::Test.Models.OrderModel",
      EventTypes: [ORPHAN_EVENT_TYPE]
    )
  ]);

  private const string ORPHAN_EVENT_TYPE = "Test.Events.OrderCreated, Test";

  private sealed class StartupCoordinator : IWorkCoordinator, IDisposable {
    // ── orphan reconciliation ────────────────────────────────
    public List<OrphanedLifecycleEvent> Orphans { get; init; } = [];
    public Queue<IReadOnlyList<OrphanedLifecycleEvent>> OrphanBatches { get; } = new();
    private int _orphanQueryCount;
    public int OrphanQueryCount => _orphanQueryCount;
    public int? CapturedMaxOrphans { get; private set; }
    public bool ThrowOnOrphanQuery { get; init; }
    /// <summary>What the orphan query throws when <see cref="ThrowOnOrphanQuery"/> is set.</summary>
    public Exception OrphanQueryFailure { get; init; } = new InvalidOperationException("simulated orphan-query failure");
    public TaskCompletionSource OrphanQueryCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>The database's clock.</summary>
    public DateTimeOffset DatabaseTime { get; init; } = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    public Task<DateTimeOffset> GetDatabaseTimeAsync(CancellationToken cancellationToken = default) => Task.FromResult(DatabaseTime);
    public OrphanedLifecycleWindow? CapturedWindow { get; private set; }
    public ConcurrentQueue<OrphanedLifecyclePosition?> CapturedPositions { get; } = new();
    /// <summary>Runs as each orphan query is asked, with how many there have been.</summary>
    public Action<int>? OnOrphanQuery { get; init; }
    /// <summary>Events that gained their completion marker after their page was read.</summary>
    public HashSet<Guid> CompletedMeanwhile { get; } = [];
    public Task<bool> IsLifecycleCompletedAsync(Guid eventId, CancellationToken cancellationToken = default) => Task.FromResult(CompletedMeanwhile.Contains(eventId));
    /// <summary>What the count of the events outside the window answers.</summary>
    public long OutsideTheWindow { get; init; }
    public ConcurrentQueue<(DateTimeOffset? From, DateTimeOffset Before)> CountedSpans { get; } = new();
    public Task<long> CountOrphanedLifecycleEventsAsync(
        Dictionary<string, IReadOnlyList<string>> perspectivesPerEventType, DateTimeOffset? from, DateTimeOffset before,
        CancellationToken cancellationToken = default) {
      CountedSpans.Enqueue((from, before));
      return Task.FromResult(OutsideTheWindow);
    }
    public Dictionary<string, IReadOnlyList<string>>? CapturedPerspectivesMap { get; private set; }
    public ConcurrentBag<Guid> RecordedLifecycleCompletions { get; } = [];
    /// <summary>Runs after each lifecycle completion is recorded, with the running total.</summary>
    public Action<int>? OnRecordedCompletion { get; init; }
    private readonly SemaphoreSlim _recordSignal = new(0, int.MaxValue);

    public async Task WaitForRecordedCompletionsAsync(int count, CancellationToken cancellationToken) {
      for (var i = 0; i < count; i++) {
        await _recordSignal.WaitAsync(cancellationToken);
      }
    }

    // ── rewind startup scan ──────────────────────────────────
    public Queue<IReadOnlyList<RewindCursorInfo>> RewindResults { get; } = new();
    public bool ThrowOnRewindQuery { get; init; }
    /// <summary>When set, every rewind-scan query throws this instead of answering.</summary>
    public Exception? RewindQueryException { get; init; }
    private int _rewindQueryCount;
    public int RewindQueryCount => _rewindQueryCount;
    private readonly SemaphoreSlim _rewindSignal = new(0, int.MaxValue);

    public async Task WaitForRewindQueriesAsync(int count, CancellationToken cancellationToken) {
      for (var i = 0; i < count; i++) {
        await _rewindSignal.WaitAsync(cancellationToken);
      }
    }

    // ── periodic statistics ──────────────────────────────────
    public bool ThrowOnFirstGatherStatistics { get; init; }
    /// <summary>The pending perspective event count every statistics gather reports.</summary>
    public long PendingPerspectiveEvents { get; init; }
    private int _gatherCount;
    public int GatherStatisticsCount => _gatherCount;
    private readonly SemaphoreSlim _gatherSignal = new(0, int.MaxValue);

    public async Task WaitForGatherStatisticsAsync(int count, CancellationToken cancellationToken) {
      for (var i = 0; i < count; i++) {
        await _gatherSignal.WaitAsync(cancellationToken);
      }
    }

    // ── IWorkCoordinator surface ─────────────────────────────
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task<List<StreamEventData>> GetStreamEventsAsync(Guid instanceId, Guid[] streamIds, CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<StreamEventData>());

    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) {
      var call = Interlocked.Increment(ref _gatherCount);
      _gatherSignal.Release();
      if (call == 1 && ThrowOnFirstGatherStatistics) {
        throw new InvalidOperationException("simulated statistics failure");
      }
      return Task.FromResult(new WorkCoordinatorStatistics { PendingPerspectiveEvents = PendingPerspectiveEvents });
    }

    /// <summary>When set, the orphan query does not answer until this completes.</summary>
    public Task? OrphanQueryHold { get; init; }

    public async Task<OrphanedLifecyclePage> GetOrphanedLifecycleEventsAsync(
        Dictionary<string, IReadOnlyList<string>> perspectivesPerEventType,
        OrphanedLifecycleWindow window,
        OrphanedLifecyclePosition? after = null,
        int maxOrphans = 100,
        CancellationToken cancellationToken = default) {
      CapturedPerspectivesMap = perspectivesPerEventType;
      CapturedWindow = window;
      CapturedPositions.Enqueue(after);
      CapturedMaxOrphans = maxOrphans;
      var asked = Interlocked.Increment(ref _orphanQueryCount);
      OrphanQueryCalled.TrySetResult();
      OnOrphanQuery?.Invoke(asked);
      cancellationToken.ThrowIfCancellationRequested();
      if (ThrowOnOrphanQuery) {
        throw OrphanQueryFailure;
      }
      if (OrphanQueryHold is not null) {
        await OrphanQueryHold.WaitAsync(cancellationToken);
      }
      if (OrphanBatches.Count == 0) {
        return new OrphanedLifecyclePage(Orphans, null);
      }
      var batch = OrphanBatches.Dequeue();
      return new OrphanedLifecyclePage(
        batch, OrphanBatches.Count == 0 ? null : new OrphanedLifecyclePosition(window.From, batch[^1].EventId));
    }

    public Task RecordLifecycleCompletionAsync(Guid eventId, CancellationToken cancellationToken = default) {
      RecordedLifecycleCompletions.Add(eventId);
      _recordSignal.Release();
      OnRecordedCompletion?.Invoke(RecordedLifecycleCompletions.Count);
      return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RewindCursorInfo>> GetCursorsRequiringRewindAsync(CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _rewindQueryCount);
      _rewindSignal.Release();
      if (ThrowOnRewindQuery) {
        throw new InvalidOperationException("simulated rewind-scan failure");
      }
      if (RewindQueryException is not null) {
        throw RewindQueryException;
      }
      IReadOnlyList<RewindCursorInfo> result = RewindResults.Count > 0 ? RewindResults.Dequeue() : [];
      return Task.FromResult(result);
    }

    public void Dispose() {
      _gatherSignal.Dispose();
      _recordSignal.Dispose();
      _rewindSignal.Dispose();
    }
  }

  private sealed class SpyTracking(Guid eventId, List<LifecycleStage> stages, Exception? throwOnAdvance, Action? onAdvance) : ILifecycleTracking {
    public Guid EventId { get; } = eventId;
    public LifecycleStage CurrentStage { get; private set; }
    public bool IsComplete { get; private set; }
    public ValueTask AdvanceToAsync(LifecycleStage stage, IServiceProvider scopedProvider, CancellationToken ct) {
      onAdvance?.Invoke();
      if (throwOnAdvance is not null) {
        throw throwOnAdvance;
      }
      stages.Add(stage);
      CurrentStage = stage;
      if (stage == LifecycleStage.PostLifecycleInline) {
        IsComplete = true;
      }
      return ValueTask.CompletedTask;
    }
    public ValueTask DrainDetachedAsync() => ValueTask.CompletedTask;
  }

  private sealed class SpyLifecycleCoordinator : ILifecycleCoordinator {
    public HashSet<Guid> ThrowOnAdvanceFor { get; } = [];
    /// <summary>What an event in <see cref="ThrowOnAdvanceFor"/> throws.</summary>
    public Exception AdvanceFailure { get; init; } = new InvalidOperationException("simulated lifecycle replay failure");
    /// <summary>Runs as each stage starts.</summary>
    public Action? OnAdvance { get; init; }
    /// <summary>Events another path of this process is tracking.</summary>
    public HashSet<Guid> TrackedElsewhere { get; } = [];
    public ConcurrentDictionary<Guid, List<LifecycleStage>> AdvancedByEvent { get; } = new();
    public int CleanupCalls { get; private set; }
    public TimeSpan? LastCleanupThreshold { get; private set; }
    public int CleanupReturnValue { get; set; }

    public ILifecycleTracking BeginTracking(
        LifecycleTrackingPath path, Guid eventId, IMessageEnvelope envelope, LifecycleStage entryStage,
        MessageSource source, Guid? streamId = null, Type? perspectiveType = null) {
      var stages = AdvancedByEvent.GetOrAdd(eventId, _ => []);
      return new SpyTracking(eventId, stages, ThrowOnAdvanceFor.Contains(eventId) ? AdvanceFailure : null, OnAdvance);
    }

    public ILifecycleTracking? GetTracking(LifecycleTrackingPath path, Guid eventId) =>
      TrackedElsewhere.Contains(eventId) ? new SpyTracking(eventId, [], null, null) : null;
    public void ExpectCompletionsFrom(LifecycleTrackingPath path, Guid eventId, params PostLifecycleCompletionSource[] sources) { }
    public ValueTask SignalSegmentCompleteAsync(
        LifecycleTrackingPath path, Guid eventId, PostLifecycleCompletionSource source,
        IServiceProvider scopedProvider, CancellationToken ct) => ValueTask.CompletedTask;
    public ConcurrentQueue<Guid> Abandoned { get; } = new();
    private readonly System.Threading.Channels.Channel<Guid> _abandonedSignal = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
    public void AbandonTracking(LifecycleTrackingPath path, Guid eventId) {
      Abandoned.Enqueue(eventId);
      _abandonedSignal.Writer.TryWrite(eventId);
    }
    /// <summary>Waits until <paramref name="count"/> entries have been ended.</summary>
    public async Task WaitForAbandonedAsync(int count, CancellationToken cancellationToken) {
      for (var i = 0; i < count; i++) {
        await _abandonedSignal.Reader.ReadAsync(cancellationToken);
      }
    }
    public void ExpectPerspectiveCompletions(Guid eventId, IReadOnlyList<string> perspectiveNames) { }
    public bool SignalPerspectiveComplete(Guid eventId, string perspectiveName) => false;
    public bool AreAllPerspectivesComplete(Guid eventId) => true;
    public int CleanupStaleTracking(TimeSpan inactivityThreshold) {
      CleanupCalls++;
      LastCleanupThreshold = inactivityThreshold;
      return CleanupReturnValue;
    }
  }

  private sealed class FakeNotificationListener : IWorkNotificationListener {
    private Action<WorkSignalCategory>? _onSignal;
    public int SubscriberCount { get; private set; }
    public bool IsHealthy => true;
    public DateTimeOffset? LastSignalAt => null;
    /// <summary>Completes when the worker hooks OnSignal — the subscription happens inside
    /// ExecuteAsync, so tests must await this instead of racing StartAsync's return.</summary>
    public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public event Action<WorkSignalCategory>? OnSignal {
      add { _onSignal += value; SubscriberCount++; Subscribed.TrySetResult(); }
      remove { _onSignal -= value; SubscriberCount--; }
    }
    public event Action<bool>? OnHealthChanged { add { /* the fake never raises this event */ } remove { /* the fake never raises this event */ } }
    public void Fire(WorkSignalCategory category) => _onSignal?.Invoke(category);
  }

  /// <summary>
  /// A work channel writer that counts the handlers on its new-perspective-work event; everything else is the real writer.
  /// </summary>
  private sealed class CountingWorkChannelWriter : IWorkChannelWriter {
    private readonly WorkChannelWriter _inner = new();
    private readonly Lock _gate = new();
    private Action? _onPerspective;
    /// <summary>How many handlers are on the new-perspective-work event now.</summary>
    public int PerspectiveSubscriberCount {
      get {
        lock (_gate) {
          return _onPerspective?.GetInvocationList().Length ?? 0;
        }
      }
    }
    /// <summary>Completes when a handler is added to the new-perspective-work event.</summary>
    public TaskCompletionSource PerspectiveSubscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public System.Threading.Channels.ChannelReader<OutboxWork> Reader => _inner.Reader;
    public ValueTask WriteAsync(OutboxWork work, CancellationToken ct = default) => _inner.WriteAsync(work, ct);
    public bool TryWrite(OutboxWork work) => _inner.TryWrite(work);
    public void Complete() => _inner.Complete();
    public bool IsInFlight(Guid messageId) => _inner.IsInFlight(messageId);
    public void RemoveInFlight(Guid messageId) => _inner.RemoveInFlight(messageId);
    public void ClearInFlight() => _inner.ClearInFlight();
    public event Action? OnNewWorkAvailable {
      add => _inner.OnNewWorkAvailable += value;
      remove => _inner.OnNewWorkAvailable -= value;
    }
    public void SignalNewWorkAvailable() => _inner.SignalNewWorkAvailable();
    public event Action? OnNewPerspectiveWorkAvailable {
      add {
        lock (_gate) {
          _onPerspective += value;
        }
        PerspectiveSubscribed.TrySetResult();
      }
      remove {
        lock (_gate) {
          _onPerspective -= value;
        }
      }
    }
    public void SignalNewPerspectiveWorkAvailable() {
      Action? handlers;
      lock (_gate) {
        handlers = _onPerspective;
      }
      handlers?.Invoke();
    }
    public bool ShouldRenewLease(Guid messageId) => _inner.ShouldRenewLease(messageId);
  }

  /// <summary>
  /// A listener whose subscription does not return until the test releases it, so ExecuteAsync can be held between
  /// adding its handler and anything it does after.
  /// </summary>
  private sealed class HeldSubscribeNotificationListener : IWorkNotificationListener, IDisposable {
    private readonly ManualResetEventSlim _release = new(initialState: false);
    private readonly Lock _gate = new();
    private Action<WorkSignalCategory>? _onSignal;
    /// <summary>How many handlers are attached now.</summary>
    public int SubscriberCount {
      get {
        lock (_gate) {
          return _onSignal?.GetInvocationList().Length ?? 0;
        }
      }
    }
    public bool IsHealthy => true;
    public DateTimeOffset? LastSignalAt => null;
    /// <summary>Completes once the worker has entered the subscription and is held there.</summary>
    public TaskCompletionSource Subscribing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public event Action<WorkSignalCategory>? OnSignal {
      add {
        lock (_gate) {
          _onSignal += value;
        }
        Subscribing.TrySetResult();
        _release.Wait();
      }
      remove {
        lock (_gate) {
          _onSignal -= value;
        }
      }
    }
    public event Action<bool>? OnHealthChanged { add { /* the fake never raises this event */ } remove { /* the fake never raises this event */ } }
    public void ReleaseSubscribe() => _release.Set();
    public void Dispose() => _release.Dispose();
  }

  // ============================================================
  // Helpers
  // ============================================================

  private static OrphanedLifecycleEvent _orphan() {
    var eventId = Guid.CreateVersion7();
    var envelope = new MessageEnvelope<System.Text.Json.JsonElement> {
      MessageId = new MessageId(eventId),
      Payload = System.Text.Json.JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    };
    return new OrphanedLifecycleEvent(eventId, Guid.CreateVersion7(), envelope);
  }

  private sealed record Fixture(
    PerspectiveWorker Worker,
    PerspectiveWorkerTestHarness Harness,
    StartupCoordinator Coordinator,
    SpyLifecycleCoordinator LifecycleCoordinator);

  private static Fixture _build(
      StartupCoordinator coordinator,
      IPerspectiveRunnerRegistry registry,
      PerspectiveWorkerOptions? options = null,
      PerspectiveRewindOptions? rewindOptions = null,
      SpyLifecycleCoordinator? lifecycleCoordinator = null,
      IWorkNotificationListener? notificationListener = null,
      PerspectiveMetrics? metrics = null,
      bool registerLifecycleCoordinator = true,
      Microsoft.Extensions.Logging.ILogger<PerspectiveWorker>? logger = null,
      IWorkChannelWriter? workChannelWriter = null,
      Whizbang.Core.Startup.IDutyElector? dutyElector = null,
      bool registerDutyElector = true,
      int? lifecycleCompletionRetentionDays = null) {
    var harness = new PerspectiveWorkerTestHarness();
    var lifecycle = lifecycleCoordinator ?? new SpyLifecycleCoordinator();
    var instanceProvider = new InstanceProvider();

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    if (dutyElector is not null) {
      services.AddSingleton(dutyElector);
    }
    if (!registerDutyElector) {
      services.RemoveAll<Whizbang.Core.Startup.IDutyElector>();
    }
    if (lifecycleCompletionRetentionDays is { } days) {
      services.Configure<MaintenanceWorkerOptions>(o => o.LifecycleCompletionRetentionDays = days);
    }
    if (registerLifecycleCoordinator) {
      services.AddSingleton<ILifecycleCoordinator>(lifecycle);
    }
    services.AddSingleton(registry);
    services.AddSingleton<IServiceInstanceProvider>(instanceProvider);
    services.AddLogging();
    var sp = services.BuildServiceProvider();

    var worker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(options ?? new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 1_000_000,
        MaxConcurrentDrainConsumers = 1,
      }),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new BatchedCompletionStrategy(),
      eventTypeProvider: sp.GetRequiredService<IEventTypeProvider>(),
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: new SyncEventTracker(),
      logger: logger ?? NullLogger<PerspectiveWorker>.Instance,
      snapshotStore: NullPerspectiveSnapshotStore.Instance,
      streamLocker: NullPerspectiveStreamLocker.Instance,
      streamLockOptions: Options.Create(new PerspectiveStreamLockOptions()),
      streamAffinityOptions: Options.Create(new PerspectiveStreamAffinityOptions()),
      processedEventCacheObserver: NullProcessedEventCacheObserver.Instance,
      workChannelWriter: workChannelWriter ?? new WorkChannelWriter(),
      rewindOptions: (rewindOptions is null ? null : Options.Create(rewindOptions)) ?? Options.Create(new PerspectiveRewindOptions()) ?? Options.Create(new PerspectiveRewindOptions()) ?? Options.Create(new PerspectiveRewindOptions()),
      perspectiveChannelWriter: harness.ChannelWriter,
      perspectiveCompletionChannel: harness.CompletionCapture,
      failureChannel: harness.FailureCapture,
      leaseRenewalChannel: harness.LeaseRenewalCapture,
      perspectiveDrainChannel: harness.DrainChannel,
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      perspectiveNotificationListener: notificationListener ?? new NoOpWorkNotificationListener(),
      governor: PerspectiveWorker.CreateDefaultGovernor((Options.Create(options ?? new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 1_000_000,
        MaxConcurrentDrainConsumers = 1,
      })).Value),
      metrics: metrics);
    return new Fixture(worker, harness, coordinator, lifecycle);
  }

  private static readonly LifecycleStage[] _postLifecycleReplayStages = [
    LifecycleStage.PostAllPerspectivesDetached,
    LifecycleStage.PostAllPerspectivesInline,
    LifecycleStage.PostLifecycleDetached,
    LifecycleStage.PostLifecycleInline,
  ];

  // ============================================================
  // Orphaned-lifecycle reconciliation
  // ============================================================

  [Test]
  [Timeout(1800000)]
  public async Task Startup_OrphanedLifecycles_ReplaysTerminalStagesAndRecordsCompletionAsync(CancellationToken cancellationToken) {
    var orphan1 = _orphan();
    var orphan2 = _orphan();
    var coordinator = new StartupCoordinator { Orphans = [orphan1, orphan2] };
    var fx = _build(coordinator, _registryWithOnePerspective());

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.WaitForRecordedCompletionsAsync(2, cancellationToken);

    await Assert.That(coordinator.RecordedLifecycleCompletions).Contains(orphan1.EventId)
      .Because("Every orphaned event must get a durable completion marker after replay, or the next restart replays it again.");
    await Assert.That(coordinator.RecordedLifecycleCompletions).Contains(orphan2.EventId)
      .Because("Every orphaned event must get a durable completion marker after replay, or the next restart replays it again.");
    await Assert.That(fx.LifecycleCoordinator.AdvancedByEvent[orphan1.EventId])
      .IsEquivalentTo(_postLifecycleReplayStages)
      .Because("Reconciliation must replay exactly the four terminal stages (PostAllPerspectives + PostLifecycle, Detached then Inline) that the crash skipped.");
    await Assert.That(fx.LifecycleCoordinator.AdvancedByEvent[orphan2.EventId])
      .IsEquivalentTo(_postLifecycleReplayStages)
      .Because("Each orphan gets its own full replay.");
    await Assert.That(coordinator.CapturedWindow)
      .IsEqualTo(new OrphanedLifecycleWindow(coordinator.DatabaseTime.AddHours(-24), coordinator.DatabaseTime))
      .Because("a service down for longer than half an hour lost the terminal stages of what it left unfinished (#3335)");
    await Assert.That(coordinator.CapturedPerspectivesMap!.ContainsKey(ORPHAN_EVENT_TYPE)).IsTrue()
      .Because("The registry-derived event-type → perspectives map drives the orphan query.");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Startup_OrphanReplay_EndsEveryReplayedEventsTracking_WhetherItsStagesSucceedOrThrowAsync(CancellationToken cancellationToken) {
    var poisoned = _orphan();
    var healthy = _orphan();
    var coordinator = new StartupCoordinator { Orphans = [poisoned, healthy] };
    var lifecycle = new SpyLifecycleCoordinator();
    lifecycle.ThrowOnAdvanceFor.Add(poisoned.EventId);
    var fx = _build(coordinator, _registryWithOnePerspective(), lifecycleCoordinator: lifecycle);

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await lifecycle.WaitForAbandonedAsync(2, cancellationToken);

    await Assert.That(lifecycle.Abandoned).Contains(healthy.EventId)
      .Because("a replayed lifecycle that completed ends its tracking; nothing else would (#1797)");
    await Assert.That(lifecycle.Abandoned).Contains(poisoned.EventId)
      .Because("a replay that failed ends its tracking too; the missing durable marker brings it back next startup");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Startup_OrphanReplayThrowsForOneEvent_ContinuesWithRemainingOrphansAsync(CancellationToken cancellationToken) {
    var poisoned = _orphan();
    var healthy = _orphan();
    var coordinator = new StartupCoordinator { Orphans = [poisoned, healthy] };
    var lifecycle = new SpyLifecycleCoordinator();
    lifecycle.ThrowOnAdvanceFor.Add(poisoned.EventId);
    var fx = _build(coordinator, _registryWithOnePerspective(), lifecycleCoordinator: lifecycle);

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.WaitForRecordedCompletionsAsync(1, cancellationToken);

    await Assert.That(coordinator.RecordedLifecycleCompletions).Contains(healthy.EventId)
      .Because("Per-orphan error isolation: a poisoned orphan must not block replay of the remaining orphans.");
    await Assert.That(coordinator.RecordedLifecycleCompletions.Contains(poisoned.EventId)).IsFalse()
      .Because("A failed replay must NOT record completion — the next startup retries it.");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(60000)]
  public async Task Startup_LargeOrphanBacklog_DrainsInBoundedPassesAsync(CancellationToken cancellationToken) {
    // A backlog larger than one pass's cap must drain through REPEATED bounded passes — one
    // capped query + one capped replay batch per pass — instead of a single unbounded scan
    // that can stall the host past its liveness budget on a large store (and every probe kill
    // orphans MORE lifecycles, making that loop self-sustaining).
    var fullBatch = Enumerable.Range(0, 100).Select(_ => _orphan()).ToList();
    var tailBatch = new List<OrphanedLifecycleEvent> { _orphan(), _orphan(), _orphan() };
    var coordinator = new StartupCoordinator();
    coordinator.OrphanBatches.Enqueue(fullBatch);
    coordinator.OrphanBatches.Enqueue(tailBatch);
    var fx = _build(coordinator, _registryWithOnePerspective());

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.WaitForRecordedCompletionsAsync(103, cancellationToken);

    await Assert.That(coordinator.OrphanQueryCount).IsEqualTo(2)
      .Because("the replay asks for pages until one says there is no next page");
    await Assert.That(coordinator.CapturedPositions.ToArray())
      .IsEquivalentTo(new OrphanedLifecyclePosition?[] { null, new(coordinator.CapturedWindow!.Value.From, fullBatch[^1].EventId) })
      .Because("each page starts after the one before, so an event that fails again does not hold the replay on one page");
    await Assert.That(coordinator.CapturedMaxOrphans).IsEqualTo(100)
      .Because("the cap belongs in the query — fetching an unbounded orphan set to replay a " +
               "bounded batch is the same stall one layer down.");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Startup_NoPerspectivesRegistered_SkipsOrphanReconciliationAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator();
    var fx = _build(coordinator, new Registry([]));

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    // The replay is started before the rewind scan, so reaching the scan means there is a replay to wait for.
    await coordinator.WaitForRewindQueriesAsync(1, cancellationToken);
    await fx.Worker.LifecycleReplay.WaitAsync(cancellationToken);

    await Assert.That(coordinator.OrphanQueryCalled.Task.IsCompleted).IsFalse()
      .Because("With no registered perspectives there is no perspectives-per-event map, so the orphan query must never run.");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Startup_OrphanQueryThrows_StartupContinuesToRewindScanAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator { ThrowOnOrphanQuery = true };
    var fx = _build(coordinator, _registryWithOnePerspective());

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.OrphanQueryCalled.Task.WaitAsync(cancellationToken);
    await coordinator.WaitForRewindQueriesAsync(1, cancellationToken);

    await Assert.That(fx.Worker.ExecuteTask!.IsFaulted).IsFalse()
      .Because("Reconciliation is best-effort: a failed orphan query must be swallowed so the worker still starts.");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  // ============================================================
  // Startup rewind scan
  // ============================================================

  [Test]
  [Timeout(30000)]
  public async Task Startup_RewindScanClean_QueriesExactlyOnceAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator();  // queue empty → every query returns []
    var fx = _build(coordinator, _registryWithOnePerspective());

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.WaitForRewindQueriesAsync(1, cancellationToken);

    // Prove the scan finished (worker reached the channel loop) by pushing a drain cycle through.
    var cycleDone = new SemaphoreSlim(0, int.MaxValue);
    fx.Worker.OnBatchCycleComplete += () => cycleDone.Release();
    await fx.Harness.EnqueueDrainStreamAsync(Guid.CreateVersion7(), cts.Token);
    await cycleDone.WaitAsync(cancellationToken);

    await Assert.That(coordinator.RewindQueryCount).IsEqualTo(1)
      .Because("A clean scan (zero RewindRequired cursors) must return after one query — no blocking re-poll loop.");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Startup_RewindScanBackgroundMode_DoesNotRepollAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator();
    coordinator.RewindResults.Enqueue([
      new RewindCursorInfo(Guid.CreateVersion7(), "Test.Perspectives.OrderPerspective", null, Guid.CreateVersion7())
    ]);
    var fx = _build(coordinator, _registryWithOnePerspective(),
      rewindOptions: new PerspectiveRewindOptions { StartupRewindMode = RewindStartupMode.Background });

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.WaitForRewindQueriesAsync(1, cancellationToken);

    var cycleDone = new SemaphoreSlim(0, int.MaxValue);
    fx.Worker.OnBatchCycleComplete += () => cycleDone.Release();
    await fx.Harness.EnqueueDrainStreamAsync(Guid.CreateVersion7(), cts.Token);
    await cycleDone.WaitAsync(cancellationToken);

    await Assert.That(coordinator.RewindQueryCount).IsEqualTo(1)
      .Because("Background mode logs the pending rewinds and hands them to the normal channel loop — it must NOT block startup re-polling.");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Startup_RewindScanBlockingMode_StartsConsumersAndHoldsOnlyTheBarrierAsync(CancellationToken cancellationToken) {
    // #2214: the Blocking scan used to re-query the whole cursor table before any consumer loop had started, so it ran
    // its full wait for rewinds only a consumer loop performs. Now the loops start at once; the read-model barrier alone
    // waits for the scan-time cursors (PerspectiveWorkerStartupRewindBarrierTests covers how it opens).
    var coordinator = new StartupCoordinator();
    coordinator.RewindResults.Enqueue([
      new RewindCursorInfo(Guid.CreateVersion7(), "Test.Perspectives.OrderPerspective", null, Guid.CreateVersion7())
    ]);
    var fx = _build(coordinator, _registryWithOnePerspective(),
      rewindOptions: new PerspectiveRewindOptions { StartupRewindMode = RewindStartupMode.Blocking });

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.WaitForRewindQueriesAsync(1, cancellationToken);

    var cycleDone = new SemaphoreSlim(0, int.MaxValue);
    fx.Worker.OnBatchCycleComplete += () => cycleDone.Release();
    await fx.Harness.EnqueueDrainStreamAsync(Guid.CreateVersion7(), cts.Token);
    await cycleDone.WaitAsync(cancellationToken);

    await Assert.That(fx.Worker.StartupScanComplete.IsCompleted).IsFalse()
      .Because("the flagged cursor has not cleared, so lens reads stay held while work flows");
    await Assert.That(coordinator.RewindQueryCount).IsEqualTo(1)
      .Because("the whole cursor table is scanned once; the wait never re-scans it");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Startup_RewindScanDisabled_NeverQueriesAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator();
    var fx = _build(coordinator, _registryWithOnePerspective(),
      rewindOptions: new PerspectiveRewindOptions { StartupScanEnabled = false });

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);

    var cycleDone = new SemaphoreSlim(0, int.MaxValue);
    fx.Worker.OnBatchCycleComplete += () => cycleDone.Release();
    await fx.Harness.EnqueueDrainStreamAsync(Guid.CreateVersion7(), cts.Token);
    // The worker must reach the channel loop without running the scan.
    await cycleDone.WaitAsync(cancellationToken);

    await Assert.That(coordinator.RewindQueryCount).IsEqualTo(0)
      .Because("StartupScanEnabled=false must skip the rewind query entirely.");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Startup_RewindScanThrows_WorkerStillProcessesWorkAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator { ThrowOnRewindQuery = true };
    var fx = _build(coordinator, _registryWithOnePerspective());

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.WaitForRewindQueriesAsync(1, cancellationToken);

    var cycleDone = new SemaphoreSlim(0, int.MaxValue);
    fx.Worker.OnBatchCycleComplete += () => cycleDone.Release();
    await fx.Harness.EnqueueDrainStreamAsync(Guid.CreateVersion7(), cts.Token);
    // The startup scan is best-effort: a thrown scan must be swallowed and the channel loop must still process work.
    await cycleDone.WaitAsync(cancellationToken);
    await Assert.That(fx.Worker.ExecuteTask!.IsFaulted).IsFalse()
      .Because("A failed startup scan must not fault the worker.");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  // ============================================================
  // Periodic statistics + stale-tracking cleanup
  // ============================================================

  [Test]
  [Timeout(300000)]
  public async Task Maintenance_StatisticsGatherAtSixtyCycles_SurvivesFailureAndFiresAgainAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator { ThrowOnFirstGatherStatistics = true };
    var lifecycle = new SpyLifecycleCoordinator { CleanupReturnValue = 3 };
    var fx = _build(coordinator, _registryWithOnePerspective(),
      options: new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 1_000_000,
        MaxConcurrentDrainConsumers = 1,
        DrainBatcher = new SlidingWindowBatcherOptions {
          MaxSize = 1,  // one drain stream per cycle → 1 cycle per enqueued id
          SlidingWindow = TimeSpan.FromMilliseconds(1),
          MaxWait = TimeSpan.FromMilliseconds(1),
        },
      },
      lifecycleCoordinator: lifecycle);

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);

    // 121 one-stream cycles: statistics fire at cycle 60 (throws — must be swallowed)
    // and again at cycle 120 (succeeds — proves the loop survived the failure).
    for (var i = 0; i < 121; i++) {
      await fx.Harness.EnqueueDrainStreamAsync(Guid.CreateVersion7(), cts.Token);
    }
    await coordinator.WaitForGatherStatisticsAsync(2, cancellationToken);

    await Assert.That(coordinator.GatherStatisticsCount).IsEqualTo(2)
      .Because("Statistics gather every 60 batch cycles; 121 cycles → exactly two gathers (cycle 60 + cycle 120).");
    await Assert.That(fx.Worker.ExecuteTask!.IsFaulted).IsFalse()
      .Because("A throwing statistics gather is non-critical and must never take down the consumer loop.");
    await Assert.That(lifecycle.CleanupCalls).IsGreaterThanOrEqualTo(1)
      .Because("Stale-tracking cleanup runs every 10 batch cycles — 121 cycles must have triggered it.");
    await Assert.That(lifecycle.LastCleanupThreshold).IsEqualTo(TimeSpan.FromMinutes(5))
      .Because("Tracking older than 5 minutes is considered stale — the documented cleanup threshold.");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Maintenance_SixtyCyclesWithMetricsAndNoLifecycleCoordinator_PublishesThePendingCountAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator { PendingPerspectiveEvents = 42 };
    using var meterFactory = new TestMeterFactory();
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meterFactory));
    using var meters = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
    var fx = _build(coordinator, _registryWithOnePerspective(),
      options: new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 1_000_000,
        MaxConcurrentDrainConsumers = 1,
        DrainBatcher = new SlidingWindowBatcherOptions {
          MaxSize = 1,  // one drain stream per cycle → 1 cycle per enqueued id
          SlidingWindow = TimeSpan.FromMilliseconds(1),
          MaxWait = TimeSpan.FromMilliseconds(1),
        },
      },
      metrics: metrics,
      registerLifecycleCoordinator: false);

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);

    // 60 one-stream cycles. The stale-tracking cleanup runs at cycles 10 through 60 with no lifecycle
    // coordinator to clean; the statistics gather at cycle 60 runs after it in the same cycle, so reaching
    // the gather proves every cleanup before it passed.
    for (var i = 0; i < 60; i++) {
      await fx.Harness.EnqueueDrainStreamAsync(Guid.CreateVersion7(), cts.Token);
    }
    await coordinator.WaitForGatherStatisticsAsync(1, cancellationToken);
    await cts.CancelAsync();
    // The gauge is set after the gather returns, inside the same cycle: the body has to have finished.
    await fx.Worker.ExecuteTask!.WaitAsync(cancellationToken)
      .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(fx.Worker.ExecuteTask.IsFaulted).IsFalse()
      .Because("a host with no lifecycle coordinator has nothing stale to clean, which is not a failure");
    var pending = meters.GetByName("whizbang.perspective.pending_events");
    await Assert.That(pending).Count().IsEqualTo(1);
    await Assert.That(pending[0].Value).IsEqualTo(42d)
      .Because("the pending-events gauge publishes the count the periodic statistics gather returned");
  }

  /// <summary>
  /// A failed pending-events statistics query is reported, not swallowed (#1865): the loop keeps running, a warning
  /// names the query and what its failure leaves stale, and the failure is counted so a frozen gauge can be told apart
  /// from a real backlog.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task Maintenance_StatisticsGatherFails_WarnsNamingTheQuery_AndCountsTheFailureAsync(CancellationToken cancellationToken) {
    var coordinator = new StartupCoordinator { ThrowOnFirstGatherStatistics = true };
    using var meterFactory = new TestMeterFactory();
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meterFactory));
    using var meters = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
    var logger = new StatsCapturingLogger();
    var fx = _build(coordinator, _registryWithOnePerspective(),
      options: new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 1_000_000,
        MaxConcurrentDrainConsumers = 1,
        DrainBatcher = new SlidingWindowBatcherOptions {
          MaxSize = 1,  // one drain stream per cycle → 1 cycle per enqueued id
          SlidingWindow = TimeSpan.FromMilliseconds(1),
          MaxWait = TimeSpan.FromMilliseconds(1),
        },
      },
      metrics: metrics,
      logger: logger);

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    for (var i = 0; i < 60; i++) {
      await fx.Harness.EnqueueDrainStreamAsync(Guid.CreateVersion7(), cts.Token);
    }
    await coordinator.WaitForGatherStatisticsAsync(1, cancellationToken);
    await cts.CancelAsync();
    // The failure is handled after the gather throws, inside the same cycle: the loop has to have finished it.
    await fx.Worker.ExecuteTask!.WaitAsync(cancellationToken)
      .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(fx.Worker.ExecuteTask.IsFaulted).IsFalse()
      .Because("a failed statistics query is non-critical and must never take down the loop");
    var warnings = logger.Entries
      .Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("GatherStatisticsAsync"))
      .ToList();
    await Assert.That(warnings).Count().IsEqualTo(1)
      .Because("the failure is logged at warning, naming the query that failed");
    await Assert.That(warnings[0].Message).Contains("whizbang.perspective.pending_events")
      .Because("and the consequence: the gauge it feeds keeps its last value");
    await Assert.That(warnings[0].Exception).IsTypeOf<InvalidOperationException>();
    var failures = meters.GetByName("whizbang.perspective.pending_events_refresh_failures");
    await Assert.That(failures.Sum(m => m.Value)).IsEqualTo(1d)
      .Because("the failed refresh is counted, so the gauge's staleness is visible on a dashboard");
  }

  /// <summary>Records what the worker logs at Information and above, with the exception.</summary>
  private sealed class StatsCapturingLogger : Microsoft.Extensions.Logging.ILogger<PerspectiveWorker> {
    private readonly ConcurrentQueue<(Microsoft.Extensions.Logging.LogLevel Level, string Message, Exception? Exception)> _entries = new();
    public IReadOnlyList<(Microsoft.Extensions.Logging.LogLevel Level, string Message, Exception? Exception)> Entries => [.. _entries];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Information;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter) {
      if (IsEnabled(logLevel)) {
        _entries.Enqueue((logLevel, formatter(state, exception), exception));
      }
    }
  }

  // ============================================================
  // Orphan reconciliation: large backlogs, normal work and stop requests
  // ============================================================

  /// <summary>Everything in the window is replayed by one start, however much there is: 2,000 events was the most (#3335).</summary>
  [Test]
  [Timeout(60000)]
  public async Task Startup_ABacklogPastTheOldPassBudget_IsReplayedWholeByOneStartAsync(CancellationToken cancellationToken) {
    const int FULL_PAGES = 25;
    var coordinator = new StartupCoordinator();
    for (var page = 0; page < FULL_PAGES; page++) {
      coordinator.OrphanBatches.Enqueue([.. Enumerable.Range(0, 100).Select(_ => _orphan())]);
    }
    coordinator.OrphanBatches.Enqueue([_orphan()]);
    var fx = _build(coordinator, _registryWithOnePerspective());

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.WaitForRecordedCompletionsAsync((FULL_PAGES * 100) + 1, cancellationToken);

    await Assert.That(coordinator.OrphanQueryCount).IsEqualTo(FULL_PAGES + 1);

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// A replay still running holds up neither the rewind scan that opens the read models nor the consumer loops (#3335):
  /// with no cap on what one start replays, whatever waited for it could wait for hours.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task Startup_AReplayStillRunning_HoldsUpNeitherTheReadModelsNorTheConsumersAsync(CancellationToken cancellationToken) {
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var orphan = _orphan();
    var coordinator = new StartupCoordinator { OrphanQueryHold = hold.Task, Orphans = [orphan] };
    var channelWriter = new CountingWorkChannelWriter();
    var fx = _build(coordinator, _registryWithOnePerspective(), workChannelWriter: channelWriter);

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.OrphanQueryCalled.Task.WaitAsync(cancellationToken);
    await fx.Worker.StartupScanComplete.WaitAsync(cancellationToken);
    await channelWriter.PerspectiveSubscribed.Task.WaitAsync(cancellationToken);

    await Assert.That(coordinator.RecordedLifecycleCompletions).IsEmpty().Because("the replay is still held at its query");
    hold.SetResult();
    await coordinator.WaitForRecordedCompletionsAsync(1, cancellationToken);
    await Assert.That(coordinator.RecordedLifecycleCompletions).Contains(orphan.EventId);

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Startup_StopRequestedDuringOrphanReconciliation_RunsNoFurtherPassAsync(CancellationToken cancellationToken) {
    var fullBatch = Enumerable.Range(0, 100).Select(_ => _orphan()).ToList();
    using var cts = new CancellationTokenSource();
    // The stop arrives as the last orphan of the first full pass is recorded, between passes.
    var coordinator = new StartupCoordinator {
      OnRecordedCompletion = recorded => {
        if (recorded == fullBatch.Count) {
          cts.Cancel();
        }
      }
    };
    coordinator.OrphanBatches.Enqueue(fullBatch);
    coordinator.OrphanBatches.Enqueue([_orphan()]);
    var fx = _build(coordinator, _registryWithOnePerspective());

    await fx.Worker.StartAsync(cts.Token);
    await coordinator.WaitForRecordedCompletionsAsync(fullBatch.Count, cancellationToken);
    await fx.Worker.ExecuteTask!.WaitAsync(cancellationToken)
      .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(coordinator.OrphanQueryCount).IsEqualTo(1)
      .Because("the first page named a next one, which would ordinarily be read; the stop "
        + "request ends the replay between pages instead");
    await Assert.That(coordinator.RecordedLifecycleCompletions.Count).IsEqualTo(fullBatch.Count);

    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Startup_RewindScanOnDisposedServices_PropagatesRatherThanLoggingAScanErrorAsync(CancellationToken cancellationToken) {
    // An ObjectDisposedException means the host is tearing the container down. The scan's best-effort
    // catch is deliberately not for that: it would log a scan error for what is a shutdown.
    var coordinator = new StartupCoordinator { RewindQueryException = new ObjectDisposedException("service provider") };
    var fx = _build(coordinator, _registryWithOnePerspective());

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.WaitForRewindQueriesAsync(1, cancellationToken);

    await Assert.That(async () => await fx.Worker.ExecuteTask!.WaitAsync(cancellationToken))
      .Throws<ObjectDisposedException>()
      .Because("the startup scan swallows ordinary failures but lets disposal through");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task Startup_RewindScanCanceled_PropagatesRatherThanLoggingAScanErrorAsync(CancellationToken cancellationToken) {
    // The cancellation side of the scan's catch filter: a cancellation is a stop, not a failed scan, so
    // it must leave the worker instead of being swallowed and letting startup carry on into the loop.
    var coordinator = new StartupCoordinator { RewindQueryException = new OperationCanceledException("stop requested") };
    var fx = _build(coordinator, _registryWithOnePerspective());

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await coordinator.WaitForRewindQueriesAsync(1, cancellationToken);

    await Assert.That(async () => await fx.Worker.ExecuteTask!.WaitAsync(cancellationToken))
      .Throws<OperationCanceledException>()
      .Because("the startup scan swallows ordinary failures but lets cancellation through");
    await Assert.That(fx.Worker.ExecuteTask!.IsCanceled).IsTrue()
      .Because("a cancellation escaping the worker body settles it canceled, never faulted");

    await cts.CancelAsync();
    try { await fx.Worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }
  }

  // ============================================================
  // NOTIFY listener subscribe/unsubscribe
  // ============================================================

  [Test]
  [Timeout(30000)]
  public async Task NotificationListener_SubscribedOnStart_UnsubscribedOnStopAsync(CancellationToken cancellationToken) {
    var listener = new FakeNotificationListener();
    var coordinator = new StartupCoordinator();
    var fx = _build(coordinator, _registryWithOnePerspective(),
      options: new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 1_000_000,
        NotifyHealthyPollingIntervalMilliseconds = 1_000_000,
        MaxConcurrentDrainConsumers = 1,
      },
      notificationListener: listener);

    await Assert.That(listener.SubscriberCount).IsEqualTo(0)
      .Because("Construction must not subscribe — only a started worker listens.");

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await listener.Subscribed.Task.WaitAsync(cancellationToken);
    await Assert.That(listener.SubscriberCount).IsEqualTo(1)
      .Because("ExecuteAsync must hook the perspective NOTIFY signal so inserts wake the worker without polling.");

    // Non-perspective category must be ignored; back-to-back perspective signals must
    // coalesce (second Release lands on a full wake semaphore) — neither may throw.
    listener.Fire(WorkSignalCategory.Outbox);
    listener.Fire(WorkSignalCategory.Perspective);
    listener.Fire(WorkSignalCategory.Perspective);

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);

    await Assert.That(listener.SubscriberCount).IsEqualTo(0)
      .Because("StopAsync must unsubscribe the signal handler — a leaked handler would wake a dead worker and pin it in memory.");

    // Firing after stop must be a no-op (handler already detached).
    listener.Fire(WorkSignalCategory.Perspective);
  }

  /// <summary>
  /// The worker hooks the work channel's new-perspective-work event so a producer can wake it, and the channel writer is
  /// a singleton that outlives the worker (#2409). A stopped worker must take its handler off, or every later signal
  /// still reaches a dead worker and keeps it reachable.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task WorkChannelWriter_SubscribedWhileRunning_UnsubscribedOnStopAsync(CancellationToken cancellationToken) {
    var writer = new CountingWorkChannelWriter();
    var fx = _build(new StartupCoordinator(), _registryWithOnePerspective(),
      options: new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 1_000_000,
        NotifyHealthyPollingIntervalMilliseconds = 1_000_000,
        MaxConcurrentDrainConsumers = 1,
      },
      workChannelWriter: writer);

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    await writer.PerspectiveSubscribed.Task.WaitAsync(cancellationToken);
    await Assert.That(writer.PerspectiveSubscriberCount).IsEqualTo(1)
      .Because("the running worker listens for new perspective work on the channel writer");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);

    await Assert.That(writer.PerspectiveSubscriberCount).IsEqualTo(0)
      .Because("a stopped worker must leave no handler on the channel writer, which outlives it");
  }

  /// <summary>
  /// StopAsync can run while ExecuteAsync is still subscribing: the host runs ExecuteAsync on its own thread, so a stop
  /// that lands between the subscription and whatever records it must still leave no handler behind. The listener here
  /// holds ExecuteAsync inside the subscription until StopAsync has begun, which is that interleaving every time.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task NotificationListener_StopDuringSubscribe_LeavesNoHandlerAsync(CancellationToken cancellationToken) {
    using var listener = new HeldSubscribeNotificationListener();
    var fx = _build(new StartupCoordinator(), _registryWithOnePerspective(),
      options: new PerspectiveWorkerOptions {
        PollingIntervalMilliseconds = 1_000_000,
        NotifyHealthyPollingIntervalMilliseconds = 1_000_000,
        MaxConcurrentDrainConsumers = 1,
      },
      notificationListener: listener);

    using var cts = new CancellationTokenSource();
    await fx.Worker.StartAsync(cts.Token);
    // ExecuteAsync is now inside the subscription, held there.
    await listener.Subscribing.Task.WaitAsync(cancellationToken);

    var stopping = fx.Worker.StopAsync(CancellationToken.None);
    listener.ReleaseSubscribe();
    await stopping.WaitAsync(cancellationToken);

    await Assert.That(listener.SubscriberCount).IsEqualTo(0)
      .Because("a stop that lands while the worker is subscribing must still leave no handler on the listener");
  }
}
