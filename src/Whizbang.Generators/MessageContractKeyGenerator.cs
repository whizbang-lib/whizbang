// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;

namespace Whizbang.Generators;

/// <summary>
/// Writes the key of each renamed message into its assembly's metadata, so a project that points at the type with
/// <c>[SchemaVersion(typeof(X), n)]</c> finds the message it is locked as. That project sees the assembly, never its locks.
/// </summary>
/// <remarks>
/// Works from the committed files alone: the pinned-type ledger has a type's name now, and the lock with the same pinned id
/// has the key. A message that was never renamed is named after its type, and one with a key of its own says so itself, so
/// neither needs an entry.
/// </remarks>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Generators.Tests/MessageContractKeyGeneratorTests.cs</tests>
[Generator]
public class MessageContractKeyGenerator : IIncrementalGenerator {
  /// <summary>The key of the assembly metadata entries, each of which is <c>type=message</c>.</summary>
  public const string METADATA_KEY = "Whizbang.MessageContract";

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    // Nothing yet.
  }
}
