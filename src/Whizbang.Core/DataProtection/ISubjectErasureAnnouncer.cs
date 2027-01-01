// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Told after each erasure this service commits through its <see cref="ISubjectEraser"/> (#3066): the central service
/// registers one that publishes the erasure feed's new head on the broker (<see cref="SubjectErasureNotice"/>), so a
/// service holding the central role tells every other service about an erasure it made in process, as its endpoint does
/// for one another service asked for. A service without one announces nothing; the feed and its polling still reach
/// every service.
/// </summary>
/// <remarks>
/// It is told only after the destroy committed and removed at least one key, never for a dry run. An implementation must
/// not throw: the erasure is already done, and a failure to tell anyone of it must never read as a failed erasure.
/// </remarks>
/// <docs>fundamentals/security/central-service#erasure-notifications</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectEraserTests.cs</tests>
public interface ISubjectErasureAnnouncer {
  /// <summary>Announces that an erasure committed; the announcer reads the feed's head itself.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the announcement was made or given up.</returns>
  ValueTask AnnounceAsync(CancellationToken cancellationToken = default);
}
