// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Observability;
using Whizbang.Core.Tracing;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Groups the parameters for <see cref="WorkCoordinatorFlushHelper.ExecuteFlushAsync"/>.
/// Most fields are kept for source compatibility with strategy call sites; the new-path
/// helper only consumes the ones documented below.
/// </summary>
/// <remarks>
/// <c>RaiseOnMixedStream</c> (#1546) is set by a flush whose caller awaits it (the immediate and scoped strategies'
/// <c>FlushAsync</c>): every outbox message it stores asks the store to raise a WHIZ133 refusal as
/// <see cref="MixedStreamEventException"/> instead of dead-lettering the row, and a sealed stream's refusal as
/// <see cref="StreamSealedException"/> (#1733).
/// <c>DetachedWork</c> (#1721) is where the flush records the detached lifecycle stages it starts, so the stopping host
/// waits for them before it disposes the service provider they resolve their receptors from.
/// <c>IsolatePreStoreFailures</c> (#2313) is set by a flush that carries many callers' queued messages (the interval and
/// batch strategies): a PreDistributeInline failure refuses only its own message, every other message is stored, and
/// nothing is thrown, because no one caller owns the flush.
/// <c>Store</c> (#3241) replaces the coordinator's <see cref="IWorkCoordinator.StoreOutboxMessagesAsync"/> for a flush whose
/// messages commit with something of their caller's (the storage change ledger's save).
/// </remarks>
internal readonly record struct FlushContext(
  IWorkCoordinator? Coordinator,
  IServiceScopeFactory? ScopeFactory,
  IServiceInstanceProvider InstanceProvider,
  WorkCoordinatorOptions Options,
  OutboxMessage[] OutboxMessages,
  InboxMessage[] InboxMessages,
  MessageCompletion[] OutboxCompletions,
  MessageCompletion[] InboxCompletions,
  MessageFailure[] OutboxFailures,
  MessageFailure[] InboxFailures,
  ILifecycleMessageDeserializer? LifecycleMessageDeserializer,
  ILogger? Logger,
  IOptionsMonitor<TracingOptions>? TracingOptions,
  LifecycleMetrics? LifecycleMetrics,
  IWorkChannelWriter? WorkChannelWriter,
  OutboxMessage[]? PendingAuditMessages,
  bool SkipLifecycle = false,
  WorkCoordinatorMetrics? Metrics = null,
  string Strategy = "",
  bool RaiseOnMixedStream = false,
  DetachedLifecycleWork? DetachedWork = null,
  bool IsolatePreStoreFailures = false,
  Func<IWorkCoordinator, OutboxMessage[], int, CancellationToken, Task>? Store = null);

/// <summary>
/// Shim used by the four <see cref="IWorkCoordinatorStrategy"/> implementations to flush
/// their queued operations through the new (post-Phase-H) work-pump path.
/// </summary>
/// <docs>messaging/work-coordinator#inbox-completions</docs>
/// <docs>operations/observability/metrics#work-coordinator</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorFlushHelperInboxCompletionTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorFlushHelperTests.cs:AFlush_RecordsItsDurationTaggedWithTheStrategyAsync</tests>
/// <remarks>
/// <para>
/// The legacy implementation routed every flush through <c>process_work_batch</c> (since removed), which
/// inserted messages, recorded completions/failures, and claimed work in one trip.
/// The new path decomposes those responsibilities:
///  - <c>store_outbox_messages</c> / <c>store_inbox_messages</c> insert new rows
///  - <see cref="IOutboxCompletionChannel"/> + <see cref="IFailureChannel"/> handle completions/failures
///  - <see cref="IInboxHandlerCommitChannel"/> (or <see cref="IWorkCoordinator.CommitHandlerResultAsync"/>
///    without a scope) lands queued inbox completions as handler commits
///  - <c>claim_work</c> is owned by <c>ClaimWorker</c>; nothing is claimed during a flush
/// </para>
/// <para>
/// Lifecycle stages, tracing, and audit-message expansion that this helper used to drive
/// during a flush are now driven by <c>OutboxPublishWorker</c> and <c>InboxDispatchWorker</c>
/// when they pick up the inserted rows. The strategy flush path therefore only needs to
/// persist the queued state and signal the publisher to wake.
/// </para>
/// </remarks>
internal static partial class WorkCoordinatorFlushHelper {
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "One flush decides, for each of six independent streams (outbox rows, inbox rows, outbox completions and failures, inbox completions and failures, and commit notifications), whether there is anything to send and which channel to send it on. The branches are one per stream and do not nest.")]
  internal static async Task<WorkBatch> ExecuteFlushAsync(
    FlushContext ctx,
    CancellationToken ct
  ) {
    if (ctx.OutboxMessages.Length == 0 &&
        ctx.InboxMessages.Length == 0 &&
        ctx.OutboxCompletions.Length == 0 &&
        ctx.InboxCompletions.Length == 0 &&
        ctx.OutboxFailures.Length == 0 &&
        ctx.InboxFailures.Length == 0) {
      return _empty;
    }

    var flushStarted = Stopwatch.GetTimestamp();
    IServiceScope? flushScope = null;
    IWorkCoordinator coordinator;
    IServiceProvider? scopedProvider;

    if (ctx.Coordinator is not null) {
      coordinator = ctx.Coordinator;
      scopedProvider = null;
    } else {
      if (ctx.ScopeFactory is null) {
        throw new InvalidOperationException(
          "FlushContext must supply either Coordinator or ScopeFactory.");
      }
      flushScope = ctx.ScopeFactory.CreateScope();
      coordinator = flushScope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      scopedProvider = flushScope.ServiceProvider;
    }

    try {
      var partitionCount = _resolvePartitionCount(scopedProvider, ctx.Options);

      var enableLifecycleTracing = ctx.TracingOptions?.CurrentValue.IsEnabled(TraceComponents.Lifecycle) ?? false;
      // The coordinator-supplied path has no scope factory, and scopedProvider exists only on the
      // ScopeFactory path, so the factory itself is the only source.
      var lifecycleScopeFactory = ctx.ScopeFactory;

      var outboxMessages = ctx.OutboxMessages;
      var inboxMessages = ctx.InboxMessages;
      var distributeContext = new DistributeLifecycleContext(
        outboxMessages,
        inboxMessages,
        lifecycleScopeFactory,
        ctx.LifecycleMessageDeserializer,
        ctx.Logger,
        enableLifecycleTracing,
        ctx.LifecycleMetrics,
        ctx.DetachedWork);

      if (!ctx.SkipLifecycle) {
        // #2313: a flush that carries many callers' messages (interval, batch) refuses only the messages a pre-store
        // receptor failed for and stores the rest; it belongs to no one caller, so nothing is thrown. A flush its caller
        // awaits for its own messages (immediate, scoped) still stops at the first failure and stores nothing.
        HashSet<Guid>? refused = ctx.IsolatePreStoreFailures ? [] : null;
        await LifecycleInvocationHelper.InvokeDistributeLifecycleStagesAsync(
          LifecycleStage.PreDistributeDetached,
          LifecycleStage.PreDistributeInline,
          refused is null
            ? distributeContext
            : distributeContext with { InlineFailures = InlineStageFailureHandling.RefuseFailedMessages, RefusedMessageIds = refused },
          ct).ConfigureAwait(false);
        if (refused is { Count: > 0 }) {
          outboxMessages = [.. outboxMessages.Where(m => !refused.Contains(m.MessageId))];
          inboxMessages = [.. inboxMessages.Where(m => !refused.Contains(m.MessageId))];
          distributeContext = distributeContext with { OutboxMessages = outboxMessages, InboxMessages = inboxMessages };
          if (ctx.Logger is { } refusalLogger) {
            LogRefusedBeforeStore(refusalLogger, refused.Count, ctx.Strategy, string.Join(", ", refused));
          }
        }

        LifecycleInvocationHelper.InvokeAsyncOnlyLifecycleStage(
          LifecycleStage.DistributeDetached,
          distributeContext,
          ct);
      }

      // #1546: a flush its caller awaits asks the store to raise a mixed-stream refusal to that caller; every other
      // flush leaves it to the store to dead-letter the refused row and keep the rest of the write.
      OutboxMessage[] outboxToStore = ctx.RaiseOnMixedStream
        ? [.. outboxMessages.Select(m => m with { RaiseOnMixedStream = true })]
        : outboxMessages;
      if (ctx.PendingAuditMessages is { Length: > 0 }) {
        outboxToStore = [.. outboxToStore, .. ctx.PendingAuditMessages];
      }

      if (outboxToStore.Length > 0) {
        // #1738: a flush its caller awaits, refused because a stream it appends to is archived under a type that restores
        // on append, restores the stream and stores the same write once more. The archive store is resolved only then.
        await Whizbang.Core.Archival.ArchivedStreamAutoRestore.RunAsync(
          () => ctx.Store is { } store
            ? store(coordinator, outboxToStore, partitionCount, ct)
            : coordinator.StoreOutboxMessagesAsync(outboxToStore, partitionCount, ct),
          () => _archiveStore(ctx, scopedProvider),
          ct).ConfigureAwait(false);
      }

      if (inboxMessages.Length > 0) {
        await coordinator.StoreInboxMessagesAsync(inboxMessages, partitionCount, ct).ConfigureAwait(false);
      }

      var completionChannel = scopedProvider?.GetService<IOutboxCompletionChannel>();
      if (completionChannel is not null) {
        foreach (var c in ctx.OutboxCompletions) {
          await completionChannel.EnqueueAsync(c.MessageId, ct).ConfigureAwait(false);
        }
      }

      var failureChannel = scopedProvider?.GetService<IFailureChannel>();
      if (failureChannel is not null) {
        foreach (var f in ctx.OutboxFailures) {
          await failureChannel.EnqueueAsync(WorkCategory.Outbox, f, ct).ConfigureAwait(false);
        }
        foreach (var f in ctx.InboxFailures) {
          await failureChannel.EnqueueAsync(WorkCategory.Inbox, f, ct).ConfigureAwait(false);
        }
      }

      // Inbox completions a strategy queued (#734). Each becomes a handler commit with no emitted
      // messages: on the handler commit channel inside a scope, or committed on the coordinator directly
      // when the flush runs without one. They used to be counted in the empty-flush check above and then
      // dropped here, so a consumer's handled rows stayed leased until they lapsed and were re-offered.
      if (ctx.InboxCompletions.Length > 0) {
        var commitChannel = scopedProvider?.GetService<IInboxHandlerCommitChannel>();
        foreach (var c in ctx.InboxCompletions) {
          var request = new HandlerCommitRequest(
            HandlerId: c.MessageId,
            InstanceId: ctx.InstanceProvider.InstanceId,
            ServiceName: ctx.InstanceProvider.ServiceName,
            HostName: ctx.InstanceProvider.HostName,
            ProcessId: ctx.InstanceProvider.ProcessId,
            PartitionCount: partitionCount,
            InboxCompletion: new HandlerInboxCompletion(c.MessageId, (int)c.Status),
            DebugMode: ctx.Options.DebugMode);
          if (commitChannel is not null) {
            await commitChannel.EnqueueAsync(request, ct).ConfigureAwait(false);
          } else {
            await coordinator.CommitHandlerResultAsync(request, ct).ConfigureAwait(false);
          }
        }
      }

      // Wake ClaimWorker immediately so freshly-stored outbox/inbox rows are claimed
      // on this tick instead of after the next 250 ms poll. ClaimWorker subscribes to
      // OnNewWorkAvailable / OnNewInboxWorkAvailable to translate this signal into
      // an immediate poll. Without this, dispatch-then-immediately-read flows see a
      // sub-second perspective lag that reads as "no activity" in the UI.
      if (outboxToStore.Length > 0) {
        ctx.WorkChannelWriter?.SignalNewWorkAvailable();
      }
      if (inboxMessages.Length > 0) {
        var inboxChannelWriter = scopedProvider?.GetService<IInboxChannelWriter>();
        inboxChannelWriter?.SignalNewInboxWorkAvailable();
      }

      if (!ctx.SkipLifecycle) {
        // The write is done, so nothing here can refuse it: one message's failing receptor must not skip the stage for
        // the rest of the flush, which can hold many callers' messages. The first failure is still thrown once every
        // message has run, so the caller learns of it as it always has (#2310). The pre-store stage above keeps stopping
        // at the first failure: it can still refuse the write, and nothing is stored when it does.
        await LifecycleInvocationHelper.InvokeDistributeLifecycleStagesAsync(
          LifecycleStage.PostDistributeDetached,
          LifecycleStage.PostDistributeInline,
          distributeContext with { InlineFailures = InlineStageFailureHandling.RunEveryReceptorThenThrowFirst },
          ct).ConfigureAwait(false);
      }
    } finally {
      flushScope?.Dispose();
      ctx.Metrics?.FlushDuration.Record(
        Stopwatch.GetElapsedTime(flushStarted).TotalMilliseconds,
        new KeyValuePair<string, object?>("strategy", ctx.Strategy));
    }

    return _empty;
  }

  // The archive store an AutoRestore refusal restores through: the flush scope's, or one resolved from a scope of its own
  // on the coordinator-supplied path. The store is a singleton, so the scope that resolved it can end at once.
  private static Whizbang.Core.Archival.IArchiveStore? _archiveStore(FlushContext ctx, IServiceProvider? scopedProvider) {
    if (scopedProvider is not null) {
      return scopedProvider.GetService<Whizbang.Core.Archival.IArchiveStore>();
    }
    if (ctx.ScopeFactory is null) {
      return null;
    }
    using var scope = ctx.ScopeFactory.CreateScope();
    return scope.ServiceProvider.GetService<Whizbang.Core.Archival.IArchiveStore>();
  }

  private static int _resolvePartitionCount(IServiceProvider? scopedProvider, WorkCoordinatorOptions fallback) {
    if (scopedProvider is null) {
      return fallback.PartitionCount > 0 ? fallback.PartitionCount : 10000;
    }
    var claimOptions = scopedProvider.GetOptionsValue<ClaimWorkerOptions>();
    if (claimOptions?.PartitionCount > 0) {
      return claimOptions.PartitionCount;
    }
    return fallback.PartitionCount > 0 ? fallback.PartitionCount : 10000;
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "{Count} message(s) refused by a PreDistributeInline receptor were not stored by the {Strategy} flush; every other message in it was: {MessageIds}")]
  private static partial void LogRefusedBeforeStore(ILogger logger, int count, string strategy, string messageIds);

  private static readonly WorkBatch _empty = new() {
    OutboxWork = [],
    InboxWork = [],
    PerspectiveWork = []
  };
}
