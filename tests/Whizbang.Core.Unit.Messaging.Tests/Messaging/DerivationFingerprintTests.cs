// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2832: a derived id carries a fingerprint of the inputs it was derived from, so a store that finds the id already
/// written can tell a retry (the same inputs, a silent no-op) from a collision (other inputs that happened to derive the
/// same id, which is refused). The fingerprint is 32 bits of the derivation's own SHA-256 that the id does not use, so it
/// costs no second hash and is independent of the id's 36 hash bits.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/DerivedIdentity.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/DerivationFingerprints.cs</code-under-test>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
[Category("Core")]
[Category("Messaging")]
public class DerivationFingerprintTests {
  private static int _expected(string canonical) {
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
    return BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(5, 4));
  }

  [Test]
  public async Task FromCanonical_TheFingerprintIsTheHashBytesTheIdDoesNotUseAsync() {
    var source = (Guid)TrackedGuid.New();

    DerivedIdentity.FromCanonical(source, 1, "whizbang.test\ncanonical", out var fingerprint);

    await Assert.That(fingerprint).IsEqualTo(_expected("whizbang.test\ncanonical"))
      .Because("the id takes the hash's first 36 bits (byte 0's low nibble and bytes 1 to 4); the fingerprint takes bytes 5 to 8");
  }

  [Test]
  public async Task FromCanonical_WithAFingerprint_DerivesTheSameIdAsWithoutAsync() {
    var source = (Guid)TrackedGuid.New();

    var withFingerprint = DerivedIdentity.FromCanonical(source, 7, "c", out _);

    await Assert.That(withFingerprint).IsEqualTo(DerivedIdentity.FromCanonical(source, 7, "c"))
      .Because("the fingerprint rides beside the id; the id every stored copy is keyed by must not change");
  }

  [Test]
  public async Task FromCanonical_OtherInputs_AnotherFingerprint_TheSameInputs_TheSameOneAsync() {
    var source = (Guid)TrackedGuid.New();

    DerivedIdentity.FromCanonical(source, 0, "handler-a", out var a);
    DerivedIdentity.FromCanonical(source, 0, "handler-b", out var b);
    DerivedIdentity.FromCanonical(source, 0, "handler-a", out var again);

    await Assert.That(a).IsNotEqualTo(b);
    await Assert.That(again).IsEqualTo(a).Because("a retry re-derives the same inputs, so it must read as the same emission");
  }

  [Test]
  public async Task EmissionIdentity_TheFingerprintedDerivation_IsThePublicOne_WithItsCanonicalsFingerprintAsync() {
    var source = (Guid)TrackedGuid.New();

    var id = EmissionIdentity.Derive(source, "orders", "OrderHandler", "Orders.Placed", 2, out var fingerprint);

    await Assert.That(id).IsEqualTo(EmissionIdentity.Derive(source, "orders", "OrderHandler", "Orders.Placed", 2));
    await Assert.That(fingerprint).IsEqualTo(
      _expected($"whizbang.emission.v2\n{source:N}\norders\nOrderHandler\nOrders.Placed\n2"));
  }

  [Test]
  public async Task EmissionIdentity_NoHandler_HashesAnEmptyHandlerAsync() {
    var source = (Guid)TrackedGuid.New();

    EmissionIdentity.Derive(source, "orders", null, "Orders.Placed", 0, out var fingerprint);

    await Assert.That(fingerprint).IsEqualTo(_expected($"whizbang.emission.v2\n{source:N}\norders\n\nOrders.Placed\n0"));
  }

  [Test]
  public async Task SentMessageIdentity_TheFingerprintedDerivation_IsThePublicOne_WithItsCanonicalsFingerprintAsync() {
    var cause = (Guid)TrackedGuid.New();

    var id = SentMessageIdentity.Derive(cause, "orders", null, "Orders.Ship", 3, out var fingerprint);

    await Assert.That(id).IsEqualTo(SentMessageIdentity.Derive(cause, "orders", null, "Orders.Ship", 3));
    await Assert.That(fingerprint).IsEqualTo(
      _expected($"whizbang.sent-message.in-handling.v1\n{cause:N}\norders\n\nOrders.Ship\n3"));
  }

  [Test]
  public async Task CompositeChildIdentity_TheProducerAndTheReceiver_DeriveOneIdAndOneFingerprintAsync() {
    var composite = (Guid)TrackedGuid.New();
    var wireName = TypeNameFormatter.Format(typeof(DerivationFingerprintProbe));

    var atProducer = CompositeChildIdentity.ForChild(composite, 4, typeof(DerivationFingerprintProbe), out var producerFingerprint);
    var atReceiver = CompositeChildIdentity.ForChild(composite, 4, wireName, out var receiverFingerprint);

    await Assert.That(atProducer).IsEqualTo(CompositeChildIdentity.ForChild(composite, 4, typeof(DerivationFingerprintProbe)));
    await Assert.That(atReceiver).IsEqualTo(atProducer);
    await Assert.That(receiverFingerprint).IsEqualTo(producerFingerprint)
      .Because("the producer's local copy and every receiver's copy of a child are one emission");
    await Assert.That(producerFingerprint).IsEqualTo(
      _expected($"whizbang.composite-child.v2\n{composite:N}\n4\n{CompositeChildIdentity.HashedTypeName(wireName)}"));
  }

  // ---- the registry: from the id's derivation to the envelope that stores it ----

  [Test]
  public async Task Of_TheIdRecordedForAMessage_ReturnsItsFingerprintAsync() {
    var message = new DerivationFingerprintProbe("a");
    var id = (Guid)TrackedGuid.New();

    DerivationFingerprints.Record(message, id, 42);

    await Assert.That(DerivationFingerprints.Of(message, id)).IsEqualTo(42);
  }

  [Test]
  public async Task Of_AnotherIdOfTheSameMessage_HasNoneAsync() {
    var message = new DerivationFingerprintProbe("a");
    DerivationFingerprints.Record(message, (Guid)TrackedGuid.New(), 42);

    await Assert.That(DerivationFingerprints.Of(message, (Guid)TrackedGuid.New())).IsNull()
      .Because("an id the message was given some other way (minted, preset, carried) was not derived here");
  }

  [Test]
  public async Task Of_AMessageGivenTwoIds_KeepsEachIdsOwnFingerprintAsync() {
    var message = new DerivationFingerprintProbe("published twice");
    var first = (Guid)TrackedGuid.New();
    var second = (Guid)TrackedGuid.New();

    DerivationFingerprints.Record(message, first, 1);
    DerivationFingerprints.Record(message, second, 2);

    await Assert.That(DerivationFingerprints.Of(message, first)).IsEqualTo(1);
    await Assert.That(DerivationFingerprints.Of(message, second)).IsEqualTo(2);
  }

  [Test]
  public async Task Of_AMessageNothingWasRecordedFor_OrNoMessage_HasNoneAsync() {
    var id = (Guid)TrackedGuid.New();

    await Assert.That(DerivationFingerprints.Of(new DerivationFingerprintProbe("never"), id)).IsNull();
    await Assert.That(DerivationFingerprints.Of(null, id)).IsNull();
  }

  [Test]
  public async Task Record_TheSameIdAgain_KeepsOneEntryAsync() {
    var message = new DerivationFingerprintProbe("retried in one process");
    var id = (Guid)TrackedGuid.New();

    DerivationFingerprints.Record(message, id, 5);
    DerivationFingerprints.Record(message, id, 5);

    await Assert.That(DerivationFingerprints.Of(message, id)).IsEqualTo(5);
  }
}

/// <summary>A message instance for the fingerprint registry; a class, so the registry can key it by reference.</summary>
public sealed record DerivationFingerprintProbe(string Name);
