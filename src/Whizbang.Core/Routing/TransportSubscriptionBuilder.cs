// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Routing;

/// <summary>
/// Builds transport destinations for subscribing to commands and events.
/// Uses auto-discovered event namespaces combined with manual routing configuration.
/// </summary>
/// <remarks>
/// <para>
/// This builder integrates:
/// - InboxRoutingStrategy: Determines command subscription (topic + filter)
/// - EventSubscriptionDiscovery: Discovers event namespaces from perspectives/receptors
/// - RoutingOptions: Contains manual subscriptions and owned domains
/// </para>
/// <para>
/// Use this at transport startup to configure TransportConsumerOptions with
/// appropriate subscriptions for both commands (inbox) and events (namespace topics).
/// </para>
/// </remarks>
/// <docs>fundamentals/dispatcher/routing#transport-subscription-builder</docs>
public sealed partial class TransportSubscriptionBuilder {
  private readonly RoutingOptions _routingOptions;
  private readonly EventSubscriptionDiscovery _discovery;
  private readonly string _serviceName;
  private readonly IInboxRoutingStrategy? _inboxStrategy;
  private readonly Messaging.IReceptorRegistryQuery _receptorRegistry;
  private readonly IMessageTypeCatalog? _messageCatalog;
  private readonly ILogger _logger;

  /// <summary>
  /// Creates a new transport subscription builder.
  /// </summary>
  /// <param name="routingOptions">Routing options containing owned domains and inbox strategy.</param>
  /// <param name="discovery">Event subscription discovery service.</param>
  /// <param name="serviceName">Name of this service (used for subscription naming).</param>
  /// <param name="inboxStrategy">DI-resolved inbox routing strategy; when supplied it takes
  /// precedence over <see cref="RoutingOptions.InboxStrategy"/> (topology arc phase 3 fix —
  /// the builder previously read the strategy off options only, silently ignoring a
  /// DI-registered override). Null falls back to the options strategy.</param>
  /// <param name="receptorRegistry">Receptor registry query; its
  /// <see cref="Messaging.IReceptorRegistryQuery.GetHandledMessages"/> enumeration feeds the
  /// <see cref="InboxSubscriptionContext"/>.</param>
  public TransportSubscriptionBuilder(
      IOptions<RoutingOptions> routingOptions,
      EventSubscriptionDiscovery discovery,
      string serviceName,
      IInboxRoutingStrategy? inboxStrategy,
      Messaging.IReceptorRegistryQuery receptorRegistry)
    : this(routingOptions, discovery, serviceName, inboxStrategy, receptorRegistry, null, null) {
  }

  /// <summary>
  /// Creates a new transport subscription builder that checks the opt-out list of event types (#2175) against the
  /// application's message types and logs what it excludes.
  /// </summary>
  /// <param name="routingOptions">Routing options containing owned domains, inbox strategy and excluded event types.</param>
  /// <param name="discovery">Event subscription discovery service.</param>
  /// <param name="serviceName">Name of this service (used for subscription naming).</param>
  /// <param name="inboxStrategy">DI-resolved inbox routing strategy; null falls back to the options strategy.</param>
  /// <param name="receptorRegistry">Receptor registry query: the handled-message enumeration and what this service
  /// consumes.</param>
  /// <param name="messageCatalog">The application's message types; an excluded type missing from it is a warning.
  /// Null skips that check.</param>
  /// <param name="logger">Receives the excluded-event-types warnings and the effective exclusions; null discards
  /// them.</param>
  /// <docs>fundamentals/dispatcher/routing#excluded-event-types</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/TransportSubscriptionBuilderExcludedEventTypesTests.cs:BuildEventDestinations_ExcludedType_IsOnlyOnItsOwnTopicAsync</tests>
  public TransportSubscriptionBuilder(
      IOptions<RoutingOptions> routingOptions,
      EventSubscriptionDiscovery discovery,
      string serviceName,
      IInboxRoutingStrategy? inboxStrategy,
      Messaging.IReceptorRegistryQuery receptorRegistry,
      IMessageTypeCatalog? messageCatalog,
      ILogger? logger) {
    ArgumentNullException.ThrowIfNull(routingOptions);
    ArgumentNullException.ThrowIfNull(discovery);
    ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
    ArgumentNullException.ThrowIfNull(receptorRegistry);

    _routingOptions = routingOptions.Value;
    _discovery = discovery;
    _serviceName = serviceName;
    _inboxStrategy = inboxStrategy;
    _receptorRegistry = receptorRegistry;
    _messageCatalog = messageCatalog;
    _logger = logger ?? NullLogger.Instance;
  }

  /// <summary>
  /// The metadata key every event destination carries (#2175): the subjects (<see cref="EventSubject"/>) its
  /// subscription excludes, as a string array, empty when it excludes nothing. A transport that filters at the broker
  /// converges the subscription to it; an empty list means deliver every event on the topic.
  /// </summary>
  /// <docs>fundamentals/dispatcher/routing#excluded-event-types</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/TransportSubscriptionBuilderExcludedEventTypesTests.cs:BuildEventDestinations_NothingExcluded_EveryDestinationCarriesAnEmptyListAsync</tests>
  public static string ExcludedEventSubjectsMetadataKey => EXCLUDED_EVENT_SUBJECTS_METADATA_KEY;

  /// <summary>
  /// The metadata key a destination carries when its subscription admits only messages addressed to its service or to
  /// every service (#2847: the addressed-delivery control topic): the service's normalized name. A transport that filters
  /// at the broker gives the subscription two fixed correlation rules, <c>whizbang.to.&lt;service&gt;</c> = true and
  /// <c>whizbang.broadcast</c> = true; one that cannot delivers everything and the listener ignores what is not for it.
  /// </summary>
  /// <docs>messaging/addressed-delivery#the-handshake</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedStampingTransportTests.cs:TheSubscription_IsTheServicesOwn_AndNamesItsRecipientForTheBrokerRulesAsync</tests>
  public static string AddressedRecipientMetadataKey => "AddressedRecipient";

  /// <summary>Backing constant for <see cref="ExcludedEventSubjectsMetadataKey"/>.</summary>
  private const string EXCLUDED_EVENT_SUBJECTS_METADATA_KEY = "ExcludedEventSubjects";

  /// <summary>
  /// The metadata key every event destination carries (#2835): the <see cref="BrokerFilteringMode"/> its subscription
  /// is converged on, as a string. <see cref="BrokerFilteringMode.ReceiveEverything"/> when the mode is configured or
  /// when the exclusions cannot be applied at the broker; the excluded subjects are then empty.
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs:BuildEventDestinations_ExclusionApplies_KeepsTheSubjectsAndCarriesExcludeAsync</tests>
  public static string BrokerFilteringModeMetadataKey => BROKER_FILTERING_MODE_METADATA_KEY;

  /// <summary>Backing constant for <see cref="BrokerFilteringModeMetadataKey"/>.</summary>
  private const string BROKER_FILTERING_MODE_METADATA_KEY = "BrokerFilteringMode";

  /// <summary>
  /// Broker filtering for the event destinations (#2835). Null behaves as the defaults: <see cref="BrokerFilteringMode.Exclude"/>,
  /// falling back rather than failing startup.
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs:BuildEventDestinations_ReceiveEverything_CarriesNoSubjectsAsync</tests>
  public BrokerFilteringOptions? BrokerFiltering { get; init; }

  /// <summary>
  /// What the transport can exclude at the broker (#2835). Null when the transport registered none: the exclusions are
  /// then handed to the transport as they are.
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs:BuildEventDestinations_FilterTooLong_FallsBackToReceiveEverythingAsync</tests>
  public IBrokerExclusionSupport? ExclusionSupport { get; init; }

  /// <summary>Receives the subscriptions whose exclusions are not applied (#2835); null records nothing.</summary>
  internal BrokerFilteringStatus? FilteringStatus { get; init; }

  /// <summary>The tag attributes this host has hooks for: a type carrying one is consumed here (#2835).</summary>
  internal IReadOnlySet<Type> HookedTagAttributes { get; init; } = new HashSet<Type>();

  /// <summary>
  /// Builds all transport destinations for subscription.
  /// Includes inbox (command) and event namespace subscriptions.
  /// </summary>
  /// <returns>List of transport destinations to subscribe to.</returns>
  public IReadOnlyList<TransportDestination> BuildDestinations() {
    var destinations = new List<TransportDestination>();

    // Add inbox subscriptions for commands (plural seam — one destination per subscription)
    destinations.AddRange(BuildInboxDestinations());

    // Add event namespace subscriptions
    var eventDestinations = BuildEventDestinations();
    destinations.AddRange(eventDestinations);

    return destinations;
  }

  /// <summary>
  /// Builds the inbox destination for receiving commands.
  /// </summary>
  /// <remarks>Legacy singular surface — returns the first destination of
  /// <see cref="BuildInboxDestinations"/> (both built-in strategies produce exactly one;
  /// multi-subscription strategies should be consumed via the plural method).</remarks>
  /// <returns>Inbox transport destination, or null if no inbox subscription needed.</returns>
  public TransportDestination? BuildInboxDestination() {
    var destinations = BuildInboxDestinations();
    return destinations.Count > 0 ? destinations[0] : null;
  }

  /// <summary>
  /// The commands this host handles through receptors registered at startup (<see cref="IRuntimeCommandSubscription"/>),
  /// which join the handled-message enumeration the inbox subscriptions are derived from. Empty by default.
  /// </summary>
  /// <docs>fundamentals/dispatcher/routing#runtime-command-subscriptions</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/RuntimeCommandSubscriptionTests.cs:BuildInboxDestinations_RuntimeCommand_IsInTheHandledMessagesTheStrategyReadsAsync</tests>
  public IReadOnlyList<IRuntimeCommandSubscription> RuntimeCommandSubscriptions { get; init; } = [];

  /// <summary>
  /// Builds one transport destination per inbox subscription returned by the strategy's
  /// plural <see cref="IInboxRoutingStrategy.GetSubscriptions"/> seam (topology arc
  /// phase 3). The strategy is resolved from DI when one was supplied, falling back to
  /// <see cref="RoutingOptions.InboxStrategy"/>; the subscription context carries the
  /// receptor registry's handled-message enumeration when the registry is resolvable.
  /// </summary>
  /// <returns>All inbox transport destinations; empty if no inbox strategy is configured.</returns>
  /// <docs>fundamentals/dispatcher/routing#transport-subscription-builder</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/TransportSubscriptionBuilderTests.cs:BuildInboxDestinations_SharedTopicStrategy_BitIdenticalToSingularPathAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/TransportSubscriptionBuilderTests.cs:BuildInboxDestinations_MultiSubscriptionStrategy_BuildsOneDestinationPerSubscriptionAsync</tests>
  public IReadOnlyList<TransportDestination> BuildInboxDestinations() {
    // DI-resolved strategy wins; options is the fallback (plan-flagged fix: the strategy
    // was read off options only, silently ignoring a DI-registered override). The fallback is
    // never null — RoutingOptions sets it in its constructor and SetInboxStrategy rejects null —
    // so the coalesce always answers and there is nothing left to guard against.
    var inboxStrategy = _inboxStrategy ?? _routingOptions.InboxStrategy;

    var context = new InboxSubscriptionContext(
        _serviceName,
        _routingOptions.OwnedDomains,
        RenamedHandledMessages.WithFormerNames(
          RuntimeCommandSubscriptionExtensions.WithRuntimeCommands(_receptorRegistry.GetHandledMessages(), RuntimeCommandSubscriptions),
          _messageCatalog)) {
      // Consumed event namespaces reuse EventSubscriptionDiscovery (perspectives + event
      // receptors + manual subscriptions) — the composite/raw-carry surface for strategies
      // computing "namespaces this service consumes ANY constituent from" (phase 5).
      ConsumedEventNamespaces = _discovery.DiscoverEventNamespaces()
    };

    var subscriptions = inboxStrategy.GetSubscriptions(context);
    var destinations = new List<TransportDestination>(subscriptions.Count);
    foreach (var subscription in subscriptions) {
      // Build metadata dictionary from InboxSubscription metadata
      var metadata = _buildMetadata(subscription);

      // Add SubscriberName for deterministic queue naming (critical for competing consumers)
      metadata ??= [];
      metadata["SubscriberName"] = JsonElementHelper.FromString(_serviceName);

      destinations.Add(new TransportDestination(
          Address: subscription.Topic,
          RoutingKey: subscription.FilterExpression,
          Metadata: metadata));
    }

    return destinations;
  }

  /// <summary>
  /// Builds destinations for all event namespaces.
  /// Combines auto-discovered and manually configured namespaces.
  /// </summary>
  /// <returns>List of event transport destinations.</returns>
  /// <exception cref="InvalidOperationException">Thrown when an excluded event type is one this service consumes
  /// (#2175).</exception>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/TransportSubscriptionBuilderExcludedEventTypesTests.cs:BuildEventDestinations_ExcludedType_IsOnlyOnItsOwnTopicAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/TransportSubscriptionBuilderExcludedEventTypesTests.cs:BuildDestinations_ExcludedTypeThisServiceConsumes_FailsAsync</tests>
  public IReadOnlyList<TransportDestination> BuildEventDestinations() {
    var eventNamespaces = _discovery.DiscoverEventNamespaces();
    var destinations = new List<TransportDestination>();

    // The opt-out list (#2175), checked here so every path that builds event destinations refuses an excluded type
    // this service consumes. Each destination carries its subjects, empty when it excludes nothing, so a transport
    // converges a subscription back to delivering everything when a type leaves the list.
    var excluded = ExcludedEventTypePlanner.Plan(
      _routingOptions, eventNamespaces, _receptorRegistry, _discovery.RuntimeEventTypes, _messageCatalog, _logger,
      HookedTagAttributes);

    // #2835: the broker filtering mode decides what each subscription converges on, and an exclusion that cannot be
    // applied at the broker falls back to receiving everything, visibly, or fails startup when that was asked for.
    var filtering = BrokerFiltering ?? new BrokerFilteringOptions();
    var cannotApply = new List<BrokerFilteringStatus.Entry>();
    foreach (var ns in eventNamespaces) {
      var (subjects, mode) = _brokerFilterFor(ns, excluded[ns], filtering, cannotApply);

      // Add SubscriberName for deterministic queue naming (critical for competing consumers)
      var metadata = new Dictionary<string, System.Text.Json.JsonElement> {
        ["SubscriberName"] = JsonElementHelper.FromString(_serviceName),
        [EXCLUDED_EVENT_SUBJECTS_METADATA_KEY] = JsonElementHelper.FromStringArray(subjects),
        [BROKER_FILTERING_MODE_METADATA_KEY] = JsonElementHelper.FromString(mode.ToString()),
      };

      destinations.Add(new TransportDestination(
          Address: ns,
          RoutingKey: "#", // Subscribe to all messages in namespace
          Metadata: metadata));
    }

    if (cannotApply.Count > 0) {
      var transport = ExclusionSupport?.TransportName ?? "<transport>";
      throw new InvalidOperationException(
        "Excluded event types cannot be applied at the broker for: "
        + string.Join("; ", cannotApply.Select(e => $"topic '{e.Topic}' (subscription '{e.Subscription}'): {e.Reason}"))
        + $". Startup fails because {TransportConfigurationSection.ROOT}:{transport}:BrokerFiltering:FailStartupWhenExclusionCannotApply "
        + "is true. Exclude fewer event types on the topic, stop absorbing its namespace, or set the option to false so "
        + "the subscription receives every event and the receive boundary discards what nothing here consumes.");
    }

    return destinations;
  }

  /// <summary>The transport name recorded when no transport registered its exclusion support.</summary>
  private const string UNKNOWN_TRANSPORT = "unknown";

  /// <summary>
  /// The subjects one event subscription excludes and the mode it converges on (#2835). A subscription whose exclusion
  /// cannot be applied is recorded and receives everything; one that should fail startup is added to
  /// <paramref name="cannotApply"/>.
  /// </summary>
  private (IReadOnlyList<string> Subjects, BrokerFilteringMode Mode) _brokerFilterFor(
      string topic,
      IReadOnlyList<string> subjects,
      BrokerFilteringOptions filtering,
      List<BrokerFilteringStatus.Entry> cannotApply) {
    if (subjects.Count == 0) {
      return (subjects, filtering.Mode);
    }
    if (filtering.Mode == BrokerFilteringMode.ReceiveEverything) {
      LogReceivingEverything(_logger, topic, subjects.Count);
      return ([], BrokerFilteringMode.ReceiveEverything);
    }

    // An absorbed namespace stores every event on it, so none is excluded at the broker. A transport that never
    // excludes at the broker (RabbitMQ) says so on every topic, absorbed or not: it is working as designed there too.
    var transportReason = ExclusionSupport?.WhyExclusionCannotApply(subjects);
    var reason = transportReason != BrokerExclusionNotAppliedReason.TransportHasNoBrokerExclusion
      && _routingOptions.AbsorbedNamespaces.Contains(topic)
      ? BrokerExclusionNotAppliedReason.AbsorbedNamespace
      : transportReason;
    if (reason is not { } notApplied) {
      return (subjects, BrokerFilteringMode.Exclude);
    }

    var entry = new BrokerFilteringStatus.Entry(
      ExclusionSupport?.TransportName ?? UNKNOWN_TRANSPORT,
      topic,
      ExclusionSupport?.SubscriptionNameFor(_serviceName, topic) ?? _serviceName,
      notApplied,
      subjects.Count);
    FilteringStatus?.RecordNotApplied(entry);
    if (entry.IsDegraded) {
      LogExclusionNotApplied(_logger, entry.Topic, entry.Subscription, entry.ExcludedCount, notApplied);
      if (filtering.FailStartupWhenExclusionCannotApply) {
        cannotApply.Add(entry);
      }
    } else {
      LogTransportHasNoBrokerExclusion(_logger, entry.Topic, entry.Subscription, entry.ExcludedCount, notApplied);
    }
    return ([], BrokerFilteringMode.ReceiveEverything);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Event subscription to topic '{Topic}' receives every event (BrokerFiltering:Mode is ReceiveEverything): its {Count} excluded event type(s) are delivered and discarded at the receive boundary")]
  private static partial void LogReceivingEverything(ILogger logger, string topic, int count);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Event subscription {Topic}/{Subscription} excludes {Count} event type(s), but they cannot be applied at the broker ({Reason}): it receives every event on the topic, and the receive boundary discards what nothing here consumes")]
  private static partial void LogExclusionNotApplied(ILogger logger, string topic, string subscription, int count, BrokerExclusionNotAppliedReason reason);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Event subscription {Topic}/{Subscription} excludes {Count} event type(s); the transport filters nothing at the broker ({Reason}), so they are delivered and discarded at the receive boundary")]
  private static partial void LogTransportHasNoBrokerExclusion(ILogger logger, string topic, string subscription, int count, BrokerExclusionNotAppliedReason reason);

  /// <summary>
  /// Configures TransportConsumerOptions with all discovered destinations.
  /// </summary>
  /// <param name="options">Options to configure.</param>
  public void ConfigureOptions(TransportConsumerOptions options) {
    ArgumentNullException.ThrowIfNull(options);

    var destinations = BuildDestinations();
    options.Destinations.AddRange(destinations);
  }

  /// <summary>
  /// Builds metadata dictionary from InboxSubscription metadata,
  /// converting to JsonElement format required by TransportDestination.
  /// </summary>
  private static Dictionary<string, System.Text.Json.JsonElement>? _buildMetadata(
      InboxSubscription subscription) {
    if (subscription.Metadata is null || subscription.Metadata.Count == 0) {
      return null;
    }

    var result = new Dictionary<string, System.Text.Json.JsonElement>();
    foreach (var kvp in subscription.Metadata) {
      // Convert common metadata types to JsonElement
      result[kvp.Key] = kvp.Value switch {
        string s => JsonElementHelper.FromString(s),
        int i => JsonElementHelper.FromInt32(i),
        bool b => JsonElementHelper.FromBoolean(b),
        IEnumerable<string> strings => JsonElementHelper.FromStringArray(strings),
        _ => JsonElementHelper.FromString(kvp.Value?.ToString() ?? "")
      };
    }

    return result;
  }
}

/// <summary>
/// Extension methods for registering TransportSubscriptionBuilder.
/// </summary>
public static class TransportSubscriptionBuilderExtensions {
  /// <summary>
  /// Adds the TransportSubscriptionBuilder to the service collection.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="serviceName">Name of this service.</param>
  /// <returns>The service collection for chaining.</returns>
  public static IServiceCollection AddTransportSubscriptionBuilder(
      this IServiceCollection services,
      string serviceName) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
    services.TryAddWhizbangDefaults();

    services.TryAddSingleton<BrokerFilteringOptions>();
    services.TryAddSingleton(sp => new TransportBrokerFiltering(sp));
    services.AddSingleton(sp => {
      // #2835: the registered transport's own broker filtering, from its own configuration section.
      var exclusionSupport = sp.GetService<IBrokerExclusionSupport>();
      return new TransportSubscriptionBuilder(
          sp.GetRequiredService<IOptions<RoutingOptions>>(),
          sp.GetRequiredService<EventSubscriptionDiscovery>(),
          serviceName,
          sp.GetService<IInboxRoutingStrategy>(),
          sp.GetRequiredService<Messaging.IReceptorRegistryQuery>(),
          sp.GetService<IMessageTypeCatalog>(),
          sp.GetService<ILogger<TransportSubscriptionBuilder>>()) {
        RuntimeCommandSubscriptions = [.. sp.GetServices<IRuntimeCommandSubscription>()],
        BrokerFiltering = sp.GetRequiredService<TransportBrokerFiltering>().For(exclusionSupport?.TransportName),
        ExclusionSupport = exclusionSupport,
        FilteringStatus = sp.GetService<BrokerFilteringStatus>(),
        HookedTagAttributes = TransportConsumerBuilderExtensions.HookedTagAttributesOf(sp),
      };
    });

    TryAddTopologyManifest(services, _ => serviceName);

    return services;
  }

  /// <summary>
  /// TryAdds a <see cref="TopologyManifest"/> factory (topology arc phase 5): the manifest is
  /// built from the registered strategies + receptor registry + message catalog at FIRST
  /// resolve, so <c>TransportConsumerWorker</c> can run manifest-driven DARK provisioning
  /// without any consumer opt-in. When routing is not configured the factory yields an empty
  /// manifest — manifest provisioning then names nothing and provisions nothing.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="serviceNameResolver">Resolves the service name (broker subscription/queue
  /// names derive from it).</param>
  /// <docs>fundamentals/dispatcher/routing#topology-manifest</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/TransportSubscriptionBuilderTests.cs:AddTransportSubscriptionBuilder_MakesTopologyManifestResolvableAsync</tests>
  internal static void TryAddTopologyManifest(
      IServiceCollection services,
      Func<IServiceProvider, string> serviceNameResolver) {
    services.TryAddSingleton(sp => {
      var serviceName = serviceNameResolver(sp);
      var routingOptions = sp.GetOptionsValue<RoutingOptions>();
      var inboxStrategy = sp.GetService<IInboxRoutingStrategy>() ?? routingOptions?.InboxStrategy;
      var outboxStrategy = sp.GetService<IOutboxRoutingStrategy>() ?? routingOptions?.OutboxStrategy;
      if (routingOptions is null || inboxStrategy is null || outboxStrategy is null) {
        // No routing configured: an empty manifest keeps manifest provisioning a no-op.
        return new TopologyManifest(serviceName, [], []);
      }

      var registry = sp.GetRequiredService<Messaging.IReceptorRegistryQuery>();
      var discovery = sp.GetService<EventSubscriptionDiscovery>();
      var context = new InboxSubscriptionContext(
          serviceName,
          routingOptions.OwnedDomains,
          RenamedHandledMessages.WithFormerNames(
            RuntimeCommandSubscriptionExtensions.WithRuntimeCommands(
              registry.GetHandledMessages(), sp.GetServices<IRuntimeCommandSubscription>()),
            sp.GetService<IMessageTypeCatalog>())) {
        ConsumedEventNamespaces = discovery?.DiscoverEventNamespaces()
          ?? System.Collections.Frozen.FrozenSet<string>.Empty
      };
      var catalog = sp.GetService<IMessageTypeCatalog>()?.GetAll()
        ?? (IReadOnlyList<MessageTypeCatalogEntry>)[];

      return TopologyManifestBuilder.Build(outboxStrategy, inboxStrategy, context, catalog);
    });
  }
}
