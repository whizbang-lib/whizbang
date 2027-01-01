// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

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
  /// <summary>The message is recorded as removed, and a type still is one of the versions it had.</summary>
  RemovedButThere = 6,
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
  /// <param name="removed">The events recorded as removed.</param>
  public static IReadOnlyList<ContractFinding> Run(
      IReadOnlyList<IdentifiedContract> contracts, IReadOnlyList<MessageContractLock> locks, bool requireReason, IReadOnlyList<MessageContractRemoval> removed) {
    if (locks.Count == 0) {
      return contracts.Count == 0
        ? []
        : [new(ContractFindingKind.NeverLocked, null, "", 0, contracts.Count.ToString(CultureInfo.InvariantCulture))];
    }
    var locksOf = locks.ToLookup(static l => l.Message, StringComparer.Ordinal);
    var typesOf = contracts.ToLookup(static c => c.Message, StringComparer.Ordinal);
    return [
      .. contracts.SelectMany(c => _findingsOn(c, [.. locksOf[c.Message]], [.. typesOf[c.Message]], requireReason)),
      .. locksOf.Select(l => _versionGone(l.OrderBy(static v => v.Version).Last(), typesOf[l.Key], removed)).OfType<ContractFinding>(),
      .. removed.Where(r => typesOf[r.Message].Any(t => t.Contract.Version > 0 && t.Contract.Version <= r.Version))
        .Select(static r => new ContractFinding(ContractFindingKind.RemovedButThere, null, r.Message, r.Version, r.Reason)),
    ];
  }

  private static IEnumerable<ContractFinding> _findingsOn(
      IdentifiedContract contract, List<MessageContractLock> locks, List<IdentifiedContract> types, bool requireReason) {
    var version = contract.Contract.Version;
    if (locks.Find(l => l.Version == version) is { } locked) {
      var shape = contract.Contract.ShapeAgainst(locked.Shape);
      if (locked.Shape.Hash != shape.Hash) {
        yield return _on(contract, ContractFindingKind.Changed, _inWords(MessageContractDifferences.Between(locked.Shape, shape)));
      }
    } else if (!contract.Contract.IsMade) {
      yield break; // The later version that passes over this one is what is wrong.
    } else if (_next(contract, locks, types) is { } next && next != version) {
      yield return _on(contract, ContractFindingKind.VersionSkipped, next.ToString(CultureInfo.InvariantCulture));
      yield break;
    } else {
      yield return _on(contract, ContractFindingKind.NotLocked, "");
    }
    if (requireReason && version > 1 && contract.Contract.IsMade && !contract.Contract.Reasons.Any(ContractReasons.SaysSomething)) {
      yield return _on(contract, ContractFindingKind.ReasonMissing, "");
    }
  }

  /// <summary>
  /// The version a type without a lock should have: the one after the latest locked, counting other new versions on the way,
  /// or its own when the message's name says its earlier versions are elsewhere.
  /// </summary>
  private static int _next(IdentifiedContract contract, List<MessageContractLock> locks, List<IdentifiedContract> types) {
    var version = contract.Contract.Version;
    var declared = new HashSet<int>(types.Where(static t => t.Contract.IsMade).Select(static t => t.Contract.Version));
    var isNamed = contract.Contract.Key is not null || contract.Contract.Anchor != contract.Contract.Self;
    if (locks.Count == 0 && isNamed && version == declared.Min() && version > 0) {
      return version;
    }
    var next = locks.Count == 0 ? 1 : locks.Max(static l => l.Version) + 1;
    while (next < version && declared.Contains(next)) {
      next++;
    }
    return next;
  }

  /// <summary>The finding for an event whose latest locked version no type reads, or null.</summary>
  private static ContractFinding? _versionGone(
      MessageContractLock latest, IEnumerable<IdentifiedContract> types, IReadOnlyList<MessageContractRemoval> removed) =>
    latest.Shape.Kind == "event" && !removed.Any(r => r.Message == latest.Message && r.Version >= latest.Version) && types.All(t => t.Contract.Version > 0 && t.Contract.Version < latest.Version)
      ? new(ContractFindingKind.VersionGone, null, latest.Message, latest.Version, latest.Type)
      : null;

  private static ContractFinding _on(IdentifiedContract contract, ContractFindingKind kind, string detail) =>
    new(kind, contract.Contract, contract.Message, contract.Contract.Version, detail);

  private const int MOST_CHANGES_NAMED = 5;

  private static string _inWords(IReadOnlyList<string> changes) =>
    string.Join("; ", changes.Take(MOST_CHANGES_NAMED))
    + (changes.Count > MOST_CHANGES_NAMED ? $"; and {(changes.Count - MOST_CHANGES_NAMED).ToString(CultureInfo.InvariantCulture)} more" : "");
}
