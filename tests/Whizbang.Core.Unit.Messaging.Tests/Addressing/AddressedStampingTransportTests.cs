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
    var (directory, _, _) = Directory(options);
    await directory.ReloadAsync(CancellationToken.None);
    _ = await directory.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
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
  public async Task TheRegisteredWorker_EnumeratesTheKeepSetFromTheContainer_AndAdvertisesItAsync() {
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
    full.AddSingleton<Whizbang.Core.Signals.ISignalBus>(Whizbang.Core.Signals.NullSignalBus.Instance);
    full.AddSingleton(new Whizbang.Core.RunControl.WhizbangRunPermit());
    full.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer());
    full.AddSingleton<IConsumerRegistry>(new FixedConsumerRegistry(Wire<AddressedOrderPlaced>()));
    full.AddSingleton<IMessageTypeCatalog>(new Catalog(typeof(AddressedOrderPlaced)));
    full.AddSingleton<IReceptorRegistry>(new RuntimeRegistry());
    full.AddSingleton(Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Routing.RoutingOptions().AbsorbNamespaces("archive.ns")));
    full.AddRuntimeEventSubscription<AddressedOrderShipped>();
    full.AddWhizbangTransport(_ => inner);
    await using var fullProvider = full.BuildServiceProvider();

    var bareCycle = await bareProvider.GetRequiredService<ConsumerDirectoryWorker>().RunOnceAsync(force: false, CancellationToken.None);
    var fullCycle = await fullProvider.GetRequiredService<ConsumerDirectoryWorker>().RunOnceAsync(force: false, CancellationToken.None);

    await Assert.That(bareCycle.Published!.Types).IsEmpty();
    await Assert.That(fullCycle.Published!.Types).IsEquivalentTo([Wire<AddressedOrderPlaced>(), Wire<AddressedOrderShipped>()]);
    await Assert.That(fullCycle.Published.Namespaces).IsEquivalentTo(["archive.ns"]);
    await Assert.That(inner.Destinations.Single().Address).IsEqualTo(Whizbang.Core.OperatingMode.Fleet.OperatingModeControlTopic.NAME);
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
