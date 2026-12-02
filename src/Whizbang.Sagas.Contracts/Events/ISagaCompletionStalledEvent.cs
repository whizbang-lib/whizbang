// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas;

/// <summary>
/// Framework-emitted event when a run's watchdog reached its stall limit: nothing moved across
/// <c>SagaOptions.MaxConsecutiveStalls</c> checks and the stranded items could not be resolved. The run is
/// <see cref="SagaStatus.Stalled"/>, which is not final. Consumers react to it (page an operator, flip a UI
/// state to "needs attention").
/// </summary>
/// <remarks>
/// <para>
/// Stalled is not abandoned. The run's ending is not decided: an operator may re-drive it
/// (<c>BaseSagaService.ReDriveStalledSagaAsync</c>) any number of times until its declared abandon timeframe
/// elapses, and the run is then abandoned (<c>SagaAbandonedEvent</c>) and rolled back. A receptor that should react
/// to a run truly ending by its deadline handles <c>SagaAbandonedEvent</c> instead.
/// </para>
/// <para>
/// Carries the same <see cref="ISagaEvent.SagaName"/> and <see cref="ISagaEvent.EntityId"/> as the rest of the
/// lifecycle, and <see cref="RescheduleCount"/>, the number of watchdog ticks made before the stall.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#stalled-runs</docs>
/// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:StallLimit_RunIsStalledNotFinalAsync</tests>
public interface ISagaCompletionStalledEvent : ISagaEvent {

  /// <summary>
  /// The reschedule count of the watchdog tick that reached the stall limit: how many ticks the watchdog made
  /// before it stopped waiting. Useful for triage ("we tried N times").
  /// </summary>
  int RescheduleCount { get; }
}
