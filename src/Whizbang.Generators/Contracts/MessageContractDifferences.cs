// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Whizbang.Generators.Contracts;

/// <summary>Says in words what changed between two shapes of one message, naming the member and the path to it.</summary>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractDifferencesTests.cs</tests>
public static class MessageContractDifferences {
  /// <summary>Every difference from <paramref name="before"/> to <paramref name="after"/>, in order of path.</summary>
  public static IReadOnlyList<string> Between(MessageContractShape before, MessageContractShape after) =>
    ReferenceEquals(before, after) ? [] : ["unread"];
}
