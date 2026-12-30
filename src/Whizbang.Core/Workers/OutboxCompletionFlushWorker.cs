// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// Drains outbox-completion ids (one per successfully-published outbox message)
/// from a bounded channel, batches them via <see cref="BatchFlusher{T}"/>, and calls
/// <see cref="IWorkCoordinator.CompleteOutboxPublishedAsync"/> per batch.
/// Phase C of work-pump decomposition.
/// </summary>
/// <docs>fundamentals/work-coordinator/batched-flushers</docs>
public sealed partial class OutboxCompletionFlushWorker : BackgroundService, IOutboxCompletionChannel, IQueuedWriteFlusher {
  private readonly IServiceScopeFactory _scopeFactory;
  private readonly OutboxCompletionFlushWorkerOptions _options;
  private readonly WorkCoordinatorOptions _coordinatorOptions;
  private readonly ILogger<OutboxCompletionFlushWorker> _logger;
  private readonly IPinnedConnectionPool _pinnedPool;
  private readonly BatchFlusher<OutboxPublished> _flusher;

  /// <summary>Creates the worker and its inner <see cref="BatchFlusher{T}"/> so the channel is writable before <see cref="ExecuteAsync"/> is invoked.</summary>
  /// <param name="timeProvider">The clock the inner flusher's coalesce window, retry backoff and drain bound run on; null uses <see cref="TimeProvider.System"/>. The container supplies the host's registered clock.</param>
  /// <docs>operations/configuration/configuration-reference</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/FlushWorkerClockWiringTests.cs:OutboxCompletionFlushWorker_RunsItsFlusherOnTheRegisteredClockAsync</tests>
  public OutboxCompletionFlushWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<OutboxCompletionFlushWorkerOptions> options,
    IOptions<WorkCoordinatorOptions> coordinatorOptions,
    ILogger<OutboxCompletionFlushWorker> logger,
    IPinnedConnectionPool pinnedPool,
    TimeProvider? timeProvider = null) {
    ArgumentNullException.ThrowIfNull(scopeFactory);
    _scopeFactory = scopeFactory;
    _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    _coordinatorOptions = coordinatorOptions?.Value ?? throw new ArgumentNullException(nameof(coordinatorOptions));
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
    _pinnedPool = pinnedPool;
    // Started when the host starts this worker, at Accept commands (#1636): nothing is flushed before then.
    _flusher = new BatchFlusher<OutboxPublished>(_flushBatchAsync, _options.Flusher, _logger, timeProvider, started: false);
  }

  /// <inheritdoc />
  public ValueTask EnqueueAsync(Guid outboxMessageId, CancellationToken cancellationToken = default)
    => _flusher.EnqueueAsync(new OutboxPublished(outboxMessageId, SentWithoutPosition: false), cancellationToken);

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxCompletionFlushWorkerTests.cs:EnqueuedIds_SentWithoutTheirPosition_ReachTheCoordinatorBesideTheBatchAsync</tests>
  public ValueTask EnqueueAsync(Guid outboxMessageId, bool sentWithoutPosition, CancellationToken cancellationToken = default)
    => _flusher.EnqueueAsync(new OutboxPublished(outboxMessageId, sentWithoutPosition), cancellationToken);

  /// <inheritdoc />
  /// <docs>fundamentals/work-coordinator/batched-flushers#when-writes-have-landed</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/FlushWorkerIdleSignalTests.cs:OutboxCompletionFlushWorker_ReportsAQueuedCompletionUntilItLandsAsync</tests>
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

  private async Task _flushBatchAsync(IReadOnlyList<OutboxPublished> published, CancellationToken ct) {
    // Killswitch is honored here too: the inner BatchFlusher loop runs independently of
    // ExecuteAsync once started, so the ExecuteAsync short-circuit alone isn't enough to
    // suppress flushes. Drop the batch silently when disabled.
    if (!_options.Enabled) {
      return;
    }
    await using var pin = await _pinnedPool.TryPinForAsync(typeof(OutboxCompletionFlushWorker), ct);
    using var __ctx = PinnedConnectionContext.Push(pin.Connection);
    using var scope = _scopeFactory.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    // 909 (#2825): the events that left without their commit sequence travel with the batch, so the completion records
    // what was sent.
    Guid[] ids = [.. published.Select(p => p.MessageId)];
    Guid[] sentWithoutPosition = [.. published.Where(p => p.SentWithoutPosition).Select(p => p.MessageId)];
    // 1833 (#3406): what became of each schedule occurrence in the batch travels with it, so the completion records
    // the outcome on the occurrence's run row. With no occurrence in flight nothing is looked up per message.
    var ledger = scope.ServiceProvider.GetService<Whizbang.Core.Temporal.OccurrenceRunLedger>();
    var outcomes = ledger is { IsEmpty: false }
      ? OccurrenceOutcomes(ledger, ids, scope.ServiceProvider.GetService<Whizbang.Core.Observability.IServiceInstanceProvider>()?.InstanceId)
      : null;
    await coordinator.CompleteOutboxPublishedAsync(ids, epochs: null, sentWithoutPosition, outcomes, _coordinatorOptions.DebugMode, ct);
    // Forgotten only once the completion landed: a flush that fails is retried with the same outcomes.
    if (outcomes is not null) {
      foreach (var outcome in outcomes) {
        ledger!.Forget(outcome.OccurrenceId);
      }
    }
  }

  /// <summary>
  /// The outcome of each schedule occurrence among <paramref name="ids"/>: what a pre-fire hook decided for one it
  /// dropped, otherwise succeeded, with how long the attempt took. Null when the batch holds no occurrence.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OccurrenceOutcomeFlushTests.cs:ACompletedOccurrence_IsFlushedWithItsOutcome_AndAPlainMessageWithNoneAsync</tests>
  internal static List<Whizbang.Core.Temporal.OccurrenceOutcome>? OccurrenceOutcomes(
      Whizbang.Core.Temporal.OccurrenceRunLedger ledger, IReadOnlyList<Guid> ids, Guid? instanceId) {
    List<Whizbang.Core.Temporal.OccurrenceOutcome>? outcomes = null;
    foreach (var id in ids) {
      if (ledger.TryRead(id, out var attempt)) {
        (outcomes ??= []).Add(new Whizbang.Core.Temporal.OccurrenceOutcome(
          id, attempt.Decided ?? Whizbang.Core.Temporal.ScheduleRunStatus.Succeeded, attempt.DurationMilliseconds, instanceId, attempt.Note));
      }
    }
    return outcomes;
  }

  /// <inheritdoc />
  public override async Task StopAsync(CancellationToken cancellationToken) {
    await _flusher.DisposeAsync();
    await base.StopAsync(cancellationToken);
    LogStopped(_logger);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "OutboxCompletionFlushWorker started: maxBatchSize={MaxBatchSize}, coalesceMs={CoalesceMs}")]
  static partial void LogStarted(ILogger logger, int maxBatchSize, int coalesceMs);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "OutboxCompletionFlushWorker stopped")]
  static partial void LogStopped(ILogger logger);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "OutboxCompletionFlushWorker disabled via options — flusher idle")]
  static partial void LogDisabled(ILogger logger);
}

/// <summary>A published outbox message, and whether it left without its commit sequence (#2825).</summary>
/// <param name="MessageId">The message.</param>
/// <param name="SentWithoutPosition">True when the published envelope carried no commit sequence.</param>
internal readonly record struct OutboxPublished(Guid MessageId, bool SentWithoutPosition);

/// <summary>Channel surface for the outbox publisher (<see cref="OutboxDrainWorker"/>) or a test to enqueue completed ids.</summary>
/// <docs>fundamentals/work-coordinator/batched-flushers</docs>
public interface IOutboxCompletionChannel {
  /// <summary>Enqueue an outbox message id whose transport publish succeeded.</summary>
  ValueTask EnqueueAsync(Guid outboxMessageId, CancellationToken cancellationToken = default);

  /// <summary>
  /// Enqueue an outbox message id whose transport publish succeeded, saying whether the message left without its commit
  /// sequence (#2825): an event written here that the commit-order stamper had not reached when the drain fetched it. The
  /// store records what was sent, so an event the stamp reached between that fetch and the completion is not taken for
  /// one published with its position. A channel that keeps no such record completes the id alone.
  /// </summary>
  /// <param name="outboxMessageId">The published message.</param>
  /// <param name="sentWithoutPosition">True when the published envelope carried no commit sequence.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>A task that completes once the id is queued.</returns>
  /// <docs>fundamentals/messaging/sequence-integrity#released-by-the-stamp</docs>
  ValueTask EnqueueAsync(Guid outboxMessageId, bool sentWithoutPosition, CancellationToken cancellationToken = default)
    => EnqueueAsync(outboxMessageId, cancellationToken);
}

/// <summary>Configuration for <see cref="OutboxCompletionFlushWorker"/>.</summary>
/// <docs>fundamentals/work-coordinator/configuration-reference</docs>
public sealed class OutboxCompletionFlushWorkerOptions {
  /// <summary>
  /// Killswitch. Set to <c>false</c> to halt the flush loop. Producers can still
  /// enqueue (writes go onto the channel), but nothing drains until re-enabled or
  /// the worker is restarted. Default <c>true</c>.
  /// </summary>
  public bool Enabled { get; set; } = true;

  /// <summary>Tuning for the inner <see cref="BatchFlusher{T}"/>.</summary>
  public BatchFlusherOptions Flusher { get; set; } = new() {
    MaxBatchSize = 500,
    CoalesceWindowMs = 10,
    ImmediateFlushThreshold = 250,
    ChannelCapacity = 10_000
  };
}
