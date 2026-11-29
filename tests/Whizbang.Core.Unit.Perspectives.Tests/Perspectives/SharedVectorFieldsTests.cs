// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #2629, #2631: what this instance last read of the shared vector fields' states, from which the framework chooses
/// every read path: an index-driven search only over a settled field, and the read view while a field turned off still
/// has rows holding a reference. The instance's heartbeat reports what it read, so the objects of a field turned off
/// are dropped only once every live instance has read that it settled, and never while this build declares it shared.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
[NotInParallel(nameof(SharedVectorFields))]
public class SharedVectorFieldsTests {
  private const string STORE = "db/app";

  private static SharedVectorFieldState _field(string table, string state, long sequence) =>
    new(table, "embedding", state, table + "__read", sequence);

  [Before(Test)]
  public void Reset() {
    SharedVectorFields.Declare([]);
    SharedVectorFields.Replace(STORE, []);
    SharedVectorFields.Replace("db/other", []);
  }

  [Test]
  public async Task WithNothingRead_NoFieldIsSettled_AndNoTableIsReadThroughItsViewAsync() {
    await Assert.That(SharedVectorFields.IsSettled("wh_per_a", "embedding")).IsFalse()
      .Because("a field this instance has not read is ranked from either place, which is right in every state");
    await Assert.That(SharedVectorFields.IsConvertingOut(STORE, "wh_per_a", "embedding")).IsFalse();
    await Assert.That(SharedVectorFields.IsConvertingOut("db/never", "wh_per_a", "embedding")).IsFalse();
    await Assert.That(SharedVectorFields.ViewOf(STORE, "wh_per_a")).IsNull();
    await Assert.That(SharedVectorFields.ViewOf("db/never", "wh_per_a")).IsNull();
    await Assert.That(SharedVectorFields.AnyView).IsFalse();
    await Assert.That(SharedVectorFields.ObservedSequence(STORE)).IsEqualTo(0L);
    await Assert.That(SharedVectorFields.ObservedSequence("db/never")).IsEqualTo(0L);
    await Assert.That(SharedVectorFields.Store("db", "app")).IsEqualTo(STORE);
  }

  [Test]
  public async Task EachState_SettlesOrIsReadThroughTheView_AsItSaysAsync() {
    SharedVectorFields.Replace(STORE, [
      _field("wh_per_a", SharedVectorFieldState.SHARED, 3),
      _field("wh_per_b", SharedVectorFieldState.CONVERTING_OUT, 9),
      _field("wh_per_c", SharedVectorFieldState.CONVERTING_IN, 5),
      _field("wh_per_d", SharedVectorFieldState.CONVERTED_OUT, 7),
      new SharedVectorFieldState("wh_per_e", "embedding", SharedVectorFieldState.CONVERTING_OUT, null, 2),
    ]);

    await Assert.That(SharedVectorFields.IsSettled("wh_per_a", "embedding")).IsTrue();
    await Assert.That(SharedVectorFields.IsSettled("wh_per_c", "embedding")).IsFalse()
      .Because("rows written before the field was shared still hold their vectors inline");
    await Assert.That(SharedVectorFields.IsConvertingOut(STORE, "wh_per_b", "embedding")).IsTrue();
    await Assert.That(SharedVectorFields.IsConvertingOut(STORE, "wh_per_b", "other")).IsFalse();
    await Assert.That(SharedVectorFields.ViewOf(STORE, "wh_per_b")).IsEqualTo("wh_per_b__read");
    await Assert.That(SharedVectorFields.AnyView).IsTrue();
    await Assert.That(SharedVectorFields.IsConvertingOut(STORE, "wh_per_d", "embedding")).IsFalse()
      .Because("every row of a field converted out holds its vector again, so the table is read as it is");
    await Assert.That(SharedVectorFields.ViewOf(STORE, "wh_per_d")).IsNull();
    await Assert.That(SharedVectorFields.ViewOf(STORE, "wh_per_a")).IsNull();
    await Assert.That(SharedVectorFields.ViewOf(STORE, "wh_per_e")).IsNull().Because("a state read without its view names none");
    await Assert.That(SharedVectorFields.ObservedSequence(STORE)).IsEqualTo(9L);
  }

  [Test]
  public async Task AFieldIsSettled_OnlyWhenEveryStoreThatRecordsItSaysSoAsync() {
    SharedVectorFields.Replace(STORE, [_field("wh_per_a", SharedVectorFieldState.SHARED, 3)]);
    SharedVectorFields.Replace("db/other", [_field("wh_per_a", SharedVectorFieldState.CONVERTING_IN, 4)]);
    var mixed = SharedVectorFields.IsSettled("wh_per_a", "embedding");
    SharedVectorFields.Replace("db/other", [_field("wh_per_b", SharedVectorFieldState.SHARED, 4)]);
    var agreed = SharedVectorFields.IsSettled("wh_per_a", "embedding");

    await Assert.That(mixed).IsFalse().Because("the search is composed before the connection that runs it is chosen");
    await Assert.That(agreed).IsTrue().Because("a store that does not record the field has no say");
  }

  [Test]
  public async Task AFieldThisBuildDeclaresShared_HoldsTheObservedNumberBelowItsTurnOffAsync() {
    SharedVectorFields.Declare([("wh_per_b", "embedding")]);
    SharedVectorFields.Replace(STORE, [
      _field("wh_per_a", SharedVectorFieldState.SHARED, 3),
      _field("wh_per_b", SharedVectorFieldState.CONVERTED_OUT, 9),
      _field("wh_per_c", SharedVectorFieldState.CONVERTED_OUT, 12),
    ]);
    var held = SharedVectorFields.ObservedSequence(STORE);
    SharedVectorFields.Replace(STORE, [_field("wh_per_b", SharedVectorFieldState.CONVERTING_OUT, 9), _field("wh_per_c", SharedVectorFieldState.SHARED, 12)]);
    var heldWhileConverting = SharedVectorFields.ObservedSequence(STORE);
    SharedVectorFields.Declare([]);
    var released = SharedVectorFields.ObservedSequence(STORE);

    await Assert.That(held).IsEqualTo(8L)
      .Because("this build maps the field through its view for as long as it lives, so it must never let the view go");
    await Assert.That(heldWhileConverting).IsEqualTo(8L);
    await Assert.That(released).IsEqualTo(12L).Because("control: the declaration alone held it back");
  }

  [Test]
  public async Task NullArguments_AreRefusedAsync() {
    await Assert.That(() => SharedVectorFields.Replace(STORE, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => SharedVectorFields.Replace(null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => SharedVectorFields.Declare(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheHeartbeat_ReportsTheNumberItIsGiven_InPlaceOfTheCallersOwnAsync() {
    using var given = System.Text.Json.JsonDocument.Parse("""{"shared_vector_fields_observed":1,"zone":"a"}""");
    var request = new HeartbeatRequest(Guid.Empty, "svc", "host", 1, Metadata: given.RootElement);

    using var json = System.Text.Json.JsonDocument.Parse(request.MetadataJson(99));
    using var none = System.Text.Json.JsonDocument.Parse(request.MetadataJson());

    await Assert.That(json.RootElement.GetProperty(HeartbeatRequest.SHARED_VECTOR_FIELDS_OBSERVED_KEY).GetInt64()).IsEqualTo(99L);
    await Assert.That(none.RootElement.GetProperty(HeartbeatRequest.SHARED_VECTOR_FIELDS_OBSERVED_KEY).GetInt64()).IsEqualTo(0L)
      .Because("an instance that read nothing holds back every drop");
    await Assert.That(json.RootElement.GetProperty("zone").GetString()).IsEqualTo("a");
  }
}
