// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #3216: an ordinary composite's children are received with no origin position, and each one's id is derived from the
/// composite's (its first 80 bits, then the child's ordinal, then a hash). The stream's other events from the same cause
/// are derived ids with the same 80 bits and their own emission ordinal, so the first child's id sorts at random against
/// the event that created the stream. A child never takes its place from its own id: it takes its composite's place,
/// with its ordinal breaking the tie among its siblings. Every id here is built with the real derivations, and the cause
/// is chosen so that the first child's id sorts below the creating event's.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#composite-children</docs>
public class ReplayEventOrderCompositeChildTests {
  private sealed record StreamCreated : IEvent;
  private sealed record LineAdded : IEvent;
  private sealed record StreamRenamed : IEvent;

  private const string SERVICE = "orders";
  private const string HANDLER = "CreateOrderHandler";
  private const string COMPOSITE_TYPE = "Orders.Contracts.LinesAdded, Orders.Contracts";

  private static readonly Guid _origin = Guid.Parse("0199a000-0000-7000-8000-00000000000a");

  /// <summary>
  /// One handling of a cause: it emits the stream's creating event (ordinal 0), then a composite of two children
  /// (ordinal 1), then a rename (ordinal 2). The cause is the first, in a fixed sequence of v7 ids, whose first child sorts
  /// below the creating event.
  /// </summary>
  private sealed record Handling(Guid Cause, Guid Created, Guid Composite, Guid Child0, Guid Child1, Guid Renamed);

  private static Handling _handlingWhoseFirstChildSortsBelowCreation() {
    for (var i = 1; i < 10_000; i++) {
      var cause = Guid.Parse($"0199c000-0000-7000-8000-{i:D12}");
      var created = EmissionIdentity.Derive(cause, SERVICE, HANDLER, TypeNameFormatter.Format(typeof(StreamCreated)), 0);
      var composite = EmissionIdentity.Derive(cause, SERVICE, HANDLER, COMPOSITE_TYPE, 1);
      var renamed = EmissionIdentity.Derive(cause, SERVICE, HANDLER, TypeNameFormatter.Format(typeof(StreamRenamed)), 2);
      var child0 = CompositeChildIdentity.ForChild(composite, 0, typeof(LineAdded));
      var child1 = CompositeChildIdentity.ForChild(composite, 1, typeof(LineAdded));
      if (string.CompareOrdinal(child0.ToString("D"), created.ToString("D")) < 0) {
        return new Handling(cause, created, composite, child0, child1, renamed);
      }
    }
    throw new InvalidOperationException("no cause in the range derives a first child below its creating event");
  }

  private static MessageEnvelope<IEvent> _positioned(Guid id, IEvent payload, long local, long sequence, long version, Guid cause) =>
    new(MessageId.From(id), payload, [_hop(cause)]) {
      LocalStreamVersion = local,
      SourceServiceId = _origin,
      SourceCommitSequence = sequence,
      SourceStreamVersion = version,
    };

  // A child as the receiver stores it: no origin position, its first hop naming the composite it was expanded from (the
  // lineage hop; the slim stored form keeps its causation).
  private static MessageEnvelope<IEvent> _child(Guid id, Guid composite, long local) =>
    new(MessageId.From(id), new LineAdded(), [_hop(composite)]) {
      LocalStreamVersion = local,
      SourceServiceId = _origin,
    };

  private static MessageHop _hop(Guid causation) => new() {
    ServiceInstance = ServiceInstanceInfo.Unknown,
    CausationId = MessageId.From(causation),
  };

  private static async Task _assertOrderAsync(IReadOnlyList<MessageEnvelope<IEvent>> ordered, params Guid[] ids) =>
    await Assert.That(ordered.Select(e => e.MessageId.Value).ToArray())
      .IsEquivalentTo(ids, TUnit.Assertions.Enums.CollectionOrdering.Matching);

  [Test]
  [Arguments(StreamOrderRule.VersionFirst)]
  [Arguments(StreamOrderRule.SequenceFirst)]
  public async Task Order_ACompositeChildWhoseIdSortsBelowTheCreatingEvent_IsFoldedAfterItAsync(StreamOrderRule rule) {
    var h = _handlingWhoseFirstChildSortsBelowCreation();

    var ordered = ReplayEventOrder.Order([
      _positioned(h.Created, new StreamCreated(), local: 1, sequence: 10, version: 1, h.Cause),
      _child(h.Child0, h.Composite, local: 2),
      _child(h.Child1, h.Composite, local: 3)], rule);

    await _assertOrderAsync(ordered, h.Created, h.Child0, h.Child1);
  }

  [Test]
  [Arguments(StreamOrderRule.VersionFirst)]
  [Arguments(StreamOrderRule.SequenceFirst)]
  public async Task Order_CompositeChildren_TakeTheCompositesPlaceAmongItsSiblings_InTheirOrdinalOrderAsync(StreamOrderRule rule) {
    // The origin appended the children where it published the composite: after the creating event, before the rename it
    // emitted next. Received in the reverse order, children first.
    var h = _handlingWhoseFirstChildSortsBelowCreation();

    var ordered = ReplayEventOrder.Order([
      _child(h.Child1, h.Composite, local: 1),
      _child(h.Child0, h.Composite, local: 2),
      _positioned(h.Renamed, new StreamRenamed(), local: 3, sequence: 13, version: 4, h.Cause),
      _positioned(h.Created, new StreamCreated(), local: 4, sequence: 10, version: 1, h.Cause)], rule);

    await _assertOrderAsync(ordered, h.Created, h.Child0, h.Child1, h.Renamed);
  }

  /// <summary>
  /// Only a composite's derived child takes its composite's place. An emission of the same cause without a position (its
  /// first hop names the cause, and it shares the cause's 80 bits) keeps its own id, which already carries its emission
  /// ordinal; so does a child that carries a position, which places it.
  /// </summary>
  [Test]
  [Arguments(StreamOrderRule.VersionFirst)]
  [Arguments(StreamOrderRule.SequenceFirst)]
  public async Task Order_AnEmissionWithoutAPosition_AndAPositionedChild_KeepTheirOwnPlacesAsync(StreamOrderRule rule) {
    var h = _handlingWhoseFirstChildSortsBelowCreation();
    var emitted = new MessageEnvelope<IEvent>(MessageId.From(h.Renamed), new StreamRenamed(), [_hop(h.Cause)]) {
      LocalStreamVersion = 1,
      SourceServiceId = _origin,
    };
    var positionedChild = new MessageEnvelope<IEvent>(MessageId.From(h.Child0), new LineAdded(), [_hop(h.Composite)]) {
      LocalStreamVersion = 2,
      SourceServiceId = _origin,
      SourceCommitSequence = 5,
      SourceStreamVersion = 1,
    };

    var ordered = ReplayEventOrder.Order([
      emitted,
      positionedChild,
      _positioned(h.Created, new StreamCreated(), local: 3, sequence: 10, version: 2, h.Cause)], rule);

    await _assertOrderAsync(ordered, h.Child0, h.Created, h.Renamed);
  }

  [Test]
  public async Task CompositeOf_NamesTheComposite_OnlyForItsDerivedChildAsync() {
    var h = _handlingWhoseFirstChildSortsBelowCreation();

    await Assert.That(ReplayEventOrder.CompositeOf(_child(h.Child0, h.Composite, local: 1))).IsEqualTo(h.Composite);
    await Assert.That(ReplayEventOrder.CompositeOf(_child(h.Child0, h.Cause, local: 1))).IsNull()
      .Because("a first hop naming another message is not the composite the id was derived from");
    await Assert.That(ReplayEventOrder.CompositeOf(new MessageEnvelope<IEvent>(MessageId.From(h.Child0), new LineAdded(), []))).IsNull()
      .Because("no first hop, no composite");
    await Assert.That(ReplayEventOrder.CompositeOf(new MessageEnvelope<IEvent>(MessageId.From(h.Child0), new LineAdded(),
      [new MessageHop { ServiceInstance = ServiceInstanceInfo.Unknown }]))).IsNull()
      .Because("a first hop that names no cause names no composite");
    await Assert.That(ReplayEventOrder.CompositeOf(new MessageEnvelope<IEvent>(MessageId.From(h.Child0), null!, [_hop(h.Composite)]))).IsNull()
      .Because("an event whose payload is not read has no type to derive the id from");
  }
}
