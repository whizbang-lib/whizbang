// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;
using Whizbang.Core.Security.Exceptions;
using Whizbang.Core.Transports;
using Whizbang.Core.Validation;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Workers;

/// <summary>
/// Background service that subscribes to messages from Azure Service Bus and invokes local perspectives.
/// Uses work coordinator pattern for atomic deduplication and stream-based ordering.
/// Events from remote services are stored in inbox via store_inbox_messages and perspectives are invoked with ordering guarantees.
/// </summary>
/// <docs>messaging/transports/transport-consumer</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ServiceBusConsumerWorkerTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ServiceBusConsumerWorkerSecurityContextTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerCoverageTests.cs:StartAsync_WhenSubscribeFails_LogsAndRethrowsAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerCoverageTests.cs:ExecuteAsync_WhenFatalErrorOccurs_LogsAndRethrowsAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerGapTests.cs:HandleMessage_ConcurrencyLimitDisabled_ProcessesWithoutSemaphoreAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerDropGateTests.cs:HandleMessage_CompositeWireType_NotDroppedByNoConsumerGateAsync</tests>
#pragma warning disable S107 // Constructor uses DI injection — many parameters are idiomatic
public partial class ServiceBusConsumerWorker(
  ITransport transport,
  IServiceScopeFactory scopeFactory,
  ILogger<ServiceBusConsumerWorker> logger,
  OrderedStreamProcessor orderedProcessor,
  ILifecycleMessageDeserializer lifecycleMessageDeserializer,
  IEnvelopeSerializer envelopeSerializer,
  IReceptorRegistryQuery receptorRegistry,
  IReceptorRegistry runtimeReceptorRegistry,
  IEventMarkerResolver eventMarkerResolver,
  IEphemeralModeResolver ephemeralModeResolver,
  // #3295: the host's routing; its owned domains decide the echo rules, as the transport consumer's do. Required, so a
  // construction site cannot leave the echo rules out unseen (WHIZ501); the container always has one.
  Microsoft.Extensions.Options.IOptions<Whizbang.Core.Routing.RoutingOptions> routingOptions,
  ServiceBusConsumerOptions? options = null,
  MessageProcessingOptions? messageProcessingOptions = null,
  // #2045: the instance's run permit. A host registers this worker itself; the container gives it the one permit
  // whenever the worker pipeline registered it, so it obeys a stand-down, a pause and a stop by default.
  Whizbang.Core.RunControl.WhizbangRunPermit? runPermit = null) : BackgroundService, Whizbang.Core.Startup.IStartupReadinessContributor,
  Whizbang.Core.Startup.IStartAbandonedObserver, Whizbang.Core.RunControl.IObeysRunPermit {
#pragma warning restore S107
  private readonly ITransport _transport = ArgumentGuard.NotNull(transport);
  private readonly LearnedNameKeeper _learnedNames = new();   // #3375
  private readonly TaskCompletionSource _subscriptionsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>
  /// Completes once every configured subscription is established — the transport-side "ready"
  /// signal the startup pipeline's Ready composite consumes. Faults if subscribing fails, and
  /// cancels if the host stops first, so a waiter never hangs on a worker that will not arrive.
  /// </summary>
  public Task SubscriptionsReady => _subscriptionsReady.Task;

  /// <inheritdoc />
  string Whizbang.Core.Startup.IStartupReadinessContributor.ContributorName => "servicebus-consumer";

  /// <inheritdoc />
  Task Whizbang.Core.Startup.IStartupReadinessContributor.WaitForContributorReadyAsync(CancellationToken cancellationToken)
    => SubscriptionsReady.WaitAsync(cancellationToken);

  /// <summary>
  /// The host stopped before this worker's start point, so it never started (#1636): <see cref="SubscriptionsReady"/> is
  /// settled as canceled, so a waiter on it observes an outcome rather than hanging.
  /// </summary>
  /// <param name="stoppingToken">The host's stopping token.</param>
  void Whizbang.Core.Startup.IStartAbandonedObserver.OnStartAbandoned(CancellationToken stoppingToken)
    => _subscriptionsReady.TrySetCanceled(stoppingToken);
  private readonly IEventMarkerResolver _eventMarkerResolver = eventMarkerResolver;
  private readonly IEphemeralModeResolver _ephemeralModeResolver = ephemeralModeResolver;
  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  /// <summary>
  /// The detached lifecycle stages this worker started and that are still running. Its stop waits for them, so they finish
  /// while the services they resolve are still alive (#1721). Replaces a bag that only tests ever drained.
  /// </summary>
  internal DetachedLifecycleWork DetachedWork { get; } = new();
  private readonly ILogger<ServiceBusConsumerWorker> _logger = ArgumentGuard.NotNull(logger);
  private readonly OrderedStreamProcessor _orderedProcessor = ArgumentGuard.NotNull(orderedProcessor);
  private readonly ILifecycleMessageDeserializer _lifecycleMessageDeserializer = lifecycleMessageDeserializer;
  private readonly IEnvelopeSerializer _envelopeSerializer = envelopeSerializer;
  private readonly IReceptorRegistryQuery _receptorRegistry = receptorRegistry;
  private readonly IReceptorRegistry _runtimeReceptorRegistry = runtimeReceptorRegistry;
  // #3295: the receive rules' inputs, as the transport consumer holds them.
  private readonly IReadOnlySet<string> _ownedDomains = ArgumentGuard.NotNull(routingOptions).Value.OwnedDomains;
  private readonly ReceivedOwnEventLocalId _localServiceId = new();
  private HashSet<string>? _knownEventTypeNames;
  private readonly SemaphoreSlim? _concurrencySemaphore = (messageProcessingOptions?.MaxConcurrentMessages ?? 40) > 0
    ? new SemaphoreSlim(messageProcessingOptions?.MaxConcurrentMessages ?? 40) : null;
  private readonly List<ISubscription> _subscriptions = [];
  private readonly ServiceBusConsumerOptions _options = options ?? new ServiceBusConsumerOptions();

  // Stream-affinity per-stream serializer — slice 2 of plans/stream-affinity-everywhere.md.
  // Routes received messages by stream_id so same-stream items process serially under one
  // worker even when the transport delivers them across many parallel consumer threads.
  // Different streams continue to run in parallel via independent per-stream workers.
  private readonly PerStreamSerializer<AsbReceivedItem> _streamSerializer = new(
    streamIdSelector: static item => _extractStreamId(item.Message.Envelope),
    processor: static (item, ct) => item.HandleAsync(ct),
    logger: logger);

  private sealed record AsbReceivedItem(
    TransportMessage Message,
    Func<TransportMessage, CancellationToken, Task> Handler,
    TaskCompletionSource Done) {
    public async Task HandleAsync(CancellationToken ct) {
      try {
        await Handler(Message, ct).ConfigureAwait(false);
        Done.TrySetResult();
      } catch (Exception ex) {
        Done.TrySetException(ex);
      }
    }
  }

  /// <summary>The run permit this consumer obeys (#2045): nothing is received while it is closed.</summary>
  public Whizbang.Core.RunControl.WhizbangRunPermit RunPermit { get; } = runPermit ?? new Whizbang.Core.RunControl.WhizbangRunPermit();

  private readonly SemaphoreSlim _permitGate = new(1, 1);
  private IDisposable? _obedience;

  /// <summary>
  /// Pauses receiving. Not a second path (#2045): when the run-control path is registered over this consumer's permit,
  /// this pauses the instance through it (no claim, no receive, roles handed off), and <see cref="ResumeAllSubscriptionsAsync"/>
  /// resumes it. Only a consumer under no run-control path pauses its own subscriptions alone.
  /// </summary>
  public async Task PauseAllSubscriptionsAsync() {
    if (_runControl() is { } path) {
      await path.HaltAsync(Whizbang.Core.RunControl.RunHaltReason.Pause, CancellationToken.None).ConfigureAwait(false);
      return;
    }
    await _applyAsync(pause: true).ConfigureAwait(false);
  }

  /// <summary>
  /// Resumes receiving: through the run-control path when it is registered over this consumer's permit, otherwise this
  /// consumer's own subscriptions.
  /// </summary>
  public async Task ResumeAllSubscriptionsAsync() {
    if (_runControl() is { } path) {
      await path.ResumeAsync(Whizbang.Core.RunControl.RunHaltReason.Pause, CancellationToken.None).ConfigureAwait(false);
      return;
    }
    await _applyAsync(pause: false).ConfigureAwait(false);
  }

  /// <summary>The registered run-control path, when it closes this consumer's permit; otherwise null.</summary>
  private Whizbang.Core.RunControl.IWhizbangRunController? _runControl() {
    using var scope = _scopeFactory.CreateScope();
    return scope.ServiceProvider.GetService<Whizbang.Core.RunControl.IWhizbangRunController>() is { } path
      && ReferenceEquals(path.Permit, RunPermit) ? path : null;
  }

  /// <summary>Brings every subscription in line with the run permit (#2045), serialized with subscribing.</summary>
  private Task _obeyRunPermitAsync() => _applyAsync(pause: !RunPermit.IsRunning);

  private async Task _applyAsync(bool pause) {
    await _permitGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
    try {
      foreach (var subscription in _subscriptions) {
        await (pause ? subscription.PauseAsync() : subscription.ResumeAsync()).ConfigureAwait(false);
      }
    } finally {
      _permitGate.Release();
    }
  }

  /// <summary>Records a new subscription, paused at once while the permit is closed (#2045).</summary>
  private async Task _addSubscriptionAsync(ISubscription subscription, string topic) {
    await _permitGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
    try {
      _subscriptions.Add(subscription);
      if (!RunPermit.IsRunning) {
        try {
          await subscription.PauseAsync().ConfigureAwait(false);
        } catch (Exception ex) {
          LogPauseUnderClosedPermitFailed(_logger, ex, topic);
        }
      }
    } finally {
      _permitGate.Release();
    }
  }

  /// <inheritdoc />
  public override void Dispose() {
    _obedience?.Dispose();
    _permitGate.Dispose();
    base.Dispose();
    GC.SuppressFinalize(this);
  }

  /// <summary>
  /// Starts the worker and creates all subscriptions BEFORE background processing begins.
  /// This ensures subscriptions are ready before ExecuteAsync runs (blocking initialization).
  /// </summary>
  /// <summary>
  /// Background loop: subscribes to the configured topics, then keeps
  /// the worker alive while subscriptions process messages.
  /// </summary>
  /// <remarks>
  /// Subscribing used to happen inline in <c>StartAsync</c>, which both BLOCKED host startup on
  /// broker round-trips and let the broker deliver before migrations completed — delivered
  /// messages land in inbox tables the migration creates. Both halves are fixed by moving the
  /// subscribe here, behind the gate.
  /// </remarks>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Startup subscribes to each configured topic and keeps the worker alive, with shutdown cancellation separated from a subscribe failure in both the per-topic and the outer scope.")]
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    using var activity = WhizbangActivitySource.Hosting.StartActivity("ServiceBusConsumerWorker.Start");
    activity?.SetTag("worker.subscriptions_count", _options.Subscriptions.Count);
    activity?.SetTag("servicebus.has_filter", _options.Subscriptions.Any(s => !string.IsNullOrWhiteSpace(s.DestinationFilter)));

    LogWorkerStarting(_logger);
    // #2045: obey the run permit from before the first subscription; a subscription added while it is closed is paused.
    _obedience ??= RunPermit.Obey((_, _) => _obeyRunPermitAsync());

    try {
      foreach (var topicConfig in _options.Subscriptions) {
        // Create destination with DestinationFilter metadata if specified
        var metadata = !string.IsNullOrWhiteSpace(topicConfig.DestinationFilter)
          ? new Dictionary<string, JsonElement> { ["DestinationFilter"] = JsonElementHelper.FromString(topicConfig.DestinationFilter) }
          : null;

        var destination = new TransportDestination(
          topicConfig.TopicName,
          topicConfig.SubscriptionName,
          metadata
        );

        var subscription = await _transport.SubscribeBatchAsync(
          async (batch, ct) => {
            // Stream-affinity routing: enqueue all batch messages to _streamSerializer first
            // (keyed by _extractStreamId), then await all completions concurrently. This
            // preserves cross-stream parallelism — if message #1 goes to stream A and message
            // #2 goes to stream B, B's worker starts immediately even if A's hangs.
            //
            // Earlier code did `await _streamSerializer.EnqueueAsync; await done.Task` per
            // message in a foreach, which serialized the entire batch by accident: a hung A
            // message blocked B from even entering the serializer (a production incident —
            // many inbox messages stuck because one stream's processing stalled).
            //
            // Per-message TaskCompletionSource preserves transport ack/nack semantics: handler
            // success → SetResult; exception → SetException → propagates to the ASB callback
            // for redelivery via WhenAll. WhenAll surfaces the first exception once all tasks
            // complete (success or fault), matching the previous foreach-await semantics.
            var pending = new List<Task>(batch.Count);
            foreach (var msg in batch) {
              var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
              await _streamSerializer.EnqueueAsync(
                new AsbReceivedItem(msg, _handleMessageAsync, done), ct);
              pending.Add(done.Task);
            }
            if (pending.Count > 0) {
              await Task.WhenAll(pending).WaitAsync(ct);
            }
          },
          destination,
          new TransportBatchOptions(),
          stoppingToken
        );

        await _addSubscriptionAsync(subscription, topicConfig.TopicName);

        LogSubscribedToTopic(_logger, topicConfig.TopicName, topicConfig.SubscriptionName);
      }

      LogSubscriptionsReady(_logger, _subscriptions.Count);
      _subscriptionsReady.TrySetResult();
    } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
      _subscriptionsReady.TrySetCanceled(stoppingToken);
      return;
    } catch (Exception ex) {
      LogFailedToStart(_logger, ex);
      _subscriptionsReady.TrySetException(ex);
      throw;
    }

    LogBackgroundProcessingStarted(_logger);

    try {
      // An infinite delay on the stopping token ends one way only, so cancellation is the
      // single case to handle here.
      await Task.Delay(Timeout.Infinite, stoppingToken);
    } catch (OperationCanceledException) {
      LogWorkerStopping(_logger);
    }
  }

  private async Task _handleMessageAsync(TransportMessage message, CancellationToken ct) {
    var (envelope, envelopeType) = message;
    var inboxActivity = _startInboxActivity(envelope, envelopeType);

    // Global concurrency gate — limits total concurrent handlers across all subscriptions
    if (_concurrencySemaphore is not null) {
      await _concurrencySemaphore.WaitAsync(ct);
    }

    try { // semaphore is released in finally block
      await using var scope = _scopeFactory.CreateAsyncScope();
      var scopedProvider = scope.ServiceProvider;
      _learnItsName(envelope, envelopeType);
      // #2091: framework control or minted traffic this service cannot use is discarded on receipt, before any work.
      if (_frameworkDiscardOnReceipt(envelope, envelopeType, scopedProvider)) {
        return;
      }
      await SecurityContextHelper.EstablishFullContextAsync(envelope, scopedProvider, ct);
      var strategy = scopedProvider.GetRequiredService<IWorkCoordinatorStrategy>();
      LogProcessingMessage(_logger, envelope.MessageId);
      var discardedOnReceive = _discardedOnReceive(envelope, envelopeType, scopedProvider)
        ?? await _directedOrEchoAsync(envelope, envelopeType, scopedProvider, ct);

      // Serialize and deduplicate via per-message flush
      var myWork = await _serializeAndDeduplicateAsync(message, discardedOnReceive, strategy, scopedProvider, ct);

      if (myWork.Count == 0) {
        LogMessageAlreadyProcessed(_logger, envelope.MessageId);
        return;
      }
      LogMessageAcceptedForProcessing(_logger, envelope.MessageId, myWork.Count);

      // The receptor interceptors are asked before any stage runs and before the message is completed (#1996), so a
      // denied message is dead-lettered, failed or retried instead of completed. Without interceptors this is skipped.
      var receptorInvoker = scopedProvider.GetService<IReceptorInvoker>();
      myWork = await _withoutDeniedWorkAsync(myWork, receptorInvoker, strategy, scopedProvider, ct);
      if (myWork.Count == 0) {
        await strategy.FlushAsync(WorkBatchOptions.SkipInboxClaiming, ct);
        return;
      }

      // 2. PreInbox lifecycle, process work, PostInbox lifecycle
      await RunInboxStagesAsync(myWork, receptorInvoker, strategy, scopedProvider, ct);

      // 3. Report completions/failures back to database (fire-and-forget)
      await strategy.FlushAsync(WorkBatchOptions.SkipInboxClaiming, ct);
      LogSuccessfullyProcessedMessage(_logger, envelope.MessageId);
      inboxActivity?.SetStatus(ActivityStatusCode.Ok);
    } catch (Exception ex) {
      inboxActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
      inboxActivity?.SetTag("exception.type", TypeNameFormatter.DisplayName(ex.GetType()));
      inboxActivity?.SetTag("exception.message", ex.Message);
      LogErrorProcessingMessage(_logger, envelope.MessageId, ex);
      throw;
    } finally {
      _concurrencySemaphore?.Release();
      inboxActivity?.Dispose();
    }
  }

  /// <summary>
  /// #1720: a message whose type has NO consumer anywhere on this service (no inbox handler, lifecycle receptor,
  /// perspective or runtime receptor) is still stored, settled with the reason (InboxMessage.DiscardedOnReceive), so the
  /// skip is durable and inspectable and the row is never claimed or dispatched. It used to be dropped, unstored, and the
  /// transport then completed it with the broker. The decision is <see cref="ReceiveConsumerGate"/>, shared with
  /// <see cref="TransportConsumerWorker"/>: it exempts body-offload claims, composites and unparseable envelope types,
  /// and asks the shared discard policy, when the worker pipeline registered one, so an event in an absorbed namespace
  /// is kept for the event store with no local consumer (#1776).
  /// </summary>
  /// <returns><see cref="InboxReceiveDiscard.NO_LOCAL_CONSUMER"/> when nothing here consumes the message; otherwise
  /// <see langword="null"/>.</returns>
  private string? _discardedOnReceive(IMessageEnvelope envelope, string? envelopeType, IServiceProvider scopedProvider) {
    var unconsumedType = ReceiveConsumerGate.UnconsumedMessageType(
      envelopeType, _receptorRegistry, _runtimeReceptorRegistry, _eventMarkerResolver,
      scopedProvider.GetService<Routing.IMessageDiscardPolicy>());
    if (unconsumedType is null) {
      return null;
    }
    LogDroppedUnsubscribedType(_logger, envelope.MessageId, unconsumedType);
    return InboxReceiveDiscard.NO_LOCAL_CONSUMER;
  }

  /// <summary>
  /// #3295: the transport consumer's other receive rules, from the same gate (<see cref="ReceiveConsumerGate"/>): a message
  /// directed at another service is stored settled as <see cref="InboxReceiveDiscard.FOREIGN_TARGET"/>, and a message of a
  /// namespace this service owns as the echo it is (<see cref="ReceiveConsumerGate.EchoOnReceipt"/>): this service's own
  /// event as returned when another service sent it back (#3246, logged at Warning) and as an owned echo otherwise, and its
  /// own command as a self echo when its last hop is this service. A scheduled own event is handled at its delivery (#1401).
  /// </summary>
  /// <returns>The reason to store the message settled, or <see langword="null"/>.</returns>
  /// <docs>fundamentals/dispatcher/routing#transport-echo-suppression</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerEchoTests.cs</tests>
  private async Task<string?> _directedOrEchoAsync(
      IMessageEnvelope envelope, string? envelopeType, IServiceProvider scopedProvider, CancellationToken ct) {
    var serviceName = ReceiveConsumerGate.KnownServiceName(scopedProvider.GetService<IServiceInstanceProvider>());
    var reason = ReceiveConsumerGate.ForeignTarget(envelope.Target, serviceName);
    if (reason is null && _ownedDomains.Count > 0) {
      var known = _knownEventTypeNames ??= ReceiveConsumerGate.KnownEventTypeNames(
        _receptorRegistry, scopedProvider.GetRequiredService<IEventTypeProvider>());
      var localServiceId = await _localServiceId.ForAsync(envelope, envelopeType, _ownedDomains, scopedProvider, ct).ConfigureAwait(false);
      reason = ReceiveConsumerGate.EchoOnReceipt(envelope, envelopeType, _ownedDomains, serviceName,
        t => ReceiveConsumerGate.IsKnownEvent(known, t), localServiceId);
    }
    if (reason == InboxReceiveDiscard.RETURNED_OWN_EVENT) {
      LogReturnedOwnEventRefused(_logger, envelope.MessageId, envelopeType!, envelope.SourceServiceId);
    } else if (reason is not null) {
      LogStoredSettledOnReceive(_logger, envelope.MessageId, reason);
    }
    return reason;
  }

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Received message {MessageId} ({EnvelopeType}) is this service's own event attributed to origin {Origin}, which " +
              "only received it; it was refused and stored settled, never handled or copied into the event store: this " +
              "service's own events are never stored as another service's (#3246)")]
  private static partial void LogReturnedOwnEventRefused(ILogger logger, MessageId messageId, string envelopeType, Guid origin);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Received message {MessageId} stored settled without processing: {Reason}")]
  private static partial void LogStoredSettledOnReceive(ILogger logger, MessageId messageId, string reason);

  /// <summary>
  /// #2091: framework control or minted traffic addressed to another service, or consumed by nothing here, is
  /// discarded on receipt with no row and no other work, counted under its reason
  /// (<see cref="ReceiveConsumerGate.FrameworkDiscardOnReceipt"/>, shared with <see cref="TransportConsumerWorker"/>).
  /// </summary>
  /// <returns>True when the message was discarded.</returns>
  private bool _frameworkDiscardOnReceipt(IMessageEnvelope envelope, string? envelopeType, IServiceProvider scopedProvider) {
    var unconsumed = ReceiveConsumerGate.UnconsumedMessageType(
      envelopeType, _receptorRegistry, _runtimeReceptorRegistry, _eventMarkerResolver,
      scopedProvider.GetService<Routing.IMessageDiscardPolicy>()) is not null;
    var serviceName = ReceiveConsumerGate.KnownServiceName(scopedProvider.GetService<IServiceInstanceProvider>());
    if (ReceiveConsumerGate.FrameworkDiscardOnReceipt(envelopeType, envelope.Target, serviceName, unconsumed) is not { } reason) {
      return false;
    }
    var messageType = TypeNameFormatter.GetSimpleName(envelopeType!);
    scopedProvider.GetService<TransportMetrics>()?.InboxMessagesDiscarded.Add(1,
      new KeyValuePair<string, object?>("reason", reason),
      new KeyValuePair<string, object?>("message_type", messageType));
    LogFrameworkMessageDiscardedOnReceipt(_logger, envelope.MessageId, messageType, reason);
    return true;
  }

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Discarded framework message {MessageId} ({MessageType}) on receipt ({Reason}): not stored or processed")]
  private static partial void LogFrameworkMessageDiscardedOnReceipt(ILogger logger, MessageId messageId, string messageType, string reason);

  /// <summary>
  /// Starts a distributed trace activity linked to the sender's span via TraceParent.
  /// </summary>
  private static Activity? _startInboxActivity(IMessageEnvelope envelope, string? envelopeType) {
    var traceParent = envelope.Hops
      .Where(h => h.Type == HopType.Current)
      .Select(h => h.TraceParent)
      .LastOrDefault(tp => tp is not null);

    if (traceParent is null || !ActivityContext.TryParse(traceParent, null, out var parentContext)) {
      return null;
    }

    var messageType = envelopeType is not null ? TypeNameFormatter.GetSimpleName(envelopeType) : "Unknown";
    var activity = WhizbangActivitySource.Transport.StartActivity(
      $"Inbox {messageType}", ActivityKind.Consumer, parentContext);
    activity?.SetTag("messaging.message_id", envelope.MessageId.ToString());
    activity?.SetTag("messaging.operation", "receive");
    activity?.SetTag("whizbang.hop_count", envelope.Hops.Count);
    return activity;
  }

  /// <summary>
  /// Learns the name a service deployed first gave a message of this one (#3375), before anything asks by name. A message
  /// under another message's name is refused: stored, it would be handled as that one, so it stays with the transport, whose
  /// dead-letter queue has it until a build that has the names as its sender does.
  /// </summary>
  /// <exception cref="InvalidOperationException">The name is another message's here than the one the message says it is.</exception>
  private static void _learnItsName(IMessageEnvelope envelope, string? envelopeType) {
    if (envelope.Contract is null || envelopeType is null || EnvelopeTypeNameHelper.ExtractInnerTypeName(envelopeType) is not { } name) {
      return;
    }
    if (LearnedMessageNames.IsAnothersName(name, envelope.Contract)) {
      throw new InvalidOperationException(LearnedMessageNames.RefusalOf(name, envelope.Contract));
    }
    LearnedMessageNames.Registered.Learn(name, envelope.Contract);
  }

  /// <summary>
  /// Serializes envelope to InboxMessage and flushes through work coordinator for deduplication.
  /// </summary>
  private async Task<List<InboxWork>> _serializeAndDeduplicateAsync(
    TransportMessage message, string? discardedOnReceive,
    IWorkCoordinatorStrategy strategy, IServiceProvider scopedProvider, CancellationToken ct) {
    var envelope = message.Envelope;
    var newInboxMessage = _serializeToNewInboxMessage(message, scopedProvider);
    if (discardedOnReceive is not null) {
      // #1720: stored settled, never claimed or dispatched, and counted under the reason.
      newInboxMessage = newInboxMessage with { DiscardedOnReceive = discardedOnReceive };
      scopedProvider.GetService<TransportMetrics>()?.InboxMessagesDiscarded.Add(1,
        new KeyValuePair<string, object?>("reason", discardedOnReceive),
        new KeyValuePair<string, object?>("message_type", newInboxMessage.MessageType));
    }
    // #3375: a renamed message's name first, so what applies the message is queued for it.
    if (scopedProvider.GetService<IWorkCoordinator>() is { } store) {
      await _learnedNames.KeepAsync([newInboxMessage], store, _logger, ct).ConfigureAwait(false);
    }
    strategy.QueueInboxMessage(newInboxMessage);
    LogBeforeFlush(_logger, newInboxMessage.MessageId, newInboxMessage.IsEvent, newInboxMessage.StreamId);
    var workBatch = await strategy.FlushAndGetBatchAsync(WorkBatchOptions.SkipInboxClaiming, ct);
    LogAfterFlush(_logger, workBatch.InboxWork.Count, workBatch.OutboxWork.Count, workBatch.PerspectiveWork.Count);
    var myWork = workBatch.InboxWork.Where(w => w.MessageId == envelope.MessageId.Value).ToList();
    LogWorkReturned(_logger, envelope.MessageId.Value, myWork.Count, newInboxMessage.IsEvent);
    return myWork;
  }

  /// <summary>
  /// Asks the receptor interceptors about each work item's inbox receptors before any stage runs (#1996) and returns the
  /// items they allow (a quiet drop is allowed: it skips only that receptor when it runs). A dead-letter or quarantine
  /// denial moves the stored row to the dead-letter store; a throw denial throws, so the broker redelivers. A host with no
  /// interceptor registered returns the list untouched without reading a payload.
  /// </summary>
  /// <docs>fundamentals/security/security#denied-action</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerReceptorDenialTests.cs</tests>
  private async Task<List<InboxWork>> _withoutDeniedWorkAsync(
    List<InboxWork> myWork, IReceptorInvoker? receptorInvoker, IWorkCoordinatorStrategy strategy,
    IServiceProvider scopedProvider, CancellationToken ct) {
    _receptorInterceptorsActive ??= ReceptorInterceptorGate.Active(scopedProvider) is not null;
    if (receptorInvoker is null || _receptorInterceptorsActive == false) {
      return myWork;
    }
    var admitted = new List<InboxWork>(myWork.Count);
    foreach (var work in myWork) {
      var message = _lifecycleMessageDeserializer.DeserializePayload(work.Envelope, work.MessageType);
      var denial = await receptorInvoker.EvaluateAdmissionAsync(
        work.Envelope.ReconstructWithPayload(message), ReceptorDenial.InboxHandlingStages, ct);
      if (denial.Allow) {
        admitted.Add(work);
      } else {
        await _handleReceptorDenialAsync(work, denial, strategy, scopedProvider, ct);
      }
    }
    return admitted;
  }

  // Whether any receptor interceptor is registered: the pipeline is a singleton, so this is read once
  private bool? _receptorInterceptorsActive;

  /// <summary>
  /// A dead-letter or quarantine denial moves the stored row to the dead-letter store under its own reason, and the
  /// broker message is completed, so it is not redelivered; without a store the row is failed instead of completed. Any
  /// other denial throws, so the broker's redelivery policy retries the message.
  /// </summary>
  private async Task _handleReceptorDenialAsync(
    InboxWork work, InterceptorResult denial, IWorkCoordinatorStrategy strategy, IServiceProvider scopedProvider, CancellationToken ct) {
    var detail = ReceptorDenial.Describe(work.MessageId, work.MessageType, denial);
    LogReceptorDenied(_logger, work.MessageId, work.MessageType, denial.OnDenied, ReceptorDenial.ReasonOf(denial));
    if (ReceptorDenial.DeadLetterReasonFor(denial.OnDenied) is not { } reason) {
      throw new ReceptorInvocationDeniedException(detail, denial.OnDenied, denial.Reason);
    }
    if (scopedProvider.GetService<IDeadLetterStore>() is { IsConfigured: true } deadLetters) {
      try {
        var movedId = await deadLetters.MoveAsync(
          deadLetterId: (Guid)TrackedGuid.New(),
          sourceTable: DeadLetterSourceTable.INBOX,
          sourceId: work.MessageId,
          failureReason: reason,
          errorText: detail,
          instanceId: scopedProvider.GetService<IServiceInstanceProvider>()?.InstanceId ?? Guid.Empty,
          generation: scopedProvider.GetService<IGenerationProvider>()?.GetGeneration() ?? string.Empty,
          ct: ct).ConfigureAwait(false);
        if (movedId is null) {
          LogDeniedRowAlreadyGone(_logger, work.MessageId);
        }
        return;
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        LogDeniedDeadLetterFailed(_logger, work.MessageId, ex);
      }
    }
    strategy.QueueInboxFailure(work.MessageId, work.Status, detail);
  }

  /// <summary>
  /// Runs a message's inbox stages: PreInbox, the completions, then PostInbox. Every stage of one message is handed
  /// the same typed envelope, so a receptor's refusal at PreInbox stops its PostInbox receptors (#2653), as on the
  /// inbox dispatch path, and the payload is parsed once rather than once per stage.
  /// </summary>
  /// <docs>fundamentals/receptors/command-refusal#one-classifier</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerCommandRefusalTests.cs</tests>
  internal async Task RunInboxStagesAsync(
    List<InboxWork> myWork, IReceptorInvoker? receptorInvoker, IWorkCoordinatorStrategy strategy,
    IServiceProvider scopedProvider, CancellationToken ct) {
    var typedEnvelopes = new Dictionary<Guid, IMessageEnvelope>(myWork.Count);
    await _invokePreInboxLifecycleAsync(myWork, receptorInvoker, typedEnvelopes, ct);
    await _processInboxWorkItemsAsync(myWork, strategy, ct);
    await _invokePostInboxLifecycleAsync(myWork, receptorInvoker, scopedProvider, typedEnvelopes, ct);
  }

  /// <summary>The typed envelope every stage of <paramref name="work"/> is handed, parsed on first use.</summary>
  private IMessageEnvelope _typedEnvelopeFor(InboxWork work, Dictionary<Guid, IMessageEnvelope> typedEnvelopes) {
    if (typedEnvelopes.TryGetValue(work.MessageId, out var typed)) {
      return typed;
    }
    var message = _lifecycleMessageDeserializer.DeserializePayload(work.Envelope, work.MessageType);
    MessageParseDiagnostics.Record(work.MessageId, MessageParseSource.LifecycleStage, MessageParseKind.Payload);
    typed = work.Envelope.ReconstructWithPayload(message);
    typedEnvelopes[work.MessageId] = typed;
    return typed;
  }

  /// <summary>
  /// Invokes PreInbox lifecycle stages (PreInboxDetached + PreInboxInline) for all work items.
  /// </summary>
  private async Task _invokePreInboxLifecycleAsync(
    List<InboxWork> myWork, IReceptorInvoker? receptorInvoker, Dictionary<Guid, IMessageEnvelope> typedEnvelopes,
    CancellationToken ct) {
    if (receptorInvoker is null) {
      return;
    }

    foreach (var work in myWork) {
      // Deserialize before the gate so the runtime-registry check can use the concrete
      // payload type — the runtime registry keys by Type, not by string. Costs one extra
      // JSON parse on the cross-service no-handler path versus the pre-fix slice-4 gate,
      // but the alternative was the per-type runtime check missing because we had no
      // Type to ask about. PostInbox below reuses the same typed envelope, so each message is parsed once.
      var typedEnvelope = _typedEnvelopeFor(work, typedEnvelopes);

      // Slice 4-symmetry gate: skip PreInbox firing when neither stage has receptors —
      // either compile-time (source-generated WhizbangReceptorRegistryQuery) OR
      // runtime-registered via IReceptorRegistry. Without the runtime branch, services
      // whose generated contribution emits empty arrays for the PreInbox stages would
      // silently fail to fire runtime-registered receptors (integration-test waits,
      // dynamic registrations). Mirrors the InboxDispatchWorker gate fix; null
      // registries preserve legacy fire-unconditionally behavior for test harnesses.
      if (!_receptorRegistry.HasReceptors(LifecycleStage.PreInboxDetached, work.MessageType)
          && !_receptorRegistry.HasReceptors(LifecycleStage.PreInboxInline, work.MessageType)
          && !RuntimeHandles(typedEnvelope.Payload, LifecycleStage.PreInboxDetached)
          && !RuntimeHandles(typedEnvelope.Payload, LifecycleStage.PreInboxInline)) {
        continue;
      }
      var lifecycleContext = new LifecycleExecutionContext {
        CurrentStage = LifecycleStage.PreInboxDetached,
        EventId = null,
        StreamId = null,
        LastProcessedEventId = null,
        MessageSource = MessageSource.Inbox,
        AttemptNumber = null
      };

      _fireDetachedStage(typedEnvelope, LifecycleStage.PreInboxDetached, lifecycleContext);
      lifecycleContext = lifecycleContext with { CurrentStage = LifecycleStage.PreInboxInline };
      await receptorInvoker.InvokeAsync(typedEnvelope, LifecycleStage.PreInboxInline, lifecycleContext, ct);
    }
  }

  /// <summary>
  /// Processes inbox work items through the OrderedStreamProcessor for stream ordering.
  /// </summary>
  private async Task _processInboxWorkItemsAsync(
    List<InboxWork> myWork, IWorkCoordinatorStrategy strategy, CancellationToken ct) {
    // Slice 5 of plans/pump-then-process.md: dropped the discarded
    // `_ = _deserializeEvent(work)` call. The result was always thrown away with a discard
    // assignment; pure waste at high message volume. Each per-message deserialize cost
    // ~50-200µs on a typical event. For a 350-message bulk fan-out that's 50-150ms saved.
    // The completion-marking and failure-routing semantics are unchanged.
    await _orderedProcessor.ProcessInboxWorkAsync(
      myWork,
      processor: (_) => Task.FromResult(MessageProcessingStatus.EventStored),
      completionHandler: (msgId, status) => {
        strategy.QueueInboxCompletion(msgId, status);
        LogQueuedCompletion(_logger, msgId, status);
      },
      failureHandler: (msgId, status, error) => {
        strategy.QueueInboxFailure(msgId, status, error);
        LogQueuedFailure(_logger, msgId, error);
      },
      ct
    );
  }


  /// <summary>
  /// Invokes PostInbox lifecycle stages and PostLifecycle for events without perspectives.
  /// </summary>
  private async Task _invokePostInboxLifecycleAsync(
    List<InboxWork> myWork, IReceptorInvoker? receptorInvoker,
    IServiceProvider scopedProvider, Dictionary<Guid, IMessageEnvelope> typedEnvelopes, CancellationToken ct) {
    if (receptorInvoker is null) {
      return;
    }

    foreach (var work in myWork) {
      var typedEnvelope = _typedEnvelopeFor(work, typedEnvelopes);
      var message = typedEnvelope.Payload;
      var lifecycleContext = new LifecycleExecutionContext {
        CurrentStage = LifecycleStage.PostInboxDetached,
        EventId = null,
        StreamId = null,
        LastProcessedEventId = null,
        MessageSource = MessageSource.Inbox,
        AttemptNumber = null
      };

      // PostInbox is where this service handles the message, so ImmediateDetached fires once, after the
      // detached PostInbox stage (where a receptor without [FireAt] runs), and after no other stage (#1386)
      _fireDetachedStage(typedEnvelope, LifecycleStage.PostInboxDetached, lifecycleContext, thenImmediateDetached: true);
      lifecycleContext = lifecycleContext with { CurrentStage = LifecycleStage.PostInboxInline };
      await receptorInvoker.InvokeAsync(typedEnvelope, LifecycleStage.PostInboxInline, lifecycleContext, ct);

      // Not for an event something in this service applies later: the collective sink fires these for a
      // collective event once its apply commits (#1676).
      if (ReceivedEventPostPerspectiveStages.FiredOnReceipt(work.MessageType, message, scopedProvider)) {
        await InvokePostLifecycleForEventAsync(work, typedEnvelope, receptorInvoker, lifecycleContext, scopedProvider, DetachedWork.Track, ct);
      }
    }
  }

  /// <summary>
  /// Invokes PostLifecycle stages for an event without perspectives.
  /// </summary>
  /// <remarks>Internal rather than private so its failure path, which must still end the tracking it began, can be
  /// driven directly (#2228).</remarks>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/LifecycleTrackingEndsOnFailureTests.cs:ServiceBusConsumer_PostLifecycleStageThrows_EndsItsTrackingAsync</tests>
  internal static async Task InvokePostLifecycleForEventAsync(
    InboxWork work, IMessageEnvelope typedEnvelope, IReceptorInvoker receptorInvoker,
    LifecycleExecutionContext lifecycleContext, IServiceProvider scopedProvider, Action<Task> trackDetachedTask,
    CancellationToken ct) {
    var coordinator = scopedProvider.GetService<ILifecycleCoordinator>();
    if (coordinator is not null) {
      var eventId = work.Envelope.MessageId.Value;
      var tracking = coordinator.BeginTracking(
        LifecycleTrackingPath.Inbox, eventId, typedEnvelope, LifecycleStage.PostLifecycleDetached, MessageSource.Inbox);
      try {
        await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleDetached, scopedProvider, ct);
        await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleInline, scopedProvider, ct);
        // Wait for detached tasks to complete before abandoning tracking
        // This ensures PostLifecycleDetached (which fires in Task.Run) completes
        // before the worker's DrainDetachedAsync returns.
        await tracking.DrainDetachedAsync();
      } finally {
        // #2228: this path began the entry, so it ends it whatever the stages did; nothing else would.
        coordinator.AbandonTracking(LifecycleTrackingPath.Inbox, eventId);
      }
    } else {
      var scopeFactory = scopedProvider.GetRequiredService<IServiceScopeFactory>();
      var detachedTask = _fireDetachedStageStaticAsync(scopeFactory, typedEnvelope, LifecycleStage.PostLifecycleDetached, lifecycleContext);
      trackDetachedTask(detachedTask);

      lifecycleContext = lifecycleContext with { CurrentStage = LifecycleStage.PostLifecycleInline };
      await receptorInvoker.InvokeAsync(typedEnvelope, LifecycleStage.PostLifecycleInline, lifecycleContext, ct);
    }
  }


  // The payload's own startup handlers, or those a converter kept of what it was (#2837).
  // Internal for its test: the receive loop always has a payload by then, and one that is null is handled by nothing.
  internal bool RuntimeHandles(object? payload, LifecycleStage stage) =>
    RuntimeHasReceptors(payload?.GetType(), stage) || ConvertedOriginals.HasKept(payload, _runtimeReceptorRegistry, stage);

  /// <summary>
  /// Whether any receptor was registered at runtime for this message type at this stage. Internal
  /// so the unresolved-type answer can be asserted directly; the callers pass a type that a wire
  /// name may not have resolved to.
  /// </summary>
  internal bool RuntimeHasReceptors(Type? messageType, LifecycleStage stage) {
    if (messageType is null) {
      return false;
    }
    return _runtimeReceptorRegistry.GetReceptorsFor(messageType, stage).Count > 0;
  }

  /// <summary>Fires a detached lifecycle stage in a scope of its own, without waiting for it.</summary>
  /// <remarks>
  /// The stage outlives the message's handling, so it never runs on the handling's token; only the host stopping ends
  /// it, and the task is started without a token so a stage the stop ends is still logged (#2661).
  /// </remarks>
  private void _fireDetachedStage(
      IMessageEnvelope envelope, LifecycleStage stage,
      LifecycleExecutionContext context, bool thenImmediateDetached = false) {
    var task = Task.Run(async () => {
      var ct = CancellationToken.None;
      try {
        await using var scope = _scopeFactory.CreateAsyncScope();
        ct = DetachedStageCancellation.HostStopping(scope.ServiceProvider);
        await SecurityContextHelper.EstablishFullContextAsync(envelope, scope.ServiceProvider, ct);
        var invoker = scope.ServiceProvider.GetService<IReceptorInvoker>();
        if (invoker is null) {
          return;
        }
        var ctx = context with { CurrentStage = stage };
        await invoker.InvokeAsync(envelope, stage, ctx, ct);
        if (thenImmediateDetached) {
          await invoker.InvokeAsync(envelope, LifecycleStage.ImmediateDetached,
            ctx with { CurrentStage = LifecycleStage.ImmediateDetached }, ct);
        }
      } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        LogDetachedStageStopped(_logger, stage, envelope.MessageId.Value);
      } catch (Exception ex) {
        LogDetachedStageError(_logger, ex, stage, envelope.MessageId.Value);
      }
    }, CancellationToken.None);
    DetachedWork.Track(task);
  }

  /// <summary>
  /// Waits for all in-flight detached tasks to complete.
  /// Used for graceful shutdown and testing.
  /// </summary>
  internal async ValueTask DrainDetachedAsync() {
    await DetachedWork.DrainAsync(CancellationToken.None).ConfigureAwait(false);
  }

  private static Task _fireDetachedStageStaticAsync(
      IServiceScopeFactory scopeFactory, IMessageEnvelope envelope,
      LifecycleStage stage, LifecycleExecutionContext context) {
    return Task.Run(async () => {
      var ct = CancellationToken.None;
      try {
        await using var scope = scopeFactory.CreateAsyncScope();
        ct = DetachedStageCancellation.HostStopping(scope.ServiceProvider);
        await SecurityContextHelper.EstablishFullContextAsync(envelope, scope.ServiceProvider, ct);
        var invoker = scope.ServiceProvider.GetService<IReceptorInvoker>();
        if (invoker is null) {
          return;
        }
        var ctx = context with { CurrentStage = stage };
        await invoker.InvokeAsync(envelope, stage, ctx, ct);
      } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        // The host's stop ran out the detached stages' grace period with this one still running (#2683)
        using var logScope = scopeFactory.CreateScope();
        ILogger stopLogger = logScope.ServiceProvider.GetLoggerOrNullLogger<ServiceBusConsumerWorker>();
        LogDetachedStageStopped(stopLogger, stage, envelope.MessageId.Value);
      } catch (OperationCanceledException ex) {
        // Its token was not canceled, so this cancellation is the receptor's own: the stage did not finish (#2661)
        using var logScope = scopeFactory.CreateScope();
        LogDetachedStageCanceled(logScope.ServiceProvider.GetLoggerOrNullLogger<ServiceBusConsumerWorker>(), ex, stage, envelope.MessageId.Value);
      } catch (Exception ex) {
        // Errors normally surface via receptor telemetry, but a throw BEFORE telemetry (DI scope /
        // security-context failure) would fail the detached stage invisibly. Resolve a logger from a
        // fresh scope (the work scope is already disposed) and record it via LoggerMessage.
        using var logScope = scopeFactory.CreateScope();
        ILogger detachedLogger = logScope.ServiceProvider.GetLoggerOrNullLogger<ServiceBusConsumerWorker>();
        LogDetachedStageError(detachedLogger, ex, stage, envelope.MessageId.Value);
      }
    });
  }

  [LoggerMessage(
    Level = LogLevel.Error,
    Message = "Detached lifecycle stage {Stage} failed for message {MessageId}"
  )]
  private static partial void LogDetachedStageError(ILogger logger, Exception ex, LifecycleStage stage, Guid messageId);

  [LoggerMessage(
    EventId = 24,
    Level = LogLevel.Error,
    Message = "Detached lifecycle stage {Stage} failed for message {MessageId}"
  )]
  private static partial void LogDetachedStageError(ILogger logger, Exception ex, LifecycleStage stage, Guid? messageId);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Detached lifecycle stage {Stage} for message {MessageId} was canceled by its receptor before it finished")]
  private static partial void LogDetachedStageCanceled(ILogger logger, Exception ex, LifecycleStage stage, Guid messageId);

  [LoggerMessage(Level = LogLevel.Information, Message = "Detached lifecycle stage {Stage} for message {MessageId} did not finish: the host is stopping")]
  private static partial void LogDetachedStageStopped(ILogger logger, LifecycleStage stage, Guid messageId);

  /// <summary>
  /// Creates InboxMessage for work coordinator pattern.
  /// Handles envelopes from transport which may be strongly-typed or JsonElement-typed.
  /// The actual type information is preserved in envelopeTypeFromTransport for later deserialization.
  /// </summary>
  private InboxMessage _serializeToNewInboxMessage(TransportMessage message, IServiceProvider scopeServiceProvider) {
    var (envelope, envelopeTypeFromTransport) = message;
    // Envelopes from transport can be:
    // 1. Strongly-typed: MessageEnvelope<ProductCreatedEvent> - needs serialization to JsonElement form
    // 2. JsonElement-typed: MessageEnvelope<JsonElement> - already in storage form

    if (string.IsNullOrWhiteSpace(envelopeTypeFromTransport)) {
      throw new InvalidOperationException(
        $"EnvelopeType is required from transport but was null/empty. MessageId: {envelope.MessageId}. " +
        "This indicates a bug in the transport layer - envelope type must be preserved during transmission.");
    }

    // Extract message type from envelope type string
    // Example: "MessageEnvelope`1[[MyApp.ProductCreatedEvent, MyApp]], Whizbang.Core"
    // We need to extract: "MyApp.ProductCreatedEvent, MyApp"
    var messageTypeName = _extractMessageTypeFromEnvelopeType(envelopeTypeFromTransport);

    // Get payload to check its type
    var payload = envelope.Payload;
    var payloadType = payload?.GetType() ?? typeof(object);

    // Check if envelope/payload is already in JsonElement form
    // CRITICAL: Must check payload type, not just envelope type, because envelope could be
    // IMessageEnvelope<object> with a JsonElement payload
    IMessageEnvelope<JsonElement> jsonEnvelope;
    if (envelope is IMessageEnvelope<JsonElement> alreadyJsonEnvelope) {
      // Envelope is correctly typed as IMessageEnvelope<JsonElement> - use directly
      jsonEnvelope = alreadyJsonEnvelope;
    } else if (payloadType == typeof(JsonElement)) {
      // Payload is JsonElement but envelope is not IMessageEnvelope<JsonElement>
      // This means envelope is probably IMessageEnvelope<object> with JsonElement payload
      // DEFENSIVE: This should not happen - envelopes from transport should be strongly-typed
      throw new InvalidOperationException(
        $"Envelope has JsonElement payload but envelope type is {TypeNameFormatter.ForLog(envelope.GetType())}. " +
        $"MessageId: {envelope.MessageId}. " +
        "This indicates double-serialization or incorrect envelope creation. " +
        "Envelopes from transport must be strongly-typed (e.g., MessageEnvelope<ProductCreatedEvent>), " +
        "not MessageEnvelope<object> or MessageEnvelope<JsonElement>.");
    } else if (ReceivedInboxMessageBuilder.AsSent(envelope, message.ReceivedPayload) is { } asSent) {
      // #3389: the payload its sender wrote, not this build's reading of it.
      jsonEnvelope = asSent;
    } else {
      // Strongly-typed envelope with no sent payload to keep - need to serialize it to JsonElement form for storage
      var serializer = _envelopeSerializer;

      // The payload's type is known only at run time: the untyped member writes it under that type, with no
      // SerializeEnvelope<T> built for it by reflection, which native AOT cannot guarantee (#3137).
      jsonEnvelope = serializer.SerializeEnvelope(envelope).JsonEnvelope;

      // NOTE: We use envelopeTypeFromTransport instead of serialized.EnvelopeType
      // because the transport's metadata is authoritative
    }

    // The event catalog decides by name (reliable for a JsonElement payload); the payload's marker is the
    // fallback for a host with no catalog. Shared with dead-letter recovery (#1664).
    var isEvent = ReceivedInboxMessageBuilder.ClassifiesAsEvent(scopeServiceProvider, messageTypeName, payload);

    var streamId = _extractStreamId(envelope);
    var simpleTypeName = TypeNameFormatter.GetSimpleName(messageTypeName);
    LogSerializeInboxMessage(_logger, envelope.MessageId.Value, simpleTypeName, isEvent, streamId);

    // The row itself (handler name, stream guard, name-first flags and TTL, and the producer's identity
    // from the envelope) is built by the helper both consumer workers share (#739).
    var inboxMessage = ReceivedInboxMessageBuilder.Build(
      new ReceivedInboxMessageBuilder.ReceivedEnvelope(envelope, jsonEnvelope, envelopeTypeFromTransport, messageTypeName, isEvent),
      ReceivedInboxMessageBuilder.Classify(scopeServiceProvider, envelope, messageTypeName),
      "ServiceBusConsumer.Inbox", _eventMarkerResolver, _ephemeralModeResolver,
      scopeServiceProvider.GetService<ReceivedOriginStampMonitor>(),
      scopeServiceProvider.GetService<System.Text.Json.JsonSerializerOptions>(),
      scopeServiceProvider.GetService<SequenceGapWaitPolicy>());

    LogCreatedInboxMessage(_logger, inboxMessage.MessageId, inboxMessage.IsEvent, inboxMessage.StreamId,
      inboxMessage.MessageType, inboxMessage.EnvelopeType, jsonEnvelope.Payload.ValueKind);

    return inboxMessage;
  }

  /// <summary>
  /// Extracts the message type name from an envelope type name.
  /// Parses "MessageEnvelope`1[[MyApp.CreateProductCommand, MyApp]], Whizbang.Core"
  /// and returns "MyApp.CreateProductCommand, MyApp".
  /// </summary>
  private static string _extractMessageTypeFromEnvelopeType(string envelopeTypeName) {
    // The one parser of envelope type names (issue #698).
    var messageTypeName = Whizbang.Core.Messaging.EnvelopeTypeNameHelper.ExtractInnerTypeName(envelopeTypeName)
      ?? throw new InvalidOperationException(
        $"Invalid envelope type name format: '{envelopeTypeName}'. " +
        "Expected format: 'MessageEnvelope`1[[MessageType, Assembly]], EnvelopeAssembly'");

    if (string.IsNullOrWhiteSpace(messageTypeName)) {
      throw new InvalidOperationException(
        $"Failed to extract message type name from envelope type: '{envelopeTypeName}'");
    }

    return messageTypeName;
  }

  /// <summary>
  /// Extracts stream_id from envelope for stream-based ordering.
  /// Uses [StreamId] attribute value stored in metadata as "AggregateId" for backward compatibility.
  /// </summary>
  private static Guid _extractStreamId(IMessageEnvelope envelope) => StreamIdentity.Of(envelope);

  /// <summary>
  /// Stops the worker and disposes all subscriptions.
  /// </summary>
  public override async Task StopAsync(CancellationToken cancellationToken) {
    LogWorkerStoppingGracefully(_logger);

    // Stop obeying the run permit first: the subscriptions it would pause or resume are about to be disposed.
    _obedience?.Dispose();
    // Dispose all subscriptions first so no new messages enter the serializer.
    foreach (var subscription in _subscriptions) {
      subscription.Dispose();
    }

    // Drain in-flight per-stream work before exiting.
    await _streamSerializer.FlushAndStopAsync(cancellationToken).ConfigureAwait(false);

    await base.StopAsync(cancellationToken);

    // The detached lifecycle stages still running finish before the host disposes the container (#1721)
    await DetachedWork.DrainAsync(cancellationToken).ConfigureAwait(false);
  }

  // ========================================
  // High-Performance LoggerMessage Delegates
  // ========================================

  [LoggerMessage(
    EventId = 30,
    Level = LogLevel.Warning,
    Message = "A subscription to {Topic} established while the run permit is closed could not be paused; it receives until "
      + "the permit reopens or the instance stops"
  )]
  private static partial void LogPauseUnderClosedPermitFailed(ILogger logger, Exception exception, string topic);

  [LoggerMessage(
    EventId = 1,
    Level = LogLevel.Information,
    Message = "ServiceBusConsumerWorker starting - creating subscriptions..."
  )]
  static partial void LogWorkerStarting(ILogger logger);

  [LoggerMessage(
    EventId = 2,
    Level = LogLevel.Information,
    Message = "Subscribed to topic {TopicName} with subscription {SubscriptionName}"
  )]
  static partial void LogSubscribedToTopic(ILogger logger, string topicName, string subscriptionName);

  [LoggerMessage(
    EventId = 3,
    Level = LogLevel.Information,
    Message = "ServiceBusConsumerWorker subscriptions ready ({Count} subscriptions)"
  )]
  static partial void LogSubscriptionsReady(ILogger logger, int count);

  [LoggerMessage(
    EventId = 25,
    Level = LogLevel.Debug,
    Message = "Serializing to InboxMessage: MessageId={MessageId}, PayloadType={PayloadType}, IsEvent={IsEvent}, StreamId={StreamId}"
  )]
  static partial void LogSerializeInboxMessage(ILogger logger, Guid messageId, string payloadType, bool isEvent, Guid streamId);

  [LoggerMessage(
    EventId = 4,
    Level = LogLevel.Error,
    Message = "Failed to start ServiceBusConsumerWorker - subscriptions not ready"
  )]
  static partial void LogFailedToStart(ILogger logger, Exception ex);

  [LoggerMessage(
    EventId = 5,
    Level = LogLevel.Information,
    Message = "ServiceBusConsumerWorker background processing started"
  )]
  static partial void LogBackgroundProcessingStarted(ILogger logger);

  [LoggerMessage(
    EventId = 6,
    Level = LogLevel.Information,
    Message = "ServiceBusConsumerWorker is stopping..."
  )]
  static partial void LogWorkerStopping(ILogger logger);

  [LoggerMessage(
    EventId = 8,
    Level = LogLevel.Information,
    Message = "Processing message {MessageId} from Service Bus"
  )]
  static partial void LogProcessingMessage(ILogger logger, MessageId messageId);

  [LoggerMessage(
    EventId = 9,
    Level = LogLevel.Information,
    Message = "Message {MessageId} already processed (duplicate), skipping"
  )]
  static partial void LogMessageAlreadyProcessed(ILogger logger, MessageId messageId);

  [LoggerMessage(
    EventId = 10,
    Level = LogLevel.Debug,
    Message = "Message {MessageId} accepted for processing ({WorkCount} inbox work items)"
  )]
  static partial void LogMessageAcceptedForProcessing(ILogger logger, MessageId messageId, int workCount);

  [LoggerMessage(
    EventId = 11,
    Level = LogLevel.Debug,
    Message = "Invoked perspectives for {EventType} (message {MessageId})"
  )]
  static partial void LogInvokedPerspectives(ILogger logger, string eventType, Guid messageId);

  [LoggerMessage(
    EventId = 12,
    Level = LogLevel.Warning,
    Message = "Failed to invoke perspectives - Event: {EventType}, HasInvoker: {HasInvoker}"
  )]
  static partial void LogFailedToInvokePerspectives(ILogger logger, string eventType, bool hasInvoker);

  [LoggerMessage(
    EventId = 13,
    Level = LogLevel.Debug,
    Message = "Queued completion for {MessageId} with status {Status}"
  )]
  static partial void LogQueuedCompletion(ILogger logger, Guid messageId, MessageProcessingStatus status);

  // #1976: a failed message is retried (redelivered, or its inbox failure counted against the attempts bound) and
  // dead-lettered only at the bound, which logs the dead-letter record, so the attempt is a Warning.
  [LoggerMessage(
    EventId = 14,
    Level = LogLevel.Warning,
    Message = "Queued failure for {MessageId}: {Error}"
  )]
  static partial void LogQueuedFailure(ILogger logger, Guid messageId, string error);

  [LoggerMessage(
    EventId = 15,
    Level = LogLevel.Debug,
    Message = "Successfully processed message {MessageId}"
  )]
  static partial void LogSuccessfullyProcessedMessage(ILogger logger, MessageId messageId);

  // #1976: a failed message is retried (redelivered, or its inbox failure counted against the attempts bound) and
  // dead-lettered only at the bound, which logs the dead-letter record, so the attempt is a Warning.
  [LoggerMessage(
    EventId = 16,
    Level = LogLevel.Warning,
    Message = "Error processing message {MessageId}"
  )]
  static partial void LogErrorProcessingMessage(ILogger logger, MessageId messageId, Exception ex);

  [LoggerMessage(
    EventId = 17,
    Level = LogLevel.Error,
    Message = "Could not resolve JsonTypeInfo for message type {MessageType} for message {MessageId}"
  )]
  static partial void LogCouldNotResolveJsonTypeInfo(ILogger logger, string messageType, Guid messageId);

  [LoggerMessage(
    EventId = 18,
    Level = LogLevel.Error,
    Message = "Failed to deserialize event payload from envelope for message {MessageId}"
  )]
  static partial void LogFailedToDeserializeEvent(ILogger logger, Guid messageId, Exception ex);

  [LoggerMessage(
    EventId = 19,
    Level = LogLevel.Information,
    Message = "ServiceBusConsumerWorker stopping..."
  )]
  static partial void LogWorkerStoppingGracefully(ILogger logger);

  [LoggerMessage(
    EventId = 20,
    Level = LogLevel.Debug,
    Message = "ServiceBus before FlushAsync: MessageId={MessageId}, IsEvent={IsEvent}, StreamId={StreamId}"
  )]
  static partial void LogBeforeFlush(ILogger logger, Guid messageId, bool isEvent, Guid? streamId);

  [LoggerMessage(
    EventId = 21,
    Level = LogLevel.Debug,
    Message = "ServiceBus after FlushAsync: TotalInboxWork={InboxWorkCount}, TotalOutboxWork={OutboxWorkCount}, TotalPerspectiveWork={PerspectiveWorkCount}"
  )]
  static partial void LogAfterFlush(ILogger logger, int inboxWorkCount, int outboxWorkCount, int perspectiveWorkCount);

  [LoggerMessage(
    EventId = 22,
    Level = LogLevel.Debug,
    Message = "ServiceBus work returned for MessageId={MessageId}: InboxWork={InboxCount}, IsEvent={IsEvent}"
  )]
  static partial void LogWorkReturned(ILogger logger, Guid messageId, int inboxCount, bool isEvent);

  [LoggerMessage(
    EventId = 23,
    Level = LogLevel.Debug,
    Message = "ServiceBus created InboxMessage: MessageId={MessageId}, IsEvent={IsEvent}, StreamId={StreamId}, MessageType={MessageType}, EnvelopeType={EnvelopeType}, PayloadType={PayloadType}"
  )]
  static partial void LogCreatedInboxMessage(ILogger logger, Guid messageId, bool isEvent, Guid? streamId, string messageType, string? envelopeType, JsonValueKind payloadType);

  [LoggerMessage(
    EventId = 26,
    Level = LogLevel.Debug,
    Message = "ServiceBus message {MessageId} of unsubscribed type {EnvelopeType} stored settled without processing: no consumer registered on this service"
  )]
  static partial void LogDroppedUnsubscribedType(ILogger logger, global::Whizbang.Core.ValueObjects.MessageId messageId, string envelopeType);

  [LoggerMessage(
    EventId = 27,
    Level = LogLevel.Warning,
    Message = "ServiceBus message {MessageId} ({MessageType}) was not handled: a receptor interceptor denied it with DeniedAction.{Action}. Reason: {Reason}"
  )]
  static partial void LogReceptorDenied(ILogger logger, Guid messageId, string messageType,
    Security.Attributes.DeniedAction action, string reason);

  [LoggerMessage(
    EventId = 28,
    Level = LogLevel.Information,
    Message = "ServiceBus message {MessageId} was denied, but its inbox row was already gone when it was dead-lettered"
  )]
  static partial void LogDeniedRowAlreadyGone(ILogger logger, Guid messageId);

  [LoggerMessage(
    EventId = 29,
    Level = LogLevel.Warning,
    Message = "ServiceBus message {MessageId} was denied and could not be moved to the dead-letter store; its row is failed instead"
  )]
  static partial void LogDeniedDeadLetterFailed(ILogger logger, Guid messageId, Exception ex);
}

/// <summary>
/// Configuration options for ServiceBusConsumerWorker.
/// </summary>
public class ServiceBusConsumerOptions {
  /// <summary>
  /// List of topic subscriptions to consume messages from.
  /// </summary>
  public List<TopicSubscription> Subscriptions { get; set; } = [];
}

/// <summary>
/// Configuration for a single topic subscription.
/// </summary>
/// <param name="TopicName">The Service Bus topic name</param>
/// <param name="SubscriptionName">The subscription name for this consumer</param>
/// <param name="DestinationFilter">Optional destination filter value (e.g., "inventory-service")</param>
public record TopicSubscription(string TopicName, string SubscriptionName, string? DestinationFilter = null);
