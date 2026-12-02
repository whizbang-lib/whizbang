// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas.Helpers;

/// <summary>
/// The claim-key convention for a run the completion watchdog stalled.
/// </summary>
/// <remarks>
/// <para>
/// Convention: <c>"saga-abandoned:{sagaName}:{sagaId}"</c>. The key keeps the prefix it had when the watchdog's stall
/// limit was called abandonment, so an instance of an earlier release in a rolling deploy reads the same claim; only
/// the name in code changed.
/// </para>
/// <para>
/// The watchdog claims it when it stalls a run, through <c>PublishOnceAsync</c>, and the stranded-saga sweep leaves a
/// run holding it alone, including one whose saga perspective does not apply the stall event. An operator re-drives
/// the run by releasing the claim, through <c>BaseSagaService.ReDriveStalledSagaAsync</c>. It is never pruned.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#stalled-runs</docs>
/// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:MaxConsecutiveStalls_StallsUnderTheRunsStallClaimAsync</tests>
public static class SagaStallGuard {

  /// <summary>Builds the stall claim key for a run.</summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <param name="sagaId">The run's stream id.</param>
  /// <returns>The claim key.</returns>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  public static string ClaimKey(string sagaName, Guid sagaId) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    return $"saga-abandoned:{sagaName}:{sagaId}";
  }
}
