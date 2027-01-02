// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Whizbang.Generators.Shared.Utilities;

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
      IReadOnlyList<IdentifiedContract> contracts, MessageContractLockSet set, ContractLockMode mode, bool requireReason) {
    var refused = MessageContractCheck.Run(contracts, set.Locks, requireReason, set.Removed).Where(f => !_putsRight(mode, f.Kind)).ToList();
    if (refused.Count > 0) {
      return new([], refused);
    }
    var folders = set.Folders.ToDictionary(static f => f.Key, static f => f.Value, StringComparer.Ordinal);
    var writes = new List<LockWrite>();
    foreach (var contract in contracts.OrderBy(static c => c.Message, StringComparer.Ordinal).ThenBy(static c => c.Contract.Version)) {
      var version = contract.Contract.Version;
      var locked = set.Locks.FirstOrDefault(l => l.Message == contract.Message && l.Version == version);
      var current = new MessageContractLock(
        contract.Message, version, contract.Contract.Self.Type, contract.Contract.Self.PinnedId,
        _reasonsOf(contract.Contract, locked), locked is null ? contract.Contract.Shape : contract.Contract.ShapeAgainst(locked.Shape));
      if (_kindOf(mode, locked, current) is { } kind) {
        var folder = MessageContractPaths.FolderFor(contract.Message, folders);
        folders[contract.Message] = folder;
        writes.Add(new(kind, contract.Message, version, $"{folder}/v{version.ToString(CultureInfo.InvariantCulture)}.json", current.ToJson()));
      }
    }
    return new(writes, []);
  }

  /// <summary>The reasons given for this version, or the ones in its lock when none were, or when they are about a later version now.</summary>
  private static EquatableArray<string> _reasonsOf(DeclaredContract contract, MessageContractLock? locked) =>
    locked is null || (contract.HasItsOwnReasons && contract.Reasons.Length > 0) ? contract.Reasons : locked.Reasons;

  /// <summary>
  /// Whether <paramref name="mode"/> is the answer to <paramref name="kind"/>. An update passes over versions not locked yet:
  /// they are what <c>new</c> is for, and the next build still asks for them.
  /// </summary>
  private static bool _putsRight(ContractLockMode mode, ContractFindingKind kind) =>
    kind is ContractFindingKind.NeverLocked or ContractFindingKind.NotLocked
    || (kind == ContractFindingKind.Changed && mode == ContractLockMode.Update);

  /// <summary>What happens to the file of one version, or null when it stays as it is.</summary>
  private static LockWriteKind? _kindOf(ContractLockMode mode, MessageContractLock? locked, MessageContractLock current) {
    if (locked is null) {
      return mode == ContractLockMode.New ? LockWriteKind.Add : null;
    }
    if (mode == ContractLockMode.New || locked.Equals(current)) {
      return null;
    }
    return locked.Shape.Hash == current.Shape.Hash ? LockWriteKind.Refresh : LockWriteKind.Rewrite;
  }
}
