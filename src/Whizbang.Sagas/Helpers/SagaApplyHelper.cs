// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Sagas.Models;

namespace Whizbang.Sagas.Helpers;

/// <summary>
/// Static helpers for saga projection Apply methods. Extract the
/// find-or-create + IsTerminal-dedup + counter-bump pattern that is
/// identical across every saga projection. Apply methods stay pure —
/// these helpers just eliminate mechanical boilerplate.
/// </summary>
/// <remarks>
/// <para>
/// Helpers operate on a saga's embedded item list — the
/// <c>List&lt;TItem&gt;</c> pattern used by consumer projections that
/// surface per-item detail directly on the saga row (for one-roundtrip
/// dashboard rendering). Sagas using the per-item-projection pattern
/// (separate <c>SagaItemModel</c> rows) typically don't call these —
/// counter updates happen in the saga's Apply for the per-item events
/// directly.
/// </para>
/// <para>
/// <c>TItem</c> is constrained to <see cref="SagaItemModel"/> + <c>new()</c>
/// so the helpers can construct a fresh item on first observation.
/// Consumers with domain-specific item types derive from
/// <see cref="SagaItemModel"/> and pass <c>List&lt;MyItem&gt;</c>.
/// </para>
/// </remarks>
public static class SagaApplyHelper {

  /// <summary>
  /// Find-or-create item, mark <see cref="SagaItemState.Completed"/>,
  /// bump <see cref="BaseSagaModel.CompletedItems"/> under
  /// <see cref="SagaItemModel.IsTerminal"/> guard, then call
  /// <see cref="BaseSagaModel.TryComplete"/>.
  /// </summary>
  public static void TrackCompleted<TItem>(
      BaseSagaModel saga,
      List<TItem> items,
      Guid sagaId,
      string sagaName,
      string itemIdentifier,
      DateTimeOffset timestamp,
      string? displayName = null) where TItem : SagaItemModel, new() {

    ArgumentNullException.ThrowIfNull(saga);
    ArgumentNullException.ThrowIfNull(items);

    var item = items.FirstOrDefault(x => x.ItemIdentifier == itemIdentifier);
    if (item is null) {
      item = new TItem {
        SagaId = sagaId,
        SagaName = sagaName,
        ItemIdentifier = itemIdentifier,
        DisplayName = displayName,
        State = SagaItemState.Completed,
        StartedAt = timestamp,
        CompletedAt = timestamp,
        CreatedAt = timestamp,
        UpdatedAt = timestamp,
      };
      items.Add(item);
      saga.CompletedItems++;
    } else if (!item.IsTerminal) {
      item.State = SagaItemState.Completed;
      item.CompletedAt = timestamp;
      item.UpdatedAt = timestamp;
      saga.CompletedItems++;
    }
    saga.UpdatedAt = timestamp;
    saga.TryComplete(itemIdentifier, timestamp);
  }

  /// <summary>
  /// Find-or-create item, mark <see cref="SagaItemState.Failed"/>, bump
  /// <see cref="BaseSagaModel.FailedItems"/> under
  /// <see cref="SagaItemModel.IsTerminal"/> guard, then call
  /// <see cref="BaseSagaModel.TryComplete"/>. The saga continues —
  /// remaining items still get a chance to run. Use
  /// <see cref="TrackFailedFast"/> for sagas where partial completion is
  /// unrecoverable.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Records one item's failure on the saga: the saga and its item list, the identity of both, the message and the time. TrackFailedFast takes the same shape and the two are chosen between at the call site.")]
  public static void TrackFailed<TItem>(
      BaseSagaModel saga,
      List<TItem> items,
      Guid sagaId,
      string sagaName,
      string itemIdentifier,
      string errorMessage,
      DateTimeOffset timestamp,
      string? errorDetails = null,
      string? displayName = null) where TItem : SagaItemModel, new() {

    ArgumentNullException.ThrowIfNull(saga);
    ArgumentNullException.ThrowIfNull(items);

    var item = items.FirstOrDefault(x => x.ItemIdentifier == itemIdentifier);
    if (item is null) {
      item = new TItem {
        SagaId = sagaId,
        SagaName = sagaName,
        ItemIdentifier = itemIdentifier,
        DisplayName = displayName,
        State = SagaItemState.Failed,
        StartedAt = timestamp,
        FailedAt = timestamp,
        ErrorMessage = errorMessage,
        ErrorDetails = errorDetails,
        CreatedAt = timestamp,
        UpdatedAt = timestamp,
      };
      items.Add(item);
      saga.FailedItems++;
    } else if (!item.IsTerminal) {
      item.State = SagaItemState.Failed;
      item.FailedAt = timestamp;
      item.ErrorMessage = errorMessage;
      item.ErrorDetails = errorDetails;
      item.UpdatedAt = timestamp;
      saga.FailedItems++;
    }
    saga.UpdatedAt = timestamp;
    saga.TryComplete(itemIdentifier, timestamp);
  }

  /// <summary>
  /// Records that the watchdog stalled the run, from the perspective that applies <c>SagaCompletionStalledEvent</c>:
  /// <see cref="SagaStatus.Stalled"/>, from an open run.
  /// </summary>
  /// <remarks>
  /// <para>
  /// No item is involved: nothing failed and nothing completed. The run stopped making progress with nothing left to
  /// resolve, and the watchdog stopped waiting for it. A stall is not final; the run's deadline still runs.
  /// </para>
  /// <para>
  /// Formerly <c>TrackAbandoned(BaseSagaModel, DateTimeOffset)</c>, when the stall limit was called abandonment.
  /// </para>
  /// </remarks>
  /// <param name="saga">The saga model the perspective holds.</param>
  /// <param name="timestamp">When the watchdog gave up waiting, from the event.</param>
  /// <returns>Whether this call was the one that recorded it.</returns>
  /// <exception cref="ArgumentNullException"><paramref name="saga"/> is null.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#stalled-runs</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:TrackStalled_RecordsTheStallFromAnOpenRunOnlyAsync</tests>
  public static bool TrackStalled(BaseSagaModel saga, DateTimeOffset timestamp) {
    ArgumentNullException.ThrowIfNull(saga);
    return saga.TryStall(timestamp);
  }

  /// <summary>
  /// Applies a run's <see cref="SagaAbandonedEvent"/> to its projection: <see cref="SagaStatus.Abandoned"/>, from an
  /// open or stalled run. Call it from the perspective's <c>Apply</c> for the abandonment.
  /// </summary>
  /// <remarks>
  /// Idempotent, and a run that already ended keeps its ending. The run's books are recorded later, from its
  /// <see cref="SagaClosedEvent"/>, once its in-flight items are quiet.
  /// </remarks>
  /// <param name="saga">The run's projection.</param>
  /// <param name="abandoned">The run's abandonment.</param>
  /// <returns><see langword="true"/> when this apply recorded the abandonment.</returns>
  /// <exception cref="ArgumentNullException"><paramref name="saga"/> or <paramref name="abandoned"/> is null.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:TrackAbandoned_RecordsTheAbandonmentFromAnOpenOrStalledRunOnlyAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:TrackAbandoned_WithNoSagaOrEvent_SaysWhichArgumentAsync</tests>
  public static bool TrackAbandoned(BaseSagaModel saga, SagaAbandonedEvent abandoned) {
    ArgumentNullException.ThrowIfNull(saga);
    ArgumentNullException.ThrowIfNull(abandoned);
    return saga.TryAbandon(abandoned.AbandonedAt);
  }

  /// <summary>
  /// Applies a run's <see cref="SagaCanceledEvent"/> to its projection: <see cref="SagaStatus.Canceled"/>, from an open
  /// or stalled run. Call it from the perspective's <c>Apply</c> for the cancel.
  /// </summary>
  /// <remarks>
  /// Idempotent, and a run that already ended keeps its ending. The run's books are recorded later, from its
  /// <see cref="SagaClosedEvent"/>, once its in-flight items are quiet.
  /// </remarks>
  /// <param name="saga">The run's projection.</param>
  /// <param name="canceled">The run's cancel.</param>
  /// <returns><see langword="true"/> when this apply recorded the cancel.</returns>
  /// <exception cref="ArgumentNullException"><paramref name="saga"/> or <paramref name="canceled"/> is null.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#canceling-a-run</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:TrackCanceled_RecordsTheCancelFromAnOpenRunOnlyAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:TrackCanceled_WithNoSagaOrEvent_SaysWhichArgumentAsync</tests>
  public static bool TrackCanceled(BaseSagaModel saga, SagaCanceledEvent canceled) {
    ArgumentNullException.ThrowIfNull(saga);
    ArgumentNullException.ThrowIfNull(canceled);
    return saga.TryCancel(canceled.RequestedAt);
  }

  /// <summary>
  /// Applies a run's <see cref="SagaClosedEvent"/> to its projection: the run's books, and
  /// <see cref="BaseSagaModel.ClosedAt"/>. Call it from the perspective's <c>Apply</c> for the closing event.
  /// </summary>
  /// <remarks>
  /// Idempotent: a re-applied closing event changes nothing. The closing event is the whole record of a
  /// closed run, so a projection rebuilt from it alone, after the run's progress was reclaimed, equals the
  /// live closed row.
  /// </remarks>
  /// <param name="saga">The run's projection.</param>
  /// <param name="closed">The run's closing event.</param>
  /// <returns><see langword="true"/> when this apply recorded the closure.</returns>
  /// <exception cref="ArgumentNullException"><paramref name="saga"/> or <paramref name="closed"/> is null.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#the-closing-event</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:ProjectionRebuiltFromTheClosingEventAlone_EqualsTheLiveClosedRowAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:TrackClosed_Twice_RecordsItOnceAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:TrackClosed_WithNoSagaOrEvent_SaysWhichArgumentAsync</tests>
  public static bool TrackClosed(BaseSagaModel saga, SagaClosedEvent closed) {
    ArgumentNullException.ThrowIfNull(saga);
    return saga.TryClose(closed);
  }

  /// <summary>
  /// Record the run's commit-or-rollback outcome, from the perspective that applies
  /// <c>SagaCommittedEvent</c> and <c>SagaRolledBackEvent</c>.
  /// </summary>
  /// <remarks>
  /// Recording it is optional: the framework's one-outcome guarantee is its claim, not this field. It
  /// is what lets a dashboard show a run as rolled back rather than merely failed, and lets a step
  /// that reads staged state check whether the run it belongs to was committed.
  /// </remarks>
  /// <param name="saga">The saga model the perspective holds.</param>
  /// <param name="outcome">The outcome the signal carried (<c>ISagaOutcomeEvent.Outcome</c>).</param>
  /// <param name="timestamp">When it was signaled, from the event.</param>
  /// <returns>Whether this call was the one that recorded it.</returns>
  /// <docs>fundamentals/sagas/commit-rollback#recording-it-on-the-projection</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaOutcomeTests.cs:TheProjectionRecordsTheFirstOutcomeAsync</tests>
  public static bool TrackOutcome(BaseSagaModel saga, SagaOutcome outcome, DateTimeOffset timestamp) {
    ArgumentNullException.ThrowIfNull(saga);
    return saga.TryRecordOutcome(outcome, timestamp);
  }

  /// <summary>
  /// Find-or-create item, mark <see cref="SagaItemState.Failed"/>, bump
  /// <see cref="BaseSagaModel.FailedItems"/> under
  /// <see cref="SagaItemModel.IsTerminal"/> guard, then call
  /// <see cref="BaseSagaModel.TryFailFast"/> — aborts the saga
  /// immediately without waiting for remaining items.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Records one item's failure on the saga: the saga and its item list, the identity of both, the message and the time. Callers pass these straight through from the receptor's own arguments, so a parameter object would be built at every call site and read only here.")]
  public static void TrackFailedFast<TItem>(
      BaseSagaModel saga,
      List<TItem> items,
      Guid sagaId,
      string sagaName,
      string itemIdentifier,
      string errorMessage,
      DateTimeOffset timestamp,
      string? errorDetails = null,
      string? displayName = null) where TItem : SagaItemModel, new() {

    ArgumentNullException.ThrowIfNull(saga);
    ArgumentNullException.ThrowIfNull(items);

    var item = items.FirstOrDefault(x => x.ItemIdentifier == itemIdentifier);
    if (item is null) {
      item = new TItem {
        SagaId = sagaId,
        SagaName = sagaName,
        ItemIdentifier = itemIdentifier,
        DisplayName = displayName,
        State = SagaItemState.Failed,
        StartedAt = timestamp,
        FailedAt = timestamp,
        ErrorMessage = errorMessage,
        ErrorDetails = errorDetails,
        CreatedAt = timestamp,
        UpdatedAt = timestamp,
      };
      items.Add(item);
      saga.FailedItems++;
    } else if (!item.IsTerminal) {
      item.State = SagaItemState.Failed;
      item.FailedAt = timestamp;
      item.ErrorMessage = errorMessage;
      item.ErrorDetails = errorDetails;
      item.UpdatedAt = timestamp;
      saga.FailedItems++;
    }
    saga.UpdatedAt = timestamp;
    saga.TryFailFast(itemIdentifier, timestamp);
  }
}
