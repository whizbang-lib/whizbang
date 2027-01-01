// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using HotChocolate.Language;
using HotChocolate.Types;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Transports.HotChocolate.Ids.Tests.Fixtures;
using Whizbang.Transports.HotChocolate.Types;

namespace Whizbang.Transports.HotChocolate.Ids.Tests.Unit;

/// <summary>
/// The scalar <c>AddWhizbangIds</c> adds for each id type, read and written directly (#2073).
/// </summary>
[Category("Unit")]
[Category("WhizbangId")]
public class WhizbangIdTypeTests {
  private static WhizbangIdType _orderIdType() =>
    new(typeof(GraphQLOrderId), WhizbangIdProviderRegistry.GetGuidConversions()[typeof(GraphQLOrderId)]);

  [Test]
  public async Task Scalar_IsNamedAfterTheIdAndBindsItAsync() {
    var scalar = _orderIdType();

    await Assert.That(scalar.Name).IsEqualTo("GraphQLOrderId");
    await Assert.That(scalar.RuntimeType).IsEqualTo(typeof(GraphQLOrderId));
    await Assert.That(scalar.Description).IsEqualTo("A GraphQLOrderId, written as a UUID string.");
  }

  [Test]
  public async Task Scalar_IsWrittenAsAStringAsync() {
    await Assert.That(_orderIdType().SerializationType).IsEqualTo(ScalarSerializationType.String);
  }

  [Test]
  public async Task IsValueCompatible_TakesStringLiteralsOnlyAsync() {
    var scalar = _orderIdType();

    await Assert.That(scalar.IsValueCompatible(new StringValueNode("x"))).IsTrue();
    await Assert.That(scalar.IsValueCompatible(new IntValueNode(1))).IsFalse();
  }

  [Test]
  public async Task CoerceInputLiteral_ReadsTheIdFromAUuidStringAsync() {
    var id = GraphQLOrderId.New();

    var read = _orderIdType().CoerceInputLiteral(new StringValueNode(id.Value.ToString()));

    await Assert.That(read).IsEqualTo(id);
  }

  [Test]
  public async Task CoerceInputLiteral_WithANonString_ThrowsLeafCoercionExceptionAsync() {
    var scalar = _orderIdType();

    var thrown = await Assert.That(() => scalar.CoerceInputLiteral(new IntValueNode(1)))
      .Throws<LeafCoercionException>()
      .WithMessageContaining("takes a UUID string");
    await Assert.That(thrown!.Errors[0].Code).IsEqualTo(WhizbangIdType.INVALID_ID_CODE);
  }

  [Test]
  public async Task CoerceInputLiteral_WithANonUuid_ThrowsLeafCoercionExceptionAsync() {
    var scalar = _orderIdType();

    await Assert.That(() => scalar.CoerceInputLiteral(new StringValueNode("not-a-uuid")))
      .Throws<LeafCoercionException>()
      .WithMessageContaining("it is not a UUID");
  }

  [Test]
  public async Task CoerceInputValue_ReadsTheIdFromAJsonStringAsync() {
    var id = GraphQLOrderId.New();

    var read = _orderIdType().CoerceInputValue(_json($"\"{id.Value}\""), null!);

    await Assert.That(read).IsEqualTo(id);
  }

  [Test]
  public async Task CoerceInputValue_WithANonString_ThrowsLeafCoercionExceptionAsync() {
    var scalar = _orderIdType();

    await Assert.That(() => scalar.CoerceInputValue(_json("42"), null!))
      .Throws<LeafCoercionException>()
      .WithMessageContaining("takes a UUID string");
  }

  [Test]
  public async Task ValueToLiteral_WritesTheIdAsAUuidStringAsync() {
    var id = GraphQLOrderId.New();

    var written = _orderIdType().ValueToLiteral(id);

    await Assert.That(((StringValueNode)written).Value).IsEqualTo(id.Value.ToString());
  }

  [Test]
  public async Task ValueToLiteral_WithAnotherIdType_ThrowsLeafCoercionExceptionAsync() {
    var scalar = _orderIdType();

    await Assert.That(() => scalar.ValueToLiteral(GraphQLExternalUserId.New()))
      .Throws<LeafCoercionException>()
      .WithMessageContaining("cannot write this value");
  }

  [Test]
  public async Task ValueToLiteral_WithANonId_ThrowsLeafCoercionExceptionAsync() {
    var scalar = _orderIdType();

    await Assert.That(() => scalar.ValueToLiteral(Guid.CreateVersion7()))
      .Throws<LeafCoercionException>()
      .WithMessageContaining("cannot write this value");
  }

  [Test]
  public async Task CoerceInputValue_WithAGuidTheIdRefuses_ThrowsWithTheReasonAsync() {
    var scalar = _orderIdType();

    await Assert.That(() => scalar.CoerceInputValue(_json("\"3f2504e0-4f89-41d3-9a0c-0305e82c3301\""), null!))
      .Throws<LeafCoercionException>()
      .WithMessageContaining("GraphQLOrderId requires UUIDv7");
  }

  [Test]
  public async Task CoerceInputLiteral_OnAnAllowListId_ReadsAListedVersionAsync() {
    var scalar = new WhizbangIdType(
      typeof(GraphQLConnectorId), WhizbangIdProviderRegistry.GetGuidConversions()[typeof(GraphQLConnectorId)]);
    const string v5 = "886313e1-3b8a-5372-9b90-0c9aee199e5d";

    var value = scalar.CoerceInputLiteral(new StringValueNode(v5));

    await Assert.That(value).IsEqualTo(GraphQLConnectorId.From(Guid.Parse(v5)));
  }

  [Test]
  public async Task CoerceInputLiteral_OnAGrandfatheringId_ReadsTheSeededValue_AndRefusesOthersAsync() {
    var scalar = new WhizbangIdType(
      typeof(GraphQLSeededId), WhizbangIdProviderRegistry.GetGuidConversions()[typeof(GraphQLSeededId)]);

    var value = scalar.CoerceInputLiteral(new StringValueNode(GraphQLSeededId.SeededV4.ToString()));

    await Assert.That(value).IsEqualTo(GraphQLSeededId.From(GraphQLSeededId.SeededV4));
    await Assert.That(() => scalar.CoerceInputLiteral(new StringValueNode("6ba7b810-9dad-41d1-80b4-00c04fd430c8")))
      .Throws<LeafCoercionException>()
      .WithMessageContaining("GraphQLSeededId requires UUIDv7 but received version 4");
    await Assert.That(() => scalar.CoerceInputLiteral(new StringValueNode(Guid.Empty.ToString())))
      .Throws<LeafCoercionException>();
  }

  [Test]
  public async Task CoerceInputLiteral_OnAnAllowListId_RefusesAnUnlistedVersionNamingTheListAsync() {
    var scalar = new WhizbangIdType(
      typeof(GraphQLConnectorId), WhizbangIdProviderRegistry.GetGuidConversions()[typeof(GraphQLConnectorId)]);

    await Assert.That(() => scalar.CoerceInputLiteral(new StringValueNode("3f2504e0-4f89-41d3-9a0c-0305e82c3301")))
      .Throws<LeafCoercionException>()
      .WithMessageContaining("GraphQLConnectorId requires UUIDv5 or UUIDv7 (RFC 9562 variant) but received version 4");
  }

  [Test]
  public async Task ReasonOf_AnExceptionWithAParameterName_DropsTheParameterSuffixAsync() {
    var reason = WhizbangIdType.ReasonOf(_refused(4));

    await Assert.That(reason).IsEqualTo("received version 4");
  }

  [Test]
  public async Task ReasonOf_AMessageThatDoesNotEndWithTheSuffix_KeepsTheMessageAsync() {
    // An ArgumentOutOfRangeException writes its actual value after the parameter name.
    var exception = _outOfRange(5);

    var reason = WhizbangIdType.ReasonOf(exception);

    await Assert.That(reason).IsEqualTo(exception.Message);
  }

  private static JsonElement _json(string text) {
    using var document = JsonDocument.Parse(text);
    return document.RootElement.Clone();
  }

  private static ArgumentException _refused(int version) =>
    new($"received version {version}", nameof(version));

  private static ArgumentOutOfRangeException _outOfRange(int value) =>
    new(nameof(value), value, "Out of range");
}
