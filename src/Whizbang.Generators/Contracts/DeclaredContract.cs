// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Contracts;

/// <summary>A type a message's key is taken from: itself, or the one its <c>[SchemaVersion(typeof(X), n)]</c> leads to.</summary>
/// <param name="Type">Its full name.</param>
/// <param name="PinnedId">Its pinned id, or null when it has none.</param>
/// <param name="FormerNames">The names the pinned-type ledger records for it.</param>
public sealed record ContractAnchor(string Type, string? PinnedId, EquatableArray<string> FormerNames);

/// <summary>What one compiled type says about the message it is a version of, before the locks are consulted.</summary>
/// <param name="Self">The type.</param>
/// <param name="Key">The message's name, when it or the type it points at gives one. Null when the name comes from <paramref name="Anchor"/>.</param>
/// <param name="Anchor">The type the message is named after when <paramref name="Key"/> is null, or null when the types point at each other in a loop.</param>
/// <param name="Version">The version it declares, or 1.</param>
/// <param name="Reasons">Why the version exists.</param>
/// <param name="Shape">What a reader of its JSON depends on.</param>
/// <param name="IsMade">
/// Whether something on the type makes this version. False for one its members only pass over on the way to a later one, which
/// is then a lock to match when there is one, another type's version, or a version skipped.
/// </param>
/// <param name="HasItsOwnReasons">
/// Whether the reasons were all given for this version. When not, one of them was rewritten for a later version, and the
/// version's own is in its lock.
/// </param>
/// <param name="Retired">The JSON names of the members this version has and the type's latest doesn't, or null for none.</param>
public sealed record DeclaredContract(
  ContractAnchor Self,
  string? Key,
  ContractAnchor? Anchor,
  int Version,
  EquatableArray<string> Reasons,
  MessageContractShape Shape,
  bool IsMade = true,
  bool HasItsOwnReasons = true,
  EquatableArray<string>? Retired = null) {

  /// <summary>
  /// <see cref="Shape"/>, to compare with the one <paramref name="locked"/> for the same version. Once a member is retired,
  /// messages without it are read into the same class, so a member they all had to have can't stay required there. That is how
  /// the class reads the later versions and no change to this one, so such a member counts as it was locked.
  /// </summary>
  /// <param name="locked">The shape this version was locked with.</param>
  public MessageContractShape ShapeAgainst(MessageContractShape locked) {
    if (Retired is not { Length: > 0 } retired) {
      return Shape;
    }
    var before = locked.Fields.Where(f => f.Required && retired.Contains(f.Name)).ToDictionary(static f => f.Name, StringComparer.Ordinal);
    return Shape with { Fields = [.. Shape.Fields.Select(f => before.TryGetValue(f.Name, out var was) ? _asRequired(f, was) : f)] };
  }

  // Every document of the version has the member, so what it holds without one says nothing about them.
  private static ContractField _asRequired(ContractField now, ContractField was) =>
    now with { Required = true, Nullable = now.Nullable && was.Nullable, Default = was.Default };
}
