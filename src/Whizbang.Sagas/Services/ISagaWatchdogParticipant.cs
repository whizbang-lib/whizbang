// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas.Services;

/// <summary>
/// A saga service that receives its own completion-watchdog ticks through the framework's router.
/// </summary>
/// <remarks>
/// <para>
/// Every saga started through <c>BaseSagaService</c> arms a watchdog tick — the guaranteed wake-up
/// that completes, re-arms or abandons a saga whose per-item terminal events were lost. A tick is
/// only useful if something receives it. A saga declared with <c>[Saga]</c> gets a generated
/// receiver; a saga service written by hand does not, and before this contract existed its ticks
/// were delivered on time and discarded, leaving a stranded saga with no safety net at all.
/// </para>
/// <para>
/// <c>BaseSagaService</c> implements this, so a hand-written saga needs nothing beyond being
/// registered with <see cref="SagaServiceCollectionExtensions.AddSagaService{TService}"/>, which
/// exposes it to the router. Do not also register a <c>[Saga]</c>-declared saga this way: it already
/// has a receiver, and two receivers would re-arm every tick twice.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/completion-orchestration#hand-written-sagas</docs>
/// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaWatchdogTickRoutingTests.cs</tests>
public interface ISagaWatchdogParticipant {
  /// <summary>The name ticks are addressed to — the saga name the service arms them with.</summary>
  string SagaName { get; }

  /// <summary>Completes, re-arms or abandons the saga the tick belongs to.</summary>
  /// <param name="tick">The delivered tick.</param>
  /// <param name="cancellationToken">Cancels the recovery attempt.</param>
  /// <returns>What the tick led to.</returns>
  Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(
      SagaCompletionWatchdogTickEvent tick,
      CancellationToken cancellationToken);

  /// <summary>Abandons the run a delivered abandon deadline names, when it is still not final.</summary>
  /// <param name="deadline">The delivered deadline.</param>
  /// <param name="cancellationToken">Cancels the attempt.</param>
  /// <returns><see langword="true"/> when this call abandoned the run.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaWatchdogTickRoutingTests.cs:DeadlineRouter_DeliversADeadlineToTheSagaThatArmedItAsync</tests>
  Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken);

  /// <summary>
  /// Tries to reclaim a closed run's progress when its <see cref="SagaReclaimDueEvent"/> arrives, as
  /// <see cref="SagaReclaimRouter"/> delivers it to a saga service written by hand.
  /// </summary>
  /// <remarks>
  /// <c>BaseSagaService</c> implements it. The default, for a participant that is not one, reclaims nothing.
  /// </remarks>
  /// <param name="due">The delivered trigger.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  /// <returns>What the delivery did.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaWatchdogTickRoutingTests.cs:ReclaimRouter_DeliversATriggerToTheSagaThatScheduledItAsync</tests>
  Task<SagaReclaimOutcome> ReclaimClosedRunAsync(SagaReclaimDueEvent due, CancellationToken cancellationToken)
    => Task.FromResult(SagaReclaimOutcome.Unsupported);

  /// <summary>
  /// Cancels a run on another service's request: answers <see cref="SagaCancelAccepted"/> when the run is canceled (now
  /// or by an earlier cancel), and refuses with <see cref="SagaRunClosedException"/> when another ending won first.
  /// </summary>
  /// <param name="command">The delivered command.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  /// <returns>The answer the sender receives.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#canceling-from-another-service</docs>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_HandWrittenSaga_RoutesThroughTheParticipantAsync</tests>
  Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken);

  /// <summary>
  /// Arms one watchdog tick for each of this saga's incomplete sagas whose chain has ended.
  /// </summary>
  /// <remarks>
  /// Called by the stranded-saga sweep in the maintenance cycle. The default arms nothing, for a
  /// participant that cannot enumerate its sagas; <c>BaseSagaService</c> implements it, and also gives
  /// a closed run it is given its reclaim trigger when it has none (#2744).
  /// </remarks>
  /// <param name="wakes">Which sagas still have a tick, or a reclaim trigger, coming.</param>
  /// <param name="cancellationToken">Cancels the sweep.</param>
  /// <returns>How many ticks this call armed.</returns>
  /// <docs>fundamentals/sagas/completion-orchestration#stranded-sagas</docs>
  Task<int> ArmStrandedSagasAsync(ISagaWakeLookup wakes, CancellationToken cancellationToken)
    => Task.FromResult(0);
}
