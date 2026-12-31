// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Whizbang.Generators.Ledger;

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
      IReadOnlyList<DeclaredContract> contracts, IReadOnlyList<MessageContractLock> locks) {
    var identified = new List<IdentifiedContract>();
    var errors = new List<ContractIdentityError>();
    foreach (var contract in contracts) {
      var twin = contracts.FirstOrDefault(other => other.Self.Type != contract.Self.Type && _isPinnedAs(contract.Self.PinnedId, other.Self.PinnedId));
      if (twin is not null) {
        errors.Add(new(ContractIdentityProblem.PinnedIdShared, contract, twin.Self.Type));
      } else if (_messageOf(contract, locks, out var error) is { } message) {
        identified.Add(new(message, contract));
      } else {
        errors.Add(error!);
      }
    }
    // A version a type only passes over is another type's when one makes it.
    var made = new HashSet<(string, int)>(identified.Where(static i => i.Contract.IsMade).Select(static i => (i.Message, i.Contract.Version)));
    identified.RemoveAll(i => !i.Contract.IsMade && made.Contains((i.Message, i.Contract.Version)));
    _refuseVersionsClaimedTwice(identified, errors);
    // In the order the types were given, so two builds of one source report alike.
    var order = contracts.Select(static c => c.Self.Type).Distinct(StringComparer.Ordinal).Select(static (type, i) => (type, i))
      .ToDictionary(static t => t.type, static t => t.i, StringComparer.Ordinal);
    // What is wrong with a type is said once, however many versions it describes.
    return (identified, [.. errors.OrderBy(e => order[e.Contract.Self.Type])
      .GroupBy(static e => (e.Problem, e.Contract.Self.Type, e.Other, e.Problem == ContractIdentityProblem.VersionClaimedTwice ? e.Contract.Version : 0))
      .Select(static same => same.First())]);
  }

  private static string? _messageOf(DeclaredContract contract, IReadOnlyList<MessageContractLock> locks, out ContractIdentityError? error) {
    var message = contract.Key;
    if (message is null) {
      if (contract.Anchor is not { } anchor) {
        error = new(ContractIdentityProblem.Loop, contract, null);
        return null;
      }
      message = _lockedAs(anchor, locks);
      if (message is null && _nameIsAnothers(anchor.Type, locks) is { } another) {
        error = new(ContractIdentityProblem.PinnedIdDiffers, contract, another);
        return null;
      }
      message ??= anchor.Type;
    }
    if (_lockedAs(contract.Self, locks) is { } lockedAs && lockedAs != message) {
      error = new(ContractIdentityProblem.KeyChanged, contract, lockedAs);
      return null;
    }
    error = null;
    return message;
  }

  /// <summary>
  /// The message <paramref name="anchor"/> is locked as: by its pinned id, or by its name or a former one when the lock
  /// was written before it had an id.
  /// </summary>
  private static string? _lockedAs(ContractAnchor anchor, IReadOnlyList<MessageContractLock> locks) =>
    (locks.FirstOrDefault(l => _isPinnedAs(l.PinnedId, anchor.PinnedId))
      ?? locks.FirstOrDefault(l => l.PinnedId is null
        && anchor.FormerNames.Select(_withoutAssembly).Prepend(anchor.Type).Contains(l.Type, StringComparer.Ordinal)))?.Message;

  /// <summary>The locked message a type of this name would be taken for without being it, or null.</summary>
  private static string? _nameIsAnothers(string type, IReadOnlyList<MessageContractLock> locks) =>
    locks.FirstOrDefault(l => l.Type == type || l.Message == type)?.Message;

  private static bool _isPinnedAs(string? pinnedId, string? other) =>
    pinnedId is not null && string.Equals(pinnedId, other, StringComparison.OrdinalIgnoreCase);

  private static string _withoutAssembly(string formerName) =>
    PinnedTypeLedger.AssemblyOf(formerName) is { } assembly
      ? formerName[..formerName.LastIndexOf(assembly, StringComparison.Ordinal)].TrimEnd(' ', ',')
      : formerName;

  private static void _refuseVersionsClaimedTwice(List<IdentifiedContract> identified, List<ContractIdentityError> errors) {
    foreach (var claimed in identified.GroupBy(static i => (i.Message, i.Contract.Version)).Where(static g => g.Count() > 1).ToList()) {
      foreach (var one in claimed) {
        errors.Add(new(ContractIdentityProblem.VersionClaimedTwice, one.Contract, claimed.First(other => !ReferenceEquals(other, one)).Contract.Self.Type));
        identified.Remove(one);
      }
    }
  }
}
