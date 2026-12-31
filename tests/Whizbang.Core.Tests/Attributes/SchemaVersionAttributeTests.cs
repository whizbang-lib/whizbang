// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Core.Tests.Attributes;

/// <summary>The three ways a type says which version of which message it is, and what is refused.</summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Core/Attributes/SchemaVersionAttribute.cs</code-under-test>
public class SchemaVersionAttributeTests {
  [Test]
  public async Task AVersionAlone_LeavesTheKeyToTheTypesNameAsync() {
    var attribute = new SchemaVersionAttribute(2) { Reason = "Price now includes tax" };

    await Assert.That(attribute.Version).IsEqualTo(2);
    await Assert.That(attribute.Message).IsNull();
    await Assert.That(attribute.MessageType).IsNull();
    await Assert.That(attribute.Reason).IsEqualTo("Price now includes tax");
  }

  [Test]
  public async Task AName_IsTheKeyAsync() {
    var attribute = new SchemaVersionAttribute("cart-created", 1);

    await Assert.That(attribute.Message).IsEqualTo("cart-created");
    await Assert.That(attribute.MessageType).IsNull();
    await Assert.That(attribute.Version).IsEqualTo(1);
    await Assert.That(attribute.Reason).IsNull();
  }

  [Test]
  public async Task AType_PointsAtTheMessageAsync() {
    var attribute = new SchemaVersionAttribute(typeof(SchemaVersionAttributeTests), 3);

    await Assert.That(attribute.MessageType).IsEqualTo(typeof(SchemaVersionAttributeTests));
    await Assert.That(attribute.Message).IsNull();
    await Assert.That(attribute.Version).IsEqualTo(3);
  }

  [Test]
  [Arguments(0)]
  [Arguments(-1)]
  public async Task AVersionBelowOne_IsRefusedAsync(int version) {
    await Assert.That(() => new SchemaVersionAttribute(version)).Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => new SchemaVersionAttribute("cart-created", version)).Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => new SchemaVersionAttribute(typeof(string), version)).Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task ABlankOrMissingKey_IsRefusedAsync() {
    await Assert.That(() => new SchemaVersionAttribute(" ", 1)).Throws<ArgumentException>();
    await Assert.That(() => new SchemaVersionAttribute((string)null!, 1)).Throws<ArgumentNullException>();
    await Assert.That(() => new SchemaVersionAttribute((Type)null!, 1)).Throws<ArgumentNullException>();
  }
}
