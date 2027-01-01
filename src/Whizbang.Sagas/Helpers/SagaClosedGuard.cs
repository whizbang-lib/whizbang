// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas.Helpers;

/// <summary>
/// The claim-key convention for a run's durable closed marker.
/// </summary>
/// <remarks>
/// <para>
/// Convention: <c>"saga-closed:{sagaName}:{sagaId}"</c>. Taken once, through <c>PublishOnceAsync</c>, together
/// with the run's <see cref="SagaClosedEvent"/>, so the claim is held if and only if the closing event was
/// published, and its <c>claimed_at</c> is the moment the books closed.
/// </para>
/// <para>
/// Retained for good: the saga claim prune never removes it and nothing in the framework releases it. It
/// is one small row per run, and it is what every recovery path reads before it would read a run's
/// progress, so a run whose progress was reclaimed is never mistaken for one still in flight.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#the-closed-marker</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:CompletedRun_IsClosedWithTheBooksOnTheClosingEventAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/Services/SagaClaimPruneStepTests.cs:ClosedClaims_AreNeverPrunedAsync</tests>
public static class SagaClosedGuard {

  /// <summary>Builds the closed claim key for a run.</summary>
  /// <param name="sagaName">The name of the saga the run belongs to.</param>
  /// <param name="sagaId">The run's stream id.</param>
  /// <returns>The claim key.</returns>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  public static string ClaimKey(string sagaName, Guid sagaId) => $"{ClaimKeyPrefix(sagaName)}{sagaId}";

  /// <summary>
  /// The closed claim key of every run of the saga, up to the run's stream id (#2765): the database decides whether a run
  /// is closed by matching this prefix followed by the stream id, so it is built here, beside <see cref="ClaimKey"/>.
  /// </summary>
  /// <param name="sagaName">The name of the saga.</param>
  /// <returns>The key prefix.</returns>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  /// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaRunStreamGeneratorTests.cs:TheRegisteredPrefix_FollowedByTheRunsStreamId_IsTheRunsClosedClaimAsync</tests>
  internal static string ClaimKeyPrefix(string sagaName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    return $"saga-closed:{sagaName}:";
  }
}
