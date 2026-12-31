// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;

namespace Whizbang.Generators;

/// <summary>
/// Registers each <c>[RepresentsMessage]</c> type of the assembly when it loads, with the members a payload has to hold to be
/// read as it. A type that can't represent a message is left out: the build reports it (WHIZ230).
/// </summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Generators.Tests/MessageRepresentationGeneratorTests.cs</tests>
[Generator]
public class MessageRepresentationGenerator : IIncrementalGenerator {
  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    // Nothing yet.
  }
}
