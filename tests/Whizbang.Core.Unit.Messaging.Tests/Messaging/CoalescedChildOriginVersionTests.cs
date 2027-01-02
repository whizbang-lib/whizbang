// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.SystemEvents;
using Whizbang.Core.Tags;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2800: a coalesced composite carries each folded single's stream version at the producer beside its commit sequence,
/// so a child fanned out from it carries the <c>SourceStreamVersion</c> a direct delivery of that single would have
/// carried, and a child of a single folded before its stamp still has a position. The list is additive on the wire: an
/// older producer's composite has none and its children carry none, and an older receiver skips it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Minting/CoalescedEventsComposite.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/CoalesceShipWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/CompositeInboxFanout.cs</code-under-test>
[Category("Messaging")]
public class CoalescedChildOriginVersionTests {
  private const string WIRE_TYPE = "Contracts.RecordCaptured, Contracts";
  private const string OWNED_ELSEWHERE = "Contracts.RecordOwnedElsewhere, Contracts";
  private static readonly Guid _producer = Guid.Parse("0193a1b2-0000-7000-8000-000000000001");

  [Test]
  public async Task BuildDefaultComposite_CarriesEachSinglesStreamVersionInFoldOrderAsync() {
    var composite = _fold(4, null, 6);

    await Assert.That(composite.InnerStreamVersions).IsEquivalentTo(new long?[] { 4, null, 6 },
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the list is parallel to the inner payloads: a single with no version keeps its slot as null");
    await Assert.That(((IIdentityPreservingComposite)composite).InnerStreamVersions)
      .IsEquivalentTo(new long?[] { 4, null, 6 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task BuildDefaultComposite_CarriesEachSinglesDerivationFingerprintInFoldOrderAsync() {
    // #2832: a single's stored envelope carries the fingerprint of its derivation; the fold keeps it beside its id.
    var singles = new[] { _single(4, fingerprint: 21), _single(null, fingerprint: null), _single(6, fingerprint: -3) };

    var composite = (CoalescedEventsComposite)CoalesceShipWorker.BuildDefaultComposite(new CoalesceFoldBatch {
      Group = "record-digest",
      Singles = [.. singles],
      Atomicity = FanoutAtomicity.Independent,
    });

    await Assert.That(composite.InnerDerivationFingerprints).IsEquivalentTo(new int?[] { 21, null, -3 },
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the list is parallel to the inner ids: a single with a minted id keeps its slot as null");
  }

  [Test]
  public async Task BuildDefaultComposite_CarriesTheVersionEachSinglesPayloadWasWrittenAsAsync() {
    // #3372: a single's stored envelope says it; a fold of singles that say nothing carries no list.
    var third = new MessageContractStamp { Version = 3 };
    static OutboxMessage single(MessageContractStamp? contract) {
      var plain = _single(4);
      return plain with { Envelope = EnvelopeSerializer.ToStorageForm(plain.Envelope, plain.Envelope.Payload, contract) };
    }
    CoalescedEventsComposite fold(params MessageContractStamp?[] contracts) => (CoalescedEventsComposite)CoalesceShipWorker.BuildDefaultComposite(new CoalesceFoldBatch {
      Group = "record-digest",
      Singles = [.. contracts.Select(single)],
      Atomicity = FanoutAtomicity.Independent,
    });

    await Assert.That(fold(null, third).InnerContracts!.ToArray()).IsEquivalentTo([null, third], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(fold(null, null).InnerContracts).IsNull();
  }

  [Test]
  public async Task TryExpand_CoalescedComposite_EachChildCarriesItsOwnSinglesVersionAsync() {
    var composite = _fold(4, null, 6);

    var result = CompositeInboxFanout.TryExpand(composite, _delivery(composite.StreamId), _provider());

    await Assert.That(result.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Expanded);
    await Assert.That(result.Children.Select(c => c.SourceStreamVersion).ToList())
      .IsEquivalentTo(new long?[] { 4, null, 6 }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the inbox row stores the version the store places the child by");
    await Assert.That(result.Children.Select(c => c.Envelope.SourceStreamVersion).ToList())
      .IsEquivalentTo(new long?[] { 4, null, 6 }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the child envelope is what a replay reads its origin order from");
  }

  [Test]
  public async Task TryExpand_AChildStoredUnderAnotherOwner_CarriesNoVersionAsync() {
    var composite = _fold(4, 5);
    composite.InnerTypeNames[1] = OWNED_ELSEWHERE;

    var result = CompositeInboxFanout.TryExpand(composite, _delivery(composite.StreamId), _provider(),
      ownerOf: (_, type) => type == OWNED_ELSEWHERE ? Guid.Parse("0193a1b2-0000-7000-8000-0000000000ff") : null);

    await Assert.That(result.Children.Select(c => c.SourceStreamVersion).ToList())
      .IsEquivalentTo(new long?[] { 4, null }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the carried version numbers the answering service's stream, not the owner's");
  }

  [Test]
  public async Task TryExpand_AVersionListOfAnotherLength_FailsTheExpansionAsync() {
    var folded = _fold(4, 5);
    var composite = new CoalescedEventsComposite {
      StreamId = folded.StreamId,
      Atomicity = folded.Atomicity,
      InnerPayloads = folded.InnerPayloads,
      InnerTypeNames = folded.InnerTypeNames,
      InnerEventIds = folded.InnerEventIds,
      InnerStreamIds = folded.InnerStreamIds,
      InnerCommitSequences = folded.InnerCommitSequences,
      InnerStreamVersions = [4],
    };

    var result = CompositeInboxFanout.TryExpand(composite, _delivery(composite.StreamId), _provider());

    await Assert.That(result.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Failed)
      .Because("the lists are machine-built and parallel; a desync is a producer bug, never a guess");
    await Assert.That(result.Detail).Contains("InnerStreamVersions");
  }

  [Test]
  public async Task InnerStreamVersions_CrossTheWire_AndAnOlderProducersCompositeHasNoneAsync() {
    var typeInfo = JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(CoalescedEventsComposite));
    var json = JsonSerializer.Serialize(_fold(7, null), typeInfo);
    var back = (CoalescedEventsComposite)JsonSerializer.Deserialize(json, typeInfo)!;
    var node = JsonNode.Parse(json)!.AsObject();
    await Assert.That(node.Remove(nameof(CoalescedEventsComposite.InnerStreamVersions))).IsTrue()
      .Because("the field must be on the wire under this name for the older shape to be the one without it");
    var older = (CoalescedEventsComposite)JsonSerializer.Deserialize(node.ToJsonString(), typeInfo)!;

    var result = CompositeInboxFanout.TryExpand(older, _delivery(older.StreamId), _provider());

    await Assert.That(back.InnerStreamVersions).IsEquivalentTo(new long?[] { 7, null }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(older.InnerStreamVersions).IsNull();
    await Assert.That(result.Children.Select(c => c.SourceStreamVersion).ToList()).IsEquivalentTo(new long?[] { null, null })
      .Because("with no per-child versions a child has none, and its origin's commit sequence or id places it as before");
  }

  [Test]
  public async Task OtherIdentityPreservingComposites_CarryNoVersionsAsync() {
    IIdentityPreservingComposite composite = (AuditEventsComposite)SystemEventCoalesceDefaults.BuildAuditComposite(new CoalesceFoldBatch {
      Group = "audit",
      Singles = [_single(4)],
      Atomicity = FanoutAtomicity.Independent,
    });

    await Assert.That(composite.InnerStreamVersions).IsNull();
  }

  private static CoalescedEventsComposite _fold(params long?[] versions) =>
    (CoalescedEventsComposite)CoalesceShipWorker.BuildDefaultComposite(new CoalesceFoldBatch {
      Group = "record-digest",
      Singles = [.. versions.Select(v => _single(v))],
      Atomicity = FanoutAtomicity.Independent,
    });

  private static OutboxMessage _single(long? version) => _single(version, fingerprint: null);

  private static OutboxMessage _single(long? version, int? fingerprint) {
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("""{"Name":"single"}"""),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      DerivationFingerprint = fingerprint,
    };
    return new OutboxMessage {
      MessageId = envelope.MessageId.Value,
      Destination = "records",
      Envelope = envelope,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
      EnvelopeType = EnvelopeTypeNameHelper.Format(WIRE_TYPE),
      StreamId = TrackedGuid.New(),
      IsEvent = true,
      MessageType = WIRE_TYPE,
      SourceStreamVersion = version,
    };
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
    SourceServiceId = _producer,
  };

  private static ServiceProvider _provider() =>
    new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions()))
      .BuildServiceProvider();
}
