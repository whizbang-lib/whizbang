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

/// <summary>An event for the origin-version wire suite; public and top-level so the Whizbang JSON generator emits its typed envelope contract.</summary>
public sealed record OriginVersionWireProbeEvent([property: StreamId] Guid OrderId, string Note) : IEvent;

/// <summary>
/// Every event carries the version its origin appended it at (#2800, wire <c>sver</c>), beside its origin and commit
/// sequence, through every shape a producer writes and a receiver reads, so an event published before its stamp is still
/// placed in its origin's order. A wire without it (an older producer) reads as null, and a null is not written.
/// </summary>
/// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
public class EnvelopeOriginVersionWireTests {
  private static MessageEnvelope<OriginVersionWireProbeEvent> _typed(long? version, long sequence = 0) => new() {
    MessageId = MessageId.New(),
    Payload = new OriginVersionWireProbeEvent(Guid.Parse("0b6e3c1d-2f4a-4e5b-8c7d-6a5b4c3d2e1f"), "shipped"),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    SourceServiceId = Guid.Parse("8a1f6f7e-4a52-4c0e-9d5b-2f0d3c1b9a11"),
    SourceCommitSequence = sequence,
    SourceStreamVersion = version,
  };

  private static (string Json, string EnvelopeType) _wire(JsonSerializerOptions options, long? version) {
    var serialized = new EnvelopeSerializer(options).SerializeEnvelope(_typed(version));
    var json = JsonSerializer.Serialize(serialized.JsonEnvelope, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)));
    return (json, serialized.EnvelopeType);
  }

  [Test]
  public async Task AnEventPublishedBeforeItsStamp_CarriesItsOriginVersion_ThroughEveryShapeAsync() {
    // No commit sequence (published before the stamp), the version the origin appended it at.
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, envelopeType) = _wire(options, 7);

    await Assert.That(JsonNode.Parse(json)!["sver"]!.GetValue<long>()).IsEqualTo(7L);

    var typeInfo = JsonContextRegistry.GetTypeInfoByName(envelopeType, options)
      ?? throw new InvalidOperationException($"No typed contract for {envelopeType}");
    var typed = (MessageEnvelope<OriginVersionWireProbeEvent>)JsonSerializer.Deserialize(json, typeInfo)!;
    await Assert.That(typed.SourceStreamVersion).IsEqualTo(7L)
      .Because("a transport receives through the generated typed contract; dropping the field there loses the position");

    var stored = new EnvelopeSerializer(options).SerializeEnvelope(typed).JsonEnvelope;
    await Assert.That(stored.SourceStreamVersion).IsEqualTo(7L)
      .Because("the consumer converts a typed receive to the storage form the inbox row is built from");

    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;
    await Assert.That(asReceived.SourceStreamVersion).IsEqualTo(7L);
  }

  [Test]
  public async Task AnEnvelopeWithoutAVersion_WritesNoneInEitherShapeAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, _) = _wire(options, null);
    var typedJson = JsonSerializer.Serialize(_typed(null), options.GetTypeInfo(typeof(MessageEnvelope<OriginVersionWireProbeEvent>)));

    foreach (var wire in new[] { json, typedJson }) {
      await Assert.That(JsonNode.Parse(wire)!.AsObject().ContainsKey("sver")).IsFalse()
        .Because("a message with no origin version puts nothing new on the wire");
    }
  }

  [Test]
  public async Task TheTypedContract_RoundTripsTheVersion_BesideTheSequenceAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = options.GetTypeInfo(typeof(MessageEnvelope<OriginVersionWireProbeEvent>));

    var back = (MessageEnvelope<OriginVersionWireProbeEvent>)JsonSerializer.Deserialize(
      JsonSerializer.Serialize(_typed(9, sequence: 31), typeInfo), typeInfo)!;

    await Assert.That(back.SourceStreamVersion).IsEqualTo(9L);
    await Assert.That(back.SourceCommitSequence).IsEqualTo(31L);
  }

  [Test]
  public async Task AnOlderProducer_WithoutTheVersion_IsReceivedWithNoneAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, envelopeType) = _wire(options, 7);
    var node = JsonNode.Parse(json)!.AsObject();
    node.Remove("sver");
    var older = node.ToJsonString();

    var typed = (MessageEnvelope<OriginVersionWireProbeEvent>)JsonSerializer.Deserialize(older,
      JsonContextRegistry.GetTypeInfoByName(envelopeType, options)!)!;
    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(older, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;

    await Assert.That(typed.SourceStreamVersion).IsNull();
    await Assert.That(asReceived.SourceStreamVersion).IsNull();
  }

  [Test]
  public async Task AReceivedEnvelopeRebuiltAroundItsPayload_KeepsTheVersionAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, _) = _wire(options, 5);
    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;

    var rebuilt = asReceived.ReconstructWithPayload(new OriginVersionWireProbeEvent(Guid.NewGuid(), "x"), null, null);

    await Assert.That(rebuilt.SourceStreamVersion).IsEqualTo(5L)
      .Because("the handler's envelope is the received one around its typed payload; the position is part of it");
  }

  [Test]
  public async Task AnEnvelopeThatIsNotAMessageEnvelope_CarriesNoVersionAsync() {
    IMessageEnvelope other = new BareEnvelope();

    await Assert.That(other.SourceStreamVersion).IsNull();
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
