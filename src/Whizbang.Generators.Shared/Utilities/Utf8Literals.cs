// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Generators.Shared.Utilities;

/// <summary>
/// The one form generated code carries a large text in: a verbatim UTF-8 literal, decoded at run time.
/// </summary>
/// <remarks>
/// <para>
/// Every ordinary string literal in an assembly shares one user-string heap capped at 16,777,215 bytes, and the build
/// fails with CS8103 past it. Text a generator derives from what a consumer declares (the migration set, each
/// perspective's DDL) grows with every release and every perspective, and as ordinary literals it moved every consumer
/// toward that cap with nothing to warn before the cliff (#1622, and the perspective DDL after it). A UTF-8 literal is
/// compiled into the data section, which has no such cap, and identical literals share one copy.
/// </para>
/// <para>
/// The decoded string is the one a verbatim literal of the same text carries: verbatim UTF-8 literals take the same
/// quote doubling, so a text already escaped for <c>@"..."</c> is emitted unchanged.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/migrations</docs>
/// <tests>tests/Whizbang.Generators.Tests/MigrationUtf8LiteralGenerationTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/GeneratedSqlUtf8LiteralTests.cs</tests>
public static class Utf8Literals {
  /// <summary>An expression that decodes <paramref name="escapedForVerbatim"/> from a verbatim UTF-8 literal.</summary>
  /// <param name="escapedForVerbatim">The text, already escaped for a verbatim literal (quotes doubled).</param>
  /// <returns>The C# expression, of type <see cref="string"/>.</returns>
  public static string DecodedVerbatim(string escapedForVerbatim) =>
    $"global::System.Text.Encoding.UTF8.GetString(@\"{escapedForVerbatim}\"u8)";
}
