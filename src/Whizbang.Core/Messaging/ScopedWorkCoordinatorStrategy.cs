// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Observability;
using Whizbang.Core.Tracing;
using Whizbang.Core.Validation;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Groups optional lifecycle and tracing dependencies for <see cref="ScopedWorkCoordinatorStrategy"/>.
/// </summary>
public record ScopedWorkCoordinatorDependencies {
  /// <summary>The time-ordering check for queued message ids (#2528); the default validator when null.</summary>
  public Whizbang.Core.Validation.GuidOrderingValidator? GuidOrdering { get; init; }
  /// <summary>Service scope factory for resolving lifecycle invokers.</summary>
  public IServiceScopeFactory? ScopeFactory { get; init; }
  /// <summary>Deserializer for lifecycle messages.</summary>
  public ILifecycleMessageDeserializer? LifecycleMessageDeserializer { get; init; }
  /// <summary>Tracing options monitor for controlling span emission.</summary>
  public IOptionsMonitor<TracingOptions>? TracingOptions { get; init; }
  /// <summary>System event options for audit event generation.</summary>
  public SystemEvents.SystemEventOptions? SystemEventOptions { get; init; }
  /// <summary>Coalesce-group resolver for tag-bound coalesce stamping at the mint seam.</summary>
  public Tags.CoalesceGroupResolver? CoalesceResolver { get; init; }
  /// <summary>The registered audit decision hook, consulted for every audit record this strategy builds.</summary>
  public SystemEvents.IAuditDecisionHook? AuditDecisionHook { get; init; }
  /// <summary>Resolves an audited event's type through the message-type catalog, as the audit ledger rebuild does.</summary>
  public SystemEvents.AuditTypeResolver? AuditEventTypes { get; init; }
  /// <summary>
  /// The process-wide deferred outbox channel, drained at the start of every flush so the audit records and
  /// strategy-less publishes queued on it are stored (#2228). The factory always supplies it.
  /// </summary>
  /// <docs>fundamentals/dispatcher/message-cascade#deferred-event-channel</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DeferredChannelDrainEveryStrategyTests.cs:Flush_WithOnlyDeferredMessages_StoresThemAndEmptiesTheChannelAsync</tests>
  public IDeferredOutboxChannel? DeferredChannel { get; init; }
}

/// <summary>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ScopedWorkCoordinatorStrategyTests.cs:DisposeAsync_FlushesQueuedMessagesAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ScopedWorkCoordinatorStrategyTests.cs:FlushAsync_BeforeDisposal_FlushesImmediatelyAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ScopedWorkCoordinatorStrategyTests.cs:MultipleQueues_FlushedTogetherOnDisposalAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkFlusherTests.cs:ScopedStrategy_FlushAsync_DelegatesToStrategyWithRequiredModeAsync</tests>
/// Scoped strategy - batches operations within a scope (e.g., HTTP request, message handler).
/// Flushes on scope disposal (IAsyncDisposable pattern).
/// Provides a good balance of latency and efficiency.
/// Best for: Web APIs, message handlers, transactional operations.
/// </summary>
/// <remarks>
/// Initializes a new instance of <see cref="ScopedWorkCoordinatorStrategy"/>.
/// </remarks>
#pragma warning disable S107 // Constructor uses DI injection — many parameters are idiomatic
public partial class ScopedWorkCoordinatorStrategy(
  IWorkCoordinator coordinator,
  IServiceInstanceProvider instanceProvider,
  IWorkChannelWriter? workChannelWriter,
  WorkCoordinatorOptions options,
  ILogger<ScopedWorkCoordinatorStrategy> logger,
  IInboxChannelWriter inboxChannelWriter,
  DetachedLifecycleWork detachedWork,
  ScopedWorkCoordinatorDependencies? dependencies = null,
  WorkCoordinatorMetrics? metrics = null,
  LifecycleMetrics? lifecycleMetrics = null) : IWorkCoordinatorStrategy, IWorkFlusher, IAsyncDisposable {
#pragma warning restore S107
  private const string STRATEGY_NAME = "scoped";

  private readonly IWorkCoordinator _coordinator = ArgumentGuard.NotNull(coordinator);
  private readonly IServiceInstanceProvider _instanceProvider = ArgumentGuard.NotNull(instanceProvider);
  private readonly IWorkChannelWriter? _workChannelWriter = workChannelWriter;
  private readonly IInboxChannelWriter _inboxChannelWriter = inboxChannelWriter;
  // The host's record of background work it waits for before disposing the service provider: the detached lifecycle
  // stages this strategy's flushes start are tracked there (#1721).
  private readonly DetachedLifecycleWork _detachedWork = ArgumentGuard.NotNull(detachedWork);
  private readonly WorkCoordinatorOptions _options = ArgumentGuard.NotNull(options);
  private readonly ILogger<ScopedWorkCoordinatorStrategy> _logger = logger;
  private readonly ScopedWorkCoordinatorDependencies _dependencies = dependencies ?? new ScopedWorkCoordinatorDependencies();
  private readonly WorkCoordinatorMetrics? _metrics = metrics;
  private readonly LifecycleMetrics? _lifecycleMetrics = lifecycleMetrics;
  private readonly WorkCoordinatorQueues _queues = new(logger, dependencies?.AuditDecisionHook, dependencies?.CoalesceResolver, dependencies?.AuditEventTypes);

  private bool _disposed;

  /// <inheritdoc />
  public void QueueOutboxMessage(OutboxMessage message) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    StreamIdGuard.ThrowIfNonNullEmpty(message.StreamId, message.MessageId, "ScopedStrategy.QueueOutbox", message.MessageType);
    (_dependencies.GuidOrdering ?? Whizbang.Core.Validation.GuidOrderingValidator.Default).ValidateMessageId(message.MessageId, message.MessageType, "ScopedStrategy.QueueOutbox");

    _queues.AddOutboxMessage(message, _dependencies.SystemEventOptions);
    LogQueuedOutboxMessage(_logger, message.MessageId, message.Destination);
  }

  /// <inheritdoc />
  public void QueueInboxMessage(InboxMessage message) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    StreamIdGuard.ThrowIfNonNullEmpty(message.StreamId, message.MessageId, "ScopedStrategy.QueueInbox", message.MessageType);
    (_dependencies.GuidOrdering ?? Whizbang.Core.Validation.GuidOrderingValidator.Default).ValidateMessageId(message.MessageId, message.MessageType, "ScopedStrategy.QueueInbox");

    _queues.AddInboxMessage(message);
    LogQueuedInboxMessage(_logger, message.MessageId, message.HandlerName);
  }

  /// <inheritdoc />
  public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) {
    ObjectDisposedException.ThrowIf(_disposed, this);

    _queues.AddOutboxCompletion(messageId, completedStatus);
    LogQueuedOutboxCompletion(_logger, messageId, completedStatus);
  }

  /// <inheritdoc />
  public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) {
    ObjectDisposedException.ThrowIf(_disposed, this);

    _queues.AddInboxCompletion(messageId, completedStatus);
    LogQueuedInboxCompletion(_logger, messageId, completedStatus);
  }

  /// <inheritdoc />
  public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) {
    ObjectDisposedException.ThrowIf(_disposed, this);

    _queues.AddOutboxFailure(messageId, completedStatus, errorMessage);
    LogQueuedOutboxFailure(_logger, messageId, errorMessage);
  }

  /// <inheritdoc />
  public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) {
    ObjectDisposedException.ThrowIf(_disposed, this);

    _queues.AddInboxFailure(messageId, completedStatus, errorMessage);
    LogQueuedInboxFailure(_logger, messageId, errorMessage);
  }

  /// <inheritdoc />
  public async Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) {
    // Scoped flushes immediately regardless of consume-vs-fire-and-forget intent.
    // The scope IS the batching boundary, and deferring to DisposeAsync is unreliable
    // (DbContext may be disposed by the DI container before our DisposeAsync runs).
    await FlushAndGetBatchAsync(flags, ct).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    _metrics?.FlushCalls.Add(1,
      new KeyValuePair<string, object?>("strategy", STRATEGY_NAME),
      new KeyValuePair<string, object?>("trigger", "api"));

    // #2228: what was queued on the deferred channel is written by this flush, before the empty check, so a
    // scope whose only work is an audited direct append still stores its audit record.
    var drained = DeferredOutboxDrain.PrependTo(_dependencies.DeferredChannel, _queues.OutboxMessages, _queues.Stamp);
    if (drained > 0) {
      LogDeferredChannelDrained(_logger, drained);
    }

    if (_queues.IsEmpty) {
      _metrics?.EmptyFlushCalls.Add(1, new KeyValuePair<string, object?>("strategy", STRATEGY_NAME));
      return new WorkBatch {
        OutboxWork = [],
        InboxWork = [],
        PerspectiveWork = []
      };
    }

    // Log a summary of what's being flushed to the database
    LogFlushSummary(_logger, _queues.OutboxMessages.Count, _queues.InboxMessages.Count);
    LogFlushingWithInstanceId(_logger, _instanceProvider.InstanceId, _instanceProvider.ServiceName, _queues.OutboxMessages.Count);

    // Snapshot arrays from queues + pending audit messages
    var outboxMessages = _queues.OutboxMessages.ToArray();
    var inboxMessages = _queues.InboxMessages.ToArray();
    var outboxCompletions = _queues.OutboxCompletions.ToArray();
    var inboxCompletions = _queues.InboxCompletions.ToArray();
    var outboxFailures = _queues.OutboxFailures.ToArray();
    var inboxFailures = _queues.InboxFailures.ToArray();
    var pendingAuditMessages = _queues.PendingAuditMessages.Count > 0
      ? _queues.PendingAuditMessages.ToArray()
      : null;

    WorkBatch workBatch;
    try {
      workBatch = await WorkCoordinatorFlushHelper.ExecuteFlushAsync(
        new FlushContext(
          _coordinator, _dependencies.ScopeFactory, _instanceProvider, _options,
          outboxMessages, inboxMessages, outboxCompletions, inboxCompletions,
          outboxFailures, inboxFailures, _dependencies.LifecycleMessageDeserializer,
          _logger, _dependencies.TracingOptions, _lifecycleMetrics,
          WorkChannelWriter: _workChannelWriter, PendingAuditMessages: pendingAuditMessages,
          // #1546: this flush's caller awaits it, so a mixed-stream refusal is raised to it.
          Metrics: _metrics, Strategy: STRATEGY_NAME, RaiseOnMixedStream: true, DetachedWork: _detachedWork),
        ct
      );
    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
      // The caller withdrew this work: the write rolled back and the caller is told it was canceled,
      // so nothing may write it after all, neither a later flush nor the disposal safety net (#1410
      // follow-up). A cancellation the caller did not ask for keeps the work, as any other failure does.
      _queues.Clear();
      throw;
    } catch (MixedStreamEventException) {
      // #1546: the store refused the write for mixing ephemeral and Sourced events on one stream. It rolled back
      // and the caller has the refusal; the same write is refused every time, so it is withdrawn rather than
      // offered to a later flush (which it would fail too) or to the disposal safety net.
      _queues.Clear();
      throw;
    } catch (StreamVersionConflictException) {
      // #2659: refused because a stream it appends to moved since its handling read it. It rolled back and the caller
      // has the conflict; the same write names the same stale version every time, so it is withdrawn as above.
      _queues.Clear();
      throw;
    } catch (StreamSealedException) {
      // #1733: the store refused the write because a stream it appends to is sealed. It rolled back and the caller has
      // the refusal; a sealed stream refuses the same write every time, so it is withdrawn as above.
      _queues.Clear();
      throw;
    } catch (Whizbang.Core.Archival.StreamArchivedException) {
      // #1738: refused because a stream it appends to is archived, under Refuse, or under AutoRestore once the restore
      // and the one retry did not put it back. The same write is refused until someone restores the stream, so it is
      // withdrawn as above.
      _queues.Clear();
      throw;
    }

    // Clear queues after successful flush
    _queues.Clear();

    RouteClaimedInboxWorkToChannel(workBatch);

    return workBatch;
  }

  // Removed _logPostFlushDiagnostics: the legacy ProcessWorkBatchAsync path (since removed) returned the
  // claimed batch synchronously, so an empty result after a non-empty queue indicated a
  // real bug. After the Phase H decomposition the flush helper persists messages and
  // returns an empty WorkBatch by design — claiming is now async via ClaimWorker. The
  // "CRITICAL BUG" log floods the BFF console with false positives on every dispatch.

  /// <summary>Routes claimed inbox work to the publisher worker via the in-memory channel,
  /// deduplicating by IsInFlight. No-op when no channel writer is configured or the batch has
  /// no inbox rows.</summary>
  /// <remarks>
  /// Internal rather than private so the dedup itself can be asserted. Since the work-pump
  /// decomposition a flush only stores rows — claiming moved to the claim worker — so the only
  /// caller always hands this an empty batch, and the dedup that decides whether a claimed row
  /// reaches the publisher would otherwise go untested until the day claiming moves back.
  /// </remarks>
  internal void RouteClaimedInboxWorkToChannel(WorkBatch workBatch) {
    if (workBatch.InboxWork.Count == 0) {
      return;
    }
    // S3267: Loop body has side effects (channel writer mutation) — LINQ not appropriate
#pragma warning disable S3267
    foreach (var inboxWork in workBatch.InboxWork) {
      if (!_inboxChannelWriter.IsInFlight(inboxWork.MessageId)) {
        _inboxChannelWriter.TryWrite(inboxWork);
      }
    }
#pragma warning restore S3267
  }

  /// <inheritdoc />
  Task IWorkFlusher.FlushAsync(CancellationToken ct) =>
    FlushAndGetBatchAsync(WorkBatchOptions.SkipInboxClaiming, ct);

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    if (_disposed) {
      return;
    }

    // Safety net: persist any remaining queued data WITHOUT lifecycle stages.
    // In normal operation, the middleware (or explicit FlushAsync) has already flushed
    // with full lifecycle while the scope was alive. By the time DisposeAsync runs,
    // ambient resources like HttpContext may be disposed — so skip lifecycle to avoid
    // ObjectDisposedException.
    if (!_queues.IsEmpty) {
      LogDisposingWithUnflushedOperations(
        _logger,
        _queues.OutboxMessages.Count,
        _queues.InboxMessages.Count,
        _queues.OutboxCompletions.Count + _queues.InboxCompletions.Count,
        _queues.OutboxFailures.Count + _queues.InboxFailures.Count
      );

      try {
        // Snapshot arrays from queues + pending audit messages
        var outboxMessages = _queues.OutboxMessages.ToArray();
        var inboxMessages = _queues.InboxMessages.ToArray();
        var outboxCompletions = _queues.OutboxCompletions.ToArray();
        var inboxCompletions = _queues.InboxCompletions.ToArray();
        var outboxFailures = _queues.OutboxFailures.ToArray();
        var inboxFailures = _queues.InboxFailures.ToArray();
        var pendingAuditMessages = _queues.PendingAuditMessages.Count > 0
          ? _queues.PendingAuditMessages.ToArray()
          : null;

        await WorkCoordinatorFlushHelper.ExecuteFlushAsync(
          new FlushContext(
            _coordinator, _dependencies.ScopeFactory, _instanceProvider, _options,
            outboxMessages, inboxMessages, outboxCompletions, inboxCompletions,
            outboxFailures, inboxFailures, _dependencies.LifecycleMessageDeserializer,
            _logger, _dependencies.TracingOptions, _lifecycleMetrics,
            WorkChannelWriter: _workChannelWriter, PendingAuditMessages: pendingAuditMessages,
            // Disposal drain: the ONE deliberate lifecycle skip (issue #485 kept it) — a
            // shutdown's backgrounded stage halves would race process exit.
            SkipLifecycle: true,
            Metrics: _metrics, Strategy: STRATEGY_NAME, DetachedWork: _detachedWork),
          ct: default
        );

        _queues.Clear();
      } catch (Exception ex) {
        LogErrorFlushingOnDisposal(_logger, ex);
      }
    }

    _disposed = true;
    GC.SuppressFinalize(this);
  }

  // LoggerMessage definitions

  /// <summary>Logs a queued outbox message with its destination.</summary>
  [LoggerMessage(
    EventId = 1,
    Level = LogLevel.Trace,
    Message = "Queued outbox message {MessageId} for {Destination}"
  )]
  static partial void LogQueuedOutboxMessage(ILogger logger, Guid messageId, string? destination);

  /// <summary>Logs a queued inbox message with its handler name.</summary>
  [LoggerMessage(
    EventId = 2,
    Level = LogLevel.Trace,
    Message = "Queued inbox message {MessageId} for handler {HandlerName}"
  )]
  static partial void LogQueuedInboxMessage(ILogger logger, Guid messageId, string handlerName);

  /// <summary>Logs a queued outbox completion with its processing status.</summary>
  [LoggerMessage(
    EventId = 3,
    Level = LogLevel.Trace,
    Message = "Queued outbox completion for {MessageId} with status {Status}"
  )]
  static partial void LogQueuedOutboxCompletion(ILogger logger, Guid messageId, MessageProcessingStatus status);

  /// <summary>Logs a queued inbox completion with its processing status.</summary>
  [LoggerMessage(
    EventId = 4,
    Level = LogLevel.Trace,
    Message = "Queued inbox completion for {MessageId} with status {Status}"
  )]
  static partial void LogQueuedInboxCompletion(ILogger logger, Guid messageId, MessageProcessingStatus status);

  /// <summary>Logs a queued outbox failure with the error message.</summary>
  [LoggerMessage(
    EventId = 5,
    Level = LogLevel.Trace,
    Message = "Queued outbox failure for {MessageId}: {Error}"
  )]
  static partial void LogQueuedOutboxFailure(ILogger logger, Guid messageId, string error);

  /// <summary>Logs a queued inbox failure with the error message.</summary>
  [LoggerMessage(
    EventId = 6,
    Level = LogLevel.Trace,
    Message = "Queued inbox failure for {MessageId}: {Error}"
  )]
  static partial void LogQueuedInboxFailure(ILogger logger, Guid messageId, string error);

  /// <summary>Logs a summary of outbox and inbox queue counts before flushing.</summary>
  [LoggerMessage(
    EventId = 7,
    Level = LogLevel.Debug,
    Message = "Outbox flush: Queued={Queued} | Inbox flush: Queued={InboxQueued}"
  )]
  static partial void LogFlushSummary(ILogger logger, int queued, int inboxQueued);

  /// <summary>Logs a warning when the scoped strategy is disposing with unflushed operations.</summary>
  [LoggerMessage(
    EventId = 10,
    Level = LogLevel.Warning,
    Message = "Scoped strategy disposing with unflushed operations: {OutboxMsg} outbox messages, {InboxMsg} inbox messages, {Completions} completions, {Failures} failures"
  )]
  static partial void LogDisposingWithUnflushedOperations(ILogger logger, int outboxMsg, int inboxMsg, int completions, int failures);

  /// <summary>Logs an error that occurred while flushing during disposal.</summary>
  [LoggerMessage(
    EventId = 11,
    Level = LogLevel.Error,
    Message = "Error flushing scoped strategy on disposal"
  )]
  static partial void LogErrorFlushingOnDisposal(ILogger logger, Exception ex);

  /// <summary>Logs the instance ID and service name during a flush operation.</summary>
  [LoggerMessage(
    EventId = 12,
    Level = LogLevel.Debug,
    Message = "Flushing {Count} outbox messages with InstanceId={InstanceId}, Service={ServiceName}"
  )]
  static partial void LogFlushingWithInstanceId(ILogger logger, Guid instanceId, string serviceName, int count);

  [LoggerMessage(
    EventId = 13,
    Level = LogLevel.Debug,
    Message = "Scoped strategy: Drained {Count} deferred messages from channel into this flush"
  )]
  static partial void LogDeferredChannelDrained(ILogger logger, int count);

}
