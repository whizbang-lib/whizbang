// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Routing;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using static Whizbang.Core.Tests.Addressing.AddressingTestDoubles;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>
/// #2847: stamping is a transport decorator (C7), so every publish path (the outbox's strategy, the integrity
/// workers, the operating-mode control topic, the dispatcher's bridge, the transport manager, the signal bus) is
/// stamped, and the registration that every transport goes through puts it there.
/// </summary>
public class AddressedStampingTransportTests {
  private static readonly TransportDestination _topic = new("orders.contracts", "orders.placed",
    new Dictionary<string, JsonElement> { ["StreamId"] = JsonElementHelper.FromString("s-1") });

  private static async Task<(AddressedStampingTransport Stamping, RecordingTransport Inner, ConsumerDirectory Directory)> _settledAsync(
      AddressedDeliveryOptions? options = null) {
    var (directory, store, _) = Directory(options);
    _ = await store.RecordEntryAsync(Entry("billing", "hb", Wire<AddressedOrderPlaced>()), CancellationToken.None);
    await directory.ReloadAsync(CancellationToken.None);
    var inner = new RecordingTransport();
    return (new AddressedStampingTransport(inner, directory), inner, directory);
  }

  [Test]
  public async Task Publish_AddsTheStamps_AndKeepsTheDestinationsOwnMetadataAsync() {
    var (stamping, inner, _) = await _settledAsync();

    await stamping.PublishAsync(null!, _topic, Envelope<AddressedOrderPlaced>());

    var sent = inner.Destinations.Single();
    await Assert.That(sent.Address).IsEqualTo(_topic.Address);
    await Assert.That(sent.RoutingKey).IsEqualTo(_topic.RoutingKey);
    await Assert.That(sent.Metadata!.Keys).IsEquivalentTo(["StreamId", AddressedDeliveryHeaders.MARKER, "whizbang.to.billing"]);
    await Assert.That(sent.Metadata["whizbang.to.billing"].ValueKind).IsEqualTo(JsonValueKind.True);
    await Assert.That(_topic.Metadata!.Count).IsEqualTo(1);
  }

  [Test]
  public async Task Publish_ADestinationAlreadyAddressed_IsLeftAsItIs_OnEveryPathAsync() {
    // The handshake addresses its own messages (a reply to one service); a broadcast stamp laid over it would deliver
    // the reply to every service.
    var (stamping, inner, _) = await _settledAsync();
    var addressed = new TransportDestination(AddressedDeliveryControlTopic.NAME, "r", new Dictionary<string, JsonElement> {
      [AddressedDeliveryHeaders.MARKER] = JsonElement.Parse("true"),
      ["whizbang.to.orders"] = JsonElement.Parse("true"),
    });
    var item = new BulkPublishItem { Envelope = null!, EnvelopeType = Envelope<AddressedOrderPlaced>(), MessageId = Guid.Empty };

    await stamping.PublishAsync(null!, addressed, Envelope<AddressedOrderPlaced>());
    _ = await stamping.PublishBatchAsync([item with { PerItemMetadata = addressed.Metadata }], new TransportDestination("orders.contracts"));
    _ = await stamping.PublishBatchAsync([item], addressed);

    await Assert.That(inner.Destinations.Single()).IsSameReferenceAs(addressed);
    await Assert.That(inner.Batches[0].Single().PerItemMetadata).IsSameReferenceAs(addressed.Metadata);
    await Assert.That(inner.Batches[1].Single().PerItemMetadata).IsNull();
  }

  [Test]
  public async Task Publish_ADestinationWithoutMetadata_TakesTheStampsAsTheyAreAsync() {
    var (stamping, inner, _) = await _settledAsync();

    await stamping.PublishAsync(null!, new TransportDestination("orders.contracts"), Envelope<AddressedOrderShipped>());

    await Assert.That(inner.Destinations.Single().Metadata!.Keys).IsEquivalentTo([AddressedDeliveryHeaders.MARKER]);
  }

  [Test]
  public async Task Batch_StampsEachItemByItsOwnTypeAsync() {
    var (stamping, inner, _) = await _settledAsync();
    BulkPublishItem item(string type, IReadOnlyDictionary<string, JsonElement>? metadata = null) => new() {
      Envelope = null!,
      EnvelopeType = type,
      MessageId = Guid.Empty,
      PerItemMetadata = metadata,
    };

    _ = await stamping.PublishBatchAsync([
      item(Envelope<AddressedOrderPlaced>(), new Dictionary<string, JsonElement> { ["whizbang.body-size"] = JsonElementHelper.FromString("10") }),
      item(Envelope<AddressedOrderShipped>()),
    ], _topic);

    var items = inner.Batches.Single();
    await Assert.That(items[0].PerItemMetadata!.Keys).IsEquivalentTo(["whizbang.body-size", AddressedDeliveryHeaders.MARKER, "whizbang.to.billing"]);
    await Assert.That(items[1].PerItemMetadata!.Keys).IsEquivalentTo([AddressedDeliveryHeaders.MARKER]);
    await Assert.That(inner.BatchDestinations.Single()).IsSameReferenceAs(_topic);
  }

  [Test]
  public async Task Send_IsStampedLikeAPublishAsync() {
    var (stamping, inner, _) = await _settledAsync();
    var envelope = new MessageEnvelope<AddressedOrderPlaced> {
      MessageId = Whizbang.Core.ValueObjects.MessageId.From((Guid)Whizbang.Core.ValueObjects.TrackedGuid.New()),
      Payload = new AddressedOrderPlaced(Guid.Empty),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = Whizbang.Core.Messaging.MessageSource.Outbox },
    };

    _ = await stamping.SendAsync<AddressedOrderPlaced, string>(envelope, _topic);

    await Assert.That(inner.Destinations.Single().Metadata!.Keys).Contains("whizbang.to.billing");
  }

  [Test]
  public async Task Disabled_PassesEveryDestinationThroughUntouchedAsync() {
    var (stamping, inner, _) = await _settledAsync(new AddressedDeliveryOptions { Enabled = false });
    var items = new List<BulkPublishItem> { new() { Envelope = null!, EnvelopeType = Envelope<AddressedOrderPlaced>(), MessageId = Guid.Empty } };

    await stamping.PublishAsync(null!, _topic, Envelope<AddressedOrderPlaced>());
    _ = await stamping.PublishBatchAsync(items, _topic);

    await Assert.That(inner.Destinations.Single()).IsSameReferenceAs(_topic);
    await Assert.That(inner.Batches.Single()).IsSameReferenceAs(items);
  }

  [Test]
  public async Task EveryOtherMember_PassesThroughToTheInnerTransportAsync() {
    var (stamping, inner, _) = await _settledAsync();

    await stamping.InitializeAsync();
    _ = await stamping.SubscribeBatchAsync((_, _) => Task.CompletedTask, _topic, new TransportBatchOptions());
    _ = await stamping.SubscribeToDeadLetterAsync((_, _) => Task.CompletedTask, _topic);
    stamping.SetRecoveryHandler(_ => Task.CompletedTask);
    await stamping.DisposeAsync();

    await Assert.That(inner.Calls).IsEquivalentTo(["init", "subscribe", "dead-letter", "recovery", "dispose"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(stamping.IsInitialized).IsTrue();
    await Assert.That(stamping.Capabilities).IsEqualTo(TransportCapabilities.PublishSubscribe);
    await Assert.That(stamping.MaxMessageSizeBytes).IsEqualTo(2048);
    await Assert.That(await stamping.CheckConnectivityAsync()).IsTrue();
    await Assert.That(stamping.Inner).IsSameReferenceAs(inner);
  }

  [Test]
  public async Task AnInnerTransportWithoutRecoveryOrAsyncDisposal_IsStillWrappedAsync() {
    var (directory, _, _) = Directory();
    var plain = new SyncDisposableTransport();
    var stamping = new AddressedStampingTransport(plain, directory);

    stamping.SetRecoveryHandler(null);
    await stamping.DisposeAsync();
    await new AddressedStampingTransport(new PlainTransport(), directory).DisposeAsync();

    await Assert.That(plain.Disposed).IsTrue();
    await Assert.That(() => new AddressedStampingTransport(null!, directory)).Throws<ArgumentNullException>();
    await Assert.That(() => new AddressedStampingTransport(plain, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task EveryRegisteredTransport_IsWrappedByTheStampingDecoratorAsync() {
    // C7: the one registration path puts the stamping decorator directly under the operating-mode guard.
    var inner = new RecordingTransport();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangTransport(_ => inner);
    await using var provider = services.BuildServiceProvider();

    var resolved = provider.GetRequiredService<ITransport>();

    await Assert.That(resolved).IsTypeOf<OperatingModeTransportGuard>();
    await Assert.That(((ITransportDecorator)resolved).Inner).IsTypeOf<AddressedStampingTransport>();
    await Assert.That(TransportDecorators.Innermost(resolved)).IsSameReferenceAs(inner);
    await Assert.That(provider.GetRequiredService<IConsumerDirectory>()).IsNotNull();
  }

  [Test]
  public async Task TheRegisteredHandshake_EnumeratesTheKeepSetFromTheContainer_AndSaysHelloOnItsOwnTopicAsync() {
    // A host that registers nothing else: every dependency falls back to its default.
    var bareInner = new RecordingTransport();
    var bare = new ServiceCollection();
    bare.AddWhizbangTransport(_ => bareInner);
    await using var bareProvider = bare.BuildServiceProvider();

    // A host that registers each source of the keep set and every optional service.
    var inner = new RecordingTransport();
    var full = new ServiceCollection();
    full.AddLogging();
    full.AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch));
    full.AddSingleton<Whizbang.Core.Signals.ISignalBus>(new RecordingSignalBus());
    full.AddSingleton(new Whizbang.Core.RunControl.WhizbangRunPermit());
    full.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer());
    full.AddSingleton<IConsumerRegistry>(new FixedConsumerRegistry(Wire<AddressedOrderPlaced>()));
    full.AddSingleton<IMessageTypeCatalog>(new Catalog(typeof(AddressedOrderPlaced)));
    full.AddSingleton<IReceptorRegistry>(new RuntimeRegistry());
    full.AddSingleton(Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Routing.RoutingOptions().AbsorbNamespaces("archive.ns")));
    full.AddRuntimeEventSubscription<AddressedOrderShipped>();
    full.AddWhizbangTransport(_ => inner);
    await using var fullProvider = full.BuildServiceProvider();

    var bareSet = await bareProvider.GetRequiredService<AddressedDeliveryHandshake>().RefreshOwnSetAsync(CancellationToken.None);
    var handshake = fullProvider.GetRequiredService<AddressedDeliveryHandshake>();
    var fullSet = await handshake.RefreshOwnSetAsync(CancellationToken.None);
    await handshake.AnnounceAsync(to: null, CancellationToken.None);

    await Assert.That(bareSet.KeepSet.Types).IsEmpty();
    await Assert.That(fullSet.KeepSet.Types).IsEquivalentTo([Wire<AddressedOrderPlaced>(), Wire<AddressedOrderShipped>()]);
    await Assert.That(fullSet.KeepSet.Namespaces).IsEquivalentTo(["archive.ns"]);
    await Assert.That(fullProvider.GetRequiredService<IAddressedDeliveryFleet>()).IsSameReferenceAs(handshake);
    // The listener resolves over the registered services, or their defaults.
    await Assert.That(fullProvider.GetRequiredService<AddressedDeliveryWorker>().RunPermit)
      .IsSameReferenceAs(fullProvider.GetRequiredService<Whizbang.Core.RunControl.WhizbangRunPermit>());
    await Assert.That(bareProvider.GetRequiredService<AddressedDeliveryWorker>().RunPermit).IsNotNull();
    var hello = inner.Destinations.Single();
    await Assert.That(hello.Address).IsEqualTo(AddressedDeliveryControlTopic.NAME);
    await Assert.That(hello.Metadata![AddressedDeliveryHeaders.BROADCAST].ValueKind).IsEqualTo(JsonValueKind.True);
  }

  [Test]
  public async Task TheSender_AddressesEachMessage_OnTheControlTopic_InItsSendersSessionAsync() {
    var inner = new RecordingTransport();
    var sender = new AddressedDeliveryTransportSender(inner, new EnvelopeSerializer(),
      new ServiceInstanceProvider(Guid.NewGuid(), "orders", "host", 1), new Microsoft.Extensions.Time.Testing.FakeTimeProvider());

    await sender.SendAsync(new AddressedDeliveryHello { StreamId = AddressedDeliveryControlTopic.StreamFor("orders"), Sender = "orders", KeepSetHash = "h" },
      CancellationToken.None);
    await sender.SendAsync(new AddressedDeliveryHere {
      StreamId = AddressedDeliveryControlTopic.StreamFor("orders"),
      Sender = "orders",
      Recipient = "Billing Service",
      KeepSetHash = "h",
    }, CancellationToken.None);

    var (broadcast, reply) = (inner.Destinations[0], inner.Destinations[1]);
    await Assert.That(broadcast.Address).IsEqualTo(AddressedDeliveryControlTopic.NAME);
    await Assert.That(broadcast.Metadata!.Keys).IsEquivalentTo(["StreamId", AddressedDeliveryHeaders.MARKER, AddressedDeliveryHeaders.BROADCAST]);
    await Assert.That(broadcast.Metadata["StreamId"].GetString()).IsEqualTo(AddressedDeliveryControlTopic.StreamFor("orders").ToString());
    await Assert.That(reply.Metadata!.Keys).IsEquivalentTo(["StreamId", AddressedDeliveryHeaders.MARKER, "whizbang.to.billing-service"]);
    await Assert.That(reply.Metadata["whizbang.to.billing-service"].ValueKind).IsEqualTo(JsonValueKind.True);
    await Assert.That(AddressedDeliveryControlTopic.StreamFor("ORDERS")).IsEqualTo(AddressedDeliveryControlTopic.StreamFor("orders"));
    await Assert.That(() => AddressedDeliveryControlTopic.StreamFor(" ")).Throws<ArgumentException>();
    await Assert.That(async () => await sender.SendAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheSubscription_IsTheServicesOwn_AndNamesItsRecipientForTheBrokerRulesAsync() {
    var destination = AddressedDeliveryControlTopic.SubscribeDestination("Billing Service");

    await Assert.That(destination.Address).IsEqualTo("whizbang.addressed-delivery");
    await Assert.That(destination.RoutingKey).IsEqualTo("#");
    await Assert.That(destination.Metadata!["SubscriberName"].GetString()).IsEqualTo("Billing Service");
    await Assert.That(destination.Metadata[TransportSubscriptionBuilder.AddressedRecipientMetadataKey].GetString()).IsEqualTo("billing-service");
    await Assert.That(() => AddressedDeliveryControlTopic.SubscribeDestination(" ")).Throws<ArgumentException>();
  }

  internal class PlainTransport : ITransport {
    public List<string> Calls { get; } = [];
    public List<TransportDestination> Destinations { get; } = [];
    public List<IReadOnlyList<BulkPublishItem>> Batches { get; } = [];
    public List<TransportDestination> BatchDestinations { get; } = [];
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public long? MaxMessageSizeBytes => 2048;

    public Task InitializeAsync(CancellationToken cancellationToken = default) {
      Calls.Add("init");
      return Task.CompletedTask;
    }

    public ValueTask<bool> CheckConnectivityAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(true);

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      Destinations.Add(destination);
      return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BulkPublishItemResult>> PublishBatchAsync(
        IReadOnlyList<BulkPublishItem> items, TransportDestination destination, CancellationToken cancellationToken = default) {
      Batches.Add(items);
      BatchDestinations.Add(destination);
      return Task.FromResult<IReadOnlyList<BulkPublishItemResult>>([]);
    }

    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
      Calls.Add("subscribe");
      return Task.FromResult<ISubscription>(null!);
    }

    public Task<ISubscription> SubscribeToDeadLetterAsync(Func<TransportMessage, CancellationToken, Task> handler,
        TransportDestination destination, CancellationToken cancellationToken = default) {
      Calls.Add("dead-letter");
      return Task.FromResult<ISubscription>(null!);
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull {
      Destinations.Add(destination);
      return Task.FromResult<IMessageEnvelope>(null!);
    }
  }

  internal sealed class RecordingTransport : PlainTransport, ITransportWithRecovery, IAsyncDisposable {
    public void SetRecoveryHandler(Func<CancellationToken, Task>? onRecovered) => Calls.Add("recovery");

    public ValueTask DisposeAsync() {
      Calls.Add("dispose");
      return ValueTask.CompletedTask;
    }
  }

  internal sealed class SyncDisposableTransport : PlainTransport, IDisposable {
    public bool Disposed { get; private set; }
    public void Dispose() => Disposed = true;
  }
}
