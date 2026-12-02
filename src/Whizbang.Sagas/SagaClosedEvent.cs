// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Sagas;

/// <summary>
/// A saga run's books: published once, on the run's own stream, when its ending is decided and every
/// follow-up of that ending (continuations, the outcome signal) is done. Nothing about the run changes
/// after it.
/// </summary>
/// <remarks>
/// <para>
/// Published together with the run's retained closed claim (<c>SagaClosedGuard</c>), so the claim is held
/// if and only if this event was published. Apply it in the saga projection with
/// <c>SagaApplyHelper.TrackClosed</c>.
/// </para>
/// <para>
/// It carries everything of record, because a run's progress can later be reclaimed by truncating its
/// stream up to this event: a rebuild then folds this event alone and must reconstruct the closed row.
/// Failed items are named up to <see cref="SagaOptions.ClosingSummaryFailureLimit"/>; error details are
/// not carried.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#the-closing-event</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:CompletedRun_IsClosedWithTheBooksOnTheClosingEventAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:ClosingEvent_RoundTripsThroughTheFrameworkContextAsync</tests>
[PinnedId("6c1f0e9a-4b7d-4e2a-9f35-8d0b2c7e5a41")]
public class SagaClosedEvent : SagaEventBase, ISagaEvent {

  /// <summary>The name of the saga the run belongs to.</summary>
  public string SagaName { get; set; } = string.Empty;

  /// <summary>The run's entity id: the business entity the saga was initiated for.</summary>
  public Guid EntityId { get; set; }

  /// <summary>The run's stream id; the event is stored on that stream.</summary>
  [StreamId]
  public Guid StreamId { get; set; }

  /// <summary>How the run ended.</summary>
  public SagaStatus FinalStatus { get; set; }

  /// <summary>The outcome signaled for the run, or <see langword="null"/> for a saga that signals none.</summary>
  public SagaOutcome? Outcome { get; set; }

  /// <summary>Why the run ended as it did.</summary>
  public string Reason { get; set; } = string.Empty;

  /// <summary>When the run was initiated, when known.</summary>
  public DateTimeOffset? InitiatedAt { get; set; }

  /// <summary>When the run's ending was decided.</summary>
  public DateTimeOffset FinalAt { get; set; }

  /// <summary>When the books closed.</summary>
  public DateTimeOffset ClosedAt { get; set; }

  /// <summary>How many items the run had.</summary>
  public int TotalItems { get; set; }

  /// <summary>How many items completed.</summary>
  public int CompletedItems { get; set; }

  /// <summary>How many items failed, including items counted as failed because they never started.</summary>
  public int FailedItems { get; set; }

  /// <summary>How many items the counts leave over: neither completed nor failed.</summary>
  public int NotStartedItems { get; set; }

  /// <summary>The failed items, by identifier and error message, up to the configured limit.</summary>
  public IReadOnlyList<SagaClosedItemFailure> Failures { get; set; } = [];

  /// <summary>How many failed items <see cref="Failures"/> does not name.</summary>
  public int FailuresOmitted { get; set; }

  /// <summary>
  /// The abandon timeframe the run was held to, when its saga declares one: beside the run's age it shows whether a
  /// declared timeframe is too short.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#the-closing-event</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:Deadline_RunWithNoOutcome_IsAbandonedRolledBackAndClosedAsync</tests>
  public TimeSpan? AbandonAfter { get; set; }
}

/// <summary>One failed item named on a <see cref="SagaClosedEvent"/>.</summary>
/// <param name="ItemIdentifier">The item's identifier.</param>
/// <param name="ErrorMessage">Its error message, as the item projection recorded it.</param>
/// <docs>fundamentals/sagas/closing-the-books#the-closing-event</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:ClosingEvent_MoreFailuresThanTheLimit_CarriesTheLimitAndTheRestCountAsync</tests>
public sealed record SagaClosedItemFailure(string ItemIdentifier, string? ErrorMessage);
