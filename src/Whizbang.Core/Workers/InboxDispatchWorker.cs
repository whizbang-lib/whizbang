// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Security.Attributes;

namespace Whizbang.Core.Workers;

/// <summary>
/// Drains orphan inbox work from <see cref="IInboxChannelWriter"/>, fires the inbox lifecycle
/// stages (Pre/Post Inbox Detached/Inline + PostAllPerspectives/PostLifecycle for events with no
/// registered perspectives), and packages each item as a <see cref="HandlerCommitRequest"/>
/// routed to <see cref="IInboxHandlerCommitChannel"/> (which the <see cref="InboxHandlerWorker"/>
/// commits via <c>commit_handler_batch</c>).
/// </summary>
/// <remarks>
/// <para>
/// This worker handles ORPHAN inbox messages — rows whose lease expired or whose original
/// processing was interrupted. Live receive-from-transport flow stays in
/// <c>TransportConsumerWorker</c> (which invokes the receptor and stores the inbox row in the
/// same scope). When a row is later picked up by <see cref="ClaimWorker"/> and routed onto
/// <see cref="IInboxChannelWriter"/>, it lands here for re-completion.
/// </para>
/// <para>
/// MaxInboxAttempts purge: when configured, work whose <c>Attempts</c> meets or exceeds the
/// threshold is dead-lettered with a terminal completion (status |= Published) instead of
/// being re-tried.
/// </para>
/// <para>
/// Detached lifecycle bodies (Pre/Post/PostAllPerspectives/PostLifecycle Detached) are
/// scheduled on the ThreadPool via <c>Task.Run</c>. An earlier version routed PostInbox
/// detached through <see cref="BackgroundStageDispatch.StartLongRunning"/> to avoid pool
/// starvation during CI runs, but that path spawned a dedicated OS thread per inbox
/// message and dominated dispatch cost on busy production services. Fix pool contention
/// at the host via <see cref="System.Threading.ThreadPool.SetMinThreads"/> when it
/// recurs, not by trading pool work for unbounded thread creation.
/// </para>
/// <para>
/// Detached bodies do NOT re-establish security context. The outer dispatch scope's
/// <see cref="SecurityContextHelper.EstablishFullContextAsync"/> call sets static
/// AsyncLocal accessors that flow into Task.Run continuations via ExecutionContext.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/inbox-dispatch</docs>
public sealed partial class InboxDispatchWorker : BackgroundService, IInlineRunBudget {
  /// <summary>
  /// The detached lifecycle stages this worker started and that are still running. Its stop waits for them, so they finish,
  /// and report a failure, while the services they resolve are still alive (#1721).
  /// </summary>
  internal DetachedLifecycleWork DetachedWork { get; } = new();

  private readonly IServiceScopeFactory _scopeFactory;
  private readonly IServiceInstanceProvider _instanceProvider;
  private readonly IInboxChannelWriter _inboxChannelWriter;
  private readonly Whizbang.Core.Messaging.StreamIntegrityOptions _integrityOptions;
  private readonly WorkCompletionMeter? _completionMeter;
  private readonly IInboxHandlerCommitChannel _handlerCommitChannel;
  private readonly Whizbang.Core.Observability.CompositeMetrics? _compositeMetrics;
  // #3246: this service's own id once the store named it; a service's id never changes, so a known one is kept.
  private System.Runtime.CompilerServices.StrongBox<Guid>? _knownLocalServiceId;
  private readonly IFailureChannel _failureChannel;
  private readonly InboxDispatchWorkerOptions _options;
  private readonly WorkCoordinatorOptions _coordinatorOptions;
  private readonly LeaseHandleOptions _leaseHandleOptions;
  private readonly LeaseRenewalWorkerOptions _leaseRenewalOptions;
  private readonly LeaseRegistry? _leaseRegistry;
  private readonly TimeProvider _timeProvider;
  private readonly ILogger<InboxDispatchWorker> _logger;
  private readonly ILifecycleMessageDeserializer _lifecycleMessageDeserializer;
  private readonly IReceptorRegistryQuery _receptorRegistry;
  private readonly IReceptorRegistry _runtimeReceptorRegistry;
  private readonly InboxDeserializeCache? _deserializeCache;
  private readonly IMessageDiscardPolicy _discardPolicy;
  // v0.502 slice C.4 — optional DLQ persistence. When wired, the dead-letter branch
  // moves the row into wh_dead_letters via the atomic SQL function instead of just
  // marking it Published. Optional so existing callers (and the legacy fakes used by
  // many tests) continue to compile + run unchanged.
  private readonly IDeadLetterStore _deadLetterStore;
  private readonly LogLevel _deadLetterLevel;
  private readonly IGenerationProvider _generationProvider;
  private readonly Whizbang.Core.Observability.DeadLetterMetrics? _dlqMetrics;
  // v0.660 slice 8 — per-message-type dispatch duration histogram.
  private readonly Whizbang.Core.Observability.InboxMetrics? _inboxMetrics;
  // v0.660 slice 3 — gate-derived clamp on internal dispatch fan-out. Optional so
  // existing test fixtures that don't wire a gate continue to compile + behave
  // as they did pre-slice-3.
  private readonly Whizbang.Core.Messaging.WorkCoordinatorGate? _gate;

  // #3007: the dispatch's slots, shared by fresh and re-taken work; every call is made under _dispatchLock. A consumer that
  // finds nothing it may take counts itself in _dispatchWaiters and waits on _dispatchWake, which is released once per
  // waiter woken, so the semaphore never counts more than the consumers waiting.
  private readonly FairShareDispatchQueue<InboxWork> _dispatchQueue;
  private readonly Lock _dispatchLock = new();
  private readonly SemaphoreSlim _dispatchWake = new(0);
  private int _dispatchWaiters;

  /// <summary>Constructor.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Worker has many cooperating DI-injected dependencies by design; bundling them into a container type would add indirection without reducing coupling.")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0290:Use primary constructor", Justification = "Explicit constructor required because dotnet format's IDE0290 rewrite collided with the leading [SuppressMessage] attribute + multi-paragraph XML doc, producing CS1587. Keeping explicit form.")]
  public InboxDispatchWorker(
    IServiceScopeFactory scopeFactory,
    IServiceInstanceProvider instanceProvider,
    IInboxChannelWriter inboxChannelWriter,
    IInboxHandlerCommitChannel handlerCommitChannel,
    IFailureChannel failureChannel,
    IOptions<InboxDispatchWorkerOptions> options,
    IOptions<WorkCoordinatorOptions> coordinatorOptions,
    ILogger<InboxDispatchWorker> logger,
    IOptions<Whizbang.Core.Messaging.StreamIntegrityOptions> integrityOptions,
    ILifecycleMessageDeserializer lifecycleMessageDeserializer,
    IOptions<LeaseHandleOptions> leaseHandleOptions,
    IOptions<LeaseRenewalWorkerOptions> leaseRenewalOptions,
    IReceptorRegistryQuery receptorRegistry,
    IMessageDiscardPolicy discardPolicy,
    IReceptorRegistry runtimeReceptorRegistry,
    IDeadLetterStore deadLetterStore,
    IGenerationProvider generationProvider,
    IOptions<ClaimWorkerOptions> claimOptions,
    LeaseRegistry? leaseRegistry = null,
    TimeProvider? timeProvider = null,
    InboxDeserializeCache? deserializeCache = null,
    Whizbang.Core.Observability.DeadLetterMetrics? dlqMetrics = null,
    Whizbang.Core.Observability.InboxMetrics? inboxMetrics = null,
    Whizbang.Core.Messaging.WorkCoordinatorGate? gate = null,
    WorkCompletionMeter? completionMeter = null,
    Whizbang.Core.Observability.CompositeMetrics? compositeMetrics = null,
    DeadLetterLoggingOptions? deadLetterLogging = null) {
    _deadLetterLevel = DeadLetterLog.LevelFrom(deadLetterLogging);
    _integrityOptions = ArgumentGuard.NotNull(integrityOptions).Value;
    ArgumentNullException.ThrowIfNull(scopeFactory);
    _scopeFactory = scopeFactory;
    ArgumentNullException.ThrowIfNull(instanceProvider);
    _instanceProvider = instanceProvider;
    ArgumentNullException.ThrowIfNull(inboxChannelWriter);
    _inboxChannelWriter = inboxChannelWriter;
    _completionMeter = completionMeter;
    _compositeMetrics = compositeMetrics;
    ArgumentNullException.ThrowIfNull(handlerCommitChannel);
    _handlerCommitChannel = handlerCommitChannel;
    ArgumentNullException.ThrowIfNull(failureChannel);
    _failureChannel = failureChannel;
    _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    _coordinatorOptions = coordinatorOptions?.Value ?? throw new ArgumentNullException(nameof(coordinatorOptions));
    _leaseHandleOptions = leaseHandleOptions.Value;
    _leaseRenewalOptions = leaseRenewalOptions.Value;
    _leaseRegistry = leaseRegistry;
    _timeProvider = timeProvider ?? TimeProvider.System;
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
    _lifecycleMessageDeserializer = lifecycleMessageDeserializer;
    _receptorRegistry = receptorRegistry;
    _deserializeCache = deserializeCache;
    _discardPolicy = discardPolicy;
    _runtimeReceptorRegistry = runtimeReceptorRegistry;
    _deadLetterStore = deadLetterStore;
    _generationProvider = generationProvider;
    _dlqMetrics = dlqMetrics;
    _inboxMetrics = inboxMetrics;
    _gate = gate;
    // #3007: a row is re-taken work when its claim charged a second attempt or later: its lease lapsed, or an attempt failed.
    // A row with no stream shares the empty stream's order, as it shared one queue before.
    _dispatchQueue = new FairShareDispatchQueue<InboxWork>(
      ClampPartitionCount(_options.MaxConcurrentDispatch, _gate?.MaxConcurrent),
      ArgumentGuard.NotNull(claimOptions).Value.MinimumWorkShare,
      work => work.StreamId.GetValueOrDefault(),
      work => work.Attempts > 1);
  }

  /// <summary>The dispatch consumers reserved for fresh work, and guaranteed to re-taken work while both have work (#3007).</summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerParallelismTests.cs:TheReservedConsumers_FollowTheConfiguredMinimumWorkShareAsync</tests>
  internal int ReservedDispatchSlots => _dispatchQueue.Reserved;

  /// <summary>
  /// Clamp the configured internal-dispatch fan-out against the gate's
  /// concurrency cap. Every dispatched message routes through a gated
  /// <c>IWorkCoordinator</c> call upstream, so configuring more dispatch
  /// consumers than the gate has slots just means consumers idle in the
  /// gate's queue — wasted ThreadPool fan-out with no throughput gain.
  /// </summary>
  /// <remarks>
  /// Pure helper extracted as the unit-testable boundary for slice 3 of
  /// plans/throughput-optimization.md. Preserves the pre-slice-3 floor-at-1
  /// invariant. A <paramref name="gateMaxConcurrent"/> of <c>0</c> (the
  /// documented "disabled gate" state) or <c>null</c> means "no upstream cap"
  /// and the configured value passes through (subject to the floor).
  /// </remarks>
  /// <summary>The dispatch fan-out as <see cref="ClampPartitionCount"/> caps it, with its inputs, for the startup settings report.</summary>
  internal static Whizbang.Core.Configuration.DerivedSetting<int> DerivePartitionCount(int configured, int gateMaxConcurrent) =>
    Whizbang.Core.Configuration.DerivedSetting.Of(
      "Whizbang:Workers:InboxDispatch:MaxConcurrentDispatch",
      ClampPartitionCount(configured, gateMaxConcurrent),
      "at least 1, at most the gate's permits",
      Whizbang.Core.Configuration.SettingInput.Of("MaxConcurrentDispatch", configured),
      Whizbang.Core.Configuration.SettingInput.Of("GateMaxConcurrent", gateMaxConcurrent));

  internal static int ClampPartitionCount(int configured, int? gateMaxConcurrent) {
    var floored = Math.Max(1, configured);
    if (gateMaxConcurrent is null or <= 0) {
      return floored;
    }
    return Math.Min(floored, gateMaxConcurrent.Value);
  }

  /// <inheritdoc />
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Worker ExecuteAsync orchestrates the full inbox dispatch lifecycle (claim, deserialize, dispatch, lifecycle stages, commit, retry); splitting would obscure the loop's invariants around lease ownership and cancellation propagation.")]
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    LogStarted(_logger, _options.MaxInboxAttempts ?? -1);

    if (!_options.Enabled) {
      LogDisabled(_logger);
      try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { /* stopping is the normal way out of this wait */ }
      LogStopped(_logger);
      return;
    }

    // Slice 14: N consumers dispatch in parallel; a stream's rows run one at a time and in order. #3007: the consumers take
    // from one queue shared by fresh and re-taken work (FairShareDispatchQueue) instead of N first-in, first-out queues
    // chosen by stream, where a row waited behind whatever slow row sat at its queue's head, whatever either's class.
    // v0.660 slice 3: the fan-out is clamped against the gate's cap. See ClampPartitionCount XML doc for rationale.
    var configured = _options.MaxConcurrentDispatch;
    var partitionCount = _dispatchQueue.Slots;
    if (partitionCount < Math.Max(1, configured)) {
      LogPartitionCountClamped(_logger, configured, partitionCount, _gate!.MaxConcurrent);
    }
    var consumers = new Task[partitionCount];
    for (var i = 0; i < partitionCount; i++) {
      consumers[i] = Task.Run(() => _consumeDispatchQueueAsync(stoppingToken), stoppingToken);
    }
    // #1788: the rows this process holds keep their leases while they wait. The finally below disposes the timer,
    // which ends the keeper, before awaiting it.
    var keeperTimer = _leaseRenewalOptions.Enabled
      ? new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, _leaseRenewalOptions.LeaseSeconds / 6.0)), _timeProvider)
      : null;
    var keeper = keeperTimer is null ? Task.CompletedTask : _keepHeldLeasesAsync(keeperTimer, stoppingToken);

    try {
      await foreach (var work in _inboxChannelWriter.Reader.ReadAllAsync(stoppingToken)) {
        lock (_dispatchLock) {
          _dispatchQueue.Enqueue(work);
        }
        _wakeDispatchConsumers(all: false);
      }
    } catch (OperationCanceledException) {
      // expected on shutdown
    } finally {
      lock (_dispatchLock) {
        _dispatchQueue.EndInput();
      }
      _wakeDispatchConsumers(all: true);
      try {
        await Task.WhenAll(consumers).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        // shutdown
      }
      keeperTimer?.Dispose();
      await keeper.ConfigureAwait(false);
    }

    LogStopped(_logger);
  }

  /// <summary>
  /// Renews the held rows' leases now and on every tick until the worker stops or the timer is disposed (#1788).
  /// </summary>
  private async Task _keepHeldLeasesAsync(PeriodicTimer timer, CancellationToken stoppingToken) {
    try {
      do {
        await RenewHeldLeasesOnceAsync(stoppingToken).ConfigureAwait(false);
      } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
      // Stopping ends the keeper; the leases it no longer renews lapse, and the next owner's claim takes the rows.
    }
  }

  /// <summary>
  /// One dispatch consumer (#3007): takes the next row the dispatch queue lets run, dispatches it, and frees its slot,
  /// until the input has ended and nothing is left queued, or the worker stops.
  /// </summary>
  /// <remarks>
  /// A consumer that finds nothing it may take waits to be woken by a row queued, a slot freed or the input ending. The
  /// queue decides which (<see cref="FairShareDispatchQueue{T}.Next"/>): a row may be queued and still not runnable, and
  /// a consumer waits for it rather than stopping.
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#fresh-and-re-taken-work</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerParallelismTests.cs</tests>
  private async Task _consumeDispatchQueueAsync(CancellationToken stoppingToken) {
    try {
      while (true) {
        DispatchStep step;
        InboxWork work;
        lock (_dispatchLock) {
          step = _dispatchQueue.Next(out work);
          if (step == DispatchStep.Wait) {
            _dispatchWaiters++;
          }
        }
        if (step == DispatchStep.Take) {
          await _dispatchTakenAsync(work, stoppingToken).ConfigureAwait(false);
        } else if (step == DispatchStep.Finished) {
          // Pass the end on: another consumer may be waiting to learn it.
          _wakeDispatchConsumers(all: false);
          return;
        } else {
          await _dispatchWake.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
      }
    } catch (OperationCanceledException) {
      // shutdown
    }
  }

  /// <summary>Dispatches a taken row and frees its slot however the dispatch ends, waking a consumer that may now take one.</summary>
  private async Task _dispatchTakenAsync(InboxWork work, CancellationToken stoppingToken) {
    try {
      await DispatchQueuedAsync(work, stoppingToken).ConfigureAwait(false);
    } finally {
      lock (_dispatchLock) {
        _dispatchQueue.Complete(work);
      }
      _wakeDispatchConsumers(all: false);
    }
  }

  /// <summary>Wakes one waiting dispatch consumer, or all of them; never counts a wake no consumer is waiting for.</summary>
  private void _wakeDispatchConsumers(bool all) {
    int wake;
    lock (_dispatchLock) {
      wake = all ? _dispatchWaiters : Math.Min(1, _dispatchWaiters);
      _dispatchWaiters -= wake;
    }
    if (wake > 0) {
      _ = _dispatchWake.Release(wake);
    }
  }

  /// <summary>
  /// Lets the dispatch of <paramref name="workId"/> run for <paramref name="maxDuration"/> from now (#3427): its stage
  /// is about to run a receptor declared long-running. The row's lease is then renewed for that long instead of
  /// <see cref="LeaseHandleOptions.MaxRenewalsPerWork"/> times, and the handler's token is canceled when the stated
  /// maximum is reached, where the attempt fails and is retried as at the default cap.
  /// </summary>
  /// <remarks>
  /// Nothing else about renewal changes: the keeper's cadence, a row another instance holds now, and the rows waiting
  /// to be dispatched or for their commit all behave as before. A host with no lease registry has no keeper moving a
  /// dispatch's deadline, so there is nothing for the declaration to extend.
  /// </remarks>
  /// <docs>fundamentals/receptors/long-running-receptors</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerLongHandlerLeaseTests.cs</tests>
  void IInlineRunBudget.Allow(Guid workId, TimeSpan maxDuration) {
    if (_leaseRegistry is null || !_leaseRegistry.TryGet(WorkCategory.Inbox, workId, out var handle)) {
      return;
    }
    var renewals = RenewalsFor(maxDuration, _leaseRenewalOptions.LeaseSeconds);
    if (handle!.AllowFor(maxDuration, renewals)) {
      _inboxChannelWriter.AllowRenewals(workId, renewals);
    }
  }

  /// <summary>
  /// The renewals that keep a lease of <paramref name="leaseSeconds"/> for <paramref name="maxDuration"/>: one per
  /// half lease, rounded up. A renewal falls once half the lease is spent, and the first can fall as the dispatch
  /// starts (the row waited in the queue), so N renewals are sure to cover N half leases.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerLongHandlerLeaseTests.cs:TheRenewalsAStatedMaximumNeeds_AreOnePerHalfLease_RoundedUpAsync</tests>
  internal static int RenewalsFor(TimeSpan maxDuration, int leaseSeconds) =>
    (int)Math.Min(int.MaxValue, Math.Ceiling(maxDuration.TotalSeconds / (Math.Max(1, leaseSeconds) / 2.0)));

  /// <summary>Lapsed held rows one keeper sweep logs individually before the rest are summarized (#1788).</summary>
  internal const int MAX_LEASE_LAPSES_LOGGED_PER_SWEEP = 5;

  /// <summary>
  /// One keeper pass over the rows this process holds (#1788). Rows whose lease is half spent are renewed in the store,
  /// and a running row's in-process dispatch deadline is extended with it. A row the renewal did not cover, because
  /// another instance holds it now or it completed, stops being held and is logged (#1852). Rows that have used every
  /// renewal they are allowed in their state (<see cref="LeaseHandleOptions.MaxRenewalsPerWork"/>) stop being held and
  /// are logged; a row that was never dispatched is handed back without charging the attempt its claim took.
  /// </summary>
  /// <remarks>
  /// Failures are logged with their cost and never thrown: a renewal that does not happen lets the leases lapse,
  /// which is what happened before the keeper existed, and the next pass tries again.
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerHeldLeaseTests.cs</tests>
  internal async Task RenewHeldLeasesOnceAsync(CancellationToken cancellationToken) {
    var leaseSeconds = _leaseRenewalOptions.LeaseSeconds;
    var sweep = _inboxChannelWriter.SweepLeases(TimeSpan.FromSeconds(leaseSeconds / 2.0), _leaseHandleOptions.MaxRenewalsPerWork);
    if (sweep.Renew.Count > 0) {
      await _renewHeldAsync(sweep.Renew, leaseSeconds, cancellationToken).ConfigureAwait(false);
    }
    if (sweep.Lapsed.Count > 0) {
      await _releaseLapsedAsync(sweep.Lapsed, cancellationToken).ConfigureAwait(false);
    }
  }

  private async Task _renewHeldAsync(IReadOnlyList<Guid> ids, int leaseSeconds, CancellationToken ct) {
    IReadOnlyList<Guid> notHeld;
    try {
      await using var scope = _scopeFactory.CreateAsyncScope();
      var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      notHeld = await coordinator.RenewHeldLeasesAsync(WorkCategory.Inbox, _instanceProvider.InstanceId, ids, leaseSeconds, ct)
        .ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
      LogHeldRenewalFailed(_logger, ids.Count, ex);
      return;
    }
    _stopHolding(notHeld);
    if (_leaseRegistry is null) {
      return;
    }
    var deadline = _timeProvider.GetUtcNow() + TimeSpan.FromSeconds(leaseSeconds);
    foreach (var id in ids.Except(notHeld)) {
      // Only a row being dispatched has a handle; a queued or committing row has none to extend.
      _ = _leaseRegistry.TryGet(WorkCategory.Inbox, id, out var handle);
      _ = handle?.TryExtendDeadline(deadline);
    }
  }

  /// <summary>
  /// Stops holding the rows a renewal did not cover (#1852): another instance holds them now (this one's lease lapsed
  /// and a claim took them), or they completed. A queued copy is not dispatched here, since its dispatch ticket is gone,
  /// and a running handler's deadline is not extended past the lease it lost.
  /// </summary>
  private void _stopHolding(IReadOnlyList<Guid> notHeld) {
    for (var i = 0; i < notHeld.Count; i++) {
      _inboxChannelWriter.RemoveInFlight(notHeld[i]);
      if (i < MAX_LEASE_LAPSES_LOGGED_PER_SWEEP) {
        LogHeldRowNoLongerHeld(_logger, notHeld[i]);
      }
    }
    if (notHeld.Count > MAX_LEASE_LAPSES_LOGGED_PER_SWEEP) {
      LogHeldRowsNoLongerHeldSummarized(_logger, notHeld.Count - MAX_LEASE_LAPSES_LOGGED_PER_SWEEP);
    }
  }

  private async Task _releaseLapsedAsync(IReadOnlyList<LapsedInboxLease> lapsed, CancellationToken ct) {
    for (var i = 0; i < Math.Min(lapsed.Count, MAX_LEASE_LAPSES_LOGGED_PER_SWEEP); i++) {
      var lapse = lapsed[i];
      LogHeldLeaseLapsed(_logger, lapse.MessageId, lapse.MessageType, lapse.Renewals, DescribeLapse(lapse.State));
    }
    if (lapsed.Count > MAX_LEASE_LAPSES_LOGGED_PER_SWEEP) {
      LogHeldLeaseLapsesSummarized(_logger, lapsed.Count - MAX_LEASE_LAPSES_LOGGED_PER_SWEEP);
    }
    List<Guid> neverDispatched = [.. lapsed.Where(l => l.State == InboxHoldState.Queued).Select(l => l.MessageId)];
    if (neverDispatched.Count == 0) {
      return;
    }
    try {
      await using var scope = _scopeFactory.CreateAsyncScope();
      var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      await coordinator.ReleaseUnprocessedInboxAsync(_instanceProvider.InstanceId, neverDispatched, ct).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
      LogLapsedReleaseFailed(_logger, neverDispatched.Count, ex);
    }
  }

  /// <summary>
  /// Logs the dead-letter record (#1901) for a row this worker dead-lettered or finished for good, at the dead-letter
  /// level, with its type and its last failure.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerDeadLetterLogTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerUndeserializablePayloadTests.cs:Dispatch_PayloadRefused_DeadLetterRecordCarriesTheRefusalAtErrorAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerBranchCoverageTests.cs:CompositeOverOwnCap_MovedToTheDeadLetterStore_LogsTheDeadLetterRecordAtErrorAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerBranchCoverageTests.cs:CompositeOverConsumerBudget_NoDeadLetterStore_LogsTheRecordForTheTerminalCompletionAsync</tests>
  private void _logDeadLettered(InboxWork work, MessageFailureReason reason, string? lastError, Exception? exception) =>
    DeadLetterLog.MessageDeadLettered(_logger, _deadLetterLevel, exception, work.MessageId, work.MessageType, reason.ToString(), lastError);

  /// <summary>What a held row's lapse means, by where it was when its renewals ran out (#1788).</summary>
  internal static string DescribeLapse(InboxHoldState state) => state switch {
    InboxHoldState.Queued => "it was never dispatched and is handed back without charging an attempt",
    InboxHoldState.Dispatching => "its handler is still running and its lease will lapse",
    _ => "its commit has not landed and its lease will lapse",
  };

  /// <summary>
  /// Dispatches one row read from a partition queue (#1788). Only the copy that takes the row's dispatch ticket runs:
  /// a duplicate copy, or a copy of a row no longer held, is skipped. However the dispatch ends, the row stops being
  /// held unless its completion is waiting in the commit channel. A dispatch that throws is routed to the failure
  /// channel; a shutdown is not a failure and propagates.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerHeldLeaseTests.cs</tests>
  internal async Task DispatchQueuedAsync(InboxWork work, CancellationToken stoppingToken) {
    if (!_inboxChannelWriter.TryBeginDispatch(work.MessageId)) {
      LogCopyNotHeldSkipped(_logger, work.MessageId);
      return;
    }
    try {
      await _processOneAsync(work, stoppingToken);
    } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
      throw;
    } catch (Exception ex) {
      LogDispatchError(_logger, work.MessageId, ex);
      _inboxChannelWriter.RemoveInFlight(work.MessageId);
      await _failureChannel.EnqueueAsync(WorkCategory.Inbox, new MessageFailure {
        MessageId = work.MessageId,
        CompletedStatus = work.Status,
        Error = ex.Message,
        Reason = ClassifyHandlerFailure(ex)
      }, stoppingToken);
    } finally {
      _inboxChannelWriter.EndDispatch(work.MessageId);
    }
  }

  /// <summary>Hands a completion to the batched commit channel, keeping the row held until the commit lands (#1788).</summary>
  /// <remarks>The row's parsed payload is dropped from the cache once the completion is handed on (#1793).</remarks>
  private async ValueTask _enqueueCommitAsync(HandlerCommitRequest request, CancellationToken ct) {
    _inboxChannelWriter.MarkCommitPending(request.HandlerId);
    _deserializeCache?.Remove(request.HandlerId);
    await _handlerCommitChannel.EnqueueAsync(request, ct);
  }

  /// <summary>A terminal path that bypasses the commit channel (a dead-letter move): the row stops being held and its
  /// parsed payload is dropped (#571, #1793).</summary>
  private void _releaseTerminal(Guid messageId) {
    _inboxChannelWriter.RemoveInFlight(messageId);
    _deserializeCache?.Remove(messageId);
  }

  /// <summary>Whether the row ends at the attempt bound without being tried, which is not drain (#1788).</summary>
  private bool _isPastAttemptBound(InboxWork work) =>
    _options.MaxInboxAttempts is { } max && work.Attempts > max;

  private async Task _processOneAsync(InboxWork work, CancellationToken stoppingToken) {
    // Slice 31 PERF: per-message dispatch wall time. Surfaces whether inbox throughput is
    // bounded by the lifecycle invocation (security context + ReceptorInvoker + receptor body)
    // or by the surrounding plumbing (lease handle + DI scope + handler commit channel).
    // Timed via the injected TimeProvider (not raw Stopwatch) so tests can cross the
    // slow-dispatch threshold with a FakeTimeProvider instead of wall-clock delays.
    var dispatchStartTicks = _timeProvider.GetTimestamp();
    // Priority step 1: the row's effective number is the ambient parent for the whole handling, so every
    // lifecycle stage and everything a receptor dispatches from inside one inherits it.
    using var priorityScope = Whizbang.Core.Priority.PriorityContext.Enter(Whizbang.Core.Priority.WorkPriority.Effective(work.Priority));
    try {
      await ProcessOneInnerAsync(work, stoppingToken);
    } finally {
      // One row has stopped occupying this instance — success and failure alike, since both free
      // the capacity the claim loop budgets against. Recorded in `finally` because that is the only
      // point guaranteed to run exactly once per row: hooking the success path alone would
      // under-report drain on a service working hard on failing messages, and under-reporting is
      // not benign here — it reads as a service that cannot keep up and throttles one that can.
      // A row retired at the attempt bound is dropped or dead-lettered in microseconds without being tried. Counting
      // it read a flood of exhausted rows as throughput and raised the outstanding budget past what dispatch could
      // finish inside one lease (#1788).
      if (!_isPastAttemptBound(work)) {
        _completionMeter?.Record();
      }

      var totalMs = _timeProvider.GetElapsedTime(dispatchStartTicks).TotalMilliseconds;
      // v0.660 slice 8: always record into the per-message-type histogram so
      // operators can see distribution by event type without enabling Debug
      // logging. Operator dashboards filter the slow tail; nothing depends on
      // the >100ms gate.
      _inboxMetrics?.RecordDispatch(work.MessageType, totalMs);
      if (_logger.IsEnabled(LogLevel.Debug) && totalMs > 100) {
#pragma warning disable CA1848
        _logger.LogDebug(
          "PERF InboxDispatch message {MessageId} type {MessageType}: total={TotalMs:F0}ms attempts={Attempts}",
          work.MessageId, work.MessageType, totalMs, work.Attempts);
#pragma warning restore CA1848
      }
    }
  }

  /// <summary>
  /// v0.651 inbox forensic-preservation slice — mirror of v0.648's outbox Slice 1.
  /// Prefer the inbox row's existing <c>wh_inbox.error</c> column (the real exception text
  /// from the most recent <c>process_inbox_failures</c> cycle) over the synthetic
  /// <c>"InboxDispatchWorker dead-lettered"</c> meta-message. The meta-message collapses
  /// every DLQ row to a single fingerprint cluster (observed in production: tens of
  /// thousands of rows under one cluster regardless of root cause). Using <c>work.Error</c> restores forensic diversity
  /// so Slice 2's fingerprint algorithm extracts the real exception type + frames and
  /// operators see distinct clusters per failure mode.
  /// </summary>
  private static string _buildPromotionErrorText(InboxWork work, int maxAttempts) =>
    !string.IsNullOrWhiteSpace(work.Error)
      ? work.Error
      : $"InboxDispatchWorker dead-lettered: attempts={work.Attempts} > max={maxAttempts}";

  /// <summary>
  /// Names the cause behind a row's last recorded error, for the control-plane drop log (#1789): a lease that lapsed
  /// without a reported outcome (the acquisition's own stamp), a failure something reported, or nothing recorded.
  /// </summary>
  /// <param name="error">The row's last recorded error, or null.</param>
  /// <returns>The cause, worded for a log line.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerControlPlaneDropLogTests.cs</tests>
  internal static string DescribeLastFailure(string? error) => error switch {
    null => "none recorded",
    _ when PoisonAdmissionPolicy.IsLeaseExpiryCasualty(error) => "its lease lapsed without a reported outcome",
    _ => "a recorded failure",
  };

  /// <summary>
  /// The failure reason recorded on the inbox row for an exception from dispatch: the oversized-message
  /// reason when a <see cref="MessagePayloadTooLargeException"/> is anywhere in the chain (a handler that
  /// produced a message over the limit), the security-context reason for a refusal for a missing context (#3079),
  /// otherwise unknown.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerSecurityContextRequiredTests.cs:ClassifyHandlerFailure_ASecurityContextRefusal_IsSecurityContextRequiredAsync</tests>
  internal static MessageFailureReason ClassifyHandlerFailure(Exception ex) => ex switch {
    MessagePayloadTooLargeException => MessageFailureReason.MessagePayloadTooLarge,
    // #3079: a receiver that requires a context refused one the message does not carry; it is refused the same way again
    Whizbang.Core.Security.Exceptions.SecurityContextRequiredException => MessageFailureReason.SecurityContextRequired,
    // #2659: the attempt lost a race for its stream; the redelivery reads the stream again
    StreamVersionConflictException => MessageFailureReason.StreamVersionConflict,
    // #2832: the attempt's awaited write named a derived id another emission holds; a redelivery derives it again
    DerivedIdCollisionException => MessageFailureReason.DerivedIdCollision,
    AggregateException aggregate => aggregate.InnerExceptions.Any(e => ClassifyHandlerFailure(e) == MessageFailureReason.MessagePayloadTooLarge)
      ? MessageFailureReason.MessagePayloadTooLarge
      : MessageFailureReason.Unknown,
    { InnerException: { } inner } => ClassifyHandlerFailure(inner),
    _ => MessageFailureReason.Unknown,
  };

  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Dispatching one inbox row decides, in order, whether the subsystem is disabled, whether attempts are exhausted and the row should be dropped or dead-lettered, whether the discard policy skips it, whether the security context timed out, whether the payload is a composite that repair traffic has turned off, and whether the message is state-only. Each decision ends the row's life differently, so they read as one ladder.")]
  internal async Task ProcessOneInnerAsync(InboxWork work, CancellationToken stoppingToken) {
    // #664: a message whose INNER payload belongs to a subsystem this host has DISABLED is
    // discarded AS its processing — a terminal completion through the normal commit channel
    // (lifecycle signaled by construction), never a dispatch into a handler that does not
    // exist. Leftovers in flight at the flip, and old-build stragglers whose type the
    // current build cannot even resolve, both end here instead of livelocking on
    // lease-expiry re-claims.
    if (DisabledSubsystemDiscardPolicy.ShouldDiscard(work.MessageType, _integrityOptions)) {
      LogDisabledSubsystemDiscarded(_logger, work.MessageId, work.MessageType);
      var discardRequest = _buildCommitRequest(work, status: (int)(work.Status | MessageProcessingStatus.Published));
      await _enqueueCommitAsync(discardRequest, stoppingToken);
      return;
    }

    LogDiagProcessOneEntered(_logger, work.MessageId, work.MessageType, work.Attempts);
    var maxAttempts = _options.MaxInboxAttempts;
    // Phase H step 8 slice D: attempts is one-based after the slice D refactor — the row
    // arrives here with attempts=1 on the first attempt, attempts=N on the Nth. Use strict
    // greater-than so MaxInboxAttempts = 5 means "5 total attempts allowed", matching the
    // pre-refactor count (the check used to be >= when attempts was zero-based).
    if (maxAttempts.HasValue && work.Attempts > maxAttempts.Value) {
      // v0.502 slice C.4 — when an IDeadLetterStore is wired, persist the failing row
      // into wh_dead_letters with a forensic snapshot AND have the SQL function DELETE
      // it from wh_inbox in the same transaction. The handler-commit path (legacy
      // mark-Published) is then bypassed since the row no longer exists.
      //
      // When the store isn't wired, fall back to the legacy mark-Published path so
      // existing callers (in-memory tests, etc.) still terminate the row correctly.
      // Control-plane traffic is DROPPED, never stored: a stale checkpoint or repair request has
      // no forensic value (the audit re-issues them on its own cadence), and a stored copy is not
      // inert — the recovery worker re-emits it into the inbox on a later boot, so a burst of
      // failures becomes a backlog every restart replays.
      if (DeadLetterDropPolicy.ShouldDropInsteadOfStore(work.MessageType)) {
        LogControlPlaneDropped(_logger, work.MessageId, work.MessageType, work.Attempts,
          DescribeLastFailure(work.Error), work.Error ?? "none recorded");
        _dlqMetrics?.Added.Add(1,
          new KeyValuePair<string, object?>(DeadLetterMetrics.SOURCE_TABLE_TAG, DeadLetterSourceTable.INBOX),
          new KeyValuePair<string, object?>(DeadLetterMetrics.REASON_TAG, "ControlPlaneDropped"));
        _dlqMetrics?.RecordArrival(DeadLetterSourceTable.INBOX,
          (int)Whizbang.Core.Messaging.MessageFailureReason.PoisonRedeliveryLoop, null);
        var droppedRequest = _buildCommitRequest(work, status: (int)(work.Status | MessageProcessingStatus.Published));
        await _enqueueCommitAsync(droppedRequest, stoppingToken);
        return;
      }

      var promotionErrorText = _buildPromotionErrorText(work, maxAttempts.Value);
      if (_deadLetterStore.IsConfigured) {
        try {
          var movedId = await _deadLetterStore.MoveAsync(
            deadLetterId: (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(),
            sourceTable: DeadLetterSourceTable.INBOX,
            sourceId: work.MessageId,
            failureReason: Whizbang.Core.Messaging.MessageFailureReason.MaxAttemptsExceeded,
            errorText: promotionErrorText,
            instanceId: _instanceProvider.InstanceId,
            generation: _generationProvider.GetGeneration(),
            ct: stoppingToken).ConfigureAwait(false);
          if (movedId is not null) {
            _dlqMetrics?.Added.Add(1,
              new KeyValuePair<string, object?>(DeadLetterMetrics.SOURCE_TABLE_TAG, DeadLetterSourceTable.INBOX),
              new KeyValuePair<string, object?>(DeadLetterMetrics.REASON_TAG, "MaxAttemptsExceeded"));
            _dlqMetrics?.RecordArrival(DeadLetterSourceTable.INBOX,
              (int)Whizbang.Core.Messaging.MessageFailureReason.MaxAttemptsExceeded, promotionErrorText);
            _logDeadLettered(work, Whizbang.Core.Messaging.MessageFailureReason.MaxAttemptsExceeded, promotionErrorText, exception: null);
          } else {
            // #571: null is the documented already-gone no-op — the row was dead-lettered
            // or deleted by someone else. Counting it would mint phantom DLQ arrivals; NOT
            // terminating here re-fed the same work item forever.
            LogDeadLetterRowAlreadyGone(_logger, work.MessageId);
          }
          // #571: dead-lettering is TERMINAL and bypasses the handler-commit channel (the
          // SQL move deleted the inbox row), so the in-flight guard must release here, as on
          // every other terminal path. Without
          // it the id wedges in flight until age-out and the item re-feeds.
          _releaseTerminal(work.MessageId);
          return;
        } catch (Exception ex) {
          // DLQ move is best-effort — if it fails, fall back to the legacy
          // mark-Published path so the row still gets terminal. The retry budget
          // is already exhausted; we never want to keep re-claiming it.
          LogDeadLetterStoreFailed(_logger, work.MessageId, ex);
        }
      }
      // Finished for good without reaching the store: the message is just as dead, so it gets the record too.
      _logDeadLettered(work, Whizbang.Core.Messaging.MessageFailureReason.MaxAttemptsExceeded, promotionErrorText, exception: null);
      var terminalRequest = _buildCommitRequest(work, status: (int)(work.Status | MessageProcessingStatus.Published));
      await _enqueueCommitAsync(terminalRequest, stoppingToken);
      return;
    }

    // Slice 4 (discard-policy): early gate before the lease / scope / security-context
    // setup. When the active registry has no consumer for this row's message type,
    // mark the row terminal and short-circuit. Avoids the dispatch machinery firing
    // for messages that wouldn't invoke any receptor anyway — covers the
    // RegistryChanged case where a row was written before a receptor was removed.
    if (ShouldSkipInbox(_discardPolicy, work.MessageType, work.MessageId)) {
      LogDiagSkipBranch(_logger, work.MessageId, work.MessageType);
      var skipRequest = _buildCommitRequest(work, status: (int)(work.Status | MessageProcessingStatus.Published));
      await _enqueueCommitAsync(skipRequest, stoppingToken);
      return;
    }

    // Phase H step 9 slice 3: wrap dispatch in a LeaseHandle so a hung handler can't park the
    // dispatch pump forever. Deadline = now + LeaseSeconds - GraceSeconds. LeaseRenewalWorker
    // (slice 6) extends the deadline whenever it renews the SQL lease, up to MaxRenewalsPerWork.
    var deadline = _timeProvider.GetUtcNow()
      + TimeSpan.FromSeconds(Math.Max(1, _leaseRenewalOptions.LeaseSeconds - _leaseHandleOptions.LeaseGraceSeconds));
    using var lease = new LeaseHandle(
      workId: work.MessageId,
      category: WorkCategory.Inbox,
      deadline: deadline,
      maxRenewals: _leaseHandleOptions.MaxRenewalsPerWork,
      timeProvider: _timeProvider,
      linkedTokens: [stoppingToken]);
    _leaseRegistry?.Register(lease);

    await LeaseDispatchExecutor.RunWithLeaseAsync(lease, async ct => {
      LogDiagLambdaEntered(_logger, work.MessageId);
      // Lifecycle stages: scope-once, fire Pre + Post + (optional) PostAllPerspectives/PostLifecycle.
      // The lifecycle invocation no-ops cleanly when ILifecycleMessageDeserializer or IReceptorInvoker
      // is absent — same as the legacy publisher's _invokeInboxLifecycleStagesAsync.
      // Pass `ct` (lease token) for inline awaits. Fire-and-forget detached stages never run on it: they run until the
      // host's stop has run out their grace period (#2661, #2683), so the lease disposing on dispatch return leaves them be.
      await using var scope = _scopeFactory.CreateAsyncScope();
      var secTimeoutSeconds = _options.SecurityContextTimeoutSeconds;
      SecurityContextEstablishmentOutcome secOutcome;
      try {
        secOutcome = await SecurityContextHelper.TryEstablishFullContextWithTimeoutAsync(
          work.Envelope, scope.ServiceProvider, secTimeoutSeconds, ct);
      } catch (Whizbang.Core.Security.Exceptions.SecurityContextRequiredException contextRefusal) {
        // #3079: the policy requires a context the message does not carry. The stored envelope is refused the same way on
        // every attempt, so it is dead-lettered now under its own reason and held, never retried to MaxAttemptsExceeded.
        await _deadLetterMissingContextAsync(work, contextRefusal, ct);
        return;
      }
      if (secOutcome == SecurityContextEstablishmentOutcome.TimedOut) {
        LogInboxSecurityContextTimedOut(_logger, work.MessageId, secTimeoutSeconds);
        await SecurityContextHelper.EnqueueSecurityContextTimeoutFailureAsync(
          _failureChannel, WorkCategory.Inbox, work.MessageId,
          work.Status, secTimeoutSeconds, ct);
        return;
      }
      LogDiagSecurityEstablished(_logger, work.MessageId);
      var receptorInvoker = scope.ServiceProvider.GetService<IReceptorInvoker>();

      // Slice 15: deserialize the envelope payload ONCE per message — all four lifecycle stages
      // reuse the same typed envelope. Cache hit on transport redelivery / lease re-claim within
      // the configured TTL. Returns null (typedEnvelope == null) when no deserializer or no
      // payload — lifecycle invocation then no-ops as before.
      var (typedEnvelope, refusal) = _resolveTypedEnvelope(work);
      if (refusal is not null) {
        // The serializer refused the payload. Continuing would finish the row as processed with no
        // lifecycle stage run and, for a composite, no fan-out: the row is deleted and its content is
        // lost without a trace (#938). It is dead-lettered with its body instead, never completed.
        await _deadLetterUndeserializableAsync(work, refusal, ct);
        return;
      }

      // Composite fan-out (plans/composite-events-turnkey.md, Phase A): a composite arrives as an
      // ordinary inbox row. At the dispatch seam — inside the retry/DLQ envelope — it expands into N
      // child inbox rows, committed atomically with the composite row's deletion (EventStored bit ⇒
      // process_inbox_completions DELETEs it). The composite is never event-stored, only its children.
      // Returning early skips the composite's own lifecycle stages — those fire per-child instead.
      if (typedEnvelope?.Payload is ICompositeEvent composite) {
        // Report-only opts out of AUTOMATIC repair; a redelivery an operator asked for is applied (#1028).
        if (composite is RedeliveryComposite { OperatorRequested: false } && !RepairTraffic.IsRepairEnabled(_integrityOptions)) {
          await _discardRepairBundleAsync(work, composite, scope.ServiceProvider, ct);
          return;
        }
        await _fanoutCompositeAsync(work, composite, typedEnvelope, scope.ServiceProvider, receptorInvoker, ct);
        return;
      }

      // Stream-integrity Phase S: a state-only delivery (backfill) builds STATE — the event is
      // stored and projected exactly as normal via the commit below — but its trigger-receptor
      // stages are SKIPPED: backfilled history must never re-run business reactions. The
      // perspective-side lifecycle completion stages still fire (completion accounting, not
      // domain triggers).
      var stateOnly = work.Envelope.StateOnly;

      // #2714: a message of a stream with a message parked on an operating-mode hold parks behind it, so the stream keeps
      // its order; the parked streams are known in this process, so any other message costs no database read.
      var locks = scope.ServiceProvider.GetService<Whizbang.Core.OperatingMode.OperatingModeLocks>();
      if (!stateOnly && locks is not null && await locks.ParkBehindAsync(work.MessageId, work.StreamId, ct)) {
        _releaseTerminal(work.MessageId);
        return;
      }

      // The receptor interceptors are asked before the row is completed (#1996), so a denied message can still be
      // dead-lettered or retried. A host with no interceptor returns at once.
      if (!stateOnly && typedEnvelope is not null && receptorInvoker is not null) {
        var admission = await receptorInvoker.EvaluateAdmissionAsync(typedEnvelope, ReceptorDenial.InboxHandlingStages, ct);
        if (!admission.Allow) {
          // #2714: a capability on Hold parks the message on its lock in place of its completion: no attempt is spent and
          // nothing is dead-lettered; it returns to the inbox when the capability does.
          if (admission.HeldCapability is { } held && locks is not null && await locks.ParkAsync(work.MessageId, held, work.StreamId, ct)) {
            _releaseTerminal(work.MessageId);
            return;
          }
          await _handleReceptorDenialAsync(work, admission, ct);
          return;
        }
      }

      // #1390 (D10): a command whose locks resolve to Wait and are not free is parked on its lock in place of its
      // completion, and returns to the inbox holding its key; a free key is acquired here and re-entered by its receptor.
      if (!stateOnly && typedEnvelope?.Payload is { } payload
          && scope.ServiceProvider.GetService<Whizbang.Core.Locks.NamedLocks>() is { } namedLocks
          && await namedLocks.TryParkAsync(payload, typedEnvelope, ct)) {
        _releaseTerminal(work.MessageId);
        return;
      }

      // The inline stages run before the row's completion is queued (#3364): a receptor that throws at PreInboxInline or
      // PostInboxInline has been reported to the failure channel, and nothing completes the row, so it is offered again
      // after its backoff and dead-lettered at its attempt cap. Queued first, the completion deleted the row whatever
      // its handler did. A failed PreInbox stage also ends the attempt: the handler does not run for a message its
      // earlier stage failed. A detached stage is fire-and-forget and never decides the completion. A receptor with no
      // [FireAt] runs with the inline PostInbox stage (#3427), so it is retried the same way.
      IReadOnlyList<OutboxMessage>? refusalOutbox = null;
      if (!stateOnly) {
        var received = await _invokeInboxStagePairAsync(
          work, typedEnvelope, receptorInvoker, LifecycleStage.PreInboxDetached, LifecycleStage.PreInboxInline,
          "PreInbox", detachedCancellationToken: null, ct);
        LogDiagPreInboxReturned(_logger, work.MessageId);
        if (received.InlineFailed) {
          return;
        }
        refusalOutbox = received.RefusalOutbox;

        var handled = await _invokeInboxStagePairAsync(
          work, typedEnvelope, receptorInvoker, LifecycleStage.PostInboxDetached, LifecycleStage.PostInboxInline,
          "PostInbox", detachedCancellationToken: null, ct);
        LogDiagPostInboxReturned(_logger, work.MessageId);
        if (handled.InlineFailed) {
          return;
        }
      }

      // Mark inbox completion via handler-commit channel — InboxHandlerWorker batches these and
      // calls commit_handler_batch. A refusal at the inline PreInbox stage (#2653) completes the row the same way, and its
      // refusal event rides this completion's outbox messages: no write of its own.
      var commitRequest = _buildCommitRequest(work, status: (int)MessageProcessingStatus.EventStored,
        newOutboxMessages: refusalOutbox is { Count: > 0 } ? refusalOutbox : null);
      await _enqueueCommitAsync(commitRequest, ct);
      LogDiagCommitEnqueued(_logger, work.MessageId, commitRequest.InboxCompletion.Status);

      // For events nothing in this service applies later, fire PostAllPerspectives + PostLifecycle here
      // (PerspectiveWorker fires them for events WITH perspectives after processing completes, and the
      // collective sink for a collective event once its apply commits, #1676).
      if (!stateOnly && ReceivedEventPostPerspectiveStages.FiredOnReceipt(work.MessageType, typedEnvelope?.Payload, scope.ServiceProvider)) {
        await InvokeInboxLifecycleStageAsync(
          work, typedEnvelope, receptorInvoker, LifecycleStage.PostAllPerspectivesDetached, LifecycleStage.PostAllPerspectivesInline,
          "PostAllPerspectives", ct);
        await InvokeInboxLifecycleStageAsync(
          work, typedEnvelope, receptorInvoker, LifecycleStage.PostLifecycleDetached, LifecycleStage.PostLifecycleInline,
          "PostLifecycle", ct);
      }
    });
  }

  /// <summary>
  /// Slice 15: deserialize the message payload once per dispatch (or hit the cache on
  /// re-delivery within TTL). The envelope is null when deserialization fails; the refusal is
  /// set when the serializer refused the payload or could not resolve its message type
  /// (see <see cref="IsPayloadRefusal"/>), which the caller dead-letters or fails without
  /// completing or deduplicating (#938, #3207). Unexpected non-refusal faults are logged once
  /// and the lifecycle stages no-op, as before.
  /// </summary>
  private (IMessageEnvelope? Envelope, Exception? Refusal) _resolveTypedEnvelope(InboxWork work) {
    // The handler name rides on the typed envelope's dispatch context so an emission made while handling
    // this row derives an identity that names the handler; a sibling handler row of the same message
    // then cannot derive the same id (EmissionIdentity). The scheme the row first ran under rides with it, so a receptor
    // the handling invokes locally derives the first run's ids on a retry (#2633).
    if (_deserializeCache is not null && _deserializeCache.TryGet(work.MessageId, out var cached) && cached is not null) {
      return (work.Envelope.ReconstructWithPayload(cached, work.HandlerName, work.DerivationScheme), null);
    }
    try {
      var message = _lifecycleMessageDeserializer.DeserializeFromJsonElement(work.Envelope.Payload, work.MessageType);
      MessageParseDiagnostics.Record(work.MessageId, MessageParseSource.ReceptorDispatch, MessageParseKind.Payload);
      _deserializeCache?.Set(work.MessageId, message, InboxPayload.Bytes(work.Envelope.Payload));
      return (work.Envelope.ReconstructWithPayload(message, work.HandlerName, work.DerivationScheme), null);
    } catch (Exception ex) when (IsPayloadRefusal(ex)) {
      return (null, ex);
    } catch (Exception ex) {
      // Deserialize is best-effort at the top of dispatch for a failure that is not the payload's
      // own: per-stage code logs lifecycle errors, but a fail here would silently skip ALL stages.
      // Surface it once.
      _logLifecycleError(work.MessageId, "Deserialize", ex);
      return (null, null);
    }
  }

  /// <summary>
  /// Whether the serializer refused the payload or could not resolve its message type: a
  /// <see cref="System.Text.Json.JsonException"/> (malformed or mismatched JSON, a discriminator out
  /// of place), a <see cref="NotSupportedException"/> (metadata no registered context holds), or an
  /// <see cref="InvalidOperationException"/> reporting an unresolvable message type
  /// (<c>"Failed to resolve message type..."</c>) anywhere in the chain. Any of these means this build
  /// cannot handle the row safely: completing it would delete it and write deduplication (#938, #3207).
  /// </summary>
  /// <param name="ex">The exception the deserializer raised, possibly wrapped.</param>
  /// <returns><see langword="true"/> when a refusal was found.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerUndeserializablePayloadTests.cs</tests>
  internal static bool IsPayloadRefusal(Exception ex) {
    for (Exception? current = ex; current is not null; current = current.InnerException) {
      if (current is System.Text.Json.JsonException or NotSupportedException) {
        return true;
      }
      if (current is InvalidOperationException ioe
          && ioe.Message.StartsWith("Failed to resolve message type", StringComparison.Ordinal)) {
        return true;
      }
      if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(IsPayloadRefusal)) {
        return true;
      }
    }
    return false;
  }

  /// <summary>
  /// The dead-letter reason of a payload refusal (#3220): <see cref="MessageFailureReason.SerializationError"/> when the
  /// serializer refused the JSON itself (a <see cref="System.Text.Json.JsonException"/> anywhere in the chain), which no
  /// build changes and which stays held for review; otherwise
  /// <see cref="MessageFailureReason.SerializerRegistrationMissing"/>, the build's gap (a message type name it has not
  /// registered, or metadata no registered context holds), which the first start of a later build replays once.
  /// </summary>
  /// <param name="refusal">The refusal <see cref="IsPayloadRefusal"/> found.</param>
  /// <returns>The reason the row is dead-lettered under.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerUndeserializablePayloadTests.cs:ClassifyPayloadRefusal_SeparatesARegistrationGapFromAMalformedPayloadAsync</tests>
  internal static MessageFailureReason ClassifyPayloadRefusal(Exception refusal) =>
    _carriesMalformedJson(refusal) ? MessageFailureReason.SerializationError : MessageFailureReason.SerializerRegistrationMissing;

  private static bool _carriesMalformedJson(Exception ex) {
    for (Exception? current = ex; current is not null; current = current.InnerException) {
      if (current is System.Text.Json.JsonException) {
        return true;
      }
      if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(_carriesMalformedJson)) {
        return true;
      }
    }
    return false;
  }

  /// <summary>
  /// Dead-letters an inbox row whose payload the serializer refused at dispatch (#938). The inbox
  /// dead-letter move snapshots the row's own body into the dead-letter store and deletes the row in one
  /// step, the path the attempts bound uses. The row is never completed: without a configured store, or
  /// when the move itself fails, the failure is routed through the failure channel instead, so the row
  /// keeps its body and the attempts bound governs it, rather than the completion that deletes it.
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#unreadable-messages</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerUndeserializablePayloadTests.cs</tests>
  private async Task _deadLetterUndeserializableAsync(InboxWork work, Exception refusal, CancellationToken ct) {
    // #3220: the build's gap (an unregistered type) is replayed by a later build; a malformed payload is held for review.
    var reason = ClassifyPayloadRefusal(refusal);
    var cause = refusal.GetBaseException();
    var outlook = reason == MessageFailureReason.SerializerRegistrationMissing
      ? "this build has no serializer registration for its type, so it is held until a build that registers it replays it"
      : "which a retry will not change";
    var detail = $"The payload of inbox message {work.MessageId} ({work.MessageType}) could not be deserialized, "
      + $"{outlook}: {TypeNameFormatter.ForLog(cause.GetType())}: {cause.Message}";
    LogUndeserializablePayload(_logger, work.MessageId, work.MessageType, refusal);
    await _deadLetterOrFailAsync(work, reason, detail, refusal, ct);
  }

  /// <summary>
  /// Dead-letters an inbox row the receiver's security policy refused for a missing context (#3079), at its first refusal
  /// and under <see cref="MessageFailureReason.SecurityContextRequired"/>, which recovery holds for review. No receptor ran
  /// and the row is never completed; without a store the attempt fails under the same reason.
  /// </summary>
  /// <docs>fundamentals/security/message-security#exceptions</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerSecurityContextRequiredTests.cs:AMissingRequiredContext_DeadLettersAsSecurityContextRequired_NotMaxAttemptsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerSecurityContextRequiredTests.cs:AMissingRequiredContext_WithNoDeadLetterStore_FailsTheAttemptUnderItsOwnReasonAsync</tests>
  private Task _deadLetterMissingContextAsync(
      InboxWork work, Whizbang.Core.Security.Exceptions.SecurityContextRequiredException refusal, CancellationToken ct) {
    var detail = $"Inbox message {work.MessageId} ({work.MessageType}) was refused by this service's security policy: "
      + $"{refusal.Message} Every attempt of the same message is refused the same way, so it is held for review.";
    return _deadLetterOrFailAsync(work, MessageFailureReason.SecurityContextRequired, detail, refusal, ct);
  }

  /// <summary>
  /// Dead-letters a row that a retry cannot help, without completing it: the dead-letter move snapshots its body and
  /// deletes it in one step. Without a configured store, or when the move fails, the failure is routed through the
  /// failure channel instead, so the row keeps its body and the attempts bound governs it, rather than the completion
  /// that deletes it. Shared by the undeserializable payload (#938) and the receptor denial (#1996) paths.
  /// </summary>
  private async Task _deadLetterOrFailAsync(InboxWork work, MessageFailureReason reason, string detail, Exception? cause, CancellationToken ct) {
    var errorText = cause is null ? detail : string.Concat(detail, Environment.NewLine, cause.ToString());
    if (_deadLetterStore.IsConfigured) {
      try {
        await _moveToDeadLettersAsync(work, reason, errorText, detail, cause, ct).ConfigureAwait(false);
        return;
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        LogUndeserializableDeadLetterFailed(_logger, work.MessageId, ex);
      }
    }

    await _failureChannel.EnqueueAsync(WorkCategory.Inbox, new MessageFailure {
      MessageId = work.MessageId,
      CompletedStatus = work.Status,
      Error = errorText,
      Reason = reason,
    }, ct);
  }

  /// <summary>
  /// Moves the row to the dead-letter store and releases it: counts and logs the arrival when the move took it, or
  /// notes that someone else already did. The row is terminal either way; a failed move throws.
  /// </summary>
  private async Task _moveToDeadLettersAsync(InboxWork work, MessageFailureReason reason, string? errorText,
      string? detail, Exception? cause, CancellationToken ct) {
    var movedId = await _deadLetterStore.MoveAsync(
      deadLetterId: (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(),
      sourceTable: DeadLetterSourceTable.INBOX,
      sourceId: work.MessageId,
      failureReason: reason,
      errorText: errorText,
      instanceId: _instanceProvider.InstanceId,
      generation: _generationProvider.GetGeneration(),
      ct: ct).ConfigureAwait(false);
    if (movedId is not null) {
      _dlqMetrics?.Added.Add(1,
        new KeyValuePair<string, object?>(DeadLetterMetrics.SOURCE_TABLE_TAG, DeadLetterSourceTable.INBOX),
        new KeyValuePair<string, object?>(DeadLetterMetrics.REASON_TAG, reason.ToString()));
      _dlqMetrics?.RecordArrival(DeadLetterSourceTable.INBOX, (int)reason, errorText);
      _logDeadLettered(work, reason, detail, cause);
    } else {
      LogDeadLetterRowAlreadyGone(_logger, work.MessageId);
    }
    _releaseTerminal(work.MessageId);
  }

  /// <summary>
  /// Honors a receptor interceptor's denial of a message on inbox delivery before the row is completed (#1996). A
  /// dead-letter denial moves the row to the dead-letter store, a quarantine denial holds it there under its own
  /// reason, and neither is retried; any other denial fails the attempt, so the attempts bound retries it. No receptor
  /// runs and nothing is completed.
  /// </summary>
  /// <docs>fundamentals/security/security#receptor-permission-gate</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerReceptorDenialTests.cs</tests>
  private async Task _handleReceptorDenialAsync(InboxWork work, InterceptorResult denial, CancellationToken ct) {
    var detail = ReceptorDenial.Describe(work.MessageId, work.MessageType, denial);
    LogReceptorDenied(_logger, work.MessageId, work.MessageType, denial.OnDenied, ReceptorDenial.ReasonOf(denial));
    if (ReceptorDenial.DeadLetterReasonFor(denial.OnDenied) is { } reason) {
      await _deadLetterOrFailAsync(work, reason, detail, cause: null, ct);
      return;
    }
    await _failureChannel.EnqueueAsync(WorkCategory.Inbox, new MessageFailure {
      MessageId = work.MessageId,
      CompletedStatus = work.Status,
      Error = detail,
      Reason = MessageFailureReason.Unknown,
    }, ct);
  }

  /// <summary>
  /// Report-only is bilateral. A re-delivery bundle reaching a consumer that opted down from repair is
  /// unasked-for state mutation (a peer on the same topic may have requested it, or this service did before
  /// the operator opted down), so the row completes with no children and no pre-fanout receptors: the same
  /// terminal shape as a <see cref="FanoutDirectiveKind.Skip"/> directive, which deletes the composite row
  /// without event-storing anything. Detection traffic is unaffected.
  /// </summary>
  private async Task _discardRepairBundleAsync(
      InboxWork work, ICompositeEvent composite, IServiceProvider scopeProvider, CancellationToken ct) {
    if (_logger.IsEnabled(LogLevel.Information)) {
#pragma warning disable CA1873 // guarded by the IsEnabled check above, which the rule does not see through (#2548)
      LogRepairBundleDiscarded(_logger, work.MessageId, TypeNameFormatter.ForLog(composite.GetType()));
#pragma warning restore CA1873
    }
    scopeProvider.GetService<StreamIntegrityMetrics>()?.RepairTrafficDiscarded.Add(
      1, new KeyValuePair<string, object?>("role", "consumer_bundle"));
    var commitRequest = _buildCommitRequest(
      work, status: (int)MessageProcessingStatus.EventStored, newInboxMessages: []);
    await _enqueueCommitAsync(commitRequest, ct);
  }

  /// <summary>
  /// A child nobody here subscribes to is dropped at expansion rather than stored, leased, fetched and discarded at
  /// dispatch (#736). Whether a child is stored is the receive question, so the policy's receive gate answers it: an
  /// absorbed child with no local consumer is kept, so the claim copies it into the event store (#1776), and is then
  /// skipped at dispatch like any absorbed row.
  /// </summary>
  private Func<string, bool>? _hasConsumerFilter() =>
    messageType => !_discardPolicy.EvaluateReceive(messageType, string.Empty, string.Empty).ShouldDiscard;

  /// <summary>
  /// Fan-out control (Phase C): an imperative FanoutDirective set by the pre-fanout receptor takes precedence over
  /// the composite's declarative FanoutMode. Skip commits the receptor's emissions and deletes the composite with no
  /// children; ReplaceWith fans out the receptor-supplied set instead of InnerEvents; Proceed or no directive fans
  /// out InnerEvents under Auto and nothing under Manual. Skip and Manual produce an empty Expanded result without
  /// expanding anything, so <c>FannedOut</c> is false for them: only a real expansion counts.
  /// </summary>
  private static (CompositeInboxFanout.FanoutResult Result, bool FannedOut) _expandComposite(
      ICompositeEvent composite, InboxWork work, IServiceProvider scopeProvider, FanoutDirective? directive,
      string? compositeTypeName, Func<string, bool>? hasConsumer, Func<Guid, string, Guid?>? ownerOf) {
    CompositeInboxFanout.FanoutResult Empty() =>
      new(CompositeInboxFanout.FanoutOutcome.Expanded, [], null, compositeTypeName);
    var result = directive switch {
      { Kind: FanoutDirectiveKind.Skip } => Empty(),
      { Kind: FanoutDirectiveKind.ReplaceWith } replace =>
        CompositeInboxFanout.TryExpand(composite, work.Envelope, scopeProvider, replace.Replacement, hasConsumer),
      _ when composite.FanoutMode == FanoutMode.Manual => Empty(),
      _ => CompositeInboxFanout.TryExpand(composite, work.Envelope, scopeProvider, hasConsumer: hasConsumer, ownerOf: ownerOf),
    };
    var fannedOut = directive?.Kind != FanoutDirectiveKind.Skip
      && (directive?.Kind == FanoutDirectiveKind.ReplaceWith || composite.FanoutMode != FanoutMode.Manual);
    return (result, fannedOut);
  }

  /// <summary>
  /// The true-origin lookup for a redelivery bundle's children (#2116, #2867): a child this receiver already holds under a
  /// first hop that names a known origin keeps that origin; otherwise a child of a type this receiver's ownership map
  /// gives to a service other than the origin the bundle names is stored under that owner. The map is read from the
  /// store once per bundle (repair traffic, not the ordinary path). Null when the bundle names no origin, the map knows no
  /// owner, or the map cannot be read: then every child keeps the bundle's origin, as before, and a record stored under
  /// the wrong origin is left for the misattributed-origin correction.
  /// </summary>
  private async Task<Func<Guid, string, Guid?>?> _bundleOwnersAsync(
      RedeliveryComposite bundle, IServiceProvider scopeProvider, CancellationToken ct) {
    // #2867: a bundle its writer answered names every child's writer, as a first hop would; ownership has no say.
    if (bundle.AnsweredByWriter || bundle.OriginServiceId == Guid.Empty || scopeProvider.GetService<IWorkCoordinator>() is not { } coordinator) {
      return null;
    }
    try {
      var claims = await coordinator.GetIntegrityDomainClaimsAsync(ct).ConfigureAwait(false);
      var ownership = new IntegrityDomainOwnership(claims);
      if (ownership.GetOwners().Count == 0) {
        return null;
      }
      var ownedDomains = scopeProvider.GetOptionsValue<RoutingOptions>()?.OwnedDomains ?? new HashSet<string>();
      // #2867: a held child whose stored first hop names a known origin keeps it; ownership is only the fallback.
      var firstHops = await coordinator.GetFirstHopOriginsAsync(bundle.InnerEventIds, ct).ConfigureAwait(false);
      return MisattributedOrigin.ForBundle(bundle.OriginServiceId, ownership, ownedDomains, firstHops);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogBundleOwnershipUnavailable(_logger, bundle.OriginServiceId, ex);
      return null;
    }
  }

  /// <summary>
  /// #2273: decides, before they are stored, which children of a redelivery bundle run their opted-in receptors: only
  /// an event inside the repair receptor lookback that the handled ledger proves was never handled here. Every other
  /// child is stored state only. The ledger is read once per bundle; when it cannot be read nothing is proven, so every
  /// child is state only and the bundle still lands.
  /// </summary>
  /// <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCompositeCommitTests.cs:Redelivery_ChildrenRunReceptorsOnlyWhenTheLedgerProvesTheyWereNeverHandledAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCompositeCommitTests.cs:Redelivery_WhenTheLedgerCannotBeRead_EveryChildIsStateOnlyAsync</tests>
  private async Task _gateRepairedChildrenAsync(
      IReadOnlyList<InboxMessage> children, InboxWork work, IServiceProvider scopeProvider, CancellationToken ct) {
    var coordinator = scopeProvider.GetService<IWorkCoordinator>();
    var tally = await RepairReceptorGate.ApplyAsync(
      children, work.Envelope.StateOnly, _integrityOptions.RepairReceptorLookback, _timeProvider.GetUtcNow(),
      (ids, token) => _lookupHandledAsync(coordinator, ids, work.MessageId, token), ct).ConfigureAwait(false);
    var metrics = scopeProvider.GetService<StreamIntegrityMetrics>();
    foreach (var (reason, count) in tally) {
      metrics?.RecordRepairedEvents(reason, count);
    }
  }

  private async Task<HandledLedgerAnswer?> _lookupHandledAsync(
      IWorkCoordinator? coordinator, IReadOnlyList<Guid> ids, Guid bundleId, CancellationToken ct) {
    if (coordinator is null) {
      return null;
    }
    try {
      return await coordinator.LookupHandledEventsAsync(ids, ct).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogHandledLedgerUnavailable(_logger, bundleId, ids.Count, ex);
      return null;
    }
  }

  /// <summary>
  /// #3246: refuses the children of an expansion that are this service's own events attributed to another service
  /// (<see cref="ReturnedOwnEvents"/>): a consumer that answered a repair, or re-published, with events it only received
  /// names itself as their origin, and stored they are a second copy of this service's history in that consumer's lane.
  /// A refused child is not stored and not reconciled; the refusal is counted and logged at Warning, naming the origin
  /// and the first event refused. This service's own id is read from the store only when a child of an owned type arrives
  /// under an origin, and kept once known, so the ordinary path pays nothing; while it is unknown nothing is refused.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-this-service-wrote-comes-back</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCompositeCommitTests.ReturnedOwnEvents.cs:Redelivery_FromAConsumer_RefusesThisServicesOwnEvents_AChildUnderTheConsumersIdAndAPlainEventUnderItsOwnAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCompositeCommitTests.ReturnedOwnEvents.cs:OrdinaryComposite_AttributedToThisService_KeepsEveryChildAsync</tests>
  private async Task<CompositeInboxFanout.FanoutResult> _refuseReturnedOwnEventsAsync(
      CompositeInboxFanout.FanoutResult result, InboxWork work, IServiceProvider scopeProvider, CancellationToken ct) {
    var ownedDomains = scopeProvider.GetOptionsValue<RoutingOptions>()?.OwnedDomains;
    if (ownedDomains is not { Count: > 0 }
        || !result.Children.Any(c => c.IsEvent && c.SourceServiceId != Guid.Empty && ReturnedOwnEvents.IsOwnType(c.MessageType, ownedDomains))) {
      return result;
    }
    var localServiceId = await _localServiceIdAsync(scopeProvider, ct).ConfigureAwait(false);
    var kept = new List<InboxMessage>(result.Children.Count);
    List<InboxMessage>? refused = null;
    foreach (var child in result.Children) {
      if (child.IsEvent && ReturnedOwnEvents.IsReturned(child.MessageType, child.SourceServiceId, localServiceId, ownedDomains)) {
        (refused ??= []).Add(child);
      } else {
        kept.Add(child);
      }
    }
    if (refused is null) {
      return result;
    }
    _compositeMetrics?.ChildrenReturnedOwn.Add(refused.Count);
    LogReturnedOwnEventsRefused(_logger, refused.Count, work.MessageId, refused[0].SourceServiceId, refused[0].MessageId, refused[0].MessageType);
    return result with { Children = kept };
  }

  /// <summary>#3246: this service's own id, read from the store once it is known; <see cref="Guid.Empty"/> until then.</summary>
  private async Task<Guid> _localServiceIdAsync(IServiceProvider scopeProvider, CancellationToken ct) {
    if (Volatile.Read(ref _knownLocalServiceId) is { } known) {
      return known.Value;
    }
    if (scopeProvider.GetService<IWorkCoordinator>() is not { } coordinator) {
      return Guid.Empty;
    }
    var id = await coordinator.GetLocalServiceIdAsync(ct).ConfigureAwait(false);
    if (id != Guid.Empty) {
      // A reference, so a concurrent dispatch reads the whole id or none of it.
      Volatile.Write(ref _knownLocalServiceId, new System.Runtime.CompilerServices.StrongBox<Guid>(id));
    }
    return id;
  }

  /// <summary>Reports the children of a redelivery bundle stored under their type's true owner (#2116).</summary>
  private void _recordReattributed(
      CompositeInboxFanout.FanoutResult result, RedeliveryComposite bundle, InboxWork work, IServiceProvider scopeProvider) {
    if (result.ReattributedChildren == 0) {
      return;
    }
    scopeProvider.GetService<StreamIntegrityMetrics>()?.RedeliveredChildrenReattributed.Add(result.ReattributedChildren);
    LogRedeliveredChildrenReattributed(_logger, result.ReattributedChildren, work.MessageId, bundle.OriginServiceId);
  }

  /// <summary>The expansion meters (#738); an empty result from Skip or Manual is not an expansion.</summary>
  private void _recordExpansion(CompositeInboxFanout.FanoutResult result, bool fannedOut) {
    if (!fannedOut) {
      return;
    }
    _compositeMetrics?.Expansions.Add(1);
    _compositeMetrics?.ChildrenCreated.Add(result.Children.Count);
    _compositeMetrics?.ChildrenUnsubscribed.Add(result.UnsubscribedChildren);
  }

  /// <summary>
  /// Commits an expanded composite's children (and its pre-fanout outbox) in one request, then reconciles a
  /// redelivery bundle with the events the store already held (#1790): a redelivered event the store already holds
  /// is skipped as a duplicate, so once the bundle has landed, history stored before origins were recorded adopts
  /// the bundle's origin, and a bundle that changed nothing marks its buckets as ones repair cannot change. Since #2001
  /// the reconcile itself is integrity work: where the integrity delivery drain is registered it is recorded for the
  /// maintainer instead of running here (<see cref="RedeliveryReconciler.ReconcileAsync"/>); the children's commit stays
  /// here, because that is ordinary event storage.
  /// </summary>
  /// <docs>resilience/stream-integrity#pre-stamp-history</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCompositeCommitTests.cs</tests>
  private async Task _commitExpansionAsync(
      InboxWork work, ICompositeEvent composite, IReadOnlyList<InboxMessage> children,
      IReadOnlyList<OutboxMessage>? preFanoutOutbox, IServiceProvider scopeProvider, CancellationToken ct) {
    var commitRequest = _buildCommitRequest(
      work, status: (int)MessageProcessingStatus.EventStored,
      newInboxMessages: children, newOutboxMessages: preFanoutOutbox);
    var committed = await _commitCompositeAsync(commitRequest, children.Count, scopeProvider, ct).ConfigureAwait(false);
    if (committed && composite is RedeliveryComposite redelivery) {
      // #2116: a child stored under its type's true owner is not the bundle origin's to reconcile: a held copy of it
      // must not adopt the origin the bundle names.
      _ = await RedeliveryReconciler.ReconcileAsync(
        redelivery, [.. children.Where(c => c.SourceServiceId == redelivery.OriginServiceId)], scopeProvider, _logger, _timeProvider.GetUtcNow(),
        RedeliveryReconciler.OriginServiceNameOf(work.Envelope), ct).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Fans a composite inbox row out into N child inbox rows at the dispatch seam. On success, a single
  /// <see cref="HandlerCommitRequest"/> carries the children and marks the composite row
  /// <see cref="MessageProcessingStatus.EventStored"/> so <c>process_inbox_completions</c> stores the
  /// children and DELETEs the composite atomically, and that commit runs through the scope's coordinator
  /// before this returns (<see cref="_commitCompositeAsync"/>, #737). Children this consumer has no
  /// subscription for are dropped at expansion (#736), and the composite meter counts every step (#738).
  /// On cap-exceeded / expansion failure, the composite row is dead-lettered via the same path as
  /// max-attempts (forensic snapshot + SQL delete), or — when no <see cref="IDeadLetterStore"/> is wired —
  /// terminated via the legacy mark-Published completion.
  /// </summary>
  /// <docs>fundamentals/messaging/composite-events#transactional-expansion</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCompositeCommitTests.cs</tests>
  private async Task _fanoutCompositeAsync(
      InboxWork work, ICompositeEvent composite, IMessageEnvelope typedEnvelope,
      IServiceProvider scopeProvider, IReceptorInvoker? receptorInvoker, CancellationToken ct) {
    try {
      await _fanoutCompositeCoreAsync(work, composite, typedEnvelope, scopeProvider, receptorInvoker, ct).ConfigureAwait(false);
    } catch (Exception) {
      // #3427: nothing committed, so the stages that ran before the split have not taken effect
      _releasePreFanoutStages(scopeProvider, work.MessageId);
      throw;
    }
  }

  /// <summary>
  /// Gives back the claims of the stages that run before a composite is split (#3427), so the retry of an attempt that
  /// committed nothing runs them again. What those stages wrote and decided is held for the split's commit
  /// (<see cref="_invokePreFanoutHookAsync"/>); a stage that kept its claim was skipped on the retry as already fired,
  /// so its write never committed and its directive was not applied.
  /// </summary>
  /// <docs>fundamentals/messaging/composite-events#pre-fanout-hook</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCompositeDefaultReceptorTests.cs:WhenADefaultReceptorOfACompositeFails_TheEarlierInlineStage_RunsAgainOnTheRetry_SoItsWriteAndDirectiveAreNotLostAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCompositeDefaultReceptorTests.cs:WhenTheSplitsCommitFails_TheRetryRunsTheStepAgain_AndStoresTheChildrenAndTheWriteOnceAsync</tests>
  private static void _releasePreFanoutStages(IServiceProvider scopeProvider, Guid messageId) {
    if (scopeProvider.GetService<LifecycleStageTracker>() is not { } tracker) {
      return;
    }
    tracker.Release(messageId, LifecycleStage.PreInboxInline);
    tracker.Release(messageId, LifecycleStage.PostInboxInline);
  }

  /// <summary>The body of <see cref="_fanoutCompositeAsync"/>: the stages before the split, the split and its commit.</summary>
  private async Task _fanoutCompositeCoreAsync(
      InboxWork work, ICompositeEvent composite, IMessageEnvelope typedEnvelope,
      IServiceProvider scopeProvider, IReceptorInvoker? receptorInvoker, CancellationToken ct) {
    _compositeMetrics?.Received.Add(1);
    var hasConsumer = _hasConsumerFilter();
    // Pre-fanout hook (plans/composite-events-turnkey.md, Phase B): fire the composite's INLINE
    // receptors (IReceptor<TComposite>), and the ones with no [FireAt] (#3427), before any child exists, so a receptor can validate the
    // batch, stamp metadata, or emit a durable BatchReceivedEvent. Their emissions are captured by
    // an ambient DispatchOutboxCollector (instead of writing to the outbox in a separate scope) and
    // folded into the SAME HandlerCommitRequest as the fan-out children → pre-fanout side-effects +
    // children commit all-or-nothing. Only inline receptors are collected: detached fire-and-forget
    // receptors outlive this scope and cannot be part of the atomic commit.
    var pre = await _invokePreFanoutHookAsync(work, typedEnvelope, receptorInvoker, ct);
    var preFanoutOutbox = pre.Outbox;

    var compositeTypeName = TypeNameFormatter.DisplayName(composite.GetType());
    var ownerOf = composite is RedeliveryComposite bundle
      ? await _bundleOwnersAsync(bundle, scopeProvider, ct).ConfigureAwait(false)
      : null;
    var (result, fannedOut) = _expandComposite(composite, work, scopeProvider, pre.Directive, compositeTypeName, hasConsumer, ownerOf);
    if (result.Outcome == CompositeInboxFanout.FanoutOutcome.Expanded) {
      // #3246: this service's own events among the children, attributed to the service that sent them back, are refused.
      result = await _refuseReturnedOwnEventsAsync(result, work, scopeProvider, ct).ConfigureAwait(false);
      _recordExpansion(result, fannedOut);
      if (composite is RedeliveryComposite redelivered) {
        _recordReattributed(result, redelivered, work, scopeProvider);
      }
      // MaxInnerEventsAllowed is declared by the COMPOSITE, so a composite carrying a hundred
      // thousand inner events simply declares a cap that large and passes. The consumer had no say,
      // and expansion happens after admission control has already accepted the message — so one
      // accepted message can add six figures of inbox rows, invalidating every downstream bound
      // (claim windows, outstanding budgets and lease sizing are all calibrated in rows).
      //
      // Observed: single composites expanding past 200,000 children, and a consumer's inbox
      // climbing for hours against an empty broker with no upstream producer. Producers in the same
      // deployment emitted composites of at most 16 rows, so composites inflate in transit.
      var verdict = EvaluateExpansionBudgetForTest(
        result.Children.Count, _options.MaxCompositeChildrenPerExpansion,
        _options.EnforceCompositeExpansionBudget);
      if (verdict.OverBudget) {
        LogCompositeExceedsConsumerBudget(
          _logger, compositeTypeName, result.Children.Count,
          _options.MaxCompositeChildrenPerExpansion, verdict.Chunks);

        if (verdict.Refuse) {
          // Dead-lettered rather than expanded. The DLQ is recoverable, so this defers the work for
          // an operator instead of discarding it — and it keeps one message from burying a consumer.
          _compositeMetrics?.ChildrenRefused.Add(result.Children.Count);
          const MessageFailureReason overReason = Whizbang.Core.Messaging.MessageFailureReason.CompositeInnerEventLimitExceeded;
          LogCompositeFanoutFailed(_logger, work.MessageId, overReason.ToString(),
            $"consumer budget {_options.MaxCompositeChildrenPerExpansion} exceeded by {result.Children.Count} children");
          await _deadLetterCompositeAsync(work, overReason,
            $"Composite '{compositeTypeName}' expanded to {result.Children.Count} children, "
            + $"exceeding this consumer's budget of {_options.MaxCompositeChildrenPerExpansion}.", ct).ConfigureAwait(false);
          return;
        }
      }

      if (composite is RedeliveryComposite) {
        await _gateRepairedChildrenAsync(result.Children, work, scopeProvider, ct).ConfigureAwait(false);
      }
      await _commitExpansionAsync(work, composite, result.Children, preFanoutOutbox, scopeProvider, ct).ConfigureAwait(false);
      return;
    }

    // CapExceeded / Failed: the composite is an inbox row that failed → dead-letter it (Phase 3 free).
    var reason = result.Outcome == CompositeInboxFanout.FanoutOutcome.CapExceeded
      ? Whizbang.Core.Messaging.MessageFailureReason.CompositeInnerEventLimitExceeded
      : Whizbang.Core.Messaging.MessageFailureReason.CompositeExpansionFailure;
    LogCompositeFanoutFailed(_logger, work.MessageId, reason.ToString(), result.Detail);
    await _deadLetterCompositeAsync(work, reason, result.Detail, ct).ConfigureAwait(false);
  }


  /// <summary>
  /// Commits an expansion as one step (#737): the composite row's completion and its children go through
  /// <see cref="IWorkCoordinator.CommitHandlerResultAsync"/> before this returns, so the row is never in the
  /// "expanded but not yet committed" state the claim loop can see and re-offer, and the children never wait
  /// in the batched commit channel (#740). A failed commit leaves the row unprocessed, counts the failure, records
  /// it against the row through the failure channel (so the retry is backed off, the next claim counts the attempt,
  /// and the row is dead-lettered past <see cref="InboxDispatchWorkerOptions.MaxInboxAttempts"/>, #1983), and
  /// releases the in-flight entry so the re-offer is not filtered; the deterministic child ids make the re-expansion
  /// a repeat at the key. Without a coordinator in the dispatch scope the batched channel is used as before, with a
  /// warning naming the cost. Returns true only when the commit landed here, so work that must follow a landed
  /// expansion can tell it did.
  /// </summary>
  /// <docs>fundamentals/messaging/composite-events#transactional-expansion</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCompositeCommitTests.cs:Composite_WhoseCommitFails_IsFailedForBackoffAndTheAttemptBound_AndLoggedAtWarningAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCompositeCommitTests.cs:Composite_WhoseCommitFails_ReleasesTheRowForRetry_AndCountsTheFailureAsync</tests>
  private async Task<bool> _commitCompositeAsync(HandlerCommitRequest request, int childCount, IServiceProvider scopeProvider, CancellationToken ct) {
    var coordinator = scopeProvider.GetService<IWorkCoordinator>();
    if (coordinator is null) {
      LogCompositeCommitWithoutCoordinator(_logger, request.HandlerId, childCount);
      await _enqueueCommitAsync(request, ct).ConfigureAwait(false);
      return false;
    }
    try {
      await coordinator.CommitHandlerResultAsync(request, ct).ConfigureAwait(false);
      return true;
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      _compositeMetrics?.CommitFailures.Add(1);
      LogCompositeCommitFailed(_logger, request.HandlerId, childCount, ex);
      // #1983: recorded against the row, so its retry is backed off and released, the next claim counts the attempt,
      // and the attempt bound dead-letters it. Unrecorded, the row stayed leased and was re-offered every poll.
      await _failureChannel.EnqueueAsync(WorkCategory.Inbox, new MessageFailure {
        MessageId = request.HandlerId,
        CompletedStatus = MessageProcessingStatus.None,
        Error = ex.Message,
        Reason = MessageFailureReason.Unknown,
      }, ct).ConfigureAwait(false);
      // #3427: what the stages before the split wrote was in this commit; the retry runs them again
      _releasePreFanoutStages(scopeProvider, request.HandlerId);
      return false;
    } finally {
      // Committed: the row is gone and its in-flight entry with it. Failed: the row must be re-offered.
      _releaseTerminal(request.HandlerId);
    }
  }

  /// <summary>One expansion's budget verdict.</summary>
  /// <param name="OverBudget">Whether the expansion exceeds this consumer's budget.</param>
  /// <param name="Refuse">Whether to refuse it (report-only unless enforcement is enabled).</param>
  /// <param name="Chunks">Steps a chunked expansion would need, for the report.</param>
  internal readonly record struct ExpansionVerdict(bool OverBudget, bool Refuse, int Chunks);

  /// <summary>
  /// Decides whether one composite expansion exceeds this consumer's budget.
  /// </summary>
  /// <remarks>
  /// Separated so the decision can be proven without standing up a dispatch worker and its DLQ
  /// collaborators. Reporting is unconditional once over budget; REFUSAL is opt-in, because
  /// refusing an expansion changes delivery for workloads that function today.
  /// </remarks>
  internal static ExpansionVerdict EvaluateExpansionBudgetForTest(int childCount, int budget, bool enforce) {
    if (budget <= 0 || childCount <= budget) {
      return new ExpansionVerdict(false, false, 0);
    }
    var plan = new Whizbang.Core.Messaging.CompositeExpansionBudget(budget).Plan(childCount);
    return new ExpansionVerdict(true, enforce, plan.Chunks);
  }

  /// <summary>
  /// Moves a composite to the dead-letter store, falling back to a terminal completion.
  /// </summary>
  /// <remarks>
  /// Mirrors the max-attempts and fan-out-failure branches: the DLQ move is best-effort, and if it
  /// fails the row is still marked terminal so it can never re-claim. Dead-lettering is recoverable,
  /// so this defers oversized work for an operator rather than discarding it.
  /// </remarks>
  private async Task _deadLetterCompositeAsync(
      InboxWork work, Whizbang.Core.Messaging.MessageFailureReason reason, string? detail, CancellationToken ct) {
    _compositeMetrics?.DeadLettered.Add(1);
    if (_deadLetterStore.IsConfigured) {
      try {
        await _moveToDeadLettersAsync(work, reason, detail, detail, cause: null, ct).ConfigureAwait(false);
        return;
      } catch (Exception ex) {
        LogDeadLetterStoreFailed(_logger, work.MessageId, ex);
      }
    }
    _logDeadLettered(work, reason, detail, exception: null);
    var terminal = _buildCommitRequest(work, status: (int)(work.Status | MessageProcessingStatus.Published));
    await _enqueueCommitAsync(terminal, ct);
  }

  /// <summary>
  /// Fires the composite's inline receptors under an ambient <see cref="DispatchOutboxCollector"/> and
  /// returns whatever durable events they emitted, so the caller can commit them atomically with the
  /// fan-out children. Returns null when no inline receptor is registered for the composite type (the
  /// common case) — skipping the collector + invocation entirely. Inline only: detached receptors run
  /// fire-and-forget after this scope and cannot be part of the atomic commit.
  /// </summary>
  /// <remarks>
  /// <para>
  /// <strong>A receptor with no <c>[FireAt]</c> handles the composite here (#3427)</strong>, with the inline PostInbox
  /// stage, as it handles any received message (<see cref="InboxHandlingReceptors"/>): the order is the PreInboxInline
  /// receptors, the PostInboxInline receptors, then the default ones, all before the split. Registered at
  /// <see cref="LifecycleStage.PostInboxDetached"/>, which a composite's handling never fires, it once never ran for
  /// a received composite. The detached stages and <see cref="LifecycleStage.ImmediateDetached"/> are still not part
  /// of a composite's handling; its children are ordinary received messages and have them.
  /// </para>
  /// <para>
  /// <strong>A failure commits nothing.</strong> A receptor that throws ends the attempt before any child exists: the
  /// dispatch reports the failure, so the row is offered again after its backoff and dead-lettered at its attempt cap,
  /// and the retry runs both stages again (<see cref="_releasePreFanoutStages"/>), since what they wrote and decided
  /// was held for a commit that did not happen. The children are stored by the one commit that also deletes the
  /// composite's row, under ids derived from the composite's own (<see cref="CompositeChildIdentity"/>), so a retry
  /// stores them once.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/messaging/composite-events#pre-fanout-hook</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCompositeDefaultReceptorTests.cs</tests>
  private async Task<PreFanoutResult> _invokePreFanoutHookAsync(
      InboxWork work, IMessageEnvelope typedEnvelope, IReceptorInvoker? receptorInvoker, CancellationToken ct) {
    if (receptorInvoker is null) {
      return default;
    }
    var runtimeType = typedEnvelope.Payload.GetType();
    var hasPre = _receptorRegistry.HasReceptors(LifecycleStage.PreInboxInline, work.MessageType)
      || RuntimeHasReceptors(runtimeType, LifecycleStage.PreInboxInline);
    // #3427: a receptor with no [FireAt] handles the composite with the inline PostInbox stage, as it handles any
    // received message. The registry lists it at neither inline stage, so the stage is entered for it.
    var hasPost = _receptorRegistry.HasReceptors(LifecycleStage.PostInboxInline, work.MessageType)
      || RuntimeHasReceptors(runtimeType, LifecycleStage.PostInboxInline)
      || DefaultReceptorRegistration.Any(_runtimeReceptorRegistry, runtimeType);
    if (!hasPre && !hasPost) {
      return default;
    }

    var baseContext = new LifecycleExecutionContext {
      CurrentStage = LifecycleStage.PreInboxInline,
      EventId = null,
      StreamId = null,
      LastProcessedEventId = null,
      MessageSource = MessageSource.Inbox,
      AttemptNumber = work.Attempts,
      // #3427: both stages are awaited under the composite row's lease
      RunAllowance = new InlineRunAllowance(this, work.MessageId),
    };

    // Open the outbox collector (captures emitted events for the atomic commit) and the fan-out control
    // (lets the receptor impose a FanoutDirective) for the duration of the receptor invocation.
    using var collecting = DispatchOutboxCollector.BeginCollecting();
    using var controlling = DispatchFanoutControl.Begin();
    if (hasPre) {
      await receptorInvoker.InvokeAsync(typedEnvelope, LifecycleStage.PreInboxInline,
        baseContext, ct);
    }
    if (hasPost) {
      await receptorInvoker.InvokeAsync(typedEnvelope, LifecycleStage.PostInboxInline,
        baseContext with { CurrentStage = LifecycleStage.PostInboxInline, IsInboxHandling = true }, ct);
    }
    // A snapshot, and the collector is released with it: work a receptor started that outlives the hook is not part of
    // this commit, so a write it makes later goes through the outbox (#2944)
    var collected = collecting.Release();
    return new PreFanoutResult(
      collected.Count == 0 ? null : collected,
      controlling.Control.Directive);
  }

  /// <summary>Outcome of the composite pre-fanout hook: emitted outbox messages + any imposed directive.</summary>
  private readonly record struct PreFanoutResult(
    IReadOnlyList<OutboxMessage>? Outbox,
    FanoutDirective? Directive);

  private HandlerCommitRequest _buildCommitRequest(
      InboxWork work, int status,
      IReadOnlyList<InboxMessage>? newInboxMessages = null,
      IReadOnlyList<OutboxMessage>? newOutboxMessages = null)
    => new(
      HandlerId: work.MessageId,
      InstanceId: _instanceProvider.InstanceId,
      ServiceName: _instanceProvider.ServiceName,
      HostName: _instanceProvider.HostName,
      ProcessId: _instanceProvider.ProcessId,
      PartitionCount: _options.PartitionCount,
      InboxCompletion: new HandlerInboxCompletion(work.MessageId, status),
      NewOutboxMessages: newOutboxMessages,
      NewInboxMessages: newInboxMessages,
      DebugMode: _coordinatorOptions.DebugMode) {
      MessageType = work.MessageType,
    };

  // ============================================================
  // Lifecycle invocation (ported from legacy
  // WorkCoordinatorPublisherWorker._invokeInboxLifecycleStagesAsync)
  // ============================================================

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Lifecycle stage invocation requires the full set of stage descriptors + ambient context; bundling would obscure call-site intent.")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Lifecycle invocation handles the full detached-vs-inline branch matrix + receptor resolution + envelope reuse fallback; the branches are interrelated and splitting would force passing the typed envelope through helper boundaries.")]
  internal async Task<IReadOnlyList<OutboxMessage>?> InvokeInboxLifecycleStageAsync(
      InboxWork work,
      IMessageEnvelope? typedEnvelope,
      IReceptorInvoker? receptorInvoker,
      LifecycleStage detachedStage,
      LifecycleStage inlineStage,
      string stageName,
      CancellationToken cancellationToken,
      CancellationToken? detachedCancellationToken = null) =>
    (await _invokeInboxStagePairAsync(
      work, typedEnvelope, receptorInvoker, detachedStage, inlineStage, stageName, detachedCancellationToken, cancellationToken)).RefusalOutbox;

  /// <summary>
  /// How a stage pair ended: the refusal event a refusal at the inline PreInbox stage handed back (#2653), and whether
  /// the inline stage failed (#3364). A failed inline stage has already been reported to the failure channel.
  /// </summary>
  private readonly record struct InboxStageOutcome(IReadOnlyList<OutboxMessage>? RefusalOutbox, bool InlineFailed);

  /// <summary>
  /// Fires a stage pair: the detached stage fire-and-forget, the inline stage awaited. Says whether the inline stage
  /// failed, which decides the row's completion (#3364); a refusal and a detached failure are not that.
  /// </summary>
  /// <remarks>
  /// On the PostInbox pair a receptor with no <c>[FireAt]</c> runs with the inline stage (#3427), so it decides the
  /// completion too; the detached stage runs only the receptors attributed to it (<see cref="InboxHandlingReceptors"/>).
  /// </remarks>
  /// <docs>messaging/inbox-pattern</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerPostInboxRetryTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerDefaultReceptorRetryTests.cs</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Lifecycle stage invocation requires the full set of stage descriptors + ambient context; bundling would obscure call-site intent.")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Lifecycle invocation handles the full detached-vs-inline branch matrix + receptor resolution + envelope reuse fallback; the branches are interrelated and splitting would force passing the typed envelope through helper boundaries.")]
  private async Task<InboxStageOutcome> _invokeInboxStagePairAsync(
      InboxWork work,
      IMessageEnvelope? typedEnvelope,
      IReceptorInvoker? receptorInvoker,
      LifecycleStage detachedStage,
      LifecycleStage inlineStage,
      string stageName,
      CancellationToken? detachedCancellationToken,
      CancellationToken cancellationToken) {
    // Phase H step 9: detached lifecycle stages run fire-and-forget on a separate scheduler
    // and outlive the dispatch. They MUST NOT use the lease token — when the lease disposes
    // on dispatch completion, the still-running detached tasks would throw a first-chance OCE
    // each (production observed thousands of OCEs/sec on a consumer's service). With no token given they run on the
    // container's detached-stage token, which the host's stop cancels once their grace period has run out (#2683). The
    // worker's own stopping token would end them as the stop began. A default token once fell back to the lease, which
    // dropped every detached stage that went on after the dispatch returned (#2661).
    if (typedEnvelope is null || receptorInvoker is null) {
      return default;
    }
    // PostInbox is where this service handles the message, so ImmediateDetached fires once, after it,
    // and after no other stage (#1386): after the inline stage when a receptor without [FireAt] handles the
    // message there (#3427) or nothing detached runs, otherwise after the detached stage.
    var isHandlingStage = inlineStage == LifecycleStage.PostInboxInline;

    // Slice 4 of pump-then-process.md: gate by receptor registry. When the service has no
    // receptor registered for either the detached or inline form of this stage, skip the
    // scope creation, security context establishment, and Task.Run spawn entirely. Saves
    // pure overhead for cross-service event types in BFF-style services where many inbox
    // events flow through with no local handler. Null registries → legacy behavior (fire
    // unconditionally) for back-compat in test harnesses.
    //
    // CRITICAL: only gate stages the source generator actually populates — Pre/Post Inbox.
    // The static WhizbangReceptorRegistryQuery.HasReceptors returns false for unknown stages,
    // so a generic gate would silently SKIP PostAllPerspectives + PostLifecycle in production
    // (registry is injected by AddWhizbangWorkers). Tag-notification hooks would never fire
    // for cross-service events. Future generator extension can broaden this gate; for now
    // _isGatedStage explicitly enumerates the safe set.
    //
    // The gate consults BOTH registries:
    //   - <see cref="IReceptorRegistryQuery"/> covers compile-time-declared receptors via
    //     the source-generated WhizbangReceptorRegistryQuery static.
    //   - <see cref="IReceptorRegistry"/> covers runtime-registered receptors — both
    //     integration-test completion waits AND any production dynamic registrations.
    // Per IReceptorRegistry.GetReceptorsFor's contract, the runtime registry already
    // concatenates compile-time + runtime entries, so OR-ing the two sources here is the
    // authoritative "is anyone listening at this stage" check. Without the runtime branch
    // the gate would silently skip runtime-registered receptors (the integration-test
    // PreInboxDetached failure on a consumer's service was this exact bug).
    var runtimeMessageType = typedEnvelope.Payload?.GetType();
    var hasDetached = !_isGatedStage(detachedStage)
      || _receptorRegistry.HasReceptors(detachedStage, work.MessageType)
      || RuntimeHasReceptors(runtimeMessageType, detachedStage);
    var hasInline = !_isGatedStage(inlineStage)
      || _receptorRegistry.HasReceptors(inlineStage, work.MessageType)
      || RuntimeHasReceptors(runtimeMessageType, inlineStage);
    // #3427: a receptor with no [FireAt] handles the message with the inline stage, before the row's completion is
    // queued, so its failure leaves the row to be retried. The registry lists it at the detached stage, which then runs
    // only the receptors attributed to it; with none of those nothing detached is started at all.
    var defaultsHandleInline = isHandlingStage && DefaultReceptorRegistration.Any(_runtimeReceptorRegistry, runtimeMessageType);
    if (defaultsHandleInline) {
      hasInline = true;
      hasDetached = InboxHandlingReceptors.HasDetached(_runtimeReceptorRegistry, runtimeMessageType!);
    }
    if (!hasDetached && !hasInline) {
      return default;
    }

    IReadOnlyList<OutboxMessage>? refusalOutbox = null;
    try {
      var lifecycleContext = new LifecycleExecutionContext {
        CurrentStage = detachedStage,
        EventId = null,
        StreamId = null,
        LastProcessedEventId = null,
        MessageSource = MessageSource.Inbox,
        AttemptNumber = work.Attempts,
        // #2273: a repaired child the fan-out proved never handled runs only its [RunOnRepair] receptors.
        IsRepair = work.Envelope.Repaired,
        IsInboxHandling = isHandlingStage
      };

      // Slice 16: only spawn the detached fire-and-forget when a receptor is actually registered
      // for the detached stage. Without this guard, every message creates an extra DI scope +
      // Task.Run for a stage where nothing will fire — pure overhead.
      if (hasDetached) {
        // 2026-06: use Task.Run (pooled). TaskCreationOptions.LongRunning was originally
        // added to avoid CI ThreadPool starvation during PerspectiveWorker drain churn,
        // but in production it spawns a dedicated OS thread per inbox message — observed
        // throughput collapse on a consumer's service (10 msg/min vs target 1000s/min) traced here.
        // If pool starvation comes back, fix it at the host via ThreadPool.SetMinThreads.
        DetachedWork.Track(Task.Run(async () => {
          // Flows the dispatch's security context, but not its unit of work or its reads (#2944)
          DispatchOutboxCollector.ClearForDetachedWork();
          var detachedCt = CancellationToken.None;
          try {
            // Fresh DI scope is required (detached body outlives the dispatch scope; needs
            // its own DbContext etc.). But we do NOT re-establish security context: the
            // outer dispatch scope's EstablishFullContextAsync call set the static
            // AsyncLocal accessors (ScopeContextAccessor + MessageContextAccessor),
            // which flow into Task.Run continuations via ExecutionContext by default.
            // Re-establishing wastes a security-extractor round-trip and (with DB-backed
            // extractors) competes for connections with the actual dispatch path.
            await using var detachedScope = _scopeFactory.CreateAsyncScope();
            detachedCt = detachedCancellationToken ?? DetachedStageCancellation.HostStopping(detachedScope.ServiceProvider);
            var detachedInvoker = detachedScope.ServiceProvider.GetService<IReceptorInvoker>();
            if (detachedInvoker is null) {
              return;
            }
            var ctx = lifecycleContext with { CurrentStage = detachedStage };
            await detachedInvoker.InvokeAsync(typedEnvelope, detachedStage, ctx, detachedCt);
            // After the handler: a default receptor is the handler and runs inline, so the inline stage starts it (#3427)
            if (isHandlingStage && !defaultsHandleInline) {
              await _invokeImmediateDetachedAsync(detachedInvoker, typedEnvelope, ctx, work.MessageId, detachedCt);
            }
          } catch (OperationCanceledException) when (detachedCt.IsCancellationRequested) {
            LogDetachedStageStopped(_logger, stageName + "Detached", work.MessageId);
          } catch (Exception ex) when (CommandRefusal.Find(ex) is { } refused) {
            // #2653: a refusal is the message's outcome. Its completion is queued once the inline stages have run;
            // routing it to the failure channel would race that completion and retry a refused command.
            _endRefusalRaisedOutsideTheInvoker(work, typedEnvelope, stageName + "Detached", refused);
          } catch (Exception ex) {
            _logLifecycleError(work.MessageId, stageName + "Detached", ex);
            // Slice 7 of release/v0.645.0-alpha.1 — mirrors Slice 1's outbox fix:
            // route the lifecycle exception through IFailureChannel so
            // process_inbox_failures populates wh_inbox.error with the full
            // ex.ToString(). Without this, inbox lifecycle faults retried forever
            // silently — identical to a production outbox bug, different worker.
            await _failureChannel.EnqueueAsync(WorkCategory.Inbox, new MessageFailure {
              MessageId = work.MessageId,
              CompletedStatus = work.Status,
              Error = $"Lifecycle stage {stageName}Detached failed: {ex}",
              Reason = ClassifyHandlerFailure(ex),
            }, detachedCt);
          }
          // Started without a token: a stage the stop ends still runs its body, which logs that it did not finish
        }, CancellationToken.None));
      }

      // Inline: blocks until complete
      if (hasInline) {
        // #3427: the inline stage is awaited under the row's lease, so it may state how long its receptors need
        lifecycleContext = lifecycleContext with { CurrentStage = inlineStage, RunAllowance = new InlineRunAllowance(this, work.MessageId) };
        // #2653: a refusal at the inline PreInbox stage hands its refusal event back here, for the row's completion
        using (var capture = inlineStage == LifecycleStage.PreInboxInline ? CommandRefusal.BeginCapture() : default) {
          await receptorInvoker.InvokeAsync(typedEnvelope, inlineStage, lifecycleContext, cancellationToken);
          refusalOutbox = capture.Messages;
        }
        if (isHandlingStage && (!hasDetached || defaultsHandleInline)) {
          // ImmediateDetached is never part of the inbox unit of work (#1393): it starts after the handler, in its
          // own scope, and its failure is logged without failing the message
          DetachedWork.Track(_runImmediateDetachedAsync(typedEnvelope, lifecycleContext, work.MessageId, detachedCancellationToken));
        }
      }
    } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
      // A stage interrupted by shutdown is not a message that failed — it never finished being
      // tried. Routing it to the failure channel below would stamp wh_inbox.error with a
      // TaskCanceledException and burn an attempt against the poison bound on a message no
      // receptor rejected; enough restarts would quarantine healthy traffic. The partition
      // consumer catches this and ends its loop, leaving the row for the next claim cycle.
      throw;
    } catch (Exception ex) when (CommandRefusal.Find(ex) is { } refused) {
      // #2653: an invoker that let a refusal out still ends it as a refusal, never as a failure that retries it
      _endRefusalRaisedOutsideTheInvoker(work, typedEnvelope, stageName, refused);
    } catch (Exception ex) {
      _logLifecycleError(work.MessageId, stageName, ex);
      // Slice 7 of release/v0.645.0-alpha.1 — mirrors Slice 1's outbox fix:
      // route the lifecycle exception through IFailureChannel so
      // process_inbox_failures populates wh_inbox.error with the full
      // ex.ToString(). Without this, inbox lifecycle faults retried forever
      // silently — identical to a production outbox bug, different worker.
      await _failureChannel.EnqueueAsync(WorkCategory.Inbox, new MessageFailure {
        MessageId = work.MessageId,
        CompletedStatus = work.Status,
        Error = $"Lifecycle stage {stageName} failed: {ex}",
        Reason = ClassifyHandlerFailure(ex),
      }, cancellationToken);
      return new InboxStageOutcome(RefusalOutbox: null, InlineFailed: true);
    }
    return new InboxStageOutcome(refusalOutbox, InlineFailed: false);
  }

  /// <summary>
  /// Ends a refusal that reached the worker instead of ending in the receptor invoker (#2653), as the invoker would have
  /// ended it: nothing goes to the failure channel, so the row completes, and no later stage handles the message.
  /// </summary>
  /// <docs>fundamentals/receptors/command-refusal#one-classifier</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDispatchWorkerCommandRefusalTests.cs</tests>
  private void _endRefusalRaisedOutsideTheInvoker(InboxWork work, IMessageEnvelope typedEnvelope, string stageName, CommandRefusedException refused) {
    CommandRefusal.MarkRefused(typedEnvelope, refused);
    LogInboxStageRefused(_logger, work.MessageId, work.MessageType, stageName, refused.Code, refused.Reason);
  }

  /// <summary>
  /// Stops the worker, then waits for the detached lifecycle stages it started: the host stops the services registered
  /// before this one (the failure flush among them) and disposes the container only after this returns (#1721).
  /// </summary>
  /// <param name="cancellationToken">The host's stop deadline.</param>
  public override async Task StopAsync(CancellationToken cancellationToken) {
    await base.StopAsync(cancellationToken).ConfigureAwait(false);
    await DetachedWork.DrainAsync(cancellationToken).ConfigureAwait(false);
  }

  // ImmediateDetached after the inline handler, in a scope of its own, when the PostInboxDetached task does not run it
  private Task _runImmediateDetachedAsync(IMessageEnvelope envelope, LifecycleExecutionContext context, Guid messageId,
      CancellationToken? detachedCt) =>
    Task.Run(async () => {
      await using var scope = _scopeFactory.CreateAsyncScope();
      if (scope.ServiceProvider.GetService<IReceptorInvoker>() is { } invoker) {
        await _invokeImmediateDetachedAsync(invoker, envelope, context, messageId,
          detachedCt ?? DetachedStageCancellation.HostStopping(scope.ServiceProvider));
      }
    }, CancellationToken.None);

  // A detached stage never fails the message (#1393): its exception is logged, not routed to the failure channel
  private async Task _invokeImmediateDetachedAsync(IReceptorInvoker invoker, IMessageEnvelope envelope,
      LifecycleExecutionContext context, Guid messageId, CancellationToken detachedCt) {
    try {
      await invoker.InvokeAsync(envelope, LifecycleStage.ImmediateDetached,
        context with { CurrentStage = LifecycleStage.ImmediateDetached }, detachedCt);
    } catch (OperationCanceledException) when (detachedCt.IsCancellationRequested) {
      LogDetachedStageStopped(_logger, nameof(LifecycleStage.ImmediateDetached), messageId);
    } catch (Exception ex) {
      _logLifecycleError(messageId, nameof(LifecycleStage.ImmediateDetached), ex);
    }
  }

  /// <summary>
  /// True when the lifecycle stage is one the source-generated WhizbangReceptorRegistryQuery
  /// actually emits entries for. Stages outside this set return false unconditionally from
  /// HasReceptors, so the gate must NOT consult the registry for them — see the gate site
  /// in <see cref="InvokeInboxLifecycleStageAsync"/> for the failure mode.
  /// </summary>
  private static bool _isGatedStage(LifecycleStage stage) =>
    stage is LifecycleStage.PreInboxDetached
          or LifecycleStage.PreInboxInline
          or LifecycleStage.PostInboxDetached
          or LifecycleStage.PostInboxInline;

  /// <summary>
  /// Whether any receptor was registered at runtime for this message type at this stage. Internal
  /// so the unresolved-type answer can be asserted directly; the callers pass a type that a wire
  /// name may not have resolved to.
  /// </summary>
  internal bool RuntimeHasReceptors(Type? messageType, LifecycleStage stage) {
    if (messageType is null) {
      return false;
    }
    return _runtimeReceptorRegistry.GetReceptorsFor(messageType, stage).Count > 0;
  }

  // ============================================================
  // Logging
  // ============================================================

  [LoggerMessage(EventId = 71, Level = LogLevel.Warning,
    Message = "Composite '{CompositeType}' expanded to {ChildCount} child row(s), exceeding this "
            + "consumer's budget of {Budget} (would need {Chunks} steps). Expansion happens AFTER "
            + "admission control, so one accepted message added this many inbox rows — every "
            + "downstream bound (claim window, outstanding budget, lease sizing) is calibrated in "
            + "rows and cannot see it coming.")]
  static partial void LogCompositeExceedsConsumerBudget(
    ILogger logger, string compositeType, int childCount, int budget, int chunks);

  [LoggerMessage(EventId = 91, Level = LogLevel.Warning,
    Message = "Composite {CompositeMessageId} carried {Count} event(s) of this service's own types attributed to origin {Origin}, " +
              "which only received them (first {EventId}, {EventType}); they were refused and not stored: this service's own " +
              "events are never stored as another service's (#3246)")]
  static partial void LogReturnedOwnEventsRefused(ILogger logger, int count, Guid compositeMessageId, Guid origin, Guid eventId, string eventType);

  [LoggerMessage(EventId = 86, Level = LogLevel.Warning,
    Message = "Redelivery bundle {CompositeMessageId} names origin {BundleOrigin}, which does not own the type of {Count} of its " +
              "event(s); they are stored under their owner with no origin sequence, and are not reconciled under {BundleOrigin} (#2116)")]
  static partial void LogRedeliveredChildrenReattributed(ILogger logger, int count, Guid compositeMessageId, Guid bundleOrigin);

  [LoggerMessage(EventId = 87, Level = LogLevel.Warning,
    Message = "Redelivery bundle from origin {BundleOrigin}: the ownership map could not be read, so every child keeps the " +
              "bundle's origin; one stored under the wrong origin is corrected later by the misattributed-origin correction")]
  static partial void LogBundleOwnershipUnavailable(ILogger logger, Guid bundleOrigin, Exception exception);

  [LoggerMessage(EventId = 88, Level = LogLevel.Warning,
    Message = "Redelivery bundle {BundleId}: the handled ledger could not be read, so none of its {ChildCount} repaired " +
              "events can be proven never handled; each is stored state only and runs no receptor")]
  static partial void LogHandledLedgerUnavailable(ILogger logger, Guid bundleId, int childCount, Exception exception);

  [LoggerMessage(EventId = 89, Level = LogLevel.Information,
    Message = "Inbox message {MessageId} ({MessageType}) was refused at {Stage} ({Code}): {Reason}. It completes without a retry")]
  static partial void LogInboxStageRefused(ILogger logger, Guid messageId, string messageType, string stage, string code, string reason);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "InboxDispatchWorker started: maxInboxAttempts={MaxInboxAttempts}")]
  static partial void LogStarted(ILogger logger, int maxInboxAttempts);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "InboxDispatchWorker stopped")]
  static partial void LogStopped(ILogger logger);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "InboxDispatchWorker disabled via options — dispatch loop skipped")]
  static partial void LogDisabled(ILogger logger);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "InboxDispatchWorker dispatch failed for message {MessageId}; routing to failure channel")]
  static partial void LogDispatchError(ILogger logger, Guid messageId, Exception ex);

  [LoggerMessage(EventId = 78, Level = LogLevel.Warning,
    Message = "InboxDispatchWorker could not renew the leases of {Count} held inbox row(s); they lapse at their current expiry "
            + "unless the next pass renews them, and a lapsed row is re-claimed with another attempt charged")]
  static partial void LogHeldRenewalFailed(ILogger logger, int count, Exception ex);

  [LoggerMessage(EventId = 79, Level = LogLevel.Warning,
    Message = "Inbox message {MessageId} ({MessageType}) used all {Renewals} lease renewal(s) it is allowed here; {Consequence}")]
  static partial void LogHeldLeaseLapsed(ILogger logger, Guid messageId, string messageType, int renewals, string consequence);

  [LoggerMessage(EventId = 80, Level = LogLevel.Warning,
    Message = "InboxDispatchWorker: {Count} more held inbox row(s) used all their lease renewals in this pass and are not logged individually")]
  static partial void LogHeldLeaseLapsesSummarized(ILogger logger, int count);

  [LoggerMessage(EventId = 81, Level = LogLevel.Warning,
    Message = "InboxDispatchWorker could not release {Count} never-dispatched inbox row(s) whose renewals ran out; their leases lapse "
            + "and the next claim charges each an attempt it did not use")]
  static partial void LogLapsedReleaseFailed(ILogger logger, int count, Exception ex);

  [LoggerMessage(EventId = 83, Level = LogLevel.Warning,
    Message = "Inbox message {MessageId} is no longer held by this instance: its lease was not renewed because another instance "
            + "has claimed it since this instance's lease lapsed, or it has completed. It is not dispatched here again")]
  static partial void LogHeldRowNoLongerHeld(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 84, Level = LogLevel.Warning,
    Message = "InboxDispatchWorker: {Count} more held inbox row(s) were not renewed in this pass because this instance no longer "
            + "holds them, and are not logged individually")]
  static partial void LogHeldRowsNoLongerHeldSummarized(ILogger logger, int count);

  [LoggerMessage(EventId = 82, Level = LogLevel.Debug,
    Message = "InboxDispatchWorker skipped a copy of inbox message {MessageId}: the row is already dispatching, committing, or no longer held here")]
  static partial void LogCopyNotHeldSkipped(ILogger logger, Guid messageId);

  // EventId 5 (a dead letter, at Warning) is retired: every dead letter is the DeadLetterLog record (#1901).

  [LoggerMessage(EventId = 29, Level = LogLevel.Information,
    Message = "InboxDispatchWorker discarded {MessageId} ({MessageType}): its subsystem is disabled on this host — "
            + "completed without dispatch; leftovers of a disabled subsystem would otherwise retry forever against no handler")]
  static partial void LogDisabledSubsystemDiscarded(ILogger logger, Guid messageId, string messageType);

  [LoggerMessage(EventId = 28, Level = LogLevel.Information,
    Message = "InboxDispatchWorker dead-letter move for {MessageId}: source row already gone (idempotent no-op) — "
            + "treated as terminal; a burst of these is the signature of the same message being fed twice")]
  static partial void LogDeadLetterRowAlreadyGone(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "InboxDispatchWorker IDeadLetterStore.MoveAsync failed for {MessageId} — falling back to legacy mark-Published path")]
  static partial void LogDeadLetterStoreFailed(ILogger logger, Guid messageId, Exception ex);

  [LoggerMessage(EventId = 11, Level = LogLevel.Warning,
    Message = "InboxDispatchWorker DROPPED control-plane message {MessageId} ({MessageType}) after {Attempts} attempt(s); "
              + "last cause: {LastCause}; last error: {LastError}. Control-plane traffic is re-emitted on its own cadence "
              + "and is never durably dead-lettered, so this line is the only record of why it failed.")]
  static partial void LogControlPlaneDropped(ILogger logger, Guid messageId, string messageType, int attempts, string lastCause, string lastError);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "InboxDispatchWorker lifecycle '{Stage}' failed for message {MessageId} (continuing)")]
  static partial void LogLifecycleError(ILogger logger, Guid messageId, string stage, Exception ex);

  [LoggerMessage(EventId = 85, Level = LogLevel.Warning,
    Message = "Inbox message {MessageId} ({MessageType}) was not handled: a receptor interceptor denied it with DeniedAction.{Action}. Reason: {Reason}")]
  static partial void LogReceptorDenied(ILogger logger, Guid messageId, string messageType, DeniedAction action, string reason);

  [LoggerMessage(EventId = 76, Level = LogLevel.Warning,
    Message = "InboxDispatchWorker could not deserialize the payload of message {MessageId} ({MessageType}), which a retry will not change; "
            + "dead-lettering the row with its body instead of completing it")]
  static partial void LogUndeserializablePayload(ILogger logger, Guid messageId, string messageType, Exception ex);

  [LoggerMessage(EventId = 77, Level = LogLevel.Error,
    Message = "InboxDispatchWorker could not dead-letter undeserializable message {MessageId}; failing the row instead so it keeps its body "
            + "and the attempts bound governs it, never completing it")]
  static partial void LogUndeserializableDeadLetterFailed(ILogger logger, Guid messageId, Exception ex);

  [LoggerMessage(EventId = 74, Level = LogLevel.Error, Message = "InboxDispatchWorker lifecycle '{Stage}' failed for message {MessageId} (continuing): the payload could not be deserialized, which a retry will not change")]
  static partial void LogLifecycleDeserializationError(ILogger logger, Guid messageId, string stage, Exception ex);

  /// <summary>
  /// The "(continuing)" swallow's log line: a Warning for a receptor that threw, since the message
  /// is retried and the receptor is the consumer's; an Error when the cause is deserialization,
  /// since a payload that did not deserialize will not deserialize on the retry either.
  /// </summary>
  private void _logLifecycleError(Guid messageId, string stage, Exception ex) {
    if (Whizbang.Core.Perspectives.StoredFormUnreadable.TryClassify(ex, out _)) {
      LogLifecycleDeserializationError(_logger, messageId, stage, ex);
    } else {
      LogLifecycleError(_logger, messageId, stage, ex);
    }
  }

  [LoggerMessage(EventId = 90, Level = LogLevel.Information,
    Message = "Detached lifecycle stage {Stage} for message {MessageId} did not finish: the host is stopping")]
  private static partial void LogDetachedStageStopped(ILogger logger, string stage, Guid messageId);

  [LoggerMessage(EventId = 26, Level = LogLevel.Warning, Message = "InboxDispatchWorker composite fan-out failed for message {MessageId}: {Reason} — {Detail}; dead-lettering composite row")]
  static partial void LogCompositeFanoutFailed(ILogger logger, Guid messageId, string reason, string? detail);

  [LoggerMessage(EventId = 72, Level = LogLevel.Warning,
    Message = "Composite {MessageId} expanded to {ChildCount} child row(s) but no IWorkCoordinator is registered in the dispatch scope; "
            + "the expansion is queued on the batched commit channel instead of committed here. Until that commit lands the composite row "
            + "stays leased and pending, so a re-offer can expand it again (the derived child ids make that a repeat at the key, not a copy).")]
  static partial void LogCompositeCommitWithoutCoordinator(ILogger logger, Guid messageId, int childCount);

  [LoggerMessage(EventId = 73, Level = LogLevel.Warning,
    Message = "Composite {MessageId} expanded to {ChildCount} child row(s) but the commit failed; the row is failed and retried "
            + "with backoff, where the same child ids are derived again and the store absorbs the repeat, and it is dead-lettered "
            + "once its attempts pass MaxInboxAttempts.")]
  static partial void LogCompositeCommitFailed(ILogger logger, Guid messageId, int childCount, Exception ex);

  [LoggerMessage(EventId = 30, Level = LogLevel.Information,
    Message = "InboxDispatchWorker discarded re-delivery bundle {MessageId} ({CompositeType}) without fan-out: RepairMode is ReportOnly, so this consumer folds in no repair")]
  static partial void LogRepairBundleDiscarded(ILogger logger, Guid messageId, string compositeType);

  // Dispatch-checkpoint diagnostics for the "inbox rows never advance past
  // status=Stored with zero exception logs" failure class. At Debug so
  // operators can opt in via Serilog override; quiet by default to keep the
  // per-event log volume bounded under load.
  [LoggerMessage(EventId = 19, Level = LogLevel.Debug,
    Message = "DIAG[0] _processOneInnerAsync entered: message={MessageId} type={MessageType} attempts={Attempts}")]
  static partial void LogDiagProcessOneEntered(ILogger logger, Guid messageId, string messageType, int attempts);

  [LoggerMessage(EventId = 25, Level = LogLevel.Debug,
    Message = "DIAG[SKIP] discard policy short-circuited: message={MessageId} type={MessageType}")]
  static partial void LogDiagSkipBranch(ILogger logger, Guid messageId, string messageType);

  [LoggerMessage(EventId = 20, Level = LogLevel.Debug,
    Message = "DIAG[1] dispatch lambda entered: message={MessageId}")]
  static partial void LogDiagLambdaEntered(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 21, Level = LogLevel.Debug,
    Message = "DIAG[2] security context established: message={MessageId}")]
  static partial void LogDiagSecurityEstablished(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 22000, Level = LogLevel.Warning,
    Message = "InboxDispatchWorker EstablishFullContextAsync timed out for {MessageId} after {TimeoutSeconds}s — IMessageSecurityContextProvider implementation hung; routing to failure channel with Reason=SecurityContextEstablishmentFailure")]
  static partial void LogInboxSecurityContextTimedOut(ILogger logger, Guid messageId, int timeoutSeconds);

  [LoggerMessage(EventId = 22, Level = LogLevel.Debug,
    Message = "DIAG[3] PreInbox lifecycle returned: message={MessageId}")]
  static partial void LogDiagPreInboxReturned(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 23, Level = LogLevel.Debug,
    Message = "DIAG[4] commit enqueued: message={MessageId} status={Status}")]
  static partial void LogDiagCommitEnqueued(ILogger logger, Guid messageId, int status);

  [LoggerMessage(EventId = 24, Level = LogLevel.Debug,
    Message = "DIAG[5] PostInbox lifecycle returned: message={MessageId}")]
  static partial void LogDiagPostInboxReturned(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 75, Level = LogLevel.Warning,
    Message = "InboxDispatchWorker MaxConcurrentDispatch={Configured} exceeds WorkCoordinatorGate.MaxConcurrent={GateMaxConcurrent}; clamped to {EffectivePartitionCount}. Extra dispatch consumers would idle in the gate queue without delivering throughput. Either raise the gate (WorkCoordinatorGate.FromPoolSize, NpgsqlConfig MaxPoolSize) or lower MaxConcurrentDispatch to match.")]
  static partial void LogPartitionCountClamped(ILogger logger, int configured, int effectivePartitionCount, int gateMaxConcurrent);

  /// <summary>
  /// Asks the discard policy whether an inbox row should be short-circuited because
  /// no current consumer exists for its message type. When the policy says discard,
  /// records the skip telemetry (Information log + OTel counter) and returns
  /// <c>true</c>; the caller marks the row terminal and skips the lease/dispatch
  /// machinery. Returns <c>false</c> (legacy behaviour) when no policy is wired.
  /// </summary>
  /// <remarks>
  /// Internal-static for unit testability without spinning up the full worker. The transports no longer skip a
  /// message with no local consumer on receive (#1720): it is stored, and this gate decides the skip after storage.
  /// The discard reason here is <see cref="MessageDiscardReason.RegistryChanged"/>, which logs at Information so
  /// rolling-deploy drift is visible without being noisy.
  /// </remarks>
  internal static bool ShouldSkipInbox(
      IMessageDiscardPolicy discardPolicy,
      string messageType,
      Guid messageId) {
    if (string.IsNullOrEmpty(messageType)) {
      return false;
    }
    var decision = discardPolicy.EvaluateInbox(messageType);
    if (!decision.ShouldDiscard) {
      return false;
    }
    discardPolicy.RecordDiscard(
      gate: MessageDiscardGate.Inbox,
      decision: decision,
      payloadClrType: messageType,
      additionalTags: new Dictionary<string, object?> { ["message_id"] = messageId });
    return true;
  }
}

/// <summary>Configuration for <see cref="InboxDispatchWorker"/>.</summary>
/// <docs>fundamentals/work-coordinator/configuration-reference</docs>
public sealed class InboxDispatchWorkerOptions {
  /// <summary>
  /// Killswitch. Set to <c>false</c> to disable the dispatch loop entirely. Default <c>true</c>.
  /// </summary>
  public bool Enabled { get; set; } = true;

  /// <summary>
  /// Dead-letter threshold. Total number of attempts permitted before terminal commit. When set,
  /// work whose <see cref="InboxWork.Attempts"/> exceeds this value (i.e., we're entering the
  /// (N+1)<sup>th</sup> attempt where N = MaxInboxAttempts) is committed with a terminal status
  /// instead of being re-processed. Attempts are one-based: <c>Attempts == 1</c> on the first
  /// attempt, <c>Attempts == N</c> on the Nth. So <c>MaxInboxAttempts = 3</c> permits 3 attempts
  /// total; the 4th claim's dispatch dead-letters.
  /// </summary>
  /// <remarks>
  /// Default <c>10</c> (v0.502 change). Prior versions defaulted to <c>null</c> = no limit,
  /// which let permanently-failing handlers retry forever and accumulated wh_inbox row counts
  /// indefinitely. Set to <c>null</c> explicitly to restore the prior infinite-retry behavior.
  /// </remarks>
  public int? MaxInboxAttempts { get; set; } = 10;

  /// <summary>
  /// Modulo partition count carried into <see cref="HandlerCommitRequest"/>. Default 10000.
  /// </summary>
  public int PartitionCount { get; set; } = 10_000;

  /// <summary>
  /// Children one composite expansion may add to this consumer's inbox before it is reported
  /// (default 5000). Zero disables the check entirely.
  /// </summary>
  /// <remarks>
  /// Distinct from a composite's own <c>MaxInnerEventsAllowed</c>, which the MESSAGE declares —
  /// a composite carrying a hundred thousand inner events simply declares a cap that large and
  /// passes. This is the CONSUMER's bound on what it will absorb in one step.
  /// </remarks>
  public int MaxCompositeChildrenPerExpansion { get; set; } = 5000;

  /// <summary>
  /// Whether exceeding <see cref="MaxCompositeChildrenPerExpansion"/> dead-letters the composite
  /// (default false — report only).
  /// </summary>
  /// <remarks>
  /// Off by default because enforcing it changes delivery for workloads that function today.
  /// Reporting is always on, since the absence of any signal at expansion is what made an inbox
  /// growing by tens of thousands of rows per minute impossible to attribute from its own logs.
  /// When enabled the composite is dead-lettered, which is recoverable, rather than discarded.
  /// </remarks>
  public bool EnforceCompositeExpansionBudget { get; set; }

  /// <summary>
  /// Slice 14: number of parallel internal dispatch consumers. Same-stream messages always
  /// route to the same consumer (stream-affinity hash partitioning) so per-stream FIFO is
  /// preserved; different-stream messages parallelize across the N consumers. Default 8.
  /// <para>
  /// Sized for typical per-message dispatch cost on a saga consumer (~150-250 ms at the time
  /// slice 14 shipped). Set to 1 to restore the pre-slice-14 single-consumer behavior. Higher
  /// values trade ThreadPool fan-out for less inbox queue depth under burst load.
  /// </para>
  /// </summary>
  public int MaxConcurrentDispatch { get; set; } = 8;

  /// <summary>
  /// Timeout for the per-message <c>SecurityContextHelper.EstablishFullContextAsync</c>
  /// call. When the consumer-side <see cref="Whizbang.Core.Security.IMessageSecurityContextProvider"/>
  /// hangs longer than this, the worker cancels the call, enqueues a
  /// <see cref="MessageFailure"/> with
  /// <see cref="MessageFailureReason.SecurityContextEstablishmentFailure"/>, and
  /// proceeds to the next message. Default 10 s. Set to 0 to disable.
  /// </summary>
  /// <remarks>
  /// Mirror of <see cref="OutboxDrainWorkerOptions"/>.SecurityContextTimeoutSeconds.
  /// See operations/dead-letter-queue/internal-dlq for the production incident that
  /// motivated this safeguard.
  /// </remarks>
  /// <docs>operations/dead-letter-queue/internal-dlq</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/SecurityContextTimeoutTests.cs:InboxDispatchWorker_SecurityContextHangs_TimesOutAndEnqueuesFailureAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/SecurityContextTimeoutTests.cs:OutboxDrainWorker_SecurityContextHangs_TimesOutAndEnqueuesFailureAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerGapTests.cs:OutboxDrainWorkerOptions_Defaults_MatchDocumentedValuesAsync</tests>
  public int SecurityContextTimeoutSeconds { get; set; } = 10;
}
