// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Routing;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Reads "what does this service consume" from the consumer registry (<see cref="IConsumerRegistry"/>), the one
/// registry that answers it, for the callers that need it outside the receive boundary.
/// </summary>
/// <remarks>
/// <para>
/// Which question each type source answers:
/// </para>
/// <list type="bullet">
/// <item><see cref="IConsumerRegistry"/>: the message types something on this service consumes (an inbox or
/// lifecycle receptor, a perspective, a notification tag, the composite fan-out, the collective sink). The receive
/// boundary asks it as a predicate; stream integrity's audit, checkpoint and manifest comparisons, the
/// subscription-expansion backfill and the orphan-inbox janitor read it here.</item>
/// <item><see cref="RoutingOptions.AbsorbedNamespaces"/>: namespaces whose events are stored though nothing consumes
/// them. The receive boundary keeps them, so stream integrity audits them too.</item>
/// <item><see cref="IEventTypeProvider"/>: the event types this service's perspectives fold, plus collective events.
/// Perspective-specific work (the perspective worker's deserialization, the dispatcher's perspective cache) reads it.
/// It is not the consumed set: a service with no perspectives has none, and a receptor-only type is never in it.</item>
/// <item><see cref="IMessageTypeCatalog"/>: every message type the application declares, consumed or not.</item>
/// </list>
/// </remarks>
/// <docs>extending/internals/receptor-registry-query#what-a-service-consumes</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ConsumedMessageTypesTests.cs</tests>
public static class ConsumedMessageTypes {
  /// <summary>
  /// The event types this service consumes, in the assembly-qualified wire form, deduplicated and in ordinal order.
  /// A renamed event is listed under its former names too: an event keeps the name it was stored under, so whoever asks
  /// about its history must ask under each.
  /// Empty when nothing here consumes an event, and when no registry is registered.
  /// </summary>
  /// <param name="services">The service provider to resolve the registry from.</param>
  /// <returns>The consumed event type names.</returns>
  public static IReadOnlyList<string> EventTypeNames(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return EventTypeNames(services, RenamedTypeAssociations.From(services.GetService<IMessageTypeCatalog>()));
  }

  /// <summary>
  /// <see cref="EventTypeNames(IServiceProvider)"/>, over renamed types the caller read already: one reading serves a caller
  /// that uses them again, so a name learned in between is in all of what it does or in none.
  /// </summary>
  /// <param name="services">The service provider to resolve the registry from.</param>
  /// <param name="renamed">The renamed types, as read once by the caller.</param>
  /// <returns>The consumed event type names.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/SubscriptionExpansionWorkerTests.cs:ANameLearnedDuringAPass_IsAskedForByTheNextOne_NeverRegisteredUnaskedAsync</tests>
  internal static IReadOnlyList<string> EventTypeNames(IServiceProvider services, IReadOnlyList<RenamedMessageType> renamed) {
    var consumed = services.GetService<IConsumerRegistry>()?.GetConsumedEventTypes() ?? [];
    if (renamed.Count == 0) {
      return consumed;
    }
    var names = new SortedSet<string>(consumed, StringComparer.Ordinal);
    foreach (var type in renamed.Where(type => names.Contains(type.CurrentName))) {
      names.UnionWith(type.FormerNames);
    }
    return [.. names];
  }

  /// <summary>
  /// The collective event types a <c>[CollectiveApplyFor]</c> handler on this service applies, read from the consumer
  /// registry (<see cref="IConsumerRegistry.GetHandledCollectiveEventTypes"/>): the one answer the startup association
  /// writer and the perspective drain both gate collective work on (#2145).
  /// </summary>
  /// <param name="services">The service provider to resolve the registry from; null when the caller has none.</param>
  /// <returns>The handled collective event types, or <see langword="null"/> when no registry is registered, none is
  /// given, or the registry cannot say. Null gates nothing.</returns>
  /// <docs>fundamentals/messaging/collective-events#only-handled-types-are-queued</docs>
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryHandledCollectiveTests.cs:ConsumedMessageTypes_HandledCollectiveEventTypes_ReadsTheRegisteredRegistryAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryHandledCollectiveTests.cs:ConsumedMessageTypes_HandledCollectiveEventTypes_WithNoRegistry_IsUnknownAsync</tests>
  public static IReadOnlyList<string>? HandledCollectiveEventTypes(IServiceProvider? services) =>
    services?.GetService<IConsumerRegistry>()?.GetHandledCollectiveEventTypes();

  /// <summary>
  /// The event namespaces this service absorbs (<see cref="RoutingOptions.AbsorbNamespaces"/>), lowercase and in
  /// ordinal order: their events are stored here though nothing consumes them. Empty when routing is not configured.
  /// </summary>
  /// <param name="services">The service provider to resolve the routing options from.</param>
  /// <returns>The absorbed namespaces.</returns>
  public static IReadOnlyList<string> AbsorbedNamespaces(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    var absorbed = services.GetService<IOptions<RoutingOptions>>()?.Value.AbsorbedNamespaces ?? new HashSet<string>();
    return [.. absorbed.Order(StringComparer.Ordinal)];
  }

  /// <summary>
  /// The receive boundary's decision as a predicate over payload type names: true when this service keeps an inbound
  /// message of the type (something here consumes it, it is a composite, or the discard policy keeps it, as for an
  /// absorbed namespace). Stream integrity filters what an origin reported through it.
  /// </summary>
  /// <param name="services">The service provider to resolve the registries and the discard policy from.</param>
  /// <returns>The predicate.</returns>
  public static Predicate<string> Keeps(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    var registry = services.GetService<IConsumerRegistry>();
    var runtime = services.GetService<IReceptorRegistry>() ?? NullReceptorRegistry.Instance;
    var markers = services.GetService<IEventMarkerResolver>();
    var policy = services.GetService<IMessageDiscardPolicy>();
    return typeName => ReceiveConsumerGate.Keeps(typeName, registry, runtime, markers, policy);
  }
}
