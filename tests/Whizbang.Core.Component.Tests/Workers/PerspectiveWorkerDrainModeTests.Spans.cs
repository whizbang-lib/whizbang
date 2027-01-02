// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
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
using Whizbang.Core.Tracing;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Options;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A drained perspective is traced like a claimed one (#3532): with the Perspectives component on, each stream and
/// perspective pair runs under a <c>Perspective {Name}</c> span in the trace of the message that stored its first
/// event, and the runner applies inside it, so the runner's <c>Apply</c> spans and summary tags belong to the
/// perspective and not to the worker's batch.
/// </summary>
/// <docs>operations/observability/tracing#perspective-spans</docs>
public partial class PerspectiveWorkerDrainModeTests {
  private const string DRAIN_PERSPECTIVE = "Test.DrainPerspective";

  [Test]
  [Timeout(30000)]
  [NotInParallel("WhizbangActivityListener")]
  public async Task DrainMode_PerspectivesComponentOn_RunsThePairUnderAPerspectiveSpanInTheEventsTraceAsync(CancellationToken cancellationToken) {
    var started = new ConcurrentBag<Activity>();
    using var listener = _listenToTracing(started);
    var traceId = ActivityTraceId.CreateFromString("0af7651916cd43dd8448eb211c80319c");
    var streamId = Guid.Parse("01940000-0000-7000-8000-0000000000a1");

    var registry = await _drainOnceAsync(
      streamId,
      new TracingOptions { Verbosity = TraceVerbosity.Normal, Components = TraceComponents.Perspectives },
      traceParent: $"00-{traceId.ToHexString()}-b7ad6b7169203331-01",
      cancellationToken);

    var span = started.SingleOrDefault(a => a.OperationName == $"Perspective {DRAIN_PERSPECTIVE}"
      && (string?)a.GetTagItem("whizbang.stream.id") == streamId.ToString());
    await Assert.That(span).IsNotNull()
      .Because("the Perspectives component is on, so a drained pair is traced as a claimed pair is");
    await Assert.That(span!.TraceId).IsEqualTo(traceId)
      .Because("the span joins the trace of the message that stored the pair's first event");
    await Assert.That(span.ParentSpanId.ToHexString()).IsEqualTo("b7ad6b7169203331");
    await Assert.That((string?)span.GetTagItem("whizbang.perspective.name")).IsEqualTo(DRAIN_PERSPECTIVE);
    await Assert.That(span.GetTagItem("whizbang.perspective.events_loaded")).IsEqualTo(1);
    await Assert.That(ReferenceEquals(registry.ActivityWhileApplying, span)).IsTrue()
      .Because("the runner applies inside the span, so its Apply spans and summary tags are the perspective's");
  }

  [Test]
  [Timeout(30000)]
  [NotInParallel("WhizbangActivityListener")]
  public async Task DrainMode_EventWithoutATraceParent_ParentsThePerspectiveSpanUnderTheBatchSpanAsync(CancellationToken cancellationToken) {
    var started = new ConcurrentBag<Activity>();
    using var listener = _listenToTracing(started);
    var streamId = Guid.Parse("01940000-0000-7000-8000-0000000000a2");

    await _drainOnceAsync(
      streamId,
      new TracingOptions { Verbosity = TraceVerbosity.Normal, Components = TraceComponents.Perspectives, EnableWorkerBatchSpans = true },
      traceParent: null,
      cancellationToken);

    var span = started.Single(a => a.OperationName == $"Perspective {DRAIN_PERSPECTIVE}"
      && (string?)a.GetTagItem("whizbang.stream.id") == streamId.ToString());
    // A span started with an explicit parent context names its parent by id, so the parent is found among the started.
    var parent = started.SingleOrDefault(a => a.SpanId == span.ParentSpanId && a.TraceId == span.TraceId);
    await Assert.That(parent?.OperationName).IsEqualTo("PerspectiveProcessWorker ProcessChannelBatch")
      .Because("an event that carries no trace leaves the span in the worker's own batch trace");
  }

  [Test]
  [Timeout(30000)]
  [NotInParallel("WhizbangActivityListener")]
  public async Task DrainMode_PerspectivesComponentOff_StartsNoPerspectiveSpanAsync(CancellationToken cancellationToken) {
    var started = new ConcurrentBag<Activity>();
    using var listener = _listenToTracing(started);
    var streamId = Guid.Parse("01940000-0000-7000-8000-0000000000a3");

    var registry = await _drainOnceAsync(
      streamId,
      new TracingOptions { Verbosity = TraceVerbosity.Normal, Components = TraceComponents.Lifecycle },
      traceParent: "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
      cancellationToken);

    await Assert.That(registry.RunWithEventsCallCount).IsEqualTo(1);
    await Assert.That(started.Any(a => a.OperationName == $"Perspective {DRAIN_PERSPECTIVE}"
      && (string?)a.GetTagItem("whizbang.stream.id") == streamId.ToString())).IsFalse();
    await Assert.That(registry.ActivityWhileApplying).IsNull();
  }

  private static ActivityListener _listenToTracing(ConcurrentBag<Activity> started) {
    // The source name is resolved before the listener is registered: ActivitySource's constructor asks every registered
    // listener, and a delegate reading Tracing.Name during the static initializer reads a field not yet assigned.
    var tracingSourceName = WhizbangActivitySource.Tracing.Name;
    var listener = new ActivityListener {
      ShouldListenTo = source => source.Name == tracingSourceName,
      Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
      ActivityStarted = started.Add,
    };
    ActivitySource.AddActivityListener(listener);
    return listener;
  }

  /// <summary>One stream with one event, drained once through a started worker, which is then stopped.</summary>
  private static async Task<DrainModePerspectiveRunnerRegistry> _drainOnceAsync(
      Guid streamId, TracingOptions tracing, string? traceParent, CancellationToken cancellationToken) {
    var coordinator = new DrainModeWorkCoordinator();
    var instanceProvider = new FakeServiceInstanceProvider();
    var registry = new DrainModePerspectiveRunnerRegistry();
    var harness = new PerspectiveWorkerTestHarness();
    var eventId = Guid.CreateVersion7();

    coordinator.StreamEventsToReturn = [
      new StreamEventData {
        StreamId = streamId,
        EventId = eventId,
        EventType = TypeNameFormatter.Format(typeof(DrainModeTestEvent)),
        EventData = JsonSerializer.Serialize(new DrainModeTestEvent("traced")),
        Metadata = null,
        Scope = null,
        EventWorkId = Guid.CreateVersion7()
      }
    ];
    var eventStore = new DrainModeEventStore {
      DeserializedEventsToReturn = [
        new MessageEnvelope<IEvent> {
          MessageId = new MessageId(eventId),
          Payload = new DrainModeTestEvent("traced"),
          Hops = [
            new MessageHop {
              Type = HopType.Current,
              Timestamp = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero),
              TraceParent = traceParent,
              ServiceInstance = instanceProvider.ToInfo()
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

    var workerOptions = Options.Create(new PerspectiveWorkerOptions { PollingIntervalMilliseconds = 50 });
    var worker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>(),
      options: workerOptions,
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(tracing),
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
      governor: PerspectiveWorker.CreateDefaultGovernor(workerOptions.Value));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.WaitForCompletionReportedAsync(cancellationToken);
    await cts.CancelAsync();
    // The worker's body, not StartAsync's task, which completes as soon as the body is queued.
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    return registry;
  }
}
