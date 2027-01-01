// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tracing;

namespace Whizbang.Core.Workers;

/// <summary>
/// #2601: the flagged rewinds a drain pair can never ask for. A pair forms only for an event its perspective applies, and a
/// flagged rewind ran only from a pair, so a cursor flagged from an event its perspective does not read (a type this
/// service does not register, or one it registers that the perspective does not apply) was never rewound: its queued row
/// was leased on every pass, nothing was recorded against it, and the cursor stayed flagged.
/// </summary>
public partial class PerspectiveWorker {
  /// <summary>
  /// Rewinds every (stream, perspective) whose fetched rows hold no event its perspective applies and whose stored cursor
  /// is flagged RewindRequired, from the stored trigger, and completes those rows when the rewind completes. A rewind that
  /// throws fails the rows (the bounded retry and the dead-letter bound apply); one that finds nothing to apply (#3464), or is
  /// refused because the history it needs is gone (#3478), is settled at the store; one that did not run leaves them for the
  /// next lease. A perspective with no runner here is left to the unregistered-perspective cleanup.
  /// </summary>
  /// <remarks>
  /// The common case costs one lookup per row: rows whose perspective applies their event are skipped, and only the rest
  /// read their stored cursors (one batch read), so only a flagged cursor takes this path. An unflagged row of a type the
  /// perspective does not read is left as before: a newer instance may read it during a rolling deploy.
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#a-flagged-rewind-with-nothing-to-apply</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.FlaggedWithNothingToApply.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.TriggerThePerspectiveDoesNotRead.cs:ARewindFromAnEventThePerspectiveDoesNotRead_Completes_AndTheCursorIsNoLongerFlaggedAsync</tests>
  private async Task _rewindFlaggedPairsWithNothingToApplyAsync(
      IWorkCoordinator workCoordinator, List<StreamEventData> rows, List<MessageEnvelope<IEvent>> typedEvents,
      IReadOnlyDictionary<string, IReadOnlyList<string>> perspectivesPerEventType, CancellationToken ct) {
    var unapplied = RowsTheirPerspectiveDoesNotApply(rows, typedEvents, perspectivesPerEventType);
    if (unapplied.Count == 0) {
      return;
    }
    Guid[] streams = [.. unapplied.Keys.Select(k => k.StreamId).Distinct()];
    var cursors = await workCoordinator.GetPerspectiveCursorsBatchAsync(streams, ct).ConfigureAwait(false);
    foreach (var cursor in cursors) {
      // #2788: a cursor a rebuild holds is the rebuild's to rewrite; its rewind waits until the hold is released.
      if (cursor.Status.HasFlag(PerspectiveProcessingStatus.RewindRequired)
          && !cursor.HeldByRebuild
          && cursor.RewindTriggerEventId is Guid trigger
          && unapplied.TryGetValue((cursor.StreamId, cursor.PerspectiveName), out var pairRows)) {
        await _rewindFlaggedPairAsync(cursor.StreamId, cursor.PerspectiveName, trigger, pairRows, (cursor.Generation, cursor.LastCommitSequence), ct).ConfigureAwait(false);
      }
    }
  }

  /// <summary>
  /// The fetched rows whose perspective applies none of the batch's typed events for them, by (stream, perspective): an
  /// event the store did not read (a type this service does not register) or one whose type the perspective does not
  /// apply. The collective sink's rows are its own path's.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.FlaggedWithNothingToApply.cs</tests>
  internal static Dictionary<(Guid StreamId, string PerspectiveName), List<StreamEventData>> RowsTheirPerspectiveDoesNotApply(
      List<StreamEventData> rows, List<MessageEnvelope<IEvent>> typedEvents,
      IReadOnlyDictionary<string, IReadOnlyList<string>> perspectivesPerEventType) {
    var typeKeyById = new Dictionary<Guid, string>(typedEvents.Count);
    var keyByType = new Dictionary<Type, string>();
    foreach (var envelope in typedEvents) {
      var type = envelope.Payload.GetType();
      if (!keyByType.TryGetValue(type, out var key)) {
        keyByType[type] = key = TypeNameFormatter.Format(type);
      }
      typeKeyById.TryAdd(envelope.MessageId.Value, key);
    }
    var unapplied = new Dictionary<(Guid StreamId, string PerspectiveName), List<StreamEventData>>();
    foreach (var row in rows) {
      if (row.PerspectiveName is not { } perspective
          || string.Equals(perspective, CollectiveRouting.SINK_PERSPECTIVE_NAME, StringComparison.Ordinal)
          || (typeKeyById.TryGetValue(row.EventId, out var typeKey)
              && PerspectivesFor(perspectivesPerEventType, typeKey).Contains(perspective))) {
        continue;
      }
      if (!unapplied.TryGetValue((row.StreamId, perspective), out var pairRows)) {
        unapplied[(row.StreamId, perspective)] = pairRows = [];
      }
      pairRows.Add(row);
    }
    return unapplied;
  }

  /// <summary>One flagged pair's rewind, in its own scope and under its affinity gate, as a drain pair's rewind runs.</summary>
  private async Task _rewindFlaggedPairAsync(
      Guid streamId, string perspectiveName, Guid trigger, List<StreamEventData> rows,
      (long? Generation, long? CommitSequence) cursor, CancellationToken ct) {
    await using var scope = _scopeFactory.CreateAsyncScope();
    // The registry is there: this path runs only once the worker has read its perspectives from it.
    var runner = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>().GetRunner(perspectiveName, scope.ServiceProvider);
    if (runner is null) {
      return;
    }
    // #3256: nothing here waits on this rewind (the perspective applies none of the rows), so it is a repair: it runs within
    // the instance's budget of them, and past it the rows are left for a later claim.
    if (!_tryTakeRepairRewindSlot()) {
      _deferRepairRewind(streamId, perspectiveName, trigger);
      return;
    }
    var workCoordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    Guid[] workIds = [.. rows.Select(r => r.EventWorkId)];
    LogFlaggedRewindWithNothingToApply(_logger, streamId, perspectiveName, trigger, workIds.Length);
    try {
      await _rewindFlaggedPairUnderGateAsync(scope, runner, workCoordinator, (streamId, perspectiveName, trigger, cursor.Generation, cursor.CommitSequence), workIds, ct)
        .ConfigureAwait(false);
    } finally {
      _releaseRepairRewindSlot();
    }
  }

  /// <summary>
  /// One flagged pair's rewind under its affinity gate, holding a repair rewind slot. A replay that found nothing to apply
  /// is finished by the store, which clears the flag and completes the rows together (<see cref="_settleEmptyRewindAsync"/>);
  /// so is a refused one, whose late event was dropped (<see cref="_settleRefusedRewindAsync"/>).
  /// </summary>
  private async Task _rewindFlaggedPairUnderGateAsync(AsyncServiceScope scope, IPerspectiveRunner runner, IWorkCoordinator workCoordinator,
      (Guid StreamId, string PerspectiveName, Guid Trigger, long? Generation, long? CursorBefore) flag, Guid[] workIds, CancellationToken ct) {
    var (streamId, perspectiveName, trigger, generation, cursorBefore) = flag;
    await WithStreamAffinityGateAsync(streamId, perspectiveName, async _ => {
      _cursorCache.Invalidate(streamId, perspectiveName);
      PerspectiveCursorCompletion result;
      try {
        // #2788: a strict pair's rewind writes carry the generation the flag was read under.
        using var fence = PerspectiveCursorFences.Enter(
          PerspectiveOrderGuarantees.NeverShowsStaleOrder(perspectiveName, _options.OrderGuarantee)
            ? new PerspectiveCursorFence(streamId, perspectiveName, generation ?? 0)
            : null);
        result = await _rewindAndCountAsync(
          runner,
          new RewindRequest(streamId, perspectiveName, trigger, TriggerCommitSequence: null, EventsBehind: null,
            scope.ServiceProvider.GetService<IEventStore>()) { RowsHoldNothingItApplies = true },
          _tracingOptions.CurrentValue.IsEnabled(TraceComponents.Perspectives),
          ct).ConfigureAwait(false);
      } catch (PerspectiveCursorMovedException) {
        // #2788: the cursor moved on since the flag was read; nothing was written, and the next lease reads it again.
        LogPairLeftForMovedCursor(_logger, perspectiveName, streamId);
        return;
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        LogRewindFailed(_logger, ex, perspectiveName, streamId, trigger);
        await _parkLeasedRowsAsync(workIds, ex.Message, MessageFailureReason.Unknown, ct).ConfigureAwait(false);
        return;
      }
      if (result.NothingToReplay) {
        await _settleEmptyRewindAsync(workCoordinator, new EmptyRewind(streamId, perspectiveName, trigger, workIds, generation), ct).ConfigureAwait(false);
        return;
      }
      if (result.DroppedStragglers.Length > 0) {
        await _settleRefusedRewindAsync(workCoordinator, new RefusedRewind(streamId, perspectiveName, trigger, workIds, generation), ct).ConfigureAwait(false);
        return;
      }
      // #2788: the completion names the cursor generation this rewind was read under.
      result = result with { Generation = generation };
      await _completionStrategy.ReportCompletionAsync(result, workCoordinator, ct).ConfigureAwait(false);
      if (result.Status == PerspectiveProcessingStatus.Completed) {
        _recordReplayedPastCursor(result, streamId, perspectiveName, cursorBefore);
        foreach (var workId in workIds) {
          await _perspectiveCompletionChannel.EnqueueEventWorkIdAsync(workId, ct).ConfigureAwait(false);
        }
      }
    }, ct).ConfigureAwait(false);
  }

  /// <summary>
  /// Finishes a flagged rewind that found nothing to apply (#3464): the store clears the flag and completes the rows in one
  /// transaction, so a flag raised meanwhile keeps the row that carries it. No position is reported: none was reached. When
  /// the store does not settle it (a newer flag, or an event the perspective reads after all: one stored during the replay,
  /// or one only a newer instance registers), the rows stay for the next lease, which asks again without replaying a
  /// stream that has not changed.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#a-replay-with-nothing-to-apply</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.EmptyReplay.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.EmptyReplayLoop.cs:AFlaggedStreamAPerspectiveReadsNothingOf_IsReplayedAtMostOnce_AndIsFinishedAsync</tests>
  private async Task _settleEmptyRewindAsync(IWorkCoordinator workCoordinator, EmptyRewind rewind, CancellationToken ct) {
    if (await workCoordinator.SettleEmptyRewindAsync(rewind, ct).ConfigureAwait(false)) {
      LogEmptyRewindSettled(_logger, rewind.PerspectiveName, rewind.StreamId, rewind.TriggerEventId, rewind.EventWorkIds.Count);
    } else {
      LogEmptyRewindNotSettled(_logger, rewind.PerspectiveName, rewind.StreamId, rewind.TriggerEventId);
    }
  }

  /// <summary>
  /// Finishes a flagged rewind the runner refused because the stream's history is gone (#3478): the store clears the flag and
  /// completes the rows in one transaction, and the dropped event is then retired as one the perspective reads is (#1862):
  /// counted, remembered so a copy queued again is covered, and its waiters released. The position is not moved. When a
  /// writer asked for a rewind again meanwhile, nothing is written or retired, and the next lease asks again.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#a-refused-rewind</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.RefusedRewind.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.RefusedRewindLoop.cs</tests>
  private async Task _settleRefusedRewindAsync(IWorkCoordinator workCoordinator, RefusedRewind rewind, CancellationToken ct) {
    if (!await workCoordinator.SettleRefusedRewindAsync(rewind, ct).ConfigureAwait(false)) {
      LogRefusedRewindNotSettled(_logger, rewind.PerspectiveName, rewind.StreamId, rewind.DroppedEventId);
      return;
    }
    Guid[] dropped = [rewind.DroppedEventId];
    _cursorCache.MarkReplayed(rewind.StreamId, rewind.PerspectiveName, dropped);
    _syncEventTracker.MarkProcessedByPerspective(dropped, rewind.PerspectiveName);
    _recordStragglersDropped(rewind.PerspectiveName, dropped.Length);
    LogRefusedRewindSettled(_logger, rewind.PerspectiveName, rewind.StreamId, rewind.DroppedEventId, rewind.EventWorkIds.Count);
  }
}
