// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// <see cref="DerivedIdCollisionRefusal"/> turns the store's derived-id collision (SQLSTATE <c>WHD01</c>, migration 927)
/// into <see cref="DerivedIdCollisionException"/>, counts it, and lets every other failure through unchanged (#2832). The
/// store's wording is built in SQL, so these tests feed the translator that wording and the shapes it must survive.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DerivedIdCollisionRefusal.cs</code-under-test>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
[NotInParallel(nameof(DerivedIdCollisionRefusalTests))]
public class DerivedIdCollisionRefusalTests {
  private static readonly Guid _id = Guid.Parse("0199f0a1-0000-7000-8000-000000000001");
  private const string STORED = "Orders.Placed, Orders";
  private const string REFUSED = "Orders.Shipped, Orders";

  private static PostgresException _refusal(string message) =>
    new(message, "ERROR", "ERROR", DerivedIdCollisionRefusal.SQL_STATE);

  private static string _wording(string stored, string storedFingerprint, string refused, string refusedFingerprint) =>
    $"Derived id {_id} is already stored for another emission: stored {stored} (derivation {storedFingerprint}), "
    + $"refused {refused} (derivation {refusedFingerprint}).";

  [Test]
  public async Task RunAsync_TheStoreRefusesACollision_ThrowsWithTheIdBothTypesAndBothFingerprintsAsync() {
    var refusal = _refusal(_wording(STORED, "-17", REFUSED, "2049"));

    var thrown = await Assert.That(async () => await DerivedIdCollisionRefusal.RunAsync(() => throw refusal))
      .Throws<DerivedIdCollisionException>();

    await Assert.That(thrown!.MessageId).IsEqualTo(_id);
    await Assert.That(thrown.StoredMessageType).IsEqualTo(STORED);
    await Assert.That(thrown.RefusedMessageType).IsEqualTo(REFUSED);
    await Assert.That(thrown.StoredFingerprint).IsEqualTo(-17);
    await Assert.That(thrown.RefusedFingerprint).IsEqualTo(2049);
    await Assert.That(thrown.Message).IsEqualTo(refusal.MessageText);
    await Assert.That(thrown.InnerException).IsSameReferenceAs(refusal);
  }

  [Test]
  public async Task RunAsync_ACollision_IsCountedAsync() {
    var counted = 0L;
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Name == DerivedIdCollisionRefusal.METER_NAME
            && instrument.Name == DerivedIdCollisionRefusal.COLLISIONS_INSTRUMENT_NAME) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref counted, value));
    listener.Start();

    await Assert.That(async () => await DerivedIdCollisionRefusal.RunAsync(
      () => throw _refusal(_wording(STORED, "1", REFUSED, "2")))).Throws<DerivedIdCollisionException>();

    await Assert.That(Interlocked.Read(ref counted)).IsEqualTo(1L)
      .Because("a refused collision is the operator's signal that two emissions derived one id; it must be counted");
  }

  [Test]
  public async Task RunAsync_AStoreThatSucceeds_ReturnsAsync() {
    var ran = false;

    await DerivedIdCollisionRefusal.RunAsync(() => {
      ran = true;
      return Task.CompletedTask;
    });

    await Assert.That(ran).IsTrue();
  }

  [Test]
  public async Task RunAsync_AnyOtherFailure_PropagatesUnchangedAsync() {
    var other = new PostgresException("deadlock", "ERROR", "ERROR", "40P01");

    var thrown = await Assert.That(async () => await DerivedIdCollisionRefusal.RunAsync(() => throw other))
      .Throws<PostgresException>();

    await Assert.That(thrown).IsSameReferenceAs(other);
  }

  [Test]
  public async Task ToException_AWordingFromAnotherStoreVersion_KeepsTheMessage_AndLeavesTheFieldsEmptyAsync() {
    var refusal = _refusal("a derived id collided");

    var exception = DerivedIdCollisionRefusal.ToException(refusal);

    await Assert.That(exception.Message).IsEqualTo("a derived id collided");
    await Assert.That(exception.MessageId).IsEqualTo(Guid.Empty);
    await Assert.That(exception.StoredMessageType).IsNull();
    await Assert.That(exception.RefusedMessageType).IsNull();
    await Assert.That(exception.StoredFingerprint).IsNull();
    await Assert.That(exception.RefusedFingerprint).IsNull();
  }

  [Test]
  public async Task ToException_AWordingCutShortAfterTheStoredType_KeepsWhatItCarriesAsync() {
    var refusal = _refusal($"Derived id {_id} is already stored for another emission: stored {STORED} (derivation -3)");

    var exception = DerivedIdCollisionRefusal.ToException(refusal);

    await Assert.That(exception.MessageId).IsEqualTo(_id);
    await Assert.That(exception.StoredMessageType).IsNull()
      .Because("without the refused half the wording cannot be split safely; the message keeps all of it");
  }

  [Test]
  public async Task ToException_AFingerprintThatIsNotANumber_ReadsAsNoneAsync() {
    var exception = DerivedIdCollisionRefusal.ToException(_refusal(_wording(STORED, "none", REFUSED, "7")));

    await Assert.That(exception.StoredFingerprint).IsNull();
    await Assert.That(exception.RefusedFingerprint).IsEqualTo(7);
    await Assert.That(exception.StoredMessageType).IsEqualTo(STORED);
  }

  [Test]
  public async Task ToException_HalvesWithoutAFingerprint_KeepTheirTypes_AndAnUnfinishedEndingIsKeptAsync() {
    var exception = DerivedIdCollisionRefusal.ToException(_refusal(
      $"Derived id {_id} is already stored for another emission: stored {STORED}), refused {REFUSED} (derivation 5"));

    await Assert.That(exception.StoredMessageType).IsEqualTo(STORED);
    await Assert.That(exception.StoredFingerprint).IsNull();
    await Assert.That(exception.RefusedMessageType).IsEqualTo(REFUSED);
    await Assert.That(exception.RefusedFingerprint).IsEqualTo(5);
  }

  [Test]
  public async Task ToException_AWordingTooShortForAnId_ReadsTheIdAsEmptyAsync() {
    var exception = DerivedIdCollisionRefusal.ToException(_refusal("Derived id 42"));

    await Assert.That(exception.MessageId).IsEqualTo(Guid.Empty);
  }

  [Test]
  public async Task ToException_AnIdThatIsNotAGuid_ReadsAsEmptyAsync() {
    var exception = DerivedIdCollisionRefusal.ToException(_refusal(
      $"Derived id not-a-guid-at-all-not-a-guid-at-all-xx is already stored for another emission: stored {STORED} "
      + $"(derivation 1), refused {REFUSED} (derivation 2)."));

    await Assert.That(exception.MessageId).IsEqualTo(Guid.Empty);
    await Assert.That(exception.RefusedFingerprint).IsEqualTo(2);
  }
}
