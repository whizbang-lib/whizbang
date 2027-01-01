// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// A retry is not a republish: the id of an event a handler emits must be a function of the handling,
/// so a redelivered inbox row re-derives the same ids and the store's primary keys absorb the copy.
/// These tests pin the derivation (which inputs matter, which do not), the layout, that one handling's emissions sort
/// by their ordinals among themselves, and (#2801) that a cascade's nested handlings derive distinct ids whose order is
/// not the cascade's: an id is identity, never a stream position.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/EmissionIdentity.cs</code-under-test>
[Category("Core")]
[Category("Messaging")]
public class EmissionIdentityTests {
  private const string SERVICE = "orders";
  private const string HANDLER = "OrderPlacedHandler";
  private const string TYPE = "Contracts.Orders.OrderPlaced";

  [Test]
  public async Task Derive_SameInputs_ReturnsSameIdAsync() {
    var source = (Guid)TrackedGuid.New();

    var first = EmissionIdentity.Derive(source, SERVICE, HANDLER, TYPE, ordinal: 0);
    var second = EmissionIdentity.Derive(source, SERVICE, HANDLER, TYPE, ordinal: 0);

    await Assert.That(second).IsEqualTo(first)
      .Because("a retry of the same handling must produce the same emission id or the retry becomes a republish");
  }

  [Test]
  public async Task Derive_DifferentOrdinal_ReturnsDifferentIdAsync() {
    var source = (Guid)TrackedGuid.New();

    var zeroth = EmissionIdentity.Derive(source, SERVICE, HANDLER, TYPE, ordinal: 0);
    var first = EmissionIdentity.Derive(source, SERVICE, HANDLER, TYPE, ordinal: 1);

    await Assert.That(first).IsNotEqualTo(zeroth)
      .Because("one handling may emit the same type twice; the two emissions are distinct messages");
  }

  [Test]
  public async Task Derive_DifferentHandler_ReturnsDifferentIdAsync() {
    var source = (Guid)TrackedGuid.New();

    var a = EmissionIdentity.Derive(source, SERVICE, "FirstHandler", TYPE, ordinal: 0);
    var b = EmissionIdentity.Derive(source, SERVICE, "SecondHandler", TYPE, ordinal: 0);

    await Assert.That(b).IsNotEqualTo(a)
      .Because("two handler rows of one message in one service each emit their own events");
  }

  [Test]
  public async Task Derive_NullHandlerVersusNamedHandler_ReturnsDifferentIdAsync() {
    var source = (Guid)TrackedGuid.New();

    var unnamed = EmissionIdentity.Derive(source, SERVICE, handlerName: null, TYPE, ordinal: 0);
    var named = EmissionIdentity.Derive(source, SERVICE, HANDLER, TYPE, ordinal: 0);

    await Assert.That(named).IsNotEqualTo(unnamed);
  }

  [Test]
  public async Task Derive_DifferentService_ReturnsDifferentIdAsync() {
    var source = (Guid)TrackedGuid.New();

    var a = EmissionIdentity.Derive(source, "orders", HANDLER, TYPE, ordinal: 0);
    var b = EmissionIdentity.Derive(source, "billing", HANDLER, TYPE, ordinal: 0);

    await Assert.That(b).IsNotEqualTo(a)
      .Because("two services handling the same message must not collide on the wire");
  }

  [Test]
  public async Task Derive_DifferentEmittedType_ReturnsDifferentIdAsync() {
    var source = (Guid)TrackedGuid.New();

    var a = EmissionIdentity.Derive(source, SERVICE, HANDLER, "Contracts.Orders.OrderPlaced", ordinal: 0);
    var b = EmissionIdentity.Derive(source, SERVICE, HANDLER, "Contracts.Orders.OrderPriced", ordinal: 0);

    await Assert.That(b).IsNotEqualTo(a);
  }

  [Test]
  public async Task Derive_DifferentSource_ReturnsDifferentIdAsync() {
    var a = EmissionIdentity.Derive((Guid)TrackedGuid.New(), SERVICE, HANDLER, TYPE, ordinal: 0);
    var b = EmissionIdentity.Derive((Guid)TrackedGuid.New(), SERVICE, HANDLER, TYPE, ordinal: 0);

    await Assert.That(b).IsNotEqualTo(a);
  }

  [Test]
  public async Task Derive_ResultIsVersion7ShapedWithRfcVariantAsync() {
    var derived = EmissionIdentity.Derive((Guid)TrackedGuid.New(), SERVICE, HANDLER, TYPE, ordinal: 3);

    await Assert.That(derived.Version).IsEqualTo(7)
      .Because("the framework's id value objects accept only time-ordered v7 ids; a derived id must pass the same gate as a minted one");
    var bytes = derived.ToByteArray(bigEndian: true);
    await Assert.That(bytes[8] & 0xC0).IsEqualTo(0x80)
      .Because("the RFC variant bits must be 10xx like every other framework id");
  }

  [Test]
  public async Task Derive_ResultIsAcceptedByTheMessageIdValueObjectAsync() {
    var derived = EmissionIdentity.Derive((Guid)TrackedGuid.New(), SERVICE, HANDLER, TYPE, ordinal: 0);

    var messageId = MessageId.From(derived);

    await Assert.That(messageId.Value).IsEqualTo(derived);
  }

  [Test]
  public async Task Derive_InheritsFirst80BitsOfSourceAsync() {
    var source = (Guid)TrackedGuid.New();
    var derived = EmissionIdentity.Derive(source, SERVICE, HANDLER, TYPE, ordinal: 0);

    var sourceBytes = source.ToByteArray(bigEndian: true);
    var derivedBytes = derived.ToByteArray(bigEndian: true);

    await Assert.That(derivedBytes.AsSpan(0, 10).SequenceEqual(sourceBytes.AsSpan(0, 10))).IsTrue()
      .Because("the derived id keeps its source's millisecond and monotonic counter, so it sorts where its source sorts");
  }

  [Test]
  public async Task Derive_TwoOrdinals_ShareThePrefixAndDifferInTheHashAsync() {
    var source = (Guid)TrackedGuid.New();
    var a = EmissionIdentity.Derive(source, SERVICE, HANDLER, TYPE, ordinal: 0).ToByteArray(bigEndian: true);
    var b = EmissionIdentity.Derive(source, SERVICE, HANDLER, TYPE, ordinal: 1).ToByteArray(bigEndian: true);

    await Assert.That(a.AsSpan(0, 6).SequenceEqual(b.AsSpan(0, 6))).IsTrue();
    await Assert.That(a.AsSpan(6).SequenceEqual(b.AsSpan(6))).IsFalse();
  }

  [Test]
  public async Task Derive_EventsOfConsecutiveCommands_SortInCommandOrderAsync() {
    // Two commands sent back to back on one stream, usually inside one millisecond: the event of the first must be
    // versioned before the event of the second, and versions follow event id order.
    const int count = 5_000;
    var commands = Enumerable.Range(0, count).Select(_ => (Guid)TrackedGuid.New()).ToArray();
    int outOfOrder = 0;

    for (int i = 1; i < count; i++) {
      var earlier = EmissionIdentity.Derive(commands[i - 1], SERVICE, "CreateHandler", "Contracts.Created", ordinal: 0);
      var later = EmissionIdentity.Derive(commands[i], SERVICE, "AddFieldHandler", "Contracts.FieldAdded", ordinal: 0);
      if (later.ToByteArray(bigEndian: true).AsSpan().SequenceCompareTo(earlier.ToByteArray(bigEndian: true)) <= 0) {
        outOfOrder++;
      }
    }

    await Assert.That(outOfOrder).IsEqualTo(0);
  }

  [Test]
  public async Task Derive_EmissionsOfOneHandling_SortInEmissionOrderAsync() {
    // A handler that returns several events for one stream: they must apply in the order it returned them.
    var source = (Guid)TrackedGuid.New();
    var ids = Enumerable.Range(0, 50)
      .Select(ordinal => EmissionIdentity.Derive(source, SERVICE, HANDLER, ordinal % 2 == 0 ? "Contracts.B" : "Contracts.A", ordinal))
      .ToArray();

    var sorted = ids.OrderBy(id => id.ToString("N"), StringComparer.Ordinal).ToArray();

    await Assert.That(sorted.SequenceEqual(ids)).IsTrue();
  }

  /// <summary>
  /// #2801: two nested handlings never derive the same id. A cascade (a root, each event handled by the same service and
  /// handler and emitting the same types, five levels deep) is the shape most likely to collide: every level keeps the
  /// root's prefix and counts its ordinals from zero, so ids of one ordinal differ only in what the canonical string
  /// hashes, and that string names each handling's source in full. Every id is distinct, and none equals the root.
  /// </summary>
  [Test]
  public async Task Derive_ACascadesNestedHandlings_NeverDeriveTheSameIdAsync() {
    var root = (Guid)TrackedGuid.New();
    var all = new List<Guid>();
    var level = new List<Guid> { root };
    for (var depth = 0; depth < 5; depth++) {
      var next = new List<Guid>();
      foreach (var source in level) {
        for (var ordinal = 0; ordinal < 4; ordinal++) {
          next.Add(EmissionIdentity.Derive(source, SERVICE, HANDLER, TYPE, ordinal));
        }
      }
      all.AddRange(next);
      level = next;
    }

    await Assert.That(all.Count).IsEqualTo(4 + 16 + 64 + 256 + 1024);
    await Assert.That(all.Distinct().Count()).IsEqualTo(all.Count)
      .Because("each handling's canonical string names its own source, so no two handlings derive one id");
    await Assert.That(all).DoesNotContain(root);
  }

  /// <summary>
  /// #2801: the order of a cascade's derived ids is not the cascade's. Every level shares the root's first 80 bits, and
  /// two nested handlings' first emissions share the ordinal field too, so they sort by hash bits: no ordering decision
  /// may read them as positions (the stream's versions and its origin's positions decide).
  /// </summary>
  [Test]
  public async Task Derive_NestedHandlingsFirstEmissions_ShareEveryOrderingBit_SoOnlyTheHashOrdersThemAsync() {
    var root = (Guid)TrackedGuid.New();
    var first = EmissionIdentity.Derive(root, SERVICE, HANDLER, TYPE, 0);
    var second = EmissionIdentity.Derive(root, SERVICE, HANDLER, TYPE, 1);
    var childOfFirst = EmissionIdentity.Derive(first, SERVICE, HANDLER, TYPE, 0);
    var childOfSecond = EmissionIdentity.Derive(second, SERVICE, HANDLER, TYPE, 0);

    static string orderingBits(Guid id) => id.ToString("N")[..23];   // the prefix and the ordinal field
    await Assert.That(orderingBits(childOfFirst)).IsEqualTo(orderingBits(childOfSecond))
      .Because("each level keeps the root's prefix and replaces the ordinal with its own, so the two collapse");
    await Assert.That(childOfFirst).IsNotEqualTo(childOfSecond);
  }

  [Test]
  public async Task Derive_EmptySource_ThrowsAsync() {
    await Assert.That(() => EmissionIdentity.Derive(Guid.Empty, SERVICE, HANDLER, TYPE, ordinal: 0))
      .Throws<ArgumentException>()
      .Because("with no source there is no handling to derive from; the caller must mint a fresh id instead");
  }

  [Test]
  public async Task Derive_NegativeOrdinal_ThrowsAsync() {
    await Assert.That(() => EmissionIdentity.Derive((Guid)TrackedGuid.New(), SERVICE, HANDLER, TYPE, ordinal: -1))
      .Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task Derive_NullServiceName_ThrowsAsync() {
    await Assert.That(() => EmissionIdentity.Derive((Guid)TrackedGuid.New(), null!, HANDLER, TYPE, ordinal: 0))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Derive_NullEmittedTypeName_ThrowsAsync() {
    await Assert.That(() => EmissionIdentity.Derive((Guid)TrackedGuid.New(), SERVICE, HANDLER, null!, ordinal: 0))
      .Throws<ArgumentNullException>();
  }

  // ---- EmissionSequence ----

  [Test]
  public async Task Sequence_SameKey_HandsOutConsecutiveOrdinalsFromZeroAsync() {
    var key = new object();

    var first = EmissionSequence.Next(key);
    var second = EmissionSequence.Next(key);
    var third = EmissionSequence.Next(key);

    await Assert.That(first).IsEqualTo(0);
    await Assert.That(second).IsEqualTo(1);
    await Assert.That(third).IsEqualTo(2);
  }

  [Test]
  public async Task Sequence_DifferentKeys_CountIndependentlyAsync() {
    var a = new object();
    var b = new object();

    _ = EmissionSequence.Next(a);
    _ = EmissionSequence.Next(a);
    var fromB = EmissionSequence.Next(b);

    await Assert.That(fromB).IsEqualTo(0)
      .Because("a retry materializes a fresh envelope instance; its sequence must start over so the ids line up");
  }

  [Test]
  public async Task Sequence_NullKey_ThrowsAsync() {
    await Assert.That(() => EmissionSequence.Next(null!)).Throws<ArgumentNullException>();
  }
}
