// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Offloads;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Observability;

/// <summary>An inner event for the inner-positions wire suite; public and top-level so the generator emits its contract.</summary>
public sealed record InnerPositionsWireProbeEvent([property: StreamId] Guid OrderId, string Note) : IEvent;

/// <summary>An ordinary composite for the inner-positions wire suite: it carries no ids or positions of its own.</summary>
public sealed class InnerPositionsWireProbeComposite : CompositeEventBase;

/// <summary>
/// #3216: an ordinary composite has no row in its origin's event store, so it carries no origin position, but each of
/// its children does: the origin stored them under the ids every receiver derives. The composite's envelope carries each
/// child's commit sequence (wire <c>iseq</c>) and origin stream version (wire <c>iver</c>), by the child's ordinal, through
/// every shape a producer writes and a receiver reads, so a receiver stores each child at its origin's position. An
/// envelope that carries none writes nothing new, and a wire without them (an older producer) reads as none.
/// </summary>
/// <docs>fundamentals/messaging/composite-events#each-child-carries-its-origin-position</docs>
public class EnvelopeInnerSourcePositionsWireTests {
  private static readonly List<long> _sequences = [41, 0, 43];
  private static readonly List<long> _versions = [2, 0, 3];

  private static MessageEnvelope<InnerPositionsWireProbeComposite> _typed(List<long>? sequences, List<long>? versions) => new() {
    MessageId = MessageId.New(),
    Payload = new InnerPositionsWireProbeComposite {
      StreamId = Guid.Parse("0b6e3c1d-2f4a-4e5b-8c7d-6a5b4c3d2e1f"),
      Inner = [new InnerPositionsWireProbeEvent(Guid.Parse("0b6e3c1d-2f4a-4e5b-8c7d-6a5b4c3d2e1f"), "one")],
    },
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    InnerSourceCommitSequences = sequences,
    InnerSourceStreamVersions = versions,
  };

  private static (string Json, string EnvelopeType) _wire(JsonSerializerOptions options, MessageEnvelope<InnerPositionsWireProbeComposite> typed) {
    var serialized = new EnvelopeSerializer(options).SerializeEnvelope(typed);
    var json = JsonSerializer.Serialize(serialized.JsonEnvelope, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)));
    return (json, serialized.EnvelopeType);
  }

  [Test]
  public async Task AComposite_CarriesItsChildrensPositions_ThroughEveryShapeAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, envelopeType) = _wire(options, _typed(_sequences, _versions));

    var node = JsonNode.Parse(json)!;
    await Assert.That(node["iseq"]!.AsArray().Select(n => n!.GetValue<long>())).IsEquivalentTo(_sequences);
    await Assert.That(node["iver"]!.AsArray().Select(n => n!.GetValue<long>())).IsEquivalentTo(_versions);

    var typeInfo = JsonContextRegistry.GetTypeInfoByName(envelopeType, options)
      ?? throw new InvalidOperationException($"No typed contract for {envelopeType}");
    var typed = (MessageEnvelope<InnerPositionsWireProbeComposite>)JsonSerializer.Deserialize(json, typeInfo)!;
    await Assert.That(typed.InnerSourceCommitSequences).IsEquivalentTo(_sequences)
      .Because("a transport receives through the generated typed contract; dropping the lists there stores every child unpositioned");
    await Assert.That(typed.InnerSourceStreamVersions).IsEquivalentTo(_versions);

    var stored = new EnvelopeSerializer(options).SerializeEnvelope(typed).JsonEnvelope;
    await Assert.That(stored.InnerSourceCommitSequences).IsEquivalentTo(_sequences)
      .Because("the consumer converts a typed receive to the storage form the inbox row is built from");
    await Assert.That(stored.InnerSourceStreamVersions).IsEquivalentTo(_versions);

    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;
    await Assert.That(asReceived.InnerSourceCommitSequences).IsEquivalentTo(_sequences);
    await Assert.That(asReceived.InnerSourceStreamVersions).IsEquivalentTo(_versions);
  }

  [Test]
  public async Task AnEnvelopeWithoutThem_WritesNothingNew_InEitherShapeAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, _) = _wire(options, _typed(null, null));
    var typedJson = JsonSerializer.Serialize(_typed(null, null), options.GetTypeInfo(typeof(MessageEnvelope<InnerPositionsWireProbeComposite>)));

    foreach (var wire in new[] { json, typedJson }) {
      var node = JsonNode.Parse(wire)!.AsObject();
      await Assert.That(node.ContainsKey("iseq") || node.ContainsKey("iver")).IsFalse()
        .Because("every message that is not a composite with stored children puts nothing new on the wire");
    }
  }

  [Test]
  public async Task AnOlderProducer_WithoutThem_IsReceivedWithNoneAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, envelopeType) = _wire(options, _typed(_sequences, _versions));
    var node = JsonNode.Parse(json)!.AsObject();
    await Assert.That(node.Remove("iseq") && node.Remove("iver")).IsTrue();
    var older = node.ToJsonString();

    var typed = (MessageEnvelope<InnerPositionsWireProbeComposite>)JsonSerializer.Deserialize(older,
      JsonContextRegistry.GetTypeInfoByName(envelopeType, options)!)!;
    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(older, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;

    await Assert.That(typed.InnerSourceCommitSequences).IsNull();
    await Assert.That(typed.InnerSourceStreamVersions).IsNull();
    await Assert.That(asReceived.InnerSourceCommitSequences).IsNull();
    await Assert.That(asReceived.InnerSourceStreamVersions).IsNull();
  }

  /// <summary>
  /// What a release that does not know the lists relies on: the envelope readers skip a member they do not know, so a
  /// receiver one release behind reads the composite as it always did and leaves its children to the receiver's own
  /// placement.
  /// </summary>
  [Test]
  public async Task AReaderThatDoesNotKnowAMember_SkipsIt_InEveryShapeAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, envelopeType) = _wire(options, _typed(null, null));
    var node = JsonNode.Parse(json)!.AsObject();
    node["zzfuture"] = new JsonArray(1, 2, 3);
    var newer = node.ToJsonString();

    var typed = (MessageEnvelope<InnerPositionsWireProbeComposite>)JsonSerializer.Deserialize(newer,
      JsonContextRegistry.GetTypeInfoByName(envelopeType, options)!)!;
    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(newer, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;

    await Assert.That(typed.Payload.Inner.Count).IsEqualTo(1);
    await Assert.That(asReceived.MessageId).IsEqualTo(typed.MessageId);
  }

  [Test]
  public async Task TheInterfaceTypedContract_RoundTripsThem_AndOmitsThemWhenThereAreNoneAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = JsonContextRegistry.GetPolymorphicEnvelopeTypeInfo<IEvent>(options)!;
    var payload = new InnerPositionsWireProbeEvent(Guid.NewGuid(), "polymorphic");

    var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(
      new MessageEnvelope<IEvent>(MessageId.New(), payload, []) {
        InnerSourceCommitSequences = _sequences,
        InnerSourceStreamVersions = _versions,
      }, typeInfo), typeInfo)!;
    var none = JsonNode.Parse(JsonSerializer.Serialize(new MessageEnvelope<IEvent>(MessageId.New(), payload, []), typeInfo))!.AsObject();

    await Assert.That(back.InnerSourceCommitSequences).IsEquivalentTo(_sequences);
    await Assert.That(back.InnerSourceStreamVersions).IsEquivalentTo(_versions);
    await Assert.That(none.ContainsKey("InnerSourceCommitSequences") || none.ContainsKey("InnerSourceStreamVersions")).IsFalse();
  }

  [Test]
  public async Task AReceivedEnvelopeRebuiltAroundItsPayload_KeepsThemAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var (json, _) = _wire(options, _typed(_sequences, _versions));
    var asReceived = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;
    var payload = new InnerPositionsWireProbeComposite();

    var rebuilt = asReceived.ReconstructWithPayload(payload, null, null);
    var generic = asReceived.ReconstructWithPayload(payload);

    await Assert.That(rebuilt.InnerSourceCommitSequences).IsEquivalentTo(_sequences);
    await Assert.That(rebuilt.InnerSourceStreamVersions).IsEquivalentTo(_versions);
    await Assert.That(generic.InnerSourceCommitSequences).IsEquivalentTo(_sequences)
      .Because("the fan-out reads them from the typed envelope the dispatch worker rebuilds around the composite");
    await Assert.That(generic.InnerSourceStreamVersions).IsEquivalentTo(_versions);
  }

  [Test]
  public async Task AnOffloadedBody_KeepsThemOnItsClaimEnvelopeAsync() {
    var original = _typed(_sequences, _versions);
    var claimPayload = new BodyClaimEnvelopePayload(
      new MessageBodyClaim("capture", "capture://body", 1, "sha256-capture", "application/json", DateTimeOffset.UnixEpoch),
      "application/json", "Probe, Probe");

    var claim = BodyOffloadPostSerializeHook.BuildClaimEnvelope(original, claimPayload);

    await Assert.That(claim.InnerSourceCommitSequences).IsEquivalentTo(_sequences)
      .Because("a composite large enough to offload is exactly the one whose children need their positions");
    await Assert.That(claim.InnerSourceStreamVersions).IsEquivalentTo(_versions);
  }

  [Test]
  public async Task APositionListOfAnotherShape_IsStoredAsACopy_AndTheEnvelopesOwnListAsItselfAsync() {
    IReadOnlyList<long> array = new long[] { 3, 0, 5 };
    var list = new List<long> { 1 };

    await Assert.That(array.AsPositionList()).IsEquivalentTo(new long[] { 3, 0, 5 });
    await Assert.That(ReferenceEquals(((IReadOnlyList<long>)list).AsPositionList(), list)).IsTrue();
    await Assert.That(((IReadOnlyList<long>?)null).AsPositionList()).IsNull();
  }

  [Test]
  public async Task AnEnvelopeThatIsNotAMessageEnvelope_CarriesNoneAsync() {
    IMessageEnvelope other = new BareEnvelope();

    await Assert.That(other.InnerSourceCommitSequences).IsNull();
    await Assert.That(other.InnerSourceStreamVersions).IsNull();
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
