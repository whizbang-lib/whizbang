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
using Whizbang.Core.SystemEvents;
using Whizbang.Core.Tracing;
using Whizbang.Core.Validation;

namespace Whizbang.Core.Messaging;

/// <summary>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ImmediateWorkCoordinatorStrategyTests.cs:FlushAsync_ImmediatelyCallsWorkCoordinatorAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ImmediateWorkCoordinatorStrategyTests.cs:QueueOutboxMessage_FlushesOnCallAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ImmediateWorkCoordinatorStrategyTests.cs:QueueInboxMessage_FlushesOnCallAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkFlusherTests.cs:ImmediateStrategy_FlushAsync_DelegatesToStrategyWithRequiredModeAsync</tests>
/// Immediate strategy - flushes queued work to the database immediately for each operation.
/// Provides lowest latency but highest database load.
/// Best for: Real-time scenarios, low-throughput services, critical operations.
/// </summary>
#pragma warning disable S107 // Constructor uses DI injection — many parameters are idiomatic
public partial class ImmediateWorkCoordinatorStrategy(
  IWorkCoordinator coordinator,
  IServiceInstanceProvider instanceProvider,
  WorkCoordinatorOptions options,
  ILogger<ImmediateWorkCoordinatorStrategy> logger,
  IServiceScopeFactory scopeFactory,
  ILifecycleMessageDeserializer lifecycleMessageDeserializer,
  IOptionsMonitor<TracingOptions> tracingOptions,
  IDeferredOutboxChannel deferredChannel,
  IOptions<SystemEventOptions> systemEventOptions,
  IWorkChannelWriter workChannelWriter,
  IAuditDecisionHook? auditDecisionHook,
  DetachedLifecycleWork detachedWork,
  WorkCoordinatorMetrics? metrics = null,
  LifecycleMetrics? lifecycleMetrics = null,
  Whizbang.Core.Tags.CoalesceGroupResolver? coalesceResolver = null,
  AuditTypeResolver? auditEventTypes = null,
  Whizbang.Core.Validation.GuidOrderingValidator? guidOrdering = null
  ) : IWorkCoordinatorStrategy, IWorkFlusher {
#pragma warning restore S107
  // #2528: a message id that is not a UUIDv7 is refused where it is queued, before it can join a batch.
  private readonly Whizbang.Core.Validation.GuidOrderingValidator _guidOrdering = guidOrdering ?? Whizbang.Core.Validation.GuidOrderingValidator.Default;
  private const string STRATEGY_NAME = "immediate";
  private readonly IWorkCoordinator _coordinator = ArgumentGuard.NotNull(coordinator);
  private readonly IServiceInstanceProvider _instanceProvider = ArgumentGuard.NotNull(instanceProvider);
  private readonly WorkCoordinatorOptions _options = ArgumentGuard.NotNull(options);
  private readonly ILogger<ImmediateWorkCoordinatorStrategy> _logger = logger;
  private readonly IServiceScopeFactory _scopeFactory = scopeFactory;
  private readonly ILifecycleMessageDeserializer _lifecycleMessageDeserializer = lifecycleMessageDeserializer;
  private readonly IOptionsMonitor<TracingOptions> _tracingOptions = tracingOptions;
  private readonly IDeferredOutboxChannel _deferredChannel = deferredChannel;
  private readonly IWorkChannelWriter _workChannelWriter = workChannelWriter;
  // The host's record of background work it waits for before disposing the service provider: the detached lifecycle
  // stages this strategy's flushes start are tracked there (#1721).
  private readonly DetachedLifecycleWork _detachedWork = ArgumentGuard.NotNull(detachedWork);
  private readonly WorkCoordinatorMetrics? _metrics = metrics;
  private readonly LifecycleMetrics? _lifecycleMetrics = lifecycleMetrics;
  private readonly SystemEventOptions _systemEventOptions = systemEventOptions.Value;
  private readonly WorkCoordinatorQueues _queues = new(logger, auditDecisionHook, coalesceResolver, auditEventTypes);

  /// <summary>
  /// Queues an outbox message for immediate flush.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ImmediateWorkCoordinatorStrategyTests.cs:QueueOutboxMessage_FlushesOnCallAsync</tests>
  public void QueueOutboxMessage(OutboxMessage message) {
    StreamIdGuard.ThrowIfNonNullEmpty(message.StreamId, message.MessageId, "ImmediateStrategy.QueueOutbox", message.MessageType);
    _guidOrdering.ValidateMessageId(message.MessageId, message.MessageType, "ImmediateStrategy.QueueOutbox");
    _queues.AddOutboxMessage(message, _systemEventOptions);
    LogOutboxMessageQueued(_logger);
  }

  /// <summary>
  /// Queues an inbox message for immediate flush.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ImmediateWorkCoordinatorStrategyTests.cs:QueueInboxMessage_FlushesOnCallAsync</tests>
  public void QueueInboxMessage(InboxMessage message) {
    StreamIdGuard.ThrowIfNonNullEmpty(message.StreamId, message.MessageId, "ImmediateStrategy.QueueInbox", message.MessageType);
    _guidOrdering.ValidateMessageId(message.MessageId, message.MessageType, "ImmediateStrategy.QueueInbox");
    _queues.AddInboxMessage(message);
    LogInboxMessageQueued(_logger);
  }

  /// <summary>
  /// Queues an outbox message completion for immediate flush.
  /// </summary>
  public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) {
    _queues.AddOutboxCompletion(messageId, completedStatus);
    LogOutboxCompletionQueued(_logger);
  }

  /// <summary>
  /// Queues an inbox message completion for immediate flush.
  /// </summary>
  public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) {
    _queues.AddInboxCompletion(messageId, completedStatus);
    LogInboxCompletionQueued(_logger);
  }

  /// <summary>
  /// Queues an outbox message failure for immediate flush.
  /// </summary>
  public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) {
    _queues.AddOutboxFailure(messageId, completedStatus, errorMessage);
    LogOutboxFailureQueued(_logger);
  }

  /// <summary>
  /// Queues an inbox message failure for immediate flush.
  /// </summary>
  public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) {
    _queues.AddInboxFailure(messageId, completedStatus, errorMessage);
    LogInboxFailureQueued(_logger);
  }

  /// <inheritdoc />
  public async Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) {
    // Immediate always flushes eagerly regardless of consume-vs-fire-and-forget intent.
    await FlushAndGetBatchAsync(flags, ct).ConfigureAwait(false);
  }

  /// <summary>
  /// Immediately flushes all queued operations to the work coordinator and returns the work batch.
  /// </summary>
  /// <docs>data/work-coordinator-strategies</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/FlushApiTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ImmediateWorkCoordinatorStrategyTests.cs:FlushAsync_ImmediatelyCallsWorkCoordinatorAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDrainTests.cs:FlushAsync_DrainsDeferredChannel_IncludesInBatchAsync</tests>
  public async Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) {
    _metrics?.FlushCalls.Add(1,
      new KeyValuePair<string, object?>("strategy", STRATEGY_NAME),
      new KeyValuePair<string, object?>("trigger", "api"));
    // Drain deferred channel first - these get written in THIS transaction
    // Events that were published outside transaction context (e.g., PostPerspective handlers)
    // are picked up here and included in the current work batch.
    // The deferred channel bypasses AddOutboxMessage, so this drain is a mint seam of its own:
    // coalesce stamping runs here too (events published outside transaction context, including the
    // audit event-store decorator's mints, arrive this way).
    var drained = DeferredOutboxDrain.PrependTo(_deferredChannel, _queues.OutboxMessages, _queues.Stamp);
    if (drained > 0) {
      LogDeferredChannelDrained(_logger, drained);
    }

    if (_queues.IsEmpty) {
      _metrics?.EmptyFlushCalls.Add(1, new KeyValuePair<string, object?>("strategy", STRATEGY_NAME));
    }

    // Immediate strategy flushes all queued operations at once (WorkCoordinatorFlushHelper)
    LogFlushStarting(
      _logger,
      _queues.OutboxMessages.Count,
      _queues.InboxMessages.Count,
      _queues.OutboxCompletions.Count + _queues.InboxCompletions.Count,
      _queues.OutboxFailures.Count + _queues.InboxFailures.Count
    );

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
          _coordinator, _scopeFactory, _instanceProvider, _options,
          outboxMessages, inboxMessages, outboxCompletions, inboxCompletions,
          outboxFailures, inboxFailures, _lifecycleMessageDeserializer,
          _logger, _tracingOptions, _lifecycleMetrics,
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

    // Clear queues after flush
    _queues.Clear();

    return workBatch;
  }

  /// <inheritdoc />
  Task IWorkFlusher.FlushAsync(CancellationToken ct) =>
    FlushAndGetBatchAsync(WorkBatchOptions.SkipInboxClaiming, ct);

  // ========================================
  // High-Performance LoggerMessage Delegates
  // ========================================

  [LoggerMessage(
    EventId = 1,
    Level = LogLevel.Trace,
    Message = "Immediate strategy: Outbox message queued (will be sent on next Flush)"
  )]
  static partial void LogOutboxMessageQueued(ILogger logger);

  [LoggerMessage(
    EventId = 2,
    Level = LogLevel.Trace,
    Message = "Immediate strategy: Inbox message queued (will be stored on next Flush)"
  )]
  static partial void LogInboxMessageQueued(ILogger logger);

  [LoggerMessage(
    EventId = 3,
    Level = LogLevel.Trace,
    Message = "Immediate strategy: Outbox completion queued (will be reported on next Flush)"
  )]
  static partial void LogOutboxCompletionQueued(ILogger logger);

  [LoggerMessage(
    EventId = 4,
    Level = LogLevel.Trace,
    Message = "Immediate strategy: Inbox completion queued (will be reported on next Flush)"
  )]
  static partial void LogInboxCompletionQueued(ILogger logger);

  [LoggerMessage(
    EventId = 5,
    Level = LogLevel.Trace,
    Message = "Immediate strategy: Outbox failure queued (will be reported on next Flush)"
  )]
  static partial void LogOutboxFailureQueued(ILogger logger);

  [LoggerMessage(
    EventId = 6,
    Level = LogLevel.Trace,
    Message = "Immediate strategy: Inbox failure queued (will be reported on next Flush)"
  )]
  static partial void LogInboxFailureQueued(ILogger logger);

  [LoggerMessage(
    EventId = 7,
    Level = LogLevel.Trace,
    Message = "Immediate strategy flush: {OutboxMsgCount} outbox, {InboxMsgCount} inbox, {CompletionCount} completions, {FailureCount} failures"
  )]
  static partial void LogFlushStarting(
    ILogger logger,
    int outboxMsgCount,
    int inboxMsgCount,
    int completionCount,
    int failureCount
  );

  [LoggerMessage(
    EventId = 8,
    Level = LogLevel.Debug,
    Message = "Immediate strategy: Drained {Count} deferred messages from channel into current work batch"
  )]
  static partial void LogDeferredChannelDrained(ILogger logger, int count);
}
