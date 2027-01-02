// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;

namespace Whizbang.Core.Tests.Routing;

/// <summary>
/// An event is published to the topic of its namespace. When a rename moves a type to another namespace, a sender not
/// yet released since still publishes to the former one, so a consumer stays subscribed to it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Routing/EventSubscriptionDiscovery.cs</code-under-test>
public class EventSubscriptionFormerNamespaceTests {
  private sealed record Consumed : IEvent;
  private sealed record NotConsumed : IEvent;

  private static MessageTypeCatalogEntry _renamed(Type type, string formerName) =>
    new(type, TypeNameFormatter.GetFullName(TypeNameFormatter.Format(type)), "event", null) { FormerNames = [formerName] };

  private static IReadOnlySet<string> _discover(Action<RoutingOptions>? configure = null) {
    var services = new ServiceCollection();
    services.AddOptions<RoutingOptions>().Configure(options => configure?.Invoke(options));
    services.AddSingleton<IEventNamespaceRegistry>(new Namespaces("orders.events"));
    services.AddSingleton<IConsumerRegistry>(new Consumers(new ConsumedMessageInfo(TypeNameFormatter.Format(typeof(Consumed)), IsEvent: true)));
    services.AddSingleton<IMessageTypeCatalog>(new Catalog(
      _renamed(typeof(Consumed), "Legacy.Sales.OrderPlaced"), _renamed(typeof(NotConsumed), "Legacy.Stock.ItemCounted")));
    services.AddEventSubscriptionDiscovery();
    using var provider = services.BuildServiceProvider();
    return provider.GetRequiredService<EventSubscriptionDiscovery>().DiscoverEventNamespaces();
  }

  [Test]
  public async Task DiscoverEventNamespaces_AConsumedTypesFormerNamespace_IsSubscribedAsync() =>
    await Assert.That(_discover()).IsEquivalentTo(["orders.events", "legacy.sales"])
      .Because("only a type this service consumes keeps its former topic");

  [Test]
  public async Task DiscoverEventNamespaces_AFormerNamespaceThisServiceOwns_IsNotSubscribedAsync() =>
    await Assert.That(_discover(options => options.OwnDomains("legacy.sales"))).IsEquivalentTo(["orders.events"])
      .Because("a service publishes to what it owns, under a former name as under a current one");

  private sealed class Namespaces(params string[] names) : IEventNamespaceRegistry {
    public IReadOnlySet<string> GetPerspectiveEventNamespaces() => new HashSet<string>(names);
    public IReadOnlySet<string> GetReceptorEventNamespaces() => new HashSet<string>();
    public IReadOnlySet<string> GetAllEventNamespaces() => new HashSet<string>(names);
  }

  private sealed class Consumers(params ConsumedMessageInfo[] consumed) : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) => consumed.Any(c => c.TypeName == messageType);
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => consumed;
  }

  private sealed class Catalog(params MessageTypeCatalogEntry[] entries) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => entries;
  }
}
