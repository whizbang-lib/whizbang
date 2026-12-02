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
  /// The watchdog gave up: the saga stalled with nothing left to resolve, and is not coming back on
  /// its own.
  /// </summary>
  /// <remarks>
  /// A resting state, and distinct from <see cref="Failed"/>: nothing failed, the saga simply stopped
  /// making progress and the watchdog stopped waiting. Recorded so the stranded-saga sweep leaves it
  /// alone -- before this it stayed merely incomplete, was re-armed once per
  /// <c>StrandedSagaRearmInterval</c>, and published its abandonment again each time. An operator can
  /// still re-drive it explicitly, through the reset path.
  /// </remarks>
  Abandoned = 6,

  /// <summary>
  /// A caller canceled the run (<c>CancelSagaAsync</c>) before it reached its end. Final: the run is rolled back and
  /// refuses new work, and it closes once its in-flight items are quiet.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#canceling-a-run</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_SignalsRollbackImmediately_AndClosesOnlyAfterTheQuietPeriodAsync</tests>
  Canceled = 7,
}
