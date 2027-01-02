// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Tracing;

namespace Whizbang.Core.Workers;

/// <summary>
/// Drains outbox work from <see cref="IWorkChannelWriter"/> and publishes each item to transport via
/// <see cref="IMessagePublishStrategy"/>. On success enqueues to <see cref="IOutboxCompletionChannel"/>;
/// on failure routes to <see cref="IFailureChannel"/>; on transport-not-ready re-buffers to the same
/// channel and renews the held rows' leases through <see cref="IWorkCoordinator"/> (#1606). Fires Pre/Post Outbox
/// lifecycle stages (PreOutboxDetached/Inline before publish, PostOutboxDetached/Inline +
/// PostLifecycleDetached/Inline after publish) when the lifecycle deps are wired.
/// </summary>
/// <remarks>
/// Replaces the publish-half of the legacy <c>WorkCoordinatorPublisherWorker</c>. The claim-half lives
/// in <see cref="ClaimWorker"/>; the DB-flush half lives in <see cref="OutboxCompletionFlushWorker"/>.
/// Picks bulk vs singular path from <see cref="IMessagePublishStrategy.SupportsBulkPublish"/>.
/// </remarks>
/// <docs>messaging/outbox-pattern#publish-pipeline</docs>
/// <remarks>
/// Constructor. A host with no transport receives <see cref="NullMessagePublishStrategy"/>, whose
/// <see cref="IMessagePublishStrategy.IsConfigured"/> is false; <see cref="ExecuteAsync"/> then logs a
/// warning and exits — equivalent to <see cref="OutboxPublishWorkerOptions.Enabled"/> being false.
/// </remarks>
[method: System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Legacy publisher worker has many cooperating DI-injected dependencies by design; bundling would obscure DI registration intent.")]
public sealed partial class OutboxPublishWorker(
  IServiceScopeFactory scopeFactory,
  IWorkChannelWriter workChannelWriter,
  IOutboxCompletionChannel outboxCompletionChannel,
  IFailureChannel failureChannel,
  IOptions<OutboxPublishWorkerOptions> options,
  ILogger<OutboxPublishWorker> logger,
  IServiceInstanceProvider instanceProvider,
  IMessagePublishStrategy publishStrategy,
  ILifecycleMessageDeserializer lifecycleMessageDeserializer,
  IOptionsMonitor<TracingOptions> tracingOptions,
  IOptions<LeaseHandleOptions> leaseHandleOptions,
  IOptions<LeaseRenewalWorkerOptions> leaseRenewalOptions,
  IDeadLetterStore deadLetterStore,
  IGenerationProvider generationProvider,
  IPinnedConnectionPool pinnedPool,
  IOccurrencePublishGate occurrenceGate,
  LeaseRegistry? leaseRegistry = null,
  TimeProvider? timeProvider = null,
  Whizbang.Core.Observability.DeadLetterMetrics? dlqMetrics = null,
  WorkCompletionMeter? completionMeter = null,
  DeadLetterLoggingOptions? deadLetterLogging = null) : BackgroundService {
  private readonly WorkCompletionMeter? _completionMeter = completionMeter;
  private readonly IPinnedConnectionPool _pinnedPool = pinnedPool;
  // Defaults to the no-op gate, so hosts that never registered one publish exactly as before.
  private readonly IOccurrencePublishGate _occurrenceGate = occurrenceGate;
  private const string LIFECYCLE_PRE_OUTBOX_ASYNC = "Lifecycle PreOutboxDetached";
  private const string LIFECYCLE_PRE_OUTBOX_INLINE = "Lifecycle PreOutboxInline";
  private const string LIFECYCLE_POST_OUTBOX_ASYNC = "Lifecycle PostOutboxDetached";
  private const string LIFECYCLE_POST_OUTBOX_INLINE = "Lifecycle PostOutboxInline";

  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  private readonly IMessagePublishStrategy _publishStrategy = publishStrategy;
  private readonly IWorkChannelWriter _workChannelWriter = ArgumentGuard.NotNull(workChannelWriter);
  private readonly IOutboxCompletionChannel _outboxCompletionChannel = ArgumentGuard.NotNull(outboxCompletionChannel);
  private readonly IFailureChannel _failureChannel = ArgumentGuard.NotNull(failureChannel);
  // #1606: when each row held for a not-ready transport last had its lease renewed. Read and written only by
  // the publish loop (one flow of control), so a plain dictionary; an entry is dropped when its row next
  // reaches a ready transport.
  private readonly Dictionary<Guid, DateTimeOffset> _holdRenewedAt = [];
  private readonly OutboxPublishWorkerOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly ILogger<OutboxPublishWorker> _logger = ArgumentGuard.NotNull(logger);
  private readonly ILifecycleMessageDeserializer _lifecycleMessageDeserializer = lifecycleMessageDeserializer;
  private readonly IOptionsMonitor<TracingOptions> _tracingOptions = tracingOptions;
  private readonly LeaseHandleOptions _leaseHandleOptions = leaseHandleOptions.Value;
  private readonly LeaseRenewalWorkerOptions _leaseRenewalOptions = leaseRenewalOptions.Value;
  private readonly LeaseRegistry? _leaseRegistry = leaseRegistry;
  private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
  // Slice 3b of release/v0.645.0-alpha.1 — when all three are wired AND
  // MaxOutboxAttempts is set, rows at/over the cap promote to wh_dead_letters
  // before falling through to the failure-channel path. Mirrors the
  // OutboxDrainWorker.cs:287-312 design but in the post-failure catch sites
  // since this worker has no pre-publish gate.
  private readonly IServiceInstanceProvider _instanceProvider = instanceProvider;
  private readonly IDeadLetterStore _deadLetterStore = deadLetterStore;
  private readonly LogLevel _deadLetterLevel = DeadLetterLog.LevelFrom(deadLetterLogging);
  private readonly IGenerationProvider _generationProvider = generationProvider;
  private readonly Whizbang.Core.Observability.DeadLetterMetrics? _dlqMetrics = dlqMetrics;

  /// <summary>
  /// Event raised after a message is successfully published to transport. Mirrors the legacy
  /// <c>WorkCoordinatorPublisherWorker.OnOutboxMessagePublished</c> contract — test fixtures use it
  /// for deterministic synchronization.
  /// </summary>
  /// <docs>messaging/outbox-pattern#processing-hooks</docs>
  public event OutboxMessagePublishedHandler? OnOutboxMessagePublished;

  /// <summary>
  /// Event raised after the publish loop drains a batch and finds the work channel empty.
  /// Mirrors the legacy <c>WorkCoordinatorPublisherWorker.OnWorkProcessingIdle</c> contract —
  /// test fixtures use it as a "this worker has no pending work" signal.
  /// </summary>
  /// <docs>messaging/outbox-pattern#processing-hooks</docs>
  public event WorkProcessingIdleHandler? OnWorkProcessingIdle;

  /// <summary>
  /// True when the work channel currently has no pending items. Best-effort proxy — a producer
  /// can write between this read and the next loop iteration. Test fixtures wire
  /// <see cref="OnWorkProcessingIdle"/> after sampling <c>IsIdle</c> to close the race window.
  /// </summary>
  public bool IsIdle => _workChannelWriter.Reader.Count == 0;

  private void _maybeFireIdle() {
    if (_workChannelWriter.Reader.Count == 0) {
      OnWorkProcessingIdle?.Invoke();
    }
  }

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    LogStarted(_logger, _publishStrategy.SupportsBulkPublish, _options.MaxBulkPublishBatchSize);

    if (!_options.Enabled || !_publishStrategy.IsConfigured) {
      if (!_publishStrategy.IsConfigured) { LogNoTransportRegistered(_logger); }
      LogDisabled(_logger);
      try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { /* stopping is the normal way out of this wait */ }
      LogStopped(_logger);
      return;
    }

    try {
      if (_publishStrategy.SupportsBulkPublish) {
        await _bulkLoopAsync(stoppingToken);
      } else {
        await _singularLoopAsync(stoppingToken);
      }
    } catch (OperationCanceledException) {
      // expected on shutdown
    }

    LogStopped(_logger);
  }

  // ============================================================
  // Singular path
  // ============================================================

  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Each item waits on transport readiness, consults the occurrence gate (which can proceed, drop or defer), and on failure tries the dead-letter promotion before giving up. Shutdown cancellation is separated from a genuine publish failure at both points.")]
  private async Task _singularLoopAsync(CancellationToken stoppingToken) {
    await foreach (var work in _workChannelWriter.Reader.ReadAllAsync(stoppingToken)) {
      try {
        if (!await _publishStrategy.IsReadyAsync(stoppingToken)) {
          await _holdForTransportAsync([work], stoppingToken);
          continue;
        }
        _holdRenewedAt.Remove(work.MessageId);

        // Phase H step 9 slice 5: lease-tied cancellation. Wrap the publish + lifecycle stages
        // in a LeaseHandle whose token cancels at lease_expiry - LeaseGraceSeconds. A hung
        // PublishAsync that ignores its CT (e.g., transport library blocking on a TCP read
        // without timeout) gets abandoned by the executor; failure-channel routing runs.
        var leaseDeadline = _timeProvider.GetUtcNow()
          + TimeSpan.FromSeconds(Math.Max(1, _leaseRenewalOptions.LeaseSeconds - _leaseHandleOptions.LeaseGraceSeconds));
        using var lease = new LeaseHandle(
          workId: work.MessageId,
          category: WorkCategory.Outbox,
          deadline: leaseDeadline,
          maxRenewals: _leaseHandleOptions.MaxRenewalsPerWork,
          timeProvider: _timeProvider,
          linkedTokens: [stoppingToken]);
        _leaseRegistry?.Register(lease);

        await LeaseDispatchExecutor.RunWithLeaseAsync(lease, async leaseCt => {
          await using var pin = await _pinnedPool.TryPinForAsync(typeof(OutboxPublishWorker), leaseCt);
          using var __ctx = PinnedConnectionContext.Push(pin.Connection);
          await using var scope = _scopeFactory.CreateAsyncScope();

          // Pre-fire gate (F2): for a schedule occurrence this runs the developer's IScheduleFireHook
          // BEFORE the job executes — check security / refresh the run-as authority / skip / cancel /
          // defer. Non-occurrence messages (and hosts with no hook) short-circuit to Proceed, so the
          // normal publish path is untouched. Runs before the pre-outbox lifecycle so a dropped
          // occurrence does nothing at all.
          var gateDecision = await _occurrenceGate.EvaluateAsync(work, leaseCt);
          if (gateDecision is not OccurrencePublishDecision.Proceed) {
            if (gateDecision is OccurrencePublishDecision.Drop) {
              // Complete it without publishing — the occurrence is dropped, not delivered.
              await _outboxCompletionChannel.EnqueueAsync(work.MessageId, leaseCt);
            } else {
              // Deferred: the gate already rescheduled the message; just let go of it.
              _workChannelWriter.RemoveInFlight(work.MessageId);
            }
            return;
          }

          await SecurityContextHelper.EstablishFullContextAsync(work.Envelope, scope.ServiceProvider, leaseCt);
          var receptorInvoker = scope.ServiceProvider.GetService<IReceptorInvoker>();
          var traceContext = _extractTraceContext(work);
          var enableLifecycleSpans = _tracingOptions.CurrentValue.IsEnabled(TraceComponents.Lifecycle);

          try {
            var (tracking, typedEnvelope) = await _invokePreOutboxLifecycleAsync(
              work, scope, receptorInvoker, traceContext, enableLifecycleSpans, leaseCt);

            var result = await _publishStrategy.PublishAsync(work, leaseCt);

            await _invokePostOutboxLifecycleAsync(
              work, scope, tracking, typedEnvelope, traceContext, enableLifecycleSpans, leaseCt);

            await _routeResultAsync(work, result, leaseCt);
          } finally {
            // #2228: the pre-outbox stages began this message's tracking, so it ends here on every outcome
            // (a stage or the publish that throws included), before the failure is routed.
            _endOutboxTracking(scope, work);
          }
        });
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        throw;
      } catch (Exception ex) {
        LogPublishFailed(_logger, work.MessageId, ex);
        _workChannelWriter.RemoveInFlight(work.MessageId);
        // Slice 3b: prefer DLQ promotion on cap-reached; ex.ToString() preserves
        // the full stack so Slice 2's SQL fingerprint sees the type token + frames.
        if (!await _tryPromoteToDlqAsync(work, ex.ToString(), stoppingToken, ex)) {
          await _failureChannel.EnqueueAsync(WorkCategory.Outbox, new MessageFailure {
            MessageId = work.MessageId,
            CompletedStatus = work.Status,
            Error = ex.Message,
            Reason = MessageFailureReason.Unknown
          }, stoppingToken);
        }
      } finally {
        // One outbox row has stopped occupying this instance. Recorded in `finally` on the loop's
        // enclosing try — the only point that runs exactly once per row. This worker reaches its end
        // state through several distinct branches (published, deferred, failed, promoted to DLQ),
        // and RemoveInFlight already shows the cost of hooking those individually: it fires on four
        // of them and misses the success path entirely.
        _completionMeter?.Record();
      }
      _maybeFireIdle();
    }
  }

  // ============================================================
  // Bulk path
  // ============================================================

  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "The bulk loop coalesces a batch, checks readiness once, builds a context per item, and then maps one bulk outcome back onto every item, including promoting each to the dead-letter queue when the batch failed. The per-item passes are what make a single call attributable.")]
  private async Task _bulkLoopAsync(CancellationToken stoppingToken) {
    var maxBatchSize = _options.MaxBulkPublishBatchSize;
    await foreach (var firstWork in _workChannelWriter.Reader.ReadAllAsync(stoppingToken)) {
      var batch = new List<OutboxWork>(maxBatchSize) { firstWork };
      while (batch.Count < maxBatchSize && _workChannelWriter.Reader.TryRead(out var more)) {
        batch.Add(more);
      }

      try {
        if (!await _publishStrategy.IsReadyAsync(stoppingToken)) {
          await _holdForTransportAsync(batch, stoppingToken);
          continue;
        }
        foreach (var w in batch) {
          _holdRenewedAt.Remove(w.MessageId);
        }

        // Phase H step 9 slice 5: bulk lease. One LeaseHandle for the whole batch keyed off the
        // first message; deadline = now + LeaseSeconds - GraceSeconds. The whole batch shares a
        // CT, so a hung PublishBatchAsync gets abandoned and ALL items in the batch route to the
        // failure channel via the existing catch. Per-row deadlines on the bulk path are out of
        // scope (see Phase H step 9 § "Out of scope").
        var leaseDeadline = _timeProvider.GetUtcNow()
          + TimeSpan.FromSeconds(Math.Max(1, _leaseRenewalOptions.LeaseSeconds - _leaseHandleOptions.LeaseGraceSeconds));
        using var lease = new LeaseHandle(
          workId: firstWork.MessageId,
          category: WorkCategory.Outbox,
          deadline: leaseDeadline,
          maxRenewals: _leaseHandleOptions.MaxRenewalsPerWork,
          timeProvider: _timeProvider,
          linkedTokens: [stoppingToken]);
        _leaseRegistry?.Register(lease);

        await LeaseDispatchExecutor.RunWithLeaseAsync(lease, async leaseCt => {
          // Per-item scope + Pre lifecycle prep BEFORE bulk publish. Every scope opened is released (its tracking
          // ended, then the scope disposed) exactly once, in order: by its post-outbox pass, or, for the items a
          // throw left before theirs, by the finally below (#2228).
          var opened = new List<(OutboxWork Work, AsyncServiceScope Scope)>(batch.Count);
          var released = 0;
          try {
            var contexts = new List<BulkBatchContext>(batch.Count);
            foreach (var w in batch) {
              var scope = _scopeFactory.CreateAsyncScope();
              opened.Add((w, scope));
              await SecurityContextHelper.EstablishFullContextAsync(w.Envelope, scope.ServiceProvider, leaseCt);
              var receptorInvoker = scope.ServiceProvider.GetService<IReceptorInvoker>();
              var traceContext = _extractTraceContext(w);
              var enableLifecycleSpans = _tracingOptions.CurrentValue.IsEnabled(TraceComponents.Lifecycle);
              var (tracking, typedEnvelope) = await _invokePreOutboxLifecycleAsync(
                w, scope, receptorInvoker, traceContext, enableLifecycleSpans, leaseCt);
              contexts.Add(new BulkBatchContext(w, scope, tracking, typedEnvelope, traceContext, enableLifecycleSpans));
            }

            var results = await _publishStrategy.PublishBatchAsync(batch, leaseCt);

            // Per-item Post lifecycle + result routing
            foreach (var ctx in contexts) {
              var r = results.FirstOrDefault(x => x.MessageId == ctx.Work.MessageId)
                ?? new MessagePublishResult {
                  MessageId = ctx.Work.MessageId,
                  Success = false,
                  CompletedStatus = ctx.Work.Status,
                  Error = "No result returned from batch publish",
                  Reason = MessageFailureReason.Unknown
                };
              try {
                await _invokePostOutboxLifecycleAsync(
                  ctx.Work, ctx.Scope, ctx.Tracking, ctx.TypedEnvelope, ctx.TraceContext, ctx.EnableLifecycleSpans, leaseCt);
                await _routeResultAsync(ctx.Work, r, leaseCt);
              } finally {
                released++;
                await _releaseBulkItemAsync(ctx.Work, ctx.Scope);
              }
            }
          } finally {
            for (var i = released; i < opened.Count; i++) {
              await _releaseBulkItemAsync(opened[i].Work, opened[i].Scope);
            }
          }
        });
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        throw;
      } catch (Exception ex) {
        LogPublishFailed(_logger, batch[0].MessageId, ex);
        var bulkErrorText = ex.ToString();
        foreach (var w in batch) {
          _workChannelWriter.RemoveInFlight(w.MessageId);
          // Slice 3b: bulk catches affect every row in the batch — promote each one
          // independently against its own attempts count.
          if (await _tryPromoteToDlqAsync(w, bulkErrorText, stoppingToken, ex)) {
            continue;
          }
          await _failureChannel.EnqueueAsync(WorkCategory.Outbox, new MessageFailure {
            MessageId = w.MessageId,
            CompletedStatus = w.Status,
            Error = ex.Message,
            Reason = MessageFailureReason.Unknown
          }, stoppingToken);
        }
      } finally {
        // A whole batch has stopped occupying this instance, so record its SIZE, not one. Recording
        // a single completion per bulk iteration would under-report drain by the batch factor,
        // shrink the budget, and throttle exactly the high-throughput services bulk mode exists to
        // serve — a bug that would look like a performance regression, not an accounting error.
        _completionMeter?.Record(batch.Count);
      }
      _maybeFireIdle();
    }
  }

  private readonly record struct BulkBatchContext(
    OutboxWork Work,
    AsyncServiceScope Scope,
    ILifecycleTracking? Tracking,
    IMessageEnvelope? TypedEnvelope,
    ActivityContext TraceContext,
    bool EnableLifecycleSpans);

  // ============================================================
  // Common: route results, transport-not-ready
  // ============================================================

  private async Task _routeResultAsync(OutboxWork work, MessagePublishResult result, CancellationToken ct) {
    // Killswitch: drop the batch silently when disabled (defense-in-depth — ExecuteAsync gate
    // also short-circuits, but the inner loop may still drain a few items if Enabled flips
    // mid-run via IOptionsMonitor in a future revision).
    if (!_options.Enabled) {
      return;
    }
    if (result.Success) {
      await _outboxCompletionChannel.EnqueueAsync(work.MessageId, ct);
      OnOutboxMessagePublished?.Invoke(new OutboxMessagePublishedEvent {
        MessageId = work.MessageId,
        Destination = work.Destination
      });
    } else {
      _workChannelWriter.RemoveInFlight(work.MessageId);
      // Slice 3b: promote to DLQ first when attempts reached the cap; fall back to
      // failure-channel routing otherwise.
      if (await _tryPromoteToDlqAsync(work, result.ErrorText, ct)) {
        return;
      }
      await _failureChannel.EnqueueAsync(WorkCategory.Outbox, result.ToFailure(work.MessageId), ct);
    }
  }

  /// <summary>
  /// Slice 3b of release/v0.645.0-alpha.1 — atomically promotes a failed outbox row
  /// into wh_dead_letters when <see cref="OutboxPublishWorkerOptions.MaxOutboxAttempts"/>
  /// is configured AND the row's attempts reached the cap AND the DLQ surface
  /// (<see cref="IDeadLetterStore"/>, <see cref="IGenerationProvider"/>,
  /// <see cref="IServiceInstanceProvider"/>) is fully wired. Returns true on a
  /// successful promotion; the caller MUST skip the normal failure-channel enqueue
  /// because move_to_dead_letters has DELETEd the source row.
  ///
  /// <para>Returns false when the gate doesn't fire (cap not configured, below cap,
  /// missing wiring) OR when MoveAsync throws (transient DB issue). On throw, the
  /// caller falls through to the failure-channel path; the next claim will retry
  /// the move via OutboxDrainWorker's pre-publish gate.</para>
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxPublishWorkerDlqPromotionTests.cs:SingularPublish_AttemptsAtCap_LogsTheDeadLetterRecordAtErrorWithTypeAndErrorAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxPublishWorkerDlqPromotionTests.cs:SingularPublish_ThrowsAtCap_RecordCarriesTheExceptionAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxPublishWorkerDlqPromotionTests.cs:SingularPublish_ConfiguredWarning_LogsTheDeadLetterRecordAtWarningAsync</tests>
  private async Task<bool> _tryPromoteToDlqAsync(OutboxWork work, string errorText, CancellationToken ct, Exception? exception = null) {
    if (!_deadLetterStore.IsConfigured
        || _instanceProvider is null
        || _options.MaxOutboxAttempts is not int maxAttempts
        || work.Attempts < maxAttempts) {
      return false;
    }
    try {
      await _deadLetterStore.MoveAsync(
        deadLetterId: (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(),
        sourceTable: DeadLetterSourceTable.OUTBOX,
        sourceId: work.MessageId,
        failureReason: MessageFailureReason.MaxAttemptsExceeded,
        errorText: errorText,
        instanceId: _instanceProvider.InstanceId,
        generation: _generationProvider.GetGeneration(),
        ct: ct).ConfigureAwait(false);
      // The record carries the publish's exception when one was thrown, so its message stands in for the stored text,
      // which repeats the whole exception (#1901).
      DeadLetterLog.MessageDeadLettered(_logger, _deadLetterLevel, exception, work.MessageId, work.MessageType,
        nameof(MessageFailureReason.MaxAttemptsExceeded), exception?.Message ?? errorText);
      _dlqMetrics?.Added.Add(1,
        new KeyValuePair<string, object?>("source_table", DeadLetterSourceTable.OUTBOX),
        new KeyValuePair<string, object?>("reason", "MaxAttemptsExceeded"));
      _dlqMetrics?.RecordArrival(DeadLetterSourceTable.OUTBOX,
        (int)MessageFailureReason.MaxAttemptsExceeded, errorText);
      return true;
    } catch (Exception ex) {
      // Transient DB failure during MoveAsync — fall through to failure channel so
      // the row's attempts column bumps and the next claim cycle retries the move.
      LogOutboxDlqMoveFailed(_logger, work.MessageId, ex);
      return false;
    }
  }

  /// <summary>
  /// Holds rows while the transport reports not ready (#1606): nothing is published and no failure is
  /// reported, so no attempt is charged. The rows go back on the work channel, and their leases are renewed
  /// directly through the work coordinator, as <see cref="OutboxDrainWorker"/> does (#1558): the lease renewal
  /// channel drops any id with no registered lease handle, which a held row never has, so its lease would
  /// lapse and its re-claim would charge an attempt.
  /// </summary>
  /// <remarks>
  /// A row is renewed when first held and again once half of
  /// <see cref="LeaseRenewalWorkerOptions.LeaseSeconds"/> has passed, not on every pass, so a hold that re-reads
  /// its rows every <see cref="OutboxPublishWorkerOptions.TransportNotReadyRetryDelayMilliseconds"/> does not
  /// make a database round trip each time.
  /// </remarks>
  private async Task _holdForTransportAsync(List<OutboxWork> held, CancellationToken ct) {
    var now = _timeProvider.GetUtcNow();
    var renewEvery = TimeSpan.FromSeconds(_leaseRenewalOptions.LeaseSeconds) / 2;
    var due = held
      .Select(work => work.MessageId)
      .Where(id => !_holdRenewedAt.TryGetValue(id, out var renewedAt) || now - renewedAt >= renewEvery)
      .ToList();
    var notHeld = due.Count > 0 ? await _tryRenewHeldLeasesAsync(due, ct) : null;
    if (notHeld is not null) {
      foreach (var id in due) {
        _holdRenewedAt[id] = now;
      }
      _stopHolding(notHeld);
    }
    foreach (var work in held.Where(work => notHeld?.Contains(work.MessageId) != true)) {
      _workChannelWriter.TryWrite(work);
    }
    var delayMs = _options.TransportNotReadyRetryDelayMilliseconds;
    if (delayMs > 0) {
      try {
        await Task.Delay(delayMs, ct);
      } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        throw;
      }
    }
  }

  /// <summary>
  /// Renews the leases of held rows as this instance and returns the rows it no longer holds (#1852). A failure is
  /// logged and reported as null, so the rows stay held and the next pass renews them: a failed renewal must not
  /// become a failed publish, which would charge an attempt.
  /// </summary>
  private async Task<IReadOnlyList<Guid>?> _tryRenewHeldLeasesAsync(List<Guid> ids, CancellationToken ct) {
    try {
      using var scope = _scopeFactory.CreateScope();
      var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      var notHeld = await coordinator.RenewHeldLeasesAsync(
        WorkCategory.Outbox, _instanceProvider.InstanceId, ids, _leaseRenewalOptions.LeaseSeconds, ct);
      LogHeldLeasesRenewed(_logger, ids.Count - notHeld.Count, _leaseRenewalOptions.LeaseSeconds);
      return notHeld;
    } catch (Exception ex) when (!ct.IsCancellationRequested) {
      LogHeldLeaseRenewalFailed(_logger, ids.Count, ex);
      return null;
    }
  }

  /// <summary>
  /// Stops holding the held rows a renewal did not cover (#1852): another instance claimed them after this one's
  /// lease lapsed, or they completed. They are not re-buffered, so this instance does not publish them.
  /// </summary>
  private void _stopHolding(IReadOnlyList<Guid> notHeld) {
    foreach (var id in notHeld) {
      _holdRenewedAt.Remove(id);
      _workChannelWriter.RemoveInFlight(id);
      LogHeldRowNoLongerHeld(_logger, id);
    }
  }

  // ============================================================
  // Lifecycle helpers (ported from legacy WorkCoordinatorPublisherWorker
  // _invokePreOutboxLifecycleAsync / _invokePostOutboxLifecycleAsync)
  // ============================================================

  private static ActivityContext _extractTraceContext(OutboxWork work) {
    var latestHop = work.Envelope.Hops?.LastOrDefault();
    ActivityContext traceContext = default;
    if (latestHop?.TraceParent is not null &&
        ActivityContext.TryParse(latestHop.TraceParent, null, out var parsed)) {
      traceContext = parsed;
    }
    return traceContext;
  }

  /// <summary>
  /// Ends the outbox lifecycle tracking the pre-outbox stages began for <paramref name="work"/>; a no-op when none was
  /// begun. Called on every outcome, never only on success, so a stage or publish that throws does not leave the
  /// entry (envelope and payload included) in the coordinator until the stale sweep (#2228).
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxPublishWorkerTrackingEndsTests.cs</tests>
  private static void _endOutboxTracking(AsyncServiceScope scope, OutboxWork work) =>
    scope.ServiceProvider.GetService<ILifecycleCoordinator>()?.AbandonTracking(LifecycleTrackingPath.Outbox, work.MessageId);

  /// <summary>Ends one bulk item's tracking, then disposes its scope (the tracking is ended through the scope).</summary>
  private static async ValueTask _releaseBulkItemAsync(OutboxWork work, AsyncServiceScope scope) {
    _endOutboxTracking(scope, work);
    await scope.DisposeAsync();
  }

  private async Task<(ILifecycleTracking? Tracking, IMessageEnvelope? TypedEnvelope)> _invokePreOutboxLifecycleAsync(
      OutboxWork work,
      AsyncServiceScope scope,
      IReceptorInvoker? receptorInvoker,
      ActivityContext traceContext,
      bool enableLifecycleSpans,
      CancellationToken stoppingToken) {
    if (receptorInvoker is null) {
      return (null, null);
    }
    // Skip PreOutbox lifecycle for event-store-only messages (null destination).
    if (string.IsNullOrEmpty(work.Destination)) {
      return (null, null);
    }

    var message = _lifecycleMessageDeserializer.DeserializeFromJsonElement(work.Envelope.Payload, work.MessageType);
    MessageParseDiagnostics.Record(work.MessageId, MessageParseSource.LifecycleStage, MessageParseKind.Payload);
    var typedEnvelope = work.Envelope.ReconstructWithPayload(message);
    var coordinator = scope.ServiceProvider.GetService<ILifecycleCoordinator>();

    if (coordinator is not null) {
      var tracking = coordinator.BeginTracking(
        LifecycleTrackingPath.Outbox, work.MessageId, typedEnvelope, LifecycleStage.PreOutboxDetached, MessageSource.Outbox);
      using (enableLifecycleSpans ? WhizbangActivitySource.Tracing.StartActivity(LIFECYCLE_PRE_OUTBOX_ASYNC, ActivityKind.Internal, parentContext: traceContext) : null) {
        await tracking.AdvanceToAsync(LifecycleStage.PreOutboxDetached, scope.ServiceProvider, stoppingToken);
      }
      using (enableLifecycleSpans ? WhizbangActivitySource.Tracing.StartActivity(LIFECYCLE_PRE_OUTBOX_INLINE, ActivityKind.Internal, parentContext: traceContext) : null) {
        await tracking.AdvanceToAsync(LifecycleStage.PreOutboxInline, scope.ServiceProvider, stoppingToken);
      }
      return (tracking, typedEnvelope);
    }

    var lifecycleTracing = new LifecycleTracingOptions(enableLifecycleSpans, traceContext);
    await _invokeLifecycleDirectAsync(receptorInvoker, typedEnvelope, LifecycleStage.PreOutboxDetached, work.Attempts, LIFECYCLE_PRE_OUTBOX_ASYNC, lifecycleTracing, stoppingToken);
    await _invokeLifecycleDirectAsync(receptorInvoker, typedEnvelope, LifecycleStage.PreOutboxInline, work.Attempts, LIFECYCLE_PRE_OUTBOX_INLINE, lifecycleTracing, stoppingToken);
    return (null, typedEnvelope);
  }

  private static async Task _invokePostOutboxLifecycleAsync(
      OutboxWork work,
      AsyncServiceScope scope,
      ILifecycleTracking? tracking,
      IMessageEnvelope? typedEnvelope,
      ActivityContext traceContext,
      bool enableLifecycleSpans,
      CancellationToken stoppingToken) {
    if (string.IsNullOrEmpty(work.Destination)) {
      return;
    }

    var coordinator = scope.ServiceProvider.GetService<ILifecycleCoordinator>();

    if (tracking is not null && coordinator is not null) {
      using (enableLifecycleSpans ? WhizbangActivitySource.Tracing.StartActivity(LIFECYCLE_POST_OUTBOX_ASYNC, ActivityKind.Internal, parentContext: traceContext) : null) {
        await tracking.AdvanceToAsync(LifecycleStage.PostOutboxDetached, scope.ServiceProvider, stoppingToken);
      }
      using (enableLifecycleSpans ? WhizbangActivitySource.Tracing.StartActivity(LIFECYCLE_POST_OUTBOX_INLINE, ActivityKind.Internal, parentContext: traceContext) : null) {
        await tracking.AdvanceToAsync(LifecycleStage.PostOutboxInline, scope.ServiceProvider, stoppingToken);
      }
      using (enableLifecycleSpans ? WhizbangActivitySource.Tracing.StartActivity("Lifecycle PostLifecycleDetached", ActivityKind.Internal, parentContext: traceContext) : null) {
        await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleDetached, scope.ServiceProvider, stoppingToken);
      }
      using (enableLifecycleSpans ? WhizbangActivitySource.Tracing.StartActivity("Lifecycle PostLifecycleInline", ActivityKind.Internal, parentContext: traceContext) : null) {
        await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleInline, scope.ServiceProvider, stoppingToken);
      }
      return;
    }

    if (typedEnvelope is null) {
      return;
    }
    var receptorInvoker = scope.ServiceProvider.GetService<IReceptorInvoker>();
    if (receptorInvoker is null) {
      return;
    }
    var tracingOptions = new LifecycleTracingOptions(enableLifecycleSpans, traceContext);
    await _invokeLifecycleDirectAsync(receptorInvoker, typedEnvelope, LifecycleStage.PostOutboxDetached, work.Attempts, LIFECYCLE_POST_OUTBOX_ASYNC, tracingOptions, stoppingToken);
    await _invokeLifecycleDirectAsync(receptorInvoker, typedEnvelope, LifecycleStage.PostOutboxInline, work.Attempts, LIFECYCLE_POST_OUTBOX_INLINE, tracingOptions, stoppingToken);
  }

  private readonly record struct LifecycleTracingOptions(bool EnableLifecycleSpans, ActivityContext TraceContext);

  private static async Task _invokeLifecycleDirectAsync(
      IReceptorInvoker receptorInvoker,
      IMessageEnvelope typedEnvelope,
      LifecycleStage stage,
      int attempts,
      string activityName,
      LifecycleTracingOptions tracingOptions,
      CancellationToken stoppingToken) {
    using (tracingOptions.EnableLifecycleSpans ? WhizbangActivitySource.Tracing.StartActivity(activityName, ActivityKind.Internal, parentContext: tracingOptions.TraceContext) : null) {
      var ctx = new LifecycleExecutionContext {
        CurrentStage = stage,
        MessageSource = MessageSource.Outbox,
        AttemptNumber = attempts
      };
      await receptorInvoker.InvokeAsync(typedEnvelope, stage, ctx, stoppingToken);
    }
  }

  // ============================================================
  // Logging
  // ============================================================

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "OutboxPublishWorker started: bulk={SupportsBulk}, maxBulkBatchSize={MaxBulkBatchSize}")]
  static partial void LogStarted(ILogger logger, bool supportsBulk, int maxBulkBatchSize);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "OutboxPublishWorker stopped")]
  static partial void LogStopped(ILogger logger);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "OutboxPublishWorker disabled via options — publish loop skipped")]
  static partial void LogDisabled(ILogger logger);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "OutboxPublishWorker publish failed for message {MessageId}; routing to failure channel")]
  static partial void LogPublishFailed(ILogger logger, Guid messageId, Exception ex);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "OutboxPublishWorker has no IMessagePublishStrategy registered — publish loop skipped (host did not register a transport)")]
  static partial void LogNoTransportRegistered(ILogger logger);

  // EventId 6 (a dead letter, at Warning) is retired: every dead letter is the DeadLetterLog record (#1901).

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "OutboxPublishWorker IDeadLetterStore.MoveAsync failed for {MessageId} — falling through to failure channel")]
  static partial void LogOutboxDlqMoveFailed(ILogger logger, Guid messageId, Exception ex);

  [LoggerMessage(EventId = 8, Level = LogLevel.Information,
    Message = "OutboxPublishWorker: transport not ready; holding {Rows} row(s) and renewed their leases by {LeaseSeconds}s without publishing")]
  static partial void LogHeldLeasesRenewed(ILogger logger, int rows, int leaseSeconds);

  [LoggerMessage(EventId = 10, Level = LogLevel.Warning,
    Message = "OutboxPublishWorker: held outbox message {MessageId} is no longer held by this instance: its lease was not renewed "
            + "because another instance has claimed it since this instance's lease lapsed, or it has completed. It is not published here")]
  static partial void LogHeldRowNoLongerHeld(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
    Message = "OutboxPublishWorker: transport not ready; renewing the leases of {Rows} held row(s) failed, retrying on the next pass")]
  static partial void LogHeldLeaseRenewalFailed(ILogger logger, int rows, Exception exception);

  /// <summary>
  /// Asks the discard policy whether an outbox row should be short-circuited before
  /// publish — defends-in-depth against publishing events with no known consumer
  /// anywhere when a future <c>IEventCatalog</c> seam provides that knowledge.
  /// </summary>
  /// <remarks>
  /// Today this is a no-op: <see cref="MessageDiscardPolicy.EvaluateOutbox"/> always
  /// returns <c>ShouldDiscard = false</c> so a misconfiguration can never silently
  /// suppress a publish. The seam exists so a populated catalog can opt-in later
  /// without changing the worker. Mirrors <c>ShouldSkipInbox</c>.
  /// </remarks>
  internal static bool ShouldSkipOutboxPublish(
      IMessageDiscardPolicy? discardPolicy,
      string messageType,
      Guid messageId) {
    if (discardPolicy is null || string.IsNullOrEmpty(messageType)) {
      return false;
    }
    var decision = discardPolicy.EvaluateOutbox(messageType);
    if (!decision.ShouldDiscard) {
      return false;
    }
    discardPolicy.RecordDiscard(
      gate: MessageDiscardGate.Outbox,
      decision: decision,
      payloadClrType: messageType,
      // For the log record of the skip; the policy keeps a message id off the counter (#3544).
      additionalTags: new Dictionary<string, object?> { [MessageDiscardPolicy.MESSAGE_ID_TAG] = messageId });
    return true;
  }
}

/// <summary>Configuration for <see cref="OutboxPublishWorker"/>.</summary>
/// <docs>fundamentals/work-coordinator/configuration-reference</docs>
public sealed class OutboxPublishWorkerOptions {
  /// <summary>
  /// Killswitch.
  /// <para>
  /// <strong>Default <c>false</c></strong> as of Phase H step 4b — the per-stream-id
  /// <see cref="OutboxDrainWorker"/> is now the active outbox publish path. This worker stays
  /// registered for one release as a rollback escape hatch; ops can flip both this and
  /// <see cref="OutboxDrainWorkerOptions.Enabled"/> to revert to the legacy full-body path.
  /// </para>
  /// <para>
  /// Setting both <see cref="OutboxPublishWorkerOptions.Enabled"/> and
  /// <see cref="OutboxDrainWorkerOptions.Enabled"/> to <c>true</c> simultaneously will publish
  /// every outbox row twice — exactly the multi-fire bug the new architecture eliminates. Pick one.
  /// </para>
  /// </summary>
  public bool Enabled { get; set; }

  /// <summary>Maximum batch size per bulk-publish call. Default 100.</summary>
  public int MaxBulkPublishBatchSize { get; set; } = 100;

  /// <summary>
  /// When the transport reports not-ready, the worker re-buffers the message and waits
  /// this long before retrying so it doesn't busy-loop. Default 100 ms; 0 disables (busy-loop).
  /// </summary>
  public int TransportNotReadyRetryDelayMilliseconds { get; set; } = 100;

  /// <summary>
  /// Dead-letter threshold for wh_outbox rows on the OutboxPublishWorker path. Slice 3b
  /// of release/v0.645.0-alpha.1 — mirrors
  /// <see cref="OutboxDrainWorkerOptions.MaxOutboxAttempts"/> so ops who haven't migrated
  /// off the legacy publisher (or who flip both for a rollback window) still get DLQ
  /// promotion. Without this knob, failed outbox rows retried forever — a production
  /// stuck-row pattern. Set to <c>null</c> explicitly to restore the pre-Slice-3b
  /// "retry forever" behavior.
  /// </summary>
  /// <docs>operations/dead-letter-queue/recovery#outbox-perspective-reentry</docs>
  public int? MaxOutboxAttempts { get; set; } = 10;
}
