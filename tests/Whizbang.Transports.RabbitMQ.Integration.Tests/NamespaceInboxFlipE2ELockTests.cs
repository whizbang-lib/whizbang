// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Containers;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// THE PHASE-6 E2E ACCEPTANCE LOCKS (RabbitMQ tier) — the per-namespace-command-inboxes
/// spec's §test-cases against a real broker: entity derivation, single-handler exclusivity
/// with a zero-message non-handler queue, multi-handler fan-out, loud unroutable failure,
/// store-then-skip of a mis-delivery on the new entities (#1720), same-stream ordering within a namespace,
/// cross-namespace interleave completeness (the deliberate semantic change; the store-side
/// pump remains the ordering authority — its final-state lock lives at the store/harness
/// tier), and per-namespace DLQ + replay.
/// </summary>
/// <remarks>
/// Exchanges are namespace-derived (fixed); isolation on the shared broker comes from
/// a virtual host per test (#2973). Publishes ride the REAL flip path: OutboxWork →
/// TransportPublishStrategy(+NamespaceOutboxStrategy) → marked destination → transport
/// (passive existence probe — publishers never declare command inbox exchanges).
/// </remarks>
[Category("Integration")]
[NotInParallel("RabbitMQ")]
public sealed class NamespaceInboxFlipE2ELockTests {
  private const string ORDERS_ENTITY = "inbox.wbtopo.orders.commands";
  private const string BILLING_ENTITY = "inbox.wbtopo.billing.commands";
  private const string FIFO_ENTITY = "inbox.wbtopo.fifo.commands";
  private const string FIFO2_ENTITY = "inbox.wbtopo.fifo2.commands";

  private static readonly JsonSerializerOptions _jsonOptions = JsonContextRegistry.CreateCombinedOptions();

  private RabbitMqTestVirtualHost? _virtualHost;
  private IConnection? _connection;
  private readonly List<IAsyncDisposable> _disposables = [];

  [Before(Test)]
  public async Task SetupAsync(CancellationToken cancellationToken) {
    _virtualHost = await SharedRabbitMqContainer.CreateVirtualHostAsync("namespace-inbox", cancellationToken: cancellationToken);
    _connection = await RabbitMqTestBroker.ConnectAsync(_virtualHost.ConnectionString, cancellationToken);
  }

  [After(Test)]
  public async Task CleanupAsync() {
    foreach (var disposable in _disposables) {
      try {
        await disposable.DisposeAsync();
      } catch {
        // Best-effort teardown — a torn-down broker connection must not fail the test run.
      }
    }
    _disposables.Clear();
    try {
      if (_connection is not null) {
        await _connection.CloseAsync();
        _connection.Dispose();
      }
    } catch {
      // Ignore close races on shutdown.
    }
    _connection = null;
    if (_virtualHost is not null) {
      await _virtualHost.DisposeAsync();
    }
  }

  // ---------- helpers ----------

  private async Task<RabbitMQTransport> _createTransportAsync(
      RabbitMQOptions? options = null, Whizbang.Core.Routing.IMessageDiscardPolicy? discardPolicy = null) {
    var pool = new RabbitMQChannelPool(_connection!, maxChannels: 5);
    var transport = new RabbitMQTransport(
      _connection!, _jsonOptions, pool, options ?? new RabbitMQOptions(), logger: null, discardPolicy);
    await transport.InitializeAsync();
    _disposables.Add(transport);
    return transport;
  }

  /// <summary>The REAL publish path: TransportPublishStrategy with the flip strategy —
  /// commands resolve to their per-namespace inbox at publish time.</summary>
  private static TransportPublishStrategy _flipPublishStrategy(RabbitMQTransport transport) {
    var routingOptions = new RoutingOptions().RouteAllCommandNamespacesToInbox();
    return new TransportPublishStrategy(
      transport: transport,
      readinessCheck: new DefaultTransportReadinessCheck(),
      inboxTopic: "inbox",
      loggerFactory: NullLoggerFactory.Instance,
      namespaceRouting: new NamespaceOutboxStrategy(routingOptions));
  }

  private static OutboxWork _commandWork<TPayload>(TPayload payload, Guid? streamId = null)
      where TPayload : notnull {
    var messageId = Guid.CreateVersion7();
    var payloadElement = JsonSerializer.SerializeToElement(payload, _jsonOptions.GetTypeInfo(typeof(TPayload))!);
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = payloadElement,
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow,
          Topic = "phase6-flip-lock",
          ServiceInstance = ServiceInstanceInfo.Unknown
        }
      ]
    };
    return new OutboxWork {
      MessageId = messageId,
      Destination = "inbox", // the pre-flip stamp; publish-time resolution is the authority
      Envelope = envelope,
      EnvelopeType = typeof(MessageEnvelope<TPayload>).AssemblyQualifiedName!,
      MessageType = typeof(TPayload).AssemblyQualifiedName!,
      StreamId = streamId,
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };
  }

  private static TransportDestination _subscribeDestination(string exchange, string subscriberName) =>
    new(exchange, "#", new Dictionary<string, JsonElement> {
      ["SubscriberName"] = JsonElement.Parse($"\"{subscriberName}\"")
    });

  private static string _uniqueService(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

  /// <summary>
  /// The message ids on <paramref name="dlqName"/>, read without taking them: every message is fetched unacked and the
  /// channel is closed, which returns them all to the queue.
  /// </summary>
  private async Task<List<string?>> _deadLetteredMessageIdsAsync(string dlqName, CancellationToken ct) {
    var ids = new List<string?>();
    await using var channel = await _connection!.CreateChannelAsync(cancellationToken: ct);
    while (await channel.BasicGetAsync(dlqName, autoAck: false, ct) is { } result) {
      ids.Add(result.BasicProperties.MessageId);
    }
    return ids;
  }

  // ---------- §routing & delivery ----------

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task CommandType_InboxEntityDerivesFromContractNamespace_PublisherAndSubscriberAgreeAsync(CancellationToken ct) {
    _ = ct; // strategy-level test — no broker I/O to cancel
    var routingOptions = new RoutingOptions().RouteCommandNamespaceToInbox("WbTopo.Orders.Commands");
    var outbox = new NamespaceOutboxStrategy(routingOptions);
    var destination = outbox.GetDestination(
      typeof(WbTopo.Orders.Commands.PlaceOrder),
      new HashSet<string>(StringComparer.OrdinalIgnoreCase),
      MessageKind.Command);

    await Assert.That(destination.Address).IsEqualTo(ORDERS_ENTITY);

    var inbox = new NamespaceInboxStrategy();
    var context = new InboxSubscriptionContext(
      "svc-orders",
      new HashSet<string>(StringComparer.OrdinalIgnoreCase),
      [new HandledMessageInfo("WbTopo.Orders.Commands.PlaceOrder", "wbtopo.orders.commands", MessageKind.Command)]);
    var ownedInbox = inbox.GetSubscriptions(context)
      .First(s => s.Metadata?.ContainsKey(NamespaceInboxStrategy.OwnedCommandInboxMetadataKey) == true);

    await Assert.That(ownedInbox.Topic).IsEqualTo(destination.Address)
      .Because("publisher and subscriber derive the SAME entity name from the contract namespace");
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task FlippedCommand_SingleHandler_ExactlyTheHandlingServiceReceives_NonHandlerQueueStaysEmptyAsync(CancellationToken ct) {
    var transport = await _createTransportAsync();
    var handlerService = _uniqueService("svc-orders");
    var idleService = _uniqueService("svc-billing");

    // The handling service subscribes (dark-provisions its exchange+queue+binding).
    var work = _commandWork(new WbTopo.Orders.Commands.PlaceOrder($"single-{Guid.CreateVersion7():N}"));
    var handlerAwaiter = new Whizbang.Testing.Transport.MessageIdAwaiter(work.MessageId.ToString());
    var handlerSubscription = await transport.SubscribeRetryingTimeoutsAsync(
      handlerAwaiter.Handler, _subscribeDestination(ORDERS_ENTITY, handlerService), ct);

    // A NON-handling service provisioned-but-idle on ITS OWN namespace: exchange + queue +
    // binding exist, NO consumer — its queue depth after the publish is the broker-op probe.
    await using (var provisionChannel = await _connection!.CreateChannelAsync(cancellationToken: ct)) {
      await provisionChannel.ExchangeDeclareAsync(BILLING_ENTITY, "topic", durable: true, autoDelete: false, cancellationToken: ct);
      await provisionChannel.QueueDeclareAsync($"{idleService}-{BILLING_ENTITY}", durable: true, exclusive: false, autoDelete: false, arguments: null, cancellationToken: ct);
      await provisionChannel.QueueBindAsync($"{idleService}-{BILLING_ENTITY}", BILLING_ENTITY, "#", cancellationToken: ct);
    }

    try {
      var publish = _flipPublishStrategy(transport);
      var result = await publish.PublishAsync(work, ct);
      await Assert.That(result.Success).IsTrue();

      var received = await handlerAwaiter.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, ct);
      await Assert.That(received).IsEqualTo(work.MessageId.ToString());

      // Zero broker operations for the non-handler: its queue never saw the message.
      await using var probeChannel = await _connection!.CreateChannelAsync(cancellationToken: ct);
      var depth = await probeChannel.MessageCountAsync($"{idleService}-{BILLING_ENTITY}", ct);
      await Assert.That(depth).IsEqualTo(0u)
        .Because("a flipped command must incur ZERO broker operations on non-handling services — no copy, no receive, no settle");
    } finally {
      handlerSubscription.Dispose();
    }
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task FlippedCommand_MultiHandlerNamespace_AllHandlingServicesReceiveAsync(CancellationToken ct) {
    var transport = await _createTransportAsync();
    var work = _commandWork(new WbTopo.Billing.Commands.ChargeCard($"multi-{Guid.CreateVersion7():N}"));

    var awaiterA = new Whizbang.Testing.Transport.MessageIdAwaiter(work.MessageId.ToString());
    var awaiterB = new Whizbang.Testing.Transport.MessageIdAwaiter(work.MessageId.ToString());
    var subscriptionA = await transport.SubscribeRetryingTimeoutsAsync(
      awaiterA.Handler, _subscribeDestination(BILLING_ENTITY, _uniqueService("svc-billing-a")), ct);
    var subscriptionB = await transport.SubscribeRetryingTimeoutsAsync(
      awaiterB.Handler, _subscribeDestination(BILLING_ENTITY, _uniqueService("svc-billing-b")), ct);

    try {
      var publish = _flipPublishStrategy(transport);
      await publish.PublishAsync(work, ct);

      await Assert.That(await awaiterA.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, ct)).IsEqualTo(work.MessageId.ToString());
      await Assert.That(await awaiterB.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, ct)).IsEqualTo(work.MessageId.ToString())
        .Because("legitimate multi-handler fan-out is preserved: every handling service receives");
    } finally {
      subscriptionA.Dispose();
      subscriptionB.Dispose();
    }
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task UnroutableFlippedCommand_NoExchangeProvisioned_LoudTypedFailureAtPublishAsync(CancellationToken ct) {
    // A namespace nobody EVER provisioned (unique per run — never declared on this broker).
    var transport = await _createTransportAsync();
    var unroutedEntity = $"inbox.wbtopo.unrouted{Guid.NewGuid():N}.commands";
    var marked = new TransportDestination(
      unroutedEntity,
      "wbtopo.unrouted.commands.lostcommand",
      new Dictionary<string, JsonElement> {
        [CommandInboxNaming.RequireProvisionedEntityMetadataKey] = JsonElement.Parse("true")
      });
    var envelope = new MessageEnvelope<TestMessage> {
      MessageId = MessageId.New(),
      Payload = new TestMessage("unroutable"),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      Hops = []
    };

    var exception = await Assert.ThrowsAsync<UnroutableDestinationException>(() =>
      transport.PublishAsync(envelope, marked, cancellationToken: ct));

    await Assert.That(exception!.EntityName).IsEqualTo(unroutedEntity)
      .Because("the typed failure carries the entity name — the operator's provision-or-rollback pointer");

    // Never silently created: the passive probe must not have declared the exchange.
    await using var probeChannel = await _connection!.CreateChannelAsync(cancellationToken: ct);
    await Assert.ThrowsAsync<OperationInterruptedException>(async () =>
      await probeChannel.ExchangeDeclarePassiveAsync(unroutedEntity, ct));
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task MisdeliveredMessage_OnFlippedEntity_IsStoredSettledByTheConsumer_NeverWork_NoDlqAsync(CancellationToken ct) {
    // #1720 replaces discard-at-the-receive-boundary with store-then-skip. A deliverable, deserializable message whose
    // type this service does NOT consume (a ChargeCard mis-delivered onto the orders exchange) is no longer acked unstored
    // by the transport: the REAL consumer worker stores it, settled with the no-local-consumer reason, so it is never
    // claimed or dispatched, then the transport acks it. It never reaches a receptor and is never dead-lettered. The
    // worker's receptor registry consumes PlaceOrder (the sentinel) and nothing else.
    var transport = await _createTransportAsync();
    var handlerService = _uniqueService("svc-orders");
    var inbox = new Whizbang.Testing.MultiService.CapturingWorkCoordinator();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddScoped<IWorkCoordinator>(_ => inbox);
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(_jsonOptions));
    services.AddWhizbangMessageSecurity(opts => opts.AllowAnonymous = true);
    await using var provider = services.BuildServiceProvider();
    var consumerOptions = new TransportConsumerOptions();
    consumerOptions.Destinations.Add(_subscribeDestination(ORDERS_ENTITY, handlerService));
    var worker = new TransportConsumerWorker(
      transport: transport,
      options: consumerOptions,
      resilienceOptions: new Whizbang.Core.Resilience.SubscriptionResilienceOptions(),
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      jsonOptions: _jsonOptions,
      orderedProcessor: new OrderedStreamProcessor(NullLogger<OrderedStreamProcessor>.Instance),
      metrics: null,
      logger: NullLogger<TransportConsumerWorker>.Instance,
      serviceInstanceProvider: new ServiceInstanceProvider(Guid.CreateVersion7(), handlerService, "phase6-host", 1),
      routingOptions: Options.Create(new RoutingOptions()),
      workChannelWriter: new WorkChannelWriter(),
      claimWorkerOptions: Options.Create(new ClaimWorkerOptions()),
      receptorRegistry: new ConsumesOnlyPlaceOrderRegistry(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
      eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
      controlClass: Options.Create(new ControlClassOptions()),
      // One message per batch, so each is stored and settled with the broker on its own.
      transportBatchOptions: new TransportBatchOptions { BatchSize = 1 });
    await worker.StartAsync(ct);

    try {
      await worker.SubscriptionsReady.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, ct);
      var publish = _flipPublishStrategy(transport);

      // Mis-delivered FIRST: a ChargeCard envelope straight onto the ORDERS exchange.
      var misdelivered = _commandWork(new WbTopo.Billing.Commands.ChargeCard("misdelivered"));
      await transport.PublishAsync(
        misdelivered.Envelope, new TransportDestination(ORDERS_ENTITY, "wbtopo.orders.commands.misdelivered"),
        misdelivered.EnvelopeType, cancellationToken: ct);

      // Then the sentinel; single consumer on one queue, strict order: once the sentinel is stored, the mis-delivered
      // message's fate is final.
      var sentinelWork = _commandWork(new WbTopo.Orders.Commands.PlaceOrder($"sentinel-{Guid.CreateVersion7():N}"));
      await publish.PublishAsync(sentinelWork, ct);
      var stored = await inbox.WaitForInboxAsync(2, RabbitMqTestBroker.DeliveryHangGuard);

      await Assert.That(stored.Single(r => r.MessageId == misdelivered.MessageId).DiscardedOnReceive)
        .IsEqualTo(InboxReceiveDiscard.NO_LOCAL_CONSUMER)
        .Because("the mis-delivered message is stored settled: durable and inspectable, never claimed, dispatched or handled");
      await Assert.That(stored.Single(r => r.MessageId == sentinelWork.MessageId).DiscardedOnReceive).IsNull()
        .Because("the sentinel is this service's only work");

      // Stored, then acked at the broker: NOT dead-lettered. The DLQ is read for THIS message rather than counted. Before
      // #2421 the dead-letter exchange was a fanout every subscriber's DLQ on the orders exchange was bound to, so a
      // message dead-lettered from ANOTHER queue on it (the DLQ test in the other target framework's process, on the same
      // shared broker) was copied into this queue's DLQ too (#2417); reading for this message stays correct either way.
      var deadLettered = await _deadLetteredMessageIdsAsync($"{handlerService}-{ORDERS_ENTITY}.dlq", ct);
      await Assert.That(deadLettered).DoesNotContain(misdelivered.MessageId.ToString())
        .Because("a mis-delivery is stored and skipped, not poison");
      await Assert.That(deadLettered).DoesNotContain(sentinelWork.MessageId.ToString())
        .Because("the sentinel is this service's work, stored and acked");
    } finally {
      await worker.StopAsync(CancellationToken.None);
      worker.Dispose();
    }
  }


  // ---------- §ordering ----------

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task SameStreamSameNamespace_StrictWireOrderPreservedAsync(CancellationToken ct) {
    const int count = 20;
    var streamId = Guid.CreateVersion7();
    var marker = $"fifo-{Guid.CreateVersion7():N}";
    var transport = await _createTransportAsync(new RabbitMQOptions { EnableSingleActiveConsumer = true });

    var receivedSequences = new List<int>();
    var allReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var subscription = await transport.SubscribeRetryingTimeoutsAsync(
      (envelope, _, _) => {
        if (envelope is MessageEnvelope<WbTopo.Fifo.Commands.FifoStep> step && step.Payload.Marker == marker) {
          lock (receivedSequences) {
            receivedSequences.Add(step.Payload.Sequence);
            if (receivedSequences.Count == count) {
              allReceived.TrySetResult();
            }
          }
        }
        return Task.CompletedTask;
      },
      _subscribeDestination(FIFO_ENTITY, _uniqueService("svc-fifo")), ct);

    try {
      var publish = _flipPublishStrategy(transport);
      for (var i = 0; i < count; i++) {
        var result = await publish.PublishAsync(
          _commandWork(new WbTopo.Fifo.Commands.FifoStep(marker, i), streamId), ct);
        await Assert.That(result.Success).IsTrue();
      }

      await allReceived.Task.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, ct);
      List<int> snapshot;
      lock (receivedSequences) {
        snapshot = [.. receivedSequences];
      }
      for (var i = 0; i < count; i++) {
        await Assert.That(snapshot[i]).IsEqualTo(i)
          .Because("same stream + same namespace = strict wire order on the flipped entity (single-active-consumer queue)");
      }
    } finally {
      subscription.Dispose();
    }
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task SameStreamAcrossTwoNamespaces_InterleavedPublish_AllArrive_PerNamespaceOrderPreservedAsync(CancellationToken ct) {
    // THE DELIBERATE SEMANTIC CHANGE: one stream's commands in two namespaces ride two
    // exchanges and may interleave IN WIRE ORDER across them. The lock: nothing is lost
    // and per-namespace order holds. The store-side work pump remains the ordering
    // authority — its final-state lock lives in the MultiService/store-tier suite.
    const int perNamespace = 10;
    var streamId = Guid.CreateVersion7();
    var marker = $"interleave-{Guid.CreateVersion7():N}";
    var transport = await _createTransportAsync(new RabbitMQOptions { EnableSingleActiveConsumer = true });

    var fifoSequences = new List<int>();
    var fifo2Sequences = new List<int>();
    var allReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var gate = new Lock();

    void _record(List<int> sink, int sequence) {
      lock (gate) {
        sink.Add(sequence);
        if (fifoSequences.Count == perNamespace && fifo2Sequences.Count == perNamespace) {
          allReceived.TrySetResult();
        }
      }
    }

    var subscriptionA = await transport.SubscribeRetryingTimeoutsAsync(
      (envelope, _, _) => {
        if (envelope is MessageEnvelope<WbTopo.Fifo.Commands.FifoStep> step && step.Payload.Marker == marker) {
          _record(fifoSequences, step.Payload.Sequence);
        }
        return Task.CompletedTask;
      },
      _subscribeDestination(FIFO_ENTITY, _uniqueService("svc-fifo")), ct);
    var subscriptionB = await transport.SubscribeRetryingTimeoutsAsync(
      (envelope, _, _) => {
        if (envelope is MessageEnvelope<WbTopo.Fifo2.Commands.Fifo2Step> step && step.Payload.Marker == marker) {
          _record(fifo2Sequences, step.Payload.Sequence);
        }
        return Task.CompletedTask;
      },
      _subscribeDestination(FIFO2_ENTITY, _uniqueService("svc-fifo2")), ct);

    try {
      var publish = _flipPublishStrategy(transport);
      for (var i = 0; i < perNamespace; i++) {
        await publish.PublishAsync(_commandWork(new WbTopo.Fifo.Commands.FifoStep(marker, i), streamId), ct);
        await publish.PublishAsync(_commandWork(new WbTopo.Fifo2.Commands.Fifo2Step(marker, i), streamId), ct);
      }

      await allReceived.Task.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, ct);
      List<int> fifoSnapshot;
      List<int> fifo2Snapshot;
      lock (gate) {
        fifoSnapshot = [.. fifoSequences];
        fifo2Snapshot = [.. fifo2Sequences];
      }

      await Assert.That(fifoSnapshot.Count).IsEqualTo(perNamespace).Because("no loss across the split");
      await Assert.That(fifo2Snapshot.Count).IsEqualTo(perNamespace).Because("no loss across the split");
      for (var i = 0; i < perNamespace; i++) {
        await Assert.That(fifoSnapshot[i]).IsEqualTo(i).Because("within one namespace, ordering is unchanged");
        await Assert.That(fifo2Snapshot[i]).IsEqualTo(i).Because("within one namespace, ordering is unchanged");
      }
    } finally {
      subscriptionA.Dispose();
      subscriptionB.Dispose();
    }
  }

  // ---------- §shared-inbox retirement (phase 7) ----------

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task Retirement_FullFlip_CommandRidesNamespaceInbox_SystemBroadcasts_SharedExchangeStaysSilentAsync(CancellationToken ct) {
    // THE PHASE-7 RETIREMENT SHAPE against a real broker: full flip + retirement. The legacy
    // shared exchange still EXISTS broker-side (retirement removes traffic; the operator
    // deletes the entity later) — a match-all probe queue bound to it is the observable: if
    // anything still landed on the shared exchange, the probe queue would receive it. The
    // strict zero-broker-op count lives in the recording-double lock
    // (RabbitMQSharedInboxRetirementE2ELockTests).
    var transport = await _createTransportAsync();
    var handlerService = _uniqueService("svc-orders");
    var broadcastService = _uniqueService("svc-broadcast");
    var probeQueue = $"{_uniqueService("legacy-probe")}-inbox";

    await using (var legacyChannel = await _connection!.CreateChannelAsync(cancellationToken: ct)) {
      await legacyChannel.ExchangeDeclareAsync("inbox", "topic", durable: true, autoDelete: false, cancellationToken: ct);
      await legacyChannel.QueueDeclareAsync(probeQueue, durable: true, exclusive: false, autoDelete: false, arguments: null, cancellationToken: ct);
      await legacyChannel.QueueBindAsync(probeQueue, "inbox", "#", cancellationToken: ct);
    }

    var routingOptions = new RoutingOptions().RouteAllCommandNamespacesToInbox().RetireSharedInbox();
    var commandWork = _commandWork(new WbTopo.Orders.Commands.PlaceOrder($"retire-{Guid.CreateVersion7():N}"));
    var systemWork = _commandWork(new Whizbang.Core.Commands.System.RebuildPerspectiveCommand(
      PerspectiveNames: ["retirement-probe"]));

    var commandAwaiter = new Whizbang.Testing.Transport.MessageIdAwaiter(commandWork.MessageId.ToString());
    var systemAwaiter = new Whizbang.Testing.Transport.MessageIdAwaiter(systemWork.MessageId.ToString());
    var handlerSubscription = await transport.SubscribeRetryingTimeoutsAsync(
      commandAwaiter.Handler, _subscribeDestination(ORDERS_ENTITY, handlerService), ct);
    var broadcastSubscription = await transport.SubscribeRetryingTimeoutsAsync(
      systemAwaiter.Handler,
      _subscribeDestination(CommandInboxNaming.SystemBroadcastTopic, broadcastService), ct);

    try {
      var publish = new TransportPublishStrategy(
        transport: transport,
        readinessCheck: new DefaultTransportReadinessCheck(),
        inboxTopic: "inbox",
        loggerFactory: NullLoggerFactory.Instance,
        namespaceRouting: new NamespaceOutboxStrategy(routingOptions));
      var commandResult = await publish.PublishAsync(commandWork, ct);
      var systemResult = await publish.PublishAsync(systemWork, ct);
      await Assert.That(commandResult.Success).IsTrue();
      await Assert.That(systemResult.Success).IsTrue();

      await Assert.That(await commandAwaiter.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, ct))
        .IsEqualTo(commandWork.MessageId.ToString())
        .Because("under retirement a domain command rides its per-namespace inbox");
      await Assert.That(await systemAwaiter.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, ct))
        .IsEqualTo(systemWork.MessageId.ToString())
        .Because("a framework-reserved system command broadcasts on inbox.whizbang — the sole carve-out");

      // Both arrivals fence the publishes as fully routed broker-side; the legacy probe
      // queue must have received NOTHING.
      await using var probeChannel = await _connection!.CreateChannelAsync(cancellationToken: ct);
      var depth = await probeChannel.MessageCountAsync(probeQueue, ct);
      await Assert.That(depth).IsEqualTo(0u)
        .Because("NOTHING lands on the legacy shared exchange under retirement — the end-state has no catch-all");
    } finally {
      handlerSubscription.Dispose();
      broadcastSubscription.Dispose();
      try {
        await using var cleanup = await _connection!.CreateChannelAsync(cancellationToken: ct);
        await cleanup.QueueDeleteAsync(probeQueue, ifUnused: false, ifEmpty: false, cancellationToken: ct);
      } catch (OperationInterruptedException) {
        // Best-effort probe-queue cleanup — a torn-down channel must not fail the test.
      }
    }
  }

  // ---------- §DLQ & recovery ----------

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task FlippedNamespaceFailures_LandInThatNamespacesDlq_AndReplayFromTheNewEntityAsync(CancellationToken ct) {
    // Failures on a flipped namespace land in THE FLIPPED QUEUE's DLQ ({queue}.dlq via
    // {exchange}.dlx.direct on the DLQ's own key (#2421), per contract area), and dead-letter recovery replays from the new
    // entity. MaxDeliveryAttempts=2: first delivery nacks+requeues, second dead-letters.
    var failureMarker = $"dlq-{Guid.CreateVersion7():N}";
    var handlerService = _uniqueService("svc-orders");
    var transport = await _createTransportAsync(new RabbitMQOptions { MaxDeliveryAttempts = 2 });

    var poisoned = true;
    var replayAwaiter = new Whizbang.Testing.Transport.SignalAwaiter();
    var deliveriesBeforeCure = 0;
    var replayedMessageId = Guid.Empty;
    var subscription = await transport.SubscribeRetryingTimeoutsAsync(
      (envelope, _, _) => {
        if (envelope is MessageEnvelope<WbTopo.Orders.Commands.PlaceOrder> order
            && order.Payload.Marker == failureMarker) {
          if (Volatile.Read(ref poisoned)) {
            Interlocked.Increment(ref deliveriesBeforeCure);
            throw new InvalidOperationException(failureMarker);
          }
          replayedMessageId = order.MessageId.Value;
          replayAwaiter.Signal();
        }
        return Task.CompletedTask;
      },
      _subscribeDestination(ORDERS_ENTITY, handlerService), ct);

    try {
      var publish = _flipPublishStrategy(transport);
      var work = _commandWork(new WbTopo.Orders.Commands.PlaceOrder(failureMarker));
      var publishResult = await publish.PublishAsync(work, ct);
      await Assert.That(publishResult.Success).IsTrue();

      // DLQ arrival IS the completion signal for nack → redeliver → dead-letter — consumed
      // via a dedicated DLQ consumer (signal-based, no polling).
      var dlqQueue = $"{handlerService}-{ORDERS_ENTITY}.dlq";
      await using var dlqChannel = await _connection!.CreateChannelAsync(cancellationToken: ct);
      var deadLetteredTcs = new TaskCompletionSource<(ulong DeliveryTag, IReadOnlyBasicProperties Properties, byte[] Body)>(
        TaskCreationOptions.RunContinuationsAsynchronously);
      var dlqConsumer = new AsyncEventingBasicConsumer(dlqChannel);
      dlqConsumer.ReceivedAsync += (_, args) => {
        deadLetteredTcs.TrySetResult((args.DeliveryTag, args.BasicProperties, args.Body.ToArray()));
        return Task.CompletedTask;
      };
      await dlqChannel.BasicConsumeAsync(dlqQueue, autoAck: false, consumer: dlqConsumer, cancellationToken: ct);

      var (DeliveryTag, Properties, Body) = await deadLetteredTcs.Task.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, ct);

      // It is OUR command sitting on THIS namespace's DLQ, not an unrelated arrival on a shared
      // broker: the dead-lettered copy carries the published message id.
      await Assert.That(Properties.MessageId).IsEqualTo(work.MessageId.ToString());
      // MaxDeliveryAttempts=2 is the reason it got here: first delivery nacks and requeues, the
      // second dead-letters. One delivery would mean it never retried; three would mean the cap
      // is not being honored and a poison command loops.
      await Assert.That(Volatile.Read(ref deliveriesBeforeCure)).IsEqualTo(2);

      // REPLAY from the new entity: cure the handler, republish the dead-lettered body to
      // the SAME flipped exchange, ack the DLQ copy.
      Volatile.Write(ref poisoned, false);
      var replayProperties = new BasicProperties {
        MessageId = Properties.MessageId,
        ContentType = Properties.ContentType,
        Persistent = true,
        Headers = Properties.Headers?.ToDictionary(kv => kv.Key, kv => kv.Value)
      };
      await dlqChannel.BasicPublishAsync(
        ORDERS_ENTITY, "wbtopo.orders.commands.placeorder", mandatory: false,
        basicProperties: replayProperties, body: Body, cancellationToken: ct);
      await dlqChannel.BasicAckAsync(DeliveryTag, multiple: false, ct);

      await replayAwaiter.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, ct);

      // Recovery republishes the dead-lettered body through the flipped exchange, so what comes
      // back is the ORIGINAL command, not a newly minted one -- an id change here would break
      // every downstream idempotency key the message already travelled under.
      await Assert.That(replayedMessageId).IsEqualTo(work.MessageId);
    } finally {
      subscription.Dispose();
    }
  }

  /// <summary>Registry stub for the discard lock: this service consumes PlaceOrder envelopes
  /// only — anything else on its inbox is a mis-delivery the receive boundary must drop.</summary>
  private sealed class ConsumesOnlyPlaceOrderRegistry : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => _consumes(messageType);
    public bool HasInboxHandler(string messageType) => _consumes(messageType);
    public bool HasAnyConsumer(string messageType) => _consumes(messageType);
    private static bool _consumes(string messageType) =>
      messageType.Contains("PlaceOrder", StringComparison.Ordinal);
  }
}
