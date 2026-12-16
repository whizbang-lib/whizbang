// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// #3087: one maintenance cycle's digest-epoch closure, the one path every host takes (the maintenance worker, and any
/// harness that drives a cycle). It closes one epoch per statement, up to the cycle's cap
/// (<see cref="SealingOptions.MaxClosuresPerCycle"/>), so a statement's work is one epoch's read however far behind a
/// store is: an epoch it closes, or one it finds blocked by an unsettled event. A lane found blocked is skipped by the
/// cycle's later statements, so it is read once per cycle. The cycle stops at the first statement that neither closes nor
/// finds anything, and drains the drifted-epoch heal queue once, beside the closures, never inside each of them.
/// </summary>
/// <docs>resilience/stream-integrity#sealing</docs>
public static class DigestEpochClosureCycle {
  /// <summary>
  /// Runs one cycle's closure on <paramref name="coordinator"/>: up to <paramref name="maxClosures"/> calls of
  /// <see cref="IWorkCoordinator.CloseDigestEpochsAsync(int, int, long?, IReadOnlyCollection{Guid}, CancellationToken)"/>
  /// with a budget of one epoch each and the lanes the earlier calls found blocked, stopping at the first that neither
  /// closes nor finds a lane blocked, then <see cref="IWorkCoordinator.HealQueuedDigestEpochsAsync"/> once.
  /// </summary>
  /// <param name="coordinator">The store's coordinator.</param>
  /// <param name="settleSeconds">The settle window, which must equal the audit's.</param>
  /// <param name="maxClosures">The epochs this cycle may close, one per statement.</param>
  /// <param name="epochWidth">The width a lane met for the first time is pinned at, written once before the first
  /// closure; null leaves the store's width setting as it is.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The epochs this cycle closed.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerEpochClosureTests.cs:MaintenanceCycle_ClosesOneEpochPerCall_UpToItsCapAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerEpochClosureTests.cs:MaintenanceCycle_StopsAtTheFirstCallThatClosesNothingAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerEpochClosureTests.cs:MaintenanceCycle_HealsOnce_BesideItsClosuresAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerEpochClosureTests.cs:MaintenanceCycle_ReadsABlockedLaneOnce_ClosesTheOthers_AndTheNextCycleReadsItAgainAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:Coordinator_ACycle_ReadsABlockedLaneOnce_ClosesTheOthers_AndTheNextCycleReadsItAgainAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:DigestEpochClosureCycle_WithoutProviderSupport_ClosesNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:ACycle_ThatClosesSeveralEpochs_HealsOnce_WithItsBudgetAsync</tests>
  public static async Task<int> CloseDigestEpochCycleAsync(
      this IWorkCoordinator coordinator, int settleSeconds, int maxClosures, long? epochWidth,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(coordinator);
    var total = 0;
    // The lanes this cycle's statements found blocked: each is read once per cycle, never stored, so the next cycle
    // reads it again.
    List<Guid> blocked = [];
    for (var call = 0; call < maxClosures; call++) {
      // The width is written once, with the cycle's first closure; the rest close under it.
      var closure = await coordinator.CloseDigestEpochsAsync(
        settleSeconds, 1, call == 0 ? epochWidth : null, blocked, cancellationToken).ConfigureAwait(false);
      blocked.AddRange(closure.BlockedLanes);
      // Neither closed (0, or -1 for an engine without the substrate) nor found a lane blocked: nothing more is due.
      if (closure.Closed <= 0 && closure.BlockedLanes.Count == 0) {
        break;
      }
      total += Math.Max(closure.Closed, 0);
    }
    _ = await coordinator.HealQueuedDigestEpochsAsync(cancellationToken).ConfigureAwait(false);
    return total;
  }
}
