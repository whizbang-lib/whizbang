// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Observability;

/// <summary>An order-critical event for the predecessor wire suite; public and top-level so the Whizbang JSON generator emits its typed envelope contract.</summary>
public sealed record PredecessorWireProbeEvent([property: StreamId] Guid OrderId, string Note) : IEvent;

/// <summary>
/// An order-critical event carries its stream's previous published event on the wire (#1627): the producer's drain
/// writes its commit sequence (<c>pseq</c>) and type (<c>ptyp</c>) beside the event's own position, and every receive
/// path keeps them, so the receiver can wait for an earlier event the transport has not delivered yet. The normal flow
/// writes neither, and a wire without them (an older producer) reads as the normal flow.
/// </summary>
/// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
public class EnvelopePredecessorWireTests {
  private const string PREDECESSOR_TYPE = "Orders.OrderCreated, Orders.Contracts";

  private static MessageEnvelope<PredecessorWireProbeEvent> _typed(long? predecessor, string? predecessorType) => new() {
    MessageId = MessageId.New(),
    Payload = new PredecessorWireProbeEvent(Guid.Parse("0b6e3c1d-2f4a-4e5b-8c7d-6a5b4c3d2e1f"), "shipped"),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    SourceServiceId = Guid.Parse("8a1f6f7e-4a52-4c0e-9d5b-2f0d3c1b9a11"),
    SourceCommitSequence = 12,
    PredecessorCommitSequence = predecessor,
    PredecessorType = predecessorType,
  };

  /// <summary>The wire as the drain writes it: the storage form, serialized through the attribute-honoring shape.</summary>
  private static (string Json, string EnvelopeType) _wire(JsonSerializerOptions options, long? predecessor, string? predecessorType) {
    var serialized = new EnvelopeSerializer(options).SerializeEnvelope(_typed(predecessor, predecessorType));
    var json = JsonSerializer.Serialize((MessageEnvelope<JsonElement>)serialized.JsonEnvelope,
      options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)));
    return (json, serialized.EnvelopeType);
  }

  [Test]
  public async Task TheWire_CarriesThePredecessor_ThroughTheStorageFormAndTheTypedReceiveAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, envelopeType) = _wire(options, 11, PREDECESSOR_TYPE);

    await Assert.That(JsonNode.Parse(json)!["pseq"]!.GetValue<long>()).IsEqualTo(11L);
    await Assert.That(JsonNode.Parse(json)!["ptyp"]!.GetValue<string>()).IsEqualTo(PREDECESSOR_TYPE);

    var typeInfo = JsonContextRegistry.GetTypeInfoByName(envelopeType, options)
      ?? throw new InvalidOperationException($"No typed contract for {envelopeType}");
    var typed = (MessageEnvelope<PredecessorWireProbeEvent>)JsonSerializer.Deserialize(json, typeInfo)!;
    await Assert.That(typed.PredecessorCommitSequence).IsEqualTo(11L)
      .Because("a transport receives through the generated typed contract; dropping the field there loses the wait");
    await Assert.That(typed.PredecessorType).IsEqualTo(PREDECESSOR_TYPE);

    var stored = new EnvelopeSerializer(options).SerializeEnvelope(typed).JsonEnvelope;
    await Assert.That(stored.PredecessorCommitSequence).IsEqualTo(11L)
      .Because("the consumer converts a typed receive to the storage form the inbox row is built from");
    await Assert.That(stored.PredecessorType).IsEqualTo(PREDECESSOR_TYPE);

    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;
    await Assert.That(asReceived.PredecessorCommitSequence).IsEqualTo(11L);
    await Assert.That(asReceived.PredecessorType).IsEqualTo(PREDECESSOR_TYPE);
  }

  [Test]
  public async Task TheNormalFlow_PutsNothingNewOnTheWire_InEitherShapeAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, _) = _wire(options, null, null);
    var typedJson = JsonSerializer.Serialize(_typed(null, null), options.GetTypeInfo(typeof(MessageEnvelope<PredecessorWireProbeEvent>)));

    foreach (var wire in new[] { json, typedJson }) {
      var node = JsonNode.Parse(wire)!.AsObject();
      await Assert.That(node.ContainsKey("pseq")).IsFalse()
        .Because("an event of the normal flow carries nothing new on the wire");
      await Assert.That(node.ContainsKey("ptyp")).IsFalse();
    }
  }

  [Test]
  public async Task TheTypedContract_RoundTripsThePredecessorAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = options.GetTypeInfo(typeof(MessageEnvelope<PredecessorWireProbeEvent>));

    var json = JsonSerializer.Serialize(_typed(4, PREDECESSOR_TYPE), typeInfo);
    var back = (MessageEnvelope<PredecessorWireProbeEvent>)JsonSerializer.Deserialize(json, typeInfo)!;

    await Assert.That(back.PredecessorCommitSequence).IsEqualTo(4L);
    await Assert.That(back.PredecessorType).IsEqualTo(PREDECESSOR_TYPE);
    await Assert.That(back.SourceCommitSequence).IsEqualTo(12L);
  }

  [Test]
  public async Task AnOlderProducer_WithoutThePredecessor_IsReceivedAsTheNormalFlowAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, envelopeType) = _wire(options, 11, PREDECESSOR_TYPE);
    var node = JsonNode.Parse(json)!.AsObject();
    node.Remove("pseq");
    node.Remove("ptyp");
    var older = node.ToJsonString();

    var typed = (MessageEnvelope<PredecessorWireProbeEvent>)JsonSerializer.Deserialize(older,
      JsonContextRegistry.GetTypeInfoByName(envelopeType, options)!)!;
    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(older, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;

    await Assert.That(typed.PredecessorCommitSequence).IsNull();
    await Assert.That(typed.PredecessorType).IsNull();
    await Assert.That(asReceived.PredecessorCommitSequence).IsNull();
    await Assert.That(asReceived.PredecessorType).IsNull();
    await Assert.That(asReceived.SourceCommitSequence).IsEqualTo(12L);
  }

  [Test]
  public async Task AnEnvelopeThatIsNotAMessageEnvelope_NamesNoPredecessorAsync() {
    IMessageEnvelope other = new BareEnvelope();

    await Assert.That(other.PredecessorCommitSequence).IsNull();
    await Assert.That(other.PredecessorType).IsNull();
  }

  private sealed class BareEnvelope : IMessageEnvelope {
    public int Version => 1;
    public MessageId MessageId { get; } = MessageId.New();
    public object Payload => new();
    public List<MessageHop> Hops { get; } = [];
    public MessageDispatchContext DispatchContext { get; } = new() { Mode = DispatchModes.Local, Source = MessageSource.Local };
    public void AddHop(MessageHop hop) => Hops.Add(hop);
    public DateTimeOffset GetMessageTimestamp() => DateTimeOffset.UnixEpoch;
    public CorrelationId? GetCorrelationId() => null;
    public MessageId? GetCausationId() => null;
    public JsonElement? GetMetadata(string key) => null;
#pragma warning disable CS0618 // Required by the interface; the obsolete surface still must compile.
    public SecurityContext? GetCurrentSecurityContext() => null;
#pragma warning restore CS0618
    public ScopeContext? GetCurrentScope() => null;
  }
}
