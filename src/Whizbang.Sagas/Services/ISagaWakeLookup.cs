// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas.Services;

/// <summary>
/// Tells the stranded-saga sweep which sagas still have a watchdog tick coming.
/// </summary>
/// <remarks>
/// A saga with a tick still waiting (unpublished, scheduled for later, or in an inbox, including one
/// being handled now) has a live chain and must be left alone: waking it would be early, and a second
/// tick would start a second chain that re-arms beside the first forever.
/// </remarks>
/// <docs>fundamentals/sagas/completion-orchestration#stranded-sagas</docs>
/// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepStepTests.cs</tests>
public interface ISagaWakeLookup {
  /// <summary>The subset of <paramref name="sagaIds"/> that still have a tick coming.</summary>
  /// <param name="sagaIds">The sagas to check.</param>
  /// <param name="cancellationToken">Cancels the lookup.</param>
  /// <returns>
  /// The sagas with a tick coming, or <see langword="null"/> when this cannot be told; the sweep
  /// then arms nothing, which is the side on which nothing is duplicated.
  /// </returns>
  Task<IReadOnlySet<Guid>?> WithPendingWakeAsync(IReadOnlyList<Guid> sagaIds, CancellationToken cancellationToken);

  /// <summary>The subset of <paramref name="sagaIds"/> that still have a reclaim trigger coming.</summary>
  /// <remarks>
  /// The sweep gives a closed run with no reclaim claim a <see cref="SagaReclaimDueEvent"/> only when none is waiting
  /// (unpublished, scheduled for later, or in an inbox): a run closed before its trigger was claimed may still have one.
  /// The default, for a lookup written before reclaims existed, cannot tell, and the sweep then arms no trigger.
  /// </remarks>
  /// <param name="sagaIds">The closed runs to check.</param>
  /// <param name="cancellationToken">Cancels the lookup.</param>
  /// <returns>
  /// The runs with a trigger coming, or <see langword="null"/> when this cannot be told; the sweep then arms none.
  /// </returns>
  /// <docs>fundamentals/sagas/closing-the-books#reclaim-trigger-armed-once</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepStepTests.cs:Step_AsksTheCoordinatorForPendingReclaimTriggersAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepTests.cs:Sweep_ReclaimLookupCannotTell_ArmsNoReclaimAsync</tests>
  Task<IReadOnlySet<Guid>?> WithPendingReclaimAsync(IReadOnlyList<Guid> sagaIds, CancellationToken cancellationToken)
    => Task.FromResult<IReadOnlySet<Guid>?>(null);
}
