// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// A composite's children get ids derived from the composite's own id, the child's ordinal and its type,
/// so expanding the same composite twice (a re-offer whose first expansion is still committing, or a
/// second instance after a lease lapsed) produces the same rows and the inbox primary key absorbs the
/// repeat (#737). Fresh ids per expansion were how one composite landed fifteen copies of its inner events.
/// </summary>
/// <docs>fundamentals/messaging/composite-events#deterministic-child-ids</docs>
[Category("Unit")]
public class CompositeChildIdentityTests {
  private static readonly Guid _composite = Guid.CreateVersion7();
  private const string TYPE = "Contracts.Job.RowAddedEvent, Contracts";

  [Test]
  public async Task Derive_SameInputs_ProduceTheSameIdAsync() {
    var first = CompositeChildIdentity.Derive(_composite, 3, TYPE);
    var second = CompositeChildIdentity.Derive(_composite, 3, TYPE);

    await Assert.That(second).IsEqualTo(first)
      .Because("a second expansion of the same composite must mint the same child id, or the inbox cannot recognize the repeat");
  }

  [Test]
  public async Task Derive_DifferentOrdinals_ProduceDifferentIdsAsync() {
    await Assert.That(CompositeChildIdentity.Derive(_composite, 0, TYPE))
      .IsNotEqualTo(CompositeChildIdentity.Derive(_composite, 1, TYPE))
      .Because("two children of one composite are two rows");
  }

  [Test]
  public async Task Derive_DifferentTypes_ProduceDifferentIdsAsync() {
    await Assert.That(CompositeChildIdentity.Derive(_composite, 0, TYPE))
      .IsNotEqualTo(CompositeChildIdentity.Derive(_composite, 0, "Contracts.Job.RowRemovedEvent, Contracts"));
  }

  [Test]
  public async Task Derive_DifferentComposites_ProduceDifferentIdsAsync() {
    await Assert.That(CompositeChildIdentity.Derive(_composite, 0, TYPE))
      .IsNotEqualTo(CompositeChildIdentity.Derive(Guid.CreateVersion7(), 0, TYPE))
      .Because("the same inner event delivered by two different composites is two deliveries; only a repeat of one composite is a repeat");
  }

  [Test]
  public async Task Derive_IsVersion7WithTheRfcVariant_AndKeepsTheCompositesTimePrefixAsync() {
    var id = CompositeChildIdentity.Derive(_composite, 7, TYPE);
    var bytes = id.ToByteArray(bigEndian: true);
    var source = _composite.ToByteArray(bigEndian: true);
    var version = bytes[6] >> 4;
    var variant = bytes[8] >> 6;
    var sameTimePrefix = bytes.AsSpan(0, 10).SequenceEqual(source.AsSpan(0, 10));

    await Assert.That(version).IsEqualTo(7).Because("consumers that require time-ordered ids accept a derived id like a minted one");
    await Assert.That(variant).IsEqualTo(0b10).Because("RFC 9562 variant");
    await Assert.That(sameTimePrefix).IsTrue()
      .Because("the child keeps its composite's millisecond and counter, so it sorts where its composite sorts");
  }

  [Test]
  public async Task Derive_ChildrenSortInTheirOrderWithinTheCompositeAsync() {
    // Children of one composite that land on one stream must apply in the order the composite lists them.
    var ids = Enumerable.Range(0, 100).Select(i => CompositeChildIdentity.Derive(_composite, i, i % 3 == 0 ? "Z.Type" : TYPE)).ToArray();

    var sorted = ids.OrderBy(id => id.ToString("N"), StringComparer.Ordinal).ToArray();

    await Assert.That(sorted.SequenceEqual(ids)).IsTrue();
  }

  [Test]
  public async Task Derive_ChildrenOfConsecutiveComposites_SortInCompositeOrderAsync() {
    var first = (Guid)TrackedGuid.New();
    var second = (Guid)TrackedGuid.New();

    var lastChildOfFirst = CompositeChildIdentity.Derive(first, 99, TYPE);
    var firstChildOfSecond = CompositeChildIdentity.Derive(second, 0, TYPE);

    await Assert.That(string.CompareOrdinal(firstChildOfSecond.ToString("N"), lastChildOfFirst.ToString("N"))).IsGreaterThan(0);
  }

  [Test]
  public async Task Derive_RejectsAnEmptyCompositeIdAsync() {
    await Assert.That(() => CompositeChildIdentity.Derive(Guid.Empty, 0, TYPE)).Throws<ArgumentException>();
  }

  [Test]
  public async Task Derive_RejectsANegativeOrdinalAsync() {
    await Assert.That(() => CompositeChildIdentity.Derive(_composite, -1, TYPE)).Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task Derive_RejectsAMissingTypeNameAsync() {
    await Assert.That(() => CompositeChildIdentity.Derive(_composite, 0, null!)).Throws<ArgumentNullException>();
  }

  private sealed record ProbeChild : IEvent;
  private sealed record OtherChild : IEvent;

  /// <summary>
  /// #3216: a stored event is recognized as a composite's child exactly when its id is the id the receiver derives from
  /// the composite, the ordinal its id carries and its type. An emission of the same cause (same 80 bits), another type,
  /// another composite, an empty composite and a child past the saturated ordinal are not.
  /// </summary>
  [Test]
  public async Task IsDerivedChild_TheIdForChildDerives_IsRecognized_AndNothingElseAsync() {
    // #3216: 4095 is the saturated field, recognized by the composite's prefix whatever the type (its own test below).
    foreach (var ordinal in new[] { 0, 1, 17, 4094 }) {
      var child = CompositeChildIdentity.ForChild(_composite, ordinal, typeof(ProbeChild));
      await Assert.That(CompositeChildIdentity.IsDerivedChild(child, _composite, typeof(ProbeChild))).IsTrue()
        .Because($"ordinal {ordinal}: the derivation is recognized from the ordinal the id carries");
      await Assert.That(CompositeChildIdentity.IsDerivedChild(child, _composite, typeof(OtherChild))).IsFalse()
        .Because("another type derives another id");
      await Assert.That(CompositeChildIdentity.IsDerivedChild(child, Guid.CreateVersion7(), typeof(ProbeChild))).IsFalse()
        .Because("another composite derives another id");
    }
    var emission = EmissionIdentity.Derive(_composite, "svc", "H", TypeNameFormatter.Format(typeof(ProbeChild)), 0);
    await Assert.That(CompositeChildIdentity.IsDerivedChild(emission, _composite, typeof(ProbeChild))).IsFalse()
      .Because("an emission of the same cause shares its 80 bits and is no child");
    await Assert.That(CompositeChildIdentity.IsDerivedChild(
      CompositeChildIdentity.ForChild(_composite, 0, typeof(ProbeChild)), Guid.Empty, typeof(ProbeChild))).IsFalse();
    await Assert.That(CompositeChildIdentity.IsDerivedChild(
      CompositeChildIdentity.ForChild(_composite, 0, typeof(ProbeChild)), _composite, null)).IsFalse();
    await Assert.That(CompositeChildIdentity.IsDerivedChild(
      CompositeChildIdentity.ForChild(_composite, 5000, typeof(ProbeChild)), _composite, typeof(ProbeChild))).IsTrue()
      .Because("past ordinal 4095 the id carries the saturated field and the composite's prefix, which recognize it (#3216)");
  }

  /// <summary>
  /// #3216, children derived before #2266: their ids hashed the child's type name as the deriving path rendered it, the
  /// assembly version included (<see cref="CompositeChildIdentity.LegacyForChild"/>). No store keeps that rendering (the
  /// stored type is version-free, and the slim stored form keeps no causation type), so the hash cannot be recomputed from
  /// what is stored: two builds render two names and derive two ids, neither of them the version-free derivation. Without
  /// the hash, what is left (the composite's prefix, the ordinal field, a first hop naming the cause) is exactly what an
  /// ordinary emission of a handling of that cause carries, so recognizing such a child by it would move an older
  /// producer's emissions to their cause's place. Such a child is therefore not recognized and keeps its own id's place,
  /// until the origin position fill places it by its correspondence with the origin's copy (#2962) and gives it a position.
  /// </summary>
  [Test]
  public async Task IsDerivedChild_AChildDerivedBefore2266_IsNotRecognized_AndNothingStoredCanTellItFromAnEmissionAsync() {
    const string versionFree = "Orders.Contracts.LineAdded, Orders.Contracts";
    const string builtAsOne = "Orders.Contracts.LineAdded, Orders.Contracts, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
    const string builtAsTwo = "Orders.Contracts.LineAdded, Orders.Contracts, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null";
    var legacy = CompositeChildIdentity.LegacyForChild(_composite, 0, builtAsOne);
    var emission = EmissionIdentity.Derive(_composite, "svc", "H", versionFree, 0);

    await Assert.That(CompositeChildIdentity.IsDerivedChild(legacy, _composite, typeof(ProbeChild))).IsFalse();
    await Assert.That(legacy).IsNotEqualTo(CompositeChildIdentity.ForChild(_composite, 0, versionFree))
      .Because("the stored, version-free name derives another id");
    await Assert.That(legacy).IsNotEqualTo(CompositeChildIdentity.LegacyForChild(_composite, 0, builtAsTwo))
      .Because("each build's rendering derives its own id, and the store kept none of them");
    await Assert.That(legacy.ToString("N")[..23]).IsEqualTo(emission.ToString("N")[..23])
      .Because("the prefix and the ordinal field are an emission's too: only the hash told them apart");
  }

  /// <summary>
  /// #3216: a composite's child without a position is placed by its composite's id raised to the top of the composite's
  /// ordinal: its first 92 bits (prefix and ordinal field), every hash bit set. So it sorts after every id that shares the
  /// composite's prefix and ordinal (the creating event a nested composite shares them with) and before the next ordinal.
  /// </summary>
  [Test]
  public async Task PlaceOf_IsTheCompositesPrefixAndOrdinal_WithEveryHashBitSetAsync() {
    var cause = Guid.Parse("0199c000-0000-7000-8000-000000003216");
    var created = EmissionIdentity.Derive(cause, "svc", "H", "Ns.Created, Asm", 0);
    var nested = EmissionIdentity.Derive(created, "svc", "CreatedHandler", "Ns.Composite, Asm", 0);
    var next = EmissionIdentity.Derive(cause, "svc", "H", "Ns.Renamed, Asm", 1);

    var place = CompositeChildIdentity.PlaceOf(nested);

    await Assert.That(place.ToString("N")).IsEqualTo(nested.ToString("N")[..23] + "fffffffff");
    await Assert.That(string.CompareOrdinal(place.ToString("D"), created.ToString("D"))).IsGreaterThan(0)
      .Because("the creating event shares the nested composite's prefix and ordinal, and its hash can never reach every bit set");
    await Assert.That(string.CompareOrdinal(place.ToString("D"), next.ToString("D"))).IsLessThan(0)
      .Because("the next ordinal sorts above the whole of this one");
  }

  /// <summary>
  /// #3216: a child past ordinal 4095 carries the saturated ordinal field, so its hash cannot be recomputed without its true
  /// ordinal. It is recognized by its composite's prefix and the saturated field alone, for every ordinal from 4095 on and
  /// whatever its type; an id under another prefix, below the saturated field, or with no type is not.
  /// </summary>
  [Test]
  public async Task IsDerivedChild_PastTheSaturatedOrdinal_IsRecognizedByItsCompositesPrefixAsync() {
    foreach (var ordinal in new[] { 4095, 4096, 5000, 9999 }) {
      var child = CompositeChildIdentity.ForChild(_composite, ordinal, typeof(ProbeChild));
      await Assert.That(CompositeChildIdentity.IsDerivedChild(child, _composite, typeof(ProbeChild))).IsTrue();
      await Assert.That(CompositeChildIdentity.IsDerivedChild(child, _composite, typeof(OtherChild))).IsTrue()
        .Because("past the field the hash is not recomputed, so the type does not decide");
      await Assert.That(CompositeChildIdentity.IsDerivedChild(child, Guid.CreateVersion7(), typeof(ProbeChild))).IsFalse()
        .Because("another composite's prefix is not this one's");
      await Assert.That(CompositeChildIdentity.IsDerivedChild(child, _composite, null)).IsFalse();
    }
    await Assert.That(CompositeChildIdentity.IsDerivedChild(
      CompositeChildIdentity.ForChild(_composite, 4094, typeof(ProbeChild)), _composite, typeof(OtherChild))).IsFalse()
      .Because("below the saturated field the hash decides");
  }

  /// <summary>
  /// KNOWN LIMIT, not wanted behavior (#3501): at the saturated ordinal field the recognition accepts the 80-bit prefix
  /// alone, and an ordinary emission of a handling shares its handled message's 80 bits. Since a returned message's first
  /// hop names the handled message as its cause, an ordinary event that is the 4,096th or later emission of one handling
  /// (ordinal 4095 and up) is taken for a composite child of the handled message, and, when it arrives with no origin
  /// position, is placed at that message's place. Its neighbor at ordinal 4094 is not. Closing this means changing the
  /// recognition (and its SQL twin, with a migration), which is a change of its own; this test states the limit exactly
  /// so that change has something to flip.
  /// </summary>
  /// <docs>fundamentals/event-store/origin-version-order#a-child-is-recognized-by-its-derived-id</docs>
  [Test]
  public async Task IsDerivedChild_KnownLimit_AnOrdinaryEmissionAtTheSaturatedOrdinal_IsTakenForAChildOfItsCauseAsync() {
    var typeName = TypeNameFormatter.Format(typeof(ProbeChild));
    var saturated = EmissionIdentity.Derive(_composite, "service", "handler", typeName, 4095);
    var past = EmissionIdentity.Derive(_composite, "service", "handler", typeName, 4096);
    var neighbor = EmissionIdentity.Derive(_composite, "service", "handler", typeName, 4094);

    await Assert.That(CompositeChildIdentity.IsDerivedChild(saturated, _composite, typeof(ProbeChild))).IsTrue()
      .Because("known limit: the emission is no composite child, but at the saturated field the prefix alone decides");
    await Assert.That(CompositeChildIdentity.IsDerivedChild(past, _composite, typeof(ProbeChild))).IsTrue()
      .Because("known limit: every emission from the 4,096th on carries the saturated field");
    await Assert.That(CompositeChildIdentity.IsDerivedChild(neighbor, _composite, typeof(ProbeChild))).IsFalse()
      .Because("below the saturated field the hash decides, and an emission's hash is not a child's");
  }
}
