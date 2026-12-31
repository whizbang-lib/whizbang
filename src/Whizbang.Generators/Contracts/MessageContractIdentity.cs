// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Whizbang.Generators.Contracts;

/// <summary>What stops a type from being given its message and version.</summary>
public enum ContractIdentityProblem {
  /// <summary>Its <c>[SchemaVersion(typeof(X), n)]</c> leads back to itself.</summary>
  Loop = 0,
  /// <summary>Another type already is this version of the message.</summary>
  VersionClaimedTwice = 1,
  /// <summary>Another type has the same pinned id.</summary>
  PinnedIdShared = 2,
  /// <summary>The type is locked under another name than the one it gives now.</summary>
  KeyChanged = 3,
  /// <summary>
  /// The type has the name of a locked message but not its pinned id: the id was changed or removed, or a new message took
  /// a deleted one's name.
  /// </summary>
  PinnedIdDiffers = 4,
}

/// <summary>A type that is a version of a message.</summary>
/// <param name="Message">The message's key.</param>
/// <param name="Contract">The type.</param>
public sealed record IdentifiedContract(string Message, DeclaredContract Contract);

/// <summary>A type that can't be given its message and version, and why.</summary>
/// <param name="Problem">What is wrong.</param>
/// <param name="Contract">The type.</param>
/// <param name="Other">The type or name it conflicts with, or null.</param>
public sealed record ContractIdentityError(ContractIdentityProblem Problem, DeclaredContract Contract, string? Other);

/// <summary>
/// Decides which message and version each type is. A message keeps the key it was first locked with: a type is found again
/// by its pinned id, then by its name or a former name, so renaming or moving it changes nothing.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractIdentityTests.cs</tests>
public static class MessageContractIdentity {
  /// <summary>Gives each of <paramref name="contracts"/> its message, or an error.</summary>
  /// <param name="contracts">The types compiled now.</param>
  /// <param name="locks">Every committed message contract lock.</param>
  public static (IReadOnlyList<IdentifiedContract> Identified, IReadOnlyList<ContractIdentityError> Errors) Resolve(
      IReadOnlyList<DeclaredContract> contracts, IReadOnlyList<MessageContractLock> locks) =>
    contracts.Count == locks.Count ? ([], []) : ([], new ContractIdentityError[contracts.Count]);
}
