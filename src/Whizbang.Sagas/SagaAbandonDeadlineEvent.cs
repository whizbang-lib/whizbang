// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Sagas;

/// <summary>
/// A run's abandon deadline: armed once when the run is initiated, scheduled for its initiation time plus the saga's
/// declared <c>AbandonAfter</c>, and delivered back to the saga's service when that time comes.
/// </summary>
/// <remarks>
/// <para>
/// The outbox's <c>scheduled_for</c> is the timer; nothing scans. It is published under the run's
/// <c>saga-deadline:</c> claim, so a redelivered initiation, or a watchdog tick arming the deadline of a run that was
/// open before this release, arms it once. When it arrives on a run that is still not final, the run is abandoned
/// (<see cref="SagaAbandonedEvent"/>); on a run already final or closed it does nothing.
/// </para>
/// <para>
/// It carries no authority of its own: everything it causes is decided under the run's finality claim. It is a
/// framework event delivered the way the watchdog tick is (a generated receptor for a <c>[Saga]</c>, the framework's
/// router for a saga service written by hand), and is not counted as a pending watchdog wake by the stranded-saga
/// sweep.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:Deadline_ArmedOnceAcrossRedeliveredInitiationAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:AbandonmentEvents_RoundTripThroughTheFrameworkContextAsync</tests>
[PinnedId("e84b1bfc-4e54-4728-90e3-10bfd34e9c13")]
public class SagaAbandonDeadlineEvent : SagaEventBase, ISagaEvent, Whizbang.Core.Messaging.ISelfAddressedEvent {

  /// <summary>The name of the saga the run belongs to.</summary>
  public string SagaName { get; set; } = string.Empty;

  /// <summary>The run's entity id: the business entity the saga was initiated for.</summary>
  public Guid EntityId { get; set; }

  /// <summary>The run's stream id; the event is stored on that stream.</summary>
  [StreamId]
  public Guid StreamId { get; set; }

  /// <summary>The abandon timeframe the deadline was armed with.</summary>
  public TimeSpan AbandonAfter { get; set; }

  /// <summary>When the run was initiated, which the deadline is measured from.</summary>
  public DateTimeOffset InitiatedAt { get; set; }
}
