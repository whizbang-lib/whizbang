// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using WbTopo.Renamed.Commands;
using WbTopo.Renamed.Events;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Testing.Containers;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// A sender not yet released since a rename, against a released consumer, through a real broker: the sender publishes under
/// the former name to the former namespace's address. The consumer subscribes to what its own subscription builder asks
/// for, so the message arrives only if the former address is among them, and it is read as the type the name became.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Routing/TransportSubscriptionBuilder.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Routing/RenamedHandledMessages.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Routing/EventSubscriptionDiscovery.cs</code-under-test>
[Category("Integration")]
[NotInParallel("RabbitMQ")]
public sealed class RenamedMessageDeliveryTests {
  private static readonly JsonSerializerOptions _jsonOptions = JsonContextRegistry.CreateCombinedOptions();

  [Test]
  [Timeout(90000)]
  public async Task ACommandSentUnderItsFormerName_ReachesTheRenamedHandlerAsync(CancellationToken ct) =>
    await _deliverAsync<PlaceRenamedOrder>(RenamedMessageNames.COMMAND, new PlaceRenamedOrder("old sender"),
      new TransportDestination("inbox.wbtopolegacy.sales.commands", "wbtopolegacy.sales.commands.submitorder"), ct);

  [Test]
  [Timeout(90000)]
  public async Task AnEventSentUnderItsFormerName_ReachesTheRenamedConsumerAsync(CancellationToken ct) =>
    await _deliverAsync<RenamedOrderPlaced>(RenamedMessageNames.EVENT, new RenamedOrderPlaced(Guid.CreateVersion7(), "old sender"),
      new TransportDestination("wbtopolegacy.sales.events", "wbtopolegacy.sales.events.ordersubmitted"), ct);

  private static async Task _deliverAsync<TPayload>(
      string formerName, TPayload payload, TransportDestination formerAddress, CancellationToken ct) where TPayload : notnull {
    await SharedRabbitMqContainer.InitializeOrSkipAsync(ct);
    await using var virtualHost = await SharedRabbitMqContainer.CreateVirtualHostAsync("renamed-message", cancellationToken: ct);
    await using var connection = await new ConnectionFactory { Uri = new Uri(virtualHost.ConnectionString) }.CreateConnectionAsync(ct);
    await using var transport = new RabbitMQTransport(
      connection, _jsonOptions, new RabbitMQChannelPool(connection, maxChannels: 5), new RabbitMQOptions(), logger: null);
    await transport.InitializeAsync(ct);
    var id = MessageId.New();
    var received = new TaskCompletionSource<(IMessageEnvelope Envelope, string? Type)>(TaskCreationOptions.RunContinuationsAsynchronously);
    var subscriptions = new List<ISubscription>();
    try {
      foreach (var destination in _destinations($"renamed-{Guid.CreateVersion7():N}")) {
        subscriptions.Add(await transport.SubscribeAsync((delivered, deliveredType, _) => {
          if (delivered.MessageId == id) {
            received.TrySetResult((delivered, deliveredType));
          }
          return Task.CompletedTask;
        }, destination, ct));
      }

      await transport.PublishAsync(new MessageEnvelope<JsonElement> {
        MessageId = id,
        Payload = JsonSerializer.SerializeToElement(payload, _jsonOptions.GetTypeInfo(typeof(TPayload))),
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
        Hops = [],
      }, formerAddress, RenamedMessageNames.Envelope(formerName), cancellationToken: ct);
      var (envelope, type) = await received.Task.WaitAsync(BrokerWaits.Signal, ct);

      await Assert.That(envelope.Payload).IsEqualTo(payload).Because("the former name is read as the type it became");
      await Assert.That(type).IsEqualTo(RenamedMessageNames.Envelope(formerName))
        .Because("what is stored keeps the name the sender used");
    } finally {
      subscriptions.ForEach(subscription => subscription.Dispose());
    }
  }

  // What a released host subscribes to: it handles the command, consumes the event, and its catalog holds the former names.
  private static IReadOnlyList<TransportDestination> _destinations(string service) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton(Options.Create(new RoutingOptions()));
    services.AddSingleton<IEventNamespaceRegistry>(new ConsumedNamespace());
    services.AddSingleton<IReceptorRegistryQuery>(new Consumer());
    services.AddSingleton<IConsumerRegistry>(new Consumer());
    services.AddSingleton<IMessageTypeCatalog>(new Catalog());
    services.AddEventSubscriptionDiscovery();
    services.AddTransportSubscriptionBuilder(service);
    using var provider = services.BuildServiceProvider();
    // Only the two messages' own addresses: the control inboxes need the broadcast entities this test does not provision.
    return [.. provider.GetRequiredService<TransportSubscriptionBuilder>().BuildDestinations()
      .Where(d => d.Address.Contains("wbtopo", StringComparison.Ordinal))];
  }

  private sealed class ConsumedNamespace : IEventNamespaceRegistry {
    private static readonly HashSet<string> _names = ["wbtopo.renamed.events"];
    public IReadOnlySet<string> GetPerspectiveEventNamespaces() => new HashSet<string>();
    public IReadOnlySet<string> GetReceptorEventNamespaces() => _names;
    public IReadOnlySet<string> GetAllEventNamespaces() => _names;
  }

  private sealed class Consumer : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => true;
    public bool HasInboxHandler(string messageType) => true;
    public bool HasAnyConsumer(string messageType) => true;
    public IReadOnlyList<HandledMessageInfo> GetHandledMessages() =>
      [new("WbTopo.Renamed.Commands.PlaceRenamedOrder", "wbtopo.renamed.commands", MessageKind.Command)];
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() =>
      [new(TypeNameFormatter.Format(typeof(RenamedOrderPlaced)), IsEvent: true)];
  }

  private sealed class Catalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [
      new(typeof(PlaceRenamedOrder), "WbTopo.Renamed.Commands.PlaceRenamedOrder", "command", null) { FormerNames = [RenamedMessageNames.COMMAND] },
      new(typeof(RenamedOrderPlaced), "WbTopo.Renamed.Events.RenamedOrderPlaced", "event", null) { FormerNames = [RenamedMessageNames.EVENT] },
    ];
  }
}
