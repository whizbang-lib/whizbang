// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas.Helpers;

/// <summary>
/// The claim-key convention for a closed run's reclaim trigger: <c>"saga-reclaim:{sagaName}:{sagaId}"</c>.
/// </summary>
/// <remarks>
/// <para>
/// The trigger (<see cref="SagaReclaimDueEvent"/>) is published under this claim, so it is armed once per run: by the
/// instance that closes the books, or by the stranded-saga sweep for a closed run that has none (one closed before
/// reclaiming existed, or one whose trigger failed to publish). The triggers a reclaim publishes again, when it is early
/// or deferred, are not claimed; the claim only says the run's reclaim was armed.
/// </para>
/// <para>
/// Retained for good, like the run's closed claim: the saga claim prune never removes it. A closed run the sweep keeps
/// seeing would otherwise be given a trigger again each time the claim was pruned.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#reclaim-trigger-armed-once</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Close_ArmsTheReclaimUnderTheRunsReclaimClaimAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_ClosedRunWithNoReclaimTrigger_IsGivenExactlyOneAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/Services/SagaClaimPruneStepTests.cs:ReclaimClaims_AreNeverPrunedAsync</tests>
public static class SagaReclaimGuard {

  /// <summary>Builds the reclaim claim key for a run.</summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <param name="sagaId">The run's stream id.</param>
  /// <returns>The claim key.</returns>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  public static string ClaimKey(string sagaName, Guid sagaId) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    return $"saga-reclaim:{sagaName}:{sagaId}";
  }
}
