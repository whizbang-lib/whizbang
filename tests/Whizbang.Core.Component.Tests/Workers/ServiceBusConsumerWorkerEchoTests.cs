// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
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
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;
using Whizbang.Core.Tests.Workers.SbEchoOwned;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers.SbEchoOwned {
  /// <summary>An event of the namespace the receiving service owns.</summary>
  internal sealed record OwnedNoteEvent(string Value) : IEvent;

  /// <summary>A command of the namespace the receiving service owns.</summary>
  internal sealed record OwnedNoteCommand(string Value) : ICommand;
}

namespace Whizbang.Core.Tests.Workers {
  /// <summary>
  /// #3295: <see cref="ServiceBusConsumerWorker"/>, a worker a host registers itself, applies the receive rules the transport
  /// consumer applies, from the one shared gate (<see cref="ReceiveConsumerGate"/>): a message directed at another service,
  /// this service's own event delivered back (a loopback, or another service's copy, #3246) and this service's own command
  /// sent back are each stored settled with the reason, never handled; a scheduled own event is handled at its delivery
  /// (#1401), and another service's command of this service's namespace is handled.
  /// </summary>
  /// <code-under-test>src/Whizbang.Core/Workers/ServiceBusConsumerWorker.cs</code-under-test>
  [NotInParallel("WhizbangBackgroundServiceTests")]
  public class ServiceBusConsumerWorkerEchoTests {
    private const string THIS_SERVICE = "test-svc";
    private const string OTHER_SERVICE = "other-svc";
    private static readonly Guid _thisServiceId = Guid.Parse("0a000000-0000-7000-8000-0000000000a1");
    private static readonly Guid _otherServiceId = Guid.Parse("0b000000-0000-7000-8000-0000000000b1");

    private static readonly string _ownedEventWire = typeof(MessageEnvelope<OwnedNoteEvent>).AssemblyQualifiedName!;
    private static readonly string _ownedCommandWire = typeof(MessageEnvelope<OwnedNoteCommand>).AssemblyQualifiedName!;

    [Test]
    public async Task ALoopbackOfThisServicesOwnEvent_IsStoredSettledAsAnOwnedEchoAsync() {
      var reasons = await _deliverAsync(_ownedEventWire, _envelope(THIS_SERVICE, _thisServiceId));

      await Assert.That(reasons.Single()).IsEqualTo(InboxReceiveDiscard.OWNED_ECHO);
    }

    [Test]
    public async Task ThisServicesOwnEvent_AttributedToAnotherService_IsStoredSettledAsReturnedAsync() {
      var reasons = await _deliverAsync(_ownedEventWire, _envelope(OTHER_SERVICE, _otherServiceId));

      await Assert.That(reasons.Single()).IsEqualTo(InboxReceiveDiscard.RETURNED_OWN_EVENT);
    }

    /// <summary>
    /// An instance not yet released since the event was renamed sends it under its former name. It is still this service's
    /// own event: read as an unknown one, it was handled and stored as the other service's.
    /// </summary>
    [Test]
    public async Task ThisServicesOwnEvent_UnderItsFormerName_AttributedToAnotherService_IsStoredSettledAsReturnedAsync() {
      var former = TypeNameFormatter.Format(typeof(OwnedNoteEvent)).Replace("OwnedNoteEvent", "FormerlyNamedNoteEvent", StringComparison.Ordinal);
      JsonContextRegistry.RegisterTypeName(former, typeof(OwnedNoteEvent), JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
      var formerWire = _ownedEventWire.Replace("OwnedNoteEvent", "FormerlyNamedNoteEvent", StringComparison.Ordinal);

      var reasons = await _deliverAsync(formerWire, _envelope(OTHER_SERVICE, _otherServiceId));

      await Assert.That(reasons.Single()).IsEqualTo(InboxReceiveDiscard.RETURNED_OWN_EVENT);
    }

    /// <summary>#3375: this consumer too learns the name another service gave an event, and keeps it before the event is stored.</summary>
    [Test]
    public async Task AnEventAnotherServiceRenamed_IsStoredLive_AndItsNameIsKeptAsync() {
      MessageContracts.Registered.RegisterKey(typeof(OwnedNoteEvent), "notes/owned");
      var name = $"Shop.Notes.Renamed{Guid.CreateVersion7():N}, Shop.Contracts";
      var envelope = _envelope(OTHER_SERVICE, _otherServiceId);
      envelope.Contract = new MessageContractStamp { Key = "notes/owned", Version = 1 };
      var coordinator = new IdentifiedCoordinator { LocalServiceId = _thisServiceId };

      var reasons = await _deliverAsync(EnvelopeTypeNameHelper.Format(name), envelope, owns: false, coordinator);

      await Assert.That(reasons.Single()).IsNull();
      await Assert.That(coordinator.Kept).IsEquivalentTo([new LearnedMessageName(name, "notes/owned", TypeNameFormatter.Format(typeof(OwnedNoteEvent)))]);
    }

    /// <summary>Under the name of one message and with the key of another, it is neither's to handle: the transport keeps it.</summary>
    [Test]
    public async Task AnEventUnderAnotherMessagesName_IsNotStoredAsync() {
      MessageContracts.Registered.RegisterKey(typeof(SwappedNoteEvent), "notes/swapped");
      JsonContextRegistry.RegisterTypeName(TypeNameFormatter.Format(typeof(OwnedNoteEvent)), typeof(OwnedNoteEvent), JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
      var envelope = _envelope(OTHER_SERVICE, _otherServiceId);
      envelope.Contract = new MessageContractStamp { Key = "notes/swapped", Version = 1 };

      await Assert.That(async () => await _deliverAsync(_ownedEventWire, envelope, owns: false))
        .Throws<InvalidOperationException>().WithMessageContaining("notes/swapped");
    }

    private sealed record SwappedNoteEvent;

    [Test]
    public async Task AScheduledOwnEvent_DeliveredBackToBeHandledHere_IsStoredLiveAsync() {
      var reasons = await _deliverAsync(_ownedEventWire, _envelope(THIS_SERVICE, _thisServiceId, localDeferred: true));

      await Assert.That(reasons.Single()).IsNull().Because("#1401: the delivery is what runs a scheduled own event");
    }

    [Test]
    public async Task ThisServicesOwnCommand_SentBackToIt_IsStoredSettledAsASelfEchoAsync() {
      var reasons = await _deliverAsync(_ownedCommandWire, _envelope(THIS_SERVICE, _thisServiceId));

      await Assert.That(reasons.Single()).IsEqualTo(InboxReceiveDiscard.SELF_ECHO);
    }

    [Test]
    public async Task AnotherServicesCommand_OfThisServicesNamespace_IsStoredLiveAsync() {
      var reasons = await _deliverAsync(_ownedCommandWire, _envelope(OTHER_SERVICE, _otherServiceId));

      await Assert.That(reasons.Single()).IsNull().Because("another service may send this service a command of its own namespace");
    }

    [Test]
    public async Task AMessageDirectedAtAnotherService_IsStoredSettledAsAForeignTargetAsync() {
      var envelope = _envelope(OTHER_SERVICE, _otherServiceId);
      envelope.Target = OTHER_SERVICE;

      var reasons = await _deliverAsync(_ownedCommandWire, envelope);

      await Assert.That(reasons.Single()).IsEqualTo(InboxReceiveDiscard.FOREIGN_TARGET);
    }

    [Test]
    public async Task AServiceThatOwnsNoDomain_HandlesItsEvents_AndNeverAsksForItsIdAsync() {
      var coordinator = new IdentifiedCoordinator { LocalServiceId = _thisServiceId };
      var reasons = await _deliverAsync(_ownedEventWire, _envelope(THIS_SERVICE, _thisServiceId), owns: false, coordinator: coordinator);

      await Assert.That(reasons.Single()).IsNull();
      await Assert.That(coordinator.LocalServiceIdAsks).IsEqualTo(0);
    }

    [Test]
    public async Task ThisServicesId_OnceKnown_IsAskedOnce_AndWhileUnknown_IsAskedAgainAsync() {
      var known = new IdentifiedCoordinator { LocalServiceId = _thisServiceId };
      var unknown = new IdentifiedCoordinator();

      var whenKnown = await _deliverAsync(_ownedEventWire, [_envelope(OTHER_SERVICE, _otherServiceId), _envelope(OTHER_SERVICE, _otherServiceId)],
        coordinator: known);
      var whenUnknown = await _deliverAsync(_ownedEventWire, [_envelope(OTHER_SERVICE, _otherServiceId), _envelope(OTHER_SERVICE, _otherServiceId)],
        coordinator: unknown);

      await Assert.That(string.Join(",", whenKnown)).IsEqualTo($"{InboxReceiveDiscard.RETURNED_OWN_EVENT},{InboxReceiveDiscard.RETURNED_OWN_EVENT}");
      await Assert.That(known.LocalServiceIdAsks).IsEqualTo(1).Because("a service's own id never changes, so a known one is kept");
      await Assert.That(string.Join(",", whenUnknown)).IsEqualTo($"{InboxReceiveDiscard.OWNED_ECHO},{InboxReceiveDiscard.OWNED_ECHO}")
        .Because("without this service's own id an owned event is refused as the echo it may be, never as returned");
      await Assert.That(unknown.LocalServiceIdAsks).IsEqualTo(2).Because("an unknown id is asked again, never kept as known");
    }

    [Test]
    public async Task WithNoStoreToNameThisServicesId_AnOwnEventFromAnotherService_IsAnOwnedEchoAsync() {
      var reasons = await _deliverAsync(_ownedEventWire, [_envelope(OTHER_SERVICE, _otherServiceId)], withCoordinator: false);

      await Assert.That(reasons.Single()).IsEqualTo(InboxReceiveDiscard.OWNED_ECHO)
        .Because("with no store in the scope this service's id is unknown, so the event is refused as the echo it may be");
    }

    [Test]
    public async Task WithNoEventCatalog_AnOwnEventLoopback_IsJudgedByItsLastHop_AsACommandIsAsync() {
      var reasons = await _deliverAsync(_ownedEventWire, [_envelope(THIS_SERVICE, _thisServiceId)], withCatalog: false);

      await Assert.That(reasons.Single()).IsEqualTo(InboxReceiveDiscard.SELF_ECHO)
        .Because("a service whose catalog names no event cannot tell an event from a command, so the hop rule decides");
    }

    // ===== Harness =====

    private static MessageEnvelope<JsonElement> _envelope(string lastHopService, Guid sourceServiceId, bool localDeferred = false) => new() {
      MessageId = MessageId.From(TrackedGuid.New()),
      Payload = JsonElement.Parse("{\"value\":\"hi\"}"),
      Hops = [new MessageHop {
        Type = HopType.Current,
        Timestamp = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero),
        ServiceInstance = new ServiceInstanceInfo {
          ServiceName = lastHopService, InstanceId = Guid.Parse("0198f5d2-0000-7000-8000-0000000000c1"), HostName = "host", ProcessId = 1,
        },
      }],
      SourceServiceId = sourceServiceId,
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox, LocalDeferred = localDeferred },
    };

    private static Task<List<string?>> _deliverAsync(string envelopeType, MessageEnvelope<JsonElement> envelope, bool owns = true,
        IdentifiedCoordinator? coordinator = null) =>
      _deliverAsync(envelopeType, [envelope], owns, coordinator);

    /// <summary>Delivers each envelope in its own batch, in order, and returns the reason each stored row records.</summary>
    private static async Task<List<string?>> _deliverAsync(string envelopeType, IReadOnlyList<MessageEnvelope<JsonElement>> envelopes,
        bool owns = true, IdentifiedCoordinator? coordinator = null, bool withCoordinator = true, bool withCatalog = true) {
      var transport = new CapturingTransport();
      var strategy = new RecordingStrategy();
      var services = new ServiceCollection();
      services.TryAddWhizbangDefaults();
      services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider((Guid)TrackedGuid.New(), THIS_SERVICE, "host", 1));
      services.AddScoped<IWorkCoordinatorStrategy>(_ => strategy);
      if (withCoordinator) {
        services.AddScoped<IWorkCoordinator>(_ => coordinator ?? new IdentifiedCoordinator { LocalServiceId = _thisServiceId });
      }
      if (withCatalog) {
        services.AddSingleton<IEventTypeProvider>(new OneEventTypeProvider());
      }
      var routing = new RoutingOptions();
      if (owns) {
        routing.OwnDomains(typeof(OwnedNoteEvent).Namespace!);
      }
      await using var sp = services.BuildServiceProvider();

      var worker = new ServiceBusConsumerWorker(
        transport: transport,
        scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
        logger: NullLogger<ServiceBusConsumerWorker>.Instance,
        orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance),
        lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
        envelopeSerializer: new EnvelopeSerializer(),
        receptorRegistry: new PermissiveReceptorRegistryQuery(),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
        routingOptions: Options.Create(routing),
        options: new ServiceBusConsumerOptions { Subscriptions = [new TopicSubscription("test-topic", "test-sub")] });
      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      try {
        await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var envelope in envelopes) {
          await transport.BatchHandler!.Invoke([new TransportMessage(envelope, envelopeType)], cts.Token);
        }
      } finally {
        await worker.StopAsync(CancellationToken.None);
      }
      return [.. envelopes.Select(e => strategy.Queued.Single(m => m.MessageId == e.MessageId.Value).DiscardedOnReceive)];
    }

    /// <summary>The service's event catalog: the owned event.</summary>
    private sealed class OneEventTypeProvider : IEventTypeProvider {
      public IReadOnlyList<Type> GetEventTypes() => [typeof(OwnedNoteEvent)];
    }

    /// <summary>A store that names this service's own id (empty, unknown, unless set) and counts the asks.</summary>
    private sealed class IdentifiedCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
      public Guid LocalServiceId { get; init; }
      public int LocalServiceIdAsks { get; private set; }
      public List<LearnedMessageName> Kept { get; } = [];
      public Task KeepLearnedMessageNamesAsync(IReadOnlyCollection<LearnedMessageName> names, CancellationToken cancellationToken = default) {
        Kept.AddRange(names);
        return Task.CompletedTask;
      }
      public Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) {
        LocalServiceIdAsks++;
        return Task.FromResult(LocalServiceId);
      }
    }

    /// <summary>Records every inbox row the worker queues; hands back no work, so no stage runs.</summary>
    private sealed class RecordingStrategy : IWorkCoordinatorStrategy {
      public List<InboxMessage> Queued { get; } = [];
      public void QueueOutboxMessage(OutboxMessage message) { }
      public void QueueInboxMessage(InboxMessage message) {
        lock (Queued) {
          Queued.Add(message);
        }
      }
      public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
      public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
      public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
      public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
      public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) => Task.CompletedTask;
      public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default)
        => Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    }

    private sealed class CapturingTransport : ITransport {
      public Func<IReadOnlyList<TransportMessage>, CancellationToken, Task>? BatchHandler { get; private set; }
      public bool IsInitialized => true;
      public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
      public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
      public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
          TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
        BatchHandler = batchHandler;
        return Task.FromResult<ISubscription>(new NopSubscription());
      }
      public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
          ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
      public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
          CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull =>
        throw new NotSupportedException();

      private sealed class NopSubscription : ISubscription {
        public bool IsActive => true;
#pragma warning disable CS0067
        public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;
#pragma warning restore CS0067
        public Task PauseAsync() => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
        public void Dispose() { }
      }
    }
  }
}
