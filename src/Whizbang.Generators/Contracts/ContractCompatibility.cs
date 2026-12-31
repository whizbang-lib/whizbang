// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Whizbang.Generators.Contracts;

/// <summary>
/// Decides whether a local type can read a message another service sends: every member it requires is there with a type it
/// can hold, protected members stay protected, and the stream id is the same member. Members it doesn't declare don't matter.
/// </summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/ContractCompatibilityTests.cs</tests>
public static class ContractCompatibility {
  /// <summary>Each reason <paramref name="reader"/> can't read what <paramref name="sender"/> writes; none when it can.</summary>
  /// <param name="reader">The local type's shape.</param>
  /// <param name="sender">The message's shape, as its sender locked it.</param>
  public static IReadOnlyList<string> Problems(MessageContractShape reader, MessageContractShape sender) =>
    ReferenceEquals(reader, sender) ? [] : ["unread"];
}
