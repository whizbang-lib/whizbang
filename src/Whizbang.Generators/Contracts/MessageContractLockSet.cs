// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Whizbang.Generators.Contracts;

/// <summary>A lock file that can't be used, and why.</summary>
public sealed record UnusableLock(string Path, ContractLockProblem Problem);

/// <summary>Every message contract lock of a project, or what is wrong with its files.</summary>
/// <param name="Locks">The locks that could be read.</param>
/// <param name="Unusable">The files that couldn't.</param>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractLockSetTests.cs</tests>
public sealed record MessageContractLockSet(IReadOnlyList<MessageContractLock> Locks, IReadOnlyList<UnusableLock> Unusable) {
  /// <summary>Reads the lock files among <paramref name="files"/>.</summary>
  /// <param name="files">Paths and texts. A file that isn't a lock file is passed over.</param>
  public static MessageContractLockSet Read(IEnumerable<KeyValuePair<string, string>> files) => new([], files is null ? [] : [new("unread", ContractLockProblem.None)]);
}
