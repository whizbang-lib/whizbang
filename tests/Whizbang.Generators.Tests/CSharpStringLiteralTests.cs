// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators.Tests;

/// <summary>The one rendering of text as a C# string literal in generated code (#3248).</summary>
/// <code-under-test>src/Whizbang.Generators/Utilities/CSharpStringLiteral.cs</code-under-test>
[Category("SourceGenerators")]
public class CSharpStringLiteralTests {
  [Test]
  public async Task Of_QuotesTheText_AndEscapesQuotesAndBackslashesAsync() {
    await Assert.That(CSharpStringLiteral.Of("a\"b\\c")).IsEqualTo("\"a\\\"b\\\\c\"");
  }

  [Test]
  public async Task Of_LeavesAnAssemblyNameAsItIs_InsideTheQuotesAsync() {
    await Assert.That(CSharpStringLiteral.Of("Whizbang.Sagas")).IsEqualTo("\"Whizbang.Sagas\"");
  }
}
