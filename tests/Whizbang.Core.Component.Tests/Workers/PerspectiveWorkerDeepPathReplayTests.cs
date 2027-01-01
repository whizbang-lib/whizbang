// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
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
using Whizbang.Core.Tags;
using Whizbang.Core.Tracing;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Options;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Deep-path coverage for PerspectiveWorker's rewind replay-source selection
/// (channel path, ProcessingMode.Replay):
/// - When IPerspectiveReplayReader is registered, pending (IsNew) replay events are pulled
///   from it, deduped against the range-loaded set, and prepended to processedEvents.
/// - When it is NOT registered, the narrow trigger-only fallback loads the rewind trigger
///   envelope from the event store and prepends it.
/// </summary>
public class PerspectiveWorkerDeepPathReplayTests {

  private const string PERSPECTIVE = "Replay.DeepPerspective";

  [Test]
  [Timeout(30000)]
  public async Task Worker_RewindWithReplayReader_PrependsPendingReplayEventsOnceAsync(CancellationToken cancellationToken) {
    // Arrange — rewind-required cursor; the replay reader yields:
    //   1. a pending (IsNew) event below the cursor  → must be prepended
    //   2. the range-loaded event again (IsNew)      → deduped by the seen-set
    //   3. an already-completed event (IsNew=false)  → skipped
    var streamId = Guid.CreateVersion7();
    var pendingEventId = Guid.CreateVersion7();
    var completedEventId = Guid.CreateVersion7();
    var rangeLoadedEventId = Guid.CreateVersion7();
    var triggerEventId = pendingEventId;

    var coordinator = new ReplayWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = new PerspectiveCursorInfo {
      StreamId = streamId,
      PerspectiveName = PERSPECTIVE,
      LastEventId = rangeLoadedEventId,
      Status = PerspectiveProcessingStatus.RewindRequired,
      RewindTriggerEventId = triggerEventId
    };

    var rangeLoadedEnvelope = _envelope(rangeLoadedEventId, new ReplayDeepEvent("range"));
    var eventStore = new ReplayEventStore();
    eventStore.EnqueueResponse([rangeLoadedEnvelope]); // upcoming-events load
    eventStore.EnqueueResponse([rangeLoadedEnvelope]); // processed-events load

    var replayReader = new FakeReplayReader([
      new ReplayEventEnvelope(_envelope(pendingEventId, new ReplayDeepEvent("pending")), IsNew: true),
      new ReplayEventEnvelope(rangeLoadedEnvelope, IsNew: true),
      new ReplayEventEnvelope(_envelope(completedEventId, new ReplayDeepEvent("completed")), IsNew: false)
    ]);

    var runner = new ReplayRunner();
    var registry = new ReplayRegistry(PERSPECTIVE, runner, [typeof(ReplayDeepEvent)]);
    var invoker = new EventIdRecordingInvoker();

    var (worker, harness) = _createWorker(coordinator, eventStore, registry, invoker, replayReader);

    PerspectiveEventProcessedEvent? processedEvent = null;
    var processedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnPerspectiveEventProcessed += e => {
      processedEvent = e;
      processedSignal.TrySetResult();
    };

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueWorkAsync(_rewindWork(streamId), cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await processedSignal.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — the rewind ran, and processedEvents = pending (prepended) + range-loaded
    await Assert.That(runner.RewindCallCount).IsEqualTo(1);
    await Assert.That(processedEvent?.EventCount).IsEqualTo(2)
      .Because("The replay reader's IsNew pending event is prepended; duplicates and completed events are filtered");
    await Assert.That(processedEvent?.EventIds ?? []).IsEquivalentTo([pendingEventId, rangeLoadedEventId])
      .Because("the hook names the events the batch reported, so a listener can count distinct applies (#2237)");
    var postPerspectiveIds = invoker.EventIdsAtStage(LifecycleStage.PostPerspectiveInline);
    await Assert.That(postPerspectiveIds).Contains(pendingEventId)
      .Because("The pending replay event must flow through PostPerspective lifecycle");
    await Assert.That(postPerspectiveIds).Contains(rangeLoadedEventId);
    await Assert.That(postPerspectiveIds.Contains(completedEventId)).IsFalse()
      .Because("IsNew=false replay events were already handled in a prior pass");
  }

  [Test]
  [Timeout(30000)]
  public async Task Worker_RewindWithoutReplayReader_FallsBackToTriggerEnvelopeLookupAsync(CancellationToken cancellationToken) {
    // Arrange — no IPerspectiveReplayReader registered: the fallback loads events up to the
    // rewind trigger and prepends the trigger envelope when the range load missed it.
    var streamId = Guid.CreateVersion7();
    var triggerEventId = Guid.CreateVersion7();
    var rangeLoadedEventId = Guid.CreateVersion7();

    var coordinator = new ReplayWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = new PerspectiveCursorInfo {
      StreamId = streamId,
      PerspectiveName = PERSPECTIVE,
      LastEventId = rangeLoadedEventId,
      Status = PerspectiveProcessingStatus.RewindRequired,
      RewindTriggerEventId = triggerEventId
    };

    var rangeLoadedEnvelope = _envelope(rangeLoadedEventId, new ReplayDeepEvent("range"));
    var triggerEnvelope = _envelope(triggerEventId, new ReplayDeepEvent("trigger"));
    var eventStore = new ReplayEventStore();
    eventStore.EnqueueResponse([rangeLoadedEnvelope]);                  // upcoming-events load
    eventStore.EnqueueResponse([rangeLoadedEnvelope]);                  // processed-events load
    eventStore.EnqueueResponse([triggerEnvelope, rangeLoadedEnvelope]); // fallback up-to-trigger load

    var runner = new ReplayRunner();
    var registry = new ReplayRegistry(PERSPECTIVE, runner, [typeof(ReplayDeepEvent)]);
    var invoker = new EventIdRecordingInvoker();

    var (worker, harness) = _createWorker(coordinator, eventStore, registry, invoker, replayReader: null);

    PerspectiveEventProcessedEvent? processedEvent = null;
    var processedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnPerspectiveEventProcessed += e => {
      processedEvent = e;
      processedSignal.TrySetResult();
    };

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueWorkAsync(_rewindWork(streamId), cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await processedSignal.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — trigger envelope was found in the up-to-trigger range and prepended
    await Assert.That(runner.RewindCallCount).IsEqualTo(1);
    await Assert.That(eventStore.GetEventsBetweenCallCount).IsEqualTo(3)
      .Because("The fallback issues a third range query up to the rewind trigger event");
    await Assert.That(processedEvent?.EventCount).IsEqualTo(2);
    var postPerspectiveIds = invoker.EventIdsAtStage(LifecycleStage.PostPerspectiveInline);
    await Assert.That(postPerspectiveIds).Contains(triggerEventId)
      .Because("The rewind trigger must fire handlers even though the post-cursor range load missed it");
    await Assert.That(postPerspectiveIds).Contains(rangeLoadedEventId);
  }

  [Test]
  [Timeout(30000)]
  public async Task Worker_RewindWithoutReplayReader_TriggerAlreadyLoaded_IssuesNoTriggerLookupAsync(CancellationToken cancellationToken) {
    // Arrange — the post-cursor load already returned the rewind trigger, so the fallback has nothing to add.
    var streamId = Guid.CreateVersion7();
    var triggerEventId = Guid.CreateVersion7();

    var coordinator = new ReplayWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = new PerspectiveCursorInfo {
      StreamId = streamId,
      PerspectiveName = PERSPECTIVE,
      LastEventId = Guid.CreateVersion7(),
      Status = PerspectiveProcessingStatus.RewindRequired,
      RewindTriggerEventId = triggerEventId
    };

    var triggerEnvelope = _envelope(triggerEventId, new ReplayDeepEvent("trigger"));
    var eventStore = new ReplayEventStore();
    eventStore.EnqueueResponse([triggerEnvelope]); // upcoming-events load
    eventStore.EnqueueResponse([triggerEnvelope]); // processed-events load: the trigger is already in it

    var runner = new ReplayRunner();
    var registry = new ReplayRegistry(PERSPECTIVE, runner, [typeof(ReplayDeepEvent)]);
    var invoker = new EventIdRecordingInvoker();
    var (worker, harness) = _createWorker(coordinator, eventStore, registry, invoker, replayReader: null);

    var processedSignal = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnPerspectiveEventProcessed += e => processedSignal.TrySetResult(e.EventCount);

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueWorkAsync(_rewindWork(streamId), cts.Token);
    var processedCount = await processedSignal.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — no third range query, and the trigger fired handlers once
    await Assert.That(runner.RewindCallCount).IsEqualTo(1);
    await Assert.That(eventStore.GetEventsBetweenCallCount).IsEqualTo(2)
      .Because("a trigger the processed set already holds needs no lookup up to it");
    await Assert.That(processedCount).IsEqualTo(1)
      .Because("the trigger is not prepended a second time");
    await Assert.That(invoker.EventIdsAtStage(LifecycleStage.PostPerspectiveInline).Count(id => id == triggerEventId)).IsEqualTo(1);
  }

  [Test]
  [Timeout(30000)]
  public async Task Worker_RewindWithoutReplayReader_EventTypesUnavailable_SkipsTheTriggerLookupAsync(CancellationToken cancellationToken) {
    // Arrange — an event store is registered but no event types are: nothing can be deserialized, so the
    // fallback must not query the store for the trigger.
    var streamId = Guid.CreateVersion7();
    var triggerEventId = Guid.CreateVersion7();

    var coordinator = new ReplayWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = new PerspectiveCursorInfo {
      StreamId = streamId,
      PerspectiveName = PERSPECTIVE,
      LastEventId = Guid.CreateVersion7(),
      Status = PerspectiveProcessingStatus.RewindRequired,
      RewindTriggerEventId = triggerEventId
    };

    var eventStore = new ReplayEventStore();
    eventStore.EnqueueResponse([_envelope(triggerEventId, new ReplayDeepEvent("trigger"))]);

    var runner = new ReplayRunner();
    var registry = new ReplayRegistry(PERSPECTIVE, runner, [typeof(ReplayDeepEvent)]);
    var invoker = new EventIdRecordingInvoker();
    var (worker, harness) = _createWorker(
      coordinator, eventStore, registry, invoker, replayReader: null,
      eventTypeProvider: NullEventTypeProvider.Instance);

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueWorkAsync(_rewindWork(streamId), cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — the rewind ran, and the store was never asked for anything
    await Assert.That(runner.RewindCallCount).IsEqualTo(1);
    await Assert.That(eventStore.GetEventsBetweenCallCount).IsEqualTo(0)
      .Because("without event types no load can deserialize, the trigger lookup included");
    await Assert.That(invoker.EventIdsAtStage(LifecycleStage.PostPerspectiveInline).Count).IsEqualTo(0);
  }

  [Test]
  [Timeout(30000)]
  public async Task Worker_RewindWithReplayReader_AlreadyProcessedEventInProcessedSet_SuppressesTagsAndMarksNotNewAsync(
      CancellationToken cancellationToken) {
    // Arrange: stream holds an already-processed tagged event (historicalEventId) alongside a
    // newly arrived rewind trigger (triggerEventId). Even though both appear in processedEvents
    // loaded from the store, ClaimedGroups + PostPerspective lifecycle must preserve IsNew=false
    // for historicalEventId and skip tag processing for it while firing once for triggerEventId (#3129).
    var streamId = Guid.CreateVersion7();
    var historicalEventId = Guid.CreateVersion7();
    var triggerEventId = Guid.CreateVersion7();

    var coordinator = new ReplayWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = new PerspectiveCursorInfo {
      StreamId = streamId,
      PerspectiveName = PERSPECTIVE,
      LastEventId = null,
      Status = PerspectiveProcessingStatus.RewindRequired,
      RewindTriggerEventId = triggerEventId
    };

    var historicalEnvelope = _envelope(historicalEventId, new ReplayDeepEvent("historical"));
    var triggerEnvelope = _envelope(triggerEventId, new ReplayDeepEvent("trigger"));
    var eventStore = new ReplayEventStore();
    eventStore.EnqueueResponse([historicalEnvelope, triggerEnvelope]); // upcoming-events load
    eventStore.EnqueueResponse([historicalEnvelope, triggerEnvelope]); // processed-events load

    var replayReader = new FakeReplayReader([
      new ReplayEventEnvelope(historicalEnvelope, IsNew: false),
      new ReplayEventEnvelope(triggerEnvelope, IsNew: true)
    ]);

    var runner = new ReplayRunner();
    var registry = new ReplayRegistry(PERSPECTIVE, runner, [typeof(ReplayDeepEvent)]);
    var invoker = new EventIdRecordingInvoker();
    var tagProcessor = new RecordingMessageTagProcessor();
    var (worker, harness) = _createWorker(
      coordinator, eventStore, registry, invoker, replayReader, tagProcessor: tagProcessor);

    var processedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnPerspectiveEventProcessed += _ => processedSignal.TrySetResult();

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueWorkAsync(_rewindWork(streamId), cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await processedSignal.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown */ }

    // Assert: direct PostPerspectiveInline tag processing runs ONLY for the new trigger event,
    // and both events propagate the expected IsNewEvent + ProcessingMode context.
    await Assert.That(tagProcessor.Calls.Count(c => c.Data == "historical")).IsEqualTo(0)
      .Because("already-processed historical events must not re-fire tag hooks during rewind");
    await Assert.That(tagProcessor.Calls.Count(c => c.Data == "trigger" && c.Stage == LifecycleStage.PostPerspectiveInline)).IsEqualTo(1)
      .Because("brand-new trigger events run their tag hook once");

    var historicalContext = invoker.ContextFor(historicalEventId, LifecycleStage.PostPerspectiveInline);
    await Assert.That(historicalContext).IsNotNull();
    await Assert.That(historicalContext!.IsNewEvent).IsFalse()
      .Because("ClaimedGroups must preserve IsNew=false from IPerspectiveReplayReader");
    await Assert.That(historicalContext.ProcessingMode).IsEqualTo(ProcessingMode.Replay);

    var triggerContext = invoker.ContextFor(triggerEventId, LifecycleStage.PostPerspectiveInline);
    await Assert.That(triggerContext).IsNotNull();
    await Assert.That(triggerContext!.IsNewEvent).IsTrue();
    await Assert.That(triggerContext.ProcessingMode).IsEqualTo(ProcessingMode.Replay);
  }

  [Test]
  [Arguments(ProcessingMode.Replay, false, true)]
  [Arguments(ProcessingMode.Rebuild, false, true)]
  [Arguments(ProcessingMode.Replay, true, false)]
  [Arguments(null, false, false)]
  public async Task ShouldSkipPostPerspectiveTags_RespectsProcessingModeAndIsNewAsync(
      ProcessingMode? mode, bool isNew, bool expectedSkip) {
    var eventId = Guid.CreateVersion7();
    var isNewMap = new Dictionary<Guid, bool> { [eventId] = isNew };

    var skip = PerspectiveWorker.ShouldSkipPostPerspectiveTags(mode, isNewMap, eventId);

    await Assert.That(skip).IsEqualTo(expectedSkip);
  }

  [Test]
  [Arguments(false, false, false)]
  [Arguments(false, true, true)]
  [Arguments(true, false, true)]
  [Arguments(true, true, true)]
  public async Task RecordBatchIsNew_PreservesTrueAcrossPerspectivesAndFalseWhenAllReplayedAsync(
      bool firstIsNew, bool secondIsNew, bool expectedFinal) {
    var map = new ConcurrentDictionary<Guid, bool>();
    var eventId = Guid.CreateVersion7();

    PerspectiveWorker.RecordBatchIsNew(map, eventId, firstIsNew);
    PerspectiveWorker.RecordBatchIsNew(map, eventId, secondIsNew);

    await Assert.That(map[eventId]).IsEqualTo(expectedFinal);
  }

  #region Test event + helpers

  private sealed record ReplayDeepEvent(string Data) : IEvent;

  private static PerspectiveWork _rewindWork(Guid streamId) => new() {
    WorkId = Guid.CreateVersion7(),
    StreamId = streamId,
    PerspectiveName = PERSPECTIVE,
    LastProcessedEventId = null,
    PartitionNumber = 1,
    Status = PerspectiveProcessingStatus.RewindRequired
  };

  private static MessageEnvelope<IEvent> _envelope(Guid eventId, IEvent payload) => new() {
    MessageId = new MessageId(eventId),
    Payload = payload,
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
  };

  private static (PerspectiveWorker Worker, PerspectiveWorkerTestHarness Harness) _createWorker(
      ReplayWorkCoordinator coordinator,
      ReplayEventStore eventStore,
      ReplayRegistry registry,
      IReceptorInvoker invoker,
      IPerspectiveReplayReader? replayReader,
      IEventTypeProvider? eventTypeProvider = null,
      IMessageTagProcessor? tagProcessor = null) {
    var instanceProvider = new FakeInstanceProvider();
    var harness = new PerspectiveWorkerTestHarness();

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IServiceInstanceProvider>(instanceProvider);
    services.AddSingleton<IEventStore>(eventStore);
    services.AddSingleton(invoker);
    if (replayReader is not null) {
      services.AddSingleton(replayReader);
    }
    if (tagProcessor is not null) {
      services.AddSingleton(tagProcessor);
    }
    services.AddLogging();
    var provider = services.BuildServiceProvider();

    var worker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(new PerspectiveWorkerOptions { PollingIntervalMilliseconds = 50 }),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new InstantCompletionStrategy(logger: NullLogger<InstantCompletionStrategy>.Instance),
      eventTypeProvider: eventTypeProvider ?? registry,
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
      governor: PerspectiveWorker.CreateDefaultGovernor((Options.Create(new PerspectiveWorkerOptions { PollingIntervalMilliseconds = 50 })).Value));
    return (worker, harness);
  }

  #endregion

  #region Fakes

  private sealed class FakeInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = Guid.CreateVersion7();
    public string ServiceName => "DeepPathReplayTest";
    public string HostName => "test-host";
    public int ProcessId => 4245;
    public ServiceInstanceInfo ToInfo() => new() {
      ServiceName = ServiceName,
      InstanceId = InstanceId,
      HostName = HostName,
      ProcessId = ProcessId
    };
  }

  private sealed class ReplayWorkCoordinator : IWorkCoordinator {
    private readonly TaskCompletionSource _firstCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Dictionary<(string PerspectiveName, Guid StreamId), PerspectiveCursorInfo> CursorOverrides { get; } = [];
    public Task FirstCompletion => _firstCompletion.Task;

    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) {
      _firstCompletion.TrySetResult();
      return Task.CompletedTask;
    }

    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) {
      if (CursorOverrides.TryGetValue((perspectiveName, streamId), out var cursor)) {
        return Task.FromResult<PerspectiveCursorInfo?>(cursor);
      }
      return Task.FromResult<PerspectiveCursorInfo?>(null);
    }
  }

  private sealed class ReplayEventStore : IEventStore {
    private readonly ConcurrentQueue<List<MessageEnvelope<IEvent>>> _responses = new();
    private int _getEventsBetweenCallCount;

    public int GetEventsBetweenCallCount => Volatile.Read(ref _getEventsBetweenCallCount);

    public void EnqueueResponse(List<MessageEnvelope<IEvent>> envelopes) => _responses.Enqueue(envelopes);

    public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(
        Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _getEventsBetweenCallCount);
      if (_responses.TryDequeue(out var next)) {
        return Task.FromResult(new List<MessageEnvelope<IEvent>>(next));
      }
      return Task.FromResult(new List<MessageEnvelope<IEvent>>());
    }

    public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) => [];
    public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull => Task.CompletedTask;
    public async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, long fromSequence, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      yield break;
    }
    public async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, Guid? fromEventId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      yield break;
    }
    public async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      yield break;
    }
    public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<TMessage>>());
    public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(-1L);
  }

  private sealed class ReplayRegistry(string registeredPerspectiveName, IPerspectiveRunner runner, IReadOnlyList<Type> eventTypes) : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) =>
      perspectiveName == registeredPerspectiveName ? runner : null;

    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() =>
      [new PerspectiveRegistrationInfo(
        registeredPerspectiveName,
        $"global::{registeredPerspectiveName}",
        "global::Test.ReplayDeepModel",
        [.. eventTypes.Select(TypeNameFormatter.Format)])];

    public IReadOnlyList<Type> GetEventTypes() => eventTypes;
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }

  private sealed class ReplayRunner : IPerspectiveRunner {
    private int _rewindCallCount;

    public int RewindCallCount => Volatile.Read(ref _rewindCallCount);
    public Type PerspectiveType => typeof(ReplayRunner);

    public Task<PerspectiveCursorCompletion> RunAsync(Guid streamId, string perspectiveName, Guid? lastProcessedEventId, CancellationToken cancellationToken = default) =>
      Task.FromResult(_completed(streamId, perspectiveName, lastProcessedEventId ?? Guid.Empty));

    public Task<PerspectiveCursorCompletion> RewindAndRunAsync(Guid streamId, string perspectiveName, Guid triggeringEventId, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _rewindCallCount);
      return Task.FromResult(_completed(streamId, perspectiveName, triggeringEventId));
    }

    public Task BootstrapSnapshotAsync(Guid streamId, string perspectiveName, Guid lastProcessedEventId, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;

    private static PerspectiveCursorCompletion _completed(Guid streamId, string perspectiveName, Guid lastEventId) => new() {
      StreamId = streamId,
      PerspectiveName = perspectiveName,
      LastEventId = lastEventId,
      Status = PerspectiveProcessingStatus.Completed
    };
  }

  private sealed class FakeReplayReader(IReadOnlyList<ReplayEventEnvelope> items) : IPerspectiveReplayReader {
    public async IAsyncEnumerable<ReplayEventEnvelope> ReadReplayEventsAsync(
        Guid streamId,
        string perspectiveName,
        int fromVersionExclusive,
        IReadOnlyCollection<Type> eventTypes,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken) {
      await Task.CompletedTask;
      foreach (var item in items) {
        yield return item;
      }
    }
  }

  private sealed class RecordingMessageTagProcessor : IMessageTagProcessor {
    private readonly Lock _lock = new();
    private readonly List<(string Data, LifecycleStage Stage)> _calls = [];

    public List<(string Data, LifecycleStage Stage)> Calls {
      get {
        lock (_lock) {
          return [.. _calls];
        }
      }
    }

    public ValueTask ProcessTagsAsync(
        object message,
        Type messageType,
        LifecycleStage stage,
        IScopeContext? scope = null,
        CancellationToken ct = default) {
      if (message is ReplayDeepEvent evt) {
        lock (_lock) {
          _calls.Add((evt.Data, stage));
        }
      }
      return ValueTask.CompletedTask;
    }
  }

  private sealed class EventIdRecordingInvoker : IReceptorInvoker {
    private readonly Lock _lock = new();
    private readonly List<(LifecycleStage Stage, Guid EventId, ILifecycleContext? Context)> _invocations = [];

    public List<Guid> EventIdsAtStage(LifecycleStage stage) {
      lock (_lock) {
        return [.. _invocations.Where(i => i.Stage == stage).Select(i => i.EventId)];
      }
    }

    public ILifecycleContext? ContextFor(Guid eventId, LifecycleStage stage) {
      lock (_lock) {
        return _invocations.FirstOrDefault(i => i.EventId == eventId && i.Stage == stage).Context;
      }
    }

    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      lock (_lock) {
        _invocations.Add((stage, envelope.MessageId.Value, context));
      }
      return ValueTask.CompletedTask;
    }
  }

  #endregion
}
