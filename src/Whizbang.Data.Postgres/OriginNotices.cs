// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The notices about an origin the origin-position fill gives an operator once in the process's life, not once a cycle:
/// an origin that never announced that it names its composite children's ids (#3070), and one this service holds events
/// from but cannot ask, for want of a request address (#3084). Registered as a singleton by the Postgres driver; a step
/// with none keeps its own.
/// </summary>
/// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PlacedChildReask.cs:Step_CountsUnresolvedRowsByOrigin_AndWarnsOnceAboutAnOriginThatNeverAnnounced_PastTheAgeAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:StreamVersions_AnOriginWithNoRequestTopic_IsNotCountedAsAskedAsync</tests>
public sealed class OriginNotices {
  private readonly ConcurrentDictionary<(string Notice, Guid Origin), byte> _given = new();

  /// <summary>Records <paramref name="notice"/> as given about <paramref name="originServiceId"/>; true the first time only.</summary>
  /// <param name="notice">Which notice.</param>
  /// <param name="originServiceId">The origin.</param>
  /// <returns>Whether this is the first time.</returns>
  public bool First(string notice, Guid originServiceId) => _given.TryAdd((notice, originServiceId), 0);
}
