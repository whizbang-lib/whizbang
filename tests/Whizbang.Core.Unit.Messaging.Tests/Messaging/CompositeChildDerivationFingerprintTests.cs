// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2832: a child a receiver derives from its composite carries the fingerprint of that derivation, so its store can tell a
/// repeated expansion (the same composite again, a silent no-op) from another emission that derived the same id. A child
/// whose original id the composite carries was not derived here and carries none, so it is deduplicated as before.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/CompositeInboxFanout.cs</code-under-test>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
[Category("Messaging")]
public class CompositeChildDerivationFingerprintTests {
  private const string WIRE_TYPE = "Contracts.RecordCaptured, Contracts";

  /// <summary>A composite of typed children. Public so the source generator registers it like a real one.</summary>
  public sealed class FingerprintProbeComposite : CompositeEventBase;

  /// <summary>A typed child. Public so it is registered as an IMessage derived type.</summary>
  public sealed record FingerprintProbeChild : IEvent {
    [StreamId]
    public Guid StreamId { get; init; }
    public string Note { get; init; } = string.Empty;
  }

  [Test]
  public async Task TryExpand_TypedChildren_EachCarriesTheFingerprintOfItsDerivationAsync() {
    var streamId = Guid.CreateVersion7();
    var composite = new FingerprintProbeComposite {
      StreamId = streamId,
      Inner = [new FingerprintProbeChild { StreamId = streamId, Note = "a" }, new FingerprintProbeChild { StreamId = streamId, Note = "b" }],
    };
    var source = _delivery(streamId);

    var result = CompositeInboxFanout.TryExpand(composite, source, _provider());

    await Assert.That(result.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Expanded);
    for (var i = 0; i < 2; i++) {
      var id = CompositeChildIdentity.ForChild(source.MessageId.Value, i, typeof(FingerprintProbeChild), out var fingerprint);
      await Assert.That(result.Children[i].MessageId).IsEqualTo(id);
      await Assert.That(result.Children[i].Envelope.DerivationFingerprint).IsEqualTo(fingerprint)
        .Because("the inbox row is stored from this envelope; without it a colliding child is dropped as a duplicate");
    }
  }

  [Test]
  public async Task TryExpand_RawChildrenDerivedHere_EachCarriesTheFingerprintOfItsDerivationAsync() {
    var streamId = Guid.CreateVersion7();
    var composite = new RawBundle(streamId);
    var source = _delivery(streamId);

    var result = CompositeInboxFanout.TryExpand(composite, source, _provider());

    await Assert.That(result.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Expanded);
    CompositeChildIdentity.ForChild(source.MessageId.Value, 1, WIRE_TYPE, out var second);
    await Assert.That(result.Children[1].Envelope.DerivationFingerprint).IsEqualTo(second);
  }

  [Test]
  public async Task TryExpand_ChildrenWhoseIdsTheCompositeCarriesWithoutFingerprints_CarryNoneAsync() {
    var streamId = Guid.CreateVersion7();
    var composite = _carried(streamId, [(Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()]);

    var result = CompositeInboxFanout.TryExpand(composite, _delivery(streamId), _provider());

    await Assert.That(result.Children.Select(c => c.Envelope.DerivationFingerprint).ToList()).IsEquivalentTo(new int?[] { null, null })
      .Because("a composite from a build before #2832 carries no fingerprints; its children are deduplicated as before");
  }

  [Test]
  public async Task TryExpand_CoalescedChildren_CarryTheirSinglesFingerprintsAsync() {
    var streamId = Guid.CreateVersion7();
    var composite = _carried(streamId, [(Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()]);
    var withFingerprints = new CoalescedEventsComposite {
      StreamId = composite.StreamId,
      Atomicity = composite.Atomicity,
      InnerPayloads = composite.InnerPayloads,
      InnerTypeNames = composite.InnerTypeNames,
      InnerEventIds = composite.InnerEventIds,
      InnerStreamIds = composite.InnerStreamIds,
      InnerDerivationFingerprints = [11, null],
    };

    var result = CompositeInboxFanout.TryExpand(withFingerprints, _delivery(streamId), _provider());

    await Assert.That(result.Children.Select(c => c.Envelope.DerivationFingerprint).ToList()).IsEquivalentTo(new int?[] { 11, null },
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a coalesced single keeps the fingerprint it was derived with, so its child is protected at every receiver");
  }

  [Test]
  public async Task TryExpand_AFingerprintListOfAnotherLength_FailsTheExpansionAsync() {
    var streamId = Guid.CreateVersion7();
    var composite = _carried(streamId, [(Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()]);
    var desynced = new CoalescedEventsComposite {
      StreamId = composite.StreamId,
      Atomicity = composite.Atomicity,
      InnerPayloads = composite.InnerPayloads,
      InnerTypeNames = composite.InnerTypeNames,
      InnerEventIds = composite.InnerEventIds,
      InnerStreamIds = composite.InnerStreamIds,
      InnerDerivationFingerprints = [11],
    };

    var result = CompositeInboxFanout.TryExpand(desynced, _delivery(streamId), _provider());

    await Assert.That(result.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Failed);
    await Assert.That(result.Detail).Contains("InnerDerivationFingerprints");
  }

  [Test]
  public async Task TryExpand_ARedeliveryBundle_GivesEachChildTheFingerprintItsOriginStoredAsync() {
    var streamId = Guid.CreateVersion7();
    var bundle = new RedeliveryComposite {
      StreamId = streamId,
      InnerPayloads = [JsonElement.Parse("""{"Name":"first"}""")],
      InnerTypeNames = [WIRE_TYPE],
      InnerEventIds = [(Guid)TrackedGuid.New()],
      InnerStreamIds = [streamId],
      InnerDerivationFingerprints = [-5],
    };

    var result = CompositeInboxFanout.TryExpand(bundle, _delivery(streamId), _provider());

    await Assert.That(result.Children.Single().Envelope.DerivationFingerprint).IsEqualTo(-5)
      .Because("a repaired event is the same emission; the receiver's deduplication can then tell it from a collision");
  }

  [Test]
  public async Task TheFingerprintLists_CrossTheWire_AndAnOlderProducersBundleHasNoneAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    foreach (var (bundle, type) in new (object, Type)[] {
        (new CoalescedEventsComposite {
          StreamId = Guid.CreateVersion7(),
          InnerPayloads = [JsonElement.Parse("{}")],
          InnerTypeNames = [WIRE_TYPE],
          InnerEventIds = [(Guid)TrackedGuid.New()],
          InnerDerivationFingerprints = [3],
        }, typeof(CoalescedEventsComposite)),
        (new RedeliveryComposite {
          StreamId = Guid.CreateVersion7(),
          InnerPayloads = [JsonElement.Parse("{}")],
          InnerTypeNames = [WIRE_TYPE],
          InnerEventIds = [(Guid)TrackedGuid.New()],
          InnerDerivationFingerprints = [3],
        }, typeof(RedeliveryComposite)) }) {
      var typeInfo = options.GetTypeInfo(type);
      var json = JsonSerializer.Serialize(bundle, typeInfo);
      var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
      var back = (IIdentityPreservingComposite)JsonSerializer.Deserialize(json, typeInfo)!;
      await Assert.That(back.InnerDerivationFingerprints).IsEquivalentTo(new int?[] { 3 });
      await Assert.That(node.Remove(nameof(CoalescedEventsComposite.InnerDerivationFingerprints))).IsTrue();
      var older = (IIdentityPreservingComposite)JsonSerializer.Deserialize(node.ToJsonString(), typeInfo)!;
      await Assert.That(older.InnerDerivationFingerprints).IsNull();
    }
  }

  [Test]
  public async Task OtherIdentityPreservingComposites_CarryNoFingerprintsAsync() {
    IIdentityPreservingComposite composite = new IdentityOnly();

    await Assert.That(composite.InnerDerivationFingerprints).IsNull();
  }

  private sealed class IdentityOnly : IIdentityPreservingComposite {
    public IEnumerable<IMessage> InnerEvents => [];
    public IReadOnlyList<Guid> InnerEventIds => [];
  }

  private static CoalescedEventsComposite _carried(Guid streamId, List<Guid> carriedIds) => new() {
    StreamId = streamId,
    Atomicity = FanoutAtomicity.Independent,
    InnerPayloads = [JsonElement.Parse("""{"Name":"first"}"""), JsonElement.Parse("""{"Name":"second"}""")],
    InnerTypeNames = [WIRE_TYPE, WIRE_TYPE],
    InnerEventIds = carriedIds,
    InnerStreamIds = [streamId, streamId],
  };

  /// <summary>A raw bundle that carries no child ids, so the receiver derives each child's.</summary>
  private sealed class RawBundle(Guid streamId) : IRawInnerComposite {
    public IEnumerable<IMessage> InnerEvents => [];
    public IReadOnlyList<JsonElement> InnerPayloads { get; } =
      [JsonElement.Parse("""{"Name":"first"}"""), JsonElement.Parse("""{"Name":"second"}""")];
    public IReadOnlyList<string> InnerTypeNames { get; } = [WIRE_TYPE, WIRE_TYPE];
    public IReadOnlyList<Guid>? InnerStreamIds { get; } = [streamId, streamId];
  }

  private static MessageEnvelope<JsonElement> _delivery(Guid streamId) => new() {
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    MessageId = MessageId.New(),
    Payload = JsonElement.Parse("{}"),
    Hops = [new MessageHop {
      Type = HopType.Current,
      Timestamp = DateTimeOffset.UnixEpoch,
      ServiceInstance = ServiceInstanceInfo.Unknown,
      Metadata = StreamIdentity.HopMetadata(streamId),
    }],
  };

  private static ServiceProvider _provider() =>
    new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions()))
      .BuildServiceProvider();
}
