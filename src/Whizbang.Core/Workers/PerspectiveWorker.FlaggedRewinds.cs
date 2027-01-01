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
  /// throws fails the rows (the bounded retry and the dead-letter bound apply); one that finds nothing to apply is settled at
  /// the store (#3464); one that did not run leaves them for the next lease. A perspective with no runner here is left to
  /// the unregistered-perspective cleanup.
  /// </summary>
  /// <remarks>
  /// The common case costs one lookup per row: rows whose perspective applies their event are skipped, and only the rest
  /// read their stored cursors (one batch read), so only a flagged cursor takes this path. An unflagged row of a type the
  /// perspective does not read is left as before: a newer instance may read it during a rolling deploy. One a converter
  /// reads (#2837), or another local type does (#3374), is not such a row: what it is here is known, so it is completed,
  /// unless its cursor is flagged, whose rewind is found by that row.
  /// </remarks>
  /// <returns>The work rows completed here.</returns>
  /// <docs>fundamentals/perspectives/rewind#a-flagged-rewind-with-nothing-to-apply</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.FlaggedWithNothingToApply.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.TriggerThePerspectiveDoesNotRead.cs:ARewindFromAnEventThePerspectiveDoesNotRead_Completes_AndTheCursorIsNoLongerFlaggedAsync</tests>
  private async Task<HashSet<Guid>> _settleRowsWithNothingToApplyAsync(
      IWorkCoordinator workCoordinator, List<StreamEventData> rows, List<MessageEnvelope<IEvent>> typedEvents,
      List<StreamEventData> nothingToApply, ConvertedRows converted,
      IReadOnlyDictionary<string, IReadOnlyList<string>> perspectivesPerEventType, CancellationToken ct) {
    var unapplied = RowsTheirPerspectiveDoesNotApply(rows, typedEvents, perspectivesPerEventType);
    if (unapplied.Count == 0) {
      return [];
    }
    Guid[] streams = [.. unapplied.Keys.Select(k => k.StreamId).Distinct()];
    var cursors = await workCoordinator.GetPerspectiveCursorsBatchAsync(streams, ct).ConfigureAwait(false);
    var flagged = cursors.Where(static c => c.Status.HasFlag(PerspectiveProcessingStatus.RewindRequired)).Select(static c => (c.StreamId, c.PerspectiveName)).ToHashSet();
    var read = typedEvents.Select(static e => e.MessageId.Value).ToHashSet();
    HashSet<Guid> settled = [.. nothingToApply
      .Concat(unapplied.Values.SelectMany(static pairRows => pairRows).Where(row => read.Contains(row.EventId) && converted.Read(row.EventType)))
      .Where(row => row.PerspectiveName is not { } perspective || !flagged.Contains((row.StreamId, perspective)))
      .Select(static row => row.EventWorkId)];
    _completeCollectiveSinkWorkRows([.. settled]);
    read.UnionWith(nothingToApply.Select(static row => row.EventId));
    foreach (var cursor in cursors) {
      // #2788: a cursor a rebuild holds is the rebuild's to rewrite; its rewind waits until the hold is released.
      if (cursor.Status.HasFlag(PerspectiveProcessingStatus.RewindRequired)
          && !cursor.HeldByRebuild
          && cursor.RewindTriggerEventId is Guid trigger
          && unapplied.TryGetValue((cursor.StreamId, cursor.PerspectiveName), out var pairRows)) {
        await _rewindFlaggedPairAsync(cursor.StreamId, cursor.PerspectiveName, trigger, pairRows, read, (cursor.Generation, cursor.LastCommitSequence), ct).ConfigureAwait(false);
      }
    }
    return settled;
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
      Guid streamId, string perspectiveName, Guid trigger, List<StreamEventData> rows, HashSet<Guid> read,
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
    var empty = new EmptyRewind(streamId, perspectiveName, trigger, [.. rows.Select(r => r.EventWorkId)], cursor.Generation) {
      ReadAsAnother = _readAsAnother(scope.ServiceProvider, perspectiveName, rows, read),
    };
    LogFlaggedRewindWithNothingToApply(_logger, streamId, perspectiveName, trigger, rows.Count);
    try {
      await _rewindFlaggedPairUnderGateAsync(scope, runner, workCoordinator, empty, cursor.CommitSequence, ct)
        .ConfigureAwait(false);
    } finally {
      _releaseRepairRewindSlot();
    }
  }

  /// <summary>
  /// The stored type names read here for the perspective as another of its types, as its associations were registered with
  /// them: a converter can decline each event of one (#2837), and another local type can take it (#3374). None when a row of
  /// such a type was not read: that is no judgment, and a row completed on the strength of it would be lost.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#a-replay-with-nothing-to-apply</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.EmptyReplay.cs:DrainMode_AFlaggedRewindOverDeclinedEvents_TellsTheStoreWhatItJudgedAsync</tests>
  private string[] _readAsAnother(IServiceProvider services, string perspectiveName, List<StreamEventData> rows, HashSet<Guid> read) {
    var names = RenamedTypeAssociations.From(services.GetService<IMessageTypeCatalog>(), services.GetService<MessageUpcasterPipeline>())
      .Where(type => PerspectivesFor(_perspectivesPerEventType!, type.CurrentName).Contains(perspectiveName))
      .SelectMany(static type => type.FormerNames).ToHashSet(StringComparer.Ordinal);
    return rows.Exists(row => !read.Contains(row.EventId) && names.Contains(EventTypeMatchingHelper.NormalizeTypeName(row.EventType))) ? [] : [.. names];
  }

  // Only a rewind that judges something has to say how far it read.
  private static async Task<EmptyRewind> _readThroughNowAsync(EmptyRewind empty, IEventStore? eventStore, CancellationToken ct) =>
    empty.ReadAsAnother.Count == 0 || eventStore is null
      ? empty
      : empty with { ReadThroughVersion = await eventStore.GetLastSequenceAsync(empty.StreamId, ct).ConfigureAwait(false) };

  /// <summary>
  /// One flagged pair's rewind under its affinity gate, holding a repair rewind slot. A replay that found nothing to apply
  /// is finished by the store, which clears the flag and completes the rows together (<see cref="_settleEmptyRewindAsync"/>).
  /// </summary>
  private async Task _rewindFlaggedPairUnderGateAsync(AsyncServiceScope scope, IPerspectiveRunner runner, IWorkCoordinator workCoordinator,
      EmptyRewind empty, long? cursorBefore, CancellationToken ct) {
    var (streamId, perspectiveName, trigger, workIds, generation) = empty;
    var eventStore = scope.ServiceProvider.GetService<IEventStore>();
    await WithStreamAffinityGateAsync(streamId, perspectiveName, async _ => {
      _cursorCache.Invalidate(streamId, perspectiveName);
      PerspectiveCursorCompletion result;
      try {
        // Asked before the replay, which may not see an event stored after it.
        empty = await _readThroughNowAsync(empty, eventStore, ct).ConfigureAwait(false);
        // #2788: a strict pair's rewind writes carry the generation the flag was read under.
        using var fence = PerspectiveCursorFences.Enter(
          PerspectiveOrderGuarantees.NeverShowsStaleOrder(perspectiveName, _options.OrderGuarantee)
            ? new PerspectiveCursorFence(streamId, perspectiveName, generation ?? 0)
            : null);
        result = await _rewindAndCountAsync(
          runner,
          new RewindRequest(streamId, perspectiveName, trigger, TriggerCommitSequence: null, EventsBehind: null,
            eventStore) { RowsHoldNothingItApplies = true },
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
        await _settleEmptyRewindAsync(workCoordinator, empty, ct).ConfigureAwait(false);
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
}
