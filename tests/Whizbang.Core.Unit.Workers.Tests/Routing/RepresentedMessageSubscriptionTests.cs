// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;

namespace Whizbang.Core.Tests.Routing;

/// <summary>
/// #3374: a message is published to a topic, or sent to an inbox, named after its sender's namespace. A service that only
/// has a local type for it has to listen there, not where its own type happens to live.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Routing/EventSubscriptionDiscovery.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Routing/RenamedHandledMessages.cs</code-under-test>
public class RepresentedMessageSubscriptionTests {
  private sealed record InvoiceForShipping : IEvent;
  private sealed record Unconsumed : IEvent;
  private sealed record PrintLabel : ICommand;

  [Before(Class)]
  public static void Represent() {
    MessageRepresentations.Registered.Register(new("Elsewhere.Billing.InvoiceSent, Elsewhere.Contracts", 0, typeof(InvoiceForShipping), [], []));
    MessageRepresentations.Registered.Register(new("Elsewhere.Stock.ItemCounted, Elsewhere.Contracts", 0, typeof(Unconsumed), [], []));
    MessageRepresentations.Registered.Register(new("Elsewhere.Printing.Print, Elsewhere.Contracts", 0, typeof(PrintLabel), [], []));
  }

  private static ServiceProvider _provider(Action<RoutingOptions>? configure = null, ServiceCollection? existing = null) {
    var services = existing ?? [];
    services.TryAddWhizbangDefaults();
    services.AddOptions<RoutingOptions>().Configure(options => configure?.Invoke(options));
    services.AddSingleton<IEventNamespaceRegistry>(new Namespaces("shipping.local"));
    var registry = new Registry();
    services.AddSingleton<IConsumerRegistry>(registry);
    services.AddSingleton<IReceptorRegistryQuery>(registry);
    services.AddEventSubscriptionDiscovery();
    services.AddTransportSubscriptionBuilder("ShippingService");
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task ARepresentedEventsNamespace_IsSubscribed_WhenItsLocalTypeIsConsumedAsync() {
    await using var provider = _provider();

    await Assert.That(provider.GetRequiredService<EventSubscriptionDiscovery>().DiscoverEventNamespaces())
      .IsEquivalentTo(["shipping.local", "elsewhere.billing"]).Because("nothing here consumes the other one");
  }

  /// <summary>#2837: the event a converter reads is published to its own namespace's topic, not to the one it becomes.</summary>
  [Test]
  public async Task TheNamespaceOfAnEventAConverterReads_IsSubscribed_WhenWhatItMakesIsConsumedAsync() {
    var services = new ServiceCollection();
    services.AddEventUpcaster<InvoiceConverter>();
    await using var provider = _provider(existing: services);

    await Assert.That(provider.GetRequiredService<EventSubscriptionDiscovery>().DiscoverEventNamespaces())
      .IsEquivalentTo(["shipping.local", "elsewhere.billing", typeof(Older.InvoiceSent).Namespace!.ToLowerInvariant()]);
  }

  private sealed class InvoiceConverter : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(Older.InvoiceSent)];
    public IReadOnlyList<Type> TargetTypes => [typeof(InvoiceForShipping)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is Older.InvoiceSent;
    public IEvent Upcast(IEvent storedEvent) => new InvoiceForShipping();
  }

  [Test]
  public async Task ARepresentedCommandsInbox_IsSubscribed_ForThatCommandAloneAsync() {
    await using var provider = _provider();

    var inboxes = provider.GetRequiredService<TransportSubscriptionBuilder>().BuildInboxDestinations().ToDictionary(d => d.Address, d => d.RoutingKey);

    await Assert.That(inboxes.Keys).Contains("inbox.elsewhere.printing");
    await Assert.That(inboxes["inbox.elsewhere.printing"]).IsEqualTo("elsewhere.printing.print");
  }

  /// <summary>
  /// A service isn't subscribed to what it owns, so the event would never arrive and nothing would say so. The same
  /// contradiction as a manual subscription on an owned namespace, refused the same way and with the same way out.
  /// </summary>
  [Test]
  public async Task ARepresentedEventInAnOwnedNamespace_IsRefused_UnlessTheNamespaceIsAbsorbedAsync() {
    await using var owned = _provider(options => options.OwnDomains("elsewhere.billing"));
    await Assert.That(() => owned.GetRequiredService<EventSubscriptionDiscovery>().DiscoverEventNamespaces())
      .Throws<InvalidOperationException>().WithMessageMatching("*owned*Elsewhere.Billing.InvoiceSent*InvoiceForShipping*AbsorbNamespaces*");

    await using var absorbed = _provider(options => options.OwnDomains("elsewhere.billing").AbsorbNamespaces("elsewhere.billing"));
    await Assert.That(absorbed.GetRequiredService<EventSubscriptionDiscovery>().DiscoverEventNamespaces()).Contains("elsewhere.billing");

    await using var unconsumed = _provider(options => options.OwnDomains("elsewhere.stock"));
    await Assert.That(unconsumed.GetRequiredService<EventSubscriptionDiscovery>().DiscoverEventNamespaces()).DoesNotContain("elsewhere.stock");
  }

  /// <summary>A represented event whose name has no namespace is in no owned one: it is no contradiction, and adds no topic.</summary>
  [Test]
  public async Task ARepresentedEventWithoutANamespace_IsNotRefused_AndAddsNoNamespaceAsync() {
    MessageRepresentations.Registered.Register(new("InvoiceSentWithoutANamespace, Elsewhere.Contracts", 0, typeof(InvoiceForShipping), [], []));
    await using var provider = _provider(options => options.OwnDomains("elsewhere.stock"));

    var namespaces = provider.GetRequiredService<EventSubscriptionDiscovery>().DiscoverEventNamespaces();

    await Assert.That(namespaces).IsEquivalentTo(["shipping.local", "elsewhere.billing"]);
  }

  private sealed class Namespaces(params string[] names) : IEventNamespaceRegistry {
    public IReadOnlySet<string> GetPerspectiveEventNamespaces() => new HashSet<string>(names);
    public IReadOnlySet<string> GetReceptorEventNamespaces() => new HashSet<string>();
    public IReadOnlySet<string> GetAllEventNamespaces() => new HashSet<string>(names);
  }

  private sealed class Registry : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => true;
    public bool HasInboxHandler(string messageType) => true;
    public bool HasAnyConsumer(string messageType) => true;
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => [new(TypeNameFormatter.Format(typeof(InvoiceForShipping)), IsEvent: true)];
    public IReadOnlyList<HandledMessageInfo> GetHandledMessages() =>
      [new(WhizbangReceptorRegistryQuery.NormalizeTypeName(TypeNameFormatter.Format(typeof(PrintLabel))), typeof(PrintLabel).Namespace!.ToLowerInvariant(), MessageKind.Command)];
  }
}
