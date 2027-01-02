// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// Drains failure reports from a bounded channel, batches via <see cref="BatchFlusher{T}"/>,
/// calls <see cref="IWorkCoordinator.ReportFailuresAsync"/> per category. Coalesced flush.
/// Phase C of work-pump decomposition.
/// </summary>
/// <docs>fundamentals/work-coordinator/batched-flushers</docs>
public sealed partial class FailureFlushWorker : BackgroundService, IFailureChannel, IQueuedWriteFlusher {
  private readonly IServiceScopeFactory _scopeFactory;
  private readonly FailureFlushWorkerOptions _options;
  private readonly ILogger<FailureFlushWorker> _logger;
  private readonly IPinnedConnectionPool _pinnedPool;
  private readonly BatchFlusher<CategorizedFailure> _flusher;

  /// <summary>Creates the worker and its inner <see cref="BatchFlusher{T}"/> so the channel is writable before <see cref="ExecuteAsync"/> is invoked.</summary>
  /// <param name="timeProvider">The clock the inner flusher's coalesce window, retry backoff and drain bound run on; null uses <see cref="TimeProvider.System"/>. The container supplies the host's registered clock.</param>
  /// <docs>operations/configuration/configuration-reference</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/FlushWorkerClockWiringTests.cs:FailureFlushWorker_RunsItsFlusherOnTheRegisteredClockAsync</tests>
  public FailureFlushWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<FailureFlushWorkerOptions> options,
    ILogger<FailureFlushWorker> logger,
    IPinnedConnectionPool pinnedPool,
    TimeProvider? timeProvider = null) {
    ArgumentNullException.ThrowIfNull(scopeFactory);
    _scopeFactory = scopeFactory;
    _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
    _pinnedPool = pinnedPool;
    // Started when the host starts this worker, at Accept commands (#1636): nothing is flushed before then.
    _flusher = new BatchFlusher<CategorizedFailure>(_flushBatchAsync, _options.Flusher, _logger, timeProvider, started: false);
  }

  /// <inheritdoc />
  public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default)
    => _flusher.EnqueueAsync(new CategorizedFailure(category, failure), cancellationToken);

  /// <inheritdoc />
  /// <docs>fundamentals/work-coordinator/batched-flushers#when-writes-have-landed</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/FlushWorkerIdleSignalTests.cs:FailureFlushWorker_ReportsAQueuedFailureUntilItLandsAsync</tests>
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
    LogStarted(_logger);
    return _flusher.StoppedSignal;
  }

  private async Task _flushBatchAsync(IReadOnlyList<CategorizedFailure> batch, CancellationToken ct) {
    if (!_options.Enabled) {
      return;
    }
    await using var pin = await _pinnedPool.TryPinForAsync(typeof(FailureFlushWorker), ct);
    using var __ctx = PinnedConnectionContext.Push(pin.Connection);
    using var scope = _scopeFactory.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    // 1833 (#3406): a failed schedule occurrence is reported with how long its attempt took, which the failure path
    // records on its run row. With no occurrence in flight nothing is looked up per failure.
    var ledger = scope.ServiceProvider.GetService<Whizbang.Core.Temporal.OccurrenceRunLedger>();
    foreach (var group in batch.GroupBy(b => b.Category)) {
      var failures = group.Select(g => g.Failure).ToArray();
      // Only an outbox failure can be an occurrence's, and only while one is in flight.
      var occurrences = group.Key == WorkCategory.Outbox && ledger is { IsEmpty: false } ? ledger : null;
      _timeOccurrences(occurrences, failures);
      await coordinator.ReportFailuresAsync(group.Key, failures, ct);
      // Forgotten only once the report landed: a flush that fails is retried with the same durations.
      _forgetOccurrences(occurrences, failures);
    }
  }

  // Gives each failure that is a schedule occurrence's the duration of its attempt, in place.
  private static void _timeOccurrences(Whizbang.Core.Temporal.OccurrenceRunLedger? ledger, MessageFailure[] failures) {
    if (ledger is null) {
      return;
    }
    for (var i = 0; i < failures.Length; i++) {
      if (ledger.TryRead(failures[i].MessageId, out var attempt)) {
        failures[i] = failures[i] with { DurationMilliseconds = attempt.DurationMilliseconds };
      }
    }
  }

  private static void _forgetOccurrences(Whizbang.Core.Temporal.OccurrenceRunLedger? ledger, MessageFailure[] failures) {
    if (ledger is null) {
      return;
    }
    foreach (var failure in failures) {
      ledger.Forget(failure.MessageId);
    }
  }

  /// <inheritdoc />
  public override async Task StopAsync(CancellationToken cancellationToken) {
    await _flusher.DisposeAsync();
    await base.StopAsync(cancellationToken);
    LogStopped(_logger);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "FailureFlushWorker started")]
  static partial void LogStarted(ILogger logger);
  [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "FailureFlushWorker stopped")]
  static partial void LogStopped(ILogger logger);
  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "FailureFlushWorker disabled via options — flusher idle")]
  static partial void LogDisabled(ILogger logger);
}

/// <summary>Categorized failure carried by the failure channel.</summary>
public sealed record CategorizedFailure(WorkCategory Category, MessageFailure Failure);

/// <summary>
/// Channel through which workers hand off failed work items. The failure flush worker drains it and
/// records each failure in a batch, which is what schedules the retry or the dead-letter move.
/// Replaceable: a host registers its own implementation before the framework's to intercept or
/// reroute failures; the default is the flush worker itself.
/// </summary>
/// <docs>messaging/failure-handling</docs>
public interface IFailureChannel {
  /// <summary>Enqueue a categorized failure for asynchronous flushing.</summary>
  ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default);
}

/// <summary>Configuration for <see cref="FailureFlushWorker"/>.</summary>
/// <docs>fundamentals/work-coordinator/configuration-reference</docs>
public sealed class FailureFlushWorkerOptions {
  /// <summary>Killswitch — set to <c>false</c> to halt flushing. Default <c>true</c>.</summary>
  public bool Enabled { get; set; } = true;

  /// <summary>Tuning for the inner <see cref="BatchFlusher{T}"/>.</summary>
  public BatchFlusherOptions Flusher { get; set; } = new() {
    MaxBatchSize = 100,
    CoalesceWindowMs = 100,
    ImmediateFlushThreshold = 50,
    ChannelCapacity = 5_000
  };
}
