// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Transports.AzureServiceBus;

/// <summary>
/// Azure Service Bus implementation of ITransport.
/// Provides reliable, ordered message delivery using Azure Service Bus topics and subscriptions.
/// </summary>
/// <tests>No tests found</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1848:Use the LoggerMessage delegates", Justification = "Transport implementation with diagnostic logging - I/O bound operations where LoggerMessage overhead isn't justified")]
public partial class AzureServiceBusTransport : ITransport, ITransportWithRecovery, IAsyncDisposable {
  private const string ENVELOPE_TYPE_PROPERTY = "EnvelopeType";

  /// <summary>Transport identifier on poison-detection capability reports and quarantine metrics.</summary>
  private const string ASB_TRANSPORT_TAG = "azure-service-bus";

  private readonly IServiceBusAdminClient? _adminClient;
  private readonly ILogger<AzureServiceBusTransport> _logger;
  private readonly Dictionary<string, ServiceBusSender> _senders = [];
  private readonly SemaphoreSlim _senderLock = new(1, 1);
  private readonly AzureServiceBusOptions _options;
  private readonly JsonSerializerOptions _jsonOptions;
  /// <summary>
  /// The receive-side policy: given a broker message, what to do with it.
  /// </summary>
  /// <remarks>
  /// Init-settable and internal so a test can substitute a policy that names an action this
  /// transport's switch does not know. Every decision the real policy produces names one of the
  /// four defined actions, so the switch's unknown-action guard - the thing that stops a future
  /// action from being silently treated as "process" - is otherwise unreachable.
  /// </remarks>
  internal AsbReceiveDecisionMaker DecisionMaker { get; init; } = new();
  private readonly Whizbang.Core.Messaging.IRawReceptorRegistry? _rawReceptorRegistry;
  private readonly Whizbang.Core.Security.ReceptorInterceptorPipeline? _receptorInterceptors;
  private readonly Whizbang.Core.Messaging.IMessageTypeBinder _typeBinder;
  private readonly Whizbang.Core.Routing.IPoisonMessageDetector? _poisonDetector;

  /// <summary>Last age-capability value reported per entity — see <c>_buildPoisonContext</c>.</summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _reportedAgeCapability = new(StringComparer.Ordinal);
  private readonly bool _isEmulator;
  private readonly TimeProvider _timeProvider;
  private Func<CancellationToken, Task>? _recoveryHandler;
  private bool _disposed;
  private bool _isInitialized;
  private int _sessionSubscriptionCount;
  private readonly System.Collections.Concurrent.ConcurrentDictionary<(string TopicName, string SubscriptionName), byte> _activeSubscriptionKeys = new();
  /// <summary>The latest subscription to each entity: the one a receive-liveness stall is recovered on (#3331).</summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<(string TopicName, string SubscriptionName), AzureServiceBusSubscription> _watchedSubscriptions = new();

  /// <summary>
  /// Snapshot of the (topic, subscription) pairs this transport has subscribed — the fleet
  /// dead-letter drainer enumerates these on every drain pass so subscriptions established
  /// after container build still get their broker DLQs drained.
  /// </summary>
  internal IReadOnlyCollection<(string TopicName, string SubscriptionName)> ActiveSubscriptions
    => [.. _activeSubscriptionKeys.Keys];

  /// <summary>
  /// The client this transport's namespace is reached through. A multi-namespace host has one per
  /// namespace, and draining a namespace's dead-letter queues needs that namespace's client.
  /// </summary>
  internal ServiceBusClient Client { get; }

  // ===== Adaptive session acceptors =====
  // One governor per session subscription; the sweep loop is shared (one PeriodicTimer per
  // transport, same idiom as the receive-liveness watchdog — no busy loops, no per-sub timers).
  private readonly Lock _acceptorLock = new();
  private readonly List<AcceptorGovernorRegistration> _acceptorGovernors = [];
  private readonly CancellationTokenSource _acceptorLoopStopSource = new();
  private Task? _acceptorLoopTask;

  // Latest idle ops-rate projection — the managed-health surface reads this to decide whether
  // the receive machinery's idle spend alone should degrade the transport component.
  private readonly Lock _projectionLock = new();
  private AsbOpsRateProjection? _idleOpsProjection;

  // Exports each live processor's orphaned-receiver count; null when the container has no metrics.
  private readonly AsbAcceptorMetrics? _acceptorMetrics;

  /// <summary>
  /// One governed session subscription: its governor, the processor that currently holds it (a
  /// recycle replaces it), how to create a replacement, and the receivers the current processor has
  /// orphaned (issue #2654).
  /// </summary>
  private sealed class AcceptorGovernorRegistration(AsbAcceptorGovernor governor, string topicName, string subscriptionName) {
    private readonly Lock _sync = new();
    private ServiceBusSessionProcessor _processor = null!;
    private int _appliedConcurrency;
    private int _orphanedReceivers;

    public AsbAcceptorGovernor Governor { get; } = governor;
    public string TopicName { get; } = topicName;
    public string SubscriptionName { get; } = subscriptionName;

    /// <summary>Creates and wires a session processor at the given concurrency, not yet started.</summary>
    public Func<int, ServiceBusSessionProcessor> CreateProcessor { get; set; } = null!;

    /// <summary>The subscription the processor serves; set before the registration is listed.</summary>
    public AzureServiceBusSubscription Subscription { get; set; } = null!;

    public ServiceBusSessionProcessor Processor {
      get {
        lock (_sync) {
          return _processor;
        }
      }
    }

    public int OrphanedReceivers {
      get {
        lock (_sync) {
          return _orphanedReceivers;
        }
      }
    }

    /// <summary>Makes <paramref name="processor"/>, created at <paramref name="concurrency"/>, the current one, with no orphans.</summary>
    public void Bind(ServiceBusSessionProcessor processor, int concurrency) {
      lock (_sync) {
        _processor = processor;
        _appliedConcurrency = concurrency;
        _orphanedReceivers = 0;
      }
    }

    /// <summary>
    /// Resizes the current processor. A decrease leaves the SDK holding the surplus receivers until
    /// the processor closes, so it is counted against the processor. Applied under the lock so
    /// concurrent session events resize the processor in the order they decided.
    /// </summary>
    public void Apply(int target) {
      lock (_sync) {
        _processor.UpdateConcurrency(target, maxConcurrentCallsPerSession: 1);
        if (target < _appliedConcurrency) {
          _orphanedReceivers += _appliedConcurrency - target;
        }
        _appliedConcurrency = target;
      }
    }

    /// <summary>
    /// Brings the current processor up to the governor's concurrency when it grew while a
    /// replacement was being started at the size read before.
    /// </summary>
    public void CatchUp() {
      var target = Governor.CurrentConcurrency;
      lock (_sync) {
        if (target > _appliedConcurrency) {
          _processor.UpdateConcurrency(target, maxConcurrentCallsPerSession: 1);
          _appliedConcurrency = target;
        }
      }
    }
  }

  /// <summary>
  /// The receivers each live governed processor has orphaned, read by the
  /// <c>whizbang.transport.asb.orphaned_receivers</c> gauge.
  /// </summary>
  internal IReadOnlyList<(string TopicName, string SubscriptionName, int OrphanedReceivers)> OrphanedReceiverCounts() {
    lock (_acceptorLock) {
      return [.. _acceptorGovernors.Select(static r => (r.TopicName, r.SubscriptionName, r.OrphanedReceivers))];
    }
  }

  /// <summary>
  /// The constructor published before <see cref="AsbAcceptorMetrics"/> was added (#2654), kept so a consumer
  /// compiled against it still binds; it builds the same transport with no acceptor metrics.
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#adaptive-acceptors</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AsbAcceptorOrphanedReceiverTests.cs:ThePreviouslyPublishedConstructor_StillBuildsAWorkingTransportAsync</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The published signature, kept unchanged for binary compatibility.")]
  public AzureServiceBusTransport(
    ServiceBusClient client,
    JsonSerializerOptions jsonOptions,
    AzureServiceBusOptions? options,
    ILogger<AzureServiceBusTransport>? logger,
    IServiceBusAdminClient? adminClient,
    Whizbang.Core.Messaging.IReceptorRegistry? receptorRegistry,
    Whizbang.Core.Perspectives.IPerspectiveRunnerRegistry? perspectiveRegistry,
    Whizbang.Core.Messaging.IRawReceptorRegistry? rawReceptorRegistry,
    Whizbang.Core.Messaging.IMessageTypeBinder? typeBinder,
    IMessageDiscardPolicy? discardPolicy,
    IReadOnlySet<string>? absorbedNamespaces,
    TimeProvider? timeProvider,
    Whizbang.Core.Routing.IPoisonMessageDetector? poisonDetector,
    Whizbang.Core.Security.ReceptorInterceptorPipeline? receptorInterceptors
  ) : this(
    client, jsonOptions, options, logger, adminClient, receptorRegistry, perspectiveRegistry, rawReceptorRegistry,
    typeBinder, discardPolicy, absorbedNamespaces, timeProvider, poisonDetector, receptorInterceptors, acceptorMetrics: null) {
  }

  /// <summary>
  /// Initializes a new instance of AzureServiceBusTransport with a shared ServiceBusClient.
  /// The transport does NOT dispose the injected client - the DI container manages its lifetime.
  /// </summary>
  /// <param name="client">Shared ServiceBusClient instance (managed by DI container)</param>
  /// <param name="jsonOptions">JSON serialization options</param>
  /// <param name="options">Optional transport configuration</param>
  /// <param name="logger">Optional logger instance</param>
  /// <param name="adminClient">Optional admin client for auto-provisioning infrastructure</param>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Transport composes the ServiceBus client + admin client + multiple registries; each is independent and optional, bundling would obscure DI registration intent.")]
  public AzureServiceBusTransport(
    ServiceBusClient client,
    JsonSerializerOptions jsonOptions,
    AzureServiceBusOptions? options = null,
    ILogger<AzureServiceBusTransport>? logger = null,
    IServiceBusAdminClient? adminClient = null,
    Whizbang.Core.Messaging.IReceptorRegistry? receptorRegistry = null,
    Whizbang.Core.Perspectives.IPerspectiveRunnerRegistry? perspectiveRegistry = null,
    Whizbang.Core.Messaging.IRawReceptorRegistry? rawReceptorRegistry = null,
    Whizbang.Core.Messaging.IMessageTypeBinder? typeBinder = null,
    IMessageDiscardPolicy? discardPolicy = null,
    IReadOnlySet<string>? absorbedNamespaces = null,
    TimeProvider? timeProvider = null,
    Whizbang.Core.Routing.IPoisonMessageDetector? poisonDetector = null,
    Whizbang.Core.Security.ReceptorInterceptorPipeline? receptorInterceptors = null,
    AsbAcceptorMetrics? acceptorMetrics = null
  ) {
    // #1996: held only when an interceptor is registered, so a raw receptor otherwise costs one null check
    _receptorInterceptors = receptorInterceptors is { IsEmpty: false } ? receptorInterceptors : null;
    using var activity = WhizbangActivitySource.Transport.StartActivity("AzureServiceBusTransport.Initialize");

    ArgumentNullException.ThrowIfNull(client);
    ArgumentNullException.ThrowIfNull(jsonOptions);

    Client = client;
    _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<AzureServiceBusTransport>.Instance;
    _adminClient = adminClient;

    // Detect emulator from client endpoint
    var endpoint = client.FullyQualifiedNamespace;
    _isEmulator = endpoint.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                  endpoint.Contains("127.0.0.1");

    _jsonOptions = jsonOptions;
    _options = options ?? new AzureServiceBusOptions();
    _timeProvider = timeProvider ?? TimeProvider.System;
    _sessionGovernor = new SessionOccupancyGovernor(_options.MaxAutoLockRenewalDuration);
    // #1720: the receptor and perspective registries, the discard policy and the absorbed namespaces decided which
    // received messages were dropped unstored because nothing here consumes them. Every message is stored now and the
    // consumer decides any skip after storage, so these are no longer consulted on receive; the parameters stay so
    // existing registrations compile.
    _ = (receptorRegistry, perspectiveRegistry, discardPolicy, absorbedNamespaces);
    _rawReceptorRegistry = rawReceptorRegistry;
    // Slice 4 — default to the multi-pass binder so the registry-miss → binder-cascade
    // fallback works without explicit DI configuration. Tests can inject a fake.
    _typeBinder = typeBinder ?? new Whizbang.Core.Messaging.MultiPassMessageTypeBinder();
    _poisonDetector = poisonDetector;
    _acceptorMetrics = acceptorMetrics;
    _acceptorMetrics?.Track(this);

    // Log admin client availability
    if (_adminClient != null) {
      _logger.LogInformation("Admin client provided - auto-provisioning enabled");
    } else {
      _logger.LogInformation("No admin client - auto-provisioning disabled, infrastructure must be pre-provisioned");
    }

    // Receive-liveness watchdog: needs the admin plane to tell healthy-idle from stalled
    // (silence alone would restart quiet-but-healthy services).
    if (_options.EnableReceiveLivenessWatchdog) {
      if (_adminClient is not null) {
        var adminClientForProbe = _adminClient;
        LivenessWatchdog = new ReceiveLivenessWatchdog(
          _options,
          (topic, sub, ct) => adminClientForProbe.GetSubscriptionActiveMessageCountAsync(topic, sub, ct),
          PeekOldestWaitingAsync,
          (topic, sub, _) => _recoverStalledSubscriptionAsync(topic, sub),
          _timeProvider,
          _logger,
          Random.Shared.NextDouble());
      } else {
        _logger.LogInformation(
          "Receive-liveness watchdog disabled - no admin client available to distinguish idle from stalled subscriptions");
      }
    }

    // Add OTEL tags for observability
    activity?.SetTag("transport.type", "AzureServiceBus");
    activity?.SetTag("transport.emulator", _isEmulator);
    activity?.SetTag("transport.admin_client_available", _adminClient != null);
    activity?.SetTag("transport.auto_provision", _options.AutoProvisionInfrastructure);
  }

  /// <inheritdoc />
  public void SetRecoveryHandler(Func<CancellationToken, Task>? onRecovered) {
    _recoveryHandler = onRecovered;
  }

  /// <summary>
  /// The receive-liveness watchdog, when active (watchdog enabled AND an admin client is
  /// available). Internal so tests drive sweeps deterministically via
  /// <see cref="ReceiveLivenessWatchdog.ProbeAsync"/>.
  /// </summary>
  internal ReceiveLivenessWatchdog? LivenessWatchdog { get; }

  /// <summary>
  /// Test seam for the head peek that supplies backlog AGE. Defaults to a real receiver peek;
  /// tests substitute it so the duty's adapter logic is exercised without a broker.
  /// </summary>
  internal Func<string, string, CancellationToken, Task<DateTimeOffset?>>? OldestEnqueuedTimeProbe { get; set; }

  /// <summary>
  /// The shortest time between two warnings for a failed head peek on one entity. A peek that fails
  /// on every duty tick (a missing permission, a deleted entity) is reported once per interval per
  /// entity rather than on every tick.
  /// </summary>
  internal static readonly TimeSpan BacklogPeekFailureLogInterval = TimeSpan.FromMinutes(5);

  /// <summary>When each entity's last failed head peek was logged, on <see cref="_timeProvider"/>.</summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _lastPeekFailureLogged = new(StringComparer.Ordinal);

  /// <summary>
  /// Samples every subscription this transport currently consumes from (topology arc phase 10):
  /// DEPTH from the management plane, AGE from a single head peek. One management operation and
  /// one peek per entity per call — an observer of idle churn must never become idle churn.
  /// </summary>
  /// <remarks>
  /// A failure on either read degrades that entity's sample rather than the whole pass: depth
  /// without age is still useful, and the duty reports the missing age as a capability gap instead
  /// of silently treating an unknown age as a young one. A failed head peek is logged at Warning with the
  /// entity and the exception, at most once per <see cref="BacklogPeekFailureLogInterval"/> per entity, so
  /// it is never mistaken for an empty entity (#1643).
  /// </remarks>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One sample per live subscription; empty when nothing is subscribed yet.</returns>
  internal async Task<IReadOnlyList<Whizbang.Core.Transports.BacklogSample>> PeekBacklogsAsync(
      CancellationToken cancellationToken) {
    if (LivenessWatchdog is null || _adminClient is null) {
      return [];
    }

    var samples = new List<Whizbang.Core.Transports.BacklogSample>();
    foreach (var (topic, subscription) in LivenessWatchdog.TrackedEntities) {
      long depth;
      try {
        depth = await _adminClient.GetSubscriptionActiveMessageCountAsync(topic, subscription, cancellationToken)
          .ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        continue;  // this entity is unreadable right now; the next tick retries.
      }

      var entity = $"{topic}/{subscription}";
      DateTimeOffset? oldestEnqueued = null;
      try {
        oldestEnqueued = await _peekOldestEnqueuedTimeAsync(topic, subscription, cancellationToken)
          .ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        // Age unavailable on this surface right now: reported as a capability gap upstream, and
        // logged here so a failed peek can be told apart from an empty entity (#1643).
        _logPeekFailureRateLimited(entity, depth, ex);
      }

      samples.Add(new Whizbang.Core.Transports.BacklogSample(
        Entity: entity,
        Depth: depth,
        OldestAge: oldestEnqueued is { } enqueued && enqueued > DateTimeOffset.MinValue
          ? _timeProvider.GetUtcNow() - enqueued
          : null));
    }

    return samples;
  }

  /// <summary>
  /// Logs a failed head peek for <paramref name="entity"/> at Warning, at most once per
  /// <see cref="BacklogPeekFailureLogInterval"/> per entity.
  /// </summary>
  private void _logPeekFailureRateLimited(string entity, long depth, Exception exception) {
    var now = _timeProvider.GetUtcNow();
    if (_lastPeekFailureLogged.TryGetValue(entity, out var last) && now - last < BacklogPeekFailureLogInterval) {
      return;
    }
    _lastPeekFailureLogged[entity] = now;
    LogBacklogHeadPeekFailed(_logger, exception, entity, TypeNameFormatter.ForLog(exception.GetType()), exception.Message, depth);
  }

  [LoggerMessage(Level = LogLevel.Warning, Message = "Backlog head peek failed for {Entity} ({ExceptionType}: {ExceptionMessage}); reporting depth {Depth} with no age")]
  private static partial void LogBacklogHeadPeekFailed(
    ILogger logger, Exception exception, string entity, string exceptionType, string exceptionMessage, long depth);

  private async Task<DateTimeOffset?> _peekOldestEnqueuedTimeAsync(
      string topic, string subscription, CancellationToken cancellationToken) {
    if (OldestEnqueuedTimeProbe is { } probe) {
      return await probe(topic, subscription, cancellationToken).ConfigureAwait(false);
    }

    // A head peek neither locks nor settles nor counts against delivery — the cheapest read that
    // can answer "how old is the front of this entity".
    await using var receiver = Client.CreateReceiver(topic, subscription);
    var head = await receiver.PeekMessageAsync(fromSequenceNumber: null, cancellationToken)
      .ConfigureAwait(false);
    return head?.EnqueuedTime;
  }

  /// <summary>
  /// The sequence number of the oldest message still waiting on a subscription, from <paramref name="fromSequenceNumber"/>
  /// on when given, or null when there is none (#3331).
  /// </summary>
  /// <remarks>
  /// A peek works on a session-enabled subscription without accepting a session, returns messages other receivers hold a
  /// lock on, and enumerates in sequence order. It also returns deferred messages, which no receiver is given and the
  /// active count leaves out, so those are passed over.
  /// </remarks>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusTransportLivenessWiringTests.cs:OldestWaitingMessage_DeferredMessagesAhead_AreNotTheStuckMessageAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Integration.Tests/AzureServiceBusBacklogPeekIntegrationTests.cs:OldestWaitingMessage_HeldBySessionReceiver_IsStillReportedAsync</tests>
  internal async Task<long?> PeekOldestWaitingAsync(
      string topic, string subscription, long? fromSequenceNumber, CancellationToken cancellationToken) {
    await using var receiver = Client.CreateReceiver(topic, subscription);
    var head = await receiver.PeekMessageAsync(fromSequenceNumber, cancellationToken).ConfigureAwait(false);
    while (head is { State: ServiceBusMessageState.Deferred }) {
      head = await receiver.PeekMessageAsync(head.SequenceNumber + 1, cancellationToken).ConfigureAwait(false);
    }
    return head?.SequenceNumber;
  }

  /// <summary>
  /// Recovers the one subscription the receive-liveness watchdog found stalled (#3331). Reporting it disconnected has its
  /// caller replace it, as for a processor that stopped, and leaves every other subscription and the messages it is
  /// handling alone. A caller that does not listen for disconnects can only be told through the recovery handler, which
  /// re-establishes everything. A subscription the application has disposed is left as it is.
  /// </summary>
  /// <remarks>
  /// The subscription may still be receiving other messages (#3462). It is replaced whole all the same: the SDK gives no
  /// way to close one session from outside its handler, and the broker does not say which session is stuck. Nothing in
  /// flight is lost: the processor is stopped first, which waits for its handlers, and a message they could not complete
  /// is delivered again.
  /// </remarks>
  /// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusTransportLivenessWiringTests.cs:StalledSubscription_WithADisconnectListener_IsTheOnlyOneReportedAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusTransportLivenessWiringTests.cs:DisposedSubscription_SilentWithABacklog_IsNotRecoveredAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportLivenessHandlingTests.cs:StalledSubscription_StillHandlingAnotherMessage_IsReportedOnceAndTheMessageCompletesAsync</tests>
  private Task _recoverStalledSubscriptionAsync(string topicName, string subscriptionName) {
    if (_watchedSubscriptions.TryGetValue((topicName, subscriptionName), out var subscription)) {
      if (!subscription.IsActive) {
        return Task.CompletedTask;
      }
      if (subscription.HasDisconnectListener) {
        subscription.RaiseDisconnected(
          $"Service Bus processor for {topicName}/{subscriptionName} left a waiting message unreceived and reported no error",
          exception: null);
        return Task.CompletedTask;
      }
    }
    return _invokeRecoveryHandlerAsync();
  }

  /// <summary>
  /// Runs the raw receptor the decision names, if any, with the envelope's payload: once the handler has stored the
  /// message, so a raw receptor never replaces storing it (#1720).
  /// </summary>
  /// <remarks>
  /// The registered receptor interceptors are asked first (#1996), with the message's envelope and the scope it carries.
  /// A quiet drop skips the raw receptor and the message completes; any other denial throws
  /// <see cref="Whizbang.Core.Security.Exceptions.ReceptorInvocationDeniedException"/>, which the settlement step turns
  /// into a broker dead-letter (dead-letter, quarantine) or a redelivery (throw).
  /// </remarks>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusRawReceptorInterceptorTests.cs</tests>
  private async Task _invokeRawReceptorAsync(AsbReceiveDecision decision, CancellationToken cancellationToken) {
    if (decision.RawReceptor is not { } receptor) {
      return;
    }
    // The decision maker sets the payload whenever it names a raw receptor
    var payload = decision.RawPayload!.Value;
    if (_receptorInterceptors is not null) {
      // The decision maker sets the received envelope whenever it names a raw receptor
      var envelope = decision.Envelope!;
      if (!await _receptorInterceptors.AdmitAsync(receptor.GetType(), envelope, envelope.GetCurrentScope(), _logger, cancellationToken)) {
        return;
      }
    }
    await receptor.HandleAsync(payload, cancellationToken);
  }

  /// <summary>
  /// A raw receptor an interceptor denied with dead-letter or quarantine (#1996): dead-lettered at the broker under the
  /// action's own reason, without redelivery, where the dead-letter drain takes it into custody. Returns false for any
  /// other failure, which keeps the redelivery policy.
  /// </summary>
  private static bool _isDeadLetteringDenial(Exception ex, out string reason) {
    reason = ex is Whizbang.Core.Security.Exceptions.ReceptorInvocationDeniedException denied
      ? denied.Action switch {
        Whizbang.Core.Security.Attributes.DeniedAction.DeadLetter => nameof(Whizbang.Core.Messaging.MessageFailureReason.ReceptorDenied),
        Whizbang.Core.Security.Attributes.DeniedAction.Quarantine => nameof(Whizbang.Core.Messaging.MessageFailureReason.ReceptorQuarantined),
        _ => string.Empty,
      }
      : string.Empty;
    return reason.Length > 0;
  }

  /// <summary>
  /// Logs a message handed on as received (one this service cannot read as its typed envelope) at Information, so the
  /// rate stays visible now that it is stored rather than dropped (#1720). No-op for a typed envelope.
  /// </summary>
  private void _logStoredAsReceived(AsbReceiveDecision decision, string messageId) {
    if (decision.Reason != AsbReceiveReason.OK && _logger.IsEnabled(LogLevel.Information)) {
      _logger.LogInformation(
        "ASB receive stored as received. Reason={Reason} EnvelopeType={EnvelopeType} MessageId={MessageId} Detail={Description}",
        decision.Reason, decision.EnvelopeTypeName, messageId, decision.Description);
    }
  }

  /// <summary>
  /// Determines if a Service Bus exception indicates a connection-level error
  /// that warrants triggering subscription recovery.
  /// </summary>
  /// <remarks>
  /// <see cref="ServiceBusFailureReason.ServiceBusy"/> is not one (#2826): it is namespace throttling, which the throttle
  /// pause answers. Rebuilding every subscription cannot help a throttled namespace, and its management-plane calls
  /// count against the same throttle, so treating it as a lost connection kept the namespace throttled.
  /// </remarks>
  /// <param name="ex">The processor's error.</param>
  /// <param name="connectionError">The error as a <see cref="ServiceBusException"/> when it is a connection-level one, so the caller can report its reason without casting again.</param>
  private static bool _isConnectionError(Exception ex, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ServiceBusException? connectionError) {
    connectionError = ex as ServiceBusException;
    return connectionError?.Reason is
      ServiceBusFailureReason.ServiceCommunicationProblem or
      ServiceBusFailureReason.ServiceTimeout;
  }

  /// <summary>
  /// Names a processor failure that stops it receiving for good, or returns <see langword="null"/> for one it recovers
  /// from by itself (#1838).
  /// </summary>
  /// <remarks>
  /// <para>
  /// Only a failure to receive or to accept a session counts: a failed handler, settlement or lock renewal concerns one
  /// message, and the processor keeps receiving. Of those, the ones the processor cannot get past by retrying are:
  /// </para>
  /// <list type="bullet">
  /// <item><description>a <see cref="ServiceBusException"/> the SDK does not mark transient whose reason is
  /// <see cref="ServiceBusFailureReason.MessagingEntityNotFound"/> (the topic or subscription was deleted) or
  /// <see cref="ServiceBusFailureReason.MessagingEntityDisabled"/> (an operator disabled it). Subscribing again
  /// provisions the entity and its filter rules when provisioning is on. With provisioning off a subscribe does not
  /// check that the entity exists, so it succeeds and its processor fails the same way; the transport itself holds
  /// every such processor back and restarts it with backoff, reporting the entity once
  /// (<see cref="_retryUnavailableEntity"/>, #3118);</description></item>
  /// <item><description>an <see cref="UnauthorizedAccessException"/>: the identity lost its rights. Held back and
  /// restarted with backoff the same way, so it receives again once the rights return (#3147);</description></item>
  /// <item><description>an <see cref="ObjectDisposedException"/>: the processor or the client it receives through was
  /// disposed underneath the subscription.</description></item>
  /// </list>
  /// <para>
  /// Every other reason is left to the SDK: the transient ones (communication problems, busy, timeouts) it retries,
  /// and this transport already answers communication problems and timeouts with connection recovery and busy with
  /// the throttle pause; the per-message ones (lock
  /// lost, message not found, session cannot be locked) and quota exceeded clear without a new processor.
  /// </para>
  /// </remarks>
  private static string? _unrecoverableProcessorFailure(ProcessErrorEventArgs args) =>
    _entityUnavailableReason(args)
    ?? (_isReceiveFailure(args) && args.Exception is ObjectDisposedException ? "the processor was disposed" : null);

  // A failure to receive or to accept a session, as opposed to one that concerns a single message.
  private static bool _isReceiveFailure(ProcessErrorEventArgs args) =>
    args.ErrorSource is ServiceBusErrorSource.Receive or ServiceBusErrorSource.AcceptSession;

  /// <summary>
  /// Takes a subscription off the receive-liveness watch while it is paused and puts it back, with a fresh window, when
  /// it is resumed (#2406): a subscription paused on purpose is not a stall.
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#paused-subscriptions</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusTransportLivenessWiringTests.cs:SessionSubscription_PausedPastTheSilenceThreshold_IsNotRecoveredAndTakesNoSessionsAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusPausedSubscriptionTests.cs:SessionBatch_ResumedAfterAPause_StartsItsProcessorAndHandlesDeliveriesAsync</tests>
  private void _watchWhileActive(AzureServiceBusSubscription subscription, string topicName, string subscriptionName) {
    _watchedSubscriptions[(topicName, subscriptionName)] = subscription;
    subscription.Paused = () => LivenessWatchdog?.Pause(topicName, subscriptionName);
    subscription.Resumed = () => LivenessWatchdog?.Resume(topicName, subscriptionName);
  }

  /// <summary>The slots of one subscription, each in use for no longer than a receiver can hold a message (#3462).</summary>
  private ReceiveSlotTracker _newSlotTracker(int slots) =>
    new(slots, ReceiveLivenessWatchdog.StallConfirmation(_options), _timeProvider);

  /// <summary>
  /// A delivery has arrived (#2406). One past the first is an Information line naming it, so a message whose earlier
  /// deliveries were lost before reaching this code is visible before the broker dead-letters it. The first delivery from
  /// an entity reported unavailable clears that report with an Information line (#3118).
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#receive-diagnostics</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusReceiveDiagnosticsTests.cs:Redelivery_HandledNormally_WritesOneInformationLineNamingItAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusReceiveDiagnosticsTests.cs:FirstDelivery_WritesNoRedeliveryLineAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusReceiveDiagnosticsTests.cs:Redelivery_WithInformationOff_WritesAndFormatsNothingAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:UnavailableEntity_DeliversAgain_LogsItOnceAndAReturnIsReportedAfreshAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:Delivery_OnAnotherEntityWhileOneIsUnavailable_KeepsTheReportAsync</tests>
  private void _recordArrival(
      ServiceBusReceivedMessage message, TransportDestination destination, string topicName, string subscriptionName) {
    // One volatile read on the receive path while no entity is unavailable (#3118).
    if (Volatile.Read(ref _unavailableEntityCount) > 0
        && _unavailableEntities.TryRemove((topicName, subscriptionName), out _)) {
      Interlocked.Decrement(ref _unavailableEntityCount);
      LogEntityDeliveringAgain(_logger, topicName, subscriptionName);
    }
    if (message.DeliveryCount > 1 && _logger.IsEnabled(LogLevel.Information)) {
      var messageType = AsbReceiveLog.MessageTypeOf(message);
      var subscription = _subscriptionOf(destination);
      AsbReceiveLog.Redelivered(_logger, message.MessageId, messageType, destination.Address, subscription,
        message.DeliveryCount);
    }
  }

  /// <summary>A delivery is handed to the handler (#2406): a Debug line with its id and delivery count.</summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusReceiveDiagnosticsTests.cs:SessionBatch_HandsADeliveryToTheHandler_LogsItsIdAndDeliveryCountAtDebugAsync</tests>
  private void _logHandedToHandler(ServiceBusReceivedMessage message, TransportDestination destination) {
    if (_logger.IsEnabled(LogLevel.Debug)) {
      var subscription = _subscriptionOf(destination);
      AsbReceiveLog.HandedToHandler(_logger, message.MessageId, message.DeliveryCount, destination.Address, subscription);
    }
  }

  /// <summary>
  /// A delivery goes back to the broker neither completed nor dead-lettered (#2406): a Warning naming it and the reason.
  /// </summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusReceiveDiagnosticsTests.cs:SessionBatch_PausedSubscription_LogsUnsettledWarningNamingTheMessageAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusReceiveDiagnosticsTests.cs:NonSessionBatch_HandlerFails_LogsUnsettledWarningNamingTheMessageAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusReceiveDiagnosticsTests.cs:ReturnedUnsettled_WithWarningOff_WritesAndFormatsNothingAsync</tests>
  private void _logReturnedUnsettled(ServiceBusReceivedMessage message, TransportDestination destination, string reason) {
    if (_logger.IsEnabled(LogLevel.Warning)) {
      var messageType = AsbReceiveLog.MessageTypeOf(message);
      var subscription = _subscriptionOf(destination);
      AsbReceiveLog.ReturnedUnsettled(_logger, message.MessageId, messageType, destination.Address, subscription,
        message.DeliveryCount, reason);
    }
  }

  /// <summary>
  /// The subscription a destination names: its routing key, or the configured default subscription
  /// when it carries none. Every receive path, log line and session key reads it through here, so the
  /// fallback is decided in one place.
  /// </summary>
  private string _subscriptionOf(TransportDestination destination) =>
    destination.RoutingKey ?? _options.DefaultSubscriptionName;

  /// <summary>
  /// Returns true when an exception thrown from
  /// <c>CompleteMessageAsync</c>/<c>AbandonMessageAsync</c>/<c>DeadLetterMessageAsync</c>
  /// represents a lost lock or shutdown — meaning the operation cannot succeed and the
  /// broker will redeliver the message naturally (or it has already been settled).
  /// Swallowing these in the consumer event handler prevents the unhandled exception from
  /// surfacing as noise on the processor's <c>ProcessErrorAsync</c> path.
  /// </summary>
  internal static bool IsSettlementShouldSwallow(Exception ex) {
    if (ex is ObjectDisposedException) {
      return true;
    }
    if (ex is ServiceBusException sbEx) {
      return sbEx.Reason is
        ServiceBusFailureReason.MessageLockLost or
        ServiceBusFailureReason.SessionLockLost or
        ServiceBusFailureReason.MessageNotFound;
    }
    return false;
  }

  /// <summary>
  /// Wraps <see cref="ProcessMessageEventArgs.AbandonMessageAsync(ServiceBusReceivedMessage,
  /// IDictionary{string, object}, CancellationToken)"/> with a swallow on lock-lost / disposed
  /// shutdown — same rationale as the bulk-batch helpers and the RabbitMQ NACK helpers.
  /// </summary>
  private async Task _safeAbandonAsync(ProcessMessageEventArgs args) {
    try {
      await args.AbandonMessageAsync(args.Message, cancellationToken: args.CancellationToken);
    } catch (Exception ex) when (IsSettlementShouldSwallow(ex)) {
      _logger.LogWarning(ex,
        "ASB Abandon swallowed for message {MessageId} — lock lost or processor disposed; broker will redeliver",
        args.Message.MessageId);
    }
  }

  /// <summary>
  /// Wraps <see cref="ProcessSessionMessageEventArgs.AbandonMessageAsync"/> with the same
  /// swallow policy as <see cref="_safeAbandonAsync(ProcessMessageEventArgs)"/>.
  /// </summary>
  private async Task _safeAbandonAsync(ProcessSessionMessageEventArgs args) {
    try {
      await args.AbandonMessageAsync(args.Message, cancellationToken: args.CancellationToken);
    } catch (Exception ex) when (IsSettlementShouldSwallow(ex)) {
      _logger.LogWarning(ex,
        "ASB Abandon swallowed for session message {MessageId} (session {SessionId}) — lock lost or processor disposed; broker will redeliver",
        args.Message.MessageId, args.SessionId);
    }
  }

  /// <summary>
  /// Wraps <see cref="ProcessMessageEventArgs.DeadLetterMessageAsync"/> with the same
  /// swallow policy. If lock is lost the message returns to the queue for redelivery; on
  /// next attempt the same DLQ decision will be made.
  /// </summary>
  private async Task _safeDeadLetterAsync(ProcessMessageEventArgs args, string reason, string description) {
    try {
      await args.DeadLetterMessageAsync(args.Message, reason, description, cancellationToken: args.CancellationToken);
    } catch (Exception ex) when (IsSettlementShouldSwallow(ex)) {
      _logger.LogWarning(ex,
        "ASB DeadLetter swallowed for message {MessageId} — lock lost or processor disposed; broker will redeliver",
        args.Message.MessageId);
    }
  }

  /// <summary>
  /// Wraps <see cref="ProcessSessionMessageEventArgs.DeadLetterMessageAsync"/> with the
  /// same swallow policy.
  /// </summary>
  private async Task _safeDeadLetterAsync(ProcessSessionMessageEventArgs args, string reason, string description) {
    try {
      await args.DeadLetterMessageAsync(args.Message, reason, description, cancellationToken: args.CancellationToken);
    } catch (Exception ex) when (IsSettlementShouldSwallow(ex)) {
      _logger.LogWarning(ex,
        "ASB DeadLetter swallowed for session message {MessageId} (session {SessionId}) — lock lost or processor disposed; broker will redeliver",
        args.Message.MessageId, args.SessionId);
    }
  }

  /// <summary>
  /// Invokes the recovery handler if set and appropriate.
  /// </summary>
  private async Task _invokeRecoveryHandlerAsync() {
    if (_recoveryHandler != null) {
      try {
        _logger.LogInformation("Azure Service Bus connection recovered, invoking recovery handler");
        await _recoveryHandler(CancellationToken.None);
      } catch (Exception ex) {
        _logger.LogError(ex, "Error in recovery handler after Service Bus connection recovery");
      }
    }
  }

  /// <inheritdoc />
  /// <tests>No tests found</tests>
  public bool IsInitialized => _isInitialized;

  /// <inheritdoc />
  public ValueTask<bool> CheckConnectivityAsync(CancellationToken cancellationToken = default)
    => ValueTask.FromResult(!Client.IsClosed);

  /// <inheritdoc />
  /// <tests>No tests found</tests>
  public async Task InitializeAsync(CancellationToken cancellationToken = default) {
    using var activity = WhizbangActivitySource.Transport.StartActivity("AzureServiceBusTransport.Initialize");

    cancellationToken.ThrowIfCancellationRequested();

    // Idempotent - only initialize once
    if (_isInitialized) {
      _logger.LogDebug("Transport already initialized, skipping");
      return;
    }

    try {
      // Verify client is not closed
      if (Client.IsClosed) {
        throw new InvalidOperationException("ServiceBusClient is closed and cannot be initialized");
      }

      // For emulator, we can't verify connectivity via admin API (not supported)
      // Just mark as initialized if client is not closed
      if (_isEmulator) {
        _logger.LogInformation("Emulator detected - marking transport as initialized (admin verification skipped)");
        _isInitialized = true;
        activity?.SetTag("transport.initialized", true);
        activity?.SetTag("transport.verification_method", "emulator_skip");
        return;
      }

      // For production Service Bus, verify connectivity via admin client
      if (_adminClient != null) {
        // Simple connectivity check - try to list namespaces (lightweight operation)
        // This will throw if Service Bus is not reachable
        await _adminClient.GetNamespacePropertiesAsync(cancellationToken);

        _logger.LogInformation("Azure Service Bus transport initialized successfully - connectivity verified");
        _isInitialized = true;
        activity?.SetTag("transport.initialized", true);
        activity?.SetTag("transport.verification_method", "admin_api");
      } else {
        // No admin client available - just check if regular client is open
        _logger.LogWarning("Admin client not available - marking transport as initialized without connectivity verification");
        _isInitialized = true;
        activity?.SetTag("transport.initialized", true);
        activity?.SetTag("transport.verification_method", "client_open_check");
      }
    } catch (Exception ex) {
      _logger.LogError(ex, "Failed to initialize Azure Service Bus transport");
      activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
      throw new InvalidOperationException("Failed to initialize Azure Service Bus transport - Service Bus may not be reachable", ex);
    }
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:Capabilities_WithEnableSessions_IncludesOrderedAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:Capabilities_WithoutEnableSessions_ExcludesOrderedAsync</tests>
  public TransportCapabilities Capabilities =>
    TransportCapabilities.PublishSubscribe |
    TransportCapabilities.Reliable |
    TransportCapabilities.BulkPublish |
    (_options.EnableSessions ? TransportCapabilities.Ordered : TransportCapabilities.None);

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:MaxMessageSizeBytes_Returns256KB_StandardTierCeilingAsync</tests>
  // Azure Service Bus Standard tier hard limit: 256 KB per message including envelope+headers.
  // Premium supports up to 100 MB — consumers running Premium can override at the options layer —
  // we ship the conservative Standard default so out-of-the-box deployments don't silently exceed.
  public long? MaxMessageSizeBytes => 256L * 1024L;

  /// <inheritdoc />
  /// <tests>No tests found</tests>
  public Task PublishAsync(
    IMessageEnvelope envelope,
    TransportDestination destination,
    string? envelopeType = null,
    ReadOnlyMemory<byte>? preSerializedBytes = null,
    CancellationToken cancellationToken = default
  ) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(envelope);
    ArgumentNullException.ThrowIfNull(destination);
    return _publishCoreAsync(envelope, destination, envelopeType, preSerializedBytes, cancellationToken);
  }

  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "One publish carries optional pieces that each have to be absent-safe: a pre-serialized body, a stream id parsed out of destination metadata, correlation and causation ids, the control-message time to live pulled out of the metadata loop, and a send that can time out or come back as a broker fault. The diagnostics are each behind an explicit level check so a disabled level costs nothing.")]
  private async Task _publishCoreAsync(
    IMessageEnvelope envelope,
    TransportDestination destination,
    string? envelopeType,
    ReadOnlyMemory<byte>? preSerializedBytes,
    CancellationToken cancellationToken
  ) {
    // Consumer-provisioned entities (per-namespace command inboxes / the system broadcast
    // inbox, topology arc phase 6): the publisher must never create them — entity existence
    // is the proof the handling service dark-provisioned its subscription. Missing entity =
    // LOUD typed failure, never a silent broker-side drop.
    var requiresProvisionedEntity = CommandInboxNaming.RequiresProvisionedEntity(destination);

    try {
      var sender = await _getOrCreateSenderAsync(
        destination.Address, cancellationToken, requireExistingEntity: requiresProvisionedEntity);

      // Use provided envelope type name if available, otherwise get it from runtime type
      // IMPORTANT: The envelope object is already correctly typed (MessageEnvelope<JsonElement>), so we serialize using envelope.GetType()
      //            But for METADATA, we use the provided envelopeType string which preserves the original payload type information
#pragma warning disable RS0030 // versioned on purpose: the envelope type the subscriber resolves the message body from (#2267)
      var envelopeTypeName = envelopeType ?? TypeNameFormatter.AssemblyQualifiedName(envelope.GetType());
#pragma warning restore RS0030

      // For serialization, always use the actual runtime type of the envelope object (AOT-safe)
      var envelopeRuntimeType = envelope.GetType();

      // Honor the upstream pre-serialized hint when present. The publish-side
      // strategy serializes once (for size measurement + post-serialize hooks
      // like body offload) and hands us the final bytes; we MUST use them as-is
      // to preserve the hook chain's substitutions (e.g., claim envelope when
      // the body was offloaded).
      string json;
      if (preSerializedBytes is { } hint) {
        json = Encoding.UTF8.GetString(hint.Span);
      } else {
        // Serialize via the shared WireEnvelopeSerializer (one wire-serialization path). ASB
        // consumes a string body, so decode the bytes — symmetric with the pre-serialized hint
        // path above, which already GetStrings the hint bytes.
        var typeInfo = _jsonOptions.GetTypeInfo(envelopeRuntimeType);
        var serialized = Whizbang.Core.Serialization.WireEnvelopeSerializer.Serialize(
          envelope, typeInfo, Whizbang.Core.Serialization.SerializationOptions.Default);
        json = Encoding.UTF8.GetString(serialized.Data.Span);
      }

      // DIAGNOSTIC: Log the first 500 chars of JSON to see if MessageId is in there
      if (_logger.IsEnabled(LogLevel.Debug)) {
        var messageId = envelope.MessageId.Value;
        var jsonPreview = json.Length > 500 ? json[..500] + "..." : json;
        _logger.LogDebug(
          "DIAGNOSTIC [Publish]: Serialized envelope. MessageId={MessageId}, JSON preview: {JsonPreview}",
          messageId,
          jsonPreview
        );
      }

      var message = new ServiceBusMessage(json) {
        MessageId = envelope.MessageId.Value.ToString(),
        Subject = destination.RoutingKey ?? "message",
        ContentType = "application/json"
      };

      // Session id for FIFO ordering. TransportPublishStrategy adds StreamId to metadata for
      // transports that support ordering.
      //
      // A session id is set ALWAYS, not only when a stream exists: a session-enabled entity rejects
      // a null session id outright ("Session id is null."), so a stream-only rule made control-plane
      // broadcasts — which have no stream — unpublishable. They were dead-lettered by the broker
      // before any consumer saw them. See AsbSessionKey for why the streamless key is neither a GUID
      // nor a shared constant.
      Guid? singleStreamId = null;
      if (destination.Metadata?.TryGetValue("StreamId", out var streamIdElement) == true) {
        var streamIdStr = _convertJsonElementToAmqpValue(streamIdElement)?.ToString();
        if (!string.IsNullOrEmpty(streamIdStr) && Guid.TryParse(streamIdStr, out var parsedStream)) {
          singleStreamId = parsedStream;
        }
      }
      message.SessionId = AsbSessionKey.For(singleStreamId, envelope.MessageId.Value);

      if (_logger.IsEnabled(LogLevel.Debug)) {
        _logger.LogDebug(
          "[Publish] Setting Subject={Subject} on message {MessageId} to topic {TopicName} (RoutingKey={RoutingKey})",
          message.Subject,
          envelope.MessageId,
          destination.Address,
          destination.RoutingKey ?? "(null)");
      }

      // DIAGNOSTIC: Log the Service Bus message ID to compare
      if (_logger.IsEnabled(LogLevel.Debug)) {
        var serviceBusMessageId = message.MessageId;
        _logger.LogDebug(
          "DIAGNOSTIC [Publish]: Created ServiceBusMessage with MessageId={ServiceBusMessageId}",
          serviceBusMessageId
        );
      }

      // Add envelope type information for deserialization
      message.ApplicationProperties[ENVELOPE_TYPE_PROPERTY] = envelopeTypeName;

      // Add correlation ID if present
      var correlationId = envelope.GetCorrelationId();
      if (correlationId != null) {
        message.CorrelationId = correlationId.Value.Value.ToString();
      }

      // Add causation ID if present
      var causationId = envelope.GetCausationId();
      if (causationId != null) {
        message.ApplicationProperties["CausationId"] = causationId.Value.Value.ToString();
      }

      // Control-class lifetime (topology arc phase 9): lift the minted TTL out of the metadata bag
      // into the SDK property, exactly as StreamId is lifted into SessionId above. Unlifted it
      // would fall through to ApplicationProperties below — inert decoration the broker never
      // reads, i.e. a control backlog that still queues forever.
      _applyControlClassTimeToLive(message, ControlMessageTtl.FromMetadata(destination.Metadata));

      // Add custom metadata (converting JsonElement to AMQP-compatible primitives)
      if (destination.Metadata != null) {
        foreach (var (key, value) in destination.Metadata) {
          if (string.Equals(key, ControlMessageTtl.METADATA_KEY, StringComparison.Ordinal)) {
            continue;  // lifted above
          }
          message.ApplicationProperties[key] = _convertJsonElementToAmqpValue(value);
        }
      }

      // WORKAROUND: Azure Service Bus Emulator sometimes hangs on first send
      // Use a task-based timeout instead of CancellationToken (which also hangs)
      // Increased to 30 seconds for emulator (originally 5s, too short for slow emulator with many topics)
      // The timeout is the send's own deadline on the injected clock, stopped the moment the send completes, so no
      // timer outlives a send that finished in time; a separate delay raced against it stayed armed for the whole
      // SendTimeout after every message.
      var sendTask = sender.SendMessageAsync(message, cancellationToken);
      try {
        await sendTask.WaitAsync(_options.SendTimeout, _timeProvider, cancellationToken).ConfigureAwait(false);
      } catch (TimeoutException timedOut) when (!sendTask.IsCompleted) {
        // #1976: rethrown to the outbox, which retries the publish and dead-letters it at the bound, so a Warning.
        _logger.LogWarning(timedOut, "DIAGNOSTIC [PublishAsync]: SendMessageAsync timed out after {SendTimeout} for {MessageId} - emulator may not be ready", _options.SendTimeout, envelope.MessageId);
        throw new TimeoutException($"SendMessageAsync timed out after {_options.SendTimeout} for message {envelope.MessageId}. The Azure Service Bus emulator may not be ready or topics/subscriptions may not exist.", timedOut);
      }

      if (_logger.IsEnabled(LogLevel.Debug)) {
        var messageId = envelope.MessageId;
        var topicName = destination.Address;
        var subject = message.Subject;
        _logger.LogDebug(
          "Published message {MessageId} to topic {TopicName} with subject {Subject}",
          messageId,
          topicName,
          subject
        );
      }
    } catch (ServiceBusException sbEx)
        when (requiresProvisionedEntity && sbEx.Reason == ServiceBusFailureReason.MessagingEntityNotFound) {
      // No-admin-plane deployments (e.g. the emulator) cannot pre-check existence — the
      // SDK's entity-not-found send failure becomes the same LOUD typed failure the admin
      // pre-check produces, carrying the entity name for the operator.
      _logger.LogError(
        sbEx,
        "Unroutable command: consumer-provisioned entity {Destination} does not exist (send failed)",
        destination.Address
      );
      throw new UnroutableDestinationException(destination.Address, sbEx);
#pragma warning disable S2139 // Intentional log-and-rethrow: transport errors cross async/DI boundaries where the original exception context may be lost.
    } catch (Exception ex) {
      // #1976: rethrown to the outbox, which retries the publish and dead-letters it at the bound, so a Warning.
      _logger.LogWarning(
        ex,
        "Failed to publish message {MessageId} to {Destination}",
        envelope.MessageId,
        destination.Address
      );
      throw;
#pragma warning restore S2139
    }
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<BulkPublishItemResult>> PublishBatchAsync(
    IReadOnlyList<BulkPublishItem> items,
    TransportDestination destination,
    CancellationToken cancellationToken = default
  ) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(items);
    ArgumentNullException.ThrowIfNull(destination);

    if (items.Count == 0) {
      return [];
    }

    // Consumer-provisioned entities are never auto-created on the batch path either (phase
    // 6); the typed failure surfaces through the caller's per-item failure mapping.
    var sender = await _getOrCreateSenderAsync(
      destination.Address, cancellationToken,
      requireExistingEntity: CommandInboxNaming.RequiresProvisionedEntity(destination));

    // Group by the SESSION KEY, not by StreamId. ASB requires every message in a
    // ServiceBusMessageBatch to carry the same SessionId, so the grouping key must be exactly what
    // gets stamped on the message.
    //
    // Grouping by StreamId was correct only while streamless items all received a null session:
    // they collapsed into one group that happened to be uniform. Now that streamless items are
    // spread across bounded synthetic sessions (see AsbSessionKey), grouping by StreamId would put
    // differing session ids in one batch and the broker would reject the whole batch — trading one
    // rejection bug for another.
    var streamGroups = items
      .Select((item, index) => (Item: item, OriginalIndex: index))
      .GroupBy(x => AsbSessionKey.For(x.Item.StreamId, x.Item.Envelope.MessageId.Value))
      .ToList();

    // Parallelize across stream groups. ServiceBusSender is thread-safe, and each group's
    // ServiceBusMessageBatch is built/sent independently. Per-group logic stays serial so
    // Session semantics (fill-batch-then-send) are preserved. Concurrency is bounded by
    // AzureServiceBusOptions.PublishMaxConcurrency (default 200) — see XML doc for tuning.
    var concurrentResults = new System.Collections.Concurrent.ConcurrentBag<BulkPublishItemResult>();

    await Parallel.ForEachAsync(
      streamGroups,
      new ParallelOptions { MaxDegreeOfParallelism = _options.PublishMaxConcurrency, CancellationToken = cancellationToken },
      async (streamGroup, ct) => {
        var groupItems = streamGroup.ToList();
        var localResults = new List<BulkPublishItemResult>(groupItems.Count);

        var currentBatch = await sender.CreateMessageBatchAsync(ct);
        var batchItemIds = new List<Guid>();

        foreach (var (item, _) in groupItems) {
          try {
            var message = _createServiceBusMessage(item, destination);

            if (!currentBatch.TryAddMessage(message)) {
              // Current batch is full -- send and start new
              await _sendAndRecordBatchAsync(sender, currentBatch, batchItemIds, localResults, ct);
              currentBatch = await sender.CreateMessageBatchAsync(ct);
              batchItemIds = [];

              if (!currentBatch.TryAddMessage(message)) {
                localResults.Add(new BulkPublishItemResult {
                  MessageId = item.MessageId,
                  Success = false,
                  Error = $"Message {item.MessageId} exceeds maximum batch message size"
                });
                continue;
              }
            }

            batchItemIds.Add(item.MessageId);
          } catch (Exception ex) when (ex is not OperationCanceledException) {
            localResults.Add(new BulkPublishItemResult {
              MessageId = item.MessageId,
              Success = false,
              Error = $"{TypeNameFormatter.ForLog(ex.GetType())}: {ex.Message}",
              Reason = TransportFailureClassifier.Classify(ex),
            });
          }
        }

        // Send remaining batch for this stream group
        await _sendAndRecordBatchAsync(sender, currentBatch, batchItemIds, localResults, ct);

        foreach (var r in localResults) {
          concurrentResults.Add(r);
        }
      }
    );

    return [.. concurrentResults];
  }

  private static async Task _sendAndRecordBatchAsync(
    ServiceBusSender sender,
    ServiceBusMessageBatch batch,
    List<Guid> batchItemIds,
    List<BulkPublishItemResult> results,
    CancellationToken cancellationToken) {

    if (batch.Count == 0) {
      return;
    }

    try {
      await sender.SendMessagesAsync(batch, cancellationToken);
      foreach (var id in batchItemIds) {
        results.Add(new BulkPublishItemResult { MessageId = id, Success = true });
      }
    } catch (Exception ex) {
      // A throttled send fails every item in the batch, and says so: the outbox retries a batch whose every item is
      // throttled (#1167).
      var reason = TransportFailureClassifier.Classify(ex);
      foreach (var id in batchItemIds) {
        results.Add(new BulkPublishItemResult {
          MessageId = id,
          Success = false,
          Error = $"{TypeNameFormatter.ForLog(ex.GetType())}: {ex.Message}",
          Reason = reason,
        });
      }
    }
  }

  private ServiceBusMessage _createServiceBusMessage(BulkPublishItem item, TransportDestination destination) {
    var envelope = item.Envelope;
#pragma warning disable RS0030 // versioned on purpose: the envelope type the subscriber resolves the message body from (#2267)
    var envelopeTypeName = item.EnvelopeType ?? TypeNameFormatter.AssemblyQualifiedName(envelope.GetType());
#pragma warning restore RS0030

    var envelopeRuntimeType = envelope.GetType();

    // Honor per-item pre-serialized hint when present (avoids double-serialize
    // when the publish strategy ran the post-serialize hook chain).
    string json;
    if (item.PreSerializedBytes is { } hint) {
      json = Encoding.UTF8.GetString(hint.Span);
    } else {
      // Shared wire-serialization path; ASB consumes a string body (symmetric with the hint above).
      var typeInfo = _jsonOptions.GetTypeInfo(envelopeRuntimeType);
      var serialized = Whizbang.Core.Serialization.WireEnvelopeSerializer.Serialize(
        envelope, typeInfo, Whizbang.Core.Serialization.SerializationOptions.Default);
      json = Encoding.UTF8.GetString(serialized.Data.Span);
    }

    var message = new ServiceBusMessage(json) {
      MessageId = envelope.MessageId.Value.ToString(),
      Subject = item.RoutingKey ?? destination.RoutingKey ?? "message",
      ContentType = "application/json",
      // Session id for FIFO ordering — ASB delivers same-session messages in order to one consumer.
      // Always set, never conditional: a session-enabled entity rejects a null session id, which is
      // what silently dead-lettered streamless control-plane broadcasts. Same rule as the single
      // publish path above, deliberately sharing one implementation so the two cannot drift.
      SessionId = AsbSessionKey.For(item.StreamId, envelope.MessageId.Value)
    };

    message.ApplicationProperties[ENVELOPE_TYPE_PROPERTY] = envelopeTypeName;

    var correlationId = envelope.GetCorrelationId();
    if (correlationId != null) {
      message.CorrelationId = correlationId.Value.Value.ToString();
    }

    var causationId = envelope.GetCausationId();
    if (causationId != null) {
      message.ApplicationProperties["CausationId"] = causationId.Value.Value.ToString();
    }

    // Control-class lifetime (topology arc phase 9): per-item stamp wins over the shared
    // destination's, matching the collide-by-overwrite contract PerItemMetadata already documents
    // — one batch can carry mixed classes.
    _applyControlClassTimeToLive(
      message, ControlMessageTtl.Resolve(item.PerItemMetadata, destination.Metadata));

    if (destination.Metadata != null) {
      foreach (var (key, value) in destination.Metadata) {
        if (string.Equals(key, ControlMessageTtl.METADATA_KEY, StringComparison.Ordinal)) {
          continue;  // lifted above
        }
        message.ApplicationProperties[key] = _convertJsonElementToAmqpValue(value);
      }
    }

    // Per-item metadata overrides shared destination metadata for the same key
    // (e.g., whizbang.body-size, whizbang.is-claim) — that's the contract.
    if (item.PerItemMetadata != null) {
      foreach (var (key, value) in item.PerItemMetadata) {
        if (string.Equals(key, ControlMessageTtl.METADATA_KEY, StringComparison.Ordinal)) {
          continue;  // lifted above
        }
        message.ApplicationProperties[key] = _convertJsonElementToAmqpValue(value);
      }
    }

    return message;
  }

  /// <summary>
  /// Applies a minted control-class lifetime to <paramref name="message"/>. A null lifetime leaves
  /// the SDK default (<see cref="TimeSpan.MaxValue"/> — "use the entity default"), which is the
  /// pre-phase-9 wire shape exactly. Values beyond the SDK's representable maximum saturate rather
  /// than throwing: a degenerate configuration must never fault a publish.
  /// </summary>
  private static void _applyControlClassTimeToLive(ServiceBusMessage message, TimeSpan? timeToLive) {
    if (timeToLive is not { } lifetime || lifetime <= TimeSpan.Zero) {
      return;
    }

    message.TimeToLive = lifetime;
  }

  /// <inheritdoc />
  /// <docs>messaging/transports/azure-service-bus#batch-subscribe</docs>
  public Task<ISubscription> SubscribeBatchAsync(
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    TransportDestination destination,
    TransportBatchOptions batchOptions,
    CancellationToken cancellationToken = default
  ) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(batchHandler);
    ArgumentNullException.ThrowIfNull(destination);
    ArgumentNullException.ThrowIfNull(batchOptions);

    return _subscribeBatchCoreAsync(batchHandler, destination, batchOptions, cancellationToken);
  }

  private readonly record struct PendingServiceBusMessage(ProcessMessageEventArgs Args);

  private async Task<ISubscription> _subscribeBatchCoreAsync(
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    TransportDestination destination,
    TransportBatchOptions batchOptions,
    CancellationToken cancellationToken
  ) {
    try {
      var topicName = destination.Address;
      var subscriptionName = _deriveSubscriptionName(destination, topicName);

      await _provisionSubscriptionAsync(destination, topicName, subscriptionName, cancellationToken);

      var subscription = _options.EnableSessions
        ? await _startSessionBatchSubscriptionAsync(
            topicName, subscriptionName, batchHandler, destination, cancellationToken)
        : await _startNonSessionBatchSubscriptionAsync(
            topicName, subscriptionName, batchHandler, batchOptions, destination, cancellationToken);

      _activeSubscriptionKeys.TryAdd((topicName, subscriptionName), 0);
      if (LivenessWatchdog is not null) {
        LivenessWatchdog.Track(topicName, subscriptionName, subscription.Slots);
        LivenessWatchdog.Start();
      }

      if (_logger.IsEnabled(LogLevel.Information)) {
        _logger.LogInformation(
          "Started batch subscription to {TopicName}/{SubscriptionName} (BatchSize={BatchSize}, SlideMs={SlideMs}, MaxWaitMs={MaxWaitMs})",
          topicName, subscriptionName, batchOptions.BatchSize, batchOptions.SlideMs, batchOptions.MaxWaitMs);
      }

      return subscription;
#pragma warning disable S2139
    } catch (Exception ex) {
      _logger.LogError(ex,
        "Failed to create batch subscription to {TopicName}/{SubscriptionName}",
        destination.Address, _subscriptionOf(destination));
      throw;
#pragma warning restore S2139
    }
  }

  /// <summary>
  /// Session-enabled batch subscription. ProcessSessionMessageEventArgs is a different type
  /// from ProcessMessageEventArgs, so we fall back to per-message handling with single-item
  /// batches. AutoCompleteMessages is disabled — the handler completes on success.
  /// </summary>
  private async Task<AzureServiceBusSubscription> _startSessionBatchSubscriptionAsync(
    string topicName,
    string subscriptionName,
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    TransportDestination destination,
    CancellationToken cancellationToken
  ) {
    // Assigned once the first processor exists; the handlers read it only when they run.
    AzureServiceBusSubscription subscription = null!;
    (var sessionProcessor, subscription) = _createGovernedSessionProcessor(topicName, subscriptionName, destination, (processor, slots) => {
      processor.ProcessMessageAsync += args => {
        slots.Hold(args.SessionId);
        LivenessWatchdog?.RecordActivity(topicName, subscriptionName, args.Message.SequenceNumber);
        _recordArrival(args.Message, destination, topicName, subscriptionName);
        return _handleSessionBatchMessageAsync(args, batchHandler, destination, subscription);
      };
      // CancellationToken.None is deliberate: the throttle pause runs detached and must complete
      // its stop/resume even after the error-handler scope (args.CancellationToken) has ended.
      processor.ProcessErrorAsync += args => _handleProcessorErrorAsync(args, destination, subscription,
        () => processor.StopProcessingAsync(CancellationToken.None),
        () => processor.StartProcessingAsync(CancellationToken.None));
    });
    _watchWhileActive(subscription, topicName, subscriptionName);

    await sessionProcessor.StartProcessingAsync(cancellationToken);
    _runIdleOpsRateSelfCheck(topicName, subscriptionName);
    return subscription;
  }

  /// <summary>
  /// Creates a session processor with the occupancy-clock lifecycle hooks attached and — when
  /// <see cref="AzureServiceBusOptions.EnableAdaptiveAcceptors"/> is on — an acceptor governor:
  /// the processor starts at the acceptor floor instead of the MaxConcurrentSessions ceiling,
  /// the session initialize/close hooks feed observed demand into the governor and apply its
  /// growth decisions to the RUNNING processor (so the accept that fills the last slot
  /// resizes the pool in the same callback), and the shared periodic sweep re-evaluates
  /// pools whose occupancy is not generating session events and is the only evaluation that
  /// shrinks one. Both session subscribe paths (batch and non-batch) create their processor
  /// and its subscription here so neither keeps a standing army, and a recycle creates the
  /// replacement through the same factory, with <paramref name="attachHandlers"/> wiring each
  /// processor's message and error handlers (issue #2654).
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#adaptive-acceptors</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AsbAcceptorAdaptiveWiringTests.cs</tests>
  private (ServiceBusSessionProcessor Processor, AzureServiceBusSubscription Subscription) _createGovernedSessionProcessor(
    string topicName,
    string subscriptionName,
    TransportDestination destination,
    Action<ServiceBusSessionProcessor, ReceiveSlotTracker> attachHandlers
  ) {
    // The sessions held, whichever processor of this subscription holds them: what tells the receive-liveness watchdog a
    // message that waits for a slot from a stuck one (#3462).
    var slots = _newSlotTracker(_options.MaxConcurrentSessions);
    var adaptive = _options.EnableAdaptiveAcceptors;
    AcceptorGovernorRegistration? registration = adaptive
      ? new AcceptorGovernorRegistration(
          new AsbAcceptorGovernor(
            _options.AcceptorFloor,
            _options.MaxConcurrentSessions,
            _options.AcceptorEvaluationInterval,
            _options.AcceptorShrinkHoldTime,
            _timeProvider),
          topicName,
          subscriptionName)
      : null;

    // Every processor of this subscription is made here, the first and each recycle's replacement
    // (issue #2654), so a replacement carries the same hooks and handlers as the one it replaces.
    ServiceBusSessionProcessor create(int maxConcurrentSessions) {
      var sessionProcessorOptions = new ServiceBusSessionProcessorOptions {
        MaxConcurrentSessions = maxConcurrentSessions,
        MaxConcurrentCallsPerSession = 1, // Strict FIFO within each session
        AutoCompleteMessages = false,
        MaxAutoLockRenewalDuration = _options.MaxAutoLockRenewalDuration,
        PrefetchCount = _options.PrefetchCount,
        SessionIdleTimeout = _options.SessionIdleTimeout
      };

      var processor = Client.CreateSessionProcessor(topicName, subscriptionName, sessionProcessorOptions);

      // Occupancy clock: stamped at session ACCEPT (when the renewal window actually starts) and
      // cleared on natural close, so an idle-closed session's next accept starts a fresh clock
      // instead of inheriting a stale one and rotating immediately. The same hooks are the
      // governor's demand signal: every accept/close is an occupancy observation, and may grow
      // the pool but never shrink it (issue #2654).
      processor.SessionInitializingAsync += args => {
        slots.Hold(args.SessionId);
        OnSessionInitializing(destination, args.SessionId, DateTimeOffset.UtcNow);
        if (registration is not null) {
          registration.Governor.OnSessionInitializing();
          _applyAcceptorEvaluation(registration, allowShrink: false);
        }
        return Task.CompletedTask;
      };
      processor.SessionClosingAsync += args => {
        slots.Release(args.SessionId);
        OnSessionClosing(destination, args.SessionId);
        if (registration is not null) {
          registration.Governor.OnSessionClosing();
          _applyAcceptorEvaluation(registration, allowShrink: false);
        }
        return Task.CompletedTask;
      };

      attachHandlers(processor, slots);
      return processor;
    }

    if (registration is null) {
      var standing = create(_options.MaxConcurrentSessions);
      return (standing, new AzureServiceBusSubscription(standing, _logger) { Slots = slots });
    }

    var initialConcurrency = registration.Governor.CurrentConcurrency;
    var sessionProcessor = create(initialConcurrency);
    registration.CreateProcessor = create;
    registration.Bind(sessionProcessor, initialConcurrency);
    // Listed only once it names its subscription, so the sweep can always recycle what it finds.
    registration.Subscription = new AzureServiceBusSubscription(sessionProcessor, _logger) { Slots = slots };
    lock (_acceptorLock) {
      _acceptorGovernors.Add(registration);
    }
    _startAcceptorEvaluationLoop();
    return (sessionProcessor, registration.Subscription);
  }

  /// <summary>
  /// Applies one governor evaluation to its running processor: when the policy prescribes a new
  /// pool size, the SDK's dynamic <c>UpdateConcurrency</c> resizes the live processor (no
  /// stop/recreate) and the idle ops-rate projection is refreshed so the managed-health surface
  /// tracks the pool it actually holds.
  /// </summary>
  private void _applyAcceptorEvaluation(AcceptorGovernorRegistration registration, bool allowShrink) {
    var changed = allowShrink ? registration.Governor.Evaluate() : registration.Governor.EvaluateGrowth();
    if (!changed) {
      return;
    }

    var target = registration.Governor.CurrentConcurrency;
    try {
      registration.Apply(target);
    } catch (Exception ex) {
      // A disposed/closed processor cannot be resized — recovery re-subscribes with a fresh
      // processor and governor, so this registration is stale, not fatal.
      _logger.LogWarning(ex,
        "Adaptive acceptors: failed to apply concurrency {TargetConcurrency} on {TopicName}/{SubscriptionName} — processor is likely closed",
        target, registration.TopicName, registration.SubscriptionName);
      return;
    }

    if (_logger.IsEnabled(LogLevel.Information)) {
      _logger.LogInformation(
        "Adaptive acceptors: {TopicName}/{SubscriptionName} concurrency -> {TargetConcurrency} (active sessions {ActiveSessions}, floor {Floor}, ceiling {Ceiling})",
        registration.TopicName,
        registration.SubscriptionName,
        target,
        registration.Governor.ActiveSessions,
        registration.Governor.Floor,
        registration.Governor.Ceiling);
    }

    _reevaluateIdleOpsProjection(registration.TopicName, registration.SubscriptionName);
  }

  /// <summary>
  /// One evaluation sweep over every adaptive acceptor governor. Invoked by the periodic loop;
  /// internal so tests drive sweeps deterministically without the timer. Closed processors are
  /// dropped from the registry — recovery re-subscribes with fresh processors and governors.
  /// The sweep is the only evaluation that may shrink a pool, and after evaluating it recycles a
  /// processor whose orphaned receivers have passed the budget, when the moment is quiet
  /// (issue #2654).
  /// </summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AsbAcceptorOrphanedReceiverTests.cs</tests>
  internal async Task EvaluateAcceptorGovernorsAsync() {
    AcceptorGovernorRegistration[] snapshot;
    lock (_acceptorLock) {
      _acceptorGovernors.RemoveAll(static r => r.Processor.IsClosed);
      snapshot = [.. _acceptorGovernors];
    }
    foreach (var registration in snapshot) {
      _applyAcceptorEvaluation(registration, allowShrink: true);
      if (_isRecycleDue(registration)) {
        await _recycleSessionProcessorAsync(registration);
      }
    }
  }

  /// <summary>
  /// A processor is recycled once its orphaned receivers pass the budget, and only at a quiet
  /// moment: no session held (nothing is handed back to the broker and no handler is interrupted),
  /// the subscription active (a paused one stays stopped), and no throttle pause in progress (a
  /// fresh processor would accept against the throttle, and the pause would later restart the
  /// replaced one), nor an unavailable-entity retry (a fresh processor would spin on the missing
  /// entity the retry holds back, #3118). A budget of zero or less turns recycling off.
  /// </summary>
  private bool _isRecycleDue(AcceptorGovernorRegistration registration) =>
    _options.AcceptorOrphanBudget > 0
    && registration.OrphanedReceivers > _options.AcceptorOrphanBudget
    && registration.Governor.ActiveSessions == 0
    && registration.Subscription.IsActive
    && !_throttlePolicy.IsPauseInFlight
    && !registration.Subscription.IsEntityRetryPending
    && !_disposed;

  /// <summary>
  /// Replaces a governed subscription's processor with a fresh one at the governor's current
  /// concurrency and closes the old one, which releases every receiver its concurrency decreases
  /// orphaned (issue #2654). A failure leaves the current processor in place and is logged; the
  /// next quiet sweep tries again.
  /// </summary>
  private async Task _recycleSessionProcessorAsync(AcceptorGovernorRegistration registration) {
    var orphaned = registration.OrphanedReceivers;
    var concurrency = registration.Governor.CurrentConcurrency;
    ServiceBusSessionProcessor? next = null;
    try {
      next = registration.CreateProcessor(concurrency);
      if (!await registration.Subscription.ReplaceSessionProcessorAsync(next)) {
        // Paused or disposed since the check: the replacement never started.
        await next.DisposeAsync();
        return;
      }
    } catch (Exception ex) {
      LogAcceptorRecycleFailed(_logger, ex, registration.TopicName, registration.SubscriptionName, orphaned);
      if (next is not null) {
        await _disposeUnusedProcessorAsync(next);
      }
      return;
    }

    registration.Bind(next, concurrency);
    // A session event on the replaced processor may have grown the pool while the replacement started.
    registration.CatchUp();
    _acceptorMetrics?.RecordRecycle(registration.TopicName, registration.SubscriptionName);
    LogAcceptorProcessorRecycled(_logger, registration.TopicName, registration.SubscriptionName, orphaned, concurrency);
  }

  private async Task _disposeUnusedProcessorAsync(ServiceBusSessionProcessor processor) {
    try {
      await processor.DisposeAsync();
    } catch (Exception ex) {
      LogAcceptorReplacementDisposeFailed(_logger, ex, processor.EntityPath);
    }
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Adaptive acceptors: recycled the session processor for {TopicName}/{SubscriptionName} to release {OrphanedReceivers} orphaned receivers; the replacement runs at concurrency {Concurrency}")]
  private static partial void LogAcceptorProcessorRecycled(
    ILogger logger, string topicName, string subscriptionName, int orphanedReceivers, int concurrency);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Adaptive acceptors: could not recycle the session processor for {TopicName}/{SubscriptionName}; it keeps running and holding {OrphanedReceivers} orphaned receivers, and the next quiet sweep tries again")]
  private static partial void LogAcceptorRecycleFailed(
    ILogger logger, Exception exception, string topicName, string subscriptionName, int orphanedReceivers);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Adaptive acceptors: a replacement session processor for {EntityPath} that never took over failed to close")]
  private static partial void LogAcceptorReplacementDisposeFailed(ILogger logger, Exception exception, string entityPath);

  /// <summary>
  /// Starts the shared periodic evaluation loop (one PeriodicTimer per transport — the
  /// receive-liveness watchdog idiom). Idempotent; started on the first governed subscription.
  /// Without the tick, a pool whose occupancy generates no session events (saturated and
  /// steady, or drained and silent) would never re-evaluate.
  /// </summary>
  private void _startAcceptorEvaluationLoop() {
    lock (_acceptorLock) {
      if (_acceptorLoopTask is not null || _disposed) {
        return;
      }
      _acceptorLoopTask = _runAcceptorEvaluationLoopAsync(_acceptorLoopStopSource.Token);
    }
  }

  private async Task _runAcceptorEvaluationLoopAsync(CancellationToken stopToken) {
    // Stopping disposes the timer, which ends the wait with false: the loop's own exit is the way out on shutdown, so
    // the wait itself takes no token, and a token already canceled ends the loop before the first tick (the same shape
    // as ReceiveLivenessWatchdog).
    using var timer = new PeriodicTimer(_options.AcceptorEvaluationInterval, _timeProvider);
    await using var stopping = stopToken.Register(timer.Dispose);
    while (await timer.WaitForNextTickAsync(CancellationToken.None)) {
      try {
        await EvaluateAcceptorGovernorsAsync();
      } catch (Exception ex) {
        // The loop must survive any sweep failure: a dead loop silently freezes every pool
        // at its last size, which is the standing army this feature exists to remove.
        _logger.LogError(ex, "Adaptive acceptor evaluation sweep failed; will retry on the next interval");
      }
    }
  }

  /// <summary>The adaptive acceptor evaluation loop, once a governed session subscription has started it; for tests.</summary>
  internal Task? AcceptorEvaluationLoop => _acceptorLoopTask;

  /// <summary>
  /// Idle ops-rate self-check: re-projects this instance's cumulative worst-case idle broker-op
  /// rate each time a session subscription starts, and warns when the projection crosses the
  /// configured threshold. Runs at subscribe time because that is when the configuration becomes
  /// knowable — the failure mode it guards against (receive machinery consuming the namespace's
  /// shared request quota at idle) produces no errors and no message-level signal of its own.
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#ops-rate-self-check</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AsbOpsRateSelfCheckWiringTests.cs</tests>
  private void _runIdleOpsRateSelfCheck(string topicName, string subscriptionName) {
    Interlocked.Increment(ref _sessionSubscriptionCount);
    _reevaluateIdleOpsProjection(topicName, subscriptionName);
  }

  /// <summary>
  /// Re-projects this instance's idle broker-op rate — at subscribe time and whenever an
  /// adaptive governor resizes a pool (the projection can SHRINK when acceptors decay). The
  /// result is stored for the managed-health surface (<see cref="IdleOpsRateProjection"/>,
  /// read by <see cref="AsbOpsRateHealthSource"/>) and a structured warning fires while the
  /// projection exceeds the threshold. In adaptive mode the projection follows the governors'
  /// live slot total; otherwise it is the classic standing-army worst case.
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#ops-rate-self-check</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AsbOpsRateHealthSourceTests.cs</tests>
  private void _reevaluateIdleOpsProjection(string topicName, string subscriptionName) {
    if (!_options.EnableOpsRateSelfCheck) {
      return;
    }

    var sessionSubscriptions = Volatile.Read(ref _sessionSubscriptionCount);
    AsbOpsRateProjection projection;
    int totalAcceptorSlots;
    if (_options.EnableAdaptiveAcceptors) {
      lock (_acceptorLock) {
        totalAcceptorSlots = _acceptorGovernors.Sum(static r => r.Governor.CurrentConcurrency);
      }
      projection = AsbOpsRateSelfCheck.EvaluateAcceptorSlots(_options, totalAcceptorSlots);
    } else {
      totalAcceptorSlots = sessionSubscriptions * _options.MaxConcurrentSessions;
      projection = AsbOpsRateSelfCheck.Evaluate(_options, sessionSubscriptions);
    }

    lock (_projectionLock) {
      _idleOpsProjection = projection;
    }

    if (projection.ExceedsThreshold) {
      _logger.LogWarning(
        "Transport idle ops-rate self-check: {SessionSubscriptions} session subscription(s) holding {TotalAcceptorSlots} acceptor slot(s) / SessionIdleTimeout={SessionIdleTimeout} projects {ProjectedOpsPerSecond:F1} idle broker ops/sec for this instance (threshold {ThresholdPerSecond:F0}/sec; adaptive acceptors {AdaptiveAcceptors}; latest subscription {TopicName}/{SubscriptionName}). Every expiring accept is a billable namespace request even with zero messages flowing, and a fleet multiplies this per-instance spend — raise SessionIdleTimeout or lower the acceptor concurrency (MaxConcurrentSessions, or AcceptorFloor in adaptive mode), or raise OpsRateWarningThresholdPerSecond / disable EnableOpsRateSelfCheck if the namespace tier has quota to burn.",
        sessionSubscriptions,
        totalAcceptorSlots,
        _options.SessionIdleTimeout,
        projection.ProjectedIdleOpsPerSecond,
        projection.ThresholdPerSecond,
        _options.EnableAdaptiveAcceptors ? "enabled" : "disabled",
        topicName,
        subscriptionName);
    }
  }

  /// <summary>
  /// The most recent idle ops-rate projection (null before the first session subscription or
  /// when the self-check is disabled). The managed-health source degrades the transport
  /// component while this exceeds the threshold.
  /// </summary>
  internal AsbOpsRateProjection? IdleOpsRateProjection {
    get {
      lock (_projectionLock) {
        return _idleOpsProjection;
      }
    }
  }

  /// <summary>
  /// Per-message handler for session mode. Abandons when subscription is inactive, deserializes
  /// and dispatches single-item batches, and completes on success. Errors are routed through the
  /// session-specific error handler (which manages session-lock semantics).
  /// </summary>
  private async Task _handleSessionBatchMessageAsync(
    ProcessSessionMessageEventArgs args,
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    TransportDestination destination,
    AzureServiceBusSubscription subscription
  ) {
    if (!subscription.IsActive) {
      _logReturnedUnsettled(args.Message, destination, AsbReceiveLog.PAUSED_OR_DISPOSED);
      await _safeAbandonAsync(args);
      return;
    }

    try {
      var (envelope, envelopeTypeName, decision) = await _deserializeReceivedSessionMessageAsync(args, destination);
      if (envelope is null) {
        return;
      }

      _logHandedToHandler(args.Message, destination);
      await batchHandler([new TransportMessage(envelope, envelopeTypeName) { ReceivedPayload = decision.ReceivedPayload }], args.CancellationToken);
      // #1720: a raw receptor runs once the handler has stored the message, never instead of storing it.
      await _invokeRawReceptorAsync(decision, args.CancellationToken);
      await args.CompleteMessageAsync(args.Message, cancellationToken: args.CancellationToken);
      _rotateSessionIfPastBudget(args, destination);
    } catch (Exception ex) {
      await _handleSessionMessageProcessingErrorAsync(args, ex, destination);
    }
  }

  /// <summary>
  /// Voluntary session rotation, called after a successful completion. The SDK renews a
  /// session's lock only for MaxAutoLockRenewalDuration from ACCEPT; under a deep backlog a
  /// session never idles out, outlives that window, and loses its lock mid-stream — every
  /// later completion throws SessionLockLost and the message redelivers until it dead-letters.
  /// Releasing at the occupancy budget hands the lock back while it is still valid; the
  /// processor re-accepts under a fresh lock and FIFO resumes where it left off.
  /// </summary>
  private string _sessionKey(TransportDestination destination, string sessionId) =>
    $"{destination.Address}/{_subscriptionOf(destination)}/{sessionId}";

  private void _rotateSessionIfPastBudget(ProcessSessionMessageEventArgs args, TransportDestination destination) =>
    RotateSessionIfPastBudget(args, destination, DateTimeOffset.UtcNow);

  /// <summary>Time-parameterized core of the rotation check — internal so tests drive `now` deterministically.</summary>
  internal void RotateSessionIfPastBudget(ProcessSessionMessageEventArgs args, TransportDestination destination, DateTimeOffset now) {
    var sessionKey = _sessionKey(destination, args.SessionId);
    // Fallback stamp for processors without the SessionInitializing hook — TryAdd is a no-op
    // when the accept-time stamp already exists.
    _sessionGovernor.RecordMessage(sessionKey, now);
    if (!_sessionGovernor.ShouldRelease(sessionKey, now)) {
      return;
    }
    args.ReleaseSession();
    _sessionGovernor.OnReleased(sessionKey);
    if (_logger.IsEnabled(LogLevel.Debug)) {
      _logger.LogDebug(
        "Rotating session {SessionId} on {TopicName}/{SubscriptionName} after {BudgetSeconds}s continuous occupancy — releasing ahead of the lock-renewal window",
        args.SessionId,
        destination.Address,
        _subscriptionOf(destination),
        _sessionGovernor.OccupancyBudget.TotalSeconds);
    }
  }

  /// <summary>Session-accept hook body: starts the occupancy clock at the moment the renewal window opens.</summary>
  internal void OnSessionInitializing(TransportDestination destination, string sessionId, DateTimeOffset now) =>
    _sessionGovernor.RecordMessage(_sessionKey(destination, sessionId), now);

  /// <summary>
  /// Session-close hook body: clears the occupancy clock so an idle-closed session's next
  /// accept starts fresh instead of inheriting a stale clock and rotating immediately.
  /// </summary>
  internal void OnSessionClosing(TransportDestination destination, string sessionId) =>
    _sessionGovernor.OnReleased(_sessionKey(destination, sessionId));

  /// <summary>
  /// Non-session batch subscription. Per-message callbacks enqueue to the TransportBatchCollector,
  /// which flushes to the batch handler on size/slide/maxWait trigger. Completion is per-message
  /// (ASB has no multi-ACK) and runs after the handler returns.
  /// </summary>
  private async Task<AzureServiceBusSubscription> _startNonSessionBatchSubscriptionAsync(
    string topicName,
    string subscriptionName,
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    TransportBatchOptions batchOptions,
    TransportDestination destination,
    CancellationToken cancellationToken
  ) {
    var collector = _buildPendingMessageCollector(batchHandler, batchOptions, destination);

    var processorOptions = new ServiceBusProcessorOptions {
      MaxConcurrentCalls = _options.MaxConcurrentCalls,
      AutoCompleteMessages = false,
      MaxAutoLockRenewalDuration = _options.MaxAutoLockRenewalDuration,
      PrefetchCount = _options.PrefetchCount
    };

    var processor = Client.CreateProcessor(topicName, subscriptionName, processorOptions);
    var subscription = new AzureServiceBusSubscription(processor, _logger);
    _watchWhileActive(subscription, topicName, subscriptionName);

    // Non-blocking: enqueue to collector, return immediately. A call is free again at once, so this subscription always
    // has room and has no slots to track (#3462).
    processor.ProcessMessageAsync += args => {
      LivenessWatchdog?.RecordActivity(topicName, subscriptionName, args.Message.SequenceNumber);
      _recordArrival(args.Message, destination, topicName, subscriptionName);
      if (!subscription.IsActive) {
        _logReturnedUnsettled(args.Message, destination, AsbReceiveLog.PAUSED_OR_DISPOSED);
        return args.AbandonMessageAsync(args.Message, cancellationToken: args.CancellationToken);
      }
      collector.Enqueue(new PendingServiceBusMessage(args));
      return Task.CompletedTask;
    };

    // CancellationToken.None is deliberate — see the session-processor attach site above.
    processor.ProcessErrorAsync += args => _handleProcessorErrorAsync(args, destination, subscription,
      () => processor.StopProcessingAsync(CancellationToken.None),
      () => processor.StartProcessingAsync(CancellationToken.None));

    await processor.StartProcessingAsync(cancellationToken);
    return subscription;
  }

  /// <summary>
  /// Builds a TransportBatchCollector whose flush callback deserializes each pending ServiceBus
  /// message, invokes the batch handler, and then completes the successful ones. Messages that
  /// fail deserialization are already dead-lettered by _deserializeReceivedMessageAsync.
  /// </summary>
  /// <remarks>
  /// A handler that throws (the consumer reports a failed batch as
  /// <see cref="Whizbang.Core.Workers.TransportBatchFailedException"/>) never reaches the completion
  /// loop: each message is abandoned, or dead-lettered once it has reached
  /// <see cref="AzureServiceBusOptions.MaxDeliveryAttempts"/>, exactly as a failing single message is
  /// (#921). The throw is not handed back to the collector, whose in-memory re-queue would retry the
  /// batch without the broker counting a delivery, so the delivery limit would never bound it.
  /// </remarks>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportBatchPipelineTests.cs:NonSessionBatch_HandlerReportsBatchFailed_AbandonsNeverCompletesAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportBatchPipelineTests.cs:NonSessionBatch_HandlerFailsAtMaxDeliveryCount_DeadLettersNeverCompletesAsync</tests>
  private TransportBatchCollector<PendingServiceBusMessage> _buildPendingMessageCollector(
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    TransportBatchOptions batchOptions,
    TransportDestination destination
  ) {
    return new TransportBatchCollector<PendingServiceBusMessage>(
      batchOptions,
      batch => _flushPendingBatchAsync(batch, batchHandler, destination),
      _timeProvider
    );
  }

  /// <summary>
  /// One collector flush: deserializes the batch, hands it to the handler, and settles it. A failed
  /// batch is abandoned (or dead-lettered at the delivery limit), never completed (#921).
  /// </summary>
  private async Task _flushPendingBatchAsync(
    IReadOnlyList<PendingServiceBusMessage> batch,
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    TransportDestination destination
  ) {
    var (transportMessages, successfulArgs) = await _deserializePendingBatchAsync(batch, destination);
    if (transportMessages.Count == 0) {
      return;
    }

    foreach (var (args, _) in successfulArgs) {
      _logHandedToHandler(args.Message, destination);
    }

    try {
      await batchHandler(transportMessages, CancellationToken.None);
    } catch (Exception ex) {
      // The batch failed: never complete it. Abandon (or dead-letter at the delivery limit) so the
      // broker redelivers and counts the attempt (#921). A shutdown is abandoned too: the message
      // goes back at once instead of waiting out its lock.
      foreach (var (args, _) in successfulArgs) {
        await _handleMessageProcessingErrorAsync(args, ex, destination);
      }
      return;
    }

    await _completeAllAsync(successfulArgs, destination);
  }

  /// <summary>
  /// Reads each pending message; one whose body is not a readable envelope is already dead-lettered at the broker by
  /// _deserializeReceivedMessageAsync and is left out of both lists.
  /// </summary>
  private async Task<(List<TransportMessage> Messages, List<(ProcessMessageEventArgs Args, AsbReceiveDecision Decision)> Args)> _deserializePendingBatchAsync(
    IReadOnlyList<PendingServiceBusMessage> batch,
    TransportDestination destination
  ) {
    var transportMessages = new List<TransportMessage>(batch.Count);
    var successfulArgs = new List<(ProcessMessageEventArgs Args, AsbReceiveDecision Decision)>(batch.Count);

    // S3267: Loop contains await — LINQ doesn't support async lambdas
#pragma warning disable S3267
    foreach (var pending in batch) {
      var (envelope, envelopeTypeName, decision) = await _deserializeReceivedMessageAsync(pending.Args, destination);
      if (envelope is not null) {
        transportMessages.Add(new TransportMessage(envelope, envelopeTypeName) { ReceivedPayload = decision.ReceivedPayload });
        successfulArgs.Add((pending.Args, decision));
      }
    }
#pragma warning restore S3267
    return (transportMessages, successfulArgs);
  }

  /// <summary>
  /// Completes each handled message (Service Bus has no multi-ACK), once the raw receptor a message has, if any, has run
  /// on the stored message (#1720). A raw receptor that throws fails only its own message, which is abandoned (or
  /// dead-lettered at the delivery limit) instead of completed.
  /// </summary>
  /// <remarks>
  /// A completion refused by the broker, or by a receiver closed because the subscription was replaced meanwhile, leaves
  /// the message to the broker, which delivers it again. Thrown on, it would have the collector keep the handled batch
  /// and hand it to the handler again (#3462).
  /// </remarks>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportBatchPipelineTests.cs:NonSessionBatch_ReceiverClosedBeforeCompletion_LeavesRedeliveryToTheBrokerAsync</tests>
  private async Task _completeAllAsync(List<(ProcessMessageEventArgs Args, AsbReceiveDecision Decision)> handled, TransportDestination destination) {
    foreach (var (args, decision) in handled) {
      try {
        await _invokeRawReceptorAsync(decision, CancellationToken.None);
      } catch (Exception ex) {
        await _handleMessageProcessingErrorAsync(args, ex, destination);
        continue;
      }
      try {
        await args.CompleteMessageAsync(args.Message, cancellationToken: CancellationToken.None);
      } catch (Exception ex) when (ex is ServiceBusException or ObjectDisposedException) {
        _logger.LogWarning(ex,
          "Failed to complete message {MessageId} — will be redelivered after lock expiry",
          args.Message.MessageId);
      }
    }
  }

  // Keep SubscribeAsync as internal for backward compat during migration
  internal Task<ISubscription> SubscribeAsync(
    Func<IMessageEnvelope, string?, CancellationToken, Task> handler,
    TransportDestination destination,
    CancellationToken cancellationToken = default
  ) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(handler);
    ArgumentNullException.ThrowIfNull(destination);
    return _subscribeCoreAsync(handler, destination, cancellationToken);
  }

  private async Task<ISubscription> _subscribeCoreAsync(
    Func<IMessageEnvelope, string?, CancellationToken, Task> handler,
    TransportDestination destination,
    CancellationToken cancellationToken
  ) {
    try {
      var topicName = destination.Address;

      // FIXED: Derive subscription name from SubscriberName metadata, NOT from RoutingKey
      // The Core layer sets RoutingKey="#" for "subscribe to all" which is invalid for ASB
      var subscriptionName = _deriveSubscriptionName(destination, topicName);

      // Ensure infrastructure exists and converge the filters from metadata, once per entity and filter set
      await _provisionSubscriptionAsync(destination, topicName, subscriptionName, cancellationToken);

      AzureServiceBusSubscription subscription;

      if (_options.EnableSessions) {
        // Create session processor for FIFO ordering (adaptive acceptors + occupancy hooks
        // attached by the shared helper — both session subscribe paths go through it).
        // Assigned once the first processor exists; the handlers read it only when they run.
        AzureServiceBusSubscription sessionSubscription = null!;
        (var sessionProcessor, sessionSubscription) = _createGovernedSessionProcessor(topicName, subscriptionName, destination, (processor, slots) => {
          processor.ProcessMessageAsync += async args => {
            slots.Hold(args.SessionId);
            LivenessWatchdog?.RecordActivity(topicName, subscriptionName, args.Message.SequenceNumber);
            _recordArrival(args.Message, destination, topicName, subscriptionName);
            if (!sessionSubscription.IsActive) {
              _logReturnedUnsettled(args.Message, destination, AsbReceiveLog.PAUSED_OR_DISPOSED);
              await _safeAbandonAsync(args);
              return;
            }

            await _processReceivedMessageAsync(args, handler, destination);
          };

          // Occupancy clock + adaptive-acceptor hooks are attached by _createGovernedSessionProcessor.

          // CancellationToken.None is deliberate; see the batch session-processor attach site.
          processor.ProcessErrorAsync += async args => await _handleProcessorErrorAsync(args, destination, sessionSubscription,
            () => processor.StopProcessingAsync(CancellationToken.None),
            () => processor.StartProcessingAsync(CancellationToken.None));
        });

        subscription = sessionSubscription;
        _watchWhileActive(subscription, topicName, subscriptionName);

        await sessionProcessor.StartProcessingAsync(cancellationToken);
        _runIdleOpsRateSelfCheck(topicName, subscriptionName);
      } else {
        // Create standard processor (no session/FIFO guarantees)
        var processorOptions = new ServiceBusProcessorOptions {
          MaxConcurrentCalls = _options.MaxConcurrentCalls,
          AutoCompleteMessages = false,
          MaxAutoLockRenewalDuration = _options.MaxAutoLockRenewalDuration,
          PrefetchCount = _options.PrefetchCount
        };

        var processor = Client.CreateProcessor(
          topicName,
          subscriptionName,
          processorOptions
        );

        var slots = _newSlotTracker(_options.MaxConcurrentCalls);
        subscription = new AzureServiceBusSubscription(processor, _logger) { Slots = slots };
        _watchWhileActive(subscription, topicName, subscriptionName);

        processor.ProcessMessageAsync += async args => {
          LivenessWatchdog?.RecordActivity(topicName, subscriptionName, args.Message.SequenceNumber);
          _recordArrival(args.Message, destination, topicName, subscriptionName);
          if (!subscription.IsActive) {
            _logReturnedUnsettled(args.Message, destination, AsbReceiveLog.PAUSED_OR_DISPOSED);
            await _safeAbandonAsync(args);
            return;
          }

          var slot = args.Message.SequenceNumber.ToString(CultureInfo.InvariantCulture);
          slots.Hold(slot);
          try {
            await _processReceivedMessageAsync(args, handler, destination);
          } finally {
            slots.Release(slot);
          }
        };

        // CancellationToken.None is deliberate; see the batch session-processor attach site. The delegates hold the
        // processor back while its entity is unavailable (#3118); this path has no concurrent accept slots to shed, so a
        // throttle does not pause it.
        processor.ProcessErrorAsync += async args => await _handleProcessorErrorAsync(args, destination, subscription,
          () => processor.StopProcessingAsync(CancellationToken.None),
          () => processor.StartProcessingAsync(CancellationToken.None),
          pausesOnThrottle: false);

        await processor.StartProcessingAsync(cancellationToken);
      }

      _activeSubscriptionKeys.TryAdd((topicName, subscriptionName), 0);
      if (LivenessWatchdog is not null) {
        LivenessWatchdog.Track(topicName, subscriptionName, subscription.Slots);
        LivenessWatchdog.Start();
      }

      if (_logger.IsEnabled(LogLevel.Information)) {
        var topic = destination.Address;
        var sub = _subscriptionOf(destination);
        _logger.LogInformation(
          "Started subscription to {TopicName}/{SubscriptionName}",
          topic,
          sub
        );
      }

      return subscription;
#pragma warning disable S2139 // Intentional log-and-rethrow: subscription failures cross async/worker boundaries where the original exception context may be lost.
    } catch (Exception ex) {
      _logger.LogError(
        ex,
        "Failed to create subscription to {TopicName}/{SubscriptionName}",
        destination.Address,
        _subscriptionOf(destination)
      );
      throw;
#pragma warning restore S2139
    }
  }

  private async Task _processReceivedMessageAsync(
    ProcessMessageEventArgs args,
    Func<IMessageEnvelope, string?, CancellationToken, Task> handler,
    TransportDestination destination
      ) {
    try {
      var (envelope, envelopeTypeName, decision) = await _deserializeReceivedMessageAsync(args, destination);
      if (envelope is null) {
        return; // Not a readable envelope: dead-lettered at the broker by _deserializeReceivedMessageAsync
      }

      _logHandedToHandler(args.Message, destination);
      await handler(envelope, envelopeTypeName, args.CancellationToken);
      // #1720: a raw receptor runs once the handler has stored the message, never instead of storing it.
      await _invokeRawReceptorAsync(decision, args.CancellationToken);
      await args.CompleteMessageAsync(args.Message, cancellationToken: args.CancellationToken);

      if (_logger.IsEnabled(LogLevel.Debug)) {
        _logger.LogDebug(
          "Processed message {MessageId} from {TopicName}/{SubscriptionName}",
          args.Message.MessageId,
          destination.Address,
          _subscriptionOf(destination)
        );
      }
    } catch (Exception ex) {
      await _handleMessageProcessingErrorAsync(args, ex, destination);
    }
  }

  // S4136: Session overload kept adjacent to the non-session overload above.
  // ProcessSessionMessageEventArgs does not inherit from ProcessMessageEventArgs,
  // so we need separate overloads for session-aware message handling.
  private async Task _processReceivedMessageAsync(
    ProcessSessionMessageEventArgs args,
    Func<IMessageEnvelope, string?, CancellationToken, Task> handler,
    TransportDestination destination
  ) {
    try {
      var (envelope, envelopeTypeName, decision) = await _deserializeReceivedSessionMessageAsync(args, destination);
      if (envelope is null) {
        return;
      }

      _logHandedToHandler(args.Message, destination);
      await handler(envelope, envelopeTypeName, args.CancellationToken);
      await _invokeRawReceptorAsync(decision, args.CancellationToken);
      await args.CompleteMessageAsync(args.Message, cancellationToken: args.CancellationToken);
      _rotateSessionIfPastBudget(args, destination);

      if (_logger.IsEnabled(LogLevel.Debug)) {
        _logger.LogDebug(
          "Processed session message {MessageId} (SessionId={SessionId}) from {TopicName}/{SubscriptionName}",
          args.Message.MessageId,
          args.SessionId,
          destination.Address,
          _subscriptionOf(destination)
        );
      }
    } catch (Exception ex) {
      await _handleSessionMessageProcessingErrorAsync(args, ex, destination);
    }
  }

  /// <summary>
  /// Topology arc phase 8.5 — adapts a broker message into the transport-NEUTRAL poison context
  /// Core decides on, and declares this surface's age capability.
  /// <para>
  /// <c>EnqueuedTime</c> is the broker's first-enqueue stamp and survives every redelivery. Since
  /// issue #1663 it only REPORTS an aged message (the receive gate never quarantines on age); a
  /// session lock-loss storm, whose <c>DeliveryCount</c> never moves, is bounded after storage by
  /// durable observations.
  /// A real Service Bus namespace always stamps it; a message arriving without one (default) means
  /// this surface cannot do age detection at all, and says so rather than silently treating an
  /// absent stamp as an infinitely old message.
  /// </para>
  /// </summary>
  private Whizbang.Core.Routing.PoisonEvaluationContext _buildPoisonContext(
      ServiceBusReceivedMessage message, TransportDestination destination, string subscription) {
    var enqueuedTime = message.EnqueuedTime;
    var hasTrustworthyAge = enqueuedTime != default;
    if (_poisonDetector is not null) {
      // Report only on CHANGE. This runs per message on the receive hot path, and the capability
      // state is a shared dictionary — an unconditional write per delivery would turn a diagnostic
      // into a contention point. A lock-free read of the last-reported value keeps steady state to
      // one lookup.
      var entity = $"{destination.Address}/{subscription}";
      if (!_reportedAgeCapability.TryGetValue(entity, out var previous)
          || previous != hasTrustworthyAge) {
        _reportedAgeCapability[entity] = hasTrustworthyAge;
        _poisonDetector.ReportAgeCapability(ASB_TRANSPORT_TAG, entity, hasTrustworthyAge);
      }
    }

    return new Whizbang.Core.Routing.PoisonEvaluationContext(
      MessageId: message.MessageId,
      FirstEnqueuedAt: hasTrustworthyAge ? enqueuedTime : null,
      BrokerDeliveryCount: message.DeliveryCount,
      DurableObservationCount: null,
      Now: _timeProvider.GetUtcNow());
  }

  /// <summary>
  /// Issue #1663: reports an aged message the receive gate accepted, so a backlog stays visible.
  /// No-op unless the decision carries an aged-on-receive verdict, so the caller invokes it
  /// unconditionally.
  /// </summary>
  private void _recordAgedOnReceive(
      AsbReceiveDecision decision,
      Whizbang.Core.Routing.PoisonEvaluationContext poisonContext,
      TransportDestination destination,
      string subscription) {
    if (_poisonDetector is null || decision.PoisonVerdict is not { ShouldQuarantine: false } verdict) {
      return;
    }
    _poisonDetector.RecordAgedOnReceive(
      Whizbang.Core.Routing.PoisonQuarantineGate.Receive,
      verdict,
      poisonContext,
      new Dictionary<string, object?> {
        ["transport"] = ASB_TRANSPORT_TAG,
        ["topic"] = destination.Address,
        ["subscription"] = subscription,
      });
  }

  /// <summary>
  /// Emits the quarantine telemetry for a poison dead-letter. No-op for every other DeadLetter
  /// reason, so the caller can invoke it unconditionally in the branch.
  /// </summary>
  private void _recordPoisonQuarantine(
      AsbReceiveDecision decision,
      Whizbang.Core.Routing.PoisonEvaluationContext poisonContext,
      TransportDestination destination,
      string subscription) {
    if (_poisonDetector is null || decision.PoisonVerdict is not { } verdict) {
      return;
    }
    _poisonDetector.RecordQuarantine(
      Whizbang.Core.Routing.PoisonQuarantineGate.Receive,
      verdict,
      poisonContext,
      new Dictionary<string, object?> {
        ["transport"] = ASB_TRANSPORT_TAG,
        ["topic"] = destination.Address,
        ["subscription"] = subscription,
      });
  }

  private async Task<(IMessageEnvelope? Envelope, string? EnvelopeTypeName, AsbReceiveDecision Decision)> _deserializeReceivedMessageAsync(
    ProcessMessageEventArgs args,
    TransportDestination destination
  ) {
    var json = args.Message.Body.ToString();

    if (_logger.IsEnabled(LogLevel.Debug)) {
      var jsonPreview = json.Length > 500 ? json[..500] + "..." : json;
      _logger.LogDebug(
        "DIAGNOSTIC [Subscribe]: Received message. ServiceBusMessageId={ServiceBusMessageId}, JSON preview: {JsonPreview}",
        args.Message.MessageId,
        jsonPreview
      );
    }

    var subscription = _subscriptionOf(destination);
    var poisonContext = _buildPoisonContext(args.Message, destination, subscription);

    var decision = DecisionMaker.Decide(
      args.Message.ApplicationProperties,
      json,
      Whizbang.Core.Serialization.JsonContextRegistry.GetTypeInfoByName,
      _jsonOptions,
      rawReceptorRegistry: _rawReceptorRegistry,
      typeBinder: _typeBinder,
      poisonDetector: _poisonDetector,
      poisonContext: poisonContext);
    _recordAgedOnReceive(decision, poisonContext, destination, subscription);

    switch (decision.Action) {
      case AsbReceiveAction.Process:
        if (_logger.IsEnabled(LogLevel.Debug) && decision.Envelope != null) {
          _logger.LogDebug(
            "DIAGNOSTIC [Subscribe]: Deserialized envelope. MessageId={MessageId}",
            decision.Envelope.MessageId.Value
          );
        }
        _logStoredAsReceived(decision, args.Message.MessageId);
        return (decision.Envelope, decision.EnvelopeTypeName, decision);

      case AsbReceiveAction.DeadLetter:
        _logger.LogWarning(
          "DEAD-LETTER reason: {Reason} for message {MessageId} from {TopicName}/{SubscriptionName}",
          decision.Reason,
          args.Message.MessageId,
          destination.Address,
          subscription
        );
        _recordPoisonQuarantine(decision, poisonContext, destination, subscription);
        await _safeDeadLetterAsync(args, decision.Reason, decision.Description);
        return (null, decision.EnvelopeTypeName, decision);

      default:
        throw new InvalidOperationException($"Unknown AsbReceiveAction: {decision.Action}");
    }
  }

  // ========================================
  // SESSION MESSAGE PROCESSING OVERLOADS
  // ProcessSessionMessageEventArgs does not inherit from ProcessMessageEventArgs,
  // so we need separate overloads for session-aware message handling.
  // (Process overload moved adjacent to non-session overload above to satisfy S4136.)
  // ========================================

  private async Task<(IMessageEnvelope? Envelope, string? EnvelopeTypeName, AsbReceiveDecision Decision)> _deserializeReceivedSessionMessageAsync(
    ProcessSessionMessageEventArgs args,
    TransportDestination destination
  ) {
    var json = args.Message.Body.ToString();

    var subscription = _subscriptionOf(destination);
    var poisonContext = _buildPoisonContext(args.Message, destination, subscription);

    var decision = DecisionMaker.Decide(
      args.Message.ApplicationProperties,
      json,
      Whizbang.Core.Serialization.JsonContextRegistry.GetTypeInfoByName,
      _jsonOptions,
      rawReceptorRegistry: _rawReceptorRegistry,
      typeBinder: _typeBinder,
      poisonDetector: _poisonDetector,
      poisonContext: poisonContext);
    _recordAgedOnReceive(decision, poisonContext, destination, subscription);

    switch (decision.Action) {
      case AsbReceiveAction.Process:
        _logStoredAsReceived(decision, args.Message.MessageId);
        return (decision.Envelope, decision.EnvelopeTypeName, decision);

      case AsbReceiveAction.DeadLetter:
        _logger.LogWarning(
          "DEAD-LETTER reason: {Reason} for session message {MessageId} (SessionId={SessionId}) from {TopicName}/{SubscriptionName}",
          decision.Reason,
          args.Message.MessageId,
          args.SessionId,
          destination.Address,
          subscription
        );
        _recordPoisonQuarantine(decision, poisonContext, destination, subscription);
        await _safeDeadLetterAsync(args, decision.Reason, decision.Description);
        return (null, decision.EnvelopeTypeName, decision);

      default:
        throw new InvalidOperationException($"Unknown AsbReceiveAction: {decision.Action}");
    }
  }

  private async Task _handleSessionMessageProcessingErrorAsync(
    ProcessSessionMessageEventArgs args,
    Exception ex,
    TransportDestination destination
  ) {
    if (_isDeadLetteringDenial(ex, out var deniedReason)) {
      _logger.LogWarning(ex, "DEAD-LETTER reason: {Reason} for session message {MessageId}: a receptor interceptor denied its raw receptor",
        deniedReason, args.Message.MessageId);
      await _safeDeadLetterAsync(args, deniedReason, ex.Message);
      return;
    }
    // #1976: the message is abandoned for redelivery, or dead-lettered at the delivery limit and recorded when the
    // dead-letter drain takes it into custody, so each attempt is a Warning carrying its exception.
    _logger.LogWarning(
      ex,
      "Error processing session message {MessageId} (SessionId={SessionId}) from {TopicName}/{SubscriptionName}",
      args.Message.MessageId,
      args.SessionId,
      destination.Address,
      _subscriptionOf(destination)
    );

    var deliveryCount = args.Message.DeliveryCount;
    if (deliveryCount >= _options.MaxDeliveryAttempts) {
      await _safeDeadLetterAsync(args, "MaxDeliveryAttemptsExceeded", ex.Message);
    } else {
      _logReturnedUnsettled(args.Message, destination, AsbReceiveLog.HANDLER_FAILED);
      await _safeAbandonAsync(args);
    }
  }

  private async Task _handleMessageProcessingErrorAsync(
    ProcessMessageEventArgs args,
    Exception ex,
    TransportDestination destination
  ) {
    if (_isDeadLetteringDenial(ex, out var deniedReason)) {
      _logger.LogWarning(ex, "DEAD-LETTER reason: {Reason} for message {MessageId}: a receptor interceptor denied its raw receptor",
        deniedReason, args.Message.MessageId);
      await _safeDeadLetterAsync(args, deniedReason, ex.Message);
      return;
    }
    // #1976: the message is abandoned for redelivery, or dead-lettered at the delivery limit and recorded when the
    // dead-letter drain takes it into custody, so each attempt is a Warning carrying its exception.
    _logger.LogWarning(
      ex,
      "Error processing message {MessageId} from {TopicName}/{SubscriptionName}",
      args.Message.MessageId,
      destination.Address,
      _subscriptionOf(destination)
    );

    var deliveryCount = args.Message.DeliveryCount;
    if (deliveryCount >= _options.MaxDeliveryAttempts) {
      _logger.LogWarning(
        "DEAD-LETTER reason: Handler exception after max delivery attempts ({DeliveryCount}/{MaxAttempts}) for message {MessageId} from {TopicName}/{SubscriptionName}. Exception: {ExceptionType}: {ExceptionMessage}",
        deliveryCount,
        _options.MaxDeliveryAttempts,
        args.Message.MessageId,
        destination.Address,
        _subscriptionOf(destination),
        TypeNameFormatter.ForLog(ex.GetType()),
        ex.Message
      );
      await _safeDeadLetterAsync(args, "MaxDeliveryAttemptsExceeded", ex.Message);
    } else {
      _logger.LogWarning(
        "ABANDON reason: Handler exception (attempt {DeliveryCount}/{MaxAttempts}) for message {MessageId} from {TopicName}/{SubscriptionName} - requeueing for retry. Exception: {ExceptionType}: {ExceptionMessage}",
        deliveryCount,
        _options.MaxDeliveryAttempts,
        args.Message.MessageId,
        destination.Address,
        _subscriptionOf(destination),
        TypeNameFormatter.ForLog(ex.GetType()),
        ex.Message
      );
      _logReturnedUnsettled(args.Message, destination, AsbReceiveLog.HANDLER_FAILED);
      await _safeAbandonAsync(args);
    }
  }

  /// <summary>
  /// One namespace-wide accept-pressure governor per transport: ServiceBusy throttling is a
  /// NAMESPACE condition, so every processor on this client shares one backoff streak and one
  /// single-flight pause. Base 2s (the broker's own guidance), capped at 60s, streak resets
  /// after 5 quiet minutes.
  /// </summary>
  /// <summary>
  /// One rotation governor per transport: sessions voluntarily release before the SDK's
  /// lock-renewal window ends, so completion always happens under a still-renewed lock.
  /// See <see cref="SessionOccupancyGovernor"/> for the live failure this prevents.
  /// </summary>
  private readonly SessionOccupancyGovernor _sessionGovernor;

  private readonly AsbThrottleBackoffPolicy _throttlePolicy =
    new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5));

  // The throttle pause in progress, and what ends it when the transport is disposed: left running, it restarted the
  // processor of a disposed transport once the pause ran out, after the host had disposed the container (#1721).
  // The token is read once, here: a processor error raised after disposal still reads it, already canceled.
  private readonly (CancellationTokenSource Source, CancellationToken Stopped) _throttlePauseStop = _newThrottlePauseStop();
  private Task _throttlePause = Task.CompletedTask;

  /// <summary>
  /// The throttle pause in progress, or a completed task when none is. It completes after the pause has released its
  /// single-flight claim, which its own log lines come before, so a caller that must know the claim is free waits on this.
  /// </summary>
  internal Task ThrottlePause => Volatile.Read(ref _throttlePause);

  private static (CancellationTokenSource Source, CancellationToken Stopped) _newThrottlePauseStop() {
    var source = new CancellationTokenSource();
    return (source, source.Token);
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Throttle pause for {TopicName}/{SubscriptionName} ended while the subscription is paused, so its processor stays stopped until it is resumed")]
  private static partial void LogThrottlePauseEndedWhilePaused(ILogger logger, string topicName, string subscriptionName);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Throttle pause for {TopicName}/{SubscriptionName} ended by transport disposal; the processor stays stopped")]
  private static partial void LogThrottlePauseEndedByDisposal(ILogger logger, Exception ended, string topicName, string subscriptionName);

  // A processor that will not recover on its own is reported as a disconnect, so the consumer replaces the
  // subscription instead of staying Healthy while nothing arrives (#1838). Not while the application has paused or
  // disposed the subscription, or disposed this transport: those stops are its own.
  private void _reportUnrecoverableProcessorFailure(
    ProcessErrorEventArgs args,
    TransportDestination destination,
    AzureServiceBusSubscription subscription
  ) {
    if (!_disposed && subscription.IsActive && _unrecoverableProcessorFailure(args) is { } failure) {
      subscription.RaiseDisconnected(
        $"Service Bus processor for {destination.Address}/{_subscriptionOf(destination)} stopped receiving and will not recover on its own: {failure}",
        args.Exception);
    }
  }

  private async Task _handleProcessorErrorAsync(
    ProcessErrorEventArgs args,
    TransportDestination destination,
    AzureServiceBusSubscription subscription,
    Func<Task> stopProcessingAsync,
    Func<Task> startProcessingAsync,
    bool pausesOnThrottle = true
  ) {
    // An entity that is missing or disabled, or that the identity has no right to receive from, fails every receive at
    // once, and the SDK calls this handler for each attempt on every receive slot: it is reported once and retried with
    // backoff instead (#3118, #3147).
    if (_entityUnavailableReason(args) is { } unavailable) {
      _reportUnrecoverableProcessorFailure(args, destination, subscription);
      _forgetProvisioningOfMissingEntity(args.Exception, destination);
      _retryUnavailableEntity(args.Exception, unavailable, destination, subscription, stopProcessingAsync,
        startProcessingAsync);
      return;
    }

    _logger.LogError(
      args.Exception,
      "Error in Service Bus processor for {TopicName}/{SubscriptionName}: {ErrorSource}",
      destination.Address,
      _subscriptionOf(destination),
      args.ErrorSource
    );

    _reportUnrecoverableProcessorFailure(args, destination, subscription);
    _forgetProvisioningOfMissingEntity(args.Exception, destination);

    if (args.Exception is ServiceBusException { Reason: ServiceBusFailureReason.ServiceBusy }) {
      _acceptorMetrics?.RecordReceiveThrottled(destination.Address, _subscriptionOf(destination));
    }

    if (_isConnectionError(args.Exception, out var connectionError)) {
      _logger.LogWarning(
        "Detected connection-level error in Service Bus processor, triggering recovery: {ErrorReason}",
        connectionError.Reason
      );
      await _invokeRecoveryHandlerAsync();
    }

    // Namespace throttling (50009 ServiceBusy): the SDK's accept loop retries immediately across
    // every concurrent session slot, which AMPLIFIES the throttle — observed live as a fleet whose
    // consumers could not accept one session while thousands of messages queued broker-side. The
    // governor answers with ONE exponentially-backed pause per streak; the pause runs detached
    // because StopProcessingAsync awaits in-flight handlers (including this one).
    if (args.Exception is ServiceBusException sbEx
        && _throttlePolicy.RecordError(sbEx.Reason, _timeProvider.GetUtcNow()) is { } pause
        && pausesOnThrottle
        && _throttlePolicy.TryBeginPause()) {
      if (_logger.IsEnabled(LogLevel.Warning)) {
        _logger.LogWarning(
          "Namespace throttled (ServiceBusy) on {TopicName}/{SubscriptionName}; pausing accepts for {PauseSeconds}s to shed pressure",
          destination.Address,
          _subscriptionOf(destination),
          pause.TotalSeconds);
      }
      // Not args.CancellationToken: it is signaled when the processor stops, which is exactly what the pause DOES
      // first, so flowing it here would cancel our own delay/resume and strand the processor stopped. Only disposing
      // the transport ends the pause early, and then the processor is not restarted (#1721).
      // The pause runs on the transport's clock, like every other time this transport measures.
      var pauseStopped = _throttlePauseStop.Stopped;
      Volatile.Write(ref _throttlePause, Task.Run(
        () => _runThrottlePauseAsync(pause, destination, subscription, stopProcessingAsync, startProcessingAsync, pauseStopped),
        CancellationToken.None));
    }
  }

  // The detached throttle pause: stop accepting, wait out the pause on the transport's clock, then restart unless the
  // subscription was paused meanwhile or the transport was disposed.
  private async Task _runThrottlePauseAsync(
    TimeSpan pause,
    TransportDestination destination,
    AzureServiceBusSubscription subscription,
    Func<Task> stopProcessingAsync,
    Func<Task> startProcessingAsync,
    CancellationToken pauseStopped
  ) {
    try {
      await stopProcessingAsync();
      await Task.Delay(pause, _timeProvider, pauseStopped);
      // A subscription paused meanwhile stays stopped until it is resumed (#2406): restarting it here would put a
      // standing-down instance back to taking deliveries it can only hand back.
      if (!subscription.IsActive) {
        var pausedSubscription = _subscriptionOf(destination);
        LogThrottlePauseEndedWhilePaused(_logger, destination.Address, pausedSubscription);
        return;
      }
      await startProcessingAsync();
      if (_logger.IsEnabled(LogLevel.Information)) {
        _logger.LogInformation(
          "Resumed Service Bus processor for {TopicName}/{SubscriptionName} after throttle pause",
          destination.Address,
          _subscriptionOf(destination));
      }
    } catch (OperationCanceledException ended) when (pauseStopped.IsCancellationRequested) {
      var endedSubscription = _subscriptionOf(destination);
      LogThrottlePauseEndedByDisposal(_logger, ended, destination.Address, endedSubscription);
    } catch (Exception ex) {
      _logger.LogError(ex,
        "Throttle pause/resume failed for {TopicName}/{SubscriptionName}; the receive-liveness watchdog is the backstop",
        destination.Address,
        _subscriptionOf(destination));
    } finally {
      _throttlePolicy.EndPause();
    }
  }

  // ==========================================================================
  // Unavailable entity: reported once, retried with backoff (#3118)
  // ==========================================================================

  /// <summary>The first delay before a processor whose entity is unavailable is restarted; it doubles per retry.</summary>
  private static readonly TimeSpan _entityRetryFirstDelay = TimeSpan.FromSeconds(2);

  /// <summary>The longest delay between restarts of a processor whose entity is unavailable.</summary>
  private static readonly TimeSpan _entityRetryMaxDelay = TimeSpan.FromSeconds(60);

  /// <summary>An entity reported unavailable, and how many times a processor for it has been held back.</summary>
  private sealed class UnavailableEntity {
    public int Retries;
  }

  // The entities reported unavailable and not yet delivering again, by topic and subscription. The count lets the receive
  // path skip the lookup while none is.
  private readonly System.Collections.Concurrent.ConcurrentDictionary<(string TopicName, string SubscriptionName), UnavailableEntity>
    _unavailableEntities = new();
  private int _unavailableEntityCount;

  // The retry in progress for each subscription, so disposal waits for them as it waits for the throttle pause.
  private readonly System.Collections.Concurrent.ConcurrentDictionary<AzureServiceBusSubscription, Task> _entityRetries = new();

  /// <summary>
  /// Completes once every unavailable-entity retry started so far has ended and released its subscription, so the next
  /// failed receive starts another. Its log lines and the processor's restart come before the release, so a caller that
  /// must know the retry is over waits on this.
  /// </summary>
  internal Task EntityRetries => Task.WhenAll(_entityRetries.Values);

  [LoggerMessage(Level = LogLevel.Error,
    Message = "Service Bus entity {TopicName}/{SubscriptionName} is unavailable ({Reason}): its processor is stopped and restarted after {RetrySeconds}s, backing off up to {MaxRetrySeconds}s between attempts. This is reported once; an Information line follows when it delivers again")]
  private static partial void LogEntityUnavailable(ILogger logger, Exception error, string topicName, string subscriptionName,
    string reason, double retrySeconds, double maxRetrySeconds);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Service Bus entity {TopicName}/{SubscriptionName} is still unavailable ({Reason}); its processor is restarted after {RetrySeconds}s")]
  private static partial void LogEntityStillUnavailable(ILogger logger, string topicName, string subscriptionName,
    string reason, double retrySeconds);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Service Bus entity {TopicName}/{SubscriptionName} is delivering again after it was reported unavailable")]
  private static partial void LogEntityDeliveringAgain(ILogger logger, string topicName, string subscriptionName);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Retry of unavailable Service Bus entity {TopicName}/{SubscriptionName} ended while the subscription is paused, so its processor stays stopped until it is resumed")]
  private static partial void LogEntityRetryEndedWhilePaused(ILogger logger, string topicName, string subscriptionName);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Retry of unavailable Service Bus entity {TopicName}/{SubscriptionName} ended by transport disposal; the processor stays stopped")]
  private static partial void LogEntityRetryEndedByDisposal(ILogger logger, Exception ended, string topicName, string subscriptionName);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Retry of unavailable Service Bus entity {TopicName}/{SubscriptionName} failed to stop or restart its processor; the receive-liveness watchdog is the backstop")]
  private static partial void LogEntityRetryFailed(ILogger logger, Exception error, string topicName, string subscriptionName);

  /// <summary>
  /// The reason a processor error says this host cannot receive from its topic or subscription at all, or
  /// <see langword="null"/> for any other error (#3118, #3147).
  /// </summary>
  /// <remarks>
  /// Only a failure to receive or to accept a session counts, and only one that stands until an operator acts: a
  /// <see cref="ServiceBusException"/> the SDK does not mark transient whose reason is
  /// <see cref="ServiceBusFailureReason.MessagingEntityNotFound"/> or
  /// <see cref="ServiceBusFailureReason.MessagingEntityDisabled"/>, or an <see cref="UnauthorizedAccessException"/>, which
  /// is how the SDK reports that the identity may not receive.
  /// </remarks>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:EntityNotFound_OnSettlementOrMarkedTransient_IsLoggedAndLeavesTheProcessorRunningAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:Unauthorized_ManyFailedReceives_IsReportedOnceNamingTheReasonAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:Unauthorized_OnSettlement_IsLoggedAndLeavesTheProcessorRunningAsync</tests>
  private static string? _entityUnavailableReason(ProcessErrorEventArgs args) {
    if (!_isReceiveFailure(args)) {
      return null;
    }

    return args.Exception switch {
      ServiceBusException {
        IsTransient: false,
        Reason: ServiceBusFailureReason.MessagingEntityNotFound or ServiceBusFailureReason.MessagingEntityDisabled
      } entity => entity.Reason.ToString(),
      UnauthorizedAccessException => "Unauthorized",
      _ => null,
    };
  }

  /// <summary>The delay before the <paramref name="retry"/>th restart: 2s doubling per retry, capped at 60s.</summary>
  private static TimeSpan _entityRetryDelay(int retry) {
    var delay = _entityRetryFirstDelay * Math.Pow(2, Math.Min(retry - 1, 30));   // 2^30 guards overflow; the cap is below.
    return delay > _entityRetryMaxDelay ? _entityRetryMaxDelay : delay;
  }

  /// <summary>
  /// Holds back a processor whose topic or subscription is unavailable to this host, because it is missing or disabled
  /// (#3118) or the identity lost its rights (#3147): stops it, waits a delay that doubles per
  /// retry from 2s up to 60s, and restarts it, which fails again at once while the entity is still unavailable.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The SDK's processor retries a receive that fails this way for as long as it runs and calls the error handler for
  /// every attempt on every receive slot. Before 7.20.2 it did so with no delay, thousands of Error lines a second; since
  /// then each slot waits a few seconds, which is still an Error line per slot every few seconds, for good. Only one retry runs per subscription: the reports from its other slots, and those
  /// that arrive before the stop lands, are absorbed. The stop and the restart run detached, because stopping a processor
  /// waits for its handlers, including the one this is called from.
  /// </para>
  /// <para>
  /// The entity is reported once, as an Error naming the topic and subscription, until a delivery from it clears the
  /// report; each later retry is a Debug line. The backoff is kept per entity, so a caller that replaces the subscription
  /// continues it rather than starting over. A subscription the application paused meanwhile is not restarted, and
  /// disposing the transport ends the wait without a restart.
  /// </para>
  /// </remarks>
  /// <docs>messaging/transports/azure-service-bus#unavailable-entities</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:UnavailableEntity_ManyFailedReceives_IsReportedOnceNamingTheEntityAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:UnavailableEntity_StillMissing_IsRestartedAfterABackoffThatDoublesUpToItsCapAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:UnavailableEntity_ASecondSubscriptionToIt_IsStoppedToo_WithoutASecondReportAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:Unauthorized_RightsReturn_TheProcessorIsRestartedAndDeliversAgainAsync</tests>
  private void _retryUnavailableEntity(
    Exception error,
    string reason,
    TransportDestination destination,
    AzureServiceBusSubscription subscription,
    Func<Task> stopProcessingAsync,
    Func<Task> startProcessingAsync
  ) {
    if (!subscription.TryClaimEntityRetry()) {
      return;   // A retry already holds this processor back; this is another slot's report of the same failure.
    }

    var topicName = destination.Address;
    var subscriptionName = _deriveSubscriptionName(destination, topicName);
    var fresh = new UnavailableEntity();
    var entity = _unavailableEntities.GetOrAdd((topicName, subscriptionName), fresh);
    var delay = _entityRetryDelay(Interlocked.Increment(ref entity.Retries));
    if (ReferenceEquals(entity, fresh)) {
      Interlocked.Increment(ref _unavailableEntityCount);
      LogEntityUnavailable(_logger, error, topicName, subscriptionName, reason, delay.TotalSeconds,
        _entityRetryMaxDelay.TotalSeconds);
    } else {
      LogEntityStillUnavailable(_logger, topicName, subscriptionName, reason, delay.TotalSeconds);
    }

    // Read once, here, like the throttle pause: a retry started after disposal reads it already canceled.
    var transportStopped = _throttlePauseStop.Stopped;
    _entityRetries[subscription] = Task.Run(
      () => _runEntityRetryAsync(delay, topicName, subscriptionName, subscription, stopProcessingAsync,
        startProcessingAsync, transportStopped),
      CancellationToken.None);
  }

  /// <summary>
  /// The detached retry: stops the processor, waits out the delay on the transport's clock, then restarts it unless the
  /// subscription was paused or disposed meanwhile or the transport was disposed. It releases the subscription's retry
  /// however it ends, so the next failed receive starts another.
  /// </summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:UnavailableEntity_SubscriptionPausedDuringTheBackoff_StaysStoppedAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:UnavailableEntity_TransportDisposedDuringTheBackoff_DoesNotRestartAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:UnavailableEntity_RestartFails_LogsAWarningAndRetriesOnTheNextFailureAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:UnavailableEntity_StopCanceledByTheProcessor_LogsAWarningAsync</tests>
  private async Task _runEntityRetryAsync(
    TimeSpan delay,
    string topicName,
    string subscriptionName,
    AzureServiceBusSubscription subscription,
    Func<Task> stopProcessingAsync,
    Func<Task> startProcessingAsync,
    CancellationToken transportStopped
  ) {
    try {
      await stopProcessingAsync();
      await Task.Delay(delay, _timeProvider, transportStopped);
      if (!subscription.IsActive) {
        LogEntityRetryEndedWhilePaused(_logger, topicName, subscriptionName);
        return;
      }
      await startProcessingAsync();
    } catch (OperationCanceledException ended) when (transportStopped.IsCancellationRequested) {
      LogEntityRetryEndedByDisposal(_logger, ended, topicName, subscriptionName);
    } catch (Exception ex) {
      LogEntityRetryFailed(_logger, ex, topicName, subscriptionName);
    } finally {
      subscription.ReleaseEntityRetry();
    }
  }

  /// <inheritdoc />
  /// <tests>No tests found</tests>
  public async Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
    IMessageEnvelope requestEnvelope,
    TransportDestination destination,
    CancellationToken cancellationToken = default
  ) where TRequest : notnull where TResponse : notnull {
    ObjectDisposedException.ThrowIf(_disposed, this);

    // Azure Service Bus doesn't natively support request/response pattern
    // This would typically be implemented using sessions or request/response store
    // For now, throw not supported
    throw new NotSupportedException(
      "Request/response pattern is not supported by Azure Service Bus transport. " +
      "Use IRequestResponseStore with publish/subscribe instead."
    );
  }

  private async Task<bool> _applySubscriptionFiltersAsync(
    TransportDestination destination,
    string topicName,
    string subscriptionName,
    CancellationToken cancellationToken
  ) {
    // DIAGNOSTIC: Log metadata to trace RoutingPatterns flow
    _logger.LogWarning(
      "DIAGNOSTIC [SubscribeAsync]: Topic={TopicName}, Subscription={SubscriptionName}, MetadataNull={MetadataNull}, MetadataKeys=[{MetadataKeys}]",
      topicName,
      subscriptionName,
      destination.Metadata == null,
      destination.Metadata != null ? string.Join(", ", destination.Metadata.Keys) : "N/A");

    // Each step runs even when an earlier one failed; the result is true only when every one converged (#2826).
    // Apply routing pattern filter if RoutingPatterns metadata exists
    var converged = await _applyRoutingPatternsFromMetadataAsync(destination, topicName, subscriptionName, cancellationToken);

    // Apply CorrelationFilter if specified in metadata (production without Aspire)
    converged &= await _applyCorrelationFilterFromMetadataAsync(destination, topicName, subscriptionName, cancellationToken);

    // Converge an event subscription on the event types this service opts out of (#2175)
    converged &= await _applyExcludedEventTypesFromMetadataAsync(destination, topicName, subscriptionName, cancellationToken);

    // Give a subscription for addressed messages its two fixed correlation rules (#2847)
    converged &= await _applyAddressedRulesFromMetadataAsync(destination, topicName, subscriptionName, cancellationToken);
    return converged;
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Subscription {TopicName}/{SubscriptionName} is for addressed messages, but this transport cannot write its rules (the emulator, no management client, or AutoProvisionInfrastructure off), so it receives every message and the listener ignores what is not addressed to it")]
  private static partial void LogAddressedRulesNotApplied(ILogger logger, string topicName, string subscriptionName);

  /// <summary>
  /// Gives a subscription for addressed messages (#2847: the addressed-delivery control topic) its two fixed correlation
  /// rules. Only a destination carrying <see cref="TransportSubscriptionBuilder.AddressedRecipientMetadataKey"/> is
  /// touched. The emulator matches no application property at all (phase 0), so there, and without the management
  /// plane, the subscription keeps receiving everything: over-delivery the listener absorbs.
  /// </summary>
  /// <docs>messaging/addressed-delivery#the-handshake</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusAddressedRulesTests.cs</tests>
  private async Task<bool> _applyAddressedRulesFromMetadataAsync(
    TransportDestination destination,
    string topicName,
    string subscriptionName,
    CancellationToken cancellationToken
  ) {
    if (destination.Metadata?.TryGetValue(TransportSubscriptionBuilder.AddressedRecipientMetadataKey, out var element) != true
        || element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString())) {
      return true;
    }
    if (_isEmulator || _adminClient == null || !_options.AutoProvisionInfrastructure) {
      LogAddressedRulesNotApplied(_logger, topicName, subscriptionName);
      return true;
    }
    return await ServiceBusEntityProvisioning.ApplyAddressedRulesAsync(
      _adminClient, topicName, subscriptionName, element.GetString()!, _logger, cancellationToken);
  }


  /// <summary>
  /// Converges an event subscription on the subjects its destination excludes (#2175). Only an event destination
  /// carries the key (<see cref="TransportSubscriptionBuilder.ExcludedEventSubjectsMetadataKey"/>), so an inbox or a
  /// custom destination is never touched. Rule writes need the management plane and auto-provisioning, like every
  /// other rule this transport writes; without them a non-empty list is logged and the subscription keeps delivering
  /// everything.
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#excluded-event-types</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusExcludedEventTypesSubscribeTests.cs:Subscribe_ExcludedSubjects_AppliesTheRuleAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusExcludedEventTypesSubscribeTests.cs:Subscribe_DestinationWithoutTheKey_NeverReadsRulesAsync</tests>
  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Event subscription {TopicName}/{SubscriptionName} opts out of {Count} excluded event types, but this transport has no management client or AutoProvisionInfrastructure is off, so the rule is not applied and every event is still delivered")]
  private static partial void LogExcludedEventTypesNotApplied(ILogger logger, string topicName, string subscriptionName, int count);

  private async Task<bool> _applyExcludedEventTypesFromMetadataAsync(
    TransportDestination destination,
    string topicName,
    string subscriptionName,
    CancellationToken cancellationToken
  ) {
    if (destination.Metadata?.TryGetValue(TransportSubscriptionBuilder.ExcludedEventSubjectsMetadataKey, out var element) != true
        || element.ValueKind != JsonValueKind.Array) {
      return true;
    }

    var subjects = new List<string>();
    foreach (var entry in element.EnumerateArray()) {
      if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString())) {
        subjects.Add(entry.GetString()!);
      }
    }

    if (_adminClient == null || !_options.AutoProvisionInfrastructure) {
      if (subjects.Count > 0) {
        LogExcludedEventTypesNotApplied(_logger, topicName, subscriptionName, subjects.Count);
      }
      return true;
    }

    return await ServiceBusEntityProvisioning.ApplyExcludedEventTypesAsync(
      _adminClient, topicName, subscriptionName, subjects, _logger, cancellationToken);
  }

  private async Task<bool> _applyRoutingPatternsFromMetadataAsync(
    TransportDestination destination,
    string topicName,
    string subscriptionName,
    CancellationToken cancellationToken
  ) {
    if (destination.Metadata?.TryGetValue("RoutingPatterns", out var routingPatternsElement) != true) {
      if (_logger.IsEnabled(LogLevel.Debug)) {
        _logger.LogDebug(
          "[Subscribe] RoutingPatterns not found in metadata for {TopicName}/{SubscriptionName}",
          topicName,
          subscriptionName);
      }
      return true;
    }

    if (routingPatternsElement.ValueKind != JsonValueKind.Array) {
      return true;
    }

    var patterns = new List<string>();
    foreach (var pattern in routingPatternsElement.EnumerateArray()) {
      if (pattern.ValueKind == JsonValueKind.String) {
        var patternStr = pattern.GetString();
        if (!string.IsNullOrWhiteSpace(patternStr)) {
          patterns.Add(patternStr);
        }
      }
    }
    return patterns.Count == 0
      || await _applyRoutingPatternFilterAsync(topicName, subscriptionName, patterns, cancellationToken);
  }

  private async Task<bool> _applyCorrelationFilterFromMetadataAsync(
    TransportDestination destination,
    string topicName,
    string subscriptionName,
    CancellationToken cancellationToken
  ) {
    // Skip if emulator (filters provisioned by Aspire AppHost)
    if (_isEmulator) {
      return true;
    }

    if (destination.Metadata?.TryGetValue("DestinationFilter", out var destinationFilterElem) != true ||
        destinationFilterElem.ValueKind != JsonValueKind.String) {
      return true;
    }

    var destinationFilter = destinationFilterElem.GetString();
    if (string.IsNullOrWhiteSpace(destinationFilter)) {
      return true;
    }

    if (_adminClient != null) {
      try {
        await ApplyCorrelationFilterAsync(topicName, subscriptionName, destinationFilter, cancellationToken);
      } catch (Exception ex) {
        _logger.LogWarning(
          ex,
          "DestinationFilter '{DestinationFilter}' for {TopicName}/{SubscriptionName}: failed to apply, proceeding without filter",
          destinationFilter,
          topicName,
          subscriptionName
        );
        return false;
      }
    } else if (_logger.IsEnabled(LogLevel.Debug)) {
      _logger.LogDebug(
        "DestinationFilter '{DestinationFilter}' specified for {TopicName}/{SubscriptionName} but administration client is not available",
        destinationFilter,
        topicName,
        subscriptionName
      );
    }
    return true;
  }

  /// <summary>
  /// Applies a CorrelationFilter to a subscription by replacing the default rule.
  /// Filters messages based on the Destination application property.
  /// </summary>
  /// <remarks>
  /// Internal rather than private so its administration-client precondition can be asserted
  /// directly. The only call site already checks for a client before calling, so the guard cannot
  /// be reached through the subscribe path - and it is still worth keeping, because rule
  /// replacement is a management-plane write and a null client here means the transport was
  /// configured without the connection that write needs.
  /// </remarks>
  internal async Task ApplyCorrelationFilterAsync(
    string topicName,
    string subscriptionName,
    string destination,
    CancellationToken cancellationToken
  ) {
    using var activity = WhizbangActivitySource.Hosting.StartActivity("ApplyCorrelationFilter");
    activity?.SetTag("servicebus.topic", topicName);
    activity?.SetTag("servicebus.subscription", subscriptionName);
    activity?.SetTag("servicebus.filter_type", "CorrelationRuleFilter");
    activity?.SetTag("servicebus.destination", destination);

    if (_adminClient == null) {
      throw new InvalidOperationException("Administration client is not available");
    }

    const string defaultRuleName = "$Default";
    const string customRuleName = "DestinationFilter";

    try {
      // Check if subscription exists
      var subscriptionExists = await _adminClient.SubscriptionExistsAsync(topicName, subscriptionName, cancellationToken);
      if (!subscriptionExists) {
        activity?.SetTag("servicebus.subscription_exists", false);
        _logger.LogWarning(
          "Subscription {TopicName}/{SubscriptionName} does not exist. Cannot apply CorrelationFilter.",
          topicName,
          subscriptionName
        );
        return;
      }
      activity?.SetTag("servicebus.subscription_exists", true);

      // Idempotency: an existing DestinationFilter already targeting this destination — with no
      // $Default match-all alongside it — needs no churn. The delete-create gap would briefly
      // leave the subscription without its filter (see _applyRoutingPatternFilterAsync).
      var existingRules = new List<RuleProperties>();
      await foreach (var rule in _adminClient.GetRulesAsync(topicName, subscriptionName, cancellationToken)) {
        existingRules.Add(rule);
      }
      var currentFilter = existingRules.FirstOrDefault(r => r.Name == customRuleName);
      if (currentFilter is not null
          && !existingRules.Any(r => r.Name == defaultRuleName)
          && currentFilter.Filter is CorrelationRuleFilter existingCorrelation
          && existingCorrelation.ApplicationProperties.TryGetValue("Destination", out var existingDestination)
          && Equals(existingDestination, destination)) {
        activity?.SetTag("servicebus.rule_unchanged", true);
        if (_logger.IsEnabled(LogLevel.Debug)) {
          _logger.LogDebug(
            "DestinationFilter already correct on {TopicName}/{SubscriptionName}; skipping re-application",
            topicName,
            subscriptionName);
        }
        return;
      }

      // Remove default rule if it exists
      var deletedRules = 0;
      foreach (var ruleName in existingRules.Where(rule => rule.Name == defaultRuleName || rule.Name == customRuleName).Select(rule => rule.Name)) {
        await _adminClient.DeleteRuleAsync(topicName, subscriptionName, ruleName, cancellationToken);
        deletedRules++;
        if (_logger.IsEnabled(LogLevel.Debug)) {
          var topic = topicName;
          var subscription = subscriptionName;
          _logger.LogDebug(
            "Deleted rule '{RuleName}' from {TopicName}/{SubscriptionName}",
            ruleName,
            topic,
            subscription
          );
        }
      }
      activity?.SetTag("servicebus.rules_deleted", deletedRules);

      // Create new rule with CorrelationFilter on Destination application property
      var ruleOptions = new CreateRuleOptions {
        Name = customRuleName,
        Filter = new CorrelationRuleFilter {
          ApplicationProperties = { ["Destination"] = destination }
        }
      };

      await _adminClient.CreateRuleAsync(topicName, subscriptionName, ruleOptions, cancellationToken);
      activity?.SetTag("servicebus.rule_created", true);

      if (_logger.IsEnabled(LogLevel.Information)) {
        var dest = destination;
        var topic = topicName;
        var subscription = subscriptionName;
        _logger.LogInformation(
          "Applied CorrelationFilter for Destination='{Destination}' to {TopicName}/{SubscriptionName}",
          dest,
          topic,
          subscription
        );
      }
#pragma warning disable S2139 // Intentional log-and-rethrow: infrastructure provisioning errors cross async/DI boundaries where the original exception context may be lost.
    } catch (Exception ex) {
      activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
      _logger.LogError(
        ex,
        "Error applying CorrelationFilter for Destination='{Destination}' to {TopicName}/{SubscriptionName}",
        destination,
        topicName,
        subscriptionName
      );
      throw;
#pragma warning restore S2139
    }
  }

  #region Subscription Name Derivation

  /// <summary>
  /// Derives subscription name from SubscriberName metadata, NOT RoutingKey.
  /// The Core layer sets RoutingKey for routing patterns (e.g., "#" for all messages),
  /// which are invalid for Azure Service Bus subscription names.
  /// </summary>
  /// <param name="destination">The transport destination containing metadata.</param>
  /// <param name="topicName">The topic name being subscribed to.</param>
  /// <returns>A valid Azure Service Bus subscription name.</returns>
  /// <docs>messaging/transports/azure-service-bus#subscription-naming</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/SubscriptionNameDerivationTests.cs</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/SubscriptionNameDerivationTests.cs:DeriveSubscriptionNameWithSubscriberNameMetadataUsesServiceNameAndTopicAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/SubscriptionNameDerivationTests.cs:DeriveSubscriptionNameWithHashWildcardDoesNotUseAsSubscriptionNameAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:SubscribeAsync_SubscriberNameMetadata_DerivesSubscriptionNameAsync</tests>
  private string _deriveSubscriptionName(TransportDestination destination, string topicName) {
    // Try to get SubscriberName from metadata (set by TransportSubscriptionBuilder)
    if (destination.Metadata?.TryGetValue("SubscriberName", out var elem) == true &&
        elem.ValueKind == JsonValueKind.String) {
      var subscriberName = elem.GetString();
      if (!string.IsNullOrWhiteSpace(subscriberName)) {
        var derivedName = ServiceBusSubscriptionNameHelper.GenerateSubscriptionName(subscriberName, topicName);
        if (_logger.IsEnabled(LogLevel.Debug)) {
          _logger.LogDebug(
            "Derived subscription name '{SubscriptionName}' from SubscriberName metadata '{SubscriberName}' for topic '{TopicName}'",
            derivedName,
            subscriberName,
            topicName
          );
        }
        return derivedName;
      }
    }

    // Fallback - use routing key if it's a valid subscription name (no wildcards)
    var routingKey = destination.RoutingKey;
    if (!string.IsNullOrWhiteSpace(routingKey) && !_isWildcardPattern(routingKey)) {
      if (_logger.IsEnabled(LogLevel.Debug)) {
        _logger.LogDebug(
          "Using RoutingKey '{RoutingKey}' as subscription name for topic '{TopicName}'",
          routingKey,
          topicName
        );
      }
      return routingKey;
    }

    // Final fallback - use default subscription name
    if (_logger.IsEnabled(LogLevel.Debug)) {
      _logger.LogDebug(
        "Using default subscription name '{DefaultName}' for topic '{TopicName}' (RoutingKey '{RoutingKey}' is wildcard or empty)",
        _options.DefaultSubscriptionName,
        topicName,
        routingKey ?? "(null)"
      );
    }
    return _options.DefaultSubscriptionName;
  }

  /// <summary>
  /// Determines if a routing key contains wildcard patterns that are invalid for subscription names.
  /// </summary>
  /// <param name="routingKey">The routing key to check.</param>
  /// <returns>True if the routing key contains wildcard characters.</returns>
  private static bool _isWildcardPattern(string routingKey) =>
    routingKey.Contains('#') || routingKey.Contains('*') || routingKey.Contains(',');

  #endregion

  #region Infrastructure Provisioning

  /// <summary>
  /// The subscriptions this transport has provisioned and converged, each with the filter metadata it converged on
  /// (#2826). A re-subscribe of one of them (connection recovery, a reconnect, the receive-liveness watchdog) skips the
  /// management plane: under namespace throttling every management call counts against the same throttle.
  /// </summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<(string TopicName, string SubscriptionName, string Filters), byte> _provisioned = new();

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Subscription {TopicName}/{SubscriptionName} was already provisioned by this instance; skipping the management plane")]
  private static partial void LogProvisioningSkipped(ILogger logger, string topicName, string subscriptionName);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Subscription {TopicName}/{SubscriptionName} was reported missing; it is provisioned again on its next subscribe")]
  private static partial void LogProvisioningForgotten(ILogger logger, string topicName, string subscriptionName);

  /// <summary>
  /// Provisions the subscription and converges its filters, unless this transport already did so for the same filter
  /// metadata (#2826). A convergence that failed and was logged is not remembered, so the next subscribe tries again.
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#auto-provisioning</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusThrottleRecoveryTests.cs:Resubscribe_AfterASuccessfulProvisioning_MakesNoAdminCallsAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusThrottleRecoveryTests.cs:Resubscribe_AfterARuleConvergenceFailed_ConvergesAgainAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusThrottleRecoveryTests.cs:Subscribe_SameEntityWithDifferentFilters_ProvisionsEachAsync</tests>
  private async Task _provisionSubscriptionAsync(
    TransportDestination destination,
    string topicName,
    string subscriptionName,
    CancellationToken cancellationToken) {
    var key = (topicName, subscriptionName, _filterSignature(destination));
    if (_provisioned.ContainsKey(key)) {
      LogProvisioningSkipped(_logger, topicName, subscriptionName);
      return;
    }

    await _ensureInfrastructureExistsAsync(topicName, subscriptionName, cancellationToken);
    if (await _applySubscriptionFiltersAsync(destination, topicName, subscriptionName, cancellationToken)) {
      _provisioned.TryAdd(key, 0);
    }
  }

  private static readonly string[] _filterMetadataKeys =
    ["RoutingPatterns", "DestinationFilter", TransportSubscriptionBuilder.ExcludedEventSubjectsMetadataKey,
      TransportSubscriptionBuilder.BrokerFilteringModeMetadataKey];

  /// <summary>The filter metadata a subscription converges on, as one comparable string.</summary>
  private static string _filterSignature(TransportDestination destination) {
    if (destination.Metadata is not { } metadata) {
      return string.Empty;
    }
    var signature = new StringBuilder();
    foreach (var key in _filterMetadataKeys) {
      signature.Append(metadata.TryGetValue(key, out var value) ? value.GetRawText() : string.Empty).Append('\u001f');
    }
    return signature.ToString();
  }

  /// <summary>
  /// Forgets the provisioning of an entity a processor reports missing, so the reconnect the report starts provisions
  /// it again: a subscription deleted out of band is recreated (#2826). It logs only when it forgot something, so the
  /// report of an entity that was never provisioned here, or was already forgotten, writes nothing (#3118).
  /// </summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:UnavailableEntity_ManyFailedReceives_IsReportedOnceNamingTheEntityAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusThrottleRecoveryTests.cs:Resubscribe_AfterTheEntityWasReportedMissing_ProvisionsItAgainAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusThrottleRecoveryTests.cs:Resubscribe_AfterAnEntityWasReportedMissing_ProvisionsOnlyThatEntityAgainAsync</tests>
  private void _forgetProvisioningOfMissingEntity(Exception error, TransportDestination destination) {
    if (error is not ServiceBusException { Reason: ServiceBusFailureReason.MessagingEntityNotFound }) {
      return;
    }
    var topicName = destination.Address;
    var subscriptionName = _deriveSubscriptionName(destination, topicName);
    var forgotten = 0;
    foreach (var key in _provisioned.Keys.Where(k => k.TopicName == topicName && k.SubscriptionName == subscriptionName)) {
      _provisioned.TryRemove(key, out _);
      forgotten++;
    }
    // Only when something was forgotten: the processor reports the entity missing on every failed receive, so only the
    // first report finds it still remembered (#3118).
    if (forgotten > 0) {
      LogProvisioningForgotten(_logger, topicName, subscriptionName);
    }
  }

  /// <summary>
  /// Ensures topic and subscription exist when AutoProvisionInfrastructure is enabled.
  /// Handles race conditions gracefully by ignoring 409 Conflict errors.
  /// </summary>
  /// <param name="topicName">The topic name.</param>
  /// <param name="subscriptionName">The subscription name.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>messaging/transports/azure-service-bus#auto-provisioning</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceBusInfrastructureProvisionerTests.cs</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:SubscribeAsync_TopicAndSubscriptionMissing_CreatesBothAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:SubscribeAsync_AutoProvisionDisabled_DoesNotTouchAdminPlaneAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:SubscribeAsync_TopicCreate409Race_ContinuesToSubscriptionCreationAsync</tests>
  private async Task _ensureInfrastructureExistsAsync(
    string topicName,
    string subscriptionName,
    CancellationToken cancellationToken) {

    if (_adminClient == null || !_options.AutoProvisionInfrastructure) {
      return;
    }

    // Ensure topic exists
    await _ensureTopicExistsViaAdminAsync(topicName, cancellationToken);

    // Ensure subscription exists (with session auto-migration when EnableSessions is true)
    try {
      var subscriptionExists = await _adminClient.SubscriptionExistsAsync(topicName, subscriptionName, cancellationToken);
      if (subscriptionExists) {
        await _migrateSubscriptionToSessionsIfNeededAsync(topicName, subscriptionName, cancellationToken);
      } else {
        await _createSubscriptionAsync(topicName, subscriptionName, cancellationToken);
      }
    } catch (Azure.RequestFailedException ex) when (ex.Status == 409) {
      // Race condition - subscription created by another instance, safe to ignore
      if (_logger.IsEnabled(LogLevel.Debug)) {
        _logger.LogDebug(ex, "Subscription {TopicName}/{SubscriptionName} already exists (409 conflict)", topicName, subscriptionName);
      }
    }
  }

  /// <summary>
  /// Whether a subscription may be deleted and recreated now (#2712): <c>whizbang.provisioning.recreate</c>, which the
  /// registration wires to the operating state. Allowed when nothing is wired.
  /// </summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:Isolated_DestructiveRecreate_IsDenied_AndLoggedAsync</tests>
  internal Func<bool> RecreateAllowed { get; set; } = static () => true;

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Subscription {TopicName}/{SubscriptionName} does not require sessions and would be deleted and recreated, but "
      + "whizbang.provisioning.recreate is not allowed in the current operating mode; it is left as it is")]
  private static partial void LogRecreateDenied(ILogger logger, string topicName, string subscriptionName);

  /// <summary>
  /// When EnableSessions is true and the existing subscription doesn't require sessions,
  /// delete and recreate it with RequiresSession=true. ASB does not allow toggling
  /// RequiresSession on an existing subscription, hence the delete + recreate dance. No-op
  /// otherwise (sessions disabled OR subscription already requires sessions).
  /// </summary>
  private async Task _migrateSubscriptionToSessionsIfNeededAsync(
      string topicName, string subscriptionName, CancellationToken cancellationToken) {
    if (!_options.EnableSessions) {
      return;
    }
    var properties = await _adminClient!.GetSubscriptionAsync(topicName, subscriptionName, cancellationToken);
    if (properties.RequiresSession) {
      // Session shape is right; reconcile the lock duration (raise-only — see the option docs).
      // LockDuration IS updatable in place, so environments provisioned before the safe
      // default existed self-heal here on their next deploy.
      if (properties.LockDuration < _options.SubscriptionLockDuration) {
        if (_logger.IsEnabled(LogLevel.Information)) {
          _logger.LogInformation(
            "Raising LockDuration on {TopicName}/{SubscriptionName} from {CurrentSeconds}s to {DesiredSeconds}s — " +
            "short session locks lose renewals under concurrency and freeze the receive side",
            topicName, subscriptionName,
            properties.LockDuration.TotalSeconds, _options.SubscriptionLockDuration.TotalSeconds);
        }
        await _adminClient.UpdateSubscriptionLockDurationAsync(
          topicName, subscriptionName, _options.SubscriptionLockDuration, cancellationToken);
      }
      return;
    }
    if (!RecreateAllowed()) {
      LogRecreateDenied(_logger, topicName, subscriptionName);
      return;
    }
    if (_logger.IsEnabled(LogLevel.Information)) {
      _logger.LogInformation(
        "Auto-migrating subscription {TopicName}/{SubscriptionName} to require sessions (FIFO ordering). " +
        "Deleting and recreating because ASB does not allow toggling RequiresSession.",
        topicName, subscriptionName);
    }
    await _adminClient.DeleteSubscriptionAsync(topicName, subscriptionName, cancellationToken);
    await _adminClient.CreateSubscriptionAsync(topicName, subscriptionName, requiresSession: true, _options.MaxDeliveryAttempts, _options.SubscriptionLockDuration, cancellationToken);
  }

  /// <summary>Creates the subscription — honoring EnableSessions for the RequiresSession flag.
  /// Delegates to <see cref="ServiceBusEntityProvisioning"/>, the ONE code path shared with the
  /// manifest-driven DARK provisioning (phase 5) so settings can never drift.</summary>
  private Task _createSubscriptionAsync(
      string topicName, string subscriptionName, CancellationToken cancellationToken) =>
    ServiceBusEntityProvisioning.CreateSubscriptionAsync(
      _adminClient!, _options, topicName, subscriptionName, _logger, cancellationToken);

  /// <summary>
  /// Applies SqlFilter rules for routing pattern matching.
  /// Translates RabbitMQ-style patterns (e.g., "ns.#") to SQL LIKE patterns.
  /// </summary>
  /// <param name="topicName">The topic name.</param>
  /// <param name="subscriptionName">The subscription name.</param>
  /// <param name="routingPatterns">The routing patterns to filter by.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>messaging/transports/azure-service-bus#routing-filters</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/SubscriptionNameDerivationTests.cs</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:SubscribeAsync_RoutingPatterns_AppliesSqlFilterRuleAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:SubscribeAsync_RoutingPatternWithBareWildcard_TranslatesToPercentAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:SubscribeAsync_RoutingPatternRuleCreationFails_ProceedsWithoutFilterAsync</tests>
  private Task<bool> _applyRoutingPatternFilterAsync(
    string topicName,
    string subscriptionName,
    IEnumerable<string> routingPatterns,
    CancellationToken cancellationToken) {

    if (_adminClient == null || !_options.AutoProvisionInfrastructure) {
      return Task.FromResult(true);
    }

    // Delegates to ServiceBusEntityProvisioning — the ONE code path shared with the
    // manifest-driven DARK provisioning (phase 5) so filter shapes can never drift.
    return ServiceBusEntityProvisioning.ApplyRoutingPatternFilterAsync(
      _adminClient, topicName, subscriptionName, routingPatterns, _logger, cancellationToken);
  }

  #endregion

  /// <summary>
  /// Converts a JsonElement to an AMQP-compatible primitive value.
  /// AMQP application properties only support: string, bool, byte, sbyte, short, ushort,
  /// int, uint, long, ulong, float, double, decimal, Guid, DateTimeOffset, TimeSpan, Uri.
  /// </summary>
  private static object? _convertJsonElementToAmqpValue(JsonElement element) {
    return element.ValueKind switch {
      JsonValueKind.String => element.GetString(),
      JsonValueKind.Number when element.TryGetInt64(out var longVal) => longVal,
      // .NET parses a number beyond the double range to infinity and reports success, so a finite
      // result is what proves the double holds the value. Anything else falls through to the
      // original text below rather than going out as a different number (#1184).
      JsonValueKind.Number when element.TryGetDouble(out var doubleVal) && double.IsFinite(doubleVal) => doubleVal,
      JsonValueKind.True => true,
      JsonValueKind.False => false,
      JsonValueKind.Null => null,
      // For arrays and objects, serialize back to JSON string (AMQP doesn't support complex types)
      JsonValueKind.Array or JsonValueKind.Object => element.GetRawText(),
      _ => element.ToString()
    };
  }

  /// <summary>
  /// Ensures a topic exists via the admin client, handling race conditions gracefully.
  /// Shared by both subscribe-path and publish-path auto-provisioning.
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#publish-auto-provisioning</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:PublishAsync_WithAdminClient_EnsuresTopicExistsAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:PublishAsync_WithAdminClient_TopicAlreadyExists_SkipsCreationAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:PublishAsync_WithAdminClient_RaceCondition_HandlesGracefullyAsync</tests>
  private Task _ensureTopicExistsViaAdminAsync(string topicName, CancellationToken cancellationToken) {
    if (_adminClient == null || !_options.AutoProvisionInfrastructure) {
      return Task.CompletedTask;
    }

    // Delegates to ServiceBusEntityProvisioning — the ONE code path shared with the
    // manifest-driven DARK provisioning (phase 5).
    return ServiceBusEntityProvisioning.EnsureTopicExistsAsync(
      _adminClient, topicName, _logger, cancellationToken);
  }

  private async Task<ServiceBusSender> _getOrCreateSenderAsync(
      string topicName, CancellationToken cancellationToken, bool requireExistingEntity = false) {
    if (_senders.TryGetValue(topicName, out var existingSender)) {
      return existingSender;
    }

    await _senderLock.WaitAsync(cancellationToken);
    try {
      // Double-check after acquiring lock
      if (_senders.TryGetValue(topicName, out existingSender)) {
        return existingSender;
      }

      if (requireExistingEntity) {
        // Consumer-provisioned entity (phase 6): NEVER auto-create — verify it exists and
        // fail LOUDLY when it doesn't. The negative answer is deliberately NOT cached so an
        // outbox retry succeeds the moment the handling service provisions the entity. The
        // positive answer is cached implicitly (the sender lands in _senders). Without an
        // admin client the send itself surfaces MessagingEntityNotFound, which the publish
        // path wraps into the same typed failure.
        if (_adminClient is not null
            && !await _adminClient.TopicExistsAsync(topicName, cancellationToken)) {
          throw new UnroutableDestinationException(topicName);
        }
      } else {
        // Ensure topic exists before creating sender (on-demand provisioning)
        // This matches RabbitMQ's idempotent ExchangeDeclareAsync behavior
        await _ensureTopicExistsViaAdminAsync(topicName, cancellationToken);
      }

      var sender = Client.CreateSender(topicName);
      _senders[topicName] = sender;

      if (_logger.IsEnabled(LogLevel.Debug)) {
        _logger.LogDebug("Created sender for topic {TopicName}", topicName);
      }

      return sender;
    } finally {
      _senderLock.Release();
    }
  }

  public async ValueTask DisposeAsync() {
    if (_disposed) {
      return;
    }

    _disposed = true;

    // Clear recovery handler to prevent memory leak
    _recoveryHandler = null;

    // End a throttle pause still waiting, and wait for it, so it never restarts a processor of this transport (#1721)
    await _throttlePauseStop.Source.CancelAsync();
    await Volatile.Read(ref _throttlePause);
    // The same token ends every unavailable-entity retry still waiting (#3118).
    await EntityRetries;
    _throttlePauseStop.Source.Dispose();

    // Stop the receive-liveness loop before tearing anything else down
    if (LivenessWatchdog is not null) {
      await LivenessWatchdog.DisposeAsync();
    }

    // Stop the adaptive acceptor evaluation loop (started lazily on the first governed
    // session subscription; the task field is null when no session subscription ever started).
    Task? acceptorLoopTask;
    lock (_acceptorLock) {
      acceptorLoopTask = _acceptorLoopTask;
    }
    await _acceptorLoopStopSource.CancelAsync();
    if (acceptorLoopTask is not null) {
      await acceptorLoopTask;
    }
    _acceptorLoopStopSource.Dispose();
    _acceptorMetrics?.Untrack(this);

    // Dispose all senders
    foreach (var sender in _senders.Values) {
      await sender.DisposeAsync();
    }
    _senders.Clear();

    // DON'T dispose Client - it's injected and managed by DI container
    _logger.LogInformation("Transport disposed (client managed by DI)");

    _senderLock.Dispose();

    GC.SuppressFinalize(this);
  }
}
