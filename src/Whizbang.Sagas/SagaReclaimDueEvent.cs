// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Sagas;

/// <summary>
/// When to try reclaiming a closed run's progress: published together with the run's closing event, scheduled for the
/// close plus the saga's reclaim grace, and delivered back to the saga's service when that time comes.
/// </summary>
/// <remarks>
/// <para>
/// It says when to try, never whether. What decides is the run's bookkeeping, read inside the statement that removes the
/// progress: the retained closed claim, held for at least the grace on the database clock. A trigger that arrives early,
/// twice, or for a run that is not closed removes nothing; an early one is published again for the moment the bookkeeping
/// says the grace ends, and one a guard of the removal deferred (unprocessed work, a hold) for after the retry backoff.
/// </para>
/// <para>
/// The outbox's <c>scheduled_for</c> is the timer; nothing scans. Delivered the way the abandon deadline is: a generated
/// receptor for a <c>[Saga]</c>, the framework's router for a saga service written by hand. It is stored on the run's
/// stream after the closing event, which a reclaim keeps. A saga whose disposition is
/// <see cref="SagaProgressDisposition.Keep"/> publishes none.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Close_SchedulesTheReclaimForTheEndOfTheGraceAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:ReclaimDueEvent_RoundTripsThroughTheFrameworkContextAsync</tests>
[PinnedId("f85a2e45-24cf-4d3f-97b0-1e0525272d13")]
public class SagaReclaimDueEvent : SagaEventBase, ISagaEvent, Whizbang.Core.Messaging.ISelfAddressedEvent {

  /// <summary>The name of the saga the run belongs to.</summary>
  public string SagaName { get; set; } = string.Empty;

  /// <summary>The run's entity id: the business entity the saga was initiated for.</summary>
  public Guid EntityId { get; set; }

  /// <summary>The run's stream id; the event is stored on that stream.</summary>
  [StreamId]
  public Guid StreamId { get; set; }

  /// <summary>When the run's books closed, as the closing event records it.</summary>
  public DateTimeOffset ClosedAt { get; set; }

  /// <summary>How many times this run's reclaim has been tried and published again.</summary>
  public int Attempt { get; set; }
}
