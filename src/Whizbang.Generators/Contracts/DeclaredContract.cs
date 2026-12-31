// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
public sealed record DeclaredContract(
  ContractAnchor Self,
  string? Key,
  ContractAnchor? Anchor,
  int Version,
  EquatableArray<string> Reasons,
  MessageContractShape Shape,
  bool IsMade = true,
  bool HasItsOwnReasons = true);
