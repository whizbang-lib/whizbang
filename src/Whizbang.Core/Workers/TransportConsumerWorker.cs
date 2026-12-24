// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Attributes;
using Whizbang.Core.AutoPopulate;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Resilience;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.Transports;
using Whizbang.Core.Validation;

#pragma warning disable CA1848 // Use LoggerMessage delegates for performance (not critical for worker startup/shutdown)

namespace Whizbang.Core.Workers;

/// <summary>
/// Generic background service that consumes messages from any ITransport implementation.
/// Subscribes to configured destinations with built-in resilience (retry with exponential backoff).
/// Uses IReceptorInvoker for unified lifecycle receptor invocation (compile-time and runtime).
/// </summary>
/// <remarks>
/// <para>
/// Resilience features:
/// <list type="bullet">
/// <item>Exponential backoff retry for failed subscriptions</item>
/// <item>Per-destination state tracking</item>
/// <item>Connection recovery handling via <see cref="ITransportWithRecovery"/></item>
/// <item>Health monitoring for failed subscriptions</item>
/// </list>
/// </para>
/// </remarks>
/// <docs>messaging/transports/transport-consumer</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerWorkerSecurityContextTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerDropGateTests.cs:BatchHandler_CompositeWireType_NotDroppedByNoConsumerGateAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerUnstorableMessageTests.cs</tests>
public partial class TransportConsumerWorker : BackgroundService, Whizbang.Core.Startup.IStartupReadinessContributor,
  Whizbang.Core.Startup.IStartAbandonedObserver, Whizbang.Core.RunControl.IObeysRunPermit, Whizbang.Core.OperatingMode.IOperatingModeGate {
  /// <summary>
  /// The active body cleanups this worker started and that are still running. Its stop waits for them, so they finish
  /// while the services they resolve are still alive (#1721). Replaces a bag nothing ever added to.
  /// </summary>
  internal DetachedLifecycleWork DetachedWork { get; } = new();

  private readonly ITransport _transport;
  private readonly TransportConsumerOptions _options;
  private readonly SubscriptionResilienceOptions _resilienceOptions;
  private readonly TimeProvider _timeProvider;
  private readonly IServiceScopeFactory _scopeFactory;
  private readonly TransportMetrics? _metrics;
  private readonly ILogger<TransportConsumerWorker> _logger;
  private readonly LogLevel _deadLetterLevel;

  private readonly HashSet<string> _ownedDomains;
  private readonly string? _serviceName;
  private readonly IReceptorRegistryQuery _receptorRegistry;
  private readonly IReceptorRegistry _runtimeReceptorRegistry;
  private readonly IEphemeralModeResolver _ephemeralModeResolver;
  // Once-per-type diagnostic guard for catalog-lookup misses on the receive path (bounded).
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _warnedFlagMisses = new();
  private readonly IEventMarkerResolver _eventMarkerResolver;

  // Signals when SubscribeToAllDestinationsAsync has completed and the consumer
  // is ACTUALLY bound to its transport destinations. Completes regardless of
  // per-subscription success/failure — the health monitor handles retries.
  private readonly TaskCompletionSource _subscriptionsReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>
  /// A task that completes once the worker has finished its initial
  /// subscription pass against every configured destination. Production
  /// callers can <c>await</c> this to know the consumer is operational
  /// (for example, to gate a readiness probe or to delay the first
  /// downstream dispatch until inbound traffic can actually be received).
  /// Tests can await it to eliminate the start-vs-subscribe race that
  /// otherwise drops the first messages on the floor.
  /// </summary>
  /// <remarks>
  /// <para>This signals subscription <em>completion</em>, not health —
  /// failed destinations still resolve this task. Use
  /// <see cref="SubscriptionStatus"/> on individual states for granular
  /// health.</para>
  /// <para>The task completes exactly once per worker lifetime.</para>
  /// </remarks>
  /// <docs>messaging/transports/transport-consumer-readiness</docs>
  public Task SubscriptionsReady => _subscriptionsReadyTcs.Task;

  /// <summary>
  /// Convenience wrapper around <see cref="SubscriptionsReady"/> that respects
  /// a cancellation token. Equivalent to
  /// <c>await SubscriptionsReady.WaitAsync(cancellationToken)</c>.
  /// </summary>
  public Task WaitForSubscriptionsReadyAsync(CancellationToken cancellationToken = default)
    => SubscriptionsReady.WaitAsync(cancellationToken);

  /// <inheritdoc />
  string Whizbang.Core.Startup.IStartupReadinessContributor.ContributorName => "transport-consumer";

  /// <inheritdoc />
  Task Whizbang.Core.Startup.IStartupReadinessContributor.WaitForContributorReadyAsync(CancellationToken cancellationToken)
    => SubscriptionsReady.WaitAsync(cancellationToken);

  /// <summary>
  /// The host stopped before Accept commands, so this worker never started (#1636): <see cref="SubscriptionsReady"/> is
  /// settled as canceled, so a waiter on it observes an outcome rather than hanging on subscriptions that never come.
  /// </summary>
  /// <param name="stoppingToken">The host's stopping token.</param>
  void Whizbang.Core.Startup.IStartAbandonedObserver.OnStartAbandoned(CancellationToken stoppingToken)
    => _subscriptionsReadyTcs.TrySetCanceled(stoppingToken);

  // Lazily-built set of event type names this service handles (has perspectives or receptors for).
  // Built from IEventTypeProvider on first use, immutable after. Used to pre-filter irrelevant inbox events.
  private HashSet<string>? _knownEventTypeNames;

  // #3246: this service's own id once the store named it; a service's id never changes, so a known one is kept.
  private System.Runtime.CompilerServices.StrongBox<Guid>? _knownLocalServiceId;
  private readonly TransportBatchOptions _transportBatchOptions;
  private readonly IWorkChannelWriter _workChannelWriter;
  private readonly Dictionary<TransportDestination, SubscriptionState> _states = [];
  private CancellationTokenSource? _linkedCts;
  // Single source of truth for partition count across this service. Read from
  // ClaimWorkerOptions so all three call sites (this consumer, ClaimWorker, and the
  // startup partition recompute) agree by construction.
  private readonly int _partitionCount;
  // #2958: the receiving instance, whose claimable work an inbox store counts; the claim loop wakes only for that.
  private readonly Guid _instanceId;
  // Control class (topology arc phase 9): non-durable receive is a migration step consulted LIVE
  // off the shared options instance, so a rollback is a configuration edit, not a redeploy.
  private readonly Routing.ControlClassOptions _controlClass;
  private readonly Tags.ControlClassResolver? _controlClassResolver;

  /// <summary>
  /// Initializes a new instance of TransportConsumerWorker.
  /// </summary>
  /// <param name="transport">The transport to consume messages from</param>
  /// <param name="options">Configuration options specifying destinations</param>
  /// <param name="resilienceOptions">Resilience options for subscription retry behavior</param>
  /// <param name="scopeFactory">Service scope factory for creating scoped services</param>
  /// <param name="jsonOptions">JSON serialization options</param>
  /// <param name="orderedProcessor">Ordered stream processor for message ordering</param>
  /// <param name="metrics">Optional transport metrics for instrumentation</param>
  /// <param name="logger">Logger instance</param>
  /// <param name="timeProvider">
  /// The clock the subscription retry and reconnect delays and the health monitor's sweep wait on; the system clock
  /// when omitted.
  /// </param>
  /// <remarks>
  /// <para>
  /// <strong>IReceptorInvoker is scoped:</strong> The receptor invoker is resolved from the per-message scope
  /// rather than being injected as a constructor parameter. This follows industry patterns (MediatR, MassTransit)
  /// where handlers are scoped and resolved from the message processing scope.
  /// </para>
  /// </remarks>
#pragma warning disable S107 // Constructor uses DI injection — many parameters are idiomatic
  public TransportConsumerWorker(
    ITransport transport,
    TransportConsumerOptions options,
    SubscriptionResilienceOptions resilienceOptions,
    IServiceScopeFactory scopeFactory,
    JsonSerializerOptions jsonOptions,
    OrderedStreamProcessor orderedProcessor,
    TransportMetrics? metrics,
    ILogger<TransportConsumerWorker> logger,
    IServiceInstanceProvider serviceInstanceProvider,
    Microsoft.Extensions.Options.IOptions<Routing.RoutingOptions> routingOptions,
    IWorkChannelWriter workChannelWriter,
    Microsoft.Extensions.Options.IOptions<ClaimWorkerOptions> claimWorkerOptions,
    IReceptorRegistryQuery receptorRegistry,
    IReceptorRegistry runtimeReceptorRegistry,
    IEphemeralModeResolver ephemeralModeResolver,
    IEventMarkerResolver eventMarkerResolver,
    // Control class (topology arc phase 9). Both optional: absent ⇒ every message takes the
    // durable path, i.e. pre-phase-9 behavior with no new branch reachable at all.
    Microsoft.Extensions.Options.IOptions<Routing.ControlClassOptions> controlClass,
    TransportBatchOptions? transportBatchOptions = null,
    Tags.ControlClassResolver? controlClassResolver = null,
    TimeProvider? timeProvider = null,
    DeadLetterLoggingOptions? deadLetterLogging = null,
    // #2045: the instance's run permit. A close pauses every subscription and a reopening resumes them; a consumer built
    // without one is under no run control.
    Whizbang.Core.RunControl.WhizbangRunPermit? runPermit = null
  ) {
#pragma warning restore S107
    ArgumentNullException.ThrowIfNull(transport);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(resilienceOptions);
    ArgumentNullException.ThrowIfNull(scopeFactory);
    ArgumentNullException.ThrowIfNull(jsonOptions);
    ArgumentNullException.ThrowIfNull(orderedProcessor);
    ArgumentNullException.ThrowIfNull(logger);

    _transport = transport;
    _deadLetterLevel = DeadLetterLog.LevelFrom(deadLetterLogging);
    _options = options;
    _resilienceOptions = resilienceOptions;
    _timeProvider = timeProvider ?? TimeProvider.System;
    _scopeFactory = scopeFactory;
    _metrics = metrics;
    _logger = logger;
    _ownedDomains = routingOptions.Value.OwnedDomains.ToHashSet(StringComparer.OrdinalIgnoreCase);
    // An unknown identity is not a service name. The three gates below (self-echo, foreign
    // target, hop attribution) all treat a null name as "this service cannot know who it is" and
    // fail open. Passing "Unknown" through as if it were a real name would make every targeted
    // message look foreign and be discarded, turning fail-open into fail-closed for exactly the
    // hosts that cannot defend themselves against it.
    var resolvedServiceName = serviceInstanceProvider.ServiceName;
    _serviceName = string.Equals(
        resolvedServiceName, ServiceInstanceInfo.Unknown.ServiceName, StringComparison.Ordinal)
      ? null
      : resolvedServiceName;
    _receptorRegistry = receptorRegistry;
    _ephemeralModeResolver = ephemeralModeResolver;
    _eventMarkerResolver = eventMarkerResolver;
    _runtimeReceptorRegistry = runtimeReceptorRegistry;
    _transportBatchOptions = transportBatchOptions ?? new TransportBatchOptions();
    _workChannelWriter = workChannelWriter;
    _partitionCount = claimWorkerOptions.Value.PartitionCount;
    _instanceId = serviceInstanceProvider.InstanceId;
    _controlClass = controlClass.Value;
    _controlClassResolver = controlClassResolver;

    // Initialize state for each destination
    foreach (var destination in _options.Destinations) {
      _states[destination] = new SubscriptionState(destination) { StatusChanged = _raiseSubscriptionStatusChanged };
    }

    // Register recovery handler if transport supports it
    if (_transport is ITransportWithRecovery recoveryTransport) {
      recoveryTransport.SetRecoveryHandler(_onConnectionRecoveredAsync);
    }

    RunPermit = runPermit ?? new Whizbang.Core.RunControl.WhizbangRunPermit();
    _obedience = RunPermit.Obey((_, _) => _obeyRunPermitAsync());
  }

  /// <summary>
  /// The operating state this consumer obeys (#2712): it neither provisions nor subscribes until
  /// whizbang.messaging.consume is allowed, and pauses its subscriptions while it is held. The registration sets it; a
  /// consumer built without one is under no operating state.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerProvisioningTests.cs:Consumer_UnderHold_NeitherProvisionsNorSubscribes_FakeTransportSeesZeroCallsAsync</tests>
  public Whizbang.Core.OperatingMode.IOperatingState? OperatingState { get; init; }

  /// <summary>
  /// Whether this consumer may receive now: the run permit is open and the operating state allows consuming (#2045,
  /// #2712). One answer for both, so a pause and a held capability close the same gate.
  /// </summary>
  private bool _mayReceive =>
    RunPermit.IsRunning && (OperatingState?.Can(Whizbang.Core.OperatingMode.OperatingCapabilities.MESSAGING_CONSUME) ?? true);

  /// <inheritdoc />
  /// <remarks>A transition of the operating state brings every subscription in line, as a run-permit change does.</remarks>
  public Task ApplyAsync(Whizbang.Core.OperatingMode.OperatingStateSnapshot state, CancellationToken cancellationToken) =>
    _obeyRunPermitAsync();

  /// <summary>The run permit this consumer obeys (#2045): nothing is received while it is closed.</summary>
  public Whizbang.Core.RunControl.WhizbangRunPermit RunPermit { get; }

  private readonly IDisposable _obedience;
  private readonly SemaphoreSlim _permitGate = new(1, 1);

  /// <summary>
  /// Brings every subscription in line with the run permit (#2045): paused while it is closed, receiving while it is
  /// open. Level-triggered and serialized, so a change that lands while the consumer is subscribing is applied once the
  /// subscriptions exist.
  /// </summary>
  private async Task _obeyRunPermitAsync() {
    await _permitGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
    try {
      if (_mayReceive) {
        await ResumeAllSubscriptionsAsync().ConfigureAwait(false);
      } else {
        await PauseAllSubscriptionsAsync().ConfigureAwait(false);
      }
    } finally {
      _permitGate.Release();
    }
  }

  private async Task _pauseEstablishedAsync(ISubscription subscription, string address) {
    try {
      await subscription.PauseAsync().ConfigureAwait(false);
    } catch (Exception ex) {
      LogPauseUnderClosedPermitFailed(_logger, ex, address);
    }
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Transport consumer: waiting for whizbang.messaging.consume before provisioning or subscribing (operating mode {Mode})")]
  private static partial void LogWaitingForConsume(ILogger logger, string mode);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Transport consumer: whizbang.provisioning is not allowed in operating mode {Mode}; nothing is provisioned, and "
      + "the consumer subscribes to the entities that exist")]
  private static partial void LogProvisioningNotAllowed(ILogger logger, string mode);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "A subscription to {Address} established while the run permit is closed could not be paused; it receives until "
      + "the permit reopens or the instance stops")]
  private static partial void LogPauseUnderClosedPermitFailed(ILogger logger, Exception exception, string address);

  /// <inheritdoc />
  public override void Dispose() {
    _obedience.Dispose();
    _permitGate.Dispose();
    base.Dispose();
    GC.SuppressFinalize(this);
  }

  /// <summary>The level this worker logs a dead-lettered message's record at (#1901).</summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DeadLetterLoggingWiringTests.cs:AddTransportConsumer_ConfiguredWarning_TheConsumerLogsDeadLettersAtWarningAsync</tests>
  internal LogLevel DeadLetterLevel => _deadLetterLevel;

  /// <summary>
  /// Gets the current subscription states for health monitoring.
  /// </summary>
  public IReadOnlyDictionary<TransportDestination, SubscriptionState> SubscriptionStates => _states;

  /// <summary>
  /// Raised each time a destination's subscription status changes value: <see cref="SubscriptionStatus.Pending"/>
  /// to <see cref="SubscriptionStatus.Healthy"/> on a successful subscribe, to <see cref="SubscriptionStatus.Recovering"/>
  /// on a failed attempt or a disconnect, to <see cref="SubscriptionStatus.Failed"/> when retries are exhausted, and
  /// back to <see cref="SubscriptionStatus.Pending"/> when the health monitor or a connection recovery retries it.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Use it to monitor subscriptions as they change (alerting, metrics, a readiness gate per destination), or to wait
  /// on the exact transition a test asserts. <see cref="SubscriptionsReady"/> says the initial subscription pass is
  /// over; this says what each destination's status became, including every later change.
  /// </para>
  /// <para>
  /// The event is raised synchronously on the thread that changed the status, after the status and the fields that
  /// accompany it (<see cref="SubscriptionState.LastError"/>, <see cref="SubscriptionState.AttemptCount"/>,
  /// <see cref="SubscriptionState.Subscription"/>) are recorded, so a handler that reads
  /// <see cref="SubscriptionStatusChangedEventArgs.State"/> sees them. Writing a status a state already has raises
  /// nothing. Keep handlers short and hand longer work off: the subscribe and retry path waits for them.
  /// </para>
  /// <para>
  /// A handler that throws is logged as a warning naming the destination and the status, and neither the
  /// subscription nor the other handlers are affected. With no handler attached the cost is one null check per
  /// status change.
  /// </para>
  /// </remarks>
  /// <docs>messaging/transports/transport-consumer#subscription-status-changes</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerSubscriptionStatusChangedTests.cs:SubscriptionStatusChanged_EveryDestinationSubscribes_RaisedPendingToHealthyAfterTheStateIsRecordedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerSubscriptionStatusChangedTests.cs:SubscriptionStatusChanged_SubscribeKeepsFailing_RaisedRecoveringThenFailedWithTheErrorRecordedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerSubscriptionStatusChangedTests.cs:SubscriptionStatusChanged_HandlerThrows_IsLoggedAndLaterHandlersAndTheSubscriptionAreUnaffectedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerSubscriptionStatusChangedTests.cs:SubscriptionStatusChanged_NoHandlerAttached_StatusStillChangesAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerSubscriptionStatusChangedTests.cs:SubscriptionStatusChanged_HandlerDetached_NoLongerRaisedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerSubscriptionStatusChangedTests.cs:SubscriptionStatusChanged_SubscriptionDisconnects_RaisedRecoveringWithTheDisconnectErrorThenHealthyAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerSubscriptionStatusChangedTests.cs:SubscriptionStatusChanged_ConnectionRecovered_RaisedPendingWithTheAttemptsKeptThenHealthyAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerSubscriptionStatusChangedTests.cs:SubscriptionStatusChanged_HealthMonitorRetriesAFailedSubscription_RaisedPendingWithAResetCounterThenHealthyAsync</tests>
  public event EventHandler<SubscriptionStatusChangedEventArgs>? SubscriptionStatusChanged;

  /// <summary>
  /// Turns one state's status change into <see cref="SubscriptionStatusChanged"/>, each handler isolated so a throwing
  /// one is logged and cannot reach the subscribe and retry path that changed the status.
  /// </summary>
  private void _raiseSubscriptionStatusChanged(SubscriptionState state, SubscriptionStatus previousStatus, SubscriptionStatus status) {
    // #2045: a subscription (re)established while the run permit is closed (a reconnect, a recovery, the health monitor)
    // is paused at once, so nothing is received until the permit reopens.
    if (status == SubscriptionStatus.Healthy && !_mayReceive && state.Subscription is { } established) {
      _ = _pauseEstablishedAsync(established, state.Destination.Address);
    }
    var handlers = SubscriptionStatusChanged;
    if (handlers is null) {
      return;
    }
    var args = new SubscriptionStatusChangedEventArgs(state, previousStatus, status);
    foreach (var handler in Delegate.EnumerateInvocationList(handlers)) {
      try {
        handler(this, args);
      } catch (Exception ex) {
        LogSubscriptionStatusHandlerFailed(_logger, ex, state.Destination.Address, args.Status);
      }
    }
  }

  /// <summary>
  /// Executes the worker, creating subscriptions for all configured destinations.
  /// </summary>
  /// <param name="stoppingToken">Token to signal shutdown</param>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Startup, per destination, checks readiness, provisions the owned domains, applies the manifest and subscribes, with an explicit level check in front of each diagnostic so a disabled level costs nothing.")]
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    // Subscribing lets the broker deliver, and delivery lands in the inbox tables the migration
    // creates: the host starts this worker at Accept commands (#1636), after migrations complete.

    // Receive-path flag-derivation wiring diagnostic: a missing resolver or a host-only index count
    // means every flag-bearing event received over the transport silently loses its flags — surface
    // the wiring state once at startup so a broken chain is visible in service logs, not just in data.
    if (_logger.IsEnabled(LogLevel.Information)) {
      _logger.LogInformation(
        "Receive-path flag derivation: indexedTypeNames={IndexedTypeNames}",
        EventMarkerResolver.IndexedCountOf(_eventMarkerResolver));
    }
    if (_logger.IsEnabled(LogLevel.Information)) {
      var destinationCount = _options.Destinations.Count;
      _logger.LogInformation("TransportConsumerWorker starting with {DestinationCount} destinations", destinationCount);
    }

    // Log all destinations we're going to subscribe to
    // S3267: Loop has side effects (logging/state mutation) — LINQ not appropriate
#pragma warning disable S3267
    foreach (var destination in _options.Destinations) {
      if (_logger.IsEnabled(LogLevel.Debug)) {
        var address = destination.Address;
        var routingKey = destination.RoutingKey ?? "#";
        _logger.LogDebug(
          "  → Destination: {Address} (routing key: {RoutingKey})",
          address,
          routingKey
        );
      }
    }
#pragma warning restore S3267

    _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

    // #2712: nothing is provisioned or subscribed before the operating state allows consuming. A consumer that subscribed
    // and then paused would receive in between, and on a shared broker a receive takes a message from someone else.
    if (OperatingState is { } operatingState) {
      LogWaitingForConsume(_logger, operatingState.Mode);
      _ = await operatingState.WhenAllowedAsync(Whizbang.Core.OperatingMode.OperatingCapabilities.MESSAGING_CONSUME, stoppingToken);
    }

    try {
      // Wait for transport readiness if readiness check is configured
      using (var scope = _scopeFactory.CreateScope()) {
        var readinessCheck = scope.ServiceProvider.GetService<ITransportReadinessCheck>();
        if (readinessCheck != null) {
          _logger.LogDebug("Waiting for transport readiness");
          var isReady = await readinessCheck.IsReadyAsync(stoppingToken);
          if (!isReady) {
            _logger.LogWarning("Transport readiness check returned false");
            // No subscriptions will be issued — release readiness waiters so
            // they don't hang forever.
            _subscriptionsReadyTcs.TrySetResult();
            return;
          }
          _logger.LogDebug("Transport is ready");
        }

        // Provision infrastructure for owned domains before creating subscriptions
        var provisioner = scope.ServiceProvider.GetService<IInfrastructureProvisioner>();
        var routingOptions = scope.ServiceProvider.GetOptionsValue<RoutingOptions>();
        // #2712: provisioning is a capability of its own (denied in ReadOnly): without it the consumer subscribes to what exists.
        if (provisioner != null && !(OperatingState?.Can(Whizbang.Core.OperatingMode.OperatingCapabilities.PROVISIONING) ?? true)) {
          LogProvisioningNotAllowed(_logger, OperatingState.Mode);
          provisioner = null;
        }
        if (provisioner != null && routingOptions?.OwnedDomains.Count > 0) {
          if (_logger.IsEnabled(LogLevel.Debug)) {
            var ownedDomainsCount = routingOptions.OwnedDomains.Count;
            _logger.LogDebug(
              "Provisioning infrastructure for {Count} owned domains",
              ownedDomainsCount);
          }

          await provisioner.ProvisionOwnedDomainsAsync(routingOptions.OwnedDomains, stoppingToken);

          _logger.LogDebug("Infrastructure provisioning completed");
        }

        // Manifest-driven DARK provisioning (topology arc phase 5): when a TopologyManifest is
        // resolvable, create every entity it names — publish destinations AND subscription
        // entities — before subscribing, so new entities (per-namespace command inboxes) exist
        // and sit idle until publishers flip to them. No manifest ⇒ no change for existing
        // consumers; the default provisioner implementation is a no-op.
        if (provisioner != null) {
          var manifest = scope.ServiceProvider.GetService<TopologyManifest>();
          if (manifest != null) {
            if (_logger.IsEnabled(LogLevel.Debug)) {
              _logger.LogDebug(
                "Provisioning topology manifest for '{ServiceName}' ({PublishCount} publish destinations, {SubscriptionCount} subscriptions)",
                manifest.ServiceName,
                manifest.PublishDestinations.Count,
                manifest.Subscriptions.Count);
            }

            await provisioner.ProvisionManifestAsync(manifest, stoppingToken);

            _logger.LogDebug("Topology manifest provisioning completed");
          }
        }
      }

      // Subscribe to all destinations with retry
      await _subscribeToAllDestinationsAsync(stoppingToken);

      // Signal subscription readiness — public SubscriptionsReady consumers
      // (production readiness probes, tests) unblock at this point. Health
      // status (vs subscription completion) is reported separately via the
      // per-destination SubscriptionStatus.
      _subscriptionsReadyTcs.TrySetResult();
    } catch (Exception ex) {
      // Startup failed — surface the exception to readiness waiters so they
      // observe the failure instead of hanging forever waiting for a signal
      // that will never come.
      _subscriptionsReadyTcs.TrySetException(ex);
      throw;
    }

    if (_logger.IsEnabled(LogLevel.Information)) {
      var healthyCount = _states.Values.Count(s => s.Status == SubscriptionStatus.Healthy);
      var failedCount = _states.Values.Count(s => s.Status == SubscriptionStatus.Failed);

      _logger.LogInformation(
        "TransportConsumerWorker started with {HealthyCount} healthy, {FailedCount} failed subscriptions",
        healthyCount,
        failedCount
      );
    }

    // Start health monitor in background
    _ = _monitorSubscriptionHealthAsync(_linkedCts.Token);

    // Keep running until cancellation is requested
    try {
      await Task.Delay(Timeout.Infinite, stoppingToken);
    } catch (OperationCanceledException ex) {
      _logger.LogInformation(ex, "TransportConsumerWorker cancellation requested");
    }
  }

  /// <summary>
  /// Subscribes to all destinations with retry logic.
  /// </summary>
  private Task _subscribeToAllDestinationsAsync(CancellationToken cancellationToken) =>
    _subscribeToAllDestinationsAsync(_states.Values, cancellationToken);

  /// <summary>
  /// Subscribes to the destinations of <paramref name="states"/> with retry logic.
  /// </summary>
  private async Task _subscribeToAllDestinationsAsync(IEnumerable<SubscriptionState> states, CancellationToken cancellationToken) {
    var tasks = states.Select(state =>
      _subscribeWithRetryAsync(state, cancellationToken)
    );

    if (_resilienceOptions.AllowPartialSubscriptions) {
      // Allow partial failures - wait for all tasks
      await Task.WhenAll(tasks);
    } else {
      // All must succeed - throw on first failure
      foreach (var task in tasks) {
        await task;
        var completedState = _states.Values.FirstOrDefault(s => s.Status == SubscriptionStatus.Failed);
        if (completedState != null) {
          throw new InvalidOperationException(
            $"Subscription to {completedState.Destination.Address} failed and AllowPartialSubscriptions=false"
          );
        }
      }
    }
  }

  /// <summary>
  /// Subscribes to a single destination with retry logic.
  /// </summary>
  private async Task _subscribeWithRetryAsync(SubscriptionState state, CancellationToken cancellationToken) {
    if (_logger.IsEnabled(LogLevel.Debug)) {
      var address = state.Destination.Address;
      var routingKey = state.Destination.RoutingKey;
      _logger.LogDebug(
        "Creating subscription for destination: {Address}, routing key: {RoutingKey}",
        address,
        routingKey
      );
    }

    await SubscriptionRetryHelper.SubscribeWithRetryAsync(
      _transport,
      state.Destination,
      async (batch, ct) => await _handleBatchWithoutKillingTheHostAsync(batch, state.Destination, ct, cancellationToken),
      _transportBatchOptions,
      state,
      _resilienceOptions,
      _logger,
      _timeProvider,
      cancellationToken
    );
  }

  private const string RECOVERY_SUPPRESSED_IN_FLIGHT = "in_flight";
  private const string RECOVERY_SUPPRESSED_COOLDOWN = "cooldown";

  private readonly Lock _recoveryGate = new();
  private bool _recoveryInFlight;
  private DateTimeOffset? _lastRecoveryEnded;

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Connection recovery skipped ({Reason}): one is running or finished less than {CooldownSeconds}s ago, and it re-established every subscription")]
  private static partial void LogConnectionRecoverySuppressed(ILogger logger, string reason, double cooldownSeconds);

  /// <summary>
  /// Handles connection recovery by replacing every live subscription (#2826).
  /// </summary>
  /// <remarks>
  /// <para>
  /// A transport asks for it on every connection-level error, and a broker in trouble raises one on every processor, so
  /// recovery is single-flight with a cooldown: a request while one runs, or within
  /// <see cref="SubscriptionResilienceOptions.ConnectionRecoveryCooldown"/> after the last one finished, is skipped,
  /// logged and counted. Rebuilding every subscription again would only add load to the broker.
  /// </para>
  /// <para>
  /// A destination holding a live subscription is replaced, and one whose subscribe failed for good is tried again. One
  /// without a subscription that has not failed is being subscribed by its own retry, whose backoff a second subscribe
  /// loop would bypass, so it is left alone. Recovery keeps each subscription's retry attempts.
  /// </para>
  /// </remarks>
  /// <docs>messaging/transports/transport-consumer#subscription-resilience</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerRecoveryStormTests.cs</tests>
  private async Task _onConnectionRecoveredAsync(CancellationToken cancellationToken) {
    if (_tryBeginRecovery() is { } suppressed) {
      LogConnectionRecoverySuppressed(_logger, suppressed, _resilienceOptions.ConnectionRecoveryCooldown.TotalSeconds);
      _metrics?.ConnectionRecoveriesSuppressed.Add(1, new KeyValuePair<string, object?>("reason", suppressed));
      return;
    }

    try {
      _metrics?.ConnectionRecoveries.Add(1);
      _logger.LogInformation("Connection recovered, re-establishing subscriptions...");

      // The status is written last, so an observer of the change to Pending reads the subscription already released.
      List<SubscriptionState> replaced = [];
      foreach (var state in _states.Values) {
        // Taken atomically, so a reconnect racing this recovery for the same subscription cannot dispose it again (#1839).
        if (state.ReleaseSubscription() is { } subscription) {
          subscription.Dispose();
        } else if (state.Status != SubscriptionStatus.Failed) {
          // Being subscribed by its own retry: a second subscribe loop would bypass that loop's backoff.
          continue;
        }
        state.Status = SubscriptionStatus.Pending;
        replaced.Add(state);
      }

      await _subscribeToAllDestinationsAsync(replaced, cancellationToken);

      _logger.LogInformation("Subscription re-establishment completed");
    } finally {
      lock (_recoveryGate) {
        _recoveryInFlight = false;
        _lastRecoveryEnded = _timeProvider.GetUtcNow();
      }
    }
  }

  /// <summary>Claims the single recovery, or names why it is skipped.</summary>
  private string? _tryBeginRecovery() {
    lock (_recoveryGate) {
      if (_recoveryInFlight) {
        return RECOVERY_SUPPRESSED_IN_FLIGHT;
      }
      if (_lastRecoveryEnded is { } ended
          && _timeProvider.GetUtcNow() - ended < _resilienceOptions.ConnectionRecoveryCooldown) {
        return RECOVERY_SUPPRESSED_COOLDOWN;
      }
      _recoveryInFlight = true;
      return null;
    }
  }

  /// <summary>
  /// Background task that monitors subscription health and attempts recovery.
  /// </summary>
  private async Task _monitorSubscriptionHealthAsync(CancellationToken cancellationToken) {
    while (!cancellationToken.IsCancellationRequested) {
      try {
        await Task.Delay(_resilienceOptions.HealthCheckInterval, _timeProvider, cancellationToken);

        var failedStates = _states.Values
          .Where(s => s.Status == SubscriptionStatus.Failed)
          .ToList();

        if (failedStates.Count > 0) {
          if (_logger.IsEnabled(LogLevel.Information)) {
            var count = failedStates.Count;
            _logger.LogInformation(
              "Health monitor: attempting to recover {Count} failed subscriptions",
              count
            );
          }

          foreach (var state in failedStates) {
            // Reset and retry in background. The status is written last, so an observer of the
            // change to Pending reads the reset counter.
            state.ResetAttempts();
            state.Status = SubscriptionStatus.Pending;
            _ = _subscribeWithRetryAsync(state, cancellationToken);
          }
        }
      } catch (OperationCanceledException) {
        break;
      } catch (Exception ex) {
        _logger.LogError(ex, "Error in subscription health monitor");
      }
    }
  }

  /// <summary>
  /// Handles a received message using the inbox/work-coordinator pattern.
  /// Messages are stored in the inbox via store_inbox_messages for atomic deduplication.
  /// Perspectives are processed asynchronously by PerspectiveWorker.
  /// </summary>
  /// <summary>
  /// Batch handler: ONE scope, serialize all N, ONE store_inbox_messages call, return → transport ACKs.
  /// Processing (Process, PostInbox, completion) is deferred: ClaimWorker leases the stored rows'
  /// streams, InboxDrainWorker fetches them, and InboxDispatchWorker processes them.
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#batch-handler</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerBulkInsertInvariantTests.cs:BatchOf100SubscribedMessages_StoredViaSingleBulkInsertAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerBulkInsertInvariantTests.cs:MixedBatch_DroppedTypesFilteredBeforeBulkInsertAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerBulkInsertInvariantTests.cs:BatchProcessing_CreatesExactlyOneScopePerBatchAsync</tests>
  /// <summary>
  /// Runs the batch handler so that a failed batch costs one batch, never the process, and is
  /// reported to the transport as failed (<see cref="TransportBatchFailedException"/>) so it is
  /// abandoned for redelivery rather than completed (#921).
  /// </summary>
  /// <remarks>
  /// Delegates to <see cref="TransportBatchGuard"/> so the containment behavior is testable on its
  /// own — the guard is the part that must be proven, and proving it should not require standing up
  /// a whole worker with a transport and a database behind it.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerBatchFailureTests.cs</tests>
  private Task _handleBatchWithoutKillingTheHostAsync(
      IReadOnlyList<TransportMessage> messages,
      TransportDestination destination,
      CancellationToken batchToken,
      CancellationToken hostStoppingToken)
    => TransportBatchGuard.RunAsync(
         ct => _handleMessageBatchAsync(messages, destination, ct),
         messages.Count, _logger, batchToken, hostStoppingToken);

  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "One received batch decides per message whether it is a control-class non-durable receive, whether it maps to an inbox row, and whether it carries a cleanup claim, then runs poison detection over what survived and releases the claims. The per-message decisions determine what the batch-level steps operate on.")]
  private async Task _handleMessageBatchAsync(
      IReadOnlyList<TransportMessage> messages, TransportDestination destination, CancellationToken cancellationToken) {
    if (messages.Count == 0) {
      return;
    }

    if (_logger.IsEnabled(LogLevel.Information)) {
      _logger.LogInformation("Processing batch of {BatchCount} messages from transport", messages.Count);
    }

    await using var scope = _scopeFactory.CreateAsyncScope();
    var workCoordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();

    // Ensure event type set is built before echo check (lazy, one-time init).
    _ensureKnownEventTypesInitialized(scope.ServiceProvider);
    // The shared discard policy the worker pipeline registers; absent, the receive gate keeps the registry-only decision.
    var discardPolicy = scope.ServiceProvider.GetService<IMessageDiscardPolicy>();

    // Collect inbox messages for one direct INSERT (store_inbox_messages)
    var inboxMessages = new List<InboxMessage>(messages.Count);
    // Active-cleanup claims accumulated by the rehydrator; fired post-commit
    // so a failed inbox INSERT doesn't leave bodies stranded in the store.
    List<Whizbang.Core.Offloads.MessageBodyClaim>? pendingCleanupClaims = null;
    // Messages that could neither become an inbox row nor be given dead-letter custody (#915). The
    // batch fails once the rest are stored, so none of them is ever reported to the transport as handled.
    List<Guid>? uncustodied = null;
    foreach (var msg in messages) {
      // #1720: every message is stored, and a skip is decided with the row, never instead of it. A message whose inner
      // type has no consumer on this service (no inbox handler, lifecycle receptor, perspective or runtime receptor)
      // used to be dropped here, before serialization, with no row anywhere; it is now stored already settled, naming
      // the reason (InboxMessage.DiscardedOnReceive), so the skip is durable and inspectable and the row is never
      // claimed, copied or dispatched. The gate consults BOTH the compile-time IReceptorRegistryQuery AND the runtime
      // IReceptorRegistry, so a runtime receptor (integration-test waits, dynamic registrations) keeps the message.
      // EXEMPTION, body-offload (claim-check): an offloaded message's wire type is the internal
      // MessageEnvelope<BodyClaimEnvelopePayload>, which NO service registers a consumer for; its real type is restored
      // by BodyClaimRehydrator in _tryBuildInboxMessageFromTransportAsync below.
      // EXEMPTION, composites: a composite is wire-only, so NO service consumes the composite type itself; its
      // consumers are registered for the INNER events, addressable once the dispatch seam fans it out. See
      // CompositeInboxFanout.IsCompositeWireType.
      // EXEMPTION, absorbed namespaces (#1776): an event in RoutingOptions.AbsorbedNamespaces is kept with no local
      // consumer, so the claim copies it into the event store for a perspective added later to rebuild from. The shared
      // discard policy owns that decision; ReceiveConsumerGate asks it, for this worker and ServiceBusConsumerWorker alike.
      string? discardedOnReceive = null;
      var unconsumed = ReceiveConsumerGate.UnconsumedMessageType(
        msg.EnvelopeType, _receptorRegistry, _runtimeReceptorRegistry, _eventMarkerResolver, discardPolicy) is not null;
      // #2091: framework control or minted traffic this service cannot use (addressed elsewhere, or consumed by
      // nothing here) is discarded on receipt: no row, no comparison, no fan-out, and so never a retry.
      if (ReceiveConsumerGate.FrameworkDiscardOnReceipt(msg.EnvelopeType, msg.Envelope.Target, _serviceName, unconsumed)
          is { } frameworkDiscard) {
        var discardedType = TypeNameFormatter.GetSimpleName(msg.EnvelopeType!);
        _countDiscard(frameworkDiscard, discardedType);
        LogFrameworkMessageDiscardedOnReceipt(_logger, discardedType, frameworkDiscard, msg.Envelope.Target);
        continue;
      }
      if (unconsumed) {
        discardedOnReceive = InboxReceiveDiscard.NO_LOCAL_CONSUMER;
        _countDiscard(discardedOnReceive, TypeNameFormatter.GetSimpleName(msg.EnvelopeType!));
      }

      // CONTROL CLASS — non-durable receive (topology arc phase 9): receive → compare → discard.
      // A supersedable control signal is re-derived on the next cadence, so a stored copy is
      // worthless when read AND not inert: the durable inbox feeds retry and recovery, so a burst
      // of control failures becomes a backlog every subsequent boot replays. This is the
      // receive-boundary extension of the rule DeadLetterDropPolicy already applies at the
      // dead-letter boundary. The comparison is not skipped — it MOVES here, at the same
      // lifecycle stage the durable path fires it at, so control receptors are unchanged.
      if (discardedOnReceive is null
          && _controlClass.NonDurableReceive
          && _controlClassResolver is not null
          && !string.IsNullOrWhiteSpace(msg.EnvelopeType)
          && _controlClassResolver.IsControlClass(EnvelopeTypeNameHelper.ExtractInnerTypeName(msg.EnvelopeType))) {
        await _compareAndDiscardControlMessageAsync(msg, scope.ServiceProvider, cancellationToken);
        continue;
      }

      var (inboxMessage, cleanupClaim, unstorable) = await _tryBuildInboxMessageFromTransportAsync(
        msg, discardedOnReceive, scope.ServiceProvider, cancellationToken);
      if (unstorable is not null
          && !await _giveDeadLetterCustodyAsync(workCoordinator, unstorable, destination, cancellationToken)) {
        uncustodied ??= [];
        uncustodied.Add(unstorable.MessageId);
      }
      if (inboxMessage is not null) {
        // Composites are stored as ordinary inbox rows — fan-out moved to the dispatch seam
        // (InboxDispatchWorker, inside the durable retry/DLQ envelope), per Phase A of
        // plans/composite-events-turnkey.md. The transport edge no longer expands them; doing so
        // here orphaned the composite from durability/retry. The composite row is wire-only — it is
        // never event-stored (IsEvent == false); the dispatch worker recognizes the typed
        // ICompositeEvent payload and fans it out into per-inner-event inbox rows.
        inboxMessages.Add(inboxMessage);
        if (cleanupClaim is not null) {
          pendingCleanupClaims ??= [];
          pendingCleanupClaims.Add(cleanupClaim);
        }
      }
    }

    _filterInboxMessagesByKnownEventTypes(inboxMessages, discardPolicy);
    if (inboxMessages.Count > 0) {
      var refused = await _storeInboxBatchAsync(
        inboxMessages, pendingCleanupClaims, scope.ServiceProvider, workCoordinator, cancellationToken);
      // #2871: a message the store refused is given dead-letter custody, as an unstorable one is, so the rest of the
      // delivery is not sent back to the transport for it.
      foreach (var refusal in refused) {
        if (!await _giveDeadLetterCustodyAsync(workCoordinator, _unstorable(refusal), destination, cancellationToken)) {
          uncustodied ??= [];
          uncustodied.Add(refusal.Message.MessageId);
        }
      }
    }

    if (uncustodied is not null) {
      // Thrown only AFTER the storable messages are committed, so their redelivery is a duplicate the
      // inbox absorbs. What the transport does with a failed batch is its own settlement decision.
      throw new InvalidOperationException(
        $"{uncustodied.Count} message(s) could neither be stored in the inbox nor given dead-letter custody "
        + $"({string.Join(", ", uncustodied)}); failing the batch rather than reporting them handled.");
    }
    // Handler returns → transport ACKs all N messages → next batch starts collecting
  }

  /// <summary>
  /// Stores the batch's inbox rows in one insert, quarantines poison redeliveries, wakes the claim loop when the store
  /// made work this instance could claim (#2958) and fires any active body-offload cleanup once the insert has committed.
  /// </summary>
  /// <returns>
  /// The messages the store refused because of what they hold (#2871), found only after the one insert failed; the
  /// rest of the batch is stored. Empty when the insert stored the batch, which is the only path a healthy delivery takes.
  /// </returns>
  private async Task<IReadOnlyList<RefusedInboxMessage>> _storeInboxBatchAsync(
      List<InboxMessage> inboxMessages,
      List<Whizbang.Core.Offloads.MessageBodyClaim>? pendingCleanupClaims,
      IServiceProvider scopedProvider,
      IWorkCoordinator workCoordinator,
      CancellationToken cancellationToken) {

    // Direct INSERT into wh_inbox via store_inbox_messages; nothing else runs in the call.
    // Event storage + perspective creation happen when ClaimWorker's claim_work claims the
    // rows (its _emit_event_store_chain_for_inbox step).
    // PartitionCount is sourced from ClaimWorkerOptions, the single source of truth across
    // this service's TransportConsumerWorker, ClaimWorker, and startup partition recompute,
    // preventing the partition mismatch wedge.
    //
    // Topology arc phase 8.5 — poison detection LAYER 2. When a detector is wired, use the store
    // overload that also reports durable REDELIVERY OBSERVATIONS. This is not a second query: the
    // store-side idempotency record is written on every delivery regardless, so the count comes
    // back as a by-product of work already being done. It is the only bound available for poison
    // that dies mid-processing rather than mid-lock, and for surfaces with no trustworthy broker
    // first-enqueue timestamp — on a session-enabled entity the broker's delivery counter never
    // rises under connection-death lock loss, so MaxDeliveryCount is structurally unreachable.
    // Without a detector nothing changes: same call, same shape, same behavior as before.
    //
    // #2871: the batch is still one call. Only when that call fails because of what a message holds is the batch split
    // to find the message(s) the store refuses (InboxStoreIsolation); the rest is stored and the refused ones returned.
    //
    // #2958: each store call also says how many stored messages became work this instance could claim now (new rows,
    // not settled on receive, not duplicates, and with ownership by map only in a partition it owns). Summed over the
    // parts the store took; a part whose coordinator cannot say makes the sum unknown, which is treated as work.
    var poisonDetector = scopedProvider.GetService<Routing.IPoisonMessageDetector>();
    var partitionCount = _partitionCount;
    var instanceId = _instanceId;
    var readObservations = poisonDetector is not null;
    int? workForInstance = 0;
    async Task<IReadOnlyList<InboxRedeliveryObservation>> StorePartAsync(InboxMessage[] part, CancellationToken ct) {
      var report = await workCoordinator.StoreInboxMessagesForInstanceAsync(part, partitionCount, instanceId, readObservations, ct);
      workForInstance += report.WorkForInstance;
      return report.Observations;
    }
    var outcome = await InboxStoreIsolation.StoreAsync(StorePartAsync, [.. inboxMessages], cancellationToken);
    var stored = inboxMessages;
    if (outcome.Refused.Count > 0) {
      _reportStoreRefusals(outcome.Refused, inboxMessages.Count);
      var refusedIds = outcome.Refused.Select(static r => r.Message.MessageId).ToHashSet();
      stored = [.. inboxMessages.Where(m => !refusedIds.Contains(m.MessageId))];
    }
    if (poisonDetector is not null) {
      await _quarantinePoisonRedeliveriesAsync(
        outcome.Observations, stored, poisonDetector, scopedProvider, cancellationToken);
    }
    _metrics?.InboxMessagesProcessed.Add(stored.Count);

    if (_logger.IsEnabled(LogLevel.Debug)) {
      _logger.LogDebug("Batch of {BatchCount} messages inserted into inbox; ACKing transport", stored.Count);
    }

    // Wake the claim loop so the stored messages are claimed and processed promptly, but only when the store made work
    // this instance could claim now (#2958). A delivery settled on receive, made of duplicates or, with ownership by map,
    // stored in another instance's partitions made none: a claim would find nothing, and on a quiet service those wakes
    // were most of its claims. The store rings a new stream's owner itself; the owner's pull source covers a lost ring.
    if (workForInstance is not 0) {
      _workChannelWriter.SignalNewWorkAvailable();
    }

    // Active-cleanup body-offload claims (MessageBodyOffloadOptions.ActiveCleanup=true).
    // Runs AFTER the inbox commit succeeds — a failed insert never deletes a body that's
    // still needed for redelivery. Fire-and-forget: provider's IgnoreMissing default
    // (true) tolerates fan-out double-delete in shared-store topologies; transient
    // delete failures fall back to the provider's storage-level TTL (the default
    // ActiveCleanup=false path).
    if (pendingCleanupClaims is { Count: > 0 }) {
      DetachedWork.Track(_fireActiveCleanupAsync(pendingCleanupClaims, cancellationToken));
    }
    return outcome.Refused;
  }

  // #2871: counts the refused messages and says once per delivery what the store refused, before each is dead-lettered.
  private void _reportStoreRefusals(IReadOnlyList<RefusedInboxMessage> refused, int batchSize) {
    _metrics?.InboxMessagesFailed.Add(refused.Count,
      new KeyValuePair<string, object?>("reason", nameof(MessageFailureReason.InboxStoreFailed)));
    var root = TransportBatchCollectorLog.RootCause(refused[0].Error);
    LogStoreRefusedMessages(_logger, refused[0].Error, refused.Count, batchSize,
      TypeNameFormatter.ForLog(root.GetType()), TransportBatchCollectorLog.SqlStateOf(root) ?? "none", root.Message);
  }

  // A refused message in the shape every unstorable message is given custody in: its body, and what the store said.
  private static UnstorableMessage _unstorable(RefusedInboxMessage refusal) {
    var root = TransportBatchCollectorLog.RootCause(refusal.Error);
    var description = $"The inbox store refused the message: {TypeNameFormatter.ForLog(root.GetType())} "
      + $"(SQLSTATE {TransportBatchCollectorLog.SqlStateOf(root) ?? "none"}): {root.Message}";
    var message = refusal.Message;
    return new UnstorableMessage(
      message.MessageId, message.EnvelopeType, _custodyBody(message.Envelope, message.EnvelopeType, description),
      MessageFailureReason.InboxStoreFailed, description) { Cause = refusal.Error };
  }

  /// <summary>
  /// A received message that cannot become an inbox row, with everything a dead-letter record needs:
  /// its wire id and envelope type, the body to replay it from, why it failed, and the exception that made it fail
  /// when there was one.
  /// </summary>
  private sealed record UnstorableMessage(
    Guid MessageId, string? EnvelopeType, string EnvelopeJson, MessageFailureReason Reason, string? Description) {
    /// <summary>The exception that made the message unstorable, or null when the failure was reported as a result.</summary>
    public Exception? Cause { get; init; }
  }

  /// <summary>
  /// Gives an unstorable message durable custody in the dead-letter store through the same entry the
  /// broker dead-letter drain uses (<see cref="IWorkCoordinator.ImportBrokerDeadLetterAsync"/>): the
  /// raw body is stored verbatim, the import is idempotent on the wire message id, and recovery
  /// re-emits the row through the inbox once the consumer is fixed (#915).
  /// </summary>
  /// <returns>True when the message is in custody (created now or already held); false when custody
  /// could not be given, in which case the caller must not let the transport treat it as handled.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerUnstorableMessageTests.cs:SerializationFails_MessageDeadLetteredWithBody_NeighborsStillStoredAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerUnstorableMessageTests.cs:CustodyUnavailable_BatchFailsAfterStoringNeighborsAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerUnstorableMessageTests.cs:SerializationFails_LogsTheDeadLetterRecordAtErrorWithTypeAndCauseAsync</tests>
  private async Task<bool> _giveDeadLetterCustodyAsync(
      IWorkCoordinator workCoordinator, UnstorableMessage message, TransportDestination destination,
      CancellationToken cancellationToken) {
    var destinationName = destination.RoutingKey is null
      ? destination.Address
      : $"{destination.Address}/{destination.RoutingKey}";
    var import = new BrokerDeadLetterImport(
      MessageId: message.MessageId,
      StreamId: null,
      MessageType: message.EnvelopeType,
      Destination: destinationName,
      EnvelopeJson: message.EnvelopeJson,
      BrokerReason: message.Reason.ToString(),
      BrokerDescription: message.Description,
      EnqueuedAt: null,
      DeliveryCount: null);
    try {
      await workCoordinator.ImportBrokerDeadLetterAsync(import, cancellationToken).ConfigureAwait(false);
      DeadLetterLog.BrokerMessageDeadLettered(_logger, _deadLetterLevel, import, message.Cause);
      return true;
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogUnstorableCustodyFailed(_logger, ex, message.MessageId, message.EnvelopeType, message.Reason, message.Description);
      return false;
    }
  }

  /// <summary>
  /// The body a dead-letter record for <paramref name="envelope"/> holds when the transport handed over
  /// no raw bytes: the envelope serialized against every context registered NOW, which includes any
  /// assembly whose contexts registered after this service's own options were built. When even that
  /// cannot serialize it, a minimal descriptor keeps the record identifiable (id, type, reason).
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerUnstorableMessageTests.cs:SerializationFails_PayloadNoContextKnows_DeadLetteredWithDescriptorAsync</tests>
  private static string _custodyBody(IMessageEnvelope envelope, string? envelopeType, string? description) {
    try {
      var options = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
      return JsonSerializer.Serialize(envelope, options.GetTypeInfo(envelope.GetType()));
    } catch (Exception ex) when (Serialization.SerializationFailure.IsSerializationFailure(ex)) {
      using var buffer = new MemoryStream();
      using (var writer = new Utf8JsonWriter(buffer)) {
        writer.WriteStartObject();
        writer.WriteString("MessageId", envelope.MessageId.Value);
        writer.WriteString("EnvelopeType", envelopeType);
        writer.WriteBoolean("BodyUnavailable", true);
        writer.WriteString("Reason", $"{description}. The body could not be serialized either: {ex.Message}");
        writer.WriteEndObject();
      }
      return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
  }

  /// <summary>
  /// The control class's non-durable receive: invoke the class's receptors inline (the "compare"),
  /// then discard. Never writes an inbox row, never records completion, and never dead-letters.
  /// </summary>
  /// <remarks>
  /// A failed comparison is swallowed BY DESIGN. Rethrowing would abandon the broker message,
  /// which is redelivery — the unbounded loop this class exists to make structurally impossible —
  /// and dead-lettering would resurrect the durable control backlog the path removes. The next
  /// cadence re-derives the signal and the comparison simply runs again on fresher data.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerControlClassReceiveTests.cs:ControlMessage_ComparisonThrows_DropsWithoutDeadLetteringAsync</tests>
  private async Task _compareAndDiscardControlMessageAsync(
      TransportMessage msg, IServiceProvider scopedProvider, CancellationToken cancellationToken) {
    try {
      var invoker = scopedProvider.GetService<IReceptorInvoker>();
      if (invoker is not null && await _controlComparisonDeniedAsync(invoker, msg, scopedProvider, cancellationToken)) {
        return;
      }
      if (invoker is not null) {
        // The SAME stage the durable path fires for an inbox delivery, so a control receptor sees
        // no difference; only the durability around it disappears.
        await invoker.InvokeAsync(
          msg.Envelope,
          LifecycleStage.PostInboxInline,
          new LifecycleExecutionContext {
            CurrentStage = LifecycleStage.PostInboxInline,
            MessageSource = MessageSource.Inbox,
            AttemptNumber = 1,
          },
          cancellationToken);
      }
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      _logger.LogWarning(ex,
        "Control-class comparison failed for {EnvelopeType}; dropping (control-plane failures drop "
        + "rather than dead-letter — the next cadence re-derives this signal)",
        msg.EnvelopeType);
    }
  }

  /// <summary>
  /// Asks the receptor interceptors about the control receptors before the comparison runs (#1996). A denied control
  /// message is dropped whatever the action, as a failed comparison is: a control-plane message is never stored,
  /// retried or dead-lettered, since the next cadence re-derives it and a stored copy would only become a backlog.
  /// Without interceptors this returns false at once.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerControlClassReceiveTests.cs:ControlMessage_ReceptorDenied_IsNotComparedAndDropsWithoutDeadLetteringAsync</tests>
  private async Task<bool> _controlComparisonDeniedAsync(
      IReceptorInvoker invoker, TransportMessage msg, IServiceProvider scopedProvider, CancellationToken cancellationToken) {
    _receptorInterceptorsActive ??= ReceptorInterceptorGate.Active(scopedProvider) is not null;
    if (_receptorInterceptorsActive == false) {
      return false;
    }
    var denial = await invoker.EvaluateAdmissionAsync(msg.Envelope, _controlComparisonStages, cancellationToken);
    if (denial.Allow) {
      return false;
    }
    _logger.LogWarning(
      "Control-class message {MessageId} ({EnvelopeType}) was not compared: a receptor interceptor denied it with "
      + "DeniedAction.{Action}; dropping (control-plane messages are never stored, retried or dead-lettered). Reason: {Reason}",
      msg.Envelope.MessageId, msg.EnvelopeType, denial.OnDenied, ReceptorDenial.ReasonOf(denial));
    return true;
  }

  private static readonly LifecycleStage[] _controlComparisonStages = [LifecycleStage.PostInboxInline];

  // Whether any receptor interceptor is registered: the pipeline is a singleton, so this is read once
  private bool? _receptorInterceptorsActive;

  /// <summary>
  /// Fire-and-forget cleanup for active-mode body offload. Resolves the matching
  /// store per claim (different claims may use different providers) and issues
  /// DeleteAsync. Failures are logged but do not affect transport ACK — the
  /// provider's TTL is the backstop.
  /// </summary>
  private async Task _fireActiveCleanupAsync(
      List<Whizbang.Core.Offloads.MessageBodyClaim> claims,
      CancellationToken cancellationToken) {
    await using var cleanupScope = _scopeFactory.CreateAsyncScope();
    foreach (var claim in claims) {
      try {
        var store = cleanupScope.ServiceProvider.GetKeyedService<Whizbang.Core.Offloads.IMessageBodyStore>(claim.ProviderName);
        if (store is null) {
          _logger.LogWarning(
            "Active cleanup skipped for claim {StorageKey}: no IMessageBodyStore registered under provider '{ProviderName}'",
            claim.StorageKey, claim.ProviderName);
          continue;
        }
        await store.DeleteAsync(claim, options: null, cancellationToken);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        _logger.LogWarning(ex,
          "Active cleanup failed for claim {StorageKey} on provider '{ProviderName}'; provider TTL is the backstop",
          claim.StorageKey, claim.ProviderName);
      }
    }
  }

  /// <summary>
  /// Runs owned-domain echo discard, body-offload claim rehydrate (when the
  /// wire message was a claim envelope), OTEL activity, timestamp population,
  /// and envelope serialization for a single transport message. Returns no inbox
  /// row when the message is discarded (echo, foreign target). A claim rehydrate
  /// failure or a serialize failure also yields no row, but returns an
  /// <see cref="UnstorableMessage"/> carrying the body so the batch handler gives
  /// it dead-letter custody — never a silent skip (#915). Logs and the failure
  /// metric are recorded here either way.
  /// </summary>
  /// <docs>docs/transport-routing-architecture.md#transport-echo-suppression</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerOwnedEventDiscardTests.cs</tests>
  private async Task<(InboxMessage? InboxMessage, Whizbang.Core.Offloads.MessageBodyClaim? PendingCleanupClaim, UnstorableMessage? Unstorable)>
      _tryBuildInboxMessageFromTransportAsync(
      TransportMessage msg, string? discardedOnReceive, IServiceProvider scopedProvider, CancellationToken cancellationToken) {
    var envelopeType = msg.EnvelopeType;
    var envelope = msg.Envelope;
    var messageType = envelopeType is not null ? TypeNameFormatter.GetSimpleName(envelopeType) : "Unknown";
    var messageTypeTag = new KeyValuePair<string, object?>("message_type", messageType);
    _metrics?.InboxMessagesReceived.Add(1, messageTypeTag);

    // #1720: a message for another service, or this service's own echo, is stored settled with the reason, never
    // dropped unstored. A message already skipped for having no consumer keeps that reason.
    if (discardedOnReceive is null) {
      discardedOnReceive = _foreignTargetDiscard(envelope, messageType)
        ?? _ownedEchoDiscard(envelope, envelopeType, messageType,
             await _localServiceIdForAsync(envelope, envelopeType, scopedProvider, cancellationToken).ConfigureAwait(false));
      if (discardedOnReceive is not null) {
        _countDiscard(discardedOnReceive, messageType);
      }
    }

    // Body-offload claim rehydrate: when the transport handed us a claim
    // envelope (whizbang.is-claim was set on the wire), download the original
    // body via the registered IMessageBodyStore, verify SHA-256, and
    // deserialize as the original envelope type. Pass-through for non-claim
    // messages (the common case) is O(1) — only the payload-type check.
    Whizbang.Core.Offloads.MessageBodyClaim? cleanupClaim = null;
    var jsonOptions = scopedProvider.GetService<System.Text.Json.JsonSerializerOptions>();
    if (jsonOptions is not null) {
      var rehydrate = await Whizbang.Core.Offloads.BodyClaimRehydrator.MaybeRehydrateAsync(
        envelope, envelopeType, jsonOptions, scopedProvider, cancellationToken);
      if (rehydrate.IsDeadLetter) {
        // Warning: the dead-letter record that follows is the message's terminal record, at the configured level (#1901).
        _logger.LogWarning(
          "Body-offload claim rehydrate failed for message {MessageId}: {Reason} — {Description}; dead-lettering",
          envelope.MessageId, rehydrate.FailureReason, rehydrate.FailureDescription);
        _metrics?.InboxMessagesFailed.Add(1, messageTypeTag);
        // The downloaded original body when the failure came after download; otherwise the claim,
        // which still locates the body in its store.
        return (null, null, new UnstorableMessage(
          envelope.MessageId.Value, envelopeType,
          rehydrate.RawBody ?? _custodyBody(envelope, envelopeType, rehydrate.FailureDescription),
          rehydrate.FailureReason, rehydrate.FailureDescription));
      }
      envelope = rehydrate.Envelope!;
      envelopeType = rehydrate.EnvelopeType;
      cleanupClaim = rehydrate.PendingCleanupClaim;
      // Refresh the message-type tag now that we know the rehydrated identity.
      if (rehydrate.WasRehydrated && envelopeType is not null) {
        messageType = TypeNameFormatter.GetSimpleName(envelopeType);
        messageTypeTag = new KeyValuePair<string, object?>("message_type", messageType);
      }
    }

    var inboxActivity = StartInboxActivity(envelope, messageType);
    try {
      _populateDeliveredAtTimestamp(envelope, envelopeType);
      var inboxMessage = _serializeToNewInboxMessage(envelope, envelopeType, scopedProvider);
      inboxActivity?.SetStatus(ActivityStatusCode.Ok);
      if (discardedOnReceive is not null) {
        LogStoredSettledOnReceive(_logger, envelope.MessageId.Value, messageType, discardedOnReceive);
        inboxMessage = inboxMessage with { DiscardedOnReceive = discardedOnReceive };
      }
      return (inboxMessage, cleanupClaim, null);
    } catch (Exception ex) {
      // Never a silent skip (#915): a message that cannot become an inbox row is dead-lettered with
      // its body by the batch handler; the reflective serializer call wraps the real cause.
      var cause = ex.GetBaseException();
      var description = $"{TypeNameFormatter.ForLog(cause.GetType())}: {cause.Message}";
      // Not logged here: the dead-letter record logged when the message is given custody carries this exception and is
      // its one terminal record, at the configured level (#1901); a custody failure is logged with the cause instead.
      _metrics?.InboxMessagesFailed.Add(1, messageTypeTag);
      inboxActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
      return (null, null, new UnstorableMessage(
        envelope.MessageId.Value, envelopeType, _custodyBody(envelope, envelopeType, description),
        MessageFailureReason.SerializationError, description) { Cause = cause });
    } finally {
      inboxActivity?.Dispose();
    }
  }

  /// <summary>
  /// Topology arc phase 8.5, layer 2 — asks Core's poison detector about each durable redelivery
  /// observation the store reported, and executes a quarantine verdict by moving the inbox row
  /// into the EXISTING dead-letter store, from which the existing recovery flow replays it.
  /// <para>
  /// The evaluation context deliberately carries NO first-enqueue timestamp: age (layer 1) is the
  /// transport receive boundary's job and has already run there. This gate exists for the cases
  /// layer 1 structurally cannot see, so it must decide on the durable count alone.
  /// </para>
  /// Best-effort by design — a dead-letter store that is absent or throwing must never fail the
  /// batch, because failing here would nack the whole delivery and feed the very redelivery loop
  /// being quarantined.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerPoisonQuarantineTests.cs:Batch_RedeliveryLoopQuarantined_LogsTheDeadLetterRecordAtErrorWithTypeAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerPoisonQuarantineTests.cs:Batch_RedeliveryLoopForAMessageNotInTheBatch_RecordHasNoTypeAsync</tests>
  private async Task _quarantinePoisonRedeliveriesAsync(
      IReadOnlyList<InboxRedeliveryObservation> observations,
      IReadOnlyList<InboxMessage> batch,
      Routing.IPoisonMessageDetector poisonDetector,
      IServiceProvider scopedProvider,
      CancellationToken cancellationToken) {
    if (observations.Count == 0) {
      return;
    }

    var now = DateTimeOffset.UtcNow;
    foreach (var observation in observations) {
      var context = new Routing.PoisonEvaluationContext(
        MessageId: observation.MessageId.ToString(),
        FirstEnqueuedAt: null,
        BrokerDeliveryCount: null,
        DurableObservationCount: observation.ObservationCount,
        Now: now) { ProcessingAttempts = observation.ProcessingAttempts };

      var verdict = poisonDetector.Evaluate(context);
      if (!verdict.ShouldQuarantine) {
        continue;
      }
      // #2099: control-plane traffic is never quarantined here. An integrity checkpoint is published once per topic of
      // its origin's owned types, every copy with the same message id, so a consumer on many of those topics counts the
      // fan-out as redeliveries while the first copy is being handled. Moving the row would dead-letter what the
      // dead-letter boundary drops (DeadLetterDropPolicy) and take it from its handler; it is left in place, and the
      // inbox's own attempt bound still ends a control message that keeps failing.
      var observedType = batch.FirstOrDefault(m => m.MessageId == observation.MessageId)?.MessageType;
      if (observedType is not null && DeadLetterDropPolicy.ShouldDropInsteadOfStore(observedType)) {
        LogControlPlaneNotQuarantined(_logger, observation.MessageId, observedType, observation.ObservationCount);
        continue;
      }

      poisonDetector.RecordQuarantine(
        Routing.PoisonQuarantineGate.Inbox, verdict, context,
        new Dictionary<string, object?> { ["source_table"] = DeadLetterSourceTable.INBOX });

      var deadLetterStore = scopedProvider.GetService<IDeadLetterStore>();
      var generationProvider = scopedProvider.GetService<IGenerationProvider>();
      var instanceProvider = scopedProvider.GetService<IServiceInstanceProvider>();
      if (deadLetterStore is null || generationProvider is null || instanceProvider is null) {
        continue;
      }

      try {
        await deadLetterStore.MoveAsync(
          deadLetterId: (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(),
          sourceTable: DeadLetterSourceTable.INBOX,
          sourceId: observation.MessageId,
          failureReason: MessageFailureReason.PoisonRedeliveryLoop,
          errorText: verdict.Detail,
          instanceId: instanceProvider.InstanceId,
          generation: generationProvider.GetGeneration(),
          ct: cancellationToken).ConfigureAwait(false);
        // The store can report a message from an earlier batch, whose type this batch cannot tell.
        DeadLetterLog.MessageDeadLettered(_logger, _deadLetterLevel, exception: null, observation.MessageId, observedType,
          nameof(MessageFailureReason.PoisonRedeliveryLoop), verdict.Detail);
      } catch (Exception ex) {
        _logger.LogError(
          ex,
          "Poison quarantine could not move inbox row {MessageId} to dead letters; the redelivery "
          + "loop remains unbounded for this message", observation.MessageId);
      }
    }
  }

  /// <summary>
  /// Counts a skip under its reason where it is decided (#1720), so the count holds whether the row is then stored
  /// settled or, when it cannot be built, given dead-letter custody.
  /// </summary>
  private void _countDiscard(string reason, string messageType) =>
    _metrics?.InboxMessagesDiscarded.Add(1,
      new KeyValuePair<string, object?>("reason", reason),
      new KeyValuePair<string, object?>("message_type", messageType));

  /// <summary>
  /// Owned events are ALWAYS echo (only the owning service publishes events in its namespace).
  /// Owned commands may come from other services, so the last-hop service name distinguishes
  /// echo from cross-service delivery.
  /// </summary>
  /// <returns>The reason to store the message settled (<see cref="InboxReceiveDiscard.OWNED_ECHO"/> or
  /// <see cref="InboxReceiveDiscard.SELF_ECHO"/>), or <see langword="null"/> when it is not an echo (#1720).</returns>
  private string? _ownedEchoDiscard(IMessageEnvelope envelope, string? envelopeType, string messageType, Guid localServiceId) {
    // A copy whose local handling this service deferred to its delivery (a scheduled publish) comes back to be
    // handled here, so it is not an echo (#1401)
    if (_ownedDomains.Count == 0 || envelopeType is null || envelope.DispatchContext.LocalDeferred) {
      return null;
    }
    var ns = TypeNameFormatter.GetPayloadNamespace(envelopeType);
    if (!_isOwnedNamespace(ns)) {
      return null;
    }
    // #3246: an event of an owned namespace attributed to another service is this service's own event, sent back by a
    // service that only received it. The event check reads the payload's type: the envelope type the transport names
    // wraps it, so the bare-name check below never matches a real delivery, and such an event was stored live under the
    // sender's name.
    var payloadType = EnvelopeTypeNameHelper.ExtractInnerTypeName(envelopeType) ?? envelopeType;
    if (_isKnownEventType(payloadType) && ReturnedOwnEvents.IsReturned(envelopeType, envelope.SourceServiceId, localServiceId, _ownedDomains)) {
      LogReturnedOwnEventRefused(_logger, envelope.MessageId.Value, messageType, envelope.SourceServiceId,
        envelope.Hops.Count > 0 ? envelope.Hops[^1].ServiceInstance.ServiceName : ServiceInstanceInfo.Unknown.ServiceName);
      return InboxReceiveDiscard.RETURNED_OWN_EVENT;
    }
    if (_isKnownEventType(envelopeType)) {
      LogOwnedEventEchoDiscarded(_logger, messageType);
      return InboxReceiveDiscard.OWNED_ECHO;
    }
    if (_serviceName is not null && _isSelfEcho(envelope)) {
      LogSelfEchoDiscarded(_logger, messageType, _serviceName);
      return InboxReceiveDiscard.SELF_ECHO;
    }
    return null;
  }

  /// <summary>
  /// #3246: this service's own id, read only for an event of a namespace this service owns that arrives under another
  /// origin, so the ordinary receive pays nothing; kept once known, and <see cref="Guid.Empty"/> otherwise, which refuses
  /// nothing (<see cref="ReturnedOwnEvents.IsReturned"/>).
  /// </summary>
  private async Task<Guid> _localServiceIdForAsync(
      IMessageEnvelope envelope, string? envelopeType, IServiceProvider scopedProvider, CancellationToken cancellationToken) {
    if (_ownedDomains.Count == 0 || !ReturnedOwnEvents.IsOwnType(envelopeType, _ownedDomains) || envelope.SourceServiceId == Guid.Empty) {
      return Guid.Empty;
    }
    if (Volatile.Read(ref _knownLocalServiceId) is { } known) {
      return known.Value;
    }
    var id = await scopedProvider.GetRequiredService<IWorkCoordinator>().GetLocalServiceIdAsync(cancellationToken).ConfigureAwait(false);
    if (id != Guid.Empty) {
      // A reference, so a concurrent batch reads the whole id or none of it.
      Volatile.Write(ref _knownLocalServiceId, new System.Runtime.CompilerServices.StrongBox<Guid>(id));
    }
    return id;
  }

  /// <summary>
  /// Directed-message gate: a non-null envelope <see cref="IMessageEnvelope.Target"/> naming a
  /// DIFFERENT service discards the message before deserialization, inbox storage, or fan-out —
  /// targeted traffic (repair / control-plane / response) is point-to-point, and every
  /// non-target's copy is noise by definition. An absent target is broadcast (the default,
  /// unchanged). When this service's own name is unknown (no instance provider wired) targeted
  /// messages are ACCEPTED — fail-open: acceptance is idempotent downstream via the event-id
  /// conflict skip, while a wrong discard could starve the legitimate target.
  /// </summary>
  /// <docs>fundamentals/messaging/directed-messages</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerDirectedTargetTests.cs</tests>
  /// <returns><see cref="InboxReceiveDiscard.FOREIGN_TARGET"/> when the message is directed at another service, so
  /// it is stored settled (#1720); otherwise <see langword="null"/>.</returns>
  private string? _foreignTargetDiscard(IMessageEnvelope envelope, string messageType) {
    var target = envelope.Target;
    if (target is null || _serviceName is null
        || string.Equals(target, _serviceName, StringComparison.Ordinal)) {
      return null;
    }
    LogForeignTargetDiscarded(_logger, messageType, target, _serviceName);
    return InboxReceiveDiscard.FOREIGN_TARGET;
  }

  /// <summary>
  /// Pre-filter: an event of a type this service did not know when it started receiving is stored settled with
  /// <see cref="InboxReceiveDiscard.UNKNOWN_EVENT_TYPE"/> rather than processed (#1720: it used to be removed before the
  /// store, leaving no row). Commands are always processed because they're routed to a specific service on purpose.
  /// </summary>
  private void _filterInboxMessagesByKnownEventTypes(List<InboxMessage> inboxMessages, IMessageDiscardPolicy? discardPolicy) {
    if (_knownEventTypeNames is null || _knownEventTypeNames.Count == 0) {
      return;
    }
    for (var i = 0; i < inboxMessages.Count; i++) {
      var msg = inboxMessages[i];
      if (msg.IsEvent && msg.DiscardedOnReceive is null
          && !_knownEventTypeNames.Contains(EventTypeMatchingHelper.NormalizeTypeName(msg.MessageType))
          // An event the discard policy keeps with no consumer (an absorbed namespace) is stored on purpose (#1776).
          && discardPolicy?.EvaluateReceive(msg.MessageType, string.Empty, string.Empty).ShouldDiscard != false) {
        LogStoredSettledOnReceive(_logger, msg.MessageId, msg.MessageType, InboxReceiveDiscard.UNKNOWN_EVENT_TYPE);
        _countDiscard(InboxReceiveDiscard.UNKNOWN_EVENT_TYPE, TypeNameFormatter.GetSimpleName(msg.MessageType));
        inboxMessages[i] = msg with { DiscardedOnReceive = InboxReceiveDiscard.UNKNOWN_EVENT_TYPE };
      }
    }
  }

  /// <summary>
  /// Starts the receive span for an inbox message under the producer's trace, or returns null when the
  /// message carries no usable trace parent or nothing is listening to the transport source.
  /// </summary>
  /// <remarks>
  /// Internal so both outcomes of the listener check can be pinned directly: whether a span starts
  /// depends on the process-wide listeners, which a test of the whole receive path does not control.
  /// </remarks>
  internal static Activity? StartInboxActivity(IMessageEnvelope envelope, string messageType) {
    var traceParent = envelope.Hops?
      .Where(h => h.Type == HopType.Current)
      .Select(h => h.TraceParent)
      .LastOrDefault(tp => tp is not null);

    if (traceParent is null || !ActivityContext.TryParse(traceParent, null, out var parentContext)) {
      return null;
    }

    var activity = WhizbangActivitySource.Transport.StartActivity(
      $"Inbox {messageType}", ActivityKind.Consumer, parentContext);
    if (activity is null) {
      return null;
    }
    activity.SetTag("messaging.message_id", envelope.MessageId.ToString());
    activity.SetTag("messaging.operation", "receive");
    // Reached only with a trace parent, which was read from the hops above, so they exist.
    activity.SetTag("whizbang.hop_count", envelope.Hops!.Count);
    return activity;
  }

  internal static async Task InvokePostLifecycleForEventAsync(
    InboxWork work, IMessageEnvelope typedEnvelope, IReceptorInvoker receptorInvoker,
    LifecycleExecutionContext lifecycleContext, IServiceProvider scopedProvider,
    CancellationToken cancellationToken, Action<Task>? trackDetachedTask = null) {
    var coordinator = scopedProvider.GetService<ILifecycleCoordinator>();
    if (coordinator is not null) {
      var eventId = work.Envelope.MessageId.Value;
      var tracking = coordinator.BeginTracking(
        LifecycleTrackingPath.Inbox, eventId, typedEnvelope, LifecycleStage.PostAllPerspectivesDetached, MessageSource.Inbox);
      try {
        await tracking.AdvanceToAsync(LifecycleStage.PostAllPerspectivesDetached, scopedProvider, cancellationToken);
        await tracking.AdvanceToAsync(LifecycleStage.PostAllPerspectivesInline, scopedProvider, cancellationToken);
        await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleDetached, scopedProvider, cancellationToken);
        await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleInline, scopedProvider, cancellationToken);
      } finally {
        // #2228: this path began the entry, so it ends it whatever the stages did; nothing else would.
        coordinator.AbandonTracking(LifecycleTrackingPath.Inbox, eventId);
      }
    } else {
      // Detached stages: fire-and-forget with own DI scope
      var scopeFactory = scopedProvider.GetRequiredService<IServiceScopeFactory>();
      var detached1 = _fireDetachedStageStaticAsync(scopeFactory, typedEnvelope, LifecycleStage.PostAllPerspectivesDetached, lifecycleContext);
      trackDetachedTask?.Invoke(detached1);

      lifecycleContext = lifecycleContext with { CurrentStage = LifecycleStage.PostAllPerspectivesInline };
      await receptorInvoker.InvokeAsync(typedEnvelope, LifecycleStage.PostAllPerspectivesInline, lifecycleContext, cancellationToken);

      var detached2 = _fireDetachedStageStaticAsync(scopeFactory, typedEnvelope, LifecycleStage.PostLifecycleDetached, lifecycleContext);
      trackDetachedTask?.Invoke(detached2);

      lifecycleContext = lifecycleContext with { CurrentStage = LifecycleStage.PostLifecycleInline };
      await receptorInvoker.InvokeAsync(typedEnvelope, LifecycleStage.PostLifecycleInline, lifecycleContext, cancellationToken);
    }
  }

  /// <summary>
  /// Waits for all in-flight detached tasks to complete.
  /// Used for graceful shutdown and testing.
  /// </summary>
  internal async ValueTask DrainDetachedAsync() {
    await DetachedWork.DrainAsync(CancellationToken.None).ConfigureAwait(false);
  }

  /// <summary>
  /// Static fire-and-forget for Detached stages in static methods (fallback path).
  /// Returns the Task for tracking/draining in tests.
  /// </summary>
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
        ILogger stopLogger = logScope.ServiceProvider.GetLoggerOrNullLogger<TransportConsumerWorker>();
        LogDetachedStageStopped(stopLogger, stage, envelope.MessageId.Value);
      } catch (OperationCanceledException ex) {
        // Its token was not canceled, so this cancellation is the receptor's own: the stage did not finish (#2661)
        using var logScope = scopeFactory.CreateScope();
        LogDetachedStageCanceled(logScope.ServiceProvider.GetLoggerOrNullLogger<TransportConsumerWorker>(), ex, stage, envelope.MessageId.Value);
      } catch (Exception ex) {
        // Errors normally surface via receptor telemetry, but a throw BEFORE telemetry (DI scope /
        // security-context failure) would fail the detached stage invisibly. Resolve a logger from a
        // fresh scope (the work scope is already disposed) and record it via LoggerMessage.
        using var logScope = scopeFactory.CreateScope();
        ILogger detachedLogger = logScope.ServiceProvider.GetLoggerOrNullLogger<TransportConsumerWorker>();
        LogDetachedStageError(detachedLogger, ex, stage, envelope.MessageId.Value);
      }
    });
  }

  [LoggerMessage(
    Level = LogLevel.Error,
    Message = "Detached lifecycle stage {Stage} failed for message {MessageId}"
  )]
  private static partial void LogDetachedStageError(ILogger logger, Exception ex, LifecycleStage stage, Guid messageId);

  /// <summary>Logs that a detached lifecycle stage failed during fire-and-forget execution.</summary>
  [LoggerMessage(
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
  /// </summary>
  private InboxMessage _serializeToNewInboxMessage(
    IMessageEnvelope envelope,
    string? envelopeTypeFromTransport,
    IServiceProvider scopeServiceProvider
  ) {
    if (string.IsNullOrWhiteSpace(envelopeTypeFromTransport)) {
      throw new InvalidOperationException(
        $"EnvelopeType is required from transport but was null/empty. MessageId: {envelope.MessageId}");
    }

    // Extract message type from envelope type string
    var messageTypeName = _extractMessageTypeFromEnvelopeType(envelopeTypeFromTransport);

    // Get payload to check its type
    var payload = envelope.Payload;
    var payloadType = payload?.GetType() ?? typeof(object);

    // Check if envelope/payload is already in JsonElement form
    IMessageEnvelope<JsonElement> jsonEnvelope;
    if (envelope is IMessageEnvelope<JsonElement> alreadyJsonEnvelope) {
      jsonEnvelope = alreadyJsonEnvelope;
    } else if (payloadType == typeof(JsonElement)) {
      throw new InvalidOperationException(
        $"Envelope has JsonElement payload but envelope type is {TypeNameFormatter.ForLog(envelope.GetType())}. MessageId: {envelope.MessageId}");
    } else {
      // Strongly-typed envelope - serialize it
      // Required: an unregistered serializer throws InvalidOperationException naming the type.
      var serializer = scopeServiceProvider.GetRequiredService<IEnvelopeSerializer>();

      // The payload's type is known only at run time: the untyped member writes it under that type, with no
      // SerializeEnvelope<T> built for it by reflection, which native AOT cannot guarantee (#3137).
      jsonEnvelope = serializer.SerializeEnvelope(envelope).JsonEnvelope;
    }

    // The event catalog decides by name (reliable for a JsonElement payload); the payload's marker is the
    // fallback for a host with no catalog. Shared with dead-letter recovery (#1664).
    var isEvent = ReceivedInboxMessageBuilder.ClassifiesAsEvent(scopeServiceProvider, messageTypeName, payload);

    // Diagnostic: an EVENT whose wire type name is absent from the catalog union means its flags
    // (and TTL) cannot be derived on this service — warn once per type so the exact name that
    // missed is visible in logs instead of silently storing flags=0.
    if (isEvent
        && Whizbang.Core.Messaging.EventFlagsDeriver.ToClrTypeName(messageTypeName) is { } diagClrName
        && _eventMarkerResolver.Resolve(diagClrName) is null
        && _warnedFlagMisses.Count < 100 && _warnedFlagMisses.TryAdd(diagClrName, 0)) {
      _logger.LogWarning(
        "Receive-path flag derivation MISS: event type {ClrTypeName} is not in the message-type catalog union — flags/TTL fall back to typed checks (blind for JsonElement payloads).",
        diagClrName);
    }
    // The row itself (handler name, stream guard, name-first flags and TTL, and the producer's identity
    // from the envelope) is built by the helper both consumer workers share (#739).
    return ReceivedInboxMessageBuilder.Build(
      new ReceivedInboxMessageBuilder.ReceivedEnvelope(envelope, jsonEnvelope, envelopeTypeFromTransport, messageTypeName, isEvent),
      ReceivedInboxMessageBuilder.Classify(scopeServiceProvider, envelope, messageTypeName),
      "TransportConsumer.Inbox", _eventMarkerResolver, _ephemeralModeResolver,
      scopeServiceProvider.GetService<ReceivedOriginStampMonitor>(),
      scopeServiceProvider.GetService<System.Text.Json.JsonSerializerOptions>(),
      scopeServiceProvider.GetService<SequenceGapWaitPolicy>());
  }

  /// <summary>
  /// Extracts message type from envelope type name.
  /// </summary>
  private static string _extractMessageTypeFromEnvelopeType(string envelopeTypeName) {
    // The one parser of envelope type names (issue #698).
    var messageTypeName = Whizbang.Core.Messaging.EnvelopeTypeNameHelper.ExtractInnerTypeName(envelopeTypeName)
      ?? throw new InvalidOperationException($"Invalid envelope type name format: '{envelopeTypeName}'");

    if (string.IsNullOrWhiteSpace(messageTypeName)) {
      throw new InvalidOperationException($"Failed to extract message type from envelope type: '{envelopeTypeName}'");
    }

    return messageTypeName;
  }

  /// <summary>
  /// Pauses all active subscriptions. Messages will not be processed until resumed. The run permit is what calls this
  /// (#2045): pause, stand down or stop the instance through the run-control path rather than pausing the consumer alone.
  /// </summary>
  internal async Task PauseAllSubscriptionsAsync() {
    _logger.LogInformation("Pausing all subscriptions");

    // S3267: Loop contains await — LINQ doesn't support async lambdas
#pragma warning disable S3267
    foreach (var state in _states.Values) {
      if (state.Subscription != null) {
        await state.Subscription.PauseAsync();
      }
    }
#pragma warning restore S3267

    _logger.LogInformation("All subscriptions paused");
  }

  /// <summary>
  /// Resumes all paused subscriptions. Message processing will continue. Called when the run permit reopens (#2045).
  /// </summary>
  internal async Task ResumeAllSubscriptionsAsync() {
    _logger.LogInformation("Resuming all subscriptions");

    // S3267: Loop contains await — LINQ doesn't support async lambdas
#pragma warning disable S3267
    foreach (var state in _states.Values) {
      if (state.Subscription != null) {
        await state.Subscription.ResumeAsync();
      }
    }
#pragma warning restore S3267

    _logger.LogInformation("All subscriptions resumed");
  }

  /// <summary>
  /// Stops the worker and disposes all subscriptions.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token</param>
  public override async Task StopAsync(CancellationToken cancellationToken) {
    _logger.LogInformation("Stopping TransportConsumerWorker");

    // Idempotent: host teardown calls StopAsync through more than one path (Host.StopAsync and
    // host disposal); the exchange makes the second call a no-op instead of cancelling an
    // already-disposed linked CTS. Dispose AFTER base.StopAsync so the base's stopping-token
    // cancellation never races the linked source's disposal.
    var linkedCts = Interlocked.Exchange(ref _linkedCts, null);
    if (linkedCts is not null) {
      await linkedCts.CancelAsync();
    }

    // Dispose all subscriptions
    foreach (var state in _states.Values) {
      state.ReleaseSubscription()?.Dispose();
    }

    _states.Clear();

    _logger.LogInformation("TransportConsumerWorker stopped");

    await base.StopAsync(cancellationToken);
    linkedCts?.Dispose();

    // The active body cleanups still running finish before the host disposes the container (#1721)
    await DetachedWork.DrainAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Populates DeliveredAt timestamp properties on the message payload using JSON manipulation.
  /// AOT-safe: uses JsonNode, no reflection or Type.GetType().
  /// </summary>
  private static void _populateDeliveredAtTimestamp(IMessageEnvelope envelope, string? envelopeType) {
    if (envelopeType is null || envelope is not MessageEnvelope<JsonElement> concreteEnvelope) {
      return;
    }

    var messageTypeName = _extractMessageTypeFromEnvelopeType(envelopeType);
    concreteEnvelope.Payload = JsonAutoPopulateHelper.PopulateTimestampByName(
        concreteEnvelope.Payload,
        messageTypeName,
        TimestampKind.DeliveredAt,
        DateTimeOffset.UtcNow);
  }

  /// <summary>Logs that a <see cref="SubscriptionStatusChanged"/> handler threw; the subscription is unaffected.</summary>
  /// <docs>messaging/transports/transport-consumer#subscription-status-changes</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerSubscriptionStatusChangedTests.cs:SubscriptionStatusChanged_HandlerThrows_IsLoggedAndLaterHandlersAndTheSubscriptionAreUnaffectedAsync</tests>
  [LoggerMessage(
    Level = LogLevel.Warning,
    Message = "A SubscriptionStatusChanged handler threw for destination {Address} changing to {Status}; the subscription is unaffected"
  )]
  private static partial void LogSubscriptionStatusHandlerFailed(ILogger logger, Exception exception, string address, SubscriptionStatus status);

  /// <summary>Logs that an owned event was discarded (owned events arriving from transport are always echo).</summary>
  /// <docs>docs/transport-routing-architecture.md#transport-echo-suppression</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerOwnedEventDiscardTests.cs</tests>
  [LoggerMessage(
    Level = LogLevel.Debug,
    Message = "Owned event echo stored settled without processing: {MessageType} (owned events never arrive from external services)"
  )]
  private static partial void LogOwnedEventEchoDiscarded(ILogger logger, string messageType);

  /// <summary>Logs that a self-echo command was discarded (owned command from this service arriving back via transport).</summary>
  /// <docs>docs/transport-routing-architecture.md#transport-echo-suppression</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerOwnedEventDiscardTests.cs</tests>
  /// <docs>resilience/stream-integrity#an-event-this-service-wrote-comes-back</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerStoresBeforeSkippingTests.cs:AnOwnEventAttributedToAnotherService_IsStoredSettled_AsReturned_AndLoggedNamingTheSenderAsync</tests>
  [LoggerMessage(
    Level = LogLevel.Warning,
    Message = "Received message {MessageId} ({MessageType}) is this service's own event attributed to origin {Origin}, sent by " +
              "{SenderService}, which only received it; it was refused and stored settled, never handled or copied into the " +
              "event store: this service's own events are never stored as another service's (#3246)"
  )]
  private static partial void LogReturnedOwnEventRefused(
    ILogger logger, Guid messageId, string messageType, Guid origin, string senderService);

  [LoggerMessage(
    Level = LogLevel.Debug,
    Message = "Self-echo stored settled without processing: {MessageType} from {ServiceName}"
  )]
  private static partial void LogSelfEchoDiscarded(ILogger logger, string messageType, string serviceName);

  /// <summary>
  /// Logs that a control-plane message past the durable observation bound was left in the inbox rather than moved to
  /// dead letters (#2099): its copies on several topics share one message id, so the count measures the fan-out.
  /// </summary>
  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Control-plane message {MessageId} ({MessageType}) was observed {Observations} times; not quarantined, "
            + "because control-plane copies share one message id across topics and control-plane traffic is never stored "
            + "as a dead letter")]
  private static partial void LogControlPlaneNotQuarantined(ILogger logger, Guid messageId, string messageType, int observations);

  /// <summary>Logs that framework control or minted traffic was discarded on receipt with no row (#2091).</summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerDirectedTargetTests.cs:ForeignTarget_FrameworkMintedMessage_IsDiscardedWithoutARowAsync</tests>
  [LoggerMessage(
    Level = LogLevel.Debug,
    Message = "Discarded framework message {MessageType} on receipt ({Reason}, target '{Target}'): not stored, compared or retried")]
  private static partial void LogFrameworkMessageDiscardedOnReceipt(ILogger logger, string messageType, string reason, string? target);

  /// <summary>Logs that a directed message targeted at a different service was discarded at the receive seam.</summary>
  /// <docs>fundamentals/messaging/directed-messages</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerDirectedTargetTests.cs</tests>
  [LoggerMessage(
    Level = LogLevel.Debug,
    Message = "Directed message stored settled without processing: {MessageType} targeted at {Target}, this service is {ServiceName}"
  )]
  private static partial void LogForeignTargetDiscarded(ILogger logger, string messageType, string target, string serviceName);

  [LoggerMessage(
    Level = LogLevel.Debug,
    Message = "Received message {MessageId} ({MessageType}) stored settled without processing: {Reason}"
  )]
  private static partial void LogStoredSettledOnReceive(ILogger logger, Guid messageId, string messageType, string reason);

  /// <summary>Logs that an unstorable message could not be given dead-letter custody either, so its batch fails.</summary>
  /// <docs>operations/dead-letter-queue/transport-recovery</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerUnstorableMessageTests.cs:CustodyUnavailable_BatchFailsAfterStoringNeighborsAsync</tests>
  [LoggerMessage(
    Level = LogLevel.Warning,
    Message = "The inbox store refused {RefusedCount} of {BatchSize} message(s) in a delivery because of what they hold "
            + "({ErrorType}, SQLSTATE {SqlState}: {ErrorMessage}). The rest were stored; each refused message is given "
            + "dead-letter custody with its body (reason InboxStoreFailed), where recovery stores it again once the cause is fixed."
  )]
  private static partial void LogStoreRefusedMessages(
    ILogger logger, Exception exception, int refusedCount, int batchSize, string errorType, string sqlState, string errorMessage);

  [LoggerMessage(
    Level = LogLevel.Critical,
    Message = "Message {MessageId} ({EnvelopeType}) could not be stored in the inbox ({Reason}: {Description}) and dead-letter custody failed too; its batch is failed so the message is not reported handled."
  )]
  private static partial void LogUnstorableCustodyFailed(
    ILogger logger, Exception exception, Guid messageId, string? envelopeType, MessageFailureReason reason, string? description);

  /// <summary>
  /// Checks if the message originated from this service (self-echo).
  /// The last hop is the most recent — it identifies the service that dispatched the message.
  /// </summary>
  private bool _isSelfEcho(IMessageEnvelope envelope) {
    if (_serviceName is null || envelope.Hops.Count == 0) {
      return false;
    }
    var lastHop = envelope.Hops[^1];
    return string.Equals(lastHop.ServiceInstance.ServiceName, _serviceName, StringComparison.OrdinalIgnoreCase);
  }

  /// <summary>
  /// Checks if the given namespace is owned by this service.
  /// Supports hierarchical matching: "A.B" owns "A.B.C.D".
  /// </summary>
  private bool _isOwnedNamespace(string? ns) =>
    // The one hierarchical ownership rule, shared with event-subscription discovery and the integrity local lane.
    Whizbang.Core.Routing.OwnedNamespaceMatcher.IsOwned(ns, _ownedDomains);

  /// <summary>
  /// Lazily initializes <see cref="_knownEventTypeNames"/> from <see cref="IEventTypeProvider"/>.
  /// Thread-safe: first caller wins; subsequent calls are no-ops.
  /// </summary>
  private void _ensureKnownEventTypesInitialized(IServiceProvider serviceProvider) {
    if (_knownEventTypeNames is not null) {
      return;
    }
    // #2064: the events this service consumes (the consumer registry) are known as well as the ones its perspectives
    // fold. Receive now classifies a receptor-only event as an event, so a perspective-only set would settle every
    // such event as unknown. Empty = no filtering (allow all through).
    var known = new HashSet<string>(
      _receptorRegistry.GetConsumedEventTypes().Select(EventTypeMatchingHelper.NormalizeTypeName), StringComparer.Ordinal);
    var eventTypeProvider = serviceProvider.GetRequiredService<IEventTypeProvider>();
    if (eventTypeProvider.IsAvailable) {
      known.UnionWith(eventTypeProvider.GetEventTypes().Select(t => EventTypeMatchingHelper.NormalizeTypeName(
        TypeNameFormatter.Format(t))));
    }
    _knownEventTypeNames = known;
  }

  /// <summary>
  /// Checks if an envelope type string represents a known event type.
  /// Uses <see cref="_knownEventTypeNames"/> (must be initialized first via
  /// <see cref="_ensureKnownEventTypesInitialized"/>).
  /// An empty set (nothing consumed or folded here) knows no event, so nothing is treated as one and the message falls
  /// through to the hop check.
  /// </summary>
  /// <remarks>
  /// The batch builds the set before it checks any message for an echo, and this is reached only from that check, so
  /// the set is never null here.
  /// </remarks>
  /// <docs>docs/transport-routing-architecture.md#transport-echo-suppression</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerOwnedEventDiscardTests.cs</tests>
  private bool _isKnownEventType(string envelopeType) =>
    _knownEventTypeNames!.Contains(EventTypeMatchingHelper.NormalizeTypeName(envelopeType));

  // Namespace extraction moved to TypeNameFormatter.GetPayloadNamespace (testable utility)
}
