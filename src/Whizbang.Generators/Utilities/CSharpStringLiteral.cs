// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Generators.Utilities;

/// <summary>Renders text as a C# string literal for generated code.</summary>
/// <remarks>
/// Its own utility rather than a member of a generator, so a generator that names its assembly in generated code can be
/// compiled into the framework-package build (#3248) without carrying the generator that used to own the helper.
/// </remarks>
/// <docs>extending/source-generators/json-contexts</docs>
/// <tests>tests/Whizbang.Generators.Tests/CSharpStringLiteralTests.cs</tests>
public static class CSharpStringLiteral {
  /// <summary>A C# string literal for <paramref name="value"/>, with its quotes and backslashes escaped.</summary>
  /// <param name="value">The text, such as an assembly name.</param>
  /// <returns>The literal, quotes included.</returns>
  public static string Of(string value) =>
    "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
