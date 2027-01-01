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
using Whizbang.Core.Offloads;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Observability;

/// <summary>An event for the derivation-fingerprint wire suite; public and top-level so the Whizbang JSON generator emits its typed envelope contract.</summary>
public sealed record DerivationFingerprintWireProbeEvent([property: StreamId] Guid OrderId, string Note) : IEvent;

/// <summary>
/// #2832: a message whose id was derived carries the fingerprint of the derivation's inputs (wire <c>dfp</c>) through
/// every shape a producer writes and a receiver reads, so the store that finds its id already written can tell a retry
/// from a collision. A minted id carries none, and a wire without it (an older producer) reads as none.
/// </summary>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
public class EnvelopeDerivationFingerprintWireTests {
  private static MessageEnvelope<DerivationFingerprintWireProbeEvent> _typed(int? fingerprint,
      DerivationFingerprintWireProbeEvent? payload = null) => new() {
        MessageId = MessageId.New(),
        Payload = payload ?? new DerivationFingerprintWireProbeEvent(Guid.Parse("0b6e3c1d-2f4a-4e5b-8c7d-6a5b4c3d2e1f"), "shipped"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
        DerivationFingerprint = fingerprint,
      };

  private static (string Json, string EnvelopeType) _wire(JsonSerializerOptions options, MessageEnvelope<DerivationFingerprintWireProbeEvent> typed) {
    var serialized = new EnvelopeSerializer(options).SerializeEnvelope(typed);
    var json = JsonSerializer.Serialize(serialized.JsonEnvelope, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)));
    return (json, serialized.EnvelopeType);
  }

  [Test]
  public async Task ADerivedMessage_CarriesItsFingerprint_ThroughEveryShapeAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, envelopeType) = _wire(options, _typed(-123456789));

    await Assert.That(JsonNode.Parse(json)!["dfp"]!.GetValue<int>()).IsEqualTo(-123456789);

    var typeInfo = JsonContextRegistry.GetTypeInfoByName(envelopeType, options)
      ?? throw new InvalidOperationException($"No typed contract for {envelopeType}");
    var typed = (MessageEnvelope<DerivationFingerprintWireProbeEvent>)JsonSerializer.Deserialize(json, typeInfo)!;
    await Assert.That(typed.DerivationFingerprint).IsEqualTo(-123456789)
      .Because("a transport receives through the generated typed contract; dropping the field there makes every received collision silent");

    var stored = new EnvelopeSerializer(options).SerializeEnvelope(typed).JsonEnvelope;
    await Assert.That(stored.DerivationFingerprint).IsEqualTo(-123456789)
      .Because("the consumer converts a typed receive to the storage form the inbox row is built from");

    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;
    await Assert.That(asReceived.DerivationFingerprint).IsEqualTo(-123456789);
  }

  [Test]
  public async Task AMintedMessage_WritesNoFingerprintInEitherShapeAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, _) = _wire(options, _typed(null));
    var typedJson = JsonSerializer.Serialize(_typed(null), options.GetTypeInfo(typeof(MessageEnvelope<DerivationFingerprintWireProbeEvent>)));

    foreach (var wire in new[] { json, typedJson }) {
      await Assert.That(JsonNode.Parse(wire)!.AsObject().ContainsKey("dfp")).IsFalse()
        .Because("a message whose id was minted puts nothing new on the wire");
    }
  }

  [Test]
  public async Task AnOlderProducer_WithoutTheFingerprint_IsReceivedWithNoneAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, envelopeType) = _wire(options, _typed(7));
    var node = JsonNode.Parse(json)!.AsObject();
    await Assert.That(node.Remove("dfp")).IsTrue();
    var older = node.ToJsonString();

    var typed = (MessageEnvelope<DerivationFingerprintWireProbeEvent>)JsonSerializer.Deserialize(older,
      JsonContextRegistry.GetTypeInfoByName(envelopeType, options)!)!;
    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(older, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;

    await Assert.That(typed.DerivationFingerprint).IsNull();
    await Assert.That(asReceived.DerivationFingerprint).IsNull();
  }

  [Test]
  public async Task TheInterfaceTypedContract_RoundTripsTheFingerprint_AndOmitsItWhenThereIsNoneAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = JsonContextRegistry.GetPolymorphicEnvelopeTypeInfo<IEvent>(options)!;
    var payload = new DerivationFingerprintWireProbeEvent(Guid.NewGuid(), "polymorphic");

    var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(
      new MessageEnvelope<IEvent>(MessageId.New(), payload, []) { DerivationFingerprint = 11 }, typeInfo), typeInfo)!;
    var none = JsonNode.Parse(JsonSerializer.Serialize(new MessageEnvelope<IEvent>(MessageId.New(), payload, []), typeInfo))!.AsObject();

    await Assert.That(back.DerivationFingerprint).IsEqualTo(11);
    await Assert.That(none.ContainsKey("DerivationFingerprint") || none.ContainsKey("dfp")).IsFalse();
  }

  [Test]
  public async Task AReceivedEnvelopeRebuiltAroundItsPayload_KeepsTheFingerprintAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, _) = _wire(options, _typed(5));
    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;
    var payload = new DerivationFingerprintWireProbeEvent(Guid.NewGuid(), "x");

    var rebuilt = asReceived.ReconstructWithPayload(payload, null, null);
    var generic = asReceived.ReconstructWithPayload(payload);

    await Assert.That(rebuilt.DerivationFingerprint).IsEqualTo(5);
    await Assert.That(generic.DerivationFingerprint).IsEqualTo(5)
      .Because("a handler's envelope is the received one; a cascade that stores it again must keep what it derived from");
  }

  [Test]
  public async Task AnOffloadedBody_KeepsTheFingerprintOnItsClaimEnvelopeAsync() {
    var original = _typed(9);

    var claimPayload = new BodyClaimEnvelopePayload(
      new MessageBodyClaim("capture", "capture://body", 1, "sha256-capture", "application/json", DateTimeOffset.UnixEpoch),
      "application/json", "Probe, Probe");

    var claim = BodyOffloadPostSerializeHook.BuildClaimEnvelope(original, claimPayload);

    await Assert.That(claim.DerivationFingerprint).IsEqualTo(9).Because("the claim replaces the body, never the message's identity");
  }

  [Test]
  public async Task Serialize_AnEnvelopeWithoutAFingerprint_TakesTheOneItsIdWasDerivedWithAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var payload = new DerivationFingerprintWireProbeEvent(Guid.NewGuid(), "derived in a handling");
    var envelope = _typed(null, payload);
    DerivationFingerprints.Record(payload, envelope.MessageId.Value, 314);

    var stored = new EnvelopeSerializer(options).SerializeEnvelope(envelope).JsonEnvelope;

    await Assert.That(stored.DerivationFingerprint).IsEqualTo(314)
      .Because("every stored and sent envelope is made here, so no dispatch path has to remember to stamp it");
  }

  [Test]
  public async Task Serialize_AnEnvelopeThatCarriesAFingerprint_KeepsItsOwnAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var payload = new DerivationFingerprintWireProbeEvent(Guid.NewGuid(), "received");
    var envelope = _typed(1, payload);
    DerivationFingerprints.Record(payload, envelope.MessageId.Value, 2);

    var stored = new EnvelopeSerializer(options).SerializeEnvelope(envelope).JsonEnvelope;

    await Assert.That(stored.DerivationFingerprint).IsEqualTo(1);
  }

  [Test]
  public async Task AnEnvelopeThatIsNotAMessageEnvelope_CarriesNoFingerprintAsync() {
    IMessageEnvelope other = new BareEnvelope();

    await Assert.That(other.DerivationFingerprint).IsNull();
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
