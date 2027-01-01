// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// Transport-agnostic batch collector that buffers messages and flushes them via a callback
/// when a batch is ready. Used by transports to collect received messages before bulk-inserting
/// into the Postgres inbox.
/// </summary>
/// <remarks>
/// <para>
/// Three flush triggers (whichever fires first):
/// <list type="bullet">
///   <item><b>Batch size</b>: <see cref="TransportBatchOptions.BatchSize"/> messages → immediate flush</item>
///   <item><b>Sliding window</b>: <see cref="TransportBatchOptions.SlideMs"/> ms of quiet → flush partial batch</item>
///   <item><b>Hard max</b>: <see cref="TransportBatchOptions.MaxWaitMs"/> ms since first message → flush regardless</item>
/// </list>
/// </para>
/// <para>
/// Thread-safe: multiple transport event handlers can call <see cref="Enqueue"/> concurrently.
/// The flush callback is invoked on the thread pool.
/// </para>
/// </remarks>
/// <typeparam name="T">The type of transport message to collect.</typeparam>
/// <docs>messaging/transports/transport-consumer#batch-collector</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs</tests>
public sealed class TransportBatchCollector<T> : IAsyncDisposable {
  /// <summary>The flushes started by a full batch or a timer that are still running; disposal waits for them (#1721).</summary>
  internal Messaging.DetachedLifecycleWork InFlightFlushes { get; } = new();

  private readonly TransportBatchOptions _options;
  private readonly Func<IReadOnlyList<T>, Task> _flushCallback;

  private readonly Lock _lock = new();
  private List<T> _pending = [];
  // Never nulled: Change on a disposed timer returns false and does nothing, which is exactly what a
  // late enqueue or the final flush during DisposeAsync needs.
  private readonly ITimer _slideTimer;
  private readonly ITimer _hardMaxTimer;
  private bool _disposed;

  // #2871: a failed flush is reported and its retry backs off. Guarded by _lock.
  private readonly TimeProvider _clock;
  private readonly Microsoft.Extensions.Logging.ILogger _logger;
  private readonly Observability.TransportMetrics? _metrics;
  // Set by a failed flush and cleared by the next successful one: while a retry is scheduled, an arrival waits for it.
  private bool _retryPending;
  private int _consecutiveFailures;
  // Each distinct failure (type, SQLSTATE, message): when it was last logged and how many were not logged since.
  private readonly Dictionary<string, (DateTimeOffset LoggedAt, int NotLogged)> _failureLog = [];

  /// <summary>How many distinct failures the rate limiter currently remembers.</summary>
  internal int DistinctFailuresTracked {
    get {
      lock (_lock) {
        return _failureLog.Count;
      }
    }
  }

  /// <summary>
  /// Event fired after a batch has been successfully flushed via the callback.
  /// Useful for synchronization in tests and production monitoring.
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#batch-collector</docs>
  public event Action<int>? OnBatchFlushed;

  /// <summary>
  /// Initializes a new <see cref="TransportBatchCollector{T}"/>.
  /// </summary>
  /// <param name="options">Batch size, sliding window, and hard max configuration.</param>
  /// <param name="flushCallback">Callback invoked with the collected batch when a flush triggers.</param>
  /// <param name="timeProvider">
  /// The clock the sliding window and the hard max run on. Null uses <see cref="TimeProvider.System"/>; a transport
  /// passes its own clock, and a test passes a fake one so a window closes only when the test moves time.
  /// </param>
  /// <docs>messaging/transports/transports</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_FlushesOnSlidingWindowTimeoutAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_HardMaxIsNotPostponedByLaterArrivalsAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Constructor_WithoutAClock_RunsOnTheSystemClockAsync</tests>
  public TransportBatchCollector(
      TransportBatchOptions options,
      Func<IReadOnlyList<T>, Task> flushCallback,
      TimeProvider? timeProvider = null)
    : this(options, flushCallback, timeProvider, logger: null, metrics: null) {
  }

  /// <summary>
  /// Initializes a new <see cref="TransportBatchCollector{T}"/> that reports a failed flush: each distinct failure is
  /// logged at Warning (rate-limited per <see cref="TransportBatchOptions.FailureLogIntervalMs"/>) and counted on
  /// <see cref="TransportMetrics.InboxBatchFlushFailures"/>, and the kept batch is retried with a bounded exponential
  /// backoff (<see cref="TransportBatchOptions.MaxRetryDelayMs"/>).
  /// </summary>
  /// <param name="options">Batch size, sliding window, hard max and retry configuration.</param>
  /// <param name="flushCallback">Callback invoked with the collected batch when a flush triggers.</param>
  /// <param name="timeProvider">The clock the windows and the retry run on. Null uses <see cref="TimeProvider.System"/>.</param>
  /// <param name="logger">Where a failed flush is reported. Null reports nothing, though the retry still backs off.</param>
  /// <param name="metrics">Where a failed flush is counted. Null counts nothing.</param>
  /// <docs>messaging/transports/transport-consumer#failed-flushes-back-off</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorFailureTests.cs</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3427:Method overloads with default parameter values should not overlap", Justification = "The three-parameter constructor is the published one and stays for binary compatibility; this one adds the failure reporting and takes every parameter explicitly.")]
  public TransportBatchCollector(
      TransportBatchOptions options,
      Func<IReadOnlyList<T>, Task> flushCallback,
      TimeProvider? timeProvider,
      Microsoft.Extensions.Logging.ILogger? logger,
      Observability.TransportMetrics? metrics) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(flushCallback);

    _options = options;
    _flushCallback = flushCallback;
    _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    _metrics = metrics;
    var clock = timeProvider ?? TimeProvider.System;
    _clock = clock;
    // The timers belong to the collector, not to whoever constructed it: created with the flow suppressed, so a
    // tick (and the flush it starts) never runs in the constructing caller's context (#1868)
    _slideTimer = AmbientFreeTask.CreateTimer(clock, SlideTimerTick);
    _hardMaxTimer = AmbientFreeTask.CreateTimer(clock, _hardMaxTimerCallback);
  }

  /// <summary>
  /// Enqueues a message for batching. Returns immediately — does not block.
  /// The flush callback will be invoked when a batch trigger fires.
  /// </summary>
  /// <param name="message">The transport message to collect.</param>
  public void Enqueue(T message) {
    if (_disposed) {
      return;
    }

    bool shouldFlushNow;

    lock (_lock) {
      _pending.Add(message);

      // #2871: a retry is scheduled for the batch ahead of this one; the message waits for it, so an arrival neither
      // shortens the backoff nor starts a flush of its own.
      if (_retryPending) {
        return;
      }

      // Start hard max timer on first message in batch
      if (_pending.Count == 1) {
        _hardMaxTimer.Change(TimeSpan.FromMilliseconds(_options.MaxWaitMs), Timeout.InfiniteTimeSpan);
      }

      // Check batch size trigger
      shouldFlushNow = _pending.Count >= _options.BatchSize;

      if (!shouldFlushNow) {
        // Reset sliding window timer
        _slideTimer.Change(TimeSpan.FromMilliseconds(_options.SlideMs), Timeout.InfiniteTimeSpan);
      }
    }

    if (shouldFlushNow) {
      _startBackgroundFlush();
    }
  }

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    if (_disposed) {
      return;
    }

    _disposed = true;

    await _slideTimer.DisposeAsync();
    await _hardMaxTimer.DisposeAsync();

    // The flushes already running finish first: each hands its batch to the callback, and the owner disposes the
    // collector so that nothing is handed over after it is gone (#1721)
    // Not from inside one of those flushes (its callback disposing its own subscription): that flush cannot finish
    // until this disposal does, so waiting for it would never end. The flush finishes once the callback returns.
    if (!TransportBatchFlushScope.IsInsideFlushOf(this)) {
      await InFlightFlushes.DrainAsync(CancellationToken.None);
    }

    // Flush any remaining pending messages
    await _flushBatchAsync();
  }

  /// <summary>
  /// One timer tick. Internal rather than private so the disposed guard can be driven
  /// deterministically; the timer supplies the real cadence.
  /// </summary>
  internal void SlideTimerTick(object? state) {
    if (_disposed) {
      return;
    }

    _startBackgroundFlush();
  }

  // Recorded, so disposal waits for it instead of returning while it still hands a batch to the callback (#1721).
  // The batch is shared, so the flush runs without the context of the enqueuer that happened to fill it (#1868).
  private void _startBackgroundFlush() {
#pragma warning disable RCS1075 // A failure is reported (logged, counted) and the batch re-queued for a backed-off retry in _flushBatchAsync (#2871)
    InFlightFlushes.Track(AmbientFreeTask.Run(async () => { try { await _flushBatchAsync(); } catch { /* reported and re-queued in _flushBatchAsync */ } }, CancellationToken.None));
#pragma warning restore RCS1075
  }

  private void _hardMaxTimerCallback(object? state) {
    // Slide and hard-max timers currently share the same flush-on-fire behaviour.
    // Delegate to the slide callback so the two stay identical by construction
    // (fixes sonar S4144).
    SlideTimerTick(state);
  }

  // Marks the callback as this collector's flush while it runs, so a disposal it reaches does not wait for it
  private Task _invokeFlushCallbackAsync(List<T> batch) => TransportBatchFlushScope.Run(this, batch, _flushCallback);

  private async Task _flushBatchAsync() {
    List<T> batch;

    lock (_lock) {
      if (_pending.Count == 0) {
        return;
      }

      batch = _pending;
      _pending = [];

      // Stop both timers
      _slideTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
      _hardMaxTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    try {
      await _invokeFlushCallbackAsync(batch);
    } catch (Exception ex) {
      // Re-add failed batch to pending for retry, ahead of whatever arrived since
      var batchSize = batch.Count;
      int failures;
      TimeSpan retryDelay;
      lock (_lock) {
        batch.AddRange(_pending);
        _pending = batch;
        failures = ++_consecutiveFailures;
        retryDelay = _retryDelay(failures);
        _retryPending = true;
      }

      // #2871: a failure is reported before its retry is armed, and only while running; at dispose the timers are gone
      // and the failure goes to the disposer instead.
      if (!_disposed) {
        _reportFailure(ex, batchSize, failures, retryDelay);
        _slideTimer.Change(retryDelay, Timeout.InfiniteTimeSpan);
      }

      throw;
    }

    lock (_lock) {
      _consecutiveFailures = 0;
      // A retry that succeeded releases what waited behind it to the sliding window.
      if (_retryPending) {
        _retryPending = false;
        if (_pending.Count > 0) {
          _slideTimer.Change(TimeSpan.FromMilliseconds(_options.SlideMs), Timeout.InfiniteTimeSpan);
        }
      }
    }
    OnBatchFlushed?.Invoke(batch.Count);
  }

  // The sliding window, doubled per consecutive failure, never past MaxRetryDelayMs (nor below the window).
  private TimeSpan _retryDelay(int failures) {
    var cap = Math.Max(_options.MaxRetryDelayMs, _options.SlideMs);
    var doubled = _options.SlideMs * Math.Pow(2, Math.Min(failures - 1, 30));
    return TimeSpan.FromMilliseconds(Math.Min(doubled, cap));
  }

  // Counts every failure and logs each distinct one at most once per FailureLogIntervalMs, with the count not logged.
  private void _reportFailure(Exception ex, int batchSize, int failures, TimeSpan retryDelay) {
    var root = TransportBatchCollectorLog.RootCause(ex);
    var errorType = TypeNameFormatter.ForLog(root.GetType());
    var sqlState = TransportBatchCollectorLog.SqlStateOf(root) ?? "none";
    _metrics?.InboxBatchFlushFailures.Add(1, new KeyValuePair<string, object?>("error_type", errorType));
    if (!_logger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Warning)) {
      return;
    }

    var key = errorType + "|" + sqlState + "|" + root.Message;
    var now = _clock.GetUtcNow();
    var interval = TimeSpan.FromMilliseconds(_options.FailureLogIntervalMs);
    int notLogged;
    lock (_lock) {
      if (_failureLog.TryGetValue(key, out var seen) && now - seen.LoggedAt < interval) {
        _failureLog[key] = (seen.LoggedAt, seen.NotLogged + 1);
        return;
      }
      if (_failureLog.Count >= TransportBatchCollectorLog.MAX_DISTINCT_FAILURES_TRACKED) {
        _failureLog.Clear();
      }
      notLogged = seen.NotLogged;
      _failureLog[key] = (now, 0);
    }
    TransportBatchCollectorLog.FlushFailed(
      _logger, ex, batchSize, errorType, sqlState, root.Message, retryDelay, failures, notLogged, interval);
  }
}

/// <summary>
/// The report of a failed transport batch flush (#2871). Not in the generic collector, so one definition serves every
/// closed collector type.
/// </summary>
internal static partial class TransportBatchCollectorLog {
  /// <summary>
  /// The most distinct failures one collector's rate limiter remembers. A failure whose text changes on every attempt
  /// would otherwise grow the record without bound; past the cap the record is cleared, so a failure is at worst logged
  /// again.
  /// </summary>
  public const int MAX_DISTINCT_FAILURES_TRACKED = 32;

  /// <summary>The failure that names what went wrong: the one carrying a SQLSTATE when any does, else the innermost.</summary>
  public static Exception RootCause(Exception exception) {
    for (var e = exception; e is not null; e = e.InnerException) {
      if (SqlStateOf(e) is not null) {
        return e;
      }
    }
    return exception.GetBaseException();
  }

  /// <summary>
  /// The SQLSTATE of a database failure: <see cref="System.Data.Common.DbException.SqlState"/> when the exception is a
  /// provider's <c>DbException</c>, else what a provider published in <see cref="Exception.Data"/>, else null.
  /// </summary>
  /// <remarks>Core cannot reference a provider's exception type, so it reads the provider-neutral base class and, as
  /// <see cref="TransportBatchFailureClassifier"/> does, <c>Data</c>.</remarks>
  public static string? SqlStateOf(Exception exception) =>
    exception is System.Data.Common.DbException { SqlState: { } state } ? state : exception.Data["SqlState"] as string;

  [Microsoft.Extensions.Logging.LoggerMessage(
    Level = Microsoft.Extensions.Logging.LogLevel.Warning,
    Message = "Transport batch flush of {BatchSize} message(s) failed with {ErrorType} (SQLSTATE {SqlState}): {ErrorMessage}. "
            + "The batch is kept and retried in {RetryDelay} (consecutive failure {ConsecutiveFailures}); messages that "
            + "arrive meanwhile wait behind it. {NotLogged} identical failure(s) since this error was last logged were "
            + "not logged; each distinct error is logged at most once per {LogInterval}.")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A generated log method takes one parameter per placeholder, and each placeholder is a fact the report exists to carry: what failed, how, how big the batch was, and when it is retried.")]
  public static partial void FlushFailed(
    Microsoft.Extensions.Logging.ILogger logger, Exception exception, int batchSize, string errorType, string sqlState,
    string errorMessage, TimeSpan retryDelay, int consecutiveFailures, int notLogged, TimeSpan logInterval);
}

/// <summary>
/// Which transport batch collector's flush callback is running: on this thread, for the callback's synchronous part
/// and every continuation it runs inline (an in-process request completing its reply), and along the callback's own
/// awaited path. A disposal reached from either is inside that flush and must not wait for it (#1721).
/// </summary>
/// <remarks>Not in the generic collector, so one record serves every closed collector type.</remarks>
internal static class TransportBatchFlushScope {
  [ThreadStatic] private static object? _onThisThread;
  private static readonly AsyncLocal<object?> _onThisPath = new();

  /// <summary>Runs <paramref name="callback"/> as <paramref name="collector"/>'s flush.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1229:Use async/await when necessary", Justification = "Deliberate: the thread marker covers only the callback's synchronous part, which is where continuations it completes run inline, and is restored as soon as that part returns. The awaited path is covered by the async-local marker, which flows on its own.")]
  public static Task Run<T>(object collector, List<T> batch, Func<IReadOnlyList<T>, Task> callback) {
    var outer = _onThisThread;
    _onThisThread = collector;
    _onThisPath.Value = collector;
    try {
      return callback(batch);
    } finally {
      _onThisThread = outer;
    }
  }

  /// <summary>Whether the caller is inside <paramref name="collector"/>'s flush.</summary>
  public static bool IsInsideFlushOf(object collector) =>
    ReferenceEquals(_onThisThread, collector) || ReferenceEquals(_onThisPath.Value, collector);
}
