// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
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
using Whizbang.Core.Offloads;
using Whizbang.Core.Routing;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>Test event for the slice 3 drop-gate suite — top-level so the JsonSerializerContext source generator can fill in its abstract members.</summary>
internal sealed record DropGateTestEvent(string Value);

[JsonSerializable(typeof(DropGateTestEvent))]
[JsonSerializable(typeof(MessageEnvelope<DropGateTestEvent>))]
[JsonSerializable(typeof(EnvelopeMetadata))]
internal sealed partial class DropGateTestJsonContext : JsonSerializerContext;

/// <summary>
/// Slice 3 of plans/pump-then-process.md (Half A) — partial completion: locks the
/// drop-unsubscribed-types invariant at the receive boundary. When the local service
/// has no consumer (no inbox handler, no lifecycle receptor, no perspective, no tag-
/// attribute) for an envelopeType, ServiceBusConsumerWorker MUST drop the message
/// before storing the inbox row. Without the drop, a consumer's service accumulates
/// wh_inbox rows for cross-service event types it knows nothing about.
/// </summary>
[NotInParallel("WhizbangBackgroundServiceTests")]
public class ServiceBusConsumerWorkerDropGateTests {

  /// <summary>Captures the BATCH handler the worker registers via SubscribeBatchAsync, so
  /// the test can deliver a single-message batch and exercise the slice 3 drop gate without
  /// spinning up a real transport.</summary>
  private sealed class CapturingTransport : ITransport {
    public Func<IReadOnlyList<TransportMessage>, CancellationToken, Task>? BatchHandler { get; private set; }
    public bool IsInitialized { get; private set; }
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;

    public Task InitializeAsync(CancellationToken cancellationToken = default) {
      IsInitialized = true;
      return Task.CompletedTask;
    }

    public Task<ISubscription> SubscribeBatchAsync(
        Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination,
        TransportBatchOptions batchOptions,
        CancellationToken cancellationToken = default) {
      BatchHandler = batchHandler;
      return Task.FromResult<ISubscription>(new NopSubscription());
    }

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination,
        string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope,
        TransportDestination destination, CancellationToken cancellationToken = default)
        where TRequest : notnull where TResponse : notnull
      => throw new NotImplementedException();

    private sealed class NopSubscription : ISubscription {
      public bool IsActive { get; private set; } = true;
#pragma warning disable CS0067
      public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;
#pragma warning restore CS0067
      public Task PauseAsync() { IsActive = false; return Task.CompletedTask; }
      public Task ResumeAsync() { IsActive = true; return Task.CompletedTask; }
      public void Dispose() { IsActive = false; }
    }
  }

  /// <summary>Strategy double that counts QueueInboxMessage calls — proves the drop gate
  /// kept the message out of the storage path (or didn't, in the negative test).</summary>
  private sealed class CountingStrategy : IWorkCoordinatorStrategy {
    public int QueueInboxMessageCalls;
    public InboxMessage? LastQueued { get; private set; }
    public void QueueOutboxMessage(OutboxMessage message) { }
    public void QueueInboxMessage(InboxMessage message) {
      LastQueued = message;
      Interlocked.Increment(ref QueueInboxMessageCalls);
    }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) => Task.CompletedTask;
    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default)
      => Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
  }

  private sealed class FakeReceptorRegistry(bool hasAnyConsumer) : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => false;
    public bool HasInboxHandler(string messageType) => hasAnyConsumer;
    public bool HasAnyConsumer(string messageType) => hasAnyConsumer;
  }

  /// <summary>Runtime-registry double for the slice-3 receive-boundary drop-gate tests.
  /// Only <see cref="HasAnyRuntimeReceptors"/> is exercised; the registration paths throw if
  /// touched so the test surface stays narrow.</summary>
  private sealed class FakeRuntimeReceptorRegistry(Func<string, bool>? hasAnyRuntimeReceptors = null) : IReceptorRegistry {
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage
      => throw new NotSupportedException("Drop-gate tests use the HasAnyRuntimeReceptors delegate; no real receptor registration.");
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage
      => throw new NotSupportedException("Drop-gate tests use the HasAnyRuntimeReceptors delegate; no real receptor registration.");
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool HasAnyRuntimeReceptors(string messageType) => hasAnyRuntimeReceptors?.Invoke(messageType) ?? false;
  }

  private sealed class FakeServiceInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "test-svc";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId
    };
  }

  /// <summary>Catalog double stamping <see cref="DropGateTestEvent"/> as a composite, so the
  /// receive gate can recognise it by wire type name the way the real generated catalog does.</summary>
  private sealed class CompositeMarkerCatalog : IMessageTypeCatalog {
    private static readonly IReadOnlyList<MessageTypeCatalogEntry> _entries = [
      new(typeof(DropGateTestEvent), TypeNameFormatter.FormatClrTypeName(typeof(DropGateTestEvent)), "event", null) { IsComposite = true },
    ];
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => _entries;
  }

  private static (
      ServiceBusConsumerWorker worker,
      CapturingTransport transport,
      CountingStrategy strategy,
      ServiceProvider sp)
    _buildWorker(IReceptorRegistryQuery? registry, IReceptorRegistry? runtimeRegistry = null,
                 IEnvelopeSerializer? envelopeSerializer = null,
                 IEventMarkerResolver? eventMarkerResolver = null,
                 TransportMetrics? metrics = null,
                 IMessageDiscardPolicy? discardPolicy = null) {
    var transport = new CapturingTransport();
    var strategy = new CountingStrategy();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IServiceInstanceProvider>(new FakeServiceInstanceProvider());
    services.AddScoped<IWorkCoordinatorStrategy>(_ => strategy);
    if (metrics is not null) {
      services.AddSingleton(metrics);
    }
    if (discardPolicy is not null) {
      services.AddSingleton(discardPolicy);
    }
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
    _ = new JsonSerializerOptions { TypeInfoResolver = DropGateTestJsonContext.Default };

    var worker = new ServiceBusConsumerWorker(
      transport: transport,
      scopeFactory: scopeFactory,
      logger: NullLogger<ServiceBusConsumerWorker>.Instance,
      orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      envelopeSerializer: envelopeSerializer ?? new EnvelopeSerializer(),
      receptorRegistry: registry ?? new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: runtimeRegistry ?? NullReceptorRegistry.Instance,
      eventMarkerResolver: eventMarkerResolver ?? new EventMarkerResolver(NullMessageTypeCatalog.Instance),
      ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
      routingOptions: Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Routing.RoutingOptions()),
      options: new ServiceBusConsumerOptions {
        Subscriptions = [new TopicSubscription("test-topic", "test-sub")],
      });

    return (worker, transport, strategy, sp);
  }

  private static MessageEnvelope<DropGateTestEvent> _makeEnvelope() {
    var msgId = (Guid)TrackedGuid.New();
    return new MessageEnvelope<DropGateTestEvent> {
      MessageId = MessageId.From(msgId),
      Payload = new DropGateTestEvent("hi"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
    };
  }

  /// <summary>
  /// Build a wrapper envelope-type string in the format the worker expects (and that
  /// _extractMessageTypeFromEnvelopeType parses), using a real CLR type's
  /// AssemblyQualifiedName. The inner type is what the registry compares against.
  /// </summary>
  private static string _makeWrapperEnvelopeType()
    => typeof(MessageEnvelope<DropGateTestEvent>).AssemblyQualifiedName ?? throw new InvalidOperationException("AQN missing");

  [Test]
  public async Task HandleMessage_RegistrySaysNoConsumer_CountsTheSkipUnderItsReasonAsync() {
    using var meterFactory = new TestMeterFactory();
    var metrics = new TransportMetrics(new WhizbangMetrics(meterFactory));
    using var meter = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
    var (worker, transport, _, sp) = _buildWorker(new FakeReceptorRegistry(hasAnyConsumer: false), metrics: metrics);
    await using (sp) {
      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));
      var asReceived = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From((Guid)TrackedGuid.New()),
        Payload = JsonElement.Parse("{\"value\":\"hi\"}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
      };

      await transport.BatchHandler!.Invoke([new TransportMessage(asReceived, _makeWrapperEnvelopeType())], cts.Token);

      var discarded = meter.GetByName("whizbang.transport.inbox.messages_discarded").Where(m => m.Value > 0).ToList();
      await Assert.That(discarded.Sum(m => m.Value)).IsEqualTo(1d);
      await Assert.That(discarded.Single().Tags["reason"]).IsEqualTo(InboxReceiveDiscard.NO_LOCAL_CONSUMER);

      await worker.StopAsync(CancellationToken.None);
    }
  }

  private static readonly string _frameworkCompositeEnvelopeType =
    typeof(MessageEnvelope<Whizbang.Core.Minting.RedeliveryComposite>).AssemblyQualifiedName!;

  private static MessageEnvelope<JsonElement> _frameworkMessage(string? target) => new() {
    MessageId = MessageId.From((Guid)TrackedGuid.New()),
    Payload = JsonElement.Parse("{}"),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
    Target = target,
  };

  [Test]
  public async Task HandleMessage_FrameworkMessageAddressedElsewhere_IsDiscardedWithoutARowAsync() {
    using var meterFactory = new TestMeterFactory();
    var metrics = new TransportMetrics(new WhizbangMetrics(meterFactory));
    using var meter = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
    var (worker, transport, strategy, sp) = _buildWorker(new FakeReceptorRegistry(hasAnyConsumer: true), metrics: metrics);
    await using (sp) {
      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

      await transport.BatchHandler!.Invoke(
        [new TransportMessage(_frameworkMessage("another-svc"), _frameworkCompositeEnvelopeType)], cts.Token);

      await Assert.That(strategy.QueueInboxMessageCalls).IsEqualTo(0)
        .Because("#2091: framework traffic addressed to another service is discarded on receipt, with no row");
      var discarded = meter.GetByName("whizbang.transport.inbox.messages_discarded").Where(m => m.Value > 0).ToList();
      await Assert.That(discarded.Single().Tags["reason"]).IsEqualTo(InboxReceiveDiscard.FOREIGN_TARGET);

      await worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task HandleMessage_UnconsumedFrameworkMessage_IsDiscardedWithoutARowAsync() {
    var (worker, transport, strategy, sp) = _buildWorker(new FakeReceptorRegistry(hasAnyConsumer: false));
    await using (sp) {
      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

      var controlType = typeof(MessageEnvelope<RequestRedeliveryCommand>).AssemblyQualifiedName!;
      await transport.BatchHandler!.Invoke([new TransportMessage(_frameworkMessage(null), controlType)], cts.Token);

      await Assert.That(strategy.QueueInboxMessageCalls).IsEqualTo(0)
        .Because("#2091: framework control traffic nothing here consumes is discarded on receipt");

      await worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task HandleMessage_FrameworkMessageAddressedHere_IsStoredAsync() {
    var (worker, transport, strategy, sp) = _buildWorker(new FakeReceptorRegistry(hasAnyConsumer: true));
    await using (sp) {
      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

      await transport.BatchHandler!.Invoke(
        [new TransportMessage(_frameworkMessage("test-svc"), _frameworkCompositeEnvelopeType)], cts.Token);

      await Assert.That(strategy.QueueInboxMessageCalls).IsEqualTo(1);

      await worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task HandleMessage_RegistrySaysNoConsumer_StoresTheMessageBeforeTheSkipAsync() {
    // Registry reports no consumer for the inner message type. #1720: the message is stored first, and the skip is
    // decided after storage, where it is durable and inspectable; dropping it here left no row anywhere.
    var registry = new FakeReceptorRegistry(hasAnyConsumer: false);
    var (worker, transport, strategy, sp) = _buildWorker(registry);
    await using (sp) {
      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(transport.BatchHandler).IsNotNull()
        .Because("Worker must register a batch handler with the transport during StartAsync.");

      // As received: the stored form needs no serializer this harness lacks.
      var asReceived = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From((Guid)TrackedGuid.New()),
        Payload = JsonElement.Parse("{\"value\":\"hi\"}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
      };
      await transport.BatchHandler!.Invoke(
        [new TransportMessage(asReceived, _makeWrapperEnvelopeType())],
        cts.Token);

      await Assert.That(strategy.QueueInboxMessageCalls).IsEqualTo(1)
        .Because("a message with no local consumer is stored, and skipped after storage (#1720)");
      await Assert.That(strategy.LastQueued!.DiscardedOnReceive).IsEqualTo(InboxReceiveDiscard.NO_LOCAL_CONSUMER)
        .Because("the row records why it is not processed, so the store writes it settled");

      await worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task HandleMessage_BodyOffloadClaim_NotDroppedByNoConsumerGateAsync() {
    // Body-offload (claim-check): a claim's wire type is MessageEnvelope<BodyClaimEnvelopePayload>, which
    // NO service consumes. The no-consumer gate must NOT drop it — that would kill every offloaded message
    // before rehydration. The claim must proceed past the gate (rehydration restores the original type).
    var registry = new FakeReceptorRegistry(hasAnyConsumer: false);
    var (worker, transport, strategy, sp) = _buildWorker(registry, envelopeSerializer: new StubEnvelopeSerializer());
    await using (sp) {
      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

      var claimEnvelopeType = typeof(MessageEnvelope<BodyClaimEnvelopePayload>).AssemblyQualifiedName!;
      await transport.BatchHandler!.Invoke(
        [new TransportMessage(_makeEnvelope(), claimEnvelopeType)],
        cts.Token);

      await Assert.That(strategy.QueueInboxMessageCalls).IsEqualTo(1)
        .Because("The no-consumer gate must exempt offloaded claim envelopes so they proceed past the gate — no service consumes BodyClaimEnvelopePayload, but the real message is rehydrated downstream.");

      await worker.StopAsync(CancellationToken.None);
    }
  }

  private sealed class StubEnvelopeSerializer : IEnvelopeSerializer {
    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      var jsonEnvelope = new MessageEnvelope<JsonElement> {
        MessageId = envelope.MessageId,
        Payload = JsonSerializer.SerializeToElement(new { }),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
      };
      return new SerializedEnvelope(
        jsonEnvelope,
        typeof(MessageEnvelope<>).MakeGenericType(typeof(TMessage)).AssemblyQualifiedName!,
        typeof(TMessage).AssemblyQualifiedName!);
    }
    public object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName)
      => throw new NotImplementedException();
  }

  // Positive control (gate doesn't drop messages with consumers) and null-registry
  // pass-through are implicitly covered by the 161-test TransportConsumerWorker* suite —
  // its drop-gate-positive test exercises the symmetric invariant on a path that doesn't
  // require IEnvelopeSerializer. The 49-test ServiceBusConsumerWorker* suite covers the
  // null-registry pass-through. Both would break if slice 3's gate became unconditional.

  [Test]
  public async Task HandleMessage_CompileTimeEmptyButRuntimeReceptor_DoesNotDropAsync() {
    // Regression lock for the compile-time-vs-runtime gating gap at the receive boundary.
    // Same bug shape as the TransportConsumerWorker drop-gate fix: HasAnyConsumer is
    // source-generated and only knows about compile-time-declared consumers, so a message
    // type with no compile-time consumer but a runtime-registered receptor would be silently
    // dropped before the inbox row is written. The gate must also consult IReceptorRegistry's
    // HasAnyRuntimeReceptors. SBC is no longer on the prod path (TransportConsumerWorker
    // replaced it) but the symmetry keeps the legacy worker honest for anyone still
    // constructing it directly.
    var compileTimeRegistry = new FakeReceptorRegistry(hasAnyConsumer: false);
    var runtimeRegistry = new FakeRuntimeReceptorRegistry(
      hasAnyRuntimeReceptors: name => name.Contains("DropGateTestEvent", StringComparison.Ordinal));
    // Real EnvelopeSerializer so the message can flow past the gate into QueueInboxMessage —
    // the existing negative tests don't need this because the gate drops before serialization.
    var jsonOptions = new JsonSerializerOptions { TypeInfoResolver = DropGateTestJsonContext.Default };
    var envelopeSerializer = new EnvelopeSerializer(jsonOptions);
    var (worker, transport, strategy, sp) = _buildWorker(compileTimeRegistry, runtimeRegistry, envelopeSerializer);
    await using (sp) {
      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(transport.BatchHandler).IsNotNull()
        .Because("Worker must register a batch handler with the transport during StartAsync.");

      await transport.BatchHandler!.Invoke(
        [new TransportMessage(_makeEnvelope(), _makeWrapperEnvelopeType())],
        cts.Token);

      await Assert.That(strategy.QueueInboxMessageCalls).IsEqualTo(1)
        .Because("Drop gate must consult runtime registry too — when a runtime receptor exists for the inner type, the message must NOT be dropped even when compile-time HasAnyConsumer reports false.");

      await worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task HandleMessage_CompositeWireType_NotDroppedByNoConsumerGateAsync() {
    // Composites are wire-only (IMessage, never IEvent): no service registers a consumer for the
    // composite type itself — its consumers are registered for the INNER event types, which only
    // exist after the dispatch seam fans the composite out. HasAnyConsumer is therefore false for
    // every composite by construction, and an unexempted gate drops it before any inbox row is
    // written, losing the whole burst with no dead-letter and no recovery path. Mirrors the
    // TransportConsumerWorker lock so both receive paths stay honest.
    var jsonOptions = new JsonSerializerOptions { TypeInfoResolver = DropGateTestJsonContext.Default };
    var (worker, transport, strategy, sp) = _buildWorker(
      new FakeReceptorRegistry(hasAnyConsumer: false),
      envelopeSerializer: new EnvelopeSerializer(jsonOptions),
      eventMarkerResolver: new EventMarkerResolver(new CompositeMarkerCatalog()));
    await using (sp) {
      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));

      await transport.BatchHandler!.Invoke(
        [new TransportMessage(_makeEnvelope(), _makeWrapperEnvelopeType())],
        cts.Token);

      await Assert.That(strategy.QueueInboxMessageCalls).IsEqualTo(1)
        .Because("The no-consumer gate must exempt composites — nothing consumes the composite type itself, " +
                 "so dropping here destroys the whole burst before the dispatch seam can fan it out into its inner events.");

      await worker.StopAsync(CancellationToken.None);
    }
  }

  // ===== Absorbed namespaces (#1776) =====

  /// <summary>The shared discard policy over a routing that absorbs <paramref name="absorb"/>, as the worker pipeline registers it.</summary>
  private static MessageDiscardPolicy _policy(bool hasAnyConsumer, params string[] absorb) =>
    new(new FakeReceptorRegistry(hasAnyConsumer), NullLogger<MessageDiscardPolicy>.Instance,
      new System.Diagnostics.Metrics.Meter("Whizbang.Tests.ServiceBusConsumerWorkerDropGateTests"),
      Options.Create(new RoutingOptions().AbsorbNamespaces(absorb)),
      new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance);

  private static MessageEnvelope<JsonElement> _asReceived() => new() {
    MessageId = MessageId.From((Guid)TrackedGuid.New()),
    Payload = JsonElement.Parse("{\"value\":\"hi\"}"),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
  };

  private static async Task<InboxMessage> _deliverAsync(bool hasAnyConsumer, params string[] absorb) {
    var (worker, transport, strategy, sp) = _buildWorker(
      new FakeReceptorRegistry(hasAnyConsumer), discardPolicy: _policy(hasAnyConsumer, absorb));
    await using (sp) {
      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));
      await transport.BatchHandler!.Invoke([new TransportMessage(_asReceived(), _makeWrapperEnvelopeType())], cts.Token);
      await worker.StopAsync(CancellationToken.None);
    }
    await Assert.That(strategy.QueueInboxMessageCalls).IsEqualTo(1).Because("every received message is stored (#1720)");
    return strategy.LastQueued!;
  }

  [Test]
  public async Task HandleMessage_UnconsumedEventInAnAbsorbedNamespace_IsStoredLive_SoTheEventStoreCapturesItAsync() {
    // Parity with TransportConsumerWorker: an absorbed namespace is persisted locally whether or not anything here
    // consumes it yet, so a perspective added later can rebuild from it.
    var stored = await _deliverAsync(hasAnyConsumer: false, typeof(DropGateTestEvent).Namespace!);

    await Assert.That(stored.DiscardedOnReceive).IsNull()
      .Because("an absorbed event is kept even with no local consumer, so the row is stored live for the event-store write");
  }

  [Test]
  public async Task HandleMessage_UnconsumedEventOutsideTheAbsorbedNamespaces_IsStillStoredSettledAsync() {
    var stored = await _deliverAsync(hasAnyConsumer: false, "Some.Other.Contracts");

    await Assert.That(stored.DiscardedOnReceive).IsEqualTo(InboxReceiveDiscard.NO_LOCAL_CONSUMER)
      .Because("absorbing is namespace-scoped; an unconsumed event elsewhere is still skipped on receive");
  }

  [Test]
  public async Task HandleMessage_AbsorbedEventWithALocalConsumer_IsStoredLiveAsBeforeAsync() {
    var stored = await _deliverAsync(hasAnyConsumer: true, typeof(DropGateTestEvent).Namespace!);

    await Assert.That(stored.DiscardedOnReceive).IsNull()
      .Because("a consumed event is processed whether or not its namespace is absorbed");
  }
}
