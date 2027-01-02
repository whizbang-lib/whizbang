// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Whizbang.Core.HealthChecks;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Resilience;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Transports;

namespace Whizbang.Core.Workers;

/// <summary>
/// Configuration for additional consumer destinations beyond auto-generated ones.
/// </summary>
/// <remarks>
/// Use this to add custom transport destinations that are not automatically
/// derived from <see cref="RoutingOptions"/>. The additional destinations
/// are appended after auto-generated inbox and event subscriptions.
/// </remarks>
/// <docs>messaging/transports/transport-consumer#additional-destinations</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerBuilderExtensionsServiceNameTests.cs:TransportConsumerConfiguration_DefaultAdditionalDestinations_IsEmptyAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerBuilderExtensionsServiceNameTests.cs:TransportConsumerConfiguration_DefaultResilienceOptions_IsNotNullAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerBuilderExtensionsServiceNameTests.cs:AddTransportConsumer_WithConfigureAction_AddsAdditionalDestinationsAsync</tests>
public sealed class TransportConsumerConfiguration {
  /// <summary>
  /// Gets the list of additional destinations to subscribe to beyond auto-generated ones.
  /// </summary>
  /// <remarks>
  /// These destinations are appended after auto-generated destinations from:
  /// <list type="bullet">
  /// <item><description>Inbox subscription (from <see cref="RoutingOptions.OwnedDomains"/>)</description></item>
  /// <item><description>Event subscriptions (from <see cref="RoutingOptions.SubscribedNamespaces"/> and auto-discovery)</description></item>
  /// </list>
  /// </remarks>
  public List<TransportDestination> AdditionalDestinations { get; } = [];

  /// <summary>
  /// Gets the resilience options for subscription retry behavior.
  /// Resilience is always enabled - subscriptions retry with exponential backoff on failure.
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#subscription-resilience</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerBuilderExtensionsCoverageTests.cs:AddTransportConsumer_RegistersSubscriptionResilienceOptionsAsSingletonAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerBuilderExtensionsCoverageTests.cs:AddTransportConsumer_PerspectiveBuilder_RegistersResilienceOptionsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerBuilderExtensionsServiceNameTests.cs:TransportConsumerConfiguration_DefaultResilienceOptions_IsNotNullAsync</tests>
  public SubscriptionResilienceOptions ResilienceOptions { get; } = new();
}

/// <summary>
/// Extension methods for registering <see cref="TransportConsumerWorker"/> with
/// auto-generated subscriptions from routing configuration.
/// </summary>
/// <remarks>
/// <para>
/// These extensions eliminate manual <see cref="TransportConsumerOptions"/> configuration
/// by automatically generating subscriptions from <see cref="RoutingOptions"/>.
/// </para>
/// <para>
/// Subscriptions are auto-generated from:
/// <list type="bullet">
/// <item><description><see cref="RoutingOptions.OwnedDomains"/> → inbox subscription via <see cref="IInboxRoutingStrategy"/></description></item>
/// <item><description><see cref="RoutingOptions.SubscribedNamespaces"/> → event subscriptions</description></item>
/// <item><description>Auto-discovered event namespaces from <see cref="IEventNamespaceRegistry"/></description></item>
/// </list>
/// </para>
/// </remarks>
/// <docs>messaging/transports/transport-consumer#auto-configuration</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerBuilderExtensionsTests.cs</tests>
public static class TransportConsumerBuilderExtensions {
  private const string HEALTH_CHECK_NAME = "subscriptions";

  /// <summary>
  /// Registers <see cref="TransportConsumerWorker"/> with auto-generated subscriptions
  /// from routing configuration.
  /// </summary>
  /// <param name="builder">The <see cref="WhizbangBuilder"/> to configure.</param>
  /// <param name="configure">Optional action to add custom destinations.</param>
  /// <returns>The builder for method chaining.</returns>
  /// <exception cref="ArgumentNullException">
  /// Thrown when <paramref name="builder"/> is null.
  /// </exception>
  /// <exception cref="InvalidOperationException">
  /// Thrown at resolution time when <see cref="WithRouting"/> was not called before this method.
  /// </exception>
  /// <remarks>
  /// <para>
  /// This method registers:
  /// <list type="bullet">
  /// <item><description><see cref="TransportConsumerOptions"/> as a singleton (auto-populated)</description></item>
  /// <item><description><see cref="TransportConsumerWorker"/> as a hosted service</description></item>
  /// </list>
  /// </para>
  /// <para>
  /// <b>Prerequisites:</b> <see cref="WithRouting"/> must be called before this method
  /// to register <see cref="IOptions{RoutingOptions}"/> and <see cref="EventSubscriptionDiscovery"/>.
  /// </para>
  /// </remarks>
  /// <example>
  /// <code>
  /// services.AddWhizbang()
  ///     .WithRouting(routing => {
  ///         routing.OwnDomains("myapp.orders.commands")
  ///                .SubscribeTo("myapp.payments.events");
  ///     })
  ///     .AddTransportConsumer(); // Auto-generates subscriptions!
  /// </code>
  /// </example>
  /// <example>
  /// With additional custom destinations:
  /// <code>
  /// services.AddWhizbang()
  ///     .WithRouting(routing => {
  ///         routing.OwnDomains("myapp.orders.commands");
  ///     })
  ///     .AddTransportConsumer(config => {
  ///         config.AdditionalDestinations.Add(
  ///             new TransportDestination("custom-topic", "my-subscription"));
  ///     });
  /// </code>
  /// </example>
  /// <docs>messaging/transports/transport-consumer#auto-configuration</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerBuilderExtensionsTests.cs:AddTransportConsumer_AutoPopulatesInboxDestination_FromOwnDomainsAsync</tests>
  public static WhizbangBuilder AddTransportConsumer(
      this WhizbangBuilder builder,
      Action<TransportConsumerConfiguration>? configure = null) {
    ArgumentNullException.ThrowIfNull(builder);
    _addTransportConsumer(builder.Services, configure, explicitDestinations: null);
    return builder;
  }

  /// <summary>
  /// Registers <see cref="TransportConsumerWorker"/> with auto-generated subscriptions
  /// from routing configuration.
  /// </summary>
  /// <param name="builder">The <see cref="WhizbangPerspectiveBuilder"/> to configure.</param>
  /// <param name="configure">Optional action to add custom destinations.</param>
  /// <returns>The builder for method chaining.</returns>
  /// <remarks>
  /// This overload allows calling <see cref="AddTransportConsumer"/> at the end of a
  /// fluent chain that includes <c>WithEFCore&lt;T&gt;().WithDriver.Postgres</c>.
  /// </remarks>
  /// <example>
  /// <code>
  /// services.AddWhizbang()
  ///     .WithRouting(routing => {
  ///         routing.OwnDomains("myapp.orders.commands");
  ///     })
  ///     .WithEFCore&lt;MyDbContext&gt;()
  ///     .WithDriver.Postgres
  ///     .AddTransportConsumer();
  /// </code>
  /// </example>
  /// <docs>messaging/transports/transport-consumer#auto-configuration</docs>
  public static WhizbangPerspectiveBuilder AddTransportConsumer(
      this WhizbangPerspectiveBuilder builder,
      Action<TransportConsumerConfiguration>? configure = null) {
    ArgumentNullException.ThrowIfNull(builder);
    _addTransportConsumer(builder.Services, configure, explicitDestinations: null);
    return builder;
  }

  /// <summary>
  /// Registers <see cref="TransportConsumerWorker"/> subscribed to exactly the <paramref name="destinations"/> this host
  /// names, with everything the routed form wires (#3144).
  /// </summary>
  /// <param name="builder">The <see cref="WhizbangBuilder"/> to configure.</param>
  /// <param name="destinations">The destinations to consume, in order; at least one. Copied when registered.</param>
  /// <param name="configure">Optional resilience options and additional destinations, appended after these.</param>
  /// <returns>The builder for method chaining.</returns>
  /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="destinations"/> is null.</exception>
  /// <exception cref="ArgumentException"><paramref name="destinations"/> names none.</exception>
  /// <remarks>
  /// <para>
  /// For a host whose broker entities are named by hand rather than derived from routing. Nothing is derived: no inbox,
  /// no event subscription and no topology provisioning from <see cref="RoutingOptions"/>, so <see cref="WithRouting"/>
  /// is not required (a host that publishes calls it for its outbox all the same). The rest is what the routed form
  /// registers: the resilience, processing and batch options bound from configuration, the cascader and receptor
  /// invoker, the inbox channel, broker filtering and its health check, the subscription health check, and the worker
  /// hosted at its startup stage and counted in readiness.
  /// </para>
  /// <para>
  /// Hosting the worker any other way is WHIZ502.
  /// </para>
  /// </remarks>
  /// <example>
  /// <code>
  /// services.AddWhizbang()
  ///     .AddTransportConsumer([
  ///         new TransportDestination("orders", "sub-reporting-orders"),
  ///         new TransportDestination("payments", "sub-reporting-payments"),
  ///     ]);
  /// </code>
  /// </example>
  /// <docs>messaging/transports/transport-consumer#explicit-destinations</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerExplicitDestinationsTests.cs:ExplicitDestinations_SubscribesToExactlyThoseEvenWithRoutingConfiguredAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerExplicitDestinationsTests.cs:ExplicitDestinations_WiresEverythingTheWorkerNeeds_UnderContainerValidationAsync</tests>
  public static WhizbangBuilder AddTransportConsumer(
      this WhizbangBuilder builder,
      IEnumerable<TransportDestination> destinations,
      Action<TransportConsumerConfiguration>? configure = null) {
    ArgumentNullException.ThrowIfNull(builder);
    _addTransportConsumer(builder.Services, configure, _named(destinations));
    return builder;
  }

  /// <summary>
  /// Registers <see cref="TransportConsumerWorker"/> subscribed to exactly the <paramref name="destinations"/> this host
  /// names, at the end of a chain that includes <c>WithEFCore&lt;T&gt;().WithDriver.Postgres</c> (#3144).
  /// </summary>
  /// <param name="builder">The <see cref="WhizbangPerspectiveBuilder"/> to configure.</param>
  /// <param name="destinations">The destinations to consume, in order; at least one. Copied when registered.</param>
  /// <param name="configure">Optional resilience options and additional destinations, appended after these.</param>
  /// <returns>The builder for method chaining.</returns>
  /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="destinations"/> is null.</exception>
  /// <exception cref="ArgumentException"><paramref name="destinations"/> names none.</exception>
  /// <docs>messaging/transports/transport-consumer#explicit-destinations</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerExplicitDestinationsTests.cs:ExplicitDestinations_PerspectiveBuilder_SubscribesToExactlyThoseAndHostsTheWorkerAsync</tests>
  public static WhizbangPerspectiveBuilder AddTransportConsumer(
      this WhizbangPerspectiveBuilder builder,
      IEnumerable<TransportDestination> destinations,
      Action<TransportConsumerConfiguration>? configure = null) {
    ArgumentNullException.ThrowIfNull(builder);
    _addTransportConsumer(builder.Services, configure, _named(destinations));
    return builder;
  }

  /// <summary>The named destinations, copied; refuses none, which would subscribe to nothing.</summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerExplicitDestinationsTests.cs:ExplicitDestinations_NullOrEmpty_IsRefusedAtRegistrationAsync</tests>
  private static List<TransportDestination> _named(IEnumerable<TransportDestination> destinations) {
    ArgumentNullException.ThrowIfNull(destinations);
    var named = destinations.ToList();
    if (named.Count == 0) {
      throw new ArgumentException(
        "Name at least one destination: a transport consumer with none subscribes to nothing. "
        + "To derive the destinations from routing, call AddTransportConsumer() after WithRouting(...).",
        nameof(destinations));
    }
    return named;
  }

  /// <summary>
  /// Everything a transport consumer needs, for both forms: destinations derived from routing when
  /// <paramref name="explicitDestinations"/> is null, exactly those otherwise.
  /// </summary>
  private static void _addTransportConsumer(
      IServiceCollection services,
      Action<TransportConsumerConfiguration>? configure,
      List<TransportDestination>? explicitDestinations) {
    // The consumer worker's collaborators are required; a pipeline composed without AddWhizbang gets the defaults.
    services.TryAddWhizbangDefaults();

    // Apply custom configuration if provided
    var config = new TransportConsumerConfiguration();
    configure?.Invoke(config);

    // Capture configuration in closures for factory patterns
    var additionalDestinations = config.AdditionalDestinations.ToList();
    var resilienceOptions = config.ResilienceOptions;

    // Register SubscriptionResilienceOptions as singleton, bound from the transport's
    // Whizbang:Transports:<transport>:SubscriptionResilience section over the code values (#1012)
    services.AddSingleton(sp => TransportConsumerOptionsBinder.Bind(sp, resilienceOptions));

    if (explicitDestinations is null) {
      // Register TransportConsumerOptions as singleton using factory pattern (AOT-safe)
      // The factory resolves dependencies at runtime and populates destinations
      services.AddSingleton(sp => _buildConsumerOptions(sp, additionalDestinations));

      // Manifest-driven DARK provisioning wiring (topology arc phase 5): make the
      // TopologyManifest resolvable so TransportConsumerWorker can provision every entity the
      // strategies name, built from the registered strategies + registry + catalog at first
      // resolve. TryAdd: harmless when AddTransportSubscriptionBuilder already registered one.
      TransportSubscriptionBuilderExtensions.TryAddTopologyManifest(services, _getServiceName);
    } else {
      // #3144: exactly the destinations the host named, then the additional and the configured ones. No topology
      // manifest: it names the entities routing derives, and provisioning those for a host that subscribes to none of
      // them would leave broker subscriptions collecting messages nobody reads.
      services.AddSingleton(sp => {
        var options = new TransportConsumerOptions();
        options.Destinations.AddRange(explicitDestinations);
        options.Destinations.AddRange(additionalDestinations);
        return TransportConsumerOptionsBinder.Bind(sp, options);
      });
    }

    // Register OrderedStreamProcessor (required by TransportConsumerWorker)
    services.TryAddSingleton<OrderedStreamProcessor>();

    // Register IEventCascader for cascading messages returned from receptors
    // Uses IServiceProvider to lazily resolve IDispatcher (avoids circular dependency:
    // IDispatcher → IReceptorInvoker → IEventCascader → IDispatcher)
    services.TryAddSingleton<IEventCascader>(sp => new DispatcherEventCascader(
        sp, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DispatcherEventCascader>>()));

    // Register IReceptorInvoker as scoped (required by TransportConsumerWorker)
    // Uses TryAdd to avoid overwriting if AddWhizbangReceptorRegistry() was already called
    // Scoped registration follows industry patterns (MediatR, MassTransit) - workers
    // create a scope per message and resolve the invoker from that scope.
    services.TryAddScoped<IReceptorInvoker>(sp => {
      // Try to get the generated registry (if AddWhizbangReceptorRegistry was called)
      var registry = sp.GetService<IReceptorRegistry>();
      if (registry is not null) {
        var eventCascader = sp.GetService<IEventCascader>();
        var syncAwaiter = sp.GetService<IPerspectiveSyncAwaiter>();
        return new ReceptorInvoker(registry, sp, eventCascader, syncAwaiter);
      }

      // Fallback: return a no-op invoker if no registry is available
      return new NullReceptorInvoker();
    });

    // Register MessageProcessingOptions and TransportBatchOptions (consumer can override by
    // registering before this), bound from the transport's section over the code values (#1012)
    TransportConsumerOptionsBinder.AddBound(services, () => new MessageProcessingOptions(), TransportConsumerOptionsBinder.Bind);
    TransportConsumerOptionsBinder.AddBound(services, () => new TransportBatchOptions(), TransportConsumerOptionsBinder.Bind);

    // Register inbox channel for routing claimed inbox work to publisher worker
    services.TryAddSingleton<IInboxChannelWriter, InboxChannelWriter>();


    // Register TransportConsumerWorker as hosted service (always with resilience). Singleton +
    // hosted forward so the SAME instance is also visible as a readiness contributor — Ready
    // composes its SubscriptionsReady signal, which previously existed but nothing consumed.
    // Self-contained: this worker requires the instance identity, so the extension that
    // registers it must guarantee the identity exists rather than assume a fuller composition.
    services.AddWhizbangInstanceIdentity();
    _addConsumerWorker(services);

    // Phase H step 3 deleted WorkCoordinatorPublisherWorker. ClaimWorker +
    // OutboxDrainWorker + InboxDrainWorker + OutboxCompletionFlushWorker +
    // PerspectiveCompletionFlushWorker + HeartbeatWorker now cover what the legacy
    // monolith did; registration moved to AddWhizbangWorkers. Develop's re-registration
    // here was dropped by the merge.

    // Register health check for subscription monitoring
    services.AddHealthChecks()
      .Add(new Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckRegistration(
        HEALTH_CHECK_NAME,
        sp => {
          var worker = sp.GetService<TransportConsumerWorker>();
          var states = worker?.SubscriptionStates
            ?? new Dictionary<TransportDestination, SubscriptionState>();
          return new SubscriptionHealthCheck(states);
        },
        failureStatus: Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded,
        tags: ["transport", HEALTH_CHECK_NAME]));

    // #2835: broker filtering, bound from Whizbang:Transports:<transport>:BrokerFiltering, and its health check.
    _addBrokerFiltering(services);

  }

  /// <summary>
  /// Registers the consumer worker, and its place in the host and in readiness, so that a host with no
  /// message broker still starts (#1876). The worker is built only when an <see cref="ITransport"/> is
  /// registered: with none, the factory yields no worker, nothing validates or resolves a transport, and
  /// <see cref="NoTransportConfiguredNotice"/> takes the worker's place, logging once that cross-service
  /// messaging is off and contributing no wait to readiness. Registering a transport, including
  /// <see cref="InProcessTransport"/> in a test, turns the worker on.
  /// </summary>
  /// <docs>messaging/transports/transport-consumer</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerWithoutATransportTests.cs:AddTransportConsumer_WithNoTransport_BuildsUnderContainerValidationAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerWithoutATransportTests.cs:AddTransportConsumer_WithNoTransport_StartsNoConsumerAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportConsumerWithoutATransportTests.cs:AddTransportConsumer_WithTheInProcessTransport_StartsTheConsumerAsBeforeAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/DependencyInjection/RealCompositionValidationTests.cs:ATransportConsumerWithoutATransport_IsNotAGapAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/DependencyInjection/RealCompositionValidationTests.cs:ATransportConsumerWithATransport_IsCheckedForWhatItsWorkerNeedsAsync</tests>
  private static void _addConsumerWorker(IServiceCollection services) {
    // A factory rather than a type registration: container validation (ValidateOnBuild) activates a type
    // registration's constructor graph, which needs a transport. A null result is what GetService returns,
    // and the forwards below read it. Registration validation reads this factory's shape (#1907): what the
    // branch that builds the worker resolves is required only when a transport is registered, so a broker-less
    // host starts and a host with a broker is checked for every service the worker needs.
    services.TryAdd(ServiceDescriptor.Singleton<TransportConsumerWorker>(sp => sp.GetService<ITransport>() is not { } transport
      ? null!
      : new TransportConsumerWorker(
          transport,
          sp.GetRequiredService<TransportConsumerOptions>(),
          sp.GetRequiredService<SubscriptionResilienceOptions>(),
          sp.GetRequiredService<IServiceScopeFactory>(),
          sp.GetRequiredService<System.Text.Json.JsonSerializerOptions>(),
          sp.GetRequiredService<OrderedStreamProcessor>(),
          sp.GetRequiredService<TransportMetrics>(),
          sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<TransportConsumerWorker>>(),
          sp.GetRequiredService<IServiceInstanceProvider>(),
          sp.GetRequiredService<IOptions<RoutingOptions>>(),
          sp.GetRequiredService<IWorkChannelWriter>(),
          sp.GetRequiredService<IOptions<ClaimWorkerOptions>>(),
          sp.GetRequiredService<IReceptorRegistryQuery>(),
          sp.GetRequiredService<IReceptorRegistry>(),
          sp.GetRequiredService<IEphemeralModeResolver>(),
          sp.GetRequiredService<IEventMarkerResolver>(),
          sp.GetRequiredService<IOptions<ControlClassOptions>>(),
          sp.GetService<TransportBatchOptions>(),
          sp.GetService<Tags.ControlClassResolver>(),
          sp.GetService<TimeProvider>(),
          sp.GetRequiredService<DeadLetterLoggingOptions>(),
          // #2045: the instance's one run permit, when the host runs the worker pipeline (which registers it).
          sp.GetService<Whizbang.Core.RunControl.WhizbangRunPermit>()) {
        // #2712: the operating state, which the transport registration always brings.
        OperatingState = sp.GetService<Whizbang.Core.OperatingMode.IOperatingState>(),
      }));
    // #2712: the consumer is one of Whizbang's own operating-mode gates: a tightening pauses its subscriptions before
    // participants hear of it; a loosening resumes them last.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.OperatingMode.IOperatingModeGate, TransportConsumerWorkerGate>(
      static sp => new TransportConsumerWorkerGate(sp)));
    // The consumer dead-letters what it cannot store, so the level option binds here too: a host can register the
    // consumer without the worker pipeline (#1901).
    Whizbang.Core.Configuration.ProcessWideOptionsBinding.AddDeadLetterLogging(services);

    services.TryAddSingleton<NoTransportConfiguredNotice>();
    // Singleton + forwards so the SAME worker instance is the hosted service and the readiness contributor:
    // Ready composes its SubscriptionsReady signal. The worker is hosted to start at Accept commands (#1636, owner
    // decision 2026-11-02): it receives while the read models catch up, and never before the instance's row records
    // that it is eligible for work. With no transport the notice stands in, and does no database work.
    services.AddSingleton<IHostedService>(sp =>
      sp.GetService<TransportConsumerWorker>() is { } worker
        ? new Whizbang.Core.Startup.StartupStageGatedService<TransportConsumerWorker>(worker,
          Whizbang.Core.Startup.StartupStage.AcceptingCommands,
          sp.GetService<Whizbang.Core.Startup.IStartupStageGate>(),
          Whizbang.Core.Startup.StartupStageGatedServiceCollectionExtensions.SchemaReadyGateOf(sp))
        : sp.GetRequiredService<NoTransportConfiguredNotice>());
    services.AddSingleton<Whizbang.Core.Startup.IStartupReadinessContributor>(sp =>
      (Whizbang.Core.Startup.IStartupReadinessContributor?)sp.GetService<TransportConsumerWorker>()
        ?? sp.GetRequiredService<NoTransportConfiguredNotice>());
  }

  /// <summary>
  /// Registers broker filtering once (#2835): the options bound from each transport's <c>BrokerFiltering</c> section
  /// over the code values, the record of subscriptions whose exclusions are not applied, and the
  /// <c>whizbang_broker_filtering</c> health check that reports them.
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs:AddTransportConsumer_RegistersTheBrokerFilteringHealthCheckOnceAsync</tests>
  private static void _addBrokerFiltering(IServiceCollection services) {
    if (services.Any(d => d.ServiceType == typeof(BrokerFilteringStatus))) {
      return;
    }
    // The code values; each transport binds its own copy (TransportBrokerFiltering).
    services.TryAddSingleton<BrokerFilteringOptions>();
    services.AddSingleton(sp => new BrokerFilteringStatus(sp.GetService<TransportMetrics>()));
    services.TryAddSingleton(sp => new TransportBrokerFiltering(sp));
    services.AddHealthChecks()
      .Add(new Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckRegistration(
        BrokerFilteringHealthCheck.NAME,
        // A partly composed host (no status registered) gets a check that reports nothing, not one that throws.
        sp => new BrokerFilteringHealthCheck(sp.GetService<BrokerFilteringStatus>() ?? new BrokerFilteringStatus()),
        failureStatus: Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded,
        tags: ["transport", BrokerFilteringHealthCheck.NAME]));
  }

  /// <summary>
  /// The consumer's options: every destination the routing strategies subscribe this service to,
  /// then the caller's additional destinations, then the configured ones.
  /// </summary>
  /// <exception cref="InvalidOperationException">WithRouting() was not called first.</exception>
  private static TransportConsumerOptions _buildConsumerOptions(
      IServiceProvider sp, List<TransportDestination> additionalDestinations) {
    var options = new TransportConsumerOptions();

    // Check if WithRouting() was called by looking for the marker
    if (sp.GetService<IRoutingConfigured>() is null) {
      throw new InvalidOperationException(
          "WithRouting() must be called before AddTransportConsumer(). " +
          "Call builder.WithRouting(routing => ...) to configure routing options first.");
    }

    // Get routing options - guaranteed to exist since WithRouting was called
    var routingOptions = sp.GetRequiredService<IOptions<RoutingOptions>>();

    // Get event subscription discovery (may be null if not registered)
    var discovery = sp.GetService<EventSubscriptionDiscovery>()
        ?? new EventSubscriptionDiscovery(routingOptions, sp.GetRequiredService<IEventNamespaceRegistry>(), [],
          sp.GetService<IConsumerRegistry>(), sp.GetService<IMessageTypeCatalog>(), sp.GetService<MessageUpcasterPipeline>());

    // Get service name from provider or use fallback
    var serviceName = _getServiceName(sp);

    // Build and populate destinations using TransportSubscriptionBuilder.
    // The inbox strategy resolves from DI (options fallback inside the builder) and the
    // receptor registry feeds the handled-message enumeration into the subscription
    // context (topology arc phase 3).
    // #2835: the transport's own broker filtering, from its own configuration section.
    var exclusionSupport = sp.GetService<IBrokerExclusionSupport>();
    var subscriptionBuilder = new TransportSubscriptionBuilder(
        routingOptions,
        discovery,
        serviceName,
        sp.GetService<IInboxRoutingStrategy>(),
        sp.GetRequiredService<Messaging.IReceptorRegistryQuery>(),
        // The excluded-event-types checks (#2175) warn on a type the application does not declare and log what each
        // event subscription excludes.
        sp.GetService<IMessageTypeCatalog>(),
        sp.GetService<Microsoft.Extensions.Logging.ILogger<TransportSubscriptionBuilder>>()) {
      // Commands handled by receptors registered at startup join the handled-message enumeration (#2694).
      RuntimeCommandSubscriptions = [.. sp.GetServices<IRuntimeCommandSubscription>()],
      // #2835: what each event subscription converges on at the broker, and a type a tag hook here acts on counts as
      // consumed for the excluded-event-types check.
      BrokerFiltering = sp.GetRequiredService<TransportBrokerFiltering>().For(exclusionSupport?.TransportName),
      ExclusionSupport = exclusionSupport,
      FilteringStatus = sp.GetService<BrokerFilteringStatus>(),
      HookedTagAttributes = HookedTagAttributesOf(sp),
    };

    subscriptionBuilder.ConfigureOptions(options);

    // Add any additional custom destinations, then the configured ones (#1012)
    options.Destinations.AddRange(additionalDestinations);

    return TransportConsumerOptionsBinder.Bind(sp, options);
  }

  /// <summary>The tag attributes this host has hooks for (#2835), from its core options; empty without them.</summary>
  /// <param name="sp">The service provider.</param>
  /// <returns>The hooked tag attribute types.</returns>
  internal static IReadOnlySet<Type> HookedTagAttributesOf(IServiceProvider sp) =>
    HookedTagTypes.AttributesOf(sp.GetService<Whizbang.Core.Configuration.WhizbangCoreOptions>());

  /// <summary>
  /// Gets the service name from <see cref="IServiceInstanceProvider"/> or falls back to assembly name.
  /// </summary>
  private static string _getServiceName(IServiceProvider sp)
    => ResolveServiceName(sp, static () => System.Reflection.Assembly.GetEntryAssembly() is { } entry ? TypeNameFormatter.AssemblySimpleName(entry) : null);

  /// <summary>
  /// The service-name fallback chain, with the entry-assembly lookup supplied by the caller.
  /// Internal with that parameter because a hosted process always has an entry assembly, so the
  /// last fallback is unreachable in a test host — and it is the one that decides what a service
  /// with no identity at all calls itself on the wire, which is worth pinning rather than assuming.
  /// </summary>
  internal static string ResolveServiceName(IServiceProvider sp, Func<string?> entryAssemblyName) {
    // Try to get from IServiceInstanceProvider first
    var instanceProvider = sp.GetService<IServiceInstanceProvider>();
    if (instanceProvider is not null) {
      return instanceProvider.ServiceName;
    }

    // Fall back to entry assembly name
    var assemblyName = entryAssemblyName();
    if (!string.IsNullOrWhiteSpace(assemblyName)) {
      return assemblyName;
    }

    // Ultimate fallback
    return "UnknownService";
  }
}

/// <summary>
/// The transport consumer as one of Whizbang's operating-mode gates (#2712), resolved when a transition is applied, so
/// registering the gate never builds the consumer (or its transport) early. A host with no transport has no consumer,
/// and the gate does nothing.
/// </summary>
/// <param name="services">Where the consumer is resolved.</param>
/// <docs>operations/operating-mode/framework-behavior#consumers</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeGateRegistrationTests.cs</tests>
internal sealed class TransportConsumerWorkerGate(IServiceProvider services) : Whizbang.Core.OperatingMode.IOperatingModeGate {
  /// <inheritdoc />
  public Task ApplyAsync(Whizbang.Core.OperatingMode.OperatingStateSnapshot state, CancellationToken cancellationToken) =>
    services.GetService<TransportConsumerWorker>() is { } consumer ? consumer.ApplyAsync(state, cancellationToken) : Task.CompletedTask;
}
