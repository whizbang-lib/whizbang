// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Sagas;

/// <summary>
/// A run reached its declared abandon timeframe with no outcome: published once, on the run's own stream, under the
/// run's finality claim, so it is the run's ending exactly when no completion or cancel won first.
/// </summary>
/// <remarks>
/// <para>
/// The framework then does what a cancel does: the rollback is signaled at once (<see cref="SagaRolledBackEvent"/> with
/// <c>FinalStatus = Abandoned</c>) for every saga, whether or not it declared <c>[SignalsOutcome]</c>; new work on the
/// run is refused; and its books close (<see cref="SagaClosedEvent"/>) once its in-flight items are quiet. No
/// continuation starts unless the saga named <see cref="SagaContinuationTriggers.Abandoned"/>.
/// </para>
/// <para>
/// Apply it in the saga projection with <c>SagaApplyHelper.TrackAbandoned</c>. A watchdog that merely gave up waiting
/// publishes <see cref="SagaCompletionStalledEvent"/> instead; a stalled run is not final.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:Deadline_RunWithNoOutcome_IsAbandonedRolledBackAndClosedAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:AbandonmentEvents_RoundTripThroughTheFrameworkContextAsync</tests>
[PinnedId("1131f35e-b596-4a6e-a8c4-b24ead6e3fc6")]
public class SagaAbandonedEvent : SagaEventBase, ISagaEvent {

  /// <summary>The name of the saga the run belongs to.</summary>
  public string SagaName { get; set; } = string.Empty;

  /// <summary>The run's entity id: the business entity the saga was initiated for.</summary>
  public Guid EntityId { get; set; }

  /// <summary>The run's stream id; the event is stored on that stream.</summary>
  [StreamId]
  public Guid StreamId { get; set; }

  /// <summary>The abandon timeframe the run was held to.</summary>
  public TimeSpan AbandonAfter { get; set; }

  /// <summary>When the run was initiated, which its deadline was measured from.</summary>
  public DateTimeOffset InitiatedAt { get; set; }

  /// <summary>When the run was abandoned.</summary>
  public DateTimeOffset AbandonedAt { get; set; }
}
