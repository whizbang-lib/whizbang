// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Resilience;
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.NativeAot.Integration.Tests.Json;

namespace Whizbang.NativeAot.Integration.Tests.Messaging;

/// <summary>
/// What a transport consumer does with a message whose type it learns only from the wire, under native AOT (#3137):
/// it binds the type name through the generated registry, and stores the typed envelope with no generic method built
/// for that type at run time. On the JIT both used to work by reflection, so only a native run proves they do not.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/MultiPassMessageTypeBinder.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/EnvelopeSerializer.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/TransportConsumerWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Transports/JsonMessageSerializer.cs</code-under-test>
public class RuntimeTypedReceiveTests {
  private static readonly TimeSpan _wait = TimeSpan.FromSeconds(30);

  [Test]
  public async Task TypeBinder_BindsTheWireName_UnderEachPassAsync() {
    var binder = new MultiPassMessageTypeBinder();
    var wireName = TypeNameFormatter.Format(typeof(NativeOrderPlaced));
    var fullName = wireName[..wireName.IndexOf(',', StringComparison.Ordinal)];

    var exact = binder.BindWithDiagnostics(wireName);
    var otherVersion = binder.BindWithDiagnostics($"{wireName}, Version=99.0.0.0, Culture=neutral, PublicKeyToken=null");
    var renamed = binder.BindWithDiagnostics($"{fullName}, RenamedContractsAssembly");

    await Assert.That(exact).IsEqualTo((typeof(NativeOrderPlaced), MessageTypeBinderPass.ExactStrongName));
    await Assert.That(otherVersion).IsEqualTo((typeof(NativeOrderPlaced), MessageTypeBinderPass.AssemblySimpleName));
    await Assert.That(renamed).IsEqualTo((typeof(NativeOrderPlaced), MessageTypeBinderPass.TypeFullNameAcrossAssemblies));
  }

  [Test]
  public async Task TypeBinder_ABoundType_ReadsTheBodyWithTheCombinedOptionsAsync() {
    // The transport's use of a bound type: read the body with metadata a registered context provides.
    var options = JsonContextRegistry.CreateCombinedOptions();
    var placed = new NativeOrderPlaced(Guid.CreateVersion7(), "customer-bound", 9.99m);
    var json = JsonSerializer.Serialize(placed, options.GetTypeInfo(typeof(NativeOrderPlaced)));

    var bound = new MultiPassMessageTypeBinder().Bind($"{typeof(NativeOrderPlaced).FullName}, RenamedContractsAssembly");

    await Assert.That(bound).IsNotNull();
    await Assert.That(JsonSerializer.Deserialize(json, options.GetTypeInfo(bound!))).IsEqualTo(placed);
  }

  [Test]
  public async Task EnvelopeSerializer_AnUntypedEnvelope_WritesThePayloadUnderItsRuntimeTypeAsync() {
    IMessageEnvelope envelope = _envelope(new NativeOrderPlaced(Guid.CreateVersion7(), "customer-untyped", 5m));

    var serialized = new EnvelopeSerializer().SerializeEnvelope(envelope);

    await Assert.That(serialized.MessageType).IsEqualTo(TypeNameFormatter.AssemblyQualifiedName(typeof(NativeOrderPlaced)));
    await Assert.That(serialized.JsonEnvelope.Payload.GetProperty("Customer").GetString()).IsEqualTo("customer-untyped");
  }

  [Test]
  public async Task TransportConsumer_ATypedEnvelope_IsStoredInTheInboxAsync() {
    var coordinator = new NoOpWorkCoordinator();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddScoped<IWorkCoordinator>(_ => coordinator);
    await using var provider = services.BuildServiceProvider();
    var transport = new HandOffTransport();
    var worker = _buildWorker(transport, provider);
    var placed = new NativeOrderPlaced(Guid.CreateVersion7(), "customer-received", 12m);
    var envelope = _envelope(placed);
    var envelopeType = EnvelopeTypeNameHelper.Format(TypeNameFormatter.Format(typeof(NativeOrderPlaced)));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    try {
      await worker.WaitForSubscriptionsReadyAsync().WaitAsync(_wait);
      await transport.DeliverAsync([new TransportMessage(envelope, envelopeType)]);
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }

    await Assert.That(coordinator.StoredMessages.Count).IsEqualTo(1);
    var stored = coordinator.StoredMessages[0];
    await Assert.That(stored.MessageId).IsEqualTo(envelope.MessageId.Value);
    await Assert.That(stored.Envelope.Payload.GetProperty("Customer").GetString()).IsEqualTo("customer-received");
  }

  [Test]
  public async Task JsonMessageSerializer_RoundTripsAnEnvelope_WithItsEnumsByNameAsync() {
    // The envelope's enums are written by name through closed converters, not the non-generic one native AOT cannot
    // guarantee (#3137).
    var serializer = new JsonMessageSerializer(JsonContextRegistry.CreateCombinedOptions());
    var envelope = _envelope(
      new NativeOrderPlaced(Guid.CreateVersion7(), "customer-wire", 3m),
      new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox });

    var bytes = await serializer.SerializeAsync(envelope);
    var back = (MessageEnvelope<NativeOrderPlaced>)await serializer.DeserializeAsync<NativeOrderPlaced>(bytes);

    await Assert.That(System.Text.Encoding.UTF8.GetString(bytes)).Contains("\"dc\":{\"m\":\"Outbox\",\"s\":\"Outbox\"");
    await Assert.That(back.Payload).IsEqualTo(envelope.Payload);
    await Assert.That(back.DispatchContext.Mode).IsEqualTo(DispatchModes.Outbox);
    await Assert.That(back.DispatchContext.Source).IsEqualTo(MessageSource.Outbox);
  }

  private static MessageEnvelope<NativeOrderPlaced> _envelope(NativeOrderPlaced payload, MessageDispatchContext? dispatchContext = null) => new() {
    MessageId = MessageId.New(),
    Payload = payload,
    Hops = [new MessageHop { Type = HopType.Current, Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), ServiceInstance = ServiceInstanceInfo.Unknown }],
    DispatchContext = dispatchContext ?? new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
  };

  private static TransportConsumerWorker _buildWorker(ITransport transport, IServiceProvider provider) {
    var options = new TransportConsumerOptions();
    options.Destinations.Add(new TransportDestination("native-orders"));
    return new TransportConsumerWorker(
      transport: transport,
      options: options,
      resilienceOptions: new SubscriptionResilienceOptions(),
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      jsonOptions: JsonContextRegistry.CreateCombinedOptions(),
      orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
      metrics: null,
      logger: NullLogger<TransportConsumerWorker>.Instance,
      serviceInstanceProvider: new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
      routingOptions: Options.Create(new RoutingOptions()),
      workChannelWriter: new WorkChannelWriter(),
      claimWorkerOptions: Options.Create(new ClaimWorkerOptions()),
      receptorRegistry: new EveryMessageConsumed(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
      eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
      controlClass: Options.Create(new ControlClassOptions()));
  }

  /// <summary>Every message has a consumer, so the worker stores what it receives.</summary>
  private sealed class EveryMessageConsumed : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => true;
    public bool HasInboxHandler(string messageType) => true;
    public bool HasAnyConsumer(string messageType) => true;
    public IReadOnlyList<HandledMessageInfo> GetHandledMessages() => [];
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => [];
  }

  /// <summary>Hands the batch handler the worker subscribes with to the test, which delivers on demand.</summary>
  private sealed class HandOffTransport : ITransport {
    private Func<IReadOnlyList<TransportMessage>, CancellationToken, Task>? _batchHandler;

    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe | TransportCapabilities.Reliable;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task PublishAsync(
        IMessageEnvelope envelope, TransportDestination destination,
        string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<ISubscription> SubscribeBatchAsync(
        Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions,
        CancellationToken cancellationToken = default) {
      _batchHandler = batchHandler;
      return Task.FromResult<ISubscription>(new QuietSubscription());
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
        IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default)
        where TRequest : notnull where TResponse : notnull =>
      throw new NotSupportedException();

    public Task DeliverAsync(IReadOnlyList<TransportMessage> messages) =>
      _batchHandler is null
        ? throw new InvalidOperationException("No batch handler subscribed yet")
        : _batchHandler(messages, CancellationToken.None);
  }

  private sealed class QuietSubscription : ISubscription {
    public bool IsActive => true;
#pragma warning disable CS0067 // never raised: the test double never disconnects
    public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;
#pragma warning restore CS0067
    public Task PauseAsync() => Task.CompletedTask;
    public Task ResumeAsync() => Task.CompletedTask;
    public void Dispose() {
      // Nothing to release: test double.
    }
  }
}
