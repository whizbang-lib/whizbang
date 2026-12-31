// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// Drains handler results from a bounded channel, batches via <see cref="BatchFlusher{T}"/>,
/// calls <see cref="IWorkCoordinator.CommitHandlerBatchAsync"/> per batch. The throughput
/// multiplier — N handler results commit in one round-trip with single fsync, per-handler
/// success/failure isolation via SAVEPOINTs.
/// Phase C of work-pump decomposition.
/// </summary>
/// <docs>fundamentals/work-coordinator/handler-commit</docs>
public sealed partial class InboxHandlerWorker : BackgroundService, IInboxHandlerCommitChannel, IQueuedWriteFlusher {
  private readonly IServiceScopeFactory _scopeFactory;
  private readonly IFailureChannel _failureChannel;
  private readonly InboxHandlerWorkerOptions _options;
  private readonly ILogger<InboxHandlerWorker> _logger;
  private readonly IPinnedConnectionPool _pinnedPool;
  // The clock a flush phase is timed on, so a stalled phase is named on the host's clock (a test's fake one included).
  private readonly TimeProvider _time;
  private readonly BatchFlusher<HandlerCommitRequest> _flusher;
  // #1788: rows wait here for their commit while held by the inbox channel writer; each flush releases them.
  private readonly IInboxChannelWriter _inboxChannelWriter;

  /// <summary>
  /// How many failed rows one flush logs individually before the rest are summarized in one line (#1789).
  /// </summary>
  internal const int MAX_COMMIT_FAILURES_LOGGED_PER_FLUSH = 5;

  /// <summary>Creates the worker and its inner <see cref="BatchFlusher{T}"/> so the channel is writable before <see cref="ExecuteAsync"/> is invoked.</summary>
  /// <remarks>The inbox channel writer is the one the dispatch path holds rows in; each flush releases the rows it finishes (#1788).</remarks>
  /// <param name="timeProvider">The clock the inner flusher's coalesce window, retry backoff and drain bound run on, and each flush phase is timed on; null uses <see cref="TimeProvider.System"/>. The container supplies the host's registered clock.</param>
  /// <docs>operations/configuration/configuration-reference</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/FlushWorkerClockWiringTests.cs:InboxHandlerWorker_RunsItsFlusherOnTheRegisteredClockAsync</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Dependency-injection constructor: every parameter is a registered service or an optional seam the container fills, and a parameter object would only move the list. Same reasoning as Dispatcher.")]
  public InboxHandlerWorker(
    IServiceScopeFactory scopeFactory,
    IFailureChannel failureChannel,
    IOptions<InboxHandlerWorkerOptions> options,
    ILogger<InboxHandlerWorker> logger,
    IPinnedConnectionPool pinnedPool,
    IInboxChannelWriter inboxChannelWriter,
    Whizbang.Core.Observability.WorkCoordinatorMetrics? metrics = null,
    TimeProvider? timeProvider = null) {
    ArgumentNullException.ThrowIfNull(inboxChannelWriter);
    _inboxChannelWriter = inboxChannelWriter;
    ArgumentNullException.ThrowIfNull(scopeFactory);
    _scopeFactory = scopeFactory;
    ArgumentNullException.ThrowIfNull(failureChannel);
    _failureChannel = failureChannel;
    _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
    _pinnedPool = pinnedPool;
    _time = timeProvider ?? TimeProvider.System;
    // Started when the host starts this worker, at Accept commands (#1636): nothing is flushed before then.
    _flusher = new BatchFlusher<HandlerCommitRequest>(_flushBatchAsync, _options.Flusher, _logger, timeProvider, started: false) {
      OnGivenUp = _letGo,
    };
    // The queue depth is observable (#740): the one place dispatched-but-uncommitted work waits in memory.
    metrics?.ObserveHandlerCommitQueue(() => _flusher.Pending);
  }

  /// <inheritdoc />
  public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);

    // Refuse rather than accept-and-drop. Previously this wrote unconditionally into a channel that
    // nothing drains while disabled, so callers believed their row was durable when it was not — it
    // would sit unprocessed, be re-claimed on every lease expiry, and burn a retry attempt each time
    // until it dead-lettered having never actually failed. Deliberately NOT a throw: the killswitch
    // is a legitimate operator action, and turning it into an exception on the dispatch path would
    // convert a config choice into a crash loop.
    if (!_options.Enabled) {
      LogCommitsDisabledOnEnqueue(_logger, request.InboxCompletion.MessageId);
      _inboxChannelWriter.RemoveInFlight(request.HandlerId);
      return ValueTask.CompletedTask;
    }

    return _flusher.EnqueueAsync(request, cancellationToken);
  }

  /// <inheritdoc />
  /// <docs>fundamentals/work-coordinator/batched-flushers#when-writes-have-landed</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/FlushWorkerIdleSignalTests.cs:InboxHandlerWorker_ReportsAQueuedCommitUntilItLandsAsync</tests>
  public QueuedWriteActivity Activity => _flusher.Activity;

  /// <inheritdoc />
  public bool IsIdle => _flusher.IsIdle;

  /// <inheritdoc />
  public event WorkProcessingIdleHandler? OnWorkProcessingIdle {
    add => _flusher.OnWorkProcessingIdle += value;
    remove => _flusher.OnWorkProcessingIdle -= value;
  }

  /// <inheritdoc />
  public Task WaitForIdleAsync(CancellationToken cancellationToken = default) => _flusher.WaitForIdleAsync(cancellationToken);

  /// <inheritdoc />
  public override Task StartAsync(CancellationToken cancellationToken) {
    // The flusher starts with the worker (#1636), here rather than in ExecuteAsync: the host runs ExecuteAsync on the
    // thread pool, and a stop that lands before it runs would otherwise find a flusher that never started.
    _flusher.Start();
    return base.StartAsync(cancellationToken);
  }

  /// <inheritdoc />
  protected override Task ExecuteAsync(CancellationToken stoppingToken) {
    if (!_options.Enabled) {
      LogDisabled(_logger);
      return Task.Delay(Timeout.Infinite, stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
    }
    LogStarted(_logger, _options.Flusher.MaxBatchSize, _options.Flusher.CoalesceWindowMs);
    return _flusher.StoppedSignal;
  }

  /// <summary>
  /// Flushes one batch, then releases its rows from the held set (#1788): a committed row is gone from the store, and one
  /// the killswitch refused must be offered again. A row whose commit failed stays held until that failure lands, and a
  /// batch whose flush threw stays held while the flusher tries it again (#3421): let go earlier, a drain would run the
  /// row's handler again on the same attempt.
  /// </summary>
  private async Task _flushBatchAsync(IReadOnlyList<HandlerCommitRequest> batch, CancellationToken ct) {
    var failed = await _flushCoreAsync(batch, ct);
    _letGo([.. batch.Where(request => !failed.Contains(request.HandlerId))]);
  }

  private void _letGo(IReadOnlyList<HandlerCommitRequest> batch) {
    foreach (var request in batch) {
      _inboxChannelWriter.RemoveInFlight(request.HandlerId);
    }
  }

  /// <summary>Commits one batch and returns the rows whose failed commit was routed to the failure channel.</summary>
  private async Task<IReadOnlySet<Guid>> _flushCoreAsync(IReadOnlyList<HandlerCommitRequest> batch, CancellationToken ct) {
    if (!_options.Enabled) {
      // Anything already in flight when the killswitch flipped. A bare return here dropped the batch
      // with no log at all — the rows stay unprocessed and are re-claimed until their retry budget
      // is gone, which is indistinguishable from a stuck handler when you are reading a dashboard.
      LogCommitsDisabledOnFlush(_logger, batch.Count);
      return _noneFailed;
    }
    LogDiagFlushEntered(_logger, batch.Count);

    // A stalled flush looks identical from outside whichever phase it is stuck in — rows simply stop
    // completing; but the two phases have completely different causes: the pinned pool being
    // exhausted, or the coordinator call queueing behind the SAME concurrency gate the dispatch path
    // is consuming. Timing each phase separately is what turns "commits stopped" into a specific
    // answer instead of a deploy cycle per guess.
    var phaseStart = _time.GetTimestamp();
    await using var pin = await _pinnedPool.TryPinForAsync(typeof(InboxHandlerWorker), ct);
    _warnIfSlowPhase("pinned-connection", phaseStart, batch.Count);
    using var __ctx = PinnedConnectionContext.Push(pin.Connection);
    using var scope = _scopeFactory.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();

    phaseStart = _time.GetTimestamp();
    var results = await coordinator.CommitHandlerBatchAsync(batch, ct);
    // This one also covers the coordinator's own WorkCoordinatorGate acquisition, which the dispatch
    // path competes for — a commit starving behind acquisition is the shape worth catching here.
    _warnIfSlowPhase("coordinator-commit", phaseStart, batch.Count);
    var successes = 0;
    var failures = 0;
    foreach (var r in results) {
      if (r.Success) {
        successes++;
      } else {
        failures++;
      }
    }
    LogDiagFlushCommitted(_logger, batch.Count, successes, failures);

    return failures > 0 ? await _routeFailuresAsync(batch, results, ct) : _noneFailed;
  }

  private static readonly HashSet<Guid> _noneFailed = [];

  /// <summary>
  /// Logs each failed row and routes it to the failure flush worker for retry tracking (#1789). The first
  /// <see cref="MAX_COMMIT_FAILURES_LOGGED_PER_FLUSH"/> failures are logged one per row, with the row's id, type
  /// and error; the rest of the flush is counted in one summary line, so a flush where every row fails stays
  /// readable. Routing is never capped. A result naming no request cannot be routed and is logged as such.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxHandlerWorkerTests.cs:CommitFailure_IsLoggedAtWarning_WithTheMessageIdTypeAndErrorAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxHandlerWorkerTests.cs:ManyCommitFailuresInOneFlush_LogTheFirstIndividually_ThenOneSummaryOfTheRestAsync</tests>
  /// <returns>The rows routed, which stay held until their failure lands (#3421).</returns>
  private async Task<IReadOnlySet<Guid>> _routeFailuresAsync(
      IReadOnlyList<HandlerCommitRequest> batch, IReadOnlyList<HandlerBatchResult> results, CancellationToken ct) {
    var routed = new HashSet<Guid>();
    var logged = 0;
    var unlogged = 0;
    foreach (var result in results) {
      if (result.Success) {
        continue;
      }
      var error = result.ErrorMessage ?? "unknown";
      var matching = batch.FirstOrDefault(r => r.HandlerId == result.HandlerId);
      if (logged < MAX_COMMIT_FAILURES_LOGGED_PER_FLUSH) {
        _logCommitFailure(result.HandlerId, matching, error);
        logged++;
      } else {
        unlogged++;
      }
      if (matching is not null) {
        await InboxFailureHold.EnqueueAsync(_inboxChannelWriter, matching.InboxCompletion.MessageId,
          () => _failureChannel.EnqueueAsync(WorkCategory.Inbox, new MessageFailure {
            MessageId = matching.InboxCompletion.MessageId,
            CompletedStatus = MessageProcessingStatus.None,
            Error = error,
            Reason = MessageFailureReason.Unknown
          }, ct));
        routed.Add(matching.HandlerId);
      }
    }
    if (unlogged > 0) {
      LogCommitFailuresSummarized(_logger, unlogged, batch.Count);
    }
    return routed;
  }

  private void _logCommitFailure(Guid handlerId, HandlerCommitRequest? matching, string error) {
    if (matching is null) {
      LogCommitFailureWithoutRequest(_logger, handlerId, error);
      return;
    }
    LogCommitFailed(_logger, matching.InboxCompletion.MessageId, matching.MessageType ?? "unknown", error);
  }

  /// <inheritdoc />
  public override async Task StopAsync(CancellationToken cancellationToken) {
    await _flusher.DisposeAsync();
    await base.StopAsync(cancellationToken);
    LogStopped(_logger);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "InboxHandlerWorker started: maxBatchSize={MaxBatchSize}, coalesceMs={CoalesceMs}")]
  static partial void LogStarted(ILogger logger, int maxBatchSize, int coalesceMs);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "InboxHandlerWorker stopped")]
  static partial void LogStopped(ILogger logger);

  /// <summary>Warns when one flush phase dominates, naming WHICH phase so the cause is not a guess.</summary>
  private void _warnIfSlowPhase(string phase, long startTimestamp, int batchCount) {
    var elapsed = _time.GetElapsedTime(startTimestamp);
    if (elapsed >= _slowPhaseThreshold) {
      LogFlushPhaseSlow(_logger, phase, (long)elapsed.TotalMilliseconds, batchCount);
    }
  }

  /// <summary>
  /// How long one flush phase may take before it is called out. Deliberately well above normal
  /// commit latency: this exists to name a STALL, not to narrate ordinary work.
  /// </summary>
  private static readonly TimeSpan _slowPhaseThreshold = TimeSpan.FromSeconds(5);

  [LoggerMessage(EventId = 23, Level = LogLevel.Warning,
    Message = "InboxHandlerWorker commits are DISABLED — commit for message {MessageId} was refused, "
            + "not queued. The row will NOT be committed and will be re-claimed on every lease expiry, "
            + "spending a retry attempt each time until it dead-letters having never failed.")]
  static partial void LogCommitsDisabledOnEnqueue(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 24, Level = LogLevel.Warning,
    Message = "InboxHandlerWorker commits are DISABLED — dropping {BatchCount} in-flight commit(s). "
            + "Those rows will NOT complete and will be re-claimed until their retry budget is gone.")]
  static partial void LogCommitsDisabledOnFlush(ILogger logger, int batchCount);

  // The first wording of this message named the shared WorkCoordinatorGate as the likely culprit for a
  // slow 'coordinator-commit'. That sent two separate investigations at the wrong subsystem: when the
  // stall was finally reproduced under load, the gate was completely uncontended in every sample
  // (permits sat at 47 of 48, never approaching zero, with no waiters) while the commit itself blocked
  // on DATABASE row locks — concurrent commit batches touching overlapping stream-bookkeeping rows in
  // inconsistent order, to the point of blocking each other mutually. A diagnostic that names a
  // plausible-but-wrong cause is worse than one that names none, so this now points at the check that
  // actually discriminates.
  [LoggerMessage(EventId = 25, Level = LogLevel.Warning,
    Message = "InboxHandlerWorker flush phase '{Phase}' took {ElapsedMs}ms for {BatchCount} commit(s) "
            + "— commits are stalling in this phase. Check database lock contention FIRST "
            + "(pg_stat_activity wait_event_type='Lock', and pg_blocking_pids for batches blocking each "
            + "other); the in-process coordinator gate is the less likely cause and is worth ruling out "
            + "by confirming it actually has waiters before assuming it.")]
  static partial void LogFlushPhaseSlow(ILogger logger, string phase, long elapsedMs, int batchCount);

  [LoggerMessage(EventId = 26, Level = LogLevel.Warning,
    Message = "InboxHandlerWorker could not commit inbox message {MessageId} ({MessageType}): {Error}. "
            + "The row stays unprocessed and is routed to the failure channel, which records the error and schedules its retry.")]
  static partial void LogCommitFailed(ILogger logger, Guid messageId, string messageType, string error);

  [LoggerMessage(EventId = 27, Level = LogLevel.Warning,
    Message = "InboxHandlerWorker: {Count} more commit failure(s) in a flush of {BatchCount} are not logged individually; "
            + "each is still routed to the failure channel, which records its error on the row.")]
  static partial void LogCommitFailuresSummarized(ILogger logger, int count, int batchCount);

  [LoggerMessage(EventId = 28, Level = LogLevel.Warning,
    Message = "InboxHandlerWorker received a commit failure for handler {HandlerId} that no request in the flush names: {Error}. "
            + "It cannot be routed to the failure channel, so its row keeps its lease until it lapses.")]
  static partial void LogCommitFailureWithoutRequest(ILogger logger, Guid handlerId, string error);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "InboxHandlerWorker disabled via options — handler-batch commits skipped")]
  static partial void LogDisabled(ILogger logger);

  // Flush-checkpoint diagnostic, paired with InboxDispatchWorker's DIAG[1..5].
  // At Debug so operators can opt in via Serilog override when chasing
  // "channel quietly drained zero items" failure modes; quiet by default.
  [LoggerMessage(EventId = 20, Level = LogLevel.Debug,
    Message = "DIAG[F1] flush callback entered: batch={Count}")]
  static partial void LogDiagFlushEntered(ILogger logger, int count);

  [LoggerMessage(EventId = 22, Level = LogLevel.Debug,
    Message = "DIAG[F3] CommitHandlerBatchAsync returned: batch={Count} successes={Successes} failures={Failures}")]
  static partial void LogDiagFlushCommitted(ILogger logger, int count, int successes, int failures);
}

/// <summary>Channel surface for handler-result producers (the inbox dispatch path).</summary>
/// <docs>fundamentals/work-coordinator/handler-commit</docs>
public interface IInboxHandlerCommitChannel {
  /// <summary>Enqueue a completed handler bundle for batched commit.</summary>
  ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Configuration for <see cref="InboxHandlerWorker"/>.</summary>
/// <docs>fundamentals/work-coordinator/configuration-reference</docs>
public sealed class InboxHandlerWorkerOptions {
  /// <summary>Killswitch — set to <c>false</c> to halt handler-batch commits. Default <c>true</c>.</summary>
  public bool Enabled { get; set; } = true;

  /// <summary>Tuning for the inner <see cref="BatchFlusher{T}"/>.</summary>
  public BatchFlusherOptions Flusher { get; set; } = new() {
    MaxBatchSize = 100,
    CoalesceWindowMs = 25,
    ImmediateFlushThreshold = 50,
    ChannelCapacity = 5_000
  };
}
