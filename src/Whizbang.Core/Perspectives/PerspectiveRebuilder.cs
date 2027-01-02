// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Events.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Startup;
using Whizbang.Core.ValueObjects;
using static Whizbang.Core.Messaging.ProcessingModeAccessor;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Implements perspective rebuild operations in multiple modes.
/// Used internally by the migration system and available to developers for operational needs.
/// Resolves runners from IPerspectiveRunnerRegistry, queries streams from IEventStoreQuery,
/// and replays events through IPerspectiveRunner.RunAsync.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild</docs>
public sealed partial class PerspectiveRebuilder(
    IServiceScopeFactory scopeFactory,
    ILogger<PerspectiveRebuilder> logger) : IPerspectiveRebuilder {

  private readonly ConcurrentDictionary<string, RebuildStatus> _activeRebuilds = new();

  // One blue-green rebuild of a table at a time, on this instance and through the table's duty across the fleet (#2301).
  private readonly PerspectiveRebuildGuard _guard = new(logger);

  // Batch size for flushing pending cursor completions to IPerspectiveCheckpointCompleter.
  // Matches PerspectiveWorker's intent of amortizing round-trips while still persisting
  // partial progress during long rebuilds.
  private const int COMPLETION_FLUSH_BATCH_SIZE = 50;
  // How many failed stream ids a failed-streams error names before it counts the rest (#2376).
  private const int FAILED_STREAMS_NAMED = 5;

  /// <summary>
  /// #3103: how many times a stream is replayed when its replay fails with a transient database failure, the first attempt
  /// included, with the outbox and inbox batchers' policy (<see cref="Workers.BatchStoreRetry"/>).
  /// </summary>
  internal const int TRANSIENT_ATTEMPTS = 4;

  private static readonly TimeSpan _transientBackoff = TimeSpan.FromMilliseconds(250);
  private static readonly TimeSpan _transientMaxBackoff = TimeSpan.FromSeconds(5);

  /// <summary>#3103: the most failed streams one blue-green rebuild requests a rebuild of after its swap.</summary>
  internal const int MAX_FAILED_STREAMS_REQUESTED = 1000;

  /// <summary>
  /// The <see cref="PerspectiveRebuildCompleted.RowDigestUnavailableReason"/> of a named-record rebuild in a host
  /// that registers no <see cref="IPerspectiveRowDigest"/> (#1372).
  /// </summary>
#pragma warning disable CA1707 // project convention: public const strings use UPPER_CASE with underscores
  public const string ROW_DIGEST_NOT_REGISTERED = "no IPerspectiveRowDigest is registered in this host";
#pragma warning restore CA1707

  // Set once the missing digest has been reported, so a host without one is told once, not once per rebuild.
  private int _digestAbsenceReported;

  /// <inheritdoc/>
  public async Task<RebuildResult> RebuildBlueGreenAsync(string perspectiveName, CancellationToken ct = default) {
    return await _rebuildCoreAsync(perspectiveName, RebuildMode.BlueGreen, streamIds: null, ct, origin: null);
  }

  /// <inheritdoc/>
  public async Task<RebuildResult> RebuildBlueGreenAsync(string perspectiveName, RebuildOrigin origin,
      CancellationToken ct = default) {
    return await _rebuildCoreAsync(perspectiveName, RebuildMode.BlueGreen, streamIds: null, ct, origin);
  }

  /// <inheritdoc/>
  public async Task<RebuildResult> RebuildInPlaceAsync(string perspectiveName, CancellationToken ct = default) {
    return await _rebuildCoreAsync(perspectiveName, RebuildMode.InPlace, streamIds: null, ct, origin: null);
  }

  /// <inheritdoc/>
  public async Task<RebuildResult> RebuildInPlaceAsync(string perspectiveName, RebuildOrigin origin,
      CancellationToken ct = default) {
    return await _rebuildCoreAsync(perspectiveName, RebuildMode.InPlace, streamIds: null, ct, origin);
  }

  /// <inheritdoc/>
  public async Task<RebuildResult> RebuildStreamsAsync(
      string perspectiveName, IEnumerable<Guid> streamIds, CancellationToken ct = default) {
    var ids = streamIds.ToList();
    return await _rebuildCoreAsync(perspectiveName, RebuildMode.SelectedStreams, ids, ct, origin: null);
  }

  /// <inheritdoc/>
  public async Task<RebuildResult> RebuildStreamsAsync(
      string perspectiveName, IEnumerable<Guid> streamIds, RebuildOrigin origin,
      CancellationToken ct = default) {
    var ids = streamIds.ToList();
    return await _rebuildCoreAsync(perspectiveName, RebuildMode.SelectedStreams, ids, ct, origin);
  }

  /// <inheritdoc/>
  public async Task<RebuildResult> RebuildStreamOfRunAsync(
      string perspectiveName, Guid streamId, RebuildOrigin origin, CancellationToken ct = default) =>
    await _rebuildCoreAsync(perspectiveName, RebuildMode.SelectedStreams, [streamId], ct, origin, partOfRun: true);

  /// <inheritdoc/>
  public async Task<IReadOnlyList<Guid>?> ResolveStreamIdsAsync(string perspectiveName, CancellationToken ct = default) {
    await using var scope = scopeFactory.CreateAsyncScope();
    var sp = scope.ServiceProvider;
    // #2718: a host with no perspectives has no registry, and so no streams of any perspective to replay.
    if (sp.GetService<IPerspectiveRunnerRegistry>() is not { } registry) {
      return [];
    }
    return await _resolveStreamIdsToReplayAsync(sp, perspectiveName, _effectiveEventTypes(sp, registry, perspectiveName), ct);
  }

  /// <inheritdoc/>
  public Task<RebuildStatus?> GetRebuildStatusAsync(string perspectiveName, CancellationToken ct = default) {
    _activeRebuilds.TryGetValue(perspectiveName, out var status);
    return Task.FromResult(status);
  }

  /// <summary>
  /// Digests the targeted rows, or returns null with the reason. Never lets a digest failure fail the rebuild: the
  /// digest is evidence about the rebuild, not part of it, and "not known" is an honest value where a wrong one is
  /// not. The failure is a Warning naming the perspective (#1372): at Debug, a deployed service never said why every
  /// rebuild carried no digest.
  /// </summary>
  private async Task<(string? Digest, string? Failure)> _digestOrNullAsync(
      IPerspectiveRowDigest digester, string perspectiveName, IReadOnlyCollection<Guid> streamIds,
      CancellationToken ct) {
    try {
      return (await digester.ComputeAsync(perspectiveName, streamIds, ct), null);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogRowDigestNotComputed(logger, ex, perspectiveName);
      return (null, $"the row digest failed: {TypeNameFormatter.ForLog(ex.GetType())}: {ex.Message}");
    }
  }

  /// <summary>
  /// The reason a named-record rebuild will carry no row digest because the host registers none, reported once per
  /// rebuilder; null when a digest is registered or the mode takes none (#1372).
  /// </summary>
  private string? _digestAbsence(RebuildMode mode, IPerspectiveRowDigest? digester, string perspectiveName) {
    if (mode != RebuildMode.SelectedStreams || digester is not null) {
      return null;
    }
    if (Interlocked.Exchange(ref _digestAbsenceReported, 1) == 0) {
      LogRowDigestNotRegistered(logger, perspectiveName);
    }
    return ROW_DIGEST_NOT_REGISTERED;
  }

  /// <summary>
  /// Counts one replayed stream: rebuilt when the fold wrote its row, when it ends purged (a deleted record, whose
  /// correct result is no row, #1370), when the fold equals the stored row (the read model was already right,
  /// #2252), or when no event produced a model (no row is owed, so it is already correct, #3081); otherwise by why the
  /// row was left untouched (the ordering guard refused the write, or unreported); and apart from all of these when it
  /// had no events for this perspective.
  /// </summary>
  private async Task _countStreamAsync(
      RebuildRun run, Guid streamId, IReadOnlyList<PerspectiveCursorCompletion> completions, CancellationToken ct) {
    var folded = completions.Where(c => c.LastEventId != Guid.Empty).ToList();
    if (folded.Count == 0) {
      run.StreamsWithoutEvents++;
    } else if (folded.Any(c => c.RowChanged)) {
      run.StreamsProcessed++;
    } else if (folded.All(c => c.UnchangedReason == PerspectiveRowUnchangedReason.AlreadyCorrect)) {
      run.StreamsProcessed++;
      run.StreamsAlreadyCorrect++;
    } else if (await _endsPurgedAsync(run, folded, ct)) {
      run.StreamsProcessed++;
      LogRebuildLeftPurged(logger, run.PerspectiveName, streamId);
    } else if (folded.Any(c => c.UnchangedReason == PerspectiveRowUnchangedReason.WriteRefused)) {
      run.StreamsWriteRefused++;
      LogRebuildWriteRefused(logger, run.PerspectiveName, streamId);
    } else if (folded.Any(c => c.UnchangedReason == PerspectiveRowUnchangedReason.NoModel)) {
      // #3081: the perspective's own fold produced no model for this stream, so it owes the stream no row. The rebuild
      // wrote its cursor and nothing else, which is the correct read model: already correct, never a failure.
      run.StreamsProcessed++;
      run.StreamsAlreadyCorrect++;
      run.StreamsWithoutModel++;
    } else {
      // Folded, but the row was left as it was, by a runner that does not say why. Counted apart from a stream with no
      // events, which the "nothing rebuilt" message used to call it (#1346).
      run.StreamsUnchanged++;
    }
  }

  /// <summary>
  /// Whether a stream the fold left untouched ends purged, which makes "no row" the correct result rather than a
  /// write the store refused (#1370). A deleted record's replay starts purged and stays purged, so it writes nothing.
  /// </summary>
  private static async Task<bool> _endsPurgedAsync(
      RebuildRun run, IReadOnlyList<PerspectiveCursorCompletion> completions, CancellationToken ct) {
    if (run.PurgeMarkers is null) {
      return false;
    }
    foreach (var completion in completions.Where(c => c.LastEventId != Guid.Empty)) {
      if (!await run.PurgeMarkers.IsPurgedAsync(completion.StreamId, run.PerspectiveName, ct).ConfigureAwait(false)) {
        return false;
      }
    }
    return true;
  }

  /// <summary>
  /// Publishes one rebuild lifecycle event. Best effort on purpose: a rebuild that did its work must not be
  /// reported as failed because the record of it could not be written, and the caller already has the
  /// <see cref="RebuildResult"/>. The failure is logged at Debug exactly as the rewind path does it.
  /// </summary>
  /// <remarks>
  /// Takes its own scope. The catch in <c>_rebuildCoreAsync</c> runs after that method's scope is disposed, and
  /// the failure event has to go out from there too.
  /// </remarks>
  // A stream of a multi-stream run logs nothing of its own; the run reports once, when it completes
  private void _logRebuildStarting(bool partOfRun, RebuildMode mode, string perspectiveName, int streamCount, bool cursorPersistence) {
    if (!partOfRun) {
      LogRebuildStarting(logger, mode, perspectiveName, streamCount, cursorPersistence);
    }
  }

  private void _logRebuildCompleted(bool partOfRun, RebuildRun run, long elapsedMs) {
    if (!partOfRun) {
      var outcomes = _outcomeCounts(run);
      LogRebuildCompleted(logger, run.Mode, run.PerspectiveName, run.StreamsProcessed, elapsedMs, outcomes);
      var recorded = run.Losses.Losses;
      if (recorded.Count > 0) {
        LogRebuildCompletedWithRecordedLosses(logger, run.Mode, run.PerspectiveName, recorded.Count,
          string.Join(", ", recorded.Select(static l => l.CollectiveId)));
      }
    }
  }

  // How each stream the run looked at ended, as the completion and failed-streams log lines carry it (#2252, #2376)
  private static RebuildOutcomeCounts _outcomeCounts(RebuildRun run) => new(
      run.StreamsProcessed - run.StreamsAlreadyCorrect, run.StreamsAlreadyCorrect, run.StreamsWriteRefused,
      run.StreamsWithoutModel, run.StreamsWithoutEvents, run.FailedStreams.Count);

  /// <summary>How many streams failed to replay, naming the first few, in words an operator can act on (#2376).</summary>
  private static string _failedStreamsError(RebuildRun run) {
    var failed = run.FailedStreams;
    var named = string.Join(", ", failed.Take(FAILED_STREAMS_NAMED));
    var more = failed.Count > FAILED_STREAMS_NAMED ? $" and {failed.Count - FAILED_STREAMS_NAMED} more" : string.Empty;
    // #3103: a blue-green rebuild says what became of the failed streams' live rows, and of their rebuild.
    var kept = run.FailedRowsKept is { } note ? " " + note : string.Empty;
    return $"{failed.Count} of {run.StreamsToReplay} stream(s) failed to replay: {named}{more}.{kept} "
      + $"The {run.StreamsProcessed} stream(s) that rebuilt are kept; each failure is logged with its exception.";
  }

  // How each stream the run folded ended (#2252), copied onto its result
  private static RebuildResult _withOutcomeCounts(RebuildResult result, RebuildRun run) => result with {
    StreamsAlreadyCorrect = run.StreamsAlreadyCorrect,
    StreamsWriteRefused = run.StreamsWriteRefused,
    StreamsWithoutModel = run.StreamsWithoutModel,
    StreamsWithoutEvents = run.StreamsWithoutEvents,
    StreamsFailed = run.FailedStreams.Count,
    // #3031: the collectives the run's replays could not read; a result that carries any never reads as a plain success.
    RecordedLosses = run.Losses.Losses,
  };

  // The row digest for a rebuild of named streams, with why there is none; a stream of a run takes none
  private (IPerspectiveRowDigest? Digester, string? Unavailable) _digesterFor(
      IServiceProvider sp, RebuildMode mode, string perspectiveName, bool partOfRun) {
    if (partOfRun) {
      return (null, null);
    }
    var digester = mode == RebuildMode.SelectedStreams ? sp.GetService<IPerspectiveRowDigest>() : null;
    return (digester, _digestAbsence(mode, digester, perspectiveName));
  }

  private async Task _emitAsync<TEvent>(TEvent rebuildEvent, bool partOfRun = false) where TEvent : IEvent {
    // One stream of a multi-stream run announces nothing of its own: the run reports once, when it completes
    if (partOfRun) {
      return;
    }
    try {
      await using var scope = scopeFactory.CreateAsyncScope();
      var dispatcher = scope.ServiceProvider.GetService<IDispatcher>();
      if (dispatcher is null) { return; }
      // Generic on purpose: PublishAsync routes on TEvent, so passing this as IEvent would publish under the
      // interface and the concrete type's registration would never be consulted.
      await dispatcher.AsSystem().ForAllTenants().PublishAsync(rebuildEvent);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
#pragma warning disable CA1873 // an exception path: the name is read only once publishing failed
      LogRebuildEventNotPublished(logger, ex, TypeNameFormatter.ForLog(typeof(TEvent)));
#pragma warning restore CA1873
    }
  }

  /// <summary>
  /// The perspective's runner, and the registry it came from; false with the reason when there is none. A host with no
  /// perspectives has no registry at all (#2718): it runs no perspective, so it has no runner for this one either.
  /// </summary>
  private static bool _tryGetRunner(
      IServiceProvider sp, string perspectiveName,
      [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPerspectiveRunnerRegistry? registry,
      [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPerspectiveRunner? runner,
      out string noRunner) {
    registry = sp.GetService<IPerspectiveRunnerRegistry>();
    runner = registry?.GetRunner(perspectiveName, sp);
    if (registry is not null && runner is not null) {
      noRunner = string.Empty;
      return true;
    }
    var registered = registry is null ? string.Empty : string.Join(", ", registry.GetRegisteredPerspectives().Select(p => p.ClrTypeName));
    noRunner = $"No runner found for perspective '{perspectiveName}'. Registered: {registered}";
    return false;
  }

  /// <summary>Runs a rebuild of every stream, named streams, or one stream of a multi-stream run.</summary>
  /// <param name="partOfRun">True for one stream of a multi-stream run: it reports nothing of its own (no rebuild events,
  /// no row digests, no Information log), because the run reports once when it completes; its result still says how it
  /// ended, so the stream's outcome records it.</param>
  private async Task<RebuildResult> _rebuildCoreAsync(
      string perspectiveName, RebuildMode mode, List<Guid>? streamIds, CancellationToken ct,
      RebuildOrigin? origin = null, bool partOfRun = false) {

    var sw = Stopwatch.StartNew();
    RebuildRun? run = null;
    // What the caller named, counted before anything filters the list; zero when it named nothing.
    var requested = streamIds?.Count ?? 0;
    // #3186: only a rebuild given no list of streams rewrites every row (an empty list rewrites none).
    var everyStream = streamIds is null;
    // One id per rebuild, so the Started/Completed pair for this run can be found together. Time-ordered so a
    // reader can sort rebuilds without joining anything.
    Guid rebuildStreamId = TrackedGuid.New();
    // #3031: the losses this rebuild's replays meet, collected for its result.
    using var losses = CollectiveReplayLosses.Begin();

    try {
      await using var scope = scopeFactory.CreateAsyncScope();
      var sp = scope.ServiceProvider;

      if (!_tryGetRunner(sp, perspectiveName, out var registry, out var runner, out var noRunner)) {
        await _emitAsync(new PerspectiveRebuildFailed(
            rebuildStreamId, perspectiveName, mode, noRunner, 0, sw.Elapsed, origin), partOfRun);
        return new RebuildResult(perspectiveName, 0, 0, sw.Elapsed, false, noRunner);
      }

      // Cursor persistence: rebuild captures each runner.RunAsync return value and flushes
      // them through IPerspectiveCheckpointCompleter so wh_perspective_cursors reflects the
      // rebuild end-state. Optional dependency — when no driver registers a completer, the
      // rebuilder still updates projections and just skips cursor persistence.
      var completer = sp.GetService<IPerspectiveCheckpointCompleter>();
      run = new RebuildRun(runner, perspectiveName, mode, completer, rebuildStreamId, origin) {
        PartOfRun = partOfRun,
        Losses = losses,
        PurgeMarkers = sp.GetService<IPerspectivePurgeMarkerStore>(),
        // #1931: what the rebuild may read of the archive, and what the ledger says each stream has archived. A host
        // with no archive registers no extents, and every stream rebuilds as it always did.
        ArchivedData = origin?.ArchivedData ?? RebuildArchivedData.Skip,
        ArchivedExtents = sp.GetService<Archival.IArchivedStreamExtents>(),
        StreamReadBatchSize = Math.Max(1, (sp.GetOptionsValue<PerspectiveRebuildOptions>() ?? new PerspectiveRebuildOptions()).StreamReadBatchSize),
        StateSource = sp.GetService<IPerspectiveStateSource>(),
        // #2994: the rule the run's own reads order a stream by, asked once.
        StreamOrder = await StreamOrderRules.InForceAsync(sp, ct),
      };

      // When the caller didn't supply an explicit list, narrow to streams that actually contain
      // events this perspective handles — otherwise we'd iterate every stream for every
      // perspective (most RunAsync calls become no-ops).
      var eventTypes = _effectiveEventTypes(sp, registry, perspectiveName);
      streamIds ??= await _resolveStreamIdsToReplayAsync(sp, perspectiveName, eventTypes, ct);
      var resolved = streamIds.Count;
      streamIds = await _withoutStateBasedStreamsAsync(sp, registry, perspectiveName, streamIds, ct);
      run.StreamsRefused = resolved - streamIds.Count;
      run.StreamsToReplay = streamIds.Count;

      await _flushWriteBehindAsync(sp, perspectiveName, requested > 0 ? streamIds : null, ct);

      // #3186: what waits on a rewrite of every row (a protected member's change of stored form) is asked now, before
      // anything is replayed, so a change made after this point is not taken as rewritten.
      var settlements = await _beginSettlementsAsync(sp, perspectiveName, everyStream, ct);

      // Blue-green needs a driver that can build and swap a shadow table. Without one the rebuild
      // replays in place, as it always did, and says so rather than claiming a swap it never made.
      var keyed = runner is IKeyedPerspectiveRunner;
      var swapper = _swapperFor(sp, mode, keyed, perspectiveName);

      _logRebuildStarting(partOfRun, mode, perspectiveName, streamIds.Count, completer != null);
      await _emitAsync(new PerspectiveRebuildStarted(
          rebuildStreamId, perspectiveName, mode, streamIds.Count, DateTimeOffset.UtcNow, origin), partOfRun);

      // Only for a rebuild of named streams. The targeted set is known and small there, so the digest costs in
      // proportion to the repair; a whole-perspective rebuild would have to hash the table it is about to
      // replace. Taken after the state-based guard has filtered the list, so it describes the rows actually
      // replayed rather than the rows asked for.
      var (digester, digestUnavailable) = _digesterFor(sp, mode, perspectiveName, partOfRun);
      var (digestBefore, digestBeforeFailure) = digester is null
          ? (null, null)
          : await _digestOrNullAsync(digester, perspectiveName, streamIds, ct);
      digestUnavailable ??= digestBeforeFailure;

      // Set ambient processing mode so lifecycle receptors are suppressed during rebuild
      // unless they opt in with [FireDuringReplay]
      var previousMode = Current;
      var previousArchivedData = RebuildArchivedDataAccessor.Current;
      Current = ProcessingMode.Rebuild;
      // The readers a replay calls (the event store's archive seam, the collective replay) honor the choice (#1931).
      RebuildArchivedDataAccessor.Current = run.ArchivedData;
      try {
        if (swapper is null) {
          // In place, each batch's rows are written together through the write sink (#2522). Blue-green writes a shadow
          // table, which the prepared writes do not name, so it keeps its own writes (the staging load, #2248).
          // A keyed stream owns many rows, which the set-based batch (one row per stream) cannot write (#3013).
          run.BatchWrites = keyed ? null : _batchWritesFor(sp, perspectiveName);
          // #2788: a rebuild that writes the live table of a perspective that never shows a stale order holds each stream
          // it rewrites, so a worker's write never lands between its own. A blue-green rebuild writes a shadow the workers
          // never write, and catches it up with the live table closed to them.
          run.Holds = _strictHoldsFor(sp, perspectiveName);
          await _replayStreamsAsync(run, streamIds, RebuildPhase.Replaying, ct);
        } else {
          var modelTypeName = registry.GetRegisteredPerspectives().FirstOrDefault(p => p.ClrTypeName == perspectiveName)?.ModelType;
          await _rebuildBlueGreenAsync(run, sp, swapper, new ChangeQuery(sp, eventTypes, modelTypeName), modelTypeName, streamIds, ct);
        }
      } finally {
        Current = previousMode;
        RebuildArchivedDataAccessor.Current = previousArchivedData;
      }

      // The staged rebuild's EVICT stage (stream groups): a rebuild replays from the log, so it
      // resurrects rows whose group-cascade eviction happened before the rebuild — and the
      // cascade's edge (the journal) cannot re-fire, because the origin rows are long gone. The
      // level-triggered repair is PRESENCE: drop this follower's rows for streams absent from ALL
      // of its groups' announcers (their live tables materialize the eviction decisions —
      // decisions, not rules). Conservative all-absent rule; holds honored; direct announcers
      // only in v1 (no Bridge transitivity in presence).
      // Scoped to the streams named, which are the only ones replayed; a rebuild of every stream checks the whole table
      await _streamGroupPresenceReconcileAsync(perspectiveName, sp, requested > 0 ? streamIds : null, ct);

      sw.Stop();
      // A caller that names streams is asserting they exist. Rebuilding none of them is not success, whether every
      // one was refused or none had events: reporting it green is how 32 rows sat unrepaired through a clean run.
      if (run.StreamsSkipped > 0) {
        LogStreamsSkippedForArchivedData(logger, perspectiveName, run.StreamsSkipped, run.ArchivedData);
      }
      // A stream skipped for its archived data is reported as skipped, not as a stream nothing rebuilt (#1931).
      if (requested > 0 && run.StreamsProcessed == 0 && run.StreamsSkipped == 0) {
        var nothingRebuilt = _nothingRebuiltError(requested, run);
        LogRebuildNothingRebuilt(logger, mode, perspectiveName, requested, run.StreamsRefused);
        await _emitAsync(new PerspectiveRebuildFailed(
            rebuildStreamId, perspectiveName, mode, nothingRebuilt, 0, sw.Elapsed, origin), partOfRun);
        return _withOutcomeCounts(new RebuildResult(perspectiveName, 0, run.EventsReplayed, sw.Elapsed, false, nothingRebuilt) {
          StreamsRequested = requested,
          StreamsRefused = run.StreamsRefused,
        }, run);
      }
      // A stream that failed to replay was logged and passed over so the rest could rebuild, and they are kept; but the
      // rebuild is not a success, and says how many failed rather than reading as a clean run (#2376).
      if (run.FailedStreams.Count > 0) {
        var failedStreams = _failedStreamsError(run);
        var outcomes = _outcomeCounts(run);
        LogRebuildFinishedWithFailedStreams(logger, mode, perspectiveName, run.FailedStreams.Count, run.StreamsToReplay,
          sw.ElapsedMilliseconds, outcomes);
        await _emitAsync(new PerspectiveRebuildFailed(
            rebuildStreamId, perspectiveName, mode, failedStreams, run.StreamsProcessed, sw.Elapsed, origin), partOfRun);
        return _withOutcomeCounts(new RebuildResult(perspectiveName, run.StreamsProcessed, run.EventsReplayed, sw.Elapsed, false, failedStreams) {
          StreamsRequested = requested,
          StreamsRefused = run.StreamsRefused,
          StreamsPurged = run.StreamsPurged,
          StreamsSkipped = run.StreamsSkipped,
        }, run);
      }
      await _settleAsync(settlements, run, swapped: swapper is not null, ct);
      _logRebuildCompleted(partOfRun, run, sw.ElapsedMilliseconds);
      var (digestAfter, digestAfterFailure) = digester is null
          ? (null, null)
          : await _digestOrNullAsync(digester, perspectiveName, streamIds, ct);
      digestUnavailable ??= digestAfterFailure;
      await _emitAsync(new PerspectiveRebuildCompleted(
          rebuildStreamId, perspectiveName, mode, run.StreamsProcessed, run.EventsReplayed, sw.Elapsed, origin,
          digestBefore, digestAfter, digestUnavailable), partOfRun);

      return _withOutcomeCounts(new RebuildResult(perspectiveName, run.StreamsProcessed, run.EventsReplayed, sw.Elapsed, true, null) {
        StreamsRequested = requested,
        StreamsRefused = run.StreamsRefused,
        StreamsPurged = run.StreamsPurged,
        StreamsSkipped = run.StreamsSkipped,
      }, run);
    } catch (Exception ex) {
      sw.Stop();
      var streamsProcessed = run?.StreamsProcessed ?? 0;
      LogRebuildFailed(logger, ex, mode, perspectiveName, streamsProcessed, sw.ElapsedMilliseconds);
      await _emitAsync(new PerspectiveRebuildFailed(
          rebuildStreamId, perspectiveName, mode, ex.Message, streamsProcessed, sw.Elapsed, origin), partOfRun);
      return new RebuildResult(perspectiveName, streamsProcessed, run?.EventsReplayed ?? 0, sw.Elapsed, false, ex.Message) {
        StreamsRequested = requested,
        StreamsRefused = run?.StreamsRefused ?? 0,
      };
    } finally {
      _activeRebuilds.TryRemove(perspectiveName, out _);
    }
  }

  /// <summary>
  /// #3186: asks each registered <see cref="IPerspectiveRewriteSettlement"/> what waits on this rebuild, for a rebuild of
  /// every stream only (one of named streams, or one stream of a run, rewrites only some rows, or none). A settlement that
  /// fails is logged and left out; it never fails the rebuild.
  /// </summary>
  private async Task<List<Func<CancellationToken, ValueTask>>> _beginSettlementsAsync(
      IServiceProvider sp, string perspectiveName, bool everyStream, CancellationToken ct) {
    var settlements = new List<Func<CancellationToken, ValueTask>>();
    if (!everyStream) {
      return settlements;
    }
    foreach (var settlement in sp.GetServices<IPerspectiveRewriteSettlement>()) {
      try {
        if (await settlement.BeginAsync(perspectiveName, ct).ConfigureAwait(false) is { } settle) {
          settlements.Add(settle);
        }
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        LogSettlementFailed(logger, ex, perspectiveName);
      }
    }
    return settlements;
  }

  /// <summary>
  /// #3186: settles what waited on this rebuild, once it has rewritten every row: a swap replaced the table with the rows
  /// it replayed; in place, a refused (state-based) stream's row was left as it was, so nothing settles. A settlement that
  /// fails is logged; the rebuild's rows stand, and the next whole rebuild settles it.
  /// </summary>
  private async Task _settleAsync(List<Func<CancellationToken, ValueTask>> settlements, RebuildRun run, bool swapped, CancellationToken ct) {
    if (!swapped && run.StreamsRefused > 0) {
      return;
    }
    foreach (var settle in settlements) {
      try {
        await settle(ct).ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        LogSettlementFailed(logger, ex, run.PerspectiveName);
      }
    }
  }

  /// <summary>
  /// The shadow-table swapper a blue-green rebuild writes through, or null to rebuild in place: a mode other than
  /// blue-green, a driver with no shadow-table support, or a keyed perspective (#3013), which replaces each stream's rows
  /// whole, in its own transaction, against the live table. A blue-green rebuild that runs in place says so.
  /// </summary>
  private IPerspectiveTableSwapper? _swapperFor(IServiceProvider sp, RebuildMode mode, bool keyed, string perspectiveName) {
    if (mode != RebuildMode.BlueGreen) {
      return null;
    }
    if (keyed) {
      LogKeyedBlueGreenInPlace(logger, perspectiveName);
      return null;
    }
    var swapper = sp.GetService<IPerspectiveTableSwapper>();
    if (swapper is null) {
      LogBlueGreenInPlace(logger, perspectiveName);
    }
    return swapper;
  }

  /// <summary>
  /// Flushes the write-behind models held for the perspective before the rebuild reads a row (#2533), so a model held
  /// before the rebuild is written now rather than over the rebuild later, where only the version check of its merged
  /// write would meet it: every model of the perspective for a rebuild of every stream (<paramref name="streamIds"/>
  /// null), the named streams' models otherwise. A host whose worker holds nothing, or runs no worker, has nothing to flush.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDrainModeTests.WriteBehindRebuild.cs</tests>
  private static Task _flushWriteBehindAsync(
      IServiceProvider sp, string perspectiveName, IReadOnlyCollection<Guid>? streamIds, CancellationToken ct) =>
    sp.GetService<Workers.PerspectiveWorker>() is { } worker
      ? worker.FlushWriteBehindForRebuildAsync(perspectiveName, streamIds, ct)
      : Task.CompletedTask;

  /// <summary>
  /// Why a rebuild of named streams rebuilt none of them, in words an operator can act on. A fold that produced no model
  /// is not among the reasons: it owes no row, so it counts as rebuilt (#3081).
  /// </summary>
  private static string _nothingRebuiltError(int requested, RebuildRun run) =>
    run.StreamsRefused == requested
      ? $"None of the {requested} requested stream(s) was rebuilt: all {run.StreamsRefused} are state-based (ephemeral or compacted) and not a rebuildable source of truth."
      : $"None of the {requested} requested stream(s) was rebuilt: {run.StreamsRefused} refused as state-based, "
        + $"{run.StreamsWriteRefused} folded but the row's ordering guard refused the write, "
        + $"{run.StreamsUnchanged} folded but left the row unchanged (the store refused the write), "
        + $"{run.FailedStreams.Count} failed to replay, "
        + $"{run.StreamsWithoutEvents} had no events for this perspective.";

  /// <summary>
  /// StateBased streams (ephemeral OR compacted) are NOT a rebuildable source of truth — an ephemeral
  /// stream's events self-destruct + bodies are reaped, a compacted stream replays only to its Compacted
  /// origin — so replaying one from events would corrupt the projection. Refuse them up front (the runtime
  /// backstop to the compile-time analyzer). Optional dependency: an absent coordinator = no filtering,
  /// so engines without the flags are unaffected.
  /// </summary>
  /// <remarks>
  /// A stream an allowed pair mixed (#2255) is not refused for a read model that applies only the pair's Sourced type: the
  /// pair's ephemeral type, under every stored name, is passed over for it (<see cref="MixedStreamAllowance.IgnoredByRebuild"/>).
  /// The opted-in read model applies the ephemeral type, so its full rebuild of the stream stays refused.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderTests.cs:RebuildStreamsAsync_AnAllowedMixedStream_RebuildsForADurableOnlyReadModel_AndStaysRefusedForTheOptedInOneAsync</tests>
  private async Task<List<Guid>> _withoutStateBasedStreamsAsync(
      IServiceProvider sp, IPerspectiveRunnerRegistry registry, string perspectiveName, List<Guid> streamIds, CancellationToken ct) {
    var stateBasedSet = await PerspectiveRebuildRefusals.StateBasedAmongAsync(sp, registry, perspectiveName, streamIds, ct);
    if (stateBasedSet.Count == 0) {
      return streamIds;
    }
    var kept = new List<Guid>(streamIds.Count);
    foreach (var id in streamIds) {
      if (stateBasedSet.Contains(id)) {
        LogRebuildRefusedEphemeral(logger, perspectiveName, id);
      } else {
        kept.Add(id);
      }
    }
    return kept;
  }

  /// <summary>
  /// Replays <paramref name="streamIds"/> as one phase of the rebuild, reporting the phase's progress through
  /// <see cref="GetRebuildStatusAsync"/>, and flushes the cursor completions it queued.
  /// </summary>
  private async Task _replayStreamsAsync(RebuildRun run, IReadOnlyList<Guid> streamIds, RebuildPhase phase, CancellationToken ct) {
    var status = new RebuildStatus(run.PerspectiveName, run.Mode, streamIds.Count, 0, run.StartedAt) { Phase = phase };
    _activeRebuilds[run.PerspectiveName] = status;
    var processed = 0;
    // The run collects the events re-keyed onto each row while it reads the streams, and folds each such row once,
    // from its own stream and every source it found (#1820).
    // What the ledger says each stream of the phase has archived, asked once for the phase (#1931).
    var extents = run.ArchivedExtents is null
      ? _noArchivedStreams
      : await run.ArchivedExtents.GetExtentsAsync(streamIds, ct);
    using (RebuildRekeyLedger.Begin(run.Rekeys)) {
      // The streams' events are read a batch at a time, with one read per batch rather than one per stream (#2513).
      foreach (var batch in streamIds.Chunk(run.StreamReadBatchSize)) {
        ct.ThrowIfCancellationRequested();
        // The batch's rows read their tenant's collectives once between them, as they read their own events.
        using var collectives = CollectiveReplayBatch.Begin();
        await _holdBatchAsync(run, batch, ct);
        try {
          var read = await _readBatchAsync(run, batch, extents, ct);
          var batchState = _planBatchState(run, read);
          var written = await _writeBatchAsync(run, batch, read, batchState, ct);
          foreach (var streamId in batch) {
            ct.ThrowIfCancellationRequested();
            using var fence = PerspectiveCursorFences.Enter(_heldFence(run, streamId));
            processed = await _replayStreamAsync(
              run, streamId, extents.GetValueOrDefault(streamId, Archival.ArchivedStreamExtent.None),
              new StreamRead(read?.GetValueOrDefault(streamId), batchState, written?.GetValueOrDefault(streamId)), status, processed, ct);
          }
          await _completeHeldAsync(run, ct);
        } finally {
          await _releaseHeldAsync(run);
        }
      }
    }
    foreach (var (row, sources) in run.Rekeys.TakeTouched()) {
      ct.ThrowIfCancellationRequested();
      await _foldRekeyedRowAsync(run, row, sources, ct);
    }
    await _flushPendingCompletionsAsync(run, processed, streamIds.Count, ct);
  }

  /// <summary>
  /// The blue-green rebuild. Every stream is replayed into a shadow table while readers keep the live table,
  /// which nothing in the rebuild touches. Writers keep writing the live table meanwhile, so the shadow is then
  /// caught up with the streams whose events were committed after the rebuild read them: up to
  /// <see cref="BlueGreenRebuildOptions.MaxCatchUpPasses"/> times while the live table stays open, and a last time
  /// inside the swap, with the live table closed to writers and still open to readers. The swap is one
  /// transaction, so a reader sees the old table or the new one, never anything between.
  /// </summary>
  /// <remarks>
  /// A caught-up stream's shadow row is deleted and the stream replayed whole, so it is folded exactly as the
  /// first pass folded it. A failed rebuild drops the shadow table and leaves the live one as it was.
  /// </remarks>
  private async Task _rebuildBlueGreenAsync(
      RebuildRun run, IServiceProvider sp, IPerspectiveTableSwapper swapper, ChangeQuery changes,
      string? modelTypeName, List<Guid> streamIds, CancellationToken ct) {
    // The table registry is keyed by the MODEL's type name, which is what the schema pass writes (its
    // generator says so in as many words), while a rebuild is named by its PERSPECTIVE. Asking for the
    // perspective matched no row, so every blue-green rebuild threw "no registered table" before replaying
    // anything (#1308). A perspective missing from the runner registry has no model name to ask by; it has
    // no table either, so it falls back and fails below for the reason it would have anyway.
    var tableKey = modelTypeName ?? run.PerspectiveName;
    var table = await swapper.FindTableAsync(tableKey, ct).ConfigureAwait(false)
      ?? throw new InvalidOperationException(
        $"Perspective '{run.PerspectiveName}' (looked up as '{tableKey}') has no registered table, so there is " +
        "nothing to rebuild blue-green.");
    var options = sp.GetOptionsValue<BlueGreenRebuildOptions>() ?? new BlueGreenRebuildOptions();

    // Two rebuilds of one table share its shadow, and creating the shadow drops one left behind, so a second rebuild
    // would destroy the first one's replay. The table's duty is held until the swap is done (#2301); a rebuild that
    // cannot take it fails before it touches anything, as any rebuild that cannot start fails: with the reason.
    var entry = await _guard.TryEnterAsync(
      table, sp.GetService<IDutyElector>(), sp.GetService<TimeProvider>() ?? TimeProvider.System, ct).ConfigureAwait(false);
    await using var guard = entry.Held ?? throw new InvalidOperationException(entry.IsInFlight
      ? $"Perspective '{run.PerspectiveName}' was not rebuilt: another blue-green rebuild of {table} is in flight, on this " +
        "instance or another. Run it again once that rebuild has finished."
      : $"Perspective '{run.PerspectiveName}' was not rebuilt: it {entry.Refusal}.");

    var mark = await changes.WatermarkAsync(ct).ConfigureAwait(false);
    var shadow = await swapper.CreateShadowAsync(table, ct).ConfigureAwait(false);
    LogBlueGreenShadowCreated(logger, run.PerspectiveName, table, shadow);
    try {
      using var redirect = PerspectiveTableRedirect.Begin(table, shadow);
      await _loadShadowAsync(run, swapper, shadow, options, streamIds, ct).ConfigureAwait(false);

      for (var pass = 0; pass < options.MaxCatchUpPasses; pass++) {
        var next = await changes.WatermarkAsync(ct).ConfigureAwait(false);
        var changed = await changes.StreamsChangedSinceAsync(mark, streamIds, ct).ConfigureAwait(false);
        mark = next;
        if (changed.Count == 0) {
          break;
        }
        await _catchUpAsync(run, swapper, shadow, changed, RebuildPhase.CatchingUp, ct).ConfigureAwait(false);
      }

      var swap = new PerspectiveTableSwap(table, shadow, options.KeepPreviousTable, options.SwapLockTimeout);
      var previous = await swapper.SwapAsync(swap, async lockedCt => {
        var changed = await changes.StreamsChangedSinceAsync(mark, streamIds, lockedCt).ConfigureAwait(false);
        await _catchUpAsync(run, swapper, shadow, changed, RebuildPhase.Swapping, lockedCt).ConfigureAwait(false);
        // #3103: the swap never drops a row it could not rebuild: each failed stream's live row goes into the shadow,
        // with the live table closed to writers, so the row swapped in is the one live now.
        await _keepFailedStreamsLiveRowsAsync(run, swapper, table, shadow, lockedCt).ConfigureAwait(false);
      }, ct).ConfigureAwait(false);
      LogBlueGreenSwapped(logger, run.PerspectiveName, table, previous ?? "(dropped)");
      await _requestRebuildOfFailedStreamsAsync(run, sp, ct).ConfigureAwait(false);
    } catch {
      await _dropShadowAsync(swapper, run.PerspectiveName, shadow).ConfigureAwait(false);
      throw;
    }
  }

  /// <summary>
  /// The first pass of a blue-green rebuild: every stream replayed into the empty shadow table. By default through a
  /// staging load (#2248): the shadow's secondary indexes are dropped, the rows the stores write are held and loaded in
  /// chunks, and the indexes are built once every row is in, before the catch-up writes through them. Switched off
  /// (<see cref="BlueGreenRebuildOptions.StagingLoad"/>), each row is upserted on its own.
  /// </summary>
  private async Task _loadShadowAsync(
      RebuildRun run, IPerspectiveTableSwapper swapper, string shadow, BlueGreenRebuildOptions options,
      List<Guid> streamIds, CancellationToken ct) {
    if (!options.StagingLoad) {
      await _replayStreamsAsync(run, streamIds, RebuildPhase.Replaying, ct).ConfigureAwait(false);
      return;
    }
    var load = new PerspectiveStagingLoad(shadow, options.StagingChunkRows);
    var deferred = await swapper.DeferIndexesAsync(shadow, ct).ConfigureAwait(false);
    run.Staging = load;
    try {
      using (PerspectiveStagingLoad.Begin(load)) {
        await _replayStreamsAsync(run, streamIds, RebuildPhase.Replaying, ct).ConfigureAwait(false);
      }
    } finally {
      run.Staging = null;
    }
    LogStagingLoaded(logger, run.PerspectiveName, shadow, load.RowsLoaded, deferred.Count);
    await swapper.BuildDeferredIndexesAsync(shadow, deferred, ct).ConfigureAwait(false);
  }

  /// <summary>
  /// Writes the rows the staging load holds, and fails the stream of every row the table refused: its cursor is not
  /// written and it no longer counts as rebuilt. Runs before any cursor is written, so no cursor names a row the table
  /// does not hold.
  /// </summary>
  private async Task _flushStagingAsync(RebuildRun run, CancellationToken ct) {
    if (run.Staging is not { } load) {
      return;
    }
    await load.FlushAsync(ct).ConfigureAwait(false);
    foreach (var refused in load.TakeRefused()) {
      run.PendingCompletions?.RemoveAll(c => c.StreamId == refused.RowId);
      var stream = run.StagedRowStreams.GetValueOrDefault(refused.RowId, refused.RowId);
      if (!run.FailedStreams.Contains(stream)) {
        run.FailedStreams.Add(stream);
        run.StreamsProcessed--;
      }
      LogStagedRowRefused(logger, refused.Error, run.PerspectiveName, refused.RowId, stream);
    }
  }

  /// <summary>
  /// #3103: copies the live row of each stream the rebuild failed to replay into the shadow, replacing anything the shadow
  /// holds for it, so the swap keeps the row it could not rebuild. A swapper that cannot copy refuses, and the rebuild
  /// fails before its swap with the live table as it was.
  /// </summary>
  private static async Task _keepFailedStreamsLiveRowsAsync(
      RebuildRun run, IPerspectiveTableSwapper swapper, string table, string shadow, CancellationToken ct) {
    if (run.FailedStreams.Count == 0) {
      return;
    }
    await swapper.CopyRowsAsync(table, shadow, [.. run.FailedStreams.Distinct()], ct).ConfigureAwait(false);
    run.FailedRowsKept = "Their live rows were kept unchanged in the rebuilt table.";
  }

  /// <summary>
  /// #3103: once the swap kept the failed streams' live rows, a rebuild of those streams alone is requested, at most
  /// <see cref="MAX_FAILED_STREAMS_REQUESTED"/> of them, through the service's rebuild request handling. What became of the
  /// request is said in the rebuild's outcome; a request that fails never fails the rebuild, whose rows are kept.
  /// </summary>
  private async Task _requestRebuildOfFailedStreamsAsync(RebuildRun run, IServiceProvider sp, CancellationToken ct) {
    if (run.FailedRowsKept is null) {
      return;
    }
    const string KEPT = "Their live rows were kept unchanged in the rebuilt table";
    var handler = sp.GetService<IPerspectiveRebuildRequestHandler>();
    if (handler is null) {
      run.FailedRowsKept = KEPT + "; this service has no rebuild request handler, so rebuild them with RebuildStreamsAsync.";
      return;
    }
    Guid[] requested = [.. run.FailedStreams.Distinct().Take(MAX_FAILED_STREAMS_REQUESTED)];
    try {
      await handler.HandleAsync(new Commands.System.RebuildPerspectiveCommand(
        [run.PerspectiveName], RebuildMode.SelectedStreams, IncludeStreamIds: requested,
        RequestedBy: "blue-green rebuild, for the streams it failed to replay (#3103)"), ct).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogFailedStreamsRebuildNotRequested(logger, ex, run.PerspectiveName, requested.Length);
      run.FailedRowsKept = KEPT + $"; requesting their rebuild failed ({ex.Message}), so rebuild them with RebuildStreamsAsync.";
      return;
    }
    run.FailedRowsKept = requested.Length < run.FailedStreams.Distinct().Count()
      ? KEPT + $", and a rebuild of the first {requested.Length} of them was requested; rebuild the rest with RebuildStreamsAsync."
      : KEPT + ", and a rebuild of them was requested.";
  }

  /// <summary>Deletes the shadow rows of <paramref name="changed"/> and replays those streams whole.</summary>
  private async Task _catchUpAsync(
      RebuildRun run, IPerspectiveTableSwapper swapper, string shadow, IReadOnlyList<Guid> changed, RebuildPhase phase,
      CancellationToken ct) {
    if (changed.Count > 0) {
      await swapper.DeleteRowsAsync(shadow, changed, ct).ConfigureAwait(false);
    }
    LogBlueGreenCatchingUp(logger, run.PerspectiveName, phase, changed.Count);
    await _replayStreamsAsync(run, changed, phase, ct).ConfigureAwait(false);
  }

  /// <summary>
  /// Drops a failed rebuild's shadow table. Best effort and never canceled: the failure being reported is the
  /// rebuild's, and a shadow left behind is replaced by the next rebuild's.
  /// </summary>
  private async Task _dropShadowAsync(IPerspectiveTableSwapper swapper, string perspectiveName, string shadow) {
    try {
      await swapper.DropAsync(shadow, CancellationToken.None).ConfigureAwait(false);
    } catch (Exception ex) {
      LogBlueGreenShadowDropFailed(logger, ex, perspectiveName, shadow);
    }
  }

  /// <summary>
  /// The event types this perspective folds, widened by the source types of upcasters that change an event's
  /// type into one of them, each under every name it is stored by (its former names from the message type catalog);
  /// null when the registry carries no event-type metadata for the perspective (rare: an incomplete registration),
  /// which means every stream.
  /// </summary>
  private static IReadOnlyList<string>? _effectiveEventTypes(
      IServiceProvider sp, IPerspectiveRunnerRegistry registry, string perspectiveName) {
    var relevantEventTypes = registry.GetRegisteredPerspectives()
        .FirstOrDefault(p => p.ClrTypeName == perspectiveName)?.EventTypes;
    if (relevantEventTypes is not { Count: > 0 }) {
      return null;
    }
    // A type-change upcaster (LegacyA → GenericB) lets a stream that only carries the legacy
    // input feed this perspective on rebuild — but such a stream has none of the perspective's
    // own subscribed types, so the scoping below would skip it. Widen the scope with those
    // upcasters' source-type names (scoped to upcasters whose target this perspective subscribes
    // to). Empty for the common no-type-change case.
    var extraNames = sp.GetService<MessageUpcasterPipeline>()?.ExtraInputTypeNamesFor(relevantEventTypes) ?? [];
    // #3288: a type renamed through the pinned-type ledger keeps its former name on every event stored before the
    // rename, and the JSON registry applies those events as the current type. A stream holding only such events is
    // one of this perspective's streams, so each name is read under every name it is stored by, as the mixed-stream
    // allowance reads them. Without a catalog, or a former name, each name stands alone.
    var catalog = sp.GetService<IMessageTypeCatalog>();
    // #3374: and an event one of these types represents is stored under its sender's name.
    var represented = RenamedTypeAssociations.From(catalog).ToDictionary(type => type.CurrentName, type => type.FormerNames, StringComparer.Ordinal);
    return [.. relevantEventTypes.Concat(extraNames)
      .SelectMany(name => MixedStreamAllowance.StoredNames(name, catalog)
        .Concat(represented.GetValueOrDefault(EventTypeMatchingHelper.NormalizeTypeName(name), [])))
      .Distinct(StringComparer.Ordinal)];
  }

  /// <summary>
  /// Narrows rebuild scope to streams that actually contain events this perspective handles,
  /// falling back to every stream when the perspective's event-type metadata is missing (rare —
  /// incomplete registration). The source-generated registry supplies the event-type set.
  /// </summary>
  private async Task<List<Guid>> _resolveStreamIdsToReplayAsync(
      IServiceProvider sp, string perspectiveName, IReadOnlyList<string>? eventTypes, CancellationToken ct) {
    var eventStoreQuery = sp.GetRequiredService<IEventStoreQuery>();
    if (eventTypes is not null) {
      var streamIds = await eventStoreQuery.Query
          .Where(e => eventTypes.Contains(e.EventType))
          .Select(e => e.StreamId)
          .Distinct()
          .ToListAsync(ct);
      LogStreamScoping(logger, perspectiveName, streamIds.Count, eventTypes.Count);
      return streamIds;
    }

    var fallback = await eventStoreQuery.Query
        .Select(e => e.StreamId)
        .Distinct()
        .ToListAsync(ct);
    LogStreamScopingFallback(logger, perspectiveName, fallback.Count);
    return fallback;
  }

  /// <summary>
  /// Replays a single stream: runner.RunAsync, log, queue the cursor completion for flush, and
  /// periodic progress reporting. Exceptions are logged (LogStreamFailed) and swallowed so one
  /// bad stream doesn't kill the rebuild. Returns the updated (streamsProcessed, eventsReplayed)
  /// counters so the caller's tuple stays coherent.
  /// </summary>
  private static async Task _streamGroupPresenceReconcileAsync(
      string perspectiveName, IServiceProvider sp, IReadOnlyCollection<Guid>? streamIds, CancellationToken ct) {
    var model = PerspectiveStreamGroupRegistry.RegisteredModels()
      .FirstOrDefault(m => TypeNameFormatter.HasClrTypeName(m, perspectiveName));
    if (model is null) {
      return; // not a group member — nothing to reconcile.
    }
    var followMemberships = PerspectiveStreamGroupRegistry.Resolve(model).Where(m => m.Follow).ToList();
    if (followMemberships.Count == 0) {
      return;
    }
    var coordinator = sp.GetService<Whizbang.Core.Messaging.IWorkCoordinator>();
    if (coordinator is null) {
      return;
    }

    // Every announcer whose evictions can REACH this follower — direct group siblings plus
    // whatever a Bridge carries across. Reachability shares Compute's dial semantics, so the
    // witness set and the live cascade can never disagree about who evicts whom.
    var membershipMap = PerspectiveStreamGroupRegistry.RegisteredModels()
      .ToDictionary(m => m, PerspectiveStreamGroupRegistry.Resolve);
    var announcers = StreamGroupClosure.ReachableAnnouncers(model, membershipMap);
    if (announcers.Count == 0) {
      return;
    }

    var names = new List<string> { perspectiveName };
    names.AddRange(TypeNameFormatter.ClrTypeNamesOf(announcers));
    var tables = await coordinator.GetPerspectiveTableNamesAsync(names, ct).ConfigureAwait(false);
    var followerTable = tables.FirstOrDefault(t => t.ClrTypeName == perspectiveName)?.TableName;
    var announcerTables = tables.Where(t => t.ClrTypeName != perspectiveName).Select(t => t.TableName).ToList();
    if (followerTable is null || announcerTables.Count == 0) {
      return;
    }
    await coordinator.ReconcileFollowerPresenceAsync(followerTable, announcerTables, streamIds, ct).ConfigureAwait(false);
  }

  /// <summary>
  /// Replays a single stream: runner.RunRebuildAsync, log, queue the cursor completions for flush, and
  /// periodic progress reporting. Exceptions are logged (LogStreamFailed) and swallowed so one bad stream
  /// doesn't kill the rebuild. Returns the phase's processed count.
  /// </summary>
  private async Task<int> _replayStreamAsync(
      RebuildRun run, Guid streamId, Archival.ArchivedStreamExtent extent, StreamRead read,
      RebuildStatus status, int processed, CancellationToken ct) {
    var streamSw = Stopwatch.StartNew();
    try {
      // RunRebuildAsync replays the physical stream and returns one completion per TARGET stream.
      // Without re-key upcasters this is a single completion equal to streamId (identical to the
      // old RunAsync path); with a re-key upcaster, events fan out onto their target rows and a
      // cursor is queued for each. Processed counts physical streams (one per call) so the
      // rebuild result stays keyed to the resolved stream list.
      var rebuilt = await _rebuildStreamRetryingTransientAsync(run, streamId, extent, read, ct);
      streamSw.Stop();
      processed++;
      if (rebuilt is null) {
        run.StreamsSkipped++;
        LogStreamSkippedForArchivedData(logger, run.PerspectiveName, streamId, extent, run.ArchivedData);
        await _reportProgressAsync(run, status, processed);
        return processed;
      }
      var completions = rebuilt;
      // A stream with no events for this perspective comes back as one placeholder completion with no position.
      // It was looked at, not rebuilt, so it does not count as processed.
      //
      // Nor does a stream that was folded without its row being touched. A fold where every event declines
      // to produce a model skips the save — right for the live path, where a batch of pure
      // ApplyResult.None() must not insert a phantom default row — but it leaves a rebuild reporting the
      // same StreamsProcessed as one that repaired the row, with nothing logged at any level to separate
      // them. Counting the row rather than the fold is what lets a caller tell a repair from a no-op; it is
      // the same correction StreamsRequested made one layer up (#1162).
      await _countStreamAsync(run, streamId, completions, ct);
      foreach (var purged in completions.Where(c => c.PurgedBy is not null)) {
        run.StreamsPurged++;
        LogRebuildRowPurged(logger, run.PerspectiveName, purged.StreamId, purged.PurgedBy!);
      }
      // Events the runner applied, not records completed: one record of hundreds of events used to read as 1 (#1371).
      run.EventsReplayed += completions.Sum(c => c.EventsProcessed);

      foreach (var completion in completions) {
        LogStreamReplayed(logger, run.PerspectiveName, completion.StreamId, completion.LastEventId,
            completion.Status, streamSw.ElapsedMilliseconds, processed, status.TotalStreams);
        if (run.Staging is not null && completion.StreamId != streamId) {
          // A row re-keyed away from the stream read: a refusal of it fails the stream a rerun replays (#2248).
          run.StagedRowStreams[completion.StreamId] = streamId;
        }

        await _queueCompletionAsync(run, completion, processed, status.TotalStreams, ct);
      }
      if (run.Staging is { } staging && staging.StagedCount >= staging.ChunkRows) {
        await _flushStagingAsync(run, ct);
      }

      await _reportProgressAsync(run, status, processed);
    } catch (Exception ex) {
      streamSw.Stop();
      // #3103: a stream a catch-up pass replays again and that fails again is one failed stream, not one per pass.
      if (!run.FailedStreams.Contains(streamId)) {
        run.FailedStreams.Add(streamId);
      }
      LogStreamFailed(logger, ex, run.PerspectiveName, streamId, processed, status.TotalStreams);
    }
    return processed;
  }

  /// <summary>
  /// #3103: <see cref="_rebuildStreamAsync"/>, retrying a transient database failure (a pool's wait timeout, a lost
  /// connection, a deadlock) with bounded backoff, as the outbox and inbox batchers retry it. The failed attempt's pending
  /// completions and staged rows are forgotten first, and a retry reads the stream on its own: the batch's read or written
  /// pair belonged to the attempt that failed. Any other failure, or one that outlasts the attempts, is thrown as it was.
  /// </summary>
  private async Task<IReadOnlyList<PerspectiveCursorCompletion>?> _rebuildStreamRetryingTransientAsync(
      RebuildRun run, Guid streamId, Archival.ArchivedStreamExtent extent, StreamRead read, CancellationToken ct) {
    var policy = new Workers.BatchStoreRetry(TRANSIENT_ATTEMPTS, _transientBackoff, _transientMaxBackoff, TimeProvider.System);
    var attempt = 0;
    while (true) {
      attempt++;
      try {
        return await _rebuildStreamAsync(run, streamId, extent, attempt == 1 ? read : default, ct);
      } catch (Exception ex) when (attempt < TRANSIENT_ATTEMPTS && Workers.TransientDatabaseFailure.TryClassify(ex, out var transient)) {
        _forgetFailedAttempt(run, streamId);
        var delay = policy.Backoff(attempt);
        LogStreamTransientRetry(logger, ex, run.PerspectiveName, streamId, transient.Reason, attempt, TRANSIENT_ATTEMPTS, delay.TotalMilliseconds);
        await Task.Delay(delay, ct);
      }
    }
  }

  /// <summary>#3103: forgets what a failed attempt of <paramref name="streamId"/> queued: its completions and staged rows.</summary>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderTests.cs:Rebuild_StreamHitsTransientDatabaseFailureOnce_RetriesAndRebuildsItAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBlueGreenTests.Staging.cs:Staging_AStreamRetriedAfterATransientFailure_StagesItsRowAgain_AndLoadsAndCompletesItOnceAsync</tests>
  private static void _forgetFailedAttempt(RebuildRun run, Guid streamId) {
    var rows = run.StagedRowStreams.Where(r => r.Value == streamId).Select(r => r.Key).Append(streamId).ToHashSet();
    run.PendingCompletions?.RemoveAll(c => rows.Contains(c.StreamId));
    if (run.Staging is { } load) {
      foreach (var row in rows) {
        _ = load.Unstage(row);
      }
    }
  }

  private static readonly IReadOnlyDictionary<Guid, Archival.ArchivedStreamExtent> _noArchivedStreams =
    new Dictionary<Guid, Archival.ArchivedStreamExtent>();

  /// <summary>
  /// Rebuilds one stream as the rebuild's archived-data choice allows (#1931), or returns <see langword="null"/> when the
  /// stream is skipped. A stream archived whole is replayed through the archive only under
  /// <see cref="RebuildArchivedData.IncludeAll"/>. A stream archived through a prefix replays from its start through the
  /// archive under either opt-in; by default it starts from its newest live snapshot, and is skipped with none. A stream
  /// with nothing archived replays from its start under every choice. A stream whose archive was deleted (#1958) has lost
  /// the history its archive held: one archived whole is skipped under every choice, and one archived through a prefix
  /// starts from its newest live snapshot by default, which never reads the archive, and is skipped under either opt-in,
  /// whose replay from the start would fold the hot events alone.
  /// </summary>
  private async Task<IReadOnlyList<PerspectiveCursorCompletion>?> _rebuildStreamAsync(
      RebuildRun run, Guid streamId, Archival.ArchivedStreamExtent extent, StreamRead read, CancellationToken ct) {
    var fromSnapshot = run.ArchivedData == RebuildArchivedData.Skip;
    switch (extent) {
      case Archival.ArchivedStreamExtent.WholeDeleted:
      case Archival.ArchivedStreamExtent.PrefixDeleted when !fromSnapshot:
        LogStreamSkippedForDeletedArchive(logger, run.PerspectiveName, streamId, extent, run.ArchivedData);
        return null;
      case Archival.ArchivedStreamExtent.Whole when run.ArchivedData != RebuildArchivedData.IncludeAll:
        return null;
      case Archival.ArchivedStreamExtent.Prefix or Archival.ArchivedStreamExtent.PrefixDeleted when fromSnapshot:
        return await run.Runner.RunRebuildFromLatestSnapshotAsync(streamId, run.PerspectiveName, ct);
      default:
        // A stream its batch wrote ended there (#2522); one its batch read folds from that read; one the batch did not
        // read reads its own (#2513).
        if (read.Written is { } written) {
          // A failed pair fails its stream as a failed replay does, with the exception it ended with, its stack kept.
          if (written.Failure is { } failure) {
            global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
          }
          return [written.Result!];
        }
        return read.Events is null
          ? await run.Runner.RunRebuildAsync(streamId, run.PerspectiveName, ct)
          : await run.Runner.RunRebuildWithEventsAsync(streamId, run.PerspectiveName, read.Events, read.BatchState, ct);
    }
  }

  /// <summary>
  /// What a batch read of one stream: its events, or null to read its own, the batch's planned reads, and the stream's
  /// pair when its batch wrote its row (#2522), or null.
  /// </summary>
  private readonly record struct StreamRead(
      IReadOnlyList<Observability.MessageEnvelope<IEvent>>? Events, IPerspectiveBatchState? BatchState,
      Workers.PerspectiveApplyBatch.Pair? Written = null);

  /// <summary>
  /// The services a rebuild in place writes each batch's rows with (#2522), or null to write each row on its own: a
  /// perspective whose rows the service writes set-based (<see cref="PerspectiveWriteMode"/>, which only a generated
  /// runner can), in a host whose driver registers a write sink. One pair at a time, since the run's one runner reads
  /// and folds through one store.
  /// </summary>
  private Workers.PerspectiveApplyBatch.Services? _batchWritesFor(IServiceProvider sp, string perspectiveName) {
    var serviceMode = (sp.GetOptionsValue<Workers.PerspectiveWorkerOptions>() ?? new Workers.PerspectiveWorkerOptions()).WriteMode;
    if (PerspectiveWriteModes.Resolve(perspectiveName, serviceMode) != PerspectiveWriteMode.SetBased
        || sp.GetService<IServiceProviderIsService>()?.IsService(typeof(IPerspectiveWriteSink)) != true) {
      return null;
    }
    return new Workers.PerspectiveApplyBatch.Services(
      scopeFactory,
      sp.GetService<IPerspectiveApplyCoordinator>(),
      null,
      sp.GetService<IApplyBatchStrategy>() ?? new FlushEveryBatchStrategy(),
      Width: 1,
      logger,
      Workers.PerspectiveApplyBatch.NoWriteBehind.Instance) {
      MaxFoldedEventsHeld = (sp.GetOptionsValue<PerspectiveRebuildOptions>() ?? new PerspectiveRebuildOptions()).MaxFoldedEventsHeld,
    };
  }

  /// <summary>
  /// Writes the rows of a batch's streams together (#2522): each stream the batch read is folded onto its own row as
  /// <see cref="IPerspectiveRunner.RunRebuildWithEventsAsync"/> folds it, its row prepared, every prepared row written
  /// through the write sink with the rest of the batch, and each pair completed with its outcome, the set-based write of
  /// the live path (#2246). Returns each written stream's pair, or null when the batch writes nothing together, and each
  /// stream is rebuilt on its own.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A stream's events an upcaster re-keyed onto another row go to the run's ledger, which folds that row once after
  /// every stream is read (#1820), exactly as the stream's own rebuild hands them over. A stream with no row of its own
  /// to fold (no events, or every one re-keyed away) is rebuilt on its own, which reports it.
  /// </para>
  /// <para>
  /// A completion decides the rest as the per-row write does: a write the ordering guard refused is reported already
  /// correct or refused (#2252) and never rewound, as a live refusal is; a row that moved after the batch read it is
  /// read again and written on its own; a row the database rejected is written on its own, where it fails or not. A batch
  /// that cannot be written at all (its locks cannot be taken) is logged, and each stream it had not finished is rebuilt
  /// on its own.
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBatchedWriteTests.cs</tests>
  private async Task<IReadOnlyDictionary<Guid, Workers.PerspectiveApplyBatch.Pair>?> _writeBatchAsync(
      RebuildRun run, Guid[] batch,
      IReadOnlyDictionary<Guid, IReadOnlyList<Observability.MessageEnvelope<IEvent>>>? read,
      IPerspectiveBatchState? batchState, CancellationToken ct) {
    if (run.BatchWrites is not { } services || read is null) {
      return null;
    }
    var pairs = new List<(Workers.PerspectiveApplyBatch.Pair Pair, IReadOnlyList<RebuildPartition> Partitions)>();
    foreach (var streamId in batch) {
      if (read.GetValueOrDefault(streamId) is not { } events) {
        continue;
      }
      var partitions = RebuildRowRouting.Partition(streamId, events);
      if (partitions.FirstOrDefault(p => !p.IsRekeyed) is { } own) {
        pairs.Add((new Workers.PerspectiveApplyBatch.Pair(streamId, run.PerspectiveName, run.Runner, null, own.Events) {
          CursorFence = _heldFence(run, streamId),
        }, partitions));
      }
    }
    if (pairs.Count == 0) {
      return null;
    }
    try {
      await Workers.PerspectiveApplyBatch.RunAsync([.. pairs.Select(p => p.Pair)], services, batchState, ct).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogRebuildBatchWriteFailed(logger, ex, run.PerspectiveName, pairs.Count);
    }
    var written = new Dictionary<Guid, Workers.PerspectiveApplyBatch.Pair>(pairs.Count);
    foreach (var (pair, partitions) in pairs.Where(p => p.Pair.Ended)) {
      written[pair.StreamId] = pair;
      _handOverRekeyed(run, pair, partitions);
    }
    return written;
  }

  /// <summary>
  /// Hands a written stream's re-keyed partitions to the run's ledger as the stream's own rebuild does: in partition
  /// order, so the ones before its own row are handed over whatever its row's write did, and the ones after it only when
  /// that write did not fail.
  /// </summary>
  private static void _handOverRekeyed(
      RebuildRun run, Workers.PerspectiveApplyBatch.Pair pair, IReadOnlyList<RebuildPartition> partitions) {
    var pastOwn = false;
    foreach (var partition in partitions) {
      if (!partition.IsRekeyed) {
        pastOwn = true;
      } else if (!pastOwn || pair.Failure is null) {
        run.Rekeys.Add(partition);
      }
    }
  }

  /// <summary>
  /// Plans the reads a batch's folds make beside its events (#2513): every row the batch re-derives, the purge markers of
  /// the missing ones, and the commit sequences of the events, each read once for the batch through the host's
  /// <see cref="IPerspectiveStateSource"/>. Each stream with events is planned from the events the batch read: no stream
  /// is known new, since the row a rebuild re-derives may exist, and its history is asked before the first event its
  /// replay folds. Null, and each stream reads its own, when the batch read no events or the host has no state source.
  /// </summary>
  private static IPerspectiveBatchState? _planBatchState(
      RebuildRun run, IReadOnlyDictionary<Guid, IReadOnlyList<Observability.MessageEnvelope<IEvent>>>? read) {
    if (read is null || run.StateSource is null) {
      return null;
    }
    return run.StateSource.BeginBatch([.. read
      .Where(stream => stream.Value.Count > 0)
      .Select(stream => new PerspectiveStateRequest(
        stream.Key, run.PerspectiveName, ReplayEventOrder.Order(stream.Value, run.StreamOrder)[0].MessageId.Value, KnownNew: false,
        [.. stream.Value.Select(e => e.MessageId.Value)]))]);
  }

  /// <summary>
  /// Reads the events of a batch's streams with one read (#2513), or returns <see langword="null"/>, and each stream reads
  /// its own. A stream with archived data is left to its own read: that read goes through the archive, which the batched
  /// read of the hot store does not. A failed read is logged and costs the batch its round trips, never its streams.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBatchedReadTests.cs</tests>
  private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Observability.MessageEnvelope<IEvent>>>?> _readBatchAsync(
      RebuildRun run, Guid[] batch, IReadOnlyDictionary<Guid, Archival.ArchivedStreamExtent> extents, CancellationToken ct) {
    if (run.StreamReadBatchSize < 2) {
      return null;
    }
    Guid[] hot = [.. batch.Where(id => extents.GetValueOrDefault(id, Archival.ArchivedStreamExtent.None) == Archival.ArchivedStreamExtent.None)];
    if (hot.Length == 0) {
      return null;
    }
    try {
      return await run.Runner.ReadRebuildEventsAsync(hot, ct).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogRebuildBatchReadFailed(logger, ex, run.PerspectiveName, hot.Length);
      return null;
    }
  }

  /// <summary>
  /// Reports the phase's progress on a bounded cadence: documented as emitted "periodically during rebuild", so the event
  /// is emitted on the same cadence the log uses rather than per stream. A long rebuild reports progress; a short one
  /// reports once at the end.
  /// </summary>
  private async Task _reportProgressAsync(RebuildRun run, RebuildStatus status, int processed) {
    if (processed % 100 != 0 && processed != status.TotalStreams) {
      return;
    }
    _activeRebuilds[run.PerspectiveName] = status with { ProcessedStreams = processed };
    if (!run.PartOfRun) {
      LogRebuildProgress(logger, run.PerspectiveName, processed, status.TotalStreams, run.Elapsed.ElapsedMilliseconds);
    }
    await _emitAsync(new PerspectiveRebuildProgress(
        run.RebuildStreamId, run.PerspectiveName, run.Mode, processed, status.TotalStreams,
        run.EventsReplayed, run.StartedAt, run.Origin), run.PartOfRun);
  }

  /// <summary>
  /// Folds one row that received re-keyed events: its own stream and every source the run found, counted and
  /// checkpointed like a replayed stream. A failure is logged and swallowed, as a stream's is.
  /// </summary>
  private async Task _foldRekeyedRowAsync(
      RebuildRun run, Guid row, IReadOnlyList<IReadOnlyList<Observability.MessageEnvelope<IEvent>>> sources, CancellationToken ct) {
    var sw = Stopwatch.StartNew();
    try {
      var completion = await run.Runner.RunRekeyedRowAsync(row, run.PerspectiveName, sources, ct);
      sw.Stop();
      await _countStreamAsync(run, row, [completion], ct);
      run.EventsReplayed += completion.EventsProcessed;
      LogRekeyedRowFolded(logger, run.PerspectiveName, row, sources.Count, completion.LastEventId, sw.ElapsedMilliseconds);
      run.PendingCompletions?.Add(completion);
    } catch (Exception ex) {
      run.FailedStreams.Add(row);
      LogRekeyedRowFailed(logger, ex, run.PerspectiveName, row, sources.Count);
    }
  }

  /// <summary>Flushes any queued cursor completions through the optional
  /// <see cref="IPerspectiveCheckpointCompleter"/> and logs the batch size + flush time.
  /// No-op when the completer or pending list is null/empty.</summary>
  /// <summary>
  /// Queues a stream's cursor completion: a held stream's to be written through its hold (#2788), at the generation the
  /// hold raised, which releases it; any other's for the completer, flushed when the batch of them is full.
  /// </summary>
  private async Task _queueCompletionAsync(
      RebuildRun run, PerspectiveCursorCompletion completion, int processed, int totalStreams, CancellationToken ct) {
    if (run.Holds is { } holds && holds.Generations.TryGetValue(completion.StreamId, out var generation)) {
      holds.Pending.Add(completion with { Generation = generation });
      return;
    }
    if (run.PendingCompletions is { } pending) {
      pending.Add(completion);
      if (pending.Count >= (run.Staging?.ChunkRows ?? COMPLETION_FLUSH_BATCH_SIZE)) {
        await _flushPendingCompletionsAsync(run, processed, totalStreams, ct);
      }
    }
  }

  /// <summary>
  /// #2788: the holds a rebuild in place of <paramref name="perspectiveName"/> takes, or null when the perspective may show
  /// a stale order (its declared guarantee, else the service's) and takes none. A strict perspective in a host with no
  /// rebuild holds is refused: rebuilt without them, its rows could interleave with a worker's.
  /// </summary>
  private static RebuildHolds? _strictHoldsFor(IServiceProvider sp, string perspectiveName) {
    var serviceGuarantee = (sp.GetOptionsValue<Workers.PerspectiveWorkerOptions>() ?? new Workers.PerspectiveWorkerOptions()).OrderGuarantee;
    if (!PerspectiveOrderGuarantees.NeverShowsStaleOrder(perspectiveName, serviceGuarantee)) {
      return null;
    }
    if (sp.GetService<IPerspectiveRebuildHolds>() is not { IsConfigured: true } service) {
      throw new InvalidOperationException(
        $"Perspective '{perspectiveName}' never shows a stale order (NeverShowsStaleOrder), and this host registers no rebuild "
        + "holds (IPerspectiveRebuildHolds), so it is not rebuilt in place: its rows could interleave with a worker's. The "
        + "storage driver registers them; rebuild it blue-green, or register the driver.");
    }
    var holdFor = (sp.GetOptionsValue<PerspectiveRebuildOptions>() ?? new PerspectiveRebuildOptions()).StrictHoldTimeout;
    return new RebuildHolds(service, TrackedGuid.New(), holdFor);
  }

  /// <summary>#2788: takes the holds of a batch's streams before any of them is written.</summary>
  private static async Task _holdBatchAsync(RebuildRun run, Guid[] batch, CancellationToken ct) {
    if (run.Holds is not { } holds) {
      return;
    }
    foreach (var (streamId, generation) in await holds.Service.TakeAsync(run.PerspectiveName, batch, holds.Holder, holds.HoldFor, ct)) {
      holds.Generations[streamId] = generation;
    }
  }

  /// <summary>#2788: the fence a held stream's row writes carry, or null for a stream the run does not hold.</summary>
  private static PerspectiveCursorFence? _heldFence(RebuildRun run, Guid streamId) =>
    run.Holds is { } holds && holds.Generations.TryGetValue(streamId, out var generation)
      ? new PerspectiveCursorFence(streamId, run.PerspectiveName, generation, holds.Holder)
      : null;

  /// <summary>
  /// #2788: writes the batch's held cursors through their holds, which releases them. A stream whose hold was lost first
  /// (it lapsed, another rebuild took it, or a rewind was asked for) is failed: its cursor was not written.
  /// </summary>
  private async Task _completeHeldAsync(RebuildRun run, CancellationToken ct) {
    if (run.Holds is not { Pending.Count: > 0 } holds) {
      return;
    }
    var lost = (await holds.Service.CompleteAsync(holds.Pending, holds.Holder, ct)).ToHashSet();
    foreach (var completion in holds.Pending) {
      if (lost.Contains(completion.StreamId)) {
        run.FailedStreams.Add(completion.StreamId);
        LogStreamHoldLost(logger, run.PerspectiveName, completion.StreamId);
      } else if (completion.LastEventId != Guid.Empty) {
        holds.Generations.Remove(completion.StreamId);
      }
    }
    holds.Pending.Clear();
  }

  /// <summary>
  /// #2788: releases the batch's holds its cursor writes did not: a stream that failed, was skipped or replayed nothing.
  /// A release that fails is logged; the hold lapses at its deadline.
  /// </summary>
  private async Task _releaseHeldAsync(RebuildRun run) {
    if (run.Holds is not { Generations.Count: > 0 } holds) {
      return;
    }
    Guid[] remaining = [.. holds.Generations.Keys];
    holds.Generations.Clear();
    holds.Pending.Clear();
    try {
      await holds.Service.ReleaseAsync(run.PerspectiveName, remaining, holds.Holder, CancellationToken.None);
    } catch (Exception ex) {
      LogStreamHoldsNotReleased(logger, ex, run.PerspectiveName, remaining.Length);
    }
  }

  private async Task _flushPendingCompletionsAsync(RebuildRun run, int processed, int totalStreams, CancellationToken ct) {
    // The rows a cursor names are written before the cursor is (#2248).
    await _flushStagingAsync(run, ct);
    if (run.Completer is null || run.PendingCompletions is not { Count: > 0 } pending) {
      return;
    }
    var flushSw = Stopwatch.StartNew();
    var flushCount = pending.Count;
    await run.Completer.CompleteAsync(pending, ct);
    flushSw.Stop();
    LogCursorFlushed(logger, run.PerspectiveName, flushCount, flushSw.ElapsedMilliseconds, processed, totalStreams);
    pending.Clear();
  }

  /// <summary>
  /// #2788: a strict rebuild's holds: the service, the run's hold id and how long each hold lasts, the generation of each
  /// stream the current batch holds, and the held streams' cursors waiting to be written through their holds.
  /// </summary>
  private sealed class RebuildHolds(IPerspectiveRebuildHolds service, Guid holder, TimeSpan holdFor) {
    public IPerspectiveRebuildHolds Service { get; } = service;
    public Guid Holder { get; } = holder;
    public TimeSpan HoldFor { get; } = holdFor;
    public Dictionary<Guid, long> Generations { get; } = [];
    public List<PerspectiveCursorCompletion> Pending { get; } = [];
  }

  /// <summary>One rebuild's fixed inputs and running totals, threaded through its phases.</summary>
  private sealed class RebuildRun(
      IPerspectiveRunner runner, string perspectiveName, RebuildMode mode, IPerspectiveCheckpointCompleter? completer,
      Guid rebuildStreamId, RebuildOrigin? origin) {
    public IPerspectiveRunner Runner { get; } = runner;
    public string PerspectiveName { get; } = perspectiveName;
    public RebuildMode Mode { get; } = mode;
    /// <summary>The id shared by this run's Started/Progress/Completed events.</summary>
    public Guid RebuildStreamId { get; } = rebuildStreamId;
    /// <summary>Who asked, carried onto the progress events as well so a reader need not join back to Started.</summary>
    public RebuildOrigin? Origin { get; } = origin;
    public IPerspectiveCheckpointCompleter? Completer { get; } = completer;
    public List<PerspectiveCursorCompletion>? PendingCompletions { get; } = completer is null ? null : new(64);
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    /// <summary>True for one stream of a multi-stream run, which reports nothing of its own.</summary>
    public bool PartOfRun { get; init; }
    /// <summary>The collectives this run's replays could not read (#3031).</summary>
    public required CollectiveReplayLosses.Recorder Losses { get; init; }
    public Stopwatch Elapsed { get; } = Stopwatch.StartNew();
    public int StreamsProcessed { get; set; }
    public int EventsReplayed { get; set; }
    public int StreamsRefused { get; set; }
    public int StreamsPurged { get; set; }
    /// <summary>Streams skipped for their archived data (#1931).</summary>
    public int StreamsSkipped { get; set; }
    /// <summary>How many streams one read reads the events of (#2513); 1 reads each stream on its own.</summary>
    public int StreamReadBatchSize { get; init; } = 1;
    /// <summary>Plans the reads beside a batch's events (#2513); null in a host with none, and each stream reads its own.</summary>
    public IPerspectiveStateSource? StateSource { get; init; }
    /// <summary>The stream order rule in force when the run started (#2994).</summary>
    public StreamOrderRule StreamOrder { get; init; } = StreamOrderRule.VersionFirst;
    /// <summary>What the rebuild may read of the archive (#1931).</summary>
    public RebuildArchivedData ArchivedData { get; init; }
    /// <summary>What the ledger says each stream has archived; null in a host with no archive.</summary>
    public Archival.IArchivedStreamExtents? ArchivedExtents { get; init; }
    public int StreamsUnchanged { get; set; }
    /// <summary>The streams (and re-keyed rows) whose replay threw, in the order they failed (#2376).</summary>
    public List<Guid> FailedStreams { get; } = [];
    /// <summary>#3103: what a blue-green rebuild did with the failed streams' live rows and their rebuild; null otherwise.</summary>
    public string? FailedRowsKept { get; set; }
    /// <summary>How many streams the run set out to replay, after refusing the state-based ones.</summary>
    public int StreamsToReplay { get; set; }
    /// <summary>Streams whose fold equals the stored row: rebuilt and verified (#2252).</summary>
    public int StreamsAlreadyCorrect { get; set; }
    /// <summary>Streams whose differing write the row's ordering guard refused (#2252).</summary>
    public int StreamsWriteRefused { get; set; }
    /// <summary>Streams where no event produced a model (#2252).</summary>
    public int StreamsWithoutModel { get; set; }
    /// <summary>Streams with no events for this perspective (#2252).</summary>
    public int StreamsWithoutEvents { get; set; }
    /// <summary>Where a stream the fold left untouched is checked for a purge; null when the host has no store.</summary>
    public IPerspectivePurgeMarkerStore? PurgeMarkers { get; init; }
    /// <summary>The events re-keyed onto each row this run has read, across all of its phases (#1820).</summary>
    public RebuildRekeyLedger Rekeys { get; } = new();
    /// <summary>The staging load of the first pass of a blue-green rebuild, while it runs (#2248).</summary>
    public PerspectiveStagingLoad? Staging { get; set; }
    /// <summary>The services each batch's rows are written together with (#2522), or null to write each row on its own.</summary>
    public Workers.PerspectiveApplyBatch.Services? BatchWrites { get; set; }
    /// <summary>The stream each staged row re-keyed away from its own stream was read from.</summary>
    public Dictionary<Guid, Guid> StagedRowStreams { get; } = [];
    /// <summary>#2788: the holds of a strict rebuild in place, or null.</summary>
    public RebuildHolds? Holds { get; set; }
  }

  /// <summary>
  /// What a blue-green rebuild asks the event store while it runs: the commit-sequence watermark, and the streams
  /// whose events were committed after one.
  /// </summary>
  /// <remarks>
  /// The commit sequence is stamped after commit and only ever grows, so an event committed after a watermark was
  /// read is stamped above it, or not yet stamped at all; both count as changed. A stream already replayed with an
  /// event that was merely stamped late is replayed once more, which folds it the same way.
  /// </remarks>
  private sealed class ChangeQuery(IServiceProvider sp, IReadOnlyList<string>? eventTypes, string? modelTypeName) {
    private readonly IEventStoreQuery _events = sp.GetRequiredService<IEventStoreQuery>();
    private readonly IReadOnlyList<string> _collectiveTypes = modelTypeName is null
      ? []
      : sp.GetService<ICollectiveReplayApplier>()?.CollectiveEventTypeNamesFor(modelTypeName) ?? [];

    /// <summary>The highest commit sequence stamped so far, or 0 when none is.</summary>
    public async Task<long> WatermarkAsync(CancellationToken ct) {
      var top = await _events.Query
        .Where(e => e.CommitSequence != null)
        .OrderByDescending(e => e.CommitSequence)
        .Select(e => e.CommitSequence)
        .Take(1)
        .ToListAsync(ct);
      return top.Count == 0 ? 0 : top[0]!.Value;
    }

    /// <summary>
    /// The streams with events this perspective folds committed after <paramref name="mark"/>. A collective
    /// committed after it can change any row, so it makes every stream changed, along with any new ones.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> StreamsChangedSinceAsync(long mark, IReadOnlyList<Guid> allStreams, CancellationToken ct) {
      var recent = _events.Query.Where(e => e.CommitSequence == null || e.CommitSequence > mark);
      var perspectiveEvents = eventTypes is null ? recent : recent.Where(e => eventTypes.Contains(e.EventType));
      var changed = await perspectiveEvents.Select(e => e.StreamId).Distinct().ToListAsync(ct);
      if (_collectiveTypes.Count == 0) {
        return changed;
      }
      var collectives = await recent.Where(e => _collectiveTypes.Contains(e.EventType)).Select(e => e.Id).Take(1).ToListAsync(ct);
      return collectives.Count == 0 ? changed : [.. allStreams.Union(changed)];
    }
  }

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Rebuild of {Perspective}: the one read of {StreamCount} stream(s) failed; each of them reads its own events")]
  private static partial void LogRebuildBatchReadFailed(ILogger logger, Exception ex, string perspective, int streamCount);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Rebuild of {Perspective}: the one write of the rows of {StreamCount} stream(s) failed; each of them is rebuilt on its own")]
  private static partial void LogRebuildBatchWriteFailed(ILogger logger, Exception ex, string perspective, int streamCount);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Blue-green rebuild of {Perspective}: the driver has no shadow-table support, so it is rebuilt in place")]
  private static partial void LogBlueGreenInPlace(ILogger logger, string perspective);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Blue-green rebuild of {Perspective}: a keyed perspective replaces each stream's rows in one transaction, so it is rebuilt in place")]
  private static partial void LogKeyedBlueGreenInPlace(ILogger logger, string perspective);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Blue-green rebuild of {Perspective}: replaying into {Shadow} while {Table} keeps serving reads")]
  private static partial void LogBlueGreenShadowCreated(ILogger logger, string perspective, string table, string shadow);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Blue-green rebuild of {Perspective}: {Phase}, {Count} stream(s) written during the rebuild")]
  private static partial void LogBlueGreenCatchingUp(ILogger logger, string perspective, RebuildPhase phase, int count);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Blue-green rebuild of {Perspective}: the rebuilt table is now {Table}; the previous one is {Previous}")]
  private static partial void LogBlueGreenSwapped(ILogger logger, string perspective, string table, string previous);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Blue-green rebuild of {Perspective} failed and its shadow table {Shadow} could not be dropped; the next rebuild replaces it")]
  private static partial void LogBlueGreenShadowDropFailed(ILogger logger, Exception ex, string perspective, string shadow);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Blue-green rebuild of {Perspective}: staging load wrote {Rows} rows into {Shadow}; building its {Indexes} deferred indexes")]
  private static partial void LogStagingLoaded(ILogger logger, string perspective, string shadow, long rows, int indexes);

  [LoggerMessage(Level = LogLevel.Error,
      Message = "Blue-green rebuild of {Perspective}: the shadow table refused row {Row}, so stream {StreamId} was not rebuilt")]
  private static partial void LogStagedRowRefused(ILogger logger, Exception ex, string perspective, Guid row, Guid streamId);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Starting {Mode} rebuild of perspective {Perspective} — {StreamCount} streams; cursor persistence enabled={CursorPersistence}")]
  private static partial void LogRebuildStarting(ILogger logger, RebuildMode mode, string perspective, int streamCount, bool cursorPersistence);

  [LoggerMessage(Level = LogLevel.Debug,
      Message = "Could not publish rebuild event {EventType}; the rebuild itself is unaffected")]
  private static partial void LogRebuildEventNotPublished(ILogger logger, Exception ex, string eventType);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Could not digest the rebuilt rows for {Perspective}, so this rebuild cannot report how many rows it changed; the rebuild itself is unaffected")]
  private static partial void LogRowDigestNotComputed(ILogger logger, Exception ex, string perspective);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "No IPerspectiveRowDigest is registered, so named-record rebuilds (first: {Perspective}) cannot report how many rows they changed")]
  private static partial void LogRowDigestNotRegistered(ILogger logger, string perspective);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Rebuild of perspective {Perspective} left stream {StreamId} purged, as its events say; nothing to write")]
  private static partial void LogRebuildLeftPurged(ILogger logger, string perspective, Guid streamId);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Rebuild of perspective {Perspective} left stream {StreamId} purged: terminal event {PurgedBy}")]
  private static partial void LogRebuildRowPurged(ILogger logger, string perspective, Guid streamId, string purgedBy);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "{Mode} rebuild of perspective {Perspective} rebuilt none of the {Requested} requested stream(s); {Refused} refused as state-based")]
  private static partial void LogRebuildNothingRebuilt(ILogger logger, RebuildMode mode, string perspective, int requested, int refused);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "{Mode} rebuild of perspective {Perspective} completed with recorded losses: {Count} collective(s) applied before stamping could not be read and are not in the rebuilt rows (#3031): {CollectiveIds}")]
  private static partial void LogRebuildCompletedWithRecordedLosses(ILogger logger, RebuildMode mode, string perspective, int count, string collectiveIds);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Completed {Mode} rebuild of perspective {Perspective}: {Streams} streams in {ElapsedMs}ms ({Outcomes})")]
  private static partial void LogRebuildCompleted(ILogger logger, RebuildMode mode, string perspective, int streams, long elapsedMs,
      RebuildOutcomeCounts outcomes);

  /// <summary>
  /// How each stream of a completed rebuild ended (#2252), logged as one value on the completion line. Formatted only
  /// when the line is written, so a disabled log level costs nothing.
  /// </summary>
  internal readonly record struct RebuildOutcomeCounts(
      int Rewritten, int AlreadyCorrect, int WriteRefused, int WithoutModel, int WithoutEvents, int Failed) {
    /// <inheritdoc />
    public override string ToString() =>
      $"{Rewritten} rewritten, {AlreadyCorrect} already correct, {WriteRefused} write refused, {WithoutModel} without a model, {WithoutEvents} without events, {Failed} failed";
  }

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "{Mode} rebuild of perspective {Perspective} finished with {Failed} of {Total} stream(s) failed to replay in {ElapsedMs}ms ({Outcomes}); the streams that rebuilt are kept")]
  private static partial void LogRebuildFinishedWithFailedStreams(ILogger logger, RebuildMode mode, string perspective, int failed, int total,
      long elapsedMs, RebuildOutcomeCounts outcomes);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Rebuild of perspective {Perspective} stream {StreamId} folded a row that differs from the stored one, and the row's ordering guard refused the write; the row keeps what it holds")]
  private static partial void LogRebuildWriteRefused(ILogger logger, string perspective, Guid streamId);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Rebuild of perspective {Perspective}: what waited on a rewrite of every row (a protected member's change of stored form) could not be read or settled; it stays unsettled until the next whole rebuild (#3186)")]
  private static partial void LogSettlementFailed(ILogger logger, Exception ex, string perspective);

  [LoggerMessage(Level = LogLevel.Error,
      Message = "Failed {Mode} rebuild of perspective {Perspective} after {Streams} streams in {ElapsedMs}ms")]
  private static partial void LogRebuildFailed(ILogger logger, Exception ex, RebuildMode mode, string perspective, int streams, long elapsedMs);

  [LoggerMessage(Level = LogLevel.Debug,
      Message = "Rebuild {Perspective}: row {StreamId} folded from its own stream and {Sources} re-keyed source(s) to event {LastEventId} in {ElapsedMs}ms")]
  private static partial void LogRekeyedRowFolded(ILogger logger, string perspective, Guid streamId, int sources, Guid lastEventId, long elapsedMs);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Rebuild {Perspective}: failed to fold row {StreamId} from its own stream and {Sources} re-keyed source(s)")]
  private static partial void LogRekeyedRowFailed(ILogger logger, Exception ex, string perspective, Guid streamId, int sources);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Rebuild {Perspective}: lost its hold on stream {StreamId} before writing its cursor (the hold lapsed, another "
        + "rebuild took it, or a rewind was asked for); the stream is failed and a worker applies it from its own cursor")]
  private static partial void LogStreamHoldLost(ILogger logger, string perspective, Guid streamId);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Rebuild {Perspective}: could not release its holds on {Count} stream(s); they lapse at their deadline, and "
        + "workers apply those streams then")]
  private static partial void LogStreamHoldsNotReleased(ILogger logger, Exception ex, string perspective, int count);

  [global::System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property (stream, reason, attempt, bound and wait).")]
  [LoggerMessage(Level = LogLevel.Information,
      Message = "Rebuild {Perspective}: stream {StreamId} hit a transient database failure ({Reason}) on attempt {Attempt} of {Attempts}; replaying it again in {DelayMs} ms (#3103)")]
  private static partial void LogStreamTransientRetry(
    ILogger logger, Exception ex, string perspective, Guid streamId, string reason, int attempt, int attempts, double delayMs);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Rebuild {Perspective}: the live rows of {Count} stream(s) it failed to replay were kept, but requesting their rebuild failed; rebuild them with RebuildStreamsAsync (#3103)")]
  private static partial void LogFailedStreamsRebuildNotRequested(ILogger logger, Exception ex, string perspective, int count);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Rebuild {Perspective}: failed on stream {StreamId} ({Processed}/{Total})")]
  private static partial void LogStreamFailed(ILogger logger, Exception ex, string perspective, Guid streamId, int processed, int total);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Rebuild {Perspective}: refused ephemeral stream {StreamId} — ephemeral streams are not a rebuildable source of truth (events self-destruct, bodies are reaped). Skipped.")]
  private static partial void LogRebuildRefusedEphemeral(ILogger logger, string perspective, Guid streamId);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Rebuild of {Perspective} skipped stream {StreamId}: it is archived ({Extent}) and the rebuild reads archived data {ArchivedData}")]
  private static partial void LogStreamSkippedForArchivedData(
    ILogger logger, string perspective, Guid streamId, Archival.ArchivedStreamExtent extent, RebuildArchivedData archivedData);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Rebuild of {Perspective} skipped stream {StreamId}: its archive was deleted ({Extent}), so the history the archive held is gone and a replay under ArchivedData {ArchivedData} would fold only what is left. Its row is left as it is")]
  private static partial void LogStreamSkippedForDeletedArchive(
    ILogger logger, string perspective, Guid streamId, Archival.ArchivedStreamExtent extent, RebuildArchivedData archivedData);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Rebuild of {Perspective} skipped {Count} stream(s) for their archived data (ArchivedData {ArchivedData}); their rows are left as they are. IncludeWhileLive replays a stream archived through a prefix from its start, IncludeAll a stream archived whole too")]
  private static partial void LogStreamsSkippedForArchivedData(ILogger logger, string perspective, int count, RebuildArchivedData archivedData);

  [LoggerMessage(Level = LogLevel.Debug,
      Message = "Rebuild {Perspective}: stream {StreamId} replayed to event {LastEventId} (status {Status}) in {ElapsedMs}ms ({Processed}/{Total})")]
  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "LoggerMessage source-generated method — parameter list mirrors the structured log template placeholders and cannot be grouped without losing structured-logging semantics.")]
  private static partial void LogStreamReplayed(ILogger logger, string perspective, Guid streamId,
      Guid lastEventId, PerspectiveProcessingStatus status, long elapsedMs, int processed, int total);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Rebuild {Perspective}: progress {Processed}/{Total} streams, elapsed {ElapsedMs}ms")]
  private static partial void LogRebuildProgress(ILogger logger, string perspective, int processed,
      int total, long elapsedMs);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Rebuild {Perspective}: persisted {Count} cursor checkpoint(s) in {ElapsedMs}ms at {Processed}/{Total} streams")]
  private static partial void LogCursorFlushed(ILogger logger, string perspective, int count,
      long elapsedMs, int processed, int total);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Rebuild {Perspective}: scoped to {StreamCount} stream(s) across {EventTypeCount} event type(s)")]
  private static partial void LogStreamScoping(ILogger logger, string perspective, int streamCount,
      int eventTypeCount);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "Rebuild {Perspective}: no event-type metadata in runner registry; falling back to iterating all {StreamCount} streams")]
  private static partial void LogStreamScopingFallback(ILogger logger, string perspective,
      int streamCount);
}

/// <summary>
/// Extension for IQueryable to support ToListAsync in Core (no EF Core dependency).
/// </summary>
internal static class QueryableExtensions {
  internal static async Task<List<T>> ToListAsync<T>(this IQueryable<T> source, CancellationToken ct) {
    var list = new List<T>();
    if (source is IAsyncEnumerable<T> asyncEnumerable) {
      await foreach (var item in asyncEnumerable.WithCancellation(ct)) {
        list.Add(item);
      }
    } else {
      list.AddRange(source);
    }
    return list;
  }
}
