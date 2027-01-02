// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// Tests for the event-upcasting pipeline — the ordered, AOT-safe transform that runs each
/// stored event through registered <see cref="IEventUpcaster"/>s after deserialization and
/// before routing/Apply. Pure (Rule 10): no reflection, no I/O, deterministic.
/// </summary>
public class MessageUpcasterPipelineTests {
  [Test]
  public async Task Apply_WithNoUpcasters_ReturnsEventUnchangedAsync() {
    var pipeline = new MessageUpcasterPipeline([]);
    var original = new OrderV1Event { StreamId = Guid.NewGuid(), Data = "x" };

    var result = pipeline.Apply(original);

    await Assert.That(pipeline.HasAny).IsFalse();
    await Assert.That(result).IsSameReferenceAs(original);
  }

  [Test]
  public async Task Apply_WithMatchingUpcaster_TransformsEventAsync() {
    var pipeline = new MessageUpcasterPipeline([new V1ToV2Upcaster()]);
    var v1 = new OrderV1Event { StreamId = Guid.NewGuid(), Data = "payload" };

    var result = pipeline.Apply(v1);

    await Assert.That(result).IsTypeOf<OrderV2Event>();
    var v2 = (OrderV2Event)result;
    await Assert.That(v2.Data).IsEqualTo("payload");
    await Assert.That(v2.Version).IsEqualTo(2);   // backfilled default
    await Assert.That(v2.StreamId).IsEqualTo(v1.StreamId);
  }

  [Test]
  public async Task Apply_WithNonMatchingUpcaster_LeavesEventUntouchedAsync() {
    var pipeline = new MessageUpcasterPipeline([new V1ToV2Upcaster()]);
    var unrelated = new UnrelatedEvent { StreamId = Guid.NewGuid() };

    var result = pipeline.Apply(unrelated);

    await Assert.That(result).IsSameReferenceAs(unrelated);
  }

  /// <summary>An event whose class holds two versions of its message, at version 2 now.</summary>
  [Attributes.SchemaVersion(2, Reason = "For the upcasters")]
  public sealed record PricedEvent : IEvent {
    /// <summary>The stream.</summary>
    [StreamId] public Guid StreamId { get; init; }
    /// <summary>In cents up to version 1, in whole units since.</summary>
    public decimal Price { get; init; }
  }

  private sealed class CentsToUnits(List<int?> asked) : IEventUpcaster {
    public bool CanUpcast(IEvent storedEvent) => throw new InvalidOperationException("The pipeline asks with the version.");
    public bool CanUpcast(IEvent storedEvent, MessageContractStamp? contract) {
      asked.Add(contract?.Version);
      return storedEvent is PricedEvent && contract?.Version == 1;
    }
    public IEvent Upcast(IEvent storedEvent) => (PricedEvent)storedEvent with { Price = ((PricedEvent)storedEvent).Price / 100 };
  }

  /// <summary>
  /// #3372: one class holds both versions, and nothing in the event says which it is. Asked without the version, the converter
  /// would divide every price, or none.
  /// </summary>
  [Test]
  public async Task Apply_TellsAnUpcasterTheVersion_AndTheNextOneWhatItBecameAsync() {
    var asked = new List<int?>();
    var pipeline = new MessageUpcasterPipeline([new CentsToUnits(asked), new CentsToUnits(asked)]);
    var stored = new PricedEvent { Price = 500 };

    await Assert.That(((PricedEvent)pipeline.Apply(stored, new MessageContractStamp { Version = 1 })).Price).IsEqualTo(5m);
    await Assert.That(asked.ToArray()).IsEquivalentTo(new int?[] { 1, 2 }, TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("what the first made is this build's version, and must not be converted again");
    await Assert.That(pipeline.Apply(stored, new MessageContractStamp { Version = 2 })).IsSameReferenceAs(stored);
    await Assert.That(pipeline.Apply(stored, contract: null)).IsSameReferenceAs(stored).Because("an unknown version is not version 1");
    await Assert.That(pipeline.Apply(stored)).IsSameReferenceAs(stored);
  }

  [Test]
  public async Task Apply_ChainsUpcastersInRegistrationOrder_V1ToV3Async() {
    // Composition: V1->V2 then V2->V3 in a single forward pass.
    var pipeline = new MessageUpcasterPipeline([new V1ToV2Upcaster(), new V2ToV3Upcaster()]);
    var v1 = new OrderV1Event { StreamId = Guid.NewGuid(), Data = "d" };

    var result = pipeline.Apply(v1);

    await Assert.That(result).IsTypeOf<OrderV3Event>();
    await Assert.That(((OrderV3Event)result).Data).IsEqualTo("d");
  }

  [Test]
  public async Task Apply_RegistrationOrderMatters_ReverseOrderStopsAtV2Async() {
    // Registered newest->oldest: the single forward pass can't reach V3 from a V1 input.
    // Documents that upcasters must be registered oldest-shape-first.
    var pipeline = new MessageUpcasterPipeline([new V2ToV3Upcaster(), new V1ToV2Upcaster()]);
    var v1 = new OrderV1Event { StreamId = Guid.NewGuid(), Data = "d" };

    var result = pipeline.Apply(v1);

    await Assert.That(result).IsTypeOf<OrderV2Event>();
  }

  [Test]
  public async Task Apply_RekeyUpcaster_MutatesStreamIdInPlaceAsync() {
    // The re-key shape (RFC): cast to the known concrete type, set [StreamId], return same instance.
    var pipeline = new MessageUpcasterPipeline([new RekeyUpcaster()]);
    var ev = new RekeyableEvent { StreamId = Guid.NewGuid(), SagaId = Guid.NewGuid(), Item = "abc" };
    var newKey = RekeyUpcaster.KeyFor(ev.SagaId, ev.Item);

    var result = pipeline.Apply(ev);

    await Assert.That(result).IsSameReferenceAs(ev);
    await Assert.That(((RekeyableEvent)result).StreamId).IsEqualTo(newKey);
  }

  [Test]
  public async Task Apply_WithNullEvent_ThrowsAsync() {
    var pipeline = new MessageUpcasterPipeline([new V1ToV2Upcaster()]);

    await Assert.That(() => pipeline.Apply(null!)).Throws<ArgumentNullException>();
  }

  // ── type-change input scoping (read-seam / rebuild stream-enumeration widening) ──

  [Test]
  public async Task HasTypeChanges_OnlyWhenAnUpcasterDeclaresSourceAndTargetAsync() {
    await Assert.That(new MessageUpcasterPipeline([]).HasTypeChanges).IsFalse();
    // A type-change upcaster that declares nothing is NOT a contributor (back-compat).
    await Assert.That(new MessageUpcasterPipeline([new V1ToV2Upcaster()]).HasTypeChanges).IsFalse();
    await Assert.That(new MessageUpcasterPipeline([new DeclaringV1ToV2Upcaster()]).HasTypeChanges).IsTrue();
  }

  [Test]
  public async Task ExtraInputTypesFor_TargetRequested_ReturnsSourceTypeAsync() {
    var pipeline = new MessageUpcasterPipeline([new DeclaringV1ToV2Upcaster()]);

    var extra = pipeline.ExtraInputTypesFor([typeof(OrderV2Event)]);

    await Assert.That(extra.Count).IsEqualTo(1);
    await Assert.That(extra[0]).IsEqualTo(typeof(OrderV1Event));
  }

  /// <summary>
  /// The pipeline takes a version 1 event to version 3 through two upcasters, so whoever asks for version 3 has to be given
  /// version 1 events too. One step back, they were left unread.
  /// </summary>
  [Test]
  public async Task ExtraInputTypes_OfAChain_AreEveryTypeItStartsFromAsync() {
    var pipeline = new MessageUpcasterPipeline([new DeclaringV1ToV2Upcaster(), new DeclaringV2ToV3Upcaster()]);
    string[] stored = [TypeNameFormatter.Format(typeof(OrderV1Event)), TypeNameFormatter.Format(typeof(OrderV2Event))];

    await Assert.That(pipeline.ExtraInputTypesFor([typeof(OrderV3Event)])).IsEquivalentTo([typeof(OrderV1Event), typeof(OrderV2Event)]);
    await Assert.That(pipeline.ExtraInputTypeNamesFor([TypeNameFormatter.Format(typeof(OrderV3Event))])).IsEquivalentTo(stored);
    await Assert.That(pipeline.ExtraInputTypesFor([typeof(OrderV2Event), typeof(OrderV3Event)])).IsEquivalentTo([typeof(OrderV1Event)]);
  }

  [Test]
  public async Task ExtraInputTypes_OfUpcastersThatUndoEachOther_EndAsync() {
    var pipeline = new MessageUpcasterPipeline([new DeclaringV1ToV2Upcaster(), new DeclaringV2ToV1Upcaster()]);

    await Assert.That(pipeline.ExtraInputTypesFor([typeof(OrderV2Event)])).IsEquivalentTo([typeof(OrderV1Event)]);
  }

  private sealed class DeclaringV2ToV3Upcaster : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(OrderV2Event)];
    public IReadOnlyList<Type> TargetTypes => [typeof(OrderV3Event)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is OrderV2Event;
    public IEvent Upcast(IEvent storedEvent) => new OrderV3Event { StreamId = ((OrderV2Event)storedEvent).StreamId };
  }

  private sealed class DeclaringV2ToV1Upcaster : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(OrderV2Event)];
    public IReadOnlyList<Type> TargetTypes => [typeof(OrderV1Event)];
    public bool CanUpcast(IEvent storedEvent) => false;
    public IEvent Upcast(IEvent storedEvent) => storedEvent;
  }

  [Test]
  public async Task ExtraInputTypesFor_TargetNotRequested_ReturnsEmptyAsync() {
    var pipeline = new MessageUpcasterPipeline([new DeclaringV1ToV2Upcaster()]);

    // OrderV3Event isn't this upcaster's target → its source isn't pulled in.
    await Assert.That(pipeline.ExtraInputTypesFor([typeof(OrderV3Event)]).Count).IsEqualTo(0);
  }

  [Test]
  public async Task ExtraInputTypesFor_SourceAlreadyRequested_ReturnsEmptyAsync() {
    var pipeline = new MessageUpcasterPipeline([new DeclaringV1ToV2Upcaster()]);

    // Both source and target requested → nothing extra to add.
    await Assert.That(pipeline.ExtraInputTypesFor([typeof(OrderV1Event), typeof(OrderV2Event)]).Count).IsEqualTo(0);
  }

  [Test]
  public async Task ExtraInputTypeNamesFor_TargetRequested_ReturnsSourceNameAsync() {
    var pipeline = new MessageUpcasterPipeline([new DeclaringV1ToV2Upcaster()]);

    var names = pipeline.ExtraInputTypeNamesFor([TypeNameFormatter.Format(typeof(OrderV2Event))]);

    await Assert.That(names.Count).IsEqualTo(1);
    await Assert.That(names[0]).IsEqualTo(TypeNameFormatter.Format(typeof(OrderV1Event)));
  }

  [Test]
  public async Task ExtraInputTypesFor_NoTypeChangeUpcasters_ReturnsEmptyAsync() {
    var pipeline = new MessageUpcasterPipeline([new V1ToV2Upcaster(), new RekeyUpcaster()]);

    await Assert.That(pipeline.ExtraInputTypesFor([typeof(OrderV2Event)]).Count).IsEqualTo(0);
  }

  private sealed class Inquiry;

  /// <summary>Only events and commands have upcasters: anything else a service receives is handled as it was sent.</summary>
  [Test]
  public async Task ApplyToReceived_ConvertsAnEvent_AndLeavesWhatIsNeitherAnEventNorACommandAsItIsAsync() {
    var pipeline = new MessageUpcasterPipeline([new V1ToV2Upcaster()]);
    var inquiry = new Inquiry();

    await Assert.That(pipeline.ApplyToReceived(inquiry, new MessageContractStamp { Version = 2 })).IsSameReferenceAs(inquiry);
    await Assert.That(pipeline.ApplyToReceived(new OrderV1Event { StreamId = Guid.NewGuid(), Data = "x" }, contract: null)).IsTypeOf<OrderV2Event>();
  }

  /// <summary>#2837: the receive gate asks what a stored name can become, through as many declared type changes as it takes.</summary>
  [Test]
  public async Task TypeNamesMadeFrom_AreWhatTheDeclaredTypeChangesLeadTo_AndNoneWithoutAnyAsync() {
    var (v1, v2, v3) = (TypeNameFormatter.Format(typeof(OrderV1Event)), TypeNameFormatter.Format(typeof(OrderV2Event)), TypeNameFormatter.Format(typeof(OrderV3Event)));
    var chain = new MessageUpcasterPipeline([new DeclaringV1ToV2Upcaster(), new DeclaringV2ToV3Upcaster()]);

    await Assert.That(chain.TypeNamesMadeFrom(v1)).IsEquivalentTo([v2, v3]);
    await Assert.That(chain.TypeNamesMadeFrom(v2)).IsEquivalentTo([v3]);
    await Assert.That(chain.TypeNamesMadeFrom(v3)).IsEmpty();
    await Assert.That(new MessageUpcasterPipeline([new V1ToV2Upcaster()]).TypeNamesMadeFrom(v1)).IsEmpty()
      .Because("an upcaster that declares no type change says nothing of what a name becomes");
    await Assert.That(new MessageUpcasterPipeline([]).TypeNamesMadeFrom(v1)).IsEmpty();
  }

  private sealed class Declares(Type source, Type target) : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [source];
    public IReadOnlyList<Type> TargetTypes => [target];
    public bool CanUpcast(IEvent storedEvent) => false;
    public IEvent Upcast(IEvent storedEvent) => storedEvent;
  }

  /// <summary>
  /// What an upcaster reads is subscribed to as handled in the namespace its own type is in, and a type with no namespace is
  /// in none. A type the service handles for itself is listed once, by its own handler.
  /// </summary>
  [Test]
  public async Task SourcesOfHandled_AreHandledInTheirOwnNamespace_UnlessTheyAreHandledAlreadyAsync() {
    const string taken = "Whizbang.Core.Tests.Messaging.PaymentTaken";
    var received = new HandledMessageInfo("Whizbang.Core.Tests.Messaging.PaymentReceived", "payments", Whizbang.Core.Routing.MessageKind.Event);
    var pipeline = new MessageUpcasterPipeline([
      new Declares(typeof(PaymentTaken), typeof(PaymentReceived)), new Declares(typeof(GlobalNamespaceCoverageCommand), typeof(PaymentReceived))]);

    var sources = pipeline.SourcesOfHandled([received]).ToList();
    var whenOneIsHandled = pipeline.SourcesOfHandled([received, received with { MessageTypeName = taken }]).ToList();

    await Assert.That(sources).IsEquivalentTo([
      received with { MessageTypeName = taken, ContractNamespace = "whizbang.core.tests.messaging" },
      received with { MessageTypeName = nameof(GlobalNamespaceCoverageCommand), ContractNamespace = "" }]);
    await Assert.That(whenOneIsHandled).IsEquivalentTo([received with { MessageTypeName = nameof(GlobalNamespaceCoverageCommand), ContractNamespace = "" }]);
    await Assert.That(pipeline.SourcesOfHandled([])).IsEmpty().Because("nothing here handles what they become");
  }

  // ── test events (each carries [StreamId] to satisfy WHIZ009) ──
#pragma warning disable WHIZ009
  public record OrderV1Event : IEvent {
    [StreamId] public Guid StreamId { get; set; }
    public string Data { get; set; } = string.Empty;
  }

  public record OrderV2Event : IEvent {
    [StreamId] public Guid StreamId { get; set; }
    public string Data { get; set; } = string.Empty;
    public int Version { get; set; }
  }

  public record OrderV3Event : IEvent {
    [StreamId] public Guid StreamId { get; set; }
    public string Data { get; set; } = string.Empty;
  }

  public record UnrelatedEvent : IEvent {
    [StreamId] public Guid StreamId { get; set; }
  }

  public record RekeyableEvent : IEvent {
    [StreamId] public Guid StreamId { get; set; }
    public Guid SagaId { get; set; }
    public string Item { get; set; } = string.Empty;
  }
#pragma warning restore WHIZ009

  // ── test upcasters ──
  private sealed class V1ToV2Upcaster : IEventUpcaster {
    public bool CanUpcast(IEvent storedEvent) => storedEvent is OrderV1Event;
    public IEvent Upcast(IEvent storedEvent) {
      var v1 = (OrderV1Event)storedEvent;
      return new OrderV2Event { StreamId = v1.StreamId, Data = v1.Data, Version = 2 };
    }
  }

  // Same transform as V1ToV2Upcaster but DECLARES its source/target types, opting into the
  // read-seam / stream-enumeration widening for foreign inputs.
  private sealed class DeclaringV1ToV2Upcaster : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(OrderV1Event)];
    public IReadOnlyList<Type> TargetTypes => [typeof(OrderV2Event)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is OrderV1Event;
    public IEvent Upcast(IEvent storedEvent) {
      var v1 = (OrderV1Event)storedEvent;
      return new OrderV2Event { StreamId = v1.StreamId, Data = v1.Data, Version = 2 };
    }
  }

  private sealed class V2ToV3Upcaster : IEventUpcaster {
    public bool CanUpcast(IEvent storedEvent) => storedEvent is OrderV2Event;
    public IEvent Upcast(IEvent storedEvent) {
      var v2 = (OrderV2Event)storedEvent;
      return new OrderV3Event { StreamId = v2.StreamId, Data = v2.Data };
    }
  }

  private sealed class RekeyUpcaster : IEventUpcaster {
    public static Guid KeyFor(Guid sagaId, string item) =>
      new(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"{sagaId:N}:{item}"))[..16]);
    public bool CanUpcast(IEvent storedEvent) => storedEvent is RekeyableEvent;
    public IEvent Upcast(IEvent storedEvent) {
      var e = (RekeyableEvent)storedEvent;
      e.StreamId = KeyFor(e.SagaId, e.Item);
      return e;
    }
  }
}
