// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// #3497: confirms the consumer's own pending gaps (<see cref="IntegrityGapTracker"/>) once a checkpoint interval has
/// passed since each was last looked at, without waiting for its origin's next checkpoint. An origin that goes quiet right
/// after the window that carried a deficit sends its next checkpoint only as a heartbeat; the deficit is confirmed, healed
/// or deferred here instead, by the same rule and under the same gates as a received checkpoint applies.
/// </summary>
/// <remarks>
/// The store's driver registers it beside its checkpoint receptor, and
/// <see cref="Whizbang.Core.Workers.IntegrityDeliveryWorker"/> runs it after each admitted drain pass, so it runs on the
/// maintainer, under the housekeeping idle gate, as the receptor does. With no pending gap it reads nothing.
/// </remarks>
/// <docs>resilience/stream-integrity#a-pending-gap-is-rechecked-without-a-checkpoint</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityCheckpointReceptorTests.Recheck.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/IntegrityDeliveryWorkerTests.cs:AnAdmittedPass_RechecksPendingGapsAfterTheDrain_InsideTheDrain_OnTheWorkersClockAsync</tests>
public interface IIntegrityGapRecheck {
  /// <summary>Confirms every pending gap that is due; a gap first seen since the last call is only timed.</summary>
  /// <param name="services">The pass's scoped services.</param>
  /// <param name="now">The current time, from the caller's clock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  /// <docs>resilience/stream-integrity#a-pending-gap-is-rechecked-without-a-checkpoint</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityCheckpointReceptorTests.Recheck.cs:Recheck_ADeficitOfAnOriginGoneQuiet_IsConfirmedOneIntervalAfterItsFirstSight_NotSoonerAsync</tests>
  Task RecheckPendingGapsAsync(IServiceProvider services, DateTimeOffset now, CancellationToken cancellationToken = default);
}
