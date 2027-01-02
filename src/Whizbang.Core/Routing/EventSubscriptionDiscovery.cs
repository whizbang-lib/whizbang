// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Routing;

/// <summary>
/// Service for discovering event namespaces that a service should subscribe to.
/// Combines auto-discovered namespaces (from perspectives/receptors) with manual subscriptions.
/// </summary>
/// <remarks>
/// <para>
/// Event subscriptions are determined by:
/// 1. Auto-discovery: Namespaces from <see cref="EventNamespaceRegistry"/> (populated by module initializers)
/// 2. Runtime subscriptions: topics of events consumed through receptors registered at startup
///    (<see cref="IRuntimeEventSubscription"/>)
/// 3. Manual subscriptions: Namespaces configured via RoutingOptions.SubscribeTo()
/// </para>
/// <para>
/// Use this service at transport startup to determine which event topics to subscribe to.
/// </para>
/// </remarks>
/// <docs>fundamentals/dispatcher/routing#event-subscription-discovery</docs>
public sealed class EventSubscriptionDiscovery {
  private readonly IEventNamespaceRegistry _registry;
  private readonly RoutingOptions _routingOptions;
  private readonly IRuntimeEventSubscription[] _runtimeSubscriptions;
  private readonly IConsumerRegistry? _consumers;
  private readonly IMessageTypeCatalog? _catalog;
  private readonly MessageUpcasterPipeline? _upcasters;

  /// <summary>
  /// Creates a new event subscription discovery service with no events consumed through receptors
  /// registered at startup.
  /// </summary>
  /// <param name="routingOptions">Routing options containing manual subscriptions.</param>
  /// <param name="registry">Event namespace registry for testing (optional). When null, uses static <see cref="EventNamespaceRegistry"/>.</param>
  public EventSubscriptionDiscovery(
      IOptions<RoutingOptions> routingOptions,
      IEventNamespaceRegistry registry)
    : this(routingOptions, registry, []) {
  }

  /// <summary>
  /// Creates a new event subscription discovery service that knows no former names: a consumed type's topic is its
  /// current namespace's alone.
  /// </summary>
  /// <param name="routingOptions">Routing options containing manual subscriptions.</param>
  /// <param name="registry">The compile-time event namespace registry.</param>
  /// <param name="runtimeSubscriptions">Events consumed through receptors registered at startup.</param>
  /// <docs>fundamentals/dispatcher/routing#runtime-event-subscriptions</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/RuntimeEventSubscriptionTests.cs:DiscoverEventNamespaces_RuntimeSubscription_SubscribesToTheEventsTopicAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/RuntimeEventSubscriptionTests.cs:Constructor_NullRuntimeSubscriptions_ThrowsAsync</tests>
  public EventSubscriptionDiscovery(
      IOptions<RoutingOptions> routingOptions,
      IEventNamespaceRegistry registry,
      IEnumerable<IRuntimeEventSubscription> runtimeSubscriptions)
    : this(routingOptions, registry, runtimeSubscriptions, consumers: null, catalog: null) {
  }

  /// <summary>
  /// Creates a new event subscription discovery service. This is the constructor the container uses, so every
  /// <see cref="IRuntimeEventSubscription"/> a host or library registered is subscribed alongside the compile-time
  /// discoveries, and so is the former namespace of each consumed event a rename moved.
  /// </summary>
  /// <param name="routingOptions">Routing options containing manual subscriptions.</param>
  /// <param name="registry">The compile-time event namespace registry.</param>
  /// <param name="runtimeSubscriptions">Events consumed through receptors registered at startup.</param>
  /// <param name="consumers">What this service consumes, or null.</param>
  /// <param name="catalog">The application's message types with their former names, or null.</param>
  /// <docs>fundamentals/identity/pinned-type-ledger#what-a-rename-keeps</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/EventSubscriptionFormerNamespaceTests.cs</tests>
  public EventSubscriptionDiscovery(
      IOptions<RoutingOptions> routingOptions,
      IEventNamespaceRegistry registry,
      IEnumerable<IRuntimeEventSubscription> runtimeSubscriptions,
      IConsumerRegistry? consumers,
      IMessageTypeCatalog? catalog,
      MessageUpcasterPipeline? upcasters = null) {
    ArgumentNullException.ThrowIfNull(routingOptions);
    ArgumentNullException.ThrowIfNull(runtimeSubscriptions);
    _routingOptions = routingOptions.Value;
    _registry = registry;
    _runtimeSubscriptions = [.. runtimeSubscriptions];
    _consumers = consumers;
    _catalog = catalog;
    _upcasters = upcasters;
  }

  /// <summary>
  /// Discovers all event namespaces that this service should subscribe to.
  /// Excludes namespaces that overlap with owned domains (this service publishes those, not subscribes).
  /// </summary>
  /// <returns>Combined set of event namespaces from auto-discovery and manual configuration, excluding owned namespaces.</returns>
  /// <exception cref="InvalidOperationException">Thrown when a manually subscribed namespace is also
  /// owned and not absorbed — see <see cref="RoutingOptions.ThrowIfSubscribedNamespaceIsOwned"/>.</exception>
  /// <docs>fundamentals/dispatcher/routing#owned-and-subscribed</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/EventSubscriptionDiscoveryTests.cs:DiscoverEventNamespaces_ManualSubscriptionOnOwnedNamespace_ThrowsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/EventSubscriptionDiscoveryTests.cs:DiscoverEventNamespaces_ExcludesOwnedDomainChildNamespacesAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/RuntimeEventSubscriptionTests.cs:DiscoverEventNamespaces_RuntimeAndCompileTimeConsumersOfOneTopic_SubscribeOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/RuntimeEventSubscriptionTests.cs:DiscoverEventNamespaces_RuntimeSubscriptionOnAnOwnedNamespace_IsLeftOutLikeACompileTimeOneAsync</tests>
  public IReadOnlySet<string> DiscoverEventNamespaces() {
    // Defense in depth (issue #636): the WithRouting factory refuses an owned-and-subscribed
    // namespace at first resolution, but hand-constructed options never pass through the factory.
    // Refusing here too means the contradiction can never reach the owned-domain subtraction below
    // and be discarded silently.
    _routingOptions.ThrowIfSubscribedNamespaceIsOwned();

    var namespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // Add auto-discovered namespaces from perspectives and receptors
    // Use injected registry (for testing) or static registry (production)
    var autoNamespaces = _registry.GetAllEventNamespaces();

    foreach (var ns in autoNamespaces) {
      namespaces.Add(ns);
    }

    // Add the topics of events consumed through receptors registered at startup. They join the
    // compile-time set BEFORE the owned-domain subtraction, so such an event is subscribed exactly
    // as a generated receptor for it would be — and a topic both kinds consume is subscribed once.
    // The topic is the one the publisher sends the event to (NamespaceRoutingStrategy's default).
    foreach (var subscription in _runtimeSubscriptions) {
      namespaces.Add(NamespaceRoutingStrategy.DefaultTypeToTopic(subscription.EventType));
    }

    // A sender not yet released since a rename moved the type publishes to the former namespace's topic, and a message a
    // local type represents is published to its own sender's.
    namespaces.UnionWith(_otherNamespacesOfConsumedEvents());

    // Add manual subscriptions from RoutingOptions
    foreach (var ns in _routingOptions.SubscribedNamespaces) {
      namespaces.Add(ns);
    }

    // Remove namespaces that overlap with owned domains (exactly, or as children — see
    // OwnedNamespaceMatcher): this service publishes to those, it shouldn't subscribe to them.
    // Only auto-discovered namespaces can reach this point as owned; a MANUAL subscription on an
    // owned namespace was refused above rather than silently discarded here.
    namespaces.RemoveWhere(ns => OwnedNamespaceMatcher.IsOwned(ns, _routingOptions.OwnedDomains));

    // Absorbed namespaces are subscribed unconditionally: add them AFTER the owned-domain subtraction so it
    // can never strip a topic we explicitly chose to absorb, and so the binding is always created (otherwise
    // absorbed events would never reach the transport consumer to be stored).
    foreach (var ns in _routingOptions.AbsorbedNamespaces) {
      namespaces.Add(ns);
    }

    return namespaces;
  }

  private IEnumerable<string> _otherNamespacesOfConsumedEvents() {
    var renamed = RenamedTypeAssociations.From(_catalog, _upcasters);
    if (renamed.Count == 0) {
      return [];
    }
    var consumed = new HashSet<string>(_consumers?.GetConsumedEventTypes() ?? [], StringComparer.Ordinal);
    consumed.UnionWith(RuntimeEventTypes.Select(TypeNameFormatter.Format));
    var wanted = renamed.Where(type => consumed.Contains(type.CurrentName)).ToList();
    _throwIfRepresentedEventIsOwned(wanted);
    return wanted
      .SelectMany(type => type.FormerNames)
      .Select(TypeNameFormatter.GetNamespace)
      .OfType<string>()
      .Select(ns => ns.ToLowerInvariant());
  }

  // A former name in an owned namespace is this service's own and needs no subscription. A represented one never is: this
  // service has no type for it, so somebody else publishes it, and dropped with the owned namespaces it would never arrive.
  private void _throwIfRepresentedEventIsOwned(List<RenamedMessageType> wanted) {
    var represented = MessageRepresentations.Registered.GetAll().Select(static r => r.Message).ToHashSet(StringComparer.Ordinal);
    var contradictions = wanted
      .SelectMany(type => type.FormerNames.Where(represented.Contains).Select(message => (type.CurrentName, Message: message, Namespace: TypeNameFormatter.GetNamespace(message)?.ToLowerInvariant())))
      .Where(r => r.Namespace is not null && !_routingOptions.AbsorbedNamespaces.Contains(r.Namespace)
        && OwnedNamespaceMatcher.IsOwned(r.Namespace, _routingOptions.OwnedDomains))
      .Select(static r => $"'{r.Message}' (represented by '{r.CurrentName}')").ToList();
    if (contradictions.Count > 0) {
      throw new InvalidOperationException(
        "This service represents events of namespaces that are also declared as owned: " + string.Join(", ", contradictions)
        + ". A service does not subscribe to the namespaces it owns, so these events would never arrive. Either remove the "
        + "ownership, or call AbsorbNamespaces(...) for the namespace to subscribe to it anyway.");
    }
  }

  /// <summary>The events consumed through receptors registered at startup (<see cref="IRuntimeEventSubscription"/>):
  /// consumed types the excluded-event-types check (#2175) must refuse to exclude.</summary>
  internal IEnumerable<Type> RuntimeEventTypes => _runtimeSubscriptions.Select(subscription => subscription.EventType);

  /// <summary>
  /// Gets only the auto-discovered event namespaces (from perspectives and receptors).
  /// </summary>
  /// <returns>Set of auto-discovered event namespaces.</returns>
  public IReadOnlySet<string> GetAutoDiscoveredNamespaces() {
    // Use injected registry (for testing) or static registry (production)
    return _registry.GetAllEventNamespaces();
  }

  /// <summary>
  /// Gets only the manually configured event namespaces.
  /// </summary>
  /// <returns>Set of manually configured event namespaces.</returns>
  public IReadOnlySet<string> GetManualSubscriptions() {
    return _routingOptions.SubscribedNamespaces;
  }
}

/// <summary>
/// Extension methods for registering EventSubscriptionDiscovery.
/// </summary>
public static class EventSubscriptionDiscoveryExtensions {
  /// <summary>
  /// Adds the EventSubscriptionDiscovery service to the service collection.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The service collection for chaining.</returns>
  public static IServiceCollection AddEventSubscriptionDiscovery(this IServiceCollection services) {
    services.TryAddWhizbangDefaults();
    services.AddSingleton<EventSubscriptionDiscovery>();
    return services;
  }
}
