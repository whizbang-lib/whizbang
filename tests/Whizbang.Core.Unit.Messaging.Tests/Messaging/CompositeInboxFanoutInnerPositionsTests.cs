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
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3216: an ordinary composite carries each child's origin position by the child's ordinal (the composite's envelope,
/// <c>iseq</c> and <c>iver</c>), and the receiver's expansion stores each child at it: its commit sequence and origin stream
/// version, the same facts a directly delivered event carries. The ordinal is the child's place in the composite as the
/// producer packed it, so a null inner and a child the consumer does not subscribe to keep the others aligned. A zero is no
/// position. A composite from an older producer carries none, and its children are expanded exactly as before.
/// </summary>
/// <docs>fundamentals/messaging/composite-events#each-child-carries-its-origin-position</docs>
[Category("Unit")]
public class CompositeInboxFanoutInnerPositionsTests {
  private static readonly Guid _origin = Guid.Parse("00000000-0000-0000-0000-0000000000a1");

  private sealed record Noted(string Text) : IEvent;
  private sealed record Ignored(string Text) : IEvent;

  private sealed class Composite(params IMessage?[] inner) : ICompositeEvent {
    public IEnumerable<IMessage> InnerEvents => inner!;
  }

  private sealed class RawBundle(params (string Type, string Json)[] inner) : IRawInnerComposite {
    public IEnumerable<IMessage> InnerEvents => [];
    public IReadOnlyList<JsonElement> InnerPayloads { get; } = [.. inner.Select(i => JsonSerializer.Deserialize<JsonElement>(i.Json))];
    public IReadOnlyList<string> InnerTypeNames { get; } = [.. inner.Select(i => i.Type)];
  }

  /// <summary>Records each child envelope the expansion serializes, so the stored envelope's position is asserted too.</summary>
  private sealed class CapturingSerializer : IEnvelopeSerializer {
    public List<IMessageEnvelope> Serialized { get; } = [];

    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      Serialized.Add(envelope);
      var aqn = envelope.Payload!.GetType().AssemblyQualifiedName!;
      var jsonEnv = new MessageEnvelope<JsonElement> {
        DispatchContext = envelope.DispatchContext,
        MessageId = envelope.MessageId,
        Payload = JsonElement.Parse("{}"),
        Hops = envelope.Hops?.ToList() ?? [],
        SourceServiceId = envelope.SourceServiceId,
        SourceCommitSequence = envelope.SourceCommitSequence,
        SourceStreamVersion = envelope.SourceStreamVersion,
      };
      return new SerializedEnvelope(jsonEnv, $"Whizbang.Core.Observability.MessageEnvelope`1[[{aqn}]], Whizbang.Core", aqn);
    }

    public object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName) => throw new NotSupportedException();
  }

  private static MessageEnvelope<JsonElement> _source(List<long>? sequences, List<long>? versions) => new() {
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    MessageId = MessageId.New(),
    Payload = JsonSerializer.SerializeToElement(new { }),
    Hops = [new MessageHop {
      Type = HopType.Current,
      Timestamp = DateTimeOffset.UnixEpoch,
      ServiceInstance = ServiceInstanceInfo.Unknown,
      Metadata = new Dictionary<string, JsonElement> { ["AggregateId"] = JsonSerializer.SerializeToElement(((Guid)TrackedGuid.New()).ToString()) },
    }],
    SourceServiceId = _origin,
    SourceCommitSequence = 0,   // an ordinary composite has no row in its origin's store
    InnerSourceCommitSequences = sequences,
    InnerSourceStreamVersions = versions,
  };

  [Test]
  public async Task TypedExpansion_StoresEachChildAtThePositionTheCompositeCarriesForItsOrdinalAsync() {
    var serializer = new CapturingSerializer();
    await using var scope = new ServiceCollection().AddSingleton<IEnvelopeSerializer>(serializer).BuildServiceProvider();
    var composite = new Composite(new Noted("a"), null, new Ignored("skip"), new Noted("c"), new Noted("d"));

    var result = CompositeInboxFanout.TryExpand(composite, _source([11, 0, 13, 14, 0], [5, 0, 7, 8, 9]), scope,
      hasConsumer: type => !type.Contains(nameof(Ignored), StringComparison.Ordinal));

    await Assert.That(result.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Expanded);
    await Assert.That(result.Children.Select(c => c.SourceCommitSequence)).IsEquivalentTo(new long[] { 11, 14, 0 })
      .Because("ordinals 0, 3 and 4 are kept; a null at 1 and an unsubscribed child at 2 never shift the others, and 0 is no sequence");
    await Assert.That(result.Children.Select(c => c.SourceStreamVersion)).IsEquivalentTo(new long?[] { 5, 8, 9 })
      .Because("the version places a child whose sequence its origin had not stamped yet");
    await Assert.That(result.Children.All(c => c.SourceServiceId == _origin)).IsTrue();
    var kept = serializer.Serialized.Where(e => e.Payload is Noted).ToList();
    await Assert.That(kept.Select(e => e.SourceCommitSequence)).IsEquivalentTo(new long[] { 11, 14, 0 })
      .Because("the stored envelope carries the position the inbox row does");
    await Assert.That(kept.Select(e => e.SourceStreamVersion)).IsEquivalentTo(new long?[] { 5, 8, 9 });
  }

  [Test]
  public async Task RawExpansion_StoresEachChildAtThePositionTheCompositeCarriesForItsOrdinalAsync() {
    await using var scope = new ServiceCollection().AddSingleton<IEnvelopeSerializer>(new CapturingSerializer()).BuildServiceProvider();
    var bundle = new RawBundle(("Ns.Noted, Asm", "{\"Text\":\"a\"}"), ("Ns.Ignored, Asm", "{\"Text\":\"b\"}"), ("Ns.Noted, Asm", "{\"Text\":\"c\"}"));

    var result = CompositeInboxFanout.TryExpand(bundle, _source([21, 22, 0], [3, 4, 0]), scope,
      hasConsumer: type => type.StartsWith("Ns.Noted", StringComparison.Ordinal));

    await Assert.That(result.Children.Select(c => c.SourceCommitSequence)).IsEquivalentTo(new long[] { 21, 0 });
    await Assert.That(result.Children.Select(c => c.SourceStreamVersion)).IsEquivalentTo(new long?[] { 3, null })
      .Because("a zero version is no position");
    await Assert.That(result.Children.Select(c => ((MessageEnvelope<JsonElement>)c.Envelope).SourceStreamVersion))
      .IsEquivalentTo(new long?[] { 3, null });
  }

  private sealed class IdentityRawBundle(IReadOnlyList<Guid> ids, IReadOnlyList<long?> sequences, IReadOnlyList<long?> versions)
      : IRawInnerComposite, IIdentityPreservingComposite {
    public IEnumerable<IMessage> InnerEvents => [];
    public IReadOnlyList<JsonElement> InnerPayloads { get; } = [.. ids.Select(_ => JsonElement.Parse("{}"))];
    public IReadOnlyList<string> InnerTypeNames { get; } = [.. ids.Select(_ => "Ns.Noted, Asm")];
    public IReadOnlyList<Guid> InnerEventIds => ids;
    public IReadOnlyList<long?>? InnerCommitSequences => sequences;
    public IReadOnlyList<long?>? InnerStreamVersions => versions;
  }

  /// <summary>
  /// A bundle that carries its children's identity carries their positions itself (#1628): its own sequence wins, and the
  /// composite envelope's lists are not read for it, even where it carries none for a child.
  /// </summary>
  [Test]
  public async Task AnIdentityPreservingBundle_KeepsItsOwnPositions_AndIgnoresTheEnvelopesListsAsync() {
    await using var scope = new ServiceCollection().AddSingleton<IEnvelopeSerializer>(new CapturingSerializer()).BuildServiceProvider();
    var bundle = new IdentityRawBundle([(Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()], [7, null], [3, null]);

    var result = CompositeInboxFanout.TryExpand(bundle, _source([90, 91], [5, 6]), scope);

    await Assert.That(result.Children.Select(c => (c.SourceCommitSequence, c.SourceStreamVersion)))
      .IsEquivalentTo(new (long, long?)[] { (7, 3), (0, null) })
      .Because("the bundle's own sequence places its child; with none, the composite's own position (none) stands");
  }

  [Test]
  public async Task AnOlderProducersComposite_CarriesNone_AndItsChildrenAreExpandedAsBeforeAsync() {
    await using var scope = new ServiceCollection().AddSingleton<IEnvelopeSerializer>(new CapturingSerializer()).BuildServiceProvider();

    var typed = CompositeInboxFanout.TryExpand(new Composite(new Noted("a"), new Noted("b")), _source(null, null), scope);
    var raw = CompositeInboxFanout.TryExpand(new RawBundle(("Ns.Noted, Asm", "{}")), _source(null, null), scope);

    await Assert.That(typed.Children.Concat(raw.Children).All(c => c.SourceCommitSequence == 0 && c.SourceStreamVersion is null)).IsTrue()
      .Because("with nothing carried, a child takes the composite's own position, which an ordinary composite does not have");
  }

  /// <summary>
  /// A list shorter than the composite (a producer that found only its first children) positions the children it covers and
  /// leaves the rest without a position; it never fails the expansion, because the children themselves are intact.
  /// </summary>
  [Test]
  public async Task AShortList_PositionsTheChildrenItCovers_AndLeavesTheRestUnpositionedAsync() {
    await using var scope = new ServiceCollection().AddSingleton<IEnvelopeSerializer>(new CapturingSerializer()).BuildServiceProvider();

    var typed = CompositeInboxFanout.TryExpand(new Composite(new Noted("a"), new Noted("b")), _source([7], [2]), scope);
    var raw = CompositeInboxFanout.TryExpand(new RawBundle(("Ns.Noted, Asm", "{}"), ("Ns.Noted, Asm", "{}")), _source([7], null), scope);

    await Assert.That(typed.Outcome).IsEqualTo(CompositeInboxFanout.FanoutOutcome.Expanded);
    await Assert.That(typed.Children.Select(c => (c.SourceCommitSequence, c.SourceStreamVersion)))
      .IsEquivalentTo(new (long, long?)[] { (7, 2), (0, null) });
    await Assert.That(raw.Children.Select(c => (c.SourceCommitSequence, c.SourceStreamVersion)))
      .IsEquivalentTo(new (long, long?)[] { (7, null), (0, null) });
  }
}
