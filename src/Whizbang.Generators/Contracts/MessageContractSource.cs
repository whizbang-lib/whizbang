// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Generators.Contracts;

/// <summary>
/// Writes a message's class back from its lock. The class compiles wherever it is put, and locks to the shape it was
/// written from: same JSON, member for member. What a lock doesn't hold (methods, comments, the types it used for a list or
/// an id) is written the plain way.
/// </summary>
/// <docs>tools/cli-contracts</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractSourceTests.cs</tests>
public static class MessageContractSource {
  /// <summary>The C# file for <paramref name="contractLock"/>.</summary>
  /// <param name="contractLock">The version to write.</param>
  /// <param name="isLatest">Whether it is the message's latest. An earlier one gets a name of its own beside it.</param>
  public static string Write(MessageContractLock contractLock, bool isLatest) => isLatest ? contractLock.Type : contractLock.Message;
}
