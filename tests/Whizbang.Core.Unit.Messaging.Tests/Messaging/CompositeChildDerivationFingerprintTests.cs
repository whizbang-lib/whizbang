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
  public async Task TryExpand_ChildrenWhoseIdsTheCompositeCarries_CarryNoFingerprintAsync() {
    var streamId = Guid.CreateVersion7();
    var composite = _carried(streamId, [(Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()]);

    var result = CompositeInboxFanout.TryExpand(composite, _delivery(streamId), _provider());

    await Assert.That(result.Children.Select(c => c.Envelope.DerivationFingerprint).ToList()).IsEquivalentTo(new int?[] { null, null })
      .Because("a carried id was derived where it was first written; this side cannot say from what, so it is deduplicated as before");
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
