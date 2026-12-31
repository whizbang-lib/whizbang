// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Workers;

/// <summary>
/// #3335: the replay of the terminal lifecycle stages the events before this start never finished. It runs beside the
/// consumer loops, pages through everything in <see cref="LifecycleReplayOptions.Lookback"/>, and says how many events
/// are too old for it.
/// </summary>
public partial class PerspectiveWorker {
  /// <summary>How many events one page of the replay reads and holds in memory. Not a cap: the replay reads every page.</summary>
  private const int LIFECYCLE_REPLAY_PAGE = 100;

  /// <summary>The replay this run started, for a test to wait on; completed when there is none.</summary>
  internal Task LifecycleReplay { get; private set; } = Task.CompletedTask;

  /// <summary>
  /// Runs the replay to its end, and never faults: a replay that cannot be read is logged, and the events it did not
  /// reach have no completion marker, so the next start replays them.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The window ends at the database's time when the replay starts: what is stored later is this fleet's live work. An
  /// event from before the start can still be live, on this instance or another, so each is asked about once more just
  /// before its stages run: skipped while this process tracks it, and skipped once it has its completion marker.
  /// </para>
  /// <para>
  /// One instance replays at a time (<see cref="StartupDuties.LIFECYCLE_REPLAY"/>): the instances of a service start
  /// together after an outage, and each would run the same stages. The others wait their turn and find the markers. With
  /// no elector, or one that cannot reach its database primitive, it replays without the duty: stages that might run
  /// twice are better than stages that never run.
  /// </para>
  /// </remarks>
  /// <docs>operations/workers/perspective-worker#startup-sequence</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.LifecycleReplay.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.cs:Startup_AReplayStillRunning_HoldsUpNeitherTheReadModelsNorTheConsumersAsync</tests>
  private async Task _replayUnfinishedLifecyclesAsync(CancellationToken ct) {
    if (_perspectivesPerEventType is not { Count: > 0 } || _options.LifecycleReplay.Lookback <= TimeSpan.Zero) {
      return;
    }
    try {
      var windows = await _lifecycleReplayWindowsAsync(ct).ConfigureAwait(false);
      while (!await _replayUnderTheDutyAsync(windows, ct).ConfigureAwait(false)) {
        await Task.Delay(_options.LifecycleReplay.DutyRetryInterval, _timeProvider, ct).ConfigureAwait(false);
      }
    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
      // The worker is stopping. What was not reached has no marker, so the next start replays it.
    } catch (Exception ex) {
      LogReconciliationFailed(_logger, ex);
    }
  }

  /// <summary>The events to replay, and where the count of the older ones starts: null for the oldest marker held.</summary>
  private readonly record struct LifecycleReplayWindows(OrphanedLifecycleWindow Replay, DateTimeOffset? CountFrom);

  /// <summary>
  /// The look-back, cut to how long completion markers are kept, and where the events that still have their markers start.
  /// Markers kept forever (a retention of zero or less) give no such start.
  /// </summary>
  private async Task<LifecycleReplayWindows> _lifecycleReplayWindowsAsync(CancellationToken ct) {
    await using var scope = _scopeFactory.CreateAsyncScope();
    var startedAt = await scope.ServiceProvider.GetRequiredService<IWorkCoordinator>().GetDatabaseTimeAsync(ct).ConfigureAwait(false);
    var retentionDays = scope.ServiceProvider.GetRequiredService<IOptions<MaintenanceWorkerOptions>>().Value.LifecycleCompletionRetentionDays;
    var markersFrom = retentionDays > 0 ? _back(startedAt, TimeSpan.FromDays(retentionDays)) : DateTimeOffset.UnixEpoch;
    var from = _back(startedAt, _options.LifecycleReplay.Lookback);
    if (from < markersFrom) {
      LogLifecycleReplayLookbackCut(_logger, _options.LifecycleReplay.Lookback, retentionDays);
      from = markersFrom;
    }
    return new(new(from, startedAt), retentionDays > 0 ? markersFrom : null);
  }

  /// <summary><paramref name="span"/> before <paramref name="from"/>, and never before the epoch.</summary>
  private static DateTimeOffset _back(DateTimeOffset from, TimeSpan span) =>
    span < from - DateTimeOffset.UnixEpoch ? from - span : DateTimeOffset.UnixEpoch;

  /// <summary>Replays while holding the duty. False when it is not to be had now, or was lost on the way: ask again later.</summary>
  private async Task<bool> _replayUnderTheDutyAsync(LifecycleReplayWindows windows, CancellationToken ct) {
    await using var scope = _scopeFactory.CreateAsyncScope();
    if (scope.ServiceProvider.GetService<IDutyElector>() is not { IsConfigured: true } elector) {
      await _replayWindowAsync(windows, ct).ConfigureAwait(false);
      return true;
    }
    var attempt = await elector.TryAcquireAsync(StartupDuties.LIFECYCLE_REPLAY, ct).ConfigureAwait(false);
    if (attempt.Grant is not { } grant) {
      if (attempt.Refusal != DutyRefusal.Unavailable) {
        LogLifecycleReplayWaiting(_logger, attempt.Refusal, attempt.Detail);
        return false;
      }
      await _replayWindowAsync(windows, ct).ConfigureAwait(false);
      return true;
    }
    bool finished;
    await using (grant.ConfigureAwait(false)) {
      await using var keepalive = DutyGrantKeepalive.Start(grant, _timeProvider, _logger).ConfigureAwait(false);
      using var held = CancellationTokenSource.CreateLinkedTokenSource(ct, grant.LostToken);
      try {
        await _replayWindowAsync(windows, held.Token).ConfigureAwait(false);
        finished = true;
      } catch (OperationCanceledException) when (grant.LostToken.IsCancellationRequested) {
        LogLifecycleReplayDutyLost(_logger);
        finished = false;
      }
    }
    return finished;
  }

  /// <summary>Replays every page of the window, oldest first, then counts what is too old for it.</summary>
  private async Task _replayWindowAsync(LifecycleReplayWindows windows, CancellationToken ct) {
    OrphanedLifecyclePosition? position = null;
    var (found, replayed) = (0, 0);
    do {
      ct.ThrowIfCancellationRequested();
      // A scope for each page: a long replay does not keep one unit of work, and its connection, for all of it.
      await using var scope = _scopeFactory.CreateAsyncScope();
      var workCoordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      if (scope.ServiceProvider.GetService<ILifecycleCoordinator>() is not { } lifecycleCoordinator) {
        return;
      }
      var page = await workCoordinator.GetOrphanedLifecycleEventsAsync(
        _perspectivesPerEventType!, windows.Replay, position, LIFECYCLE_REPLAY_PAGE, ct).ConfigureAwait(false);
      if (found == 0 && page.Events.Count > 0) {
        LogReconciliationStarting(_logger, windows.Replay.From, windows.Replay.To);
      }
      foreach (var orphan in page.Events) {
        if (await _replayOneAsync(orphan, workCoordinator, lifecycleCoordinator, scope.ServiceProvider, ct).ConfigureAwait(false)) {
          replayed++;
        }
      }
      found += page.Events.Count;
      position = page.Next;
    } while (position is not null);
    if (found > 0) {
      LogLifecycleReplayFinished(_logger, replayed, found);
    }
    await _reportMissedLifecyclesAsync(windows, ct).ConfigureAwait(false);
  }

  /// <summary>Counts and logs the unfinished events older than the replay's window, which nothing replays.</summary>
  private async Task _reportMissedLifecyclesAsync(LifecycleReplayWindows windows, CancellationToken ct) {
    await using var scope = _scopeFactory.CreateAsyncScope();
    var count = await scope.ServiceProvider.GetRequiredService<IWorkCoordinator>()
      .CountOrphanedLifecycleEventsAsync(_perspectivesPerEventType!, windows.CountFrom, windows.Replay.From, ct).ConfigureAwait(false);
    if (count > 0) {
      LogLifecyclesOutsideTheWindow(_logger, count, windows.Replay.From, _options.LifecycleReplay.Lookback);
    }
  }

  /// <summary>
  /// Runs one event's terminal stages and records them. True when they ran to the end; a failure is that event's alone and
  /// is logged, and the event keeps no marker, so a later start tries it again.
  /// </summary>
  private async Task<bool> _replayOneAsync(
      OrphanedLifecycleEvent orphan, IWorkCoordinator workCoordinator, ILifecycleCoordinator lifecycleCoordinator,
      IServiceProvider services, CancellationToken ct) {
    // Asked in this order: the live path records the marker before it ends its tracking, so an event tracked by nobody
    // here and still without a marker is not one this process is finishing.
    if (lifecycleCoordinator.GetTracking(LifecycleTrackingPath.Perspective, orphan.EventId) is not null
        || await workCoordinator.IsLifecycleCompletedAsync(orphan.EventId, ct).ConfigureAwait(false)) {
      return false;
    }
    try {
      var tracking = lifecycleCoordinator.BeginTracking(
        LifecycleTrackingPath.Perspective, orphan.EventId, orphan.Envelope,
        LifecycleStage.PostAllPerspectivesDetached, MessageSource.Local,
        orphan.StreamId);

      await _establishSecurityContextAsync(orphan.Envelope, services, ct).ConfigureAwait(false);
      await tracking.AdvanceToAsync(LifecycleStage.PostAllPerspectivesDetached, services, ct).ConfigureAwait(false);
      await tracking.AdvanceToAsync(LifecycleStage.PostAllPerspectivesInline, services, ct).ConfigureAwait(false);
      await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleDetached, services, ct).ConfigureAwait(false);
      await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleInline, services, ct).ConfigureAwait(false);

      await workCoordinator.RecordLifecycleCompletionAsync(orphan.EventId, ct).ConfigureAwait(false);
      LogReconciliationCompleted(_logger, orphan.EventId);
      return true;
    } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
      // A receptor's own cancellation (a timeout of its own) is that event's failure, not the replay's end.
      LogReconciliationError(_logger, ex, orphan.EventId);
      return false;
    } finally {
      // The replay began this entry, so it ends it, whatever the stages did: nothing else would (#1797).
      lifecycleCoordinator.AbandonTracking(LifecycleTrackingPath.Perspective, orphan.EventId);
    }
  }
}
