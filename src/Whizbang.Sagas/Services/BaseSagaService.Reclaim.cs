// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Sagas.Helpers;

namespace Whizbang.Sagas.Services;

// The closed run's reclaim (#2695): scheduled when the books close, attempted when the trigger arrives, decided by the
// run's bookkeeping inside the statement that removes the progress.
public abstract partial class BaseSagaService<TInit, TItemsDispatched, TItemStarted, TItemCompleted, TItemFailed, TCompleted, TReset, THookStarted, THookCompleted> {

  /// <summary>
  /// Schedules the run's reclaim for the close plus the saga's grace, unless the saga keeps its progress. Published right
  /// after the closing event, in the same flush, so it is stored on the saga stream after the closing event and survives
  /// the truncate it triggers.
  /// </summary>
  private async Task _scheduleReclaimAsync(SagaContext ctx, DateTimeOffset closedAt) {
    if (_options.ProgressDispositionFor(_sagaName) == SagaProgressDisposition.Keep) {
      return;
    }
    var due = new SagaReclaimDueEvent { SagaName = _sagaName, EntityId = ctx.EntityId, StreamId = ctx.SagaId, ClosedAt = closedAt };
    await _emitter.PublishAsync(due, closedAt + _options.ReclaimGraceFor(_sagaName)).ConfigureAwait(false);
  }

  /// <summary>
  /// Tries to reclaim a closed run's progress when its <see cref="SagaReclaimDueEvent"/> arrives: the item streams in
  /// batches, the last batch also truncating the saga stream to its closing event.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Each batch is one call of the driver's reclaim, which decides from the run's bookkeeping whether it may: the closed
  /// claim, held for at least the saga's grace on the database clock. This method never checks first. When the bookkeeping
  /// says not yet, the trigger is published again for the moment it says the grace ends; when a guard of the removal
  /// defers it (unprocessed perspective work, a destruction hold, debug mode), after the retry backoff. A run with no
  /// closed claim, a saga stream with no closing event, or a host with no reclaimer is logged and left alone.
  /// </para>
  /// <para>
  /// Repeating a delivery is harmless: what was reclaimed stays reclaimed and nothing is removed twice.
  /// </para>
  /// </remarks>
  /// <param name="due">The delivered trigger.</param>
  /// <param name="cancellationToken">Cancels the call.</param>
  /// <returns>What the delivery did.</returns>
  /// <exception cref="ArgumentNullException"><paramref name="due"/> is null.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_EarlyCommand_IsNotEligibleAndRescheduledAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_PerItemStreams_GoesInBatches_TheLastCarryingTheSagaStreamAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_GeneratedSaga_IsOneCallCarryingTheSagaStreamAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_Deferred_IsPublishedAgainAfterTheBackoffAndStopsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_NotClosedOrNoClosingEvent_StopsAndSchedulesNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_WithNoReclaimerRegistered_StopsAndSchedulesNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_KeptSinceItWasScheduled_ReclaimsNothingAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_Archive_AsksTheReclaimerToArchiveAsync</tests>
  public virtual async Task<SagaReclaimOutcome> ReclaimClosedRunAsync(SagaReclaimDueEvent due, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(due);
    cancellationToken.ThrowIfCancellationRequested();
    var disposition = _options.ProgressDispositionFor(_sagaName);
    if (disposition == SagaProgressDisposition.Keep) {
      return SagaReclaimOutcome.Kept;
    }
    var ctx = new SagaContext(due.StreamId, due.EntityId);
    var items = await LoadItemStreamIdsAsync(ctx, cancellationToken).ConfigureAwait(false);
    Guid[][] batches = [.. items.Distinct().Chunk(_options.ReclaimBatchSize)];
    var calls = Math.Max(batches.Length, 1);
    long streams = 0;
    long truncated = 0;

    for (var index = 0; index < calls; index++) {
      var last = index == calls - 1;
      var result = await _emitter.ReclaimClosedRunAsync(new ClosedRunReclaimRequest {
        ClosedClaimKey = SagaClosedGuard.ClaimKey(_sagaName, ctx.SagaId),
        Grace = _options.ReclaimGraceFor(_sagaName),
        RunStreamId = last ? ctx.SagaId : null,
        // The closing event's type in the form the event store holds it, which marks the point the saga stream keeps.
        ClosingEventType = last ? TypeNameFormatter.Format(typeof(SagaClosedEvent)) : null,
        ItemStreamIds = index < batches.Length ? batches[index] : [],
        Disposition = disposition == SagaProgressDisposition.Archive ? ClosedRunDisposition.Archive : ClosedRunDisposition.Delete,
        BatchIndex = index,
      }, cancellationToken).ConfigureAwait(false);

      if (result is null) {
        LogReclaimUnsupported(_logger, _sagaName, ctx.SagaId, null);
        return SagaReclaimOutcome.Unsupported;
      }
      if (result.Status != ClosedRunReclaimStatus.Reclaimed) {
        return await _afterUnreclaimedAsync(due, ctx, result).ConfigureAwait(false);
      }
      streams += result.ItemStreams;
      truncated += result.EventsTruncated;
    }

    LogReclaimed(_logger, _sagaName, ctx.SagaId, streams, truncated, disposition, null);
    return SagaReclaimOutcome.Reclaimed;
  }

  /// <summary>What a batch that reclaimed nothing leads to: the trigger again, at the time the answer gives, or nothing.</summary>
  private async Task<SagaReclaimOutcome> _afterUnreclaimedAsync(SagaReclaimDueEvent due, SagaContext ctx, ClosedRunReclaimResult result) {
    switch (result.Status) {
      case ClosedRunReclaimStatus.NotEligible when result.EligibleAt is { } eligibleAt:
        await _publishReclaimAgainAsync(due, eligibleAt).ConfigureAwait(false);
        return SagaReclaimOutcome.NotYetEligible;
      case ClosedRunReclaimStatus.NotEligible:
        LogReclaimNotClosed(_logger, _sagaName, ctx.SagaId, null);
        return SagaReclaimOutcome.NotClosed;
      case ClosedRunReclaimStatus.NoClosingEvent:
        LogReclaimNoClosingEvent(_logger, _sagaName, ctx.SagaId, null);
        return SagaReclaimOutcome.NoClosingEvent;
      default:
        LogReclaimDeferred(_logger, _sagaName, ctx.SagaId, result.Status, _options.ReclaimRetryBackoff, null);
        await _publishReclaimAgainAsync(due, _options.TimeProvider.GetUtcNow() + _options.ReclaimRetryBackoff).ConfigureAwait(false);
        return SagaReclaimOutcome.Deferred;
    }
  }

  private Task _publishReclaimAgainAsync(SagaReclaimDueEvent due, DateTimeOffset at) =>
    _emitter.PublishAsync(new SagaReclaimDueEvent {
      SagaName = due.SagaName,
      EntityId = due.EntityId,
      StreamId = due.StreamId,
      ClosedAt = due.ClosedAt,
      Attempt = due.Attempt + 1,
    }, at);

  /// <summary>
  /// The run's item streams, whose progress a reclaim removes: for a saga service with an item repository, each item's
  /// stream as the host's <see cref="ISagaItemStreamIdDeriver"/> derives it (topology A); otherwise none, since a
  /// generated saga writes its progress on the saga stream itself (topology B).
  /// </summary>
  /// <remarks>
  /// Override it for a hand-written saga whose item events live on streams of its own choosing.
  /// </remarks>
  /// <param name="ctx">The run.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The run's item stream ids.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_PerItemStreams_GoesInBatches_TheLastCarryingTheSagaStreamAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Reclaim_GeneratedSaga_IsOneCallCarryingTheSagaStreamAsync</tests>
  protected virtual async Task<IReadOnlyList<Guid>> LoadItemStreamIdsAsync(SagaContext ctx, CancellationToken cancellationToken) {
    if (_itemRepository is null) {
      return [];
    }
    var items = await _itemRepository.GetItemsAsync(ctx.SagaId, cancellationToken).ConfigureAwait(false);
    return [.. items.Select(i => _itemStreams.StreamIdOf(ctx.SagaId, i.ItemIdentifier))];
  }

  [LoggerMessage(EventId = 14, Level = LogLevel.Information, Message = "Reclaimed the progress of closed run {SagaName} {SagaId}: {ItemStreams} item stream(s) and {EventsTruncated} saga stream event(s), disposition {Disposition}")]
  private static partial void LogReclaimed(ILogger logger, string SagaName, Guid SagaId, long ItemStreams, long EventsTruncated, SagaProgressDisposition Disposition, Exception? exception);

  [LoggerMessage(EventId = 15, Level = LogLevel.Information, Message = "The reclaim of closed run {SagaName} {SagaId} was deferred ({Status}); it is tried again in {Backoff}")]
  private static partial void LogReclaimDeferred(ILogger logger, string SagaName, Guid SagaId, ClosedRunReclaimStatus Status, TimeSpan Backoff, Exception? exception);

  [LoggerMessage(EventId = 16, Level = LogLevel.Warning, Message = "A reclaim reached {SagaName} {SagaId}, which has no closed claim; nothing was reclaimed and nothing more is scheduled")]
  private static partial void LogReclaimNotClosed(ILogger logger, string SagaName, Guid SagaId, Exception? exception);

  [LoggerMessage(EventId = 17, Level = LogLevel.Warning, Message = "Closed run {SagaName} {SagaId} has no closing event on its stream, so its progress cannot be truncated to it; nothing was reclaimed and nothing more is scheduled")]
  private static partial void LogReclaimNoClosingEvent(ILogger logger, string SagaName, Guid SagaId, Exception? exception);

  [LoggerMessage(EventId = 18, Level = LogLevel.Warning, Message = "Closed run {SagaName} {SagaId} is due to have its progress reclaimed, but no closed-run reclaimer is registered (a Postgres driver registers one); nothing was reclaimed")]
  private static partial void LogReclaimUnsupported(ILogger logger, string SagaName, Guid SagaId, Exception? exception);
}
