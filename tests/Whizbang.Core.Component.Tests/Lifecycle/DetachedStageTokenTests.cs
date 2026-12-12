// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Tests.Shutdown;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// #2661: a detached lifecycle stage outlives the dispatch that starts it, so it never runs on that dispatch's token.
/// The inbox worker took a default stopping token for "none given" and ran its detached stages on the dispatch's lease
/// instead; the lifecycle tracking, and the outbox drain, ran theirs on whatever token the caller held. A stage that
/// started after that token was canceled (the lease disposed when the dispatch returned, a caller's request ended) was
/// ended as if the host were stopping: the receptor never ran, and nothing was recorded or logged. A detached stage now
/// runs until the host stops, and a stage the host's stop ends is logged.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Lifecycle/LifecycleTrackingState.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <docs>fundamentals/lifecycle/lifecycle-stages</docs>
public partial class DetachedStageTokenTests {
  private sealed record TokenEvent(Guid Id) : IEvent;

  private static MessageEnvelope<TokenEvent> _eventEnvelope(Guid id) => new() {
    MessageId = MessageId.From(id),
    Payload = new TokenEvent(id),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
  };

  // With a host, the detached stages' grace period is zero: a stop cancels them at once (#2683 covers the grace itself)
  private static ServiceProvider _provider(IReceptorInvoker invoker, IHostApplicationLifetime? host = null) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:DetachedStages:ShutdownGracePeriod"] = "00:00:00" })
      .Build());
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddScoped(_ => invoker);
    services.AddScoped<IMessageContextAccessor, MessageContextAccessor>();
    if (host is not null) {
      services.AddSingleton(host);
    }
    return services.BuildServiceProvider();
  }

  private static bool _loggedStoppedStage(FakeLogCollector logs, LifecycleStage stage) =>
    logs.GetSnapshot().Any(r => r.Level == LogLevel.Information
      && r.Message.Contains(stage.ToString(), StringComparison.Ordinal)
      && r.Message.Contains("host is stopping", StringComparison.Ordinal));

  // ============================================================
  // Lifecycle tracking: every coordinator path (local dispatch, outbox publish, perspectives, transport receipt)
  // ============================================================

  [Test]
  public async Task Tracking_ADetachedStageWhoseCallersTokenIsCanceledAfterItStarted_RunsUncanceledAsync(CancellationToken cancellationToken) {
    var probe = new DetachedStageTokenProbe(LifecycleStage.PostLifecycleDetached);
    await using var provider = _provider(probe);
    var coordinator = new LifecycleCoordinator(NullLogger<LifecycleCoordinator>.Instance);
    Guid eventId = TrackedGuid.New();
    var tracking = coordinator.BeginTracking(LifecycleTrackingPath.LocalDispatch, eventId, _eventEnvelope(eventId),
      LifecycleStage.PostLifecycleDetached, MessageSource.Local);
    using var dispatch = new CancellationTokenSource();

    await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleDetached, provider, dispatch.Token);
    await probe.Started.Task.WaitAsync(cancellationToken);
    await dispatch.CancelAsync();
    probe.Release.SetResult();
    var handed = await probe.Finished.Task.WaitAsync(cancellationToken);

    await Assert.That(handed.IsCancellationRequested).IsFalse()
      .Because("the caller's token ends with the caller's call, and a detached stage outlives that call");
    await Assert.That(handed.CanBeCanceled).IsFalse()
      .Because("with no host to stop it, a detached stage never stops");
  }

  [Test]
  public async Task Tracking_ADetachedStageStartedWithAnAlreadyCanceledCallersToken_StillRunsAsync(CancellationToken cancellationToken) {
    var probe = DetachedStageTokenProbe.Released(LifecycleStage.PostAllPerspectivesDetached);
    await using var provider = _provider(probe);
    var coordinator = new LifecycleCoordinator(NullLogger<LifecycleCoordinator>.Instance);
    Guid eventId = TrackedGuid.New();
    var tracking = coordinator.BeginTracking(LifecycleTrackingPath.Perspective, eventId, _eventEnvelope(eventId),
      LifecycleStage.PostAllPerspectivesDetached, MessageSource.Local);
    using var dispatch = new CancellationTokenSource();
    await dispatch.CancelAsync();

    await tracking.AdvanceToAsync(LifecycleStage.PostAllPerspectivesDetached, provider, dispatch.Token);
    await tracking.DrainDetachedAsync();

    await Assert.That(probe.Finished.Task.IsCompletedSuccessfully).IsTrue()
      .Because("a stage the dispatch's token would have ended before it started still runs");
    await Assert.That((await probe.Finished.Task).IsCancellationRequested).IsFalse();
  }

  [Test]
  public async Task Tracking_UnderAHost_ADetachedStageRunsUntilTheHostStopsAsync(CancellationToken cancellationToken) {
    var probe = DetachedStageTokenProbe.Released(LifecycleStage.PostLifecycleDetached);
    using var stopping = new CancellationTokenSource();
    await using var provider = _provider(probe, new StoppingHostLifetime(stopping.Token));
    var coordinator = new LifecycleCoordinator(NullLogger<LifecycleCoordinator>.Instance);
    Guid eventId = TrackedGuid.New();
    var tracking = coordinator.BeginTracking(LifecycleTrackingPath.LocalDispatch, eventId, _eventEnvelope(eventId),
      LifecycleStage.PostLifecycleDetached, MessageSource.Local);

    await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleDetached, provider, CancellationToken.None);
    await tracking.DrainDetachedAsync();

    var handed = await probe.Finished.Task.WaitAsync(cancellationToken);
    await Assert.That(handed.IsCancellationRequested).IsFalse();
    await stopping.CancelAsync();
    await Assert.That(handed.IsCancellationRequested).IsTrue()
      .Because("a detached stage runs until the host stops (here with no grace period)");
  }

  [Test]
  public async Task Tracking_ADetachedStageTheHostsStopEnds_IsLoggedAsync(CancellationToken cancellationToken) {
    var probe = DetachedStageTokenProbe.Released(LifecycleStage.PostLifecycleDetached, throwWhenCanceled: true);
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();
    await using var provider = _provider(probe, new StoppingHostLifetime(stopping.Token));
    var logger = new FakeLogger<LifecycleCoordinator>();
    var coordinator = new LifecycleCoordinator(logger);
    Guid eventId = TrackedGuid.New();
    var tracking = coordinator.BeginTracking(LifecycleTrackingPath.LocalDispatch, eventId, _eventEnvelope(eventId),
      LifecycleStage.PostLifecycleDetached, MessageSource.Local);

    await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleDetached, provider, CancellationToken.None);
    await tracking.DrainDetachedAsync();

    await Assert.That(_loggedStoppedStage(logger.Collector, LifecycleStage.PostLifecycleDetached)).IsTrue()
      .Because("a detached stage the host's stop ended did not finish, and that is recorded rather than swallowed");
  }

  // ============================================================
  // Inbox dispatch
  // ============================================================

  private sealed class StageRegistryQuery(params LifecycleStage[] stages) : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => Array.IndexOf(stages, stage) >= 0;
    public bool HasInboxHandler(string messageType) => true;
    public bool HasAnyConsumer(string messageType) => true;
  }

  private sealed class RecordingFailureChannel : IFailureChannel {
    public ConcurrentQueue<MessageFailure> All { get; } = new();
    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      All.Enqueue(failure);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class NoOpCommitChannel : IInboxHandlerCommitChannel {
    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }

  private sealed class NoOpCompletionChannel : IOutboxCompletionChannel {
    public ValueTask EnqueueAsync(Guid outboxMessageId, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }

  private static MessageEnvelope<JsonElement> _jsonEnvelope(Guid id) => new() {
    MessageId = MessageId.From(id),
    Payload = JsonElement.Parse("{}"),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
  };

  private static InboxWork _inboxWork() {
    Guid id = TrackedGuid.New();
    return new InboxWork {
      MessageId = id,
      Envelope = _jsonEnvelope(id),
      MessageType = "System.Text.Json.JsonElement, System.Text.Json",
      StreamId = TrackedGuid.New(),
      PartitionNumber = 1,
      Status = MessageProcessingStatus.Stored,
    };
  }

  private static InboxDispatchWorker _inboxWorker(IServiceProvider sp, IReceptorRegistryQuery registry, IFailureChannel failures,
      ILogger<InboxDispatchWorker>? logger = null) => new(
    scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
    instanceProvider: sp.GetRequiredService<IServiceInstanceProvider>(),
    inboxChannelWriter: new InboxChannelWriter(),
    handlerCommitChannel: new NoOpCommitChannel(),
    failureChannel: failures,
    options: Options.Create(new InboxDispatchWorkerOptions()),
    coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
    logger: logger ?? NullLogger<InboxDispatchWorker>.Instance,
    integrityOptions: Options.Create(new StreamIntegrityOptions()),
    lifecycleMessageDeserializer: new PassThroughLifecycleDeserializer(),
    leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
    leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
    receptorRegistry: registry,
    discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance,
      new System.Diagnostics.Metrics.Meter("detached-token-test"), Options.Create(new RoutingOptions()),
      new EventMarkerResolver(NullMessageTypeCatalog.Instance), Options.Create(new RetiredEventTypesOptions()), NullMessageTypeCatalog.Instance),
    runtimeReceptorRegistry: NullReceptorRegistry.Instance,
    deadLetterStore: NullDeadLetterStore.Instance,
    generationProvider: new DefaultGenerationProvider(),
    claimOptions: Options.Create(new ClaimWorkerOptions()));

  [Test]
  public async Task Inbox_ADispatchWithoutAStoppingToken_RunsADetachedStageThatStartsAfterTheDispatchReturnedAsync(CancellationToken cancellationToken) {
    var probe = new DetachedStageTokenProbe(LifecycleStage.PostInboxDetached);
    await using var provider = _provider(probe);
    var failures = new RecordingFailureChannel();
    var worker = _inboxWorker(provider, new StageRegistryQuery(LifecycleStage.PostInboxDetached), failures);

    // The issue's case: a default stopping token, and the dispatch (and its lease) over before the stage goes on
    await worker.ProcessOneInnerAsync(_inboxWork(), CancellationToken.None);
    probe.Release.SetResult();
    await worker.DetachedWork.DrainAsync(cancellationToken);

    await Assert.That(probe.Finished.Task.IsCompletedSuccessfully).IsTrue()
      .Because("a default stopping token means the stage never stops, not that it stops with the dispatch's lease");
    await Assert.That((await probe.Finished.Task).IsCancellationRequested).IsFalse();
    await Assert.That(failures.All).IsEmpty();
  }

  [Test]
  public async Task Inbox_ADetachedStageGivenNoDetachedToken_NeverRunsOnTheDispatchsTokenAsync(CancellationToken cancellationToken) {
    var probe = DetachedStageTokenProbe.Released(LifecycleStage.PreInboxDetached);
    await using var provider = _provider(probe);
    var worker = _inboxWorker(provider, new StageRegistryQuery(LifecycleStage.PreInboxDetached), new RecordingFailureChannel());
    var work = _inboxWork();
    using var lease = new CancellationTokenSource();
    await lease.CancelAsync();

    await worker.InvokeInboxLifecycleStageAsync(work, work.Envelope, probe,
      LifecycleStage.PreInboxDetached, LifecycleStage.PreInboxInline, "PreInbox", lease.Token);
    await worker.DetachedWork.DrainAsync(cancellationToken);

    await Assert.That(probe.Finished.Task.IsCompletedSuccessfully).IsTrue()
      .Because("the dispatch's token is the lease, which is canceled when the dispatch returns");
    await Assert.That((await probe.Finished.Task).CanBeCanceled).IsFalse();
  }

  [Test]
  public async Task Inbox_ADetachedStageGivenTheStoppingToken_RunsOnItAsync(CancellationToken cancellationToken) {
    var probe = DetachedStageTokenProbe.Released(LifecycleStage.PostInboxDetached);
    await using var provider = _provider(probe);
    var worker = _inboxWorker(provider, new StageRegistryQuery(LifecycleStage.PostInboxDetached), new RecordingFailureChannel());
    var work = _inboxWork();
    using var stopping = new CancellationTokenSource();

    await worker.InvokeInboxLifecycleStageAsync(work, work.Envelope, probe,
      LifecycleStage.PostInboxDetached, LifecycleStage.PostInboxInline, "PostInbox", CancellationToken.None, stopping.Token);
    await worker.DetachedWork.DrainAsync(cancellationToken);

    await Assert.That(await probe.Finished.Task).IsEqualTo(stopping.Token);
  }

  [Test]
  public async Task Inbox_ADetachedStageTheWorkersStopEnds_IsLoggedAndIsNoFailureAsync(CancellationToken cancellationToken) {
    var probe = DetachedStageTokenProbe.Released(LifecycleStage.PostInboxDetached, throwWhenCanceled: true);
    await using var provider = _provider(probe);
    var failures = new RecordingFailureChannel();
    var logger = new FakeLogger<InboxDispatchWorker>();
    var worker = _inboxWorker(provider, new StageRegistryQuery(LifecycleStage.PostInboxDetached), failures, logger);
    var work = _inboxWork();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await worker.InvokeInboxLifecycleStageAsync(work, work.Envelope, probe,
      LifecycleStage.PostInboxDetached, LifecycleStage.PostInboxInline, "PostInbox", CancellationToken.None, stopping.Token);
    await worker.DetachedWork.DrainAsync(cancellationToken);

    await Assert.That(_loggedStoppedStage(logger.Collector, LifecycleStage.PostInboxDetached)).IsTrue()
      .Because("a stage started while the worker stops does not run, and that is recorded");
    await Assert.That(failures.All).IsEmpty()
      .Because("a stage the stop ended is not a message that failed");
  }

  [Test]
  public async Task Inbox_AnImmediateDetachedStageTheWorkersStopEnds_IsLoggedAsync(CancellationToken cancellationToken) {
    var probe = DetachedStageTokenProbe.Released(LifecycleStage.ImmediateDetached, throwWhenCanceled: true);
    await using var provider = _provider(probe);
    var logger = new FakeLogger<InboxDispatchWorker>();
    // No PostInboxDetached receptor: ImmediateDetached starts on its own, after the inline stage
    var worker = _inboxWorker(provider, new StageRegistryQuery(LifecycleStage.PostInboxInline), new RecordingFailureChannel(), logger);
    var work = _inboxWork();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await worker.InvokeInboxLifecycleStageAsync(work, work.Envelope, probe,
      LifecycleStage.PostInboxDetached, LifecycleStage.PostInboxInline, "PostInbox", CancellationToken.None, stopping.Token);
    await worker.DetachedWork.DrainAsync(cancellationToken);

    await Assert.That(_loggedStoppedStage(logger.Collector, LifecycleStage.ImmediateDetached)).IsTrue();
  }

  // ============================================================
  // Outbox drain
  // ============================================================

  private static OutboxDrainWorker _outboxDrainWorker(IServiceProvider sp, IFailureChannel failures, ILogger<OutboxDrainWorker>? logger = null) {
    var options = new OutboxDrainWorkerOptions { Enabled = true };
    return new OutboxDrainWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: sp.GetRequiredService<IServiceInstanceProvider>(),
      drainChannel: new OutboxDrainChannel(),
      completionChannel: new NoOpCompletionChannel(),
      failureChannel: failures,
      options: Options.Create(options),
      jsonOptions: Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(),
      logger: logger ?? NullLogger<OutboxDrainWorker>.Instance,
      publishStrategy: NullMessagePublishStrategy.Instance,
      lifecycleMessageDeserializer: new PassThroughLifecycleDeserializer(),
      receptorRegistry: new StageRegistryQuery(LifecycleStage.PostOutboxDetached),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor(options),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()));
  }

  private static OutboxWork _outboxWork() {
    Guid id = TrackedGuid.New();
    return new OutboxWork {
      MessageId = id,
      Destination = "orders",
      Envelope = _jsonEnvelope(id),
      EnvelopeType = "MessageEnvelope`1[[System.Text.Json.JsonElement, System.Text.Json]], Whizbang.Core",
      MessageType = "System.Text.Json.JsonElement, System.Text.Json",
      Attempts = 0,
    };
  }

  [Test]
  public async Task OutboxDrain_ADetachedStageWhoseCallersTokenIsCanceledAfterItStarted_RunsUncanceledAsync(CancellationToken cancellationToken) {
    var probe = new DetachedStageTokenProbe(LifecycleStage.PostOutboxDetached);
    await using var provider = _provider(probe);
    var worker = _outboxDrainWorker(provider, new RecordingFailureChannel());
    var work = _outboxWork();
    using var dispatch = new CancellationTokenSource();

    await worker.InvokeOutboxLifecycleStageAsync(work, work.Envelope, probe,
      LifecycleStage.PostOutboxDetached, LifecycleStage.PostOutboxInline, "PostOutbox", dispatch.Token);
    await probe.Started.Task.WaitAsync(cancellationToken);
    await dispatch.CancelAsync();
    probe.Release.SetResult();
    var handed = await probe.Finished.Task.WaitAsync(cancellationToken);

    await Assert.That(handed.IsCancellationRequested).IsFalse();
    await Assert.That(handed.CanBeCanceled).IsFalse();
  }

  [Test]
  public async Task OutboxDrain_ADetachedStageTheHostsStopEnds_IsLoggedAndIsNoFailureAsync(CancellationToken cancellationToken) {
    var probe = DetachedStageTokenProbe.Released(LifecycleStage.PostOutboxDetached, throwWhenCanceled: true);
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();
    await using var provider = _provider(probe, new StoppingHostLifetime(stopping.Token));
    var failures = new RecordingFailureChannel();
    var logger = new FakeLogger<OutboxDrainWorker>();
    var worker = _outboxDrainWorker(provider, failures, logger);
    var work = _outboxWork();

    await worker.InvokeOutboxLifecycleStageAsync(work, work.Envelope, probe,
      LifecycleStage.PostOutboxDetached, LifecycleStage.PostOutboxInline, "PostOutbox", CancellationToken.None);
    await worker.DetachedWork.DrainAsync(cancellationToken);

    await Assert.That(_loggedStoppedStage(logger.Collector, LifecycleStage.PostOutboxDetached)).IsTrue();
    await Assert.That(failures.All).IsEmpty();
  }
}
