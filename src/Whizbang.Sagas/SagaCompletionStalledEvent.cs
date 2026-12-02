// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;

namespace Whizbang.Sagas;

/// <summary>
/// Concrete stall event the framework emits from <c>BaseSagaService.TryRecoverViaWatchdogTickAsync</c> when a run's
/// watchdog reached its stall limit with nothing left to resolve. Consumers react through a receptor on this type (or
/// <see cref="ISagaCompletionStalledEvent"/>).
/// </summary>
/// <remarks>
/// <para>
/// A stalled run is not final: its ending is not decided, an operator may re-drive it until its declared abandon
/// timeframe elapses, and it is then abandoned (<see cref="SagaAbandonedEvent"/>) and rolled back. Apply it in the saga
/// projection with <c>SagaApplyHelper.TrackStalled</c>.
/// </para>
/// <para>
/// Formerly <c>SagaCompletionAbandonedEvent</c>. Rows stored under that name, and messages in flight under it, still
/// load as this type: the former name is registered as an alias of this one when the assembly loads
/// (<c>SagasJsonContextInitializer</c>).
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#stalled-runs</docs>
/// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:StallLimit_RunIsStalledNotFinalAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:StalledEvent_StoredUnderTheFormerName_StillLoadsAsync</tests>
public class SagaCompletionStalledEvent : SagaEventBase, ISagaCompletionStalledEvent {

  /// <summary>The name of the saga whose run stalled.</summary>
  public string SagaName { get; set; } = string.Empty;

  /// <summary>The run's entity id: the business entity the saga was initiated for.</summary>
  public Guid EntityId { get; set; }

  /// <summary>Stream id this event is bound to (the run's stream).</summary>
  /// <remarks>
  /// The event is stored on this stream, so a perspective can apply it to the run's own row; see
  /// <see cref="SagaFrameworkEventStreamIds"/>.
  /// </remarks>
  [StreamId]
  public Guid StreamId { get; set; }

  /// <summary>How many watchdog ticks were made before the stall.</summary>
  public int RescheduleCount { get; set; }
}
