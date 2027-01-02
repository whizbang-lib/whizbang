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
using Whizbang.Core.Resilience;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Tests.Workers.StoreFirstOwned;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers.StoreFirstOwned {
  /// <summary>An event in a namespace the receiving service owns.</summary>
  internal sealed class OwnedShipmentEvent : IEvent;

  /// <summary>A command in a namespace the receiving service owns.</summary>
  internal sealed class OwnedShipCommand : ICommand;

  /// <summary>An event the receiving service's catalog learns of after its first batch.</summary>
  internal sealed class LateCatalogEvent : IEvent;
}

namespace Whizbang.Core.Tests.Workers {
  /// <summary>
  /// The transport consumer stores every message it receives before any skip decision, and the decision is recorded
  /// with the row (#1720).
  /// </summary>
  /// <remarks>
  /// A message with no local consumer, one directed at another service, an echo of this service's own event or
  /// command, and an event the known-event filter rejected were each skipped before <c>store_inbox_messages</c>: no
  /// row, a Debug log at most, and a count under <c>messages_deduplicated</c>, which they are not. Each is now stored,
  /// marked with why it was skipped, so the skip is durable and inspectable, and counted under a name that says so.
  /// </remarks>
  /// <code-under-test>src/Whizbang.Core/Workers/TransportConsumerWorker.cs</code-under-test>
  [NotInParallel("WhizbangBackgroundServiceTests")]
  public class TransportConsumerWorkerStoresBeforeSkippingTests {
    private const string THIS_SERVICE = "ShippingService";
    private const string OTHER_SERVICE = "BillingService";

    [Test]
    public async Task AMessageNoLocalConsumerTakes_IsStoredAsync() {
      var harness = new Harness(hasAnyConsumer: false);
      var envelope = _envelope(lastHopService: OTHER_SERVICE);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.StoredIds).Contains(envelope.MessageId.Value)
        .Because("the skip is decided after the message is stored, where it is durable and inspectable");
      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.NO_LOCAL_CONSUMER)
        .Because("the row records why it was not processed, so the store writes it settled");
    }

    [Test]
    public async Task AMessageDirectedAtAnotherService_IsStoredAsync() {
      var harness = new Harness(hasAnyConsumer: true);
      var envelope = _envelope(lastHopService: OTHER_SERVICE);
      envelope.Target = OTHER_SERVICE;

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.StoredIds).Contains(envelope.MessageId.Value);
      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.FOREIGN_TARGET)
        .Because("the row records why it was not processed, so the store writes it settled");
    }

    [Test]
    public async Task AnEchoOfThisServicesOwnEvent_IsHeldNotDroppedAsync() {
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)]);
      // Delivered from another instance's hop: an owned event is an echo whoever sent it. The echo check matches the
      // event's own type name.
      var envelope = _envelope(lastHopService: OTHER_SERVICE);

      await harness.DeliverAsync(envelope, typeof(OwnedShipmentEvent).FullName + ", " + typeof(OwnedShipmentEvent).Assembly.GetName().Name);

      // The echo check matches the bare type name, from which no inbox row can be built, so the message goes to
      // dead-letter custody with its body: held, never processed and never dropped.
      await Assert.That(harness.Coordinator.DeadLetterImports.Select(i => i.MessageId)).Contains(envelope.MessageId.Value);
      await Assert.That(harness.StoredIds).DoesNotContain(envelope.MessageId.Value);
    }

    [Test]
    public async Task AnEchoOfThisServicesOwnCommand_IsStoredAsync() {
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(LateCatalogEvent)]);
      var envelope = _envelope(lastHopService: THIS_SERVICE);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipCommand>());

      await Assert.That(harness.StoredIds).Contains(envelope.MessageId.Value);
      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.SELF_ECHO)
        .Because("the row records why it was not processed, so the store writes it settled");
    }

    [Test]
    public async Task AnEventTheKnownEventFilterRejects_IsStoredAsync() {
      // The catalog the filter was built from names one event; by the time the row is classified it names this one too.
      var harness = new Harness(hasAnyConsumer: true, catalog: [typeof(OwnedShipmentEvent)], catalogGrowsWith: typeof(LateCatalogEvent));
      var envelope = _envelope(lastHopService: OTHER_SERVICE);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<LateCatalogEvent>());

      await Assert.That(harness.StoredIds).Contains(envelope.MessageId.Value);
      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.UNKNOWN_EVENT_TYPE)
        .Because("the row records why it was not processed, so the store writes it settled");
    }

    [Test]
    public async Task AnUnconsumedEventTheKnownEventFilterAlsoRejects_KeepsItsFirstReasonAsync() {
      var harness = new Harness(hasAnyConsumer: false, catalog: [typeof(OwnedShipmentEvent)], catalogGrowsWith: typeof(LateCatalogEvent));
      var envelope = _envelope(lastHopService: OTHER_SERVICE);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<LateCatalogEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.NO_LOCAL_CONSUMER)
        .Because("a row records the first reason it was skipped for");
    }

    [Test]
    public async Task AMessageThisServiceProcesses_IsStoredWithNoReasonAsync() {
      var harness = new Harness(hasAnyConsumer: true);
      var envelope = _envelope(lastHopService: OTHER_SERVICE);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsNull()
        .Because("only a skipped message is stored settled");
    }

    [Test]
    public async Task ASkip_IsCountedUnderItsReason_NotAsADuplicateAsync() {
      using var meterFactory = new TestMeterFactory();
      var metrics = new TransportMetrics(new WhizbangMetrics(meterFactory));
      using var meter = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
      var harness = new Harness(hasAnyConsumer: false, metrics: metrics);

      await harness.DeliverAsync(_envelope(lastHopService: OTHER_SERVICE), _envelopeTypeOf<OwnedShipmentEvent>());

      var discarded = meter.GetByName("whizbang.transport.inbox.messages_discarded").Where(m => m.Value > 0).ToList();
      await Assert.That(discarded.Sum(m => m.Value)).IsEqualTo(1d);
      await Assert.That(discarded.Single().Tags["reason"]).IsEqualTo(InboxReceiveDiscard.NO_LOCAL_CONSUMER);
      await Assert.That(meter.GetByName("whizbang.transport.inbox.messages_deduplicated").Where(m => m.Value > 0)).IsEmpty()
        .Because("a skip is not a duplicate");
    }

    // ===== Absorbed namespaces (#1776) =====

    [Test]
    public async Task AnUnconsumedEventInAnAbsorbedNamespace_IsStoredLive_SoTheEventStoreCapturesItAsync() {
      // An absorbed namespace is persisted locally whether or not anything here consumes it yet, so a perspective
      // added later can rebuild from it. Stored settled as having no local consumer, the claim never copies it into
      // the event store and the event is lost to that rebuild.
      var harness = new Harness(hasAnyConsumer: false, catalog: [typeof(OwnedShipmentEvent)],
        absorb: [typeof(OwnedShipmentEvent).Namespace!]);
      var envelope = _envelope(lastHopService: OTHER_SERVICE);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsNull()
        .Because("an absorbed event is kept even with no local consumer, so the row is stored live for the claim to copy");
      await Assert.That(harness.Coordinator.StoredMessages.Single(m => m.MessageId == envelope.MessageId.Value).IsEvent).IsTrue()
        .Because("only an event row is copied into the event store");
    }

    [Test]
    public async Task AnUnconsumedEventOutsideTheAbsorbedNamespaces_IsStillStoredSettledAsync() {
      var harness = new Harness(hasAnyConsumer: false, catalog: [typeof(OwnedShipmentEvent)],
        absorb: ["Some.Other.Contracts"]);
      var envelope = _envelope(lastHopService: OTHER_SERVICE);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.NO_LOCAL_CONSUMER)
        .Because("absorbing is namespace-scoped; an unconsumed event elsewhere is still skipped on receive");
    }

    [Test]
    public async Task AnAbsorbedEventWithALocalConsumer_IsStoredLiveAsBeforeAsync() {
      var harness = new Harness(hasAnyConsumer: true, catalog: [typeof(OwnedShipmentEvent)],
        absorb: [typeof(OwnedShipmentEvent).Namespace!]);
      var envelope = _envelope(lastHopService: OTHER_SERVICE);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsNull()
        .Because("a consumed event is processed whether or not its namespace is absorbed");
    }

    // ===== This service's own event, delivered back by another service (#3246) =====

    private static readonly Guid _thisServiceId = Guid.Parse("0a000000-0000-7000-8000-0000000000aa");
    private static readonly Guid _otherServiceId = Guid.Parse("0b000000-0000-7000-8000-0000000000bb");

    /// <summary>
    /// An event of a namespace this service owns, on the wire as every event is (the envelope type wraps the payload's),
    /// attributed to another service: this service's own event, which that service only received and sent back. Before
    /// #3246 the owned-event echo check compared the envelope type with the event types this service knows, which name
    /// the payload, so it never matched a real delivery and the event was stored live under the sender's name.
    /// </summary>
    [Test]
    public async Task AnOwnEventAttributedToAnotherService_IsStoredSettled_AsReturned_AndLoggedNamingTheSenderAsync() {
      using var meterFactory = new TestMeterFactory();
      var metrics = new TransportMetrics(new WhizbangMetrics(meterFactory));
      using var meter = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
      var logger = new Microsoft.Extensions.Logging.Testing.FakeLogger<TransportConsumerWorker>();
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)], metrics: metrics,
        localServiceId: _thisServiceId, logger: logger);
      var envelope = _envelope(lastHopService: OTHER_SERVICE, sourceServiceId: _otherServiceId);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.RETURNED_OWN_EVENT)
        .Because("this service's own event under another service's name is refused: stored settled, never copied or handled");
      await Assert.That(meter.GetByName("whizbang.transport.inbox.messages_discarded").Single(m => m.Value > 0).Tags["reason"])
        .IsEqualTo(InboxReceiveDiscard.RETURNED_OWN_EVENT);
      var refusal = logger.Collector.GetSnapshot().Single(r => r.Level == Microsoft.Extensions.Logging.LogLevel.Warning
        && r.Message.Contains("this service's own event", StringComparison.Ordinal));
      await Assert.That(refusal.Message).Contains(_otherServiceId.ToString(), StringComparison.Ordinal).Because("it says from whom");
      await Assert.That(refusal.Message).Contains(OTHER_SERVICE, StringComparison.Ordinal);
      await Assert.That(refusal.Message).Contains(envelope.MessageId.Value.ToString(), StringComparison.Ordinal)
        .Because("and what was refused");
      await Assert.That(refusal.Message).Contains(nameof(OwnedShipmentEvent), StringComparison.Ordinal);
    }

    [Test]
    public async Task AnOwnEventAttributedToAnotherService_WithNoHops_IsRefused_NamingTheOriginAloneAsync() {
      var logger = new Microsoft.Extensions.Logging.Testing.FakeLogger<TransportConsumerWorker>();
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)],
        localServiceId: _thisServiceId, logger: logger);
      var envelope = _envelope(lastHopService: OTHER_SERVICE, sourceServiceId: _otherServiceId);
      envelope.Hops.Clear();

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.RETURNED_OWN_EVENT);
      var refusal = logger.Collector.GetSnapshot().Single(r => r.Level == Microsoft.Extensions.Logging.LogLevel.Warning
        && r.Message.Contains("this service's own event", StringComparison.Ordinal));
      await Assert.That(refusal.Message).Contains(_otherServiceId.ToString(), StringComparison.Ordinal)
        .Because("with no hop to name the sender, the origin the event is attributed to still says from whom");
    }

    [Test]
    public async Task ThisServicesId_OnceKnown_IsAskedOnce_ForEveryReturnedEventAsync() {
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)],
        localServiceId: _thisServiceId);
      var first = _envelope(lastHopService: OTHER_SERVICE, sourceServiceId: _otherServiceId);
      var second = _envelope(lastHopService: OTHER_SERVICE, sourceServiceId: _otherServiceId);

      await harness.DeliverBatchAsync((first, _envelopeTypeOf<OwnedShipmentEvent>()), (second, _envelopeTypeOf<OwnedShipmentEvent>()));

      await Assert.That(harness.ReasonFor(first.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.RETURNED_OWN_EVENT);
      await Assert.That(harness.ReasonFor(second.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.RETURNED_OWN_EVENT);
      await Assert.That(harness.Coordinator.LocalServiceIdAsks).IsEqualTo(1)
        .Because("a service's own id never changes, so a known one is kept");
    }

    [Test]
    public async Task AnOwnEventAttributedToThisService_IsNotRefusedAsReturnedAsync() {
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)],
        localServiceId: _thisServiceId);
      var envelope = _envelope(lastHopService: OTHER_SERVICE, sourceServiceId: _thisServiceId);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsNotEqualTo(InboxReceiveDiscard.RETURNED_OWN_EVENT)
        .Because("a loopback names this service as its origin; the receive chain files it in this service's own lane");
    }

    [Test]
    public async Task AnOwnEventFromAnotherService_WhenThisServicesIdIsUnknown_IsNotRefusedAsReturnedAsync() {
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)]);
      var envelope = _envelope(lastHopService: OTHER_SERVICE, sourceServiceId: _otherServiceId);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.OWNED_ECHO)
        .Because("without this service's own id a loopback cannot be told from another service's delivery, so it is refused "
          + "as the echo it may be (#3295), never as returned");
      await Assert.That(harness.Coordinator.LocalServiceIdAsks).IsEqualTo(1)
        .Because("an unknown id is asked again, never kept as known");
    }

    // ===== This service's own event, looped back to it on the wire (#3295) =====

    /// <summary>
    /// #3295: a loopback of this service's own event, as the transport delivers it: the envelope type wraps the payload's,
    /// and the envelope names this service as its source. Only this service writes the events it owns, so it already
    /// stored and handled this one; the copy is an echo, stored settled and never claimed, copied or handled again. The
    /// echo check compared the envelope type with the event types this service knows, which name the payload, so it
    /// matched only a bare type name and the loopback was stored live.
    /// </summary>
    [Test]
    public async Task ALoopbackOfThisServicesOwnEvent_AsTheWireNamesIt_IsStoredSettledAsAnOwnedEchoAsync() {
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)],
        localServiceId: _thisServiceId);
      var envelope = _envelope(lastHopService: THIS_SERVICE, sourceServiceId: _thisServiceId);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.OWNED_ECHO);
    }

    /// <summary>
    /// An instance not yet released since the event was renamed sends it under its former name. It is still this service's
    /// own event: read as an unknown one, it was handled and stored as the other service's.
    /// </summary>
    [Test]
    public async Task ThisServicesOwnEvent_UnderItsFormerName_AttributedToAnotherService_IsStoredSettledAsReturnedAsync() {
      var former = TypeNameFormatter.Format(typeof(OwnedShipmentEvent)).Replace("OwnedShipmentEvent", "FormerlyNamedShipmentEvent", StringComparison.Ordinal);
      JsonContextRegistry.RegisterTypeName(former, typeof(OwnedShipmentEvent), JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)],
        localServiceId: _thisServiceId);
      var envelope = _envelope(lastHopService: OTHER_SERVICE, sourceServiceId: _otherServiceId);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>()
        .Replace("OwnedShipmentEvent", "FormerlyNamedShipmentEvent", StringComparison.Ordinal));

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.RETURNED_OWN_EVENT);
    }

    /// <summary>
    /// #3374: this service has no type of its own for the event, only a local one that represents it. The known-event check
    /// stored it settled as unknown, so what handles the local type never ran.
    /// </summary>
    [Test]
    public async Task AnEventALocalTypeRepresents_IsStoredLiveAsAnEventAsync() {
      MessageRepresentations.Registered.Register(new("Elsewhere.Receive.OrderShipped", 0, typeof(OwnedShipmentEvent), [], []));
      var harness = new Harness(hasAnyConsumer: true, catalog: [typeof(OwnedShipmentEvent)]);
      var envelope = _envelope(lastHopService: OTHER_SERVICE);

      await harness.DeliverAsync(envelope, EnvelopeTypeNameHelper.Format("Elsewhere.Receive.OrderShipped, Elsewhere.Contracts"));

      var stored = harness.Coordinator.StoredMessages.Single(m => m.MessageId == envelope.MessageId.Value);
      await Assert.That(stored.DiscardedOnReceive).IsNull().Because("the type that represents it is one this service knows");
      await Assert.That(stored.IsEvent).IsTrue().Because("only an event row is copied into the event store");
      await Assert.That(stored.MessageType).IsEqualTo("Elsewhere.Receive.OrderShipped, Elsewhere.Contracts")
        .Because("what is stored is what the sender sent");
    }

    /// <summary>
    /// #3375: a service deployed first renamed the event. Its name means nothing here, and its key does. What is stored is the
    /// sender's name, kept before the first message under it: the store then queues the event for what applies it.
    /// </summary>
    [Test]
    public async Task AnEventAnotherServiceRenamed_IsStoredLive_AndItsNameIsKeptFirstAsync() {
      var name = $"Shop.Shipments.Renamed{Guid.CreateVersion7():N}, Shop.Contracts";
      var harness = new Harness(hasAnyConsumer: true, catalog: [typeof(OwnedShipmentEvent)]);
      MessageContracts.Registered.RegisterKey(typeof(OwnedShipmentEvent), OWNED_MESSAGE);
      var (first, second) = (_envelope(lastHopService: OTHER_SERVICE), _envelope(lastHopService: OTHER_SERVICE));
      first.Contract = second.Contract = new MessageContractStamp { Key = OWNED_MESSAGE, Version = 1 };

      await harness.DeliverBatchAsync((first, EnvelopeTypeNameHelper.Format(name)), (second, EnvelopeTypeNameHelper.Format(name)));

      await Assert.That(harness.Coordinator.StoredMessages.Count).IsEqualTo(2);
      foreach (var stored in harness.Coordinator.StoredMessages) {
        await Assert.That(stored.DiscardedOnReceive).IsNull();
        await Assert.That(stored.IsEvent).IsTrue().Because("only an event row is copied into the event store");
        await Assert.That(stored.MessageType).IsEqualTo(name).Because("what is stored is what the sender sent");
      }
      await Assert.That(harness.Coordinator.Kept)
        .IsEquivalentTo([(new LearnedMessageName(name, OWNED_MESSAGE, TypeNameFormatter.Format(typeof(OwnedShipmentEvent))), 0)])
        .Because("once, and before any row of it");
    }

    [Test]
    public async Task AnEventUnderANameAndKeyNobodyHereHas_IsStoredSettledAsBeforeAsync() {
      var harness = new Harness(hasAnyConsumer: true, catalog: [typeof(OwnedShipmentEvent)]);
      var envelope = _envelope(lastHopService: OTHER_SERVICE);
      envelope.Contract = new MessageContractStamp { Key = "shipments/unheard-of", Version = 1 };
      var known = _envelope(lastHopService: OTHER_SERVICE);

      await harness.DeliverBatchAsync((envelope, EnvelopeTypeNameHelper.Format("Shop.Shipments.Unheard, Shop.Contracts")), (known, _envelopeTypeOf<OwnedShipmentEvent>()));

      await Assert.That(harness.ReasonFor(known.MessageId.Value)).IsNull();
      await Assert.That(harness.Coordinator.Kept).IsEmpty();
    }

    /// <summary>
    /// Two messages swapped names in the sender's build. Stored under its name, this one would be applied as the other, so it
    /// goes to the dead letters, whole and with the reason, and the rest of the batch is stored.
    /// </summary>
    [Test]
    public async Task AnEventUnderAnotherMessagesName_IsNotStored_AndIsGivenCustodyAsync() {
      MessageContracts.Registered.RegisterKey(typeof(SwappedShipmentEvent), "shipments/swapped");
      JsonContextRegistry.RegisterTypeName(TypeNameFormatter.Format(typeof(OwnedShipmentEvent)), typeof(OwnedShipmentEvent),
        JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
      var harness = new Harness(hasAnyConsumer: true, catalog: [typeof(OwnedShipmentEvent)]);
      var (swapped, sound) = (_envelope(lastHopService: OTHER_SERVICE), _envelope(lastHopService: OTHER_SERVICE));
      swapped.Contract = new MessageContractStamp { Key = "shipments/swapped", Version = 1 };

      await harness.DeliverBatchAsync((swapped, _envelopeTypeOf<OwnedShipmentEvent>()), (sound, _envelopeTypeOf<OwnedShipmentEvent>()));

      await Assert.That(harness.StoredIds).IsEquivalentTo([sound.MessageId.Value]);
      var custody = harness.Coordinator.DeadLetterImports.Single();
      await Assert.That(custody.MessageId).IsEqualTo(swapped.MessageId.Value);
      await Assert.That(custody.BrokerReason).IsEqualTo(nameof(MessageFailureReason.WrittenByALaterVersion));
      await Assert.That(custody.BrokerDescription).Contains("shipments/swapped").And.Contains(nameof(OwnedShipmentEvent));
      await Assert.That(custody.EnvelopeJson).Contains(swapped.MessageId.Value.ToString());
    }

    /// <summary>A message refused for its name is a failed inbox message to an operator, counted once under its type.</summary>
    [Test]
    public async Task AnEventUnderAnotherMessagesName_IsCountedAsAFailedInboxMessage_AndTheStoredOneIsNotAsync() {
      MessageContracts.Registered.RegisterKey(typeof(SwappedShipmentEvent), "shipments/swapped");
      JsonContextRegistry.RegisterTypeName(TypeNameFormatter.Format(typeof(OwnedShipmentEvent)), typeof(OwnedShipmentEvent),
        JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
      using var meterFactory = new TestMeterFactory();
      var metrics = new TransportMetrics(new WhizbangMetrics(meterFactory));
      using var meter = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
      var harness = new Harness(hasAnyConsumer: true, catalog: [typeof(OwnedShipmentEvent)], metrics: metrics);
      var (swapped, sound) = (_envelope(lastHopService: OTHER_SERVICE), _envelope(lastHopService: OTHER_SERVICE));
      swapped.Contract = new MessageContractStamp { Key = "shipments/swapped", Version = 1 };

      await harness.DeliverBatchAsync((swapped, _envelopeTypeOf<OwnedShipmentEvent>()), (sound, _envelopeTypeOf<OwnedShipmentEvent>()));

      await Assert.That(harness.Coordinator.DeadLetterImports.Single().MessageId).IsEqualTo(swapped.MessageId.Value);
      var failed = meter.GetByName("whizbang.transport.inbox.messages_failed").Where(m => m.Value > 0).ToList();
      await Assert.That(failed.Sum(m => m.Value)).IsEqualTo(1d).Because("the message stored beside it did not fail");
      await Assert.That(failed.Single().Tags["message_type"]).IsEqualTo(nameof(OwnedShipmentEvent));
    }

    private const string OWNED_MESSAGE = "shipments/owned";
    private sealed record SwappedShipmentEvent;

    /// <summary>
    /// #3374: a service that has no type for an event didn't write it, even in a namespace it owns (one it took over from a
    /// service still sending). Read as its own echo, it would never be handled.
    /// </summary>
    [Test]
    public async Task ARepresentedEventInAnOwnedNamespace_IsNeverTakenForThisServicesOwnAsync() {
      var name = typeof(OwnedShipmentEvent).Namespace + ".SentByItsFormerOwner";
      MessageRepresentations.Registered.Register(new(name, 0, typeof(OwnedShipmentEvent), [], []));
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)],
        localServiceId: _thisServiceId);
      var envelope = _envelope(lastHopService: OTHER_SERVICE, sourceServiceId: _otherServiceId);

      await harness.DeliverAsync(envelope, EnvelopeTypeNameHelper.Format(name + ", Elsewhere.Contracts"));

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsNull();
    }

    [Test]
    public async Task ALoopbackFromAProducerThatNamesNoSource_IsAnOwnedEchoTooAsync() {
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)],
        localServiceId: _thisServiceId);
      var envelope = _envelope(lastHopService: THIS_SERVICE);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsEqualTo(InboxReceiveDiscard.OWNED_ECHO)
        .Because("an owned event is this service's whoever the envelope names, and never received to be handled here");
    }

    /// <summary>#1401 on the wire: a scheduled own event comes back to be handled here at its time, and is stored live.</summary>
    [Test]
    public async Task AScheduledOwnEvent_DeliveredBackToBeHandledHere_IsStoredLiveAsync() {
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)],
        localServiceId: _thisServiceId);
      var envelope = _envelope(lastHopService: THIS_SERVICE, sourceServiceId: _thisServiceId, localDeferred: true);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsNull()
        .Because("the publish deferred its local run to the delivery, so the delivery is what runs it (#1401)");
    }

    [Test]
    public async Task AnOwnCommandFromAnotherService_IsNotRefusedAsReturnedAsync() {
      var harness = new Harness(hasAnyConsumer: true, ownsNamespace: true, catalog: [typeof(OwnedShipmentEvent)],
        localServiceId: _thisServiceId);
      var envelope = _envelope(lastHopService: OTHER_SERVICE, sourceServiceId: _otherServiceId);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipCommand>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsNull()
        .Because("another service may send this service a command of its own namespace; only events are its alone to write");
    }

    [Test]
    public async Task AServiceThatOwnsNoDomain_NeverAsksForItsIdAsync() {
      var harness = new Harness(hasAnyConsumer: true, catalog: [typeof(OwnedShipmentEvent)], localServiceId: _thisServiceId);
      var envelope = _envelope(lastHopService: OTHER_SERVICE, sourceServiceId: _otherServiceId);

      await harness.DeliverAsync(envelope, _envelopeTypeOf<OwnedShipmentEvent>());

      await Assert.That(harness.ReasonFor(envelope.MessageId.Value)).IsNull();
      await Assert.That(harness.Coordinator.LocalServiceIdAsks).IsEqualTo(0).Because("the ordinary path pays nothing");
    }

    // ===== Helpers =====

    private static string _envelopeTypeOf<T>() =>
      EnvelopeTypeNameHelper.Format(typeof(T).FullName + ", " + typeof(T).Assembly.GetName().Name);

    private static MessageEnvelope<JsonElement> _envelope(string lastHopService, Guid sourceServiceId = default, bool localDeferred = false) => new() {
      MessageId = MessageId.From(TrackedGuid.New()),
      SourceServiceId = sourceServiceId,
      Payload = JsonElement.Parse("{}"),
      Hops = [new MessageHop {
        Type = HopType.Current,
        Timestamp = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero),
        ServiceInstance = new ServiceInstanceInfo {
          ServiceName = lastHopService, InstanceId = Guid.Parse("0198f5d2-0000-7000-8000-000000000001"), HostName = "host", ProcessId = 1,
        },
      }],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox, LocalDeferred = localDeferred },
    };

    /// <summary>A consumer worker over a transport that hands it one batch, and a coordinator that records each row it stores.</summary>
    /// <param name="absorb">When set, the host's routing absorbs these namespaces and the shared discard policy is registered
    /// over them, the way the worker pipeline registers it.</param>
    private sealed class Harness(bool hasAnyConsumer, bool ownsNamespace = false, Type[]? catalog = null,
        Type? catalogGrowsWith = null, TransportMetrics? metrics = null, string[]? absorb = null, Guid localServiceId = default,
        Microsoft.Extensions.Logging.ILogger<TransportConsumerWorker>? logger = null) {
      private readonly Type[] _catalog = catalog ?? [];

      public IdentifiedCoordinator Coordinator { get; } = new() { LocalServiceId = localServiceId };

      public IReadOnlyList<Guid> StoredIds => [.. Coordinator.StoredMessages.Select(m => m.MessageId)];

      public string? ReasonFor(Guid messageId) => Coordinator.StoredMessages.Single(m => m.MessageId == messageId).DiscardedOnReceive;

      public Task DeliverAsync(IMessageEnvelope envelope, string envelopeType) => DeliverBatchAsync((envelope, envelopeType));

      public async Task DeliverBatchAsync(params (IMessageEnvelope Envelope, string EnvelopeType)[] messages) {
        var transport = new HandingTransport();
        var options = new TransportConsumerOptions();
        options.Destinations.Add(new TransportDestination("shipping-topic"));
        var services = new ServiceCollection();
        services.TryAddWhizbangDefaults();
        services.AddScoped<IWorkCoordinator>(_ => Coordinator);
        services.AddSingleton<IEventTypeProvider>(new GrowingEventTypeProvider(_catalog, catalogGrowsWith));
        services.AddWhizbangMessageSecurity(opts => opts.AllowAnonymous = true);
        var routing = new RoutingOptions();
        if (ownsNamespace) {
          routing.OwnDomains(typeof(OwnedShipmentEvent).Namespace!);
        }
        if (absorb is not null) {
          routing.AbsorbNamespaces(absorb);
          services.AddSingleton<IMessageDiscardPolicy>(sp => new MessageDiscardPolicy(
            new ConsumerRegistry(hasAnyConsumer), NullLogger<MessageDiscardPolicy>.Instance,
            new System.Diagnostics.Metrics.Meter(MessageDiscardPolicy.METER_NAME), Options.Create(routing),
            new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance));
        }
        await using var provider = services.BuildServiceProvider();

        var worker = new TransportConsumerWorker(
          transport: transport,
          options: options,
          resilienceOptions: new SubscriptionResilienceOptions(),
          scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
          jsonOptions: new JsonSerializerOptions(),
          orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
          metrics: metrics,
          logger: logger ?? NullLogger<TransportConsumerWorker>.Instance,
          serviceInstanceProvider: new ServiceInstanceProvider(Guid.Parse("0198f5d2-0000-7000-8000-000000000002"), THIS_SERVICE, "host", 1),
          routingOptions: Options.Create(routing),
          workChannelWriter: new WorkChannelWriter(),
          claimWorkerOptions: Options.Create(new ClaimWorkerOptions()),
          receptorRegistry: new ConsumerRegistry(hasAnyConsumer),
          runtimeReceptorRegistry: NullReceptorRegistry.Instance,
          ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
          eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
          controlClass: Options.Create(new ControlClassOptions()));

        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        try {
          await transport.Subscribed.WaitAsync(TimeSpan.FromSeconds(10));
          await transport.HandAsync([.. messages.Select(m => new TransportMessage(m.Envelope, m.EnvelopeType))]);
        } finally {
          await cts.CancelAsync();
          await worker.StopAsync(CancellationToken.None);
        }
      }
    }

    /// <summary>#3246: a store that names this service's own id (empty, unknown, unless a test sets it) and counts the asks.</summary>
    private sealed class IdentifiedCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
      public Guid LocalServiceId { get; init; }
      public int LocalServiceIdAsks { get; private set; }

      /// <summary>#3375: each name kept, with how many rows were stored before it.</summary>
      public List<(LearnedMessageName Name, int StoredBefore)> Kept { get; } = [];

      public Task KeepLearnedMessageNamesAsync(IReadOnlyCollection<LearnedMessageName> names, CancellationToken cancellationToken = default) {
        Kept.AddRange(names.Select(name => (name, StoredMessages.Count)));
        return Task.CompletedTask;
      }

      public Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) {
        LocalServiceIdAsks++;
        return Task.FromResult(LocalServiceId);
      }
    }

    private sealed class ConsumerRegistry(bool hasAnyConsumer) : IReceptorRegistryQuery {
      public bool HasReceptors(LifecycleStage stage, string messageType) => false;
      public bool HasInboxHandler(string messageType) => hasAnyConsumer;
      public bool HasAnyConsumer(string messageType) => hasAnyConsumer;
    }

    /// <summary>The service's event catalog; when <c>growsWith</c> is set, every read after the first also names it.</summary>
    private sealed class GrowingEventTypeProvider(Type[] types, Type? growsWith) : IEventTypeProvider {
      private int _reads;
      public IReadOnlyList<Type> GetEventTypes() =>
        Interlocked.Increment(ref _reads) > 1 && growsWith is not null ? [.. types, growsWith] : types;
    }

    private sealed class HandingTransport : ITransport {
      private Func<IReadOnlyList<TransportMessage>, CancellationToken, Task>? _handler;
      private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
      public Task Subscribed => _subscribed.Task;
      public bool IsInitialized => true;
      public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe | TransportCapabilities.Reliable;
      public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
      public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
          ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
      public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
          TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
        _handler = batchHandler;
        _subscribed.TrySetResult();
        return Task.FromResult<ISubscription>(new Subscription());
      }
      public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
          CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull =>
        throw new NotSupportedException();
      public Task HandAsync(IReadOnlyList<TransportMessage> batch) => _handler!(batch, CancellationToken.None);

      private sealed class Subscription : ISubscription {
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
