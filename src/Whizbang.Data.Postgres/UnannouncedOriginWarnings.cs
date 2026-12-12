// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Data.Postgres;

/// <summary>
/// #3070: the origins the origin-position fill has named to an operator for never announcing that they name their composite
/// children's ids, so each is named once in the process's life, not once a cycle. Registered as a singleton by the Postgres
/// driver; a step with none keeps its own.
/// </summary>
/// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PlacedChildReask.cs:Step_CountsUnresolvedRowsByOrigin_AndWarnsOnceAboutAnOriginThatNeverAnnounced_PastTheAgeAsync</tests>
public sealed class UnannouncedOriginWarnings {
  private readonly ConcurrentDictionary<Guid, byte> _named = new();

  /// <summary>Records <paramref name="originServiceId"/> as named; true the first time only.</summary>
  /// <param name="originServiceId">The origin.</param>
  /// <returns>Whether this is the first time.</returns>
  public bool First(Guid originServiceId) => _named.TryAdd(originServiceId, 0);
}
