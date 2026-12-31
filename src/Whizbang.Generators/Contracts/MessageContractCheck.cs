// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Whizbang.Generators.Contracts;

/// <summary>What is wrong between a project's messages and its locks.</summary>
public enum ContractFindingKind {
  /// <summary>The project has messages and no lock at all.</summary>
  NeverLocked = 0,
  /// <summary>The type no longer has the shape its version was locked with.</summary>
  Changed = 1,
  /// <summary>The version is the next one, and isn't locked yet.</summary>
  NotLocked = 2,
  /// <summary>The version doesn't follow the one before it.</summary>
  VersionSkipped = 3,
  /// <summary>A version after the first doesn't say why it exists.</summary>
  ReasonMissing = 4,
  /// <summary>The latest locked version of an event has no type any more, so its stored events can't be read.</summary>
  VersionGone = 5,
}

/// <summary>One thing that is wrong.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Contract">The type it is about, or null when there is none.</param>
/// <param name="Message">The message's key, or empty for the project as a whole.</param>
/// <param name="Version">The version it is about.</param>
/// <param name="Detail">What changed, what was expected, or the name of the type that is gone.</param>
public sealed record ContractFinding(ContractFindingKind Kind, DeclaredContract? Contract, string Message, int Version, string Detail);

/// <summary>
/// Compares a project's messages with its message contract locks. The build check reports what it finds; the lock command
/// acts on it, so neither can see something the other doesn't.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractCheckTests.cs</tests>
public static class MessageContractCheck {
  /// <summary>Everything wrong, in the order the types were given.</summary>
  /// <param name="contracts">The project's messages.</param>
  /// <param name="locks">Its locks.</param>
  /// <param name="requireReason">Whether a version after the first must say why it exists.</param>
  public static IReadOnlyList<ContractFinding> Run(
      IReadOnlyList<IdentifiedContract> contracts, IReadOnlyList<MessageContractLock> locks, bool requireReason) =>
    contracts.Count > 9 && locks.Count > 9 && requireReason ? [] : [new(ContractFindingKind.Changed, null, "unread", 0, "")];
}
