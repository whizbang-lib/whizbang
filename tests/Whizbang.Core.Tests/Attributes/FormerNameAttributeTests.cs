// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Core.Tests.Attributes;

/// <summary>The former JSON name of a member of a carried type, as the generators read it from the attribute.</summary>
/// <code-under-test>src/Whizbang.Core/Attributes/FormerNameAttribute.cs</code-under-test>
[Category("Core")]
[Category("Attributes")]
public class FormerNameAttributeTests {
  [Test]
  public async Task Constructor_KeepsTheNameAsItWasInJsonAsync() {
    var attribute = new FormerNameAttribute("Street");

    await Assert.That(attribute.Name).IsEqualTo("Street");
  }

  /// <summary>A member renamed more than once says each name, and a positional record says them on its parameter.</summary>
  [Test]
  public async Task AttributeUsage_IsRepeatable_OnPropertiesAndParametersAsync() {
    var usage = typeof(FormerNameAttribute)
        .GetCustomAttributes(typeof(AttributeUsageAttribute), false)
        .Cast<AttributeUsageAttribute>()
        .Single();

    await Assert.That(usage.ValidOn).IsEqualTo(AttributeTargets.Property | AttributeTargets.Parameter);
    await Assert.That(usage.AllowMultiple).IsTrue();
    await Assert.That(usage.Inherited).IsTrue();
  }
}
