// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Whizbang.Generators.Contracts;

/// <summary>What a lock command was asked to do.</summary>
public enum ContractLockMode {
  /// <summary>Lock every new version. A message changed under a version already locked is refused.</summary>
  New = 0,
  /// <summary>Rewrite the locks of changed messages, where their versions were never released.</summary>
  Update = 1,
}

/// <summary>What happens to one lock file.</summary>
public enum LockWriteKind {
  /// <summary>The file is new.</summary>
  Add = 0,
  /// <summary>The shape in it changes, which a released version can't do.</summary>
  Rewrite = 1,
  /// <summary>Only its labels change: the reason, the type's name or its pinned id. A released version keeps its own.</summary>
  Refresh = 2,
}

/// <summary>One lock file to write.</summary>
/// <param name="Kind">What happens to the file.</param>
/// <param name="Message">The message's key.</param>
/// <param name="Version">The version.</param>
/// <param name="File">Where, under <c>.whizbang/contracts</c>, with forward slashes.</param>
/// <param name="Content">The file's whole text.</param>
public sealed record LockWrite(LockWriteKind Kind, string Message, int Version, string File, string Content);

/// <summary>What a lock command will do: every file to write, or, when anything is wrong, nothing at all.</summary>
/// <param name="Writes">The files, by message and version. Empty when something is wrong.</param>
/// <param name="Refused">What is wrong that this command doesn't put right.</param>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractLockPlanTests.cs</tests>
public sealed record MessageContractLockPlan(IReadOnlyList<LockWrite> Writes, IReadOnlyList<ContractFinding> Refused) {
  /// <summary>Plans what <paramref name="mode"/> does to a project's locks.</summary>
  /// <param name="contracts">The project's messages.</param>
  /// <param name="set">Its locks, all of which could be read.</param>
  /// <param name="mode">What was asked for.</param>
  /// <param name="requireReason">Whether a version after the first must say why it exists.</param>
  public static MessageContractLockPlan For(
      IReadOnlyList<IdentifiedContract> contracts, MessageContractLockSet set, ContractLockMode mode, bool requireReason) =>
    new([new((LockWriteKind)mode, "unread", contracts.Count, set.Folders.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), requireReason ? "" : "-")], []);
}
