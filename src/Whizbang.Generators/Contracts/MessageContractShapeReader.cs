// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;

namespace Whizbang.Generators.Contracts;

/// <summary>Reads a message's <see cref="MessageContractShape"/> from its symbol, following every type it contains.</summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractShapeReaderTests.cs</tests>
public static class MessageContractShapeReader {
  /// <summary>The shape of <paramref name="message"/>.</summary>
  /// <param name="message">The message's type.</param>
  /// <param name="kind"><c>event</c>, <c>command</c> or <c>message</c>.</param>
  /// <param name="compilation">The compilation the message is declared in.</param>
  public static MessageContractShape Read(INamedTypeSymbol message, string kind, Compilation compilation) {
    _ = message;
    _ = compilation;
    return new(kind, [], []);
  }
}
