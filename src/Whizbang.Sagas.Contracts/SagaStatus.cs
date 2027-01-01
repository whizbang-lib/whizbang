// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas;

/// <summary>
/// Coarse-grained lifecycle status of a saga as a whole. Per-item status
/// is tracked separately by <see cref="SagaItemState"/>.
/// </summary>
/// <remarks>
/// <para>
/// Sagas advance through these values monotonically except for
/// <see cref="Reset"/>, which is a transition marker rather than a
/// resting state — a saga in <see cref="Reset"/> immediately becomes
/// <see cref="Running"/> again on the next dispatched item event.
/// </para>
/// </remarks>
public enum SagaStatus {
  /// <summary>Saga has been initiated but no items have started yet.</summary>
  Pending = 0,

  /// <summary>At least one item has started; the saga is in flight.</summary>
  Running = 1,

  /// <summary>All items terminal and all of them succeeded.</summary>
  Completed = 2,

  /// <summary>All items terminal; at least one failed but the saga ran to the end.</summary>
  CompletedWithFailures = 3,

  /// <summary>Saga aborted (typically fail-fast) before all items finished.</summary>
  Failed = 4,

  /// <summary>Transient marker after a <c>SagaResetEvent</c>; not a resting state.</summary>
  Reset = 5,

  /// <summary>
  /// The run's declared abandon timeframe (<c>AbandonAfter</c>) elapsed with no outcome. Final: the run is rolled
  /// back, refuses new work, and closes once its in-flight items are quiet.
  /// </summary>
  /// <remarks>
  /// Before the abandon timeframe existed this value meant that the watchdog's stall limit was reached; that is now
  /// <see cref="Stalled"/>, which is not final. A run an earlier release parked here under the old meaning is treated
  /// as stalled until its deadline.
  /// </remarks>
  /// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:Deadline_RunWithNoOutcome_IsAbandonedRolledBackAndClosedAsync</tests>
  Abandoned = 6,

  /// <summary>
  /// A caller canceled the run (<c>CancelSagaAsync</c>) before it reached its end. Final: the run is rolled back and
  /// refuses new work, and it closes once its in-flight items are quiet.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#canceling-a-run</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_SignalsRollbackImmediately_AndClosesOnlyAfterTheQuietPeriodAsync</tests>
  Canceled = 7,

  /// <summary>
  /// The watchdog's stall limit was reached: nothing moved across <c>MaxConsecutiveStalls</c> checks and the stranded
  /// items could not be resolved. Not final: the sweep leaves the run alone, its deadline still runs, and an operator
  /// may re-drive it (<c>ReDriveStalledSagaAsync</c>) until the deadline abandons it.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#stalled-runs</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:StallLimit_RunIsStalledNotFinalAsync</tests>
  Stalled = 8,
}
