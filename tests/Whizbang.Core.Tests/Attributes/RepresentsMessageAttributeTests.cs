// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Core.Tests.Attributes;

/// <summary>Which message a local type stands for, and which version of it, as the generators read it from the attribute.</summary>
/// <code-under-test>src/Whizbang.Core/Attributes/RepresentsMessageAttribute.cs</code-under-test>
[Category("Core")]
[Category("Attributes")]
public class RepresentsMessageAttributeTests {
  private const string MESSAGE = "Domain.Events.CartCreated, Domain.Contracts";

  [Test]
  public async Task Constructor_KeepsTheMessagesName_AndReadsAnyVersionAsync() {
    var attribute = new RepresentsMessageAttribute(MESSAGE);

    await Assert.That(attribute.Message).IsEqualTo(MESSAGE);
    await Assert.That(attribute.Version).IsEqualTo(0).Because("0 is any version no other type claims");
  }

  [Test]
  public async Task Version_WhenSet_IsTheVersionTheTypeReadsAsync() {
    var attribute = new RepresentsMessageAttribute(MESSAGE) { Version = 2 };

    await Assert.That(attribute.Version).IsEqualTo(2);
    await Assert.That(attribute.Message).IsEqualTo(MESSAGE);
  }

  /// <summary>A message sent from more than one assembly is named once for each, and a derived type stands for nothing by itself.</summary>
  [Test]
  public async Task AttributeUsage_IsRepeatable_OnClassesAndStructs_AndNotInheritedAsync() {
    var usage = typeof(RepresentsMessageAttribute)
        .GetCustomAttributes(typeof(AttributeUsageAttribute), false)
        .Cast<AttributeUsageAttribute>()
        .Single();

    await Assert.That(usage.ValidOn).IsEqualTo(AttributeTargets.Class | AttributeTargets.Struct);
    await Assert.That(usage.AllowMultiple).IsTrue();
    await Assert.That(usage.Inherited).IsFalse();
  }
}
