// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.Tracing;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Workers;

/// <summary>
/// Background worker that processes perspective cursors using IWorkCoordinator.
/// Polls for event store streams with new events since last checkpoint,
/// invokes perspectives, and tracks checkpoint progress per stream.
/// Uses lease-based coordination for reliable perspective processing across instances.
/// </summary>
/// <docs>operations/workers/perspective-worker</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerCoverageTests.cs:Worker_WithWork_TransitionsToActiveAndFiresEventAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStrategyTests.cs:PerspectiveWorker_WithInstantStrategy_ReportsImmediately_Async</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathChannelTests.cs:Worker_NormalPathWithoutCoordinator_FiresPostLifecycleFallbackAndDetachedStagesAsync</tests>
#pragma warning disable S107 // Constructor uses DI injection — many parameters are idiomatic
public partial class PerspectiveWorker(
  IServiceInstanceProvider instanceProvider,
  IServiceScopeFactory scopeFactory,
  IOptions<PerspectiveWorkerOptions> options,
  IOptionsMonitor<TracingOptions> tracingOptions,
  IPerspectiveCompletionStrategy completionStrategy,
  IEventTypeProvider eventTypeProvider,
  IPerspectiveSyncSignaler syncSignaler,
  ISyncEventTracker syncEventTracker,
  ILogger<PerspectiveWorker> logger,
  IPerspectiveSnapshotStore snapshotStore,
  IPerspectiveStreamLocker streamLocker,
  IOptions<PerspectiveStreamLockOptions> streamLockOptions,
  IOptions<PerspectiveStreamAffinityOptions> streamAffinityOptions,
  IProcessedEventCacheObserver processedEventCacheObserver,
  IWorkChannelWriter workChannelWriter,
  IOptions<PerspectiveRewindOptions> rewindOptions,
  IPerspectiveChannelWriter perspectiveChannelWriter,
  IPerspectiveCompletionChannel perspectiveCompletionChannel,
  IFailureChannel failureChannel,
  ILeaseRenewalChannel leaseRenewalChannel,
  IPerspectiveDrainChannel perspectiveDrainChannel,
  IOptions<LeaseHandleOptions> leaseHandleOptions,
  IOptions<LeaseRenewalWorkerOptions> leaseRenewalOptions,
  // v0.502 slice C.4c — pre-apply dead-letter wiring. When all three are present and the
  // worker observes a wh_perspective_events row whose attempts exceed
  // PerspectiveWorkerOptions.MaxPerspectiveEventAttempts, it moves the row into
  // wh_dead_letters before deserialization + apply runs. Null is the legacy path
  // (no DLQ; rows continue to accumulate, matching v0.501 behavior).
  IDeadLetterStore deadLetterStore,
  IGenerationProvider generationProvider,
  // Slice 7a — when the multiplexed NOTIFY listener is wired, the perspective
  // signal fires on every wh_perspective_events insert. Subscribing here moves
  // PerspectiveWorker off the 250 ms-default poll loop and onto burst-driven
  // wake. The safety-net poll cadence (NotifyHealthyPollingIntervalMilliseconds,
  // default 30 s) still backstops missed signals.
  Whizbang.Core.Notifications.IWorkNotificationListener perspectiveNotificationListener,
  // Optional, defaulted below: with none supplied the width is the configured option exactly,
  // so adopting the seam changes no scheduling behavior.
  [FromKeyedServices(PerspectiveWorker.GOVERNOR_KEY)] Whizbang.Core.Execution.IConcurrencyGovernor governor,
  PerspectiveMetrics? metrics = null,
  TimeProvider? timeProvider = null,
  LifecycleCoordinatorMetrics? coordinatorMetrics = null,
  RecentlyProcessedEventCache? recentlyProcessedEventCache = null,
  Whizbang.Core.Observability.DeadLetterMetrics? deadLetterMetrics = null,
  // Renewal enqueues (ILeaseRenewalChannel) are filtered by the flush against this registry —
  // an id with no registered LeaseHandle is silently skipped. The collective sink registers its
  // leased work rows here so per-batch renewals actually land (mirrors OutboxPublishWorker).
  LeaseRegistry? leaseRegistry = null,
  // Drain measurement for the claim loop's outstanding budget. Perspective rows are leased
  // and charge attempts like any other work, so the budget counts them — and a work kind
  // that is counted but never measured drags the drain rate down and throttles a healthy
  // service.
  WorkCompletionMeter? completionMeter = null,
  Whizbang.Core.Messaging.WorkCoordinatorGate? gate = null,
  // Collective meters (#738): received, applied and skipped at the sink, since an applied collective
  // leaves no row behind to count.
  Whizbang.Core.Observability.CompositeMetrics? compositeMetrics = null,
  // A row a perspective could not read is remembered once per perspective and stream, so the
  // error fires once and the health endpoint can count it; the rows themselves are parked in the
  // database through the failure channel. Null gets a private registry: the announcement still
  // happens once, only the health endpoint does not see it.
  Whizbang.Core.Perspectives.StoredFormFailureRegistry? storedFormFailures = null,
  // The level a dead-lettered event's record is logged at (#1901); null logs it at Error.
  DeadLetterLoggingOptions? deadLetterLogging = null,
  // When a run of transient database failures escalates to one Error, and its recovery line (#1986); null takes the
  // defaults.
  DatabaseFailureEscalationOptions? databaseFailureEscalation = null
) : BackgroundService, Whizbang.Core.Startup.IStartAbandonedObserver, IPartitionHandoverParticipant {
#pragma warning restore S107
  private const string METRIC_TAG_PERSPECTIVE_NAME = "perspective_name";
  private const string METRIC_TAG_REASON = "reason";

  /// <summary>
  /// The detached lifecycle stages this worker started and that are still running. Its stop waits for them, so they finish
  /// while the services they resolve are still alive (#1721). Replaces a bag that only tests ever drained.
  /// </summary>
  internal DetachedLifecycleWork DetachedWork { get; } = new();
  private readonly Whizbang.Core.Observability.CompositeMetrics? _compositeMetrics = compositeMetrics;
  private readonly Whizbang.Core.Perspectives.StoredFormFailureRegistry _storedFormFailures =
    storedFormFailures ?? new Whizbang.Core.Perspectives.StoredFormFailureRegistry(timeProvider);
  private readonly IServiceInstanceProvider _instanceProvider = ArgumentGuard.NotNull(instanceProvider);
  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  private readonly WorkCompletionMeter? _completionMeter = completionMeter;
  private readonly Whizbang.Core.Messaging.WorkCoordinatorGate? _gate = gate;
  private int _widthClampLogged;
  private readonly IOptionsMonitor<TracingOptions> _tracingOptions = tracingOptions;
  private readonly IEventTypeProvider _eventTypeProvider = eventTypeProvider;
  private readonly IPerspectiveSyncSignaler _syncSignaler = syncSignaler;
  private readonly ISyncEventTracker _syncEventTracker = syncEventTracker;
  private readonly ILogger<PerspectiveWorker> _logger = logger;

  private readonly TaskCompletionSource _startupScanTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>
  /// Completes when the startup scan — registry init, orphan reconcile, rewind repair — has
  /// finished. The read-model barrier (<see cref="IReadModelsReadyGate"/>) waits on this: a lens
  /// must not read perspectives a migration may have left mid-repair. Canceled when the worker
  /// stops before the scan ran.
  /// </summary>
  /// <remarks>
  /// In <see cref="RewindStartupMode.Blocking"/> mode with cursors flagged at scan time, this completes when every one
  /// of those cursors has cleared, or at the cap of 100 polling intervals with a Warning naming what is still
  /// rewinding. The consumer loops, which perform the rewinds, run meanwhile; only lens reads wait (#2214). A cursor
  /// flagged after the scan does not extend the wait.
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#startup-modes</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Blocking_BarrierHeldUntilEveryScanTimeCursorClears_RereadingOnlyThoseStreamsAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Blocking_FlagRaisedAfterTheScan_DoesNotExtendTheWaitAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Blocking_ConsumerLoopsRunWhileTheBarrierIsHeldAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Blocking_AtTheCap_OpensTheBarrierAndWarnsNamingWhatIsStillRewindingAsync</tests>
  public Task StartupScanComplete => _startupScanTcs.Task;

  // The cursors the Blocking startup scan found flagged, while the barrier waits on them; null otherwise, so the rewind
  // path pays one null check once the wait is over (#2214).
  private volatile StartupRewindSet? _startupRewinds;

  // How many polling intervals the barrier waits for the scan-time cursors before opening reads anyway: the bound the
  // scan's own re-poll loop always had.
  private const int MAX_STARTUP_REWIND_POLLS = 100;

  /// <summary>
  /// The host stopped before Accept commands, so this worker never started (#1636): <see cref="StartupScanComplete"/>
  /// is settled as canceled, so the read-model barrier waiting on it observes an outcome rather than hanging.
  /// </summary>
  /// <param name="stoppingToken">The host's stopping token.</param>
  void Whizbang.Core.Startup.IStartAbandonedObserver.OnStartAbandoned(CancellationToken stoppingToken)
    => _startupScanTcs.TrySetCanceled(stoppingToken);
  private readonly PerspectiveMetrics? _metrics = metrics;
  private readonly PerspectiveWorkerOptions _options = ArgumentGuard.NotNull(options).Value;
  private readonly Whizbang.Core.Execution.IConcurrencyGovernor _governor =
    governor;
  /// <summary>
  /// The governor a host gets when it supplies none: self-tuning, starting at the configured width.
  /// </summary>
  /// <remarks>
  /// Same band construction as the outbox drain — ceiling at the configured maximum so an adaptive
  /// default can never exceed an explicit operator bound, start at that same value so an upgrade is
  /// not a silent narrowing, floor at a quarter so there is real room to yield. The perspective path
  /// shares a database budget with every other worker, so the ability to give width back under
  /// pressure is what keeps it from starving the rest of the system during a bulk replay.
  /// </remarks>
  /// <summary>
  /// The drain may use at most half of the coordinator gate, split across its consumer loops, so
  /// the completion flusher and lease renewal (which queue for the same gate behind a pinned
  /// connection) always find a slot. With the default 4 consumers x 30 wide against a 50-slot gate
  /// the drain used to hold every slot: nothing completed, leases lapsed, the claim loop re-offered
  /// the same rows. A gate at or below zero is disabled and imposes nothing.
  /// </summary>
  /// <docs>operations/workers/perspective-worker</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveWorkerParallelismTests.cs</tests>
  internal static int ClampWidthToGate(int consumers, int width, int gateMaxConcurrent) {
    var requested = Math.Max(1, width);
    if (gateMaxConcurrent <= 0) {
      return requested;
    }
    var perConsumer = gateMaxConcurrent / 2 / Math.Max(1, consumers);
    return Math.Max(1, Math.Min(requested, perConsumer));
  }

  /// <summary>The configured drain width as <see cref="ClampWidthToGate"/> caps it, with its inputs, for the startup settings report.</summary>
  internal static Whizbang.Core.Configuration.DerivedSetting<int> DeriveWidth(int consumers, int width, int gateMaxConcurrent) =>
    Whizbang.Core.Configuration.DerivedSetting.Of(
      "Whizbang:Workers:Perspective:MaxConcurrentPerspectives",
      ClampWidthToGate(consumers, width, gateMaxConcurrent),
      "per consumer, at most half the gate split across the drain consumers",
      Whizbang.Core.Configuration.SettingInput.Of("MaxConcurrentPerspectives", width),
      Whizbang.Core.Configuration.SettingInput.Of("MaxConcurrentDrainConsumers", consumers),
      Whizbang.Core.Configuration.SettingInput.Of("GateMaxConcurrent", gateMaxConcurrent));

  private int _effectiveWidth() {
    var width = Math.Max(1, _governor.CurrentWidth);
    if (_gate is null || _gate.MaxConcurrent <= 0) {
      return width;
    }
    var consumers = Math.Max(1, _options.MaxConcurrentDrainConsumers);
    var capped = ClampWidthToGate(consumers, width, _gate.MaxConcurrent);
    if (capped < width && Interlocked.Exchange(ref _widthClampLogged, 1) == 0) {
      LogWidthClampedToGate(_logger, consumers, width, _gate.MaxConcurrent, capped);
    }
    return capped;
  }

  /// <summary>Keyed-service key under which this worker's concurrency governor is registered. A host
  /// that registers its own governor under this key before AddWhizbang wins; the framework default
  /// is added with TryAdd and built by <see cref="CreateDefaultGovernor"/>.</summary>
  public const string GOVERNOR_KEY = "perspective";

  /// <summary>
  /// The governor a host gets when it registers none under <see cref="GOVERNOR_KEY"/>: adaptive, starting at
  /// the configured width and never exceeding it. Public so a host or a test can size a governor from the
  /// same options the worker reads.
  /// </summary>
  public static Whizbang.Core.Execution.IConcurrencyGovernor CreateDefaultGovernor(PerspectiveWorkerOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var configured = Math.Max(1, options.MaxConcurrentPerspectives);
    return new Whizbang.Core.Execution.ThroughputGovernor(
      floor: Math.Max(1, configured / 4),
      ceiling: configured,
      start: configured);
  }

  private readonly IPerspectiveCompletionStrategy _completionStrategy = completionStrategy;

  private readonly IPerspectiveSnapshotStore _snapshotStore = snapshotStore;
  private readonly PerspectiveRewindOptions _rewindOptions = rewindOptions.Value;
  // #3256: the repair rewinds this instance runs at a time (PerspectiveRewindOptions.MaxConcurrentRepairRewinds); null for no bound.
  private readonly SemaphoreSlim? _repairRewindSlots = rewindOptions.Value.MaxConcurrentRepairRewinds > 0
    ? new SemaphoreSlim(rewindOptions.Value.MaxConcurrentRepairRewinds, rewindOptions.Value.MaxConcurrentRepairRewinds)
    : null;
  // A second logger, deliberately on its own category so an operator can turn the startup scan's
  // chatter up or down without touching the worker's own level.
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S6669:Logger fields should be named \"logger\"", Justification = "The name distinguishes this logger from the worker's own _logger; the rule assumes one logger per type.")]
  private readonly ILogger _startupScanLog = scopeFactory.CreateScope().ServiceProvider
    .GetLoggerOrNullLogger("Whizbang.Core.Workers.PerspectiveStartupScan");
  private readonly IPerspectiveStreamLocker _streamLocker = streamLocker;
  private readonly PerspectiveStreamLockOptions _streamLockOptions = streamLockOptions.Value;

  // ── Intra-pod stream-affinity gate (closes a production strand race) ───
  //
  // Closes the same-pod, same-stream, same-perspective concurrency hole
  // documented in plans/perspective-worker-stream-affinity.md. wh_active_streams
  // pins each stream to one pod cross-pod; this dictionary keys a SemaphoreSlim
  // per (stream_id, perspective_name) so parallel groups inside
  // ProcessChannelBatchAsync (and any concurrent _runChannelConsumerLoopAsync
  // invocation) serialize their perspective writes for the same (stream,
  // perspective) tuple — exactly the granularity the strand race exists at:
  // two threads applying the same per-item projection (e.g.
  // SagaItemProjection.Apply against wh_per_saga_item) from stale loaded state.
  //
  // Cross-perspective parallelism on the SAME stream is preserved (different
  // perspectives write to different tables and don't race), as is cross-stream
  // parallelism — both take different semaphores and run in parallel exactly
  // as today.
  //
  // Memory bound via activity-triggered eviction (no background timer).
  // Every gate release stamps the entry's LastActivityTicks; if at least
  // PerspectiveStreamAffinityOptions.SweepInterval has elapsed since the
  // previous sweep, the same release walks the dictionary and drops
  // entries idle for longer than IdleEvictionWindow whose semaphore is
  // currently free. The sweep cost is amortized over real work — no thread
  // is ever woken just to GC the dictionary.
  // Collective sink rows this pod holds that could not apply because a collective ahead of them in their stream's queue
  // was not in the same run (#963). Two collectives sharing a key can be claimed together and split across consumer
  // loops; the stream's affinity gate serializes the two runs but does not order them. When the later one gets the
  // gate first it has to wait, and without this it waited out its whole lease although the run holding the head
  // followed at once. The next sink run on the stream takes these over while their lease is still this pod's, so they
  // apply right behind the head, in queue order. Keyed by stream; each row carries the deadline after which it is no
  // longer assumed to be this pod's, and is then left to be re-offered as before.
  private readonly ConcurrentDictionary<Guid, Dictionary<Guid, DateTimeOffset>> _collectiveSinkHeldBack = new();

  /// <summary>How many sink streams have a row held back right now (#963); read by tests of the map's bound.</summary>
  internal int HeldBackSinkStreamCount => _collectiveSinkHeldBack.Count;

  // #1003: when each collective started waiting for its predecessor, and the one wake per sink stream that re-offers a
  // held collective's rows when its wait runs out.
  private readonly CollectivePredecessorHolds _collectivePredecessorHolds = new(timeProvider ?? TimeProvider.System);
  private readonly ConcurrentDictionary<Guid, CollectiveHoldWake> _collectiveHoldWakes = new();

  /// <summary>How many sink streams have a predecessor wake pending (#1003); read by tests.</summary>
  internal int PendingCollectiveHoldWakes => _collectiveHoldWakes.Count;
  private readonly ConcurrentDictionary<(Guid StreamId, string PerspectiveName), StreamAffinityGateEntry> _streamAffinityGates = new();
  // Releases deferred to the end of an abandoned apply, until each has run; the worker's stop waits for them.
  private readonly ConcurrentDictionary<Task, byte> _abandonedApplyReleases = new();
  private readonly PerspectiveStreamAffinityOptions _streamAffinityOptions = streamAffinityOptions.Value;
  private long _lastStreamAffinitySweepTicks = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcTicks;
  // Tracks whether the PerspectiveCursorCache eviction subscription has been wired. The
  // subscription is established lazily on first use of the affinity gates so injection
  // ordering doesn't matter — _cursorCache is initialized as a field but the options
  // instance must be threaded through it before the hook is meaningful.
  private int _cursorCacheEvictionSubscribed;

  /// <summary>
  /// Per-stream semaphore plus an activity timestamp on the worker's clock so the
  /// activity-triggered sweep can identify idle entries. Class (not struct)
  /// so concurrent updates to <see cref="LastActivityTicks"/> land on the
  /// same instance retrieved from
  /// <see cref="ConcurrentDictionary{TKey,TValue}.GetOrAdd(TKey,Func{TKey,TValue})"/>.
  /// </summary>
  internal sealed class StreamAffinityGateEntry(long createdUtcTicks) : IDisposable {
    public readonly SemaphoreSlim Semaphore = new(1, 1);
    /// <summary>Worker-clock UTC ticks of the last acquire or release.</summary>
    public long LastActivityTicks = createdUtcTicks;
    /// <summary>Worker-clock UTC ticks since the current holder took the gate; 0 while it is free.</summary>
    public long HeldSinceTicks;
    /// <summary>When the watchdog last named this hold; 0 until it has.</summary>
    public long LastWarnedTicks;
    /// <summary>What the holder is doing right now ("resolve", "apply", "report", ...).</summary>
    public volatile string Phase = string.Empty;
    /// <summary>Which processing path holds it ("standard", "drain").</summary>
    public volatile string Path = string.Empty;
    public void Dispose() => Semaphore.Dispose();
  }

  // Perspective event completions (WorkIds to delete from wh_perspective_events)
  private readonly System.Collections.Concurrent.ConcurrentQueue<PerspectiveEventCompletion> _pendingEventCompletions = new();

  // Phase C channel dependencies. Perspective work is claimed by the ClaimWorker and flows in
  // through these channels. The main execute loop now consumes those channels and throws when
  // they are unwired, because the legacy poll path (see the guard near the top of the execute
  // loop) has been removed. In production the perspective work channel carries no items today:
  // the live claim-work query emits drain stream ids only, so the batch perspective-work list is
  // always empty and the standard per-event path stays a dormant fallback. The remaining
  // migration steps (dropping that now-empty list and the standard path) are tracked in
  // plans/we-need-to-study-iridescent-gem.md.
  private readonly IPerspectiveChannelWriter _perspectiveChannelWriter = perspectiveChannelWriter;
  private readonly IPerspectiveCompletionChannel _perspectiveCompletionChannel = perspectiveCompletionChannel;
  private readonly IFailureChannel _failureChannel = failureChannel;
  private readonly ILeaseRenewalChannel _leaseRenewalChannel = leaseRenewalChannel;
  private readonly IPerspectiveDrainChannel _perspectiveDrainChannel = perspectiveDrainChannel;
  private readonly RecentlyProcessedEventCache? _recentlyProcessedEventCache = recentlyProcessedEventCache;
  private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
  // Shared by every consumer loop on purpose: the backoff after a failed batch is a statement about
  // the database, so all of this worker's loops slow together and recover together.
  private readonly WorkerLoopRecovery _loopRecovery = new(timeProvider ?? TimeProvider.System);
  // Shared by every consumer loop for the same reason: a run of transient database failures is the worker's, and it
  // escalates once past the threshold however many loops met it (#1986).
  private readonly DatabaseFailureEscalation _databaseFailures = new(
    nameof(PerspectiveWorker), databaseFailureEscalation ?? new DatabaseFailureEscalationOptions(),
    timeProvider ?? TimeProvider.System, logger);

  /// <summary>The tracker this worker's transient database failures are reported to (#1986).</summary>
  internal DatabaseFailureEscalation DatabaseFailures => _databaseFailures;
  // How many batch failures this worker has contained, so a consumer loop can tell a batch that ran
  // clean from one that recovered from a failure inside itself.
  private int _containedBatchFailures;
  private readonly LeaseHandleOptions _leaseHandleOptions = leaseHandleOptions.Value;
  private readonly LeaseRegistry? _leaseRegistry = leaseRegistry;
  private readonly Whizbang.Core.Notifications.IWorkNotificationListener _perspectiveNotificationListener = perspectiveNotificationListener;
  // A coalescing single-waiter signal, not a SemaphoreSlim(0, 1): the consumer loop abandons its
  // wake task whenever a channel or the idle timeout wins the race, and a semaphore queued one
  // more stale waiter per abandoned iteration (108,992 in one long-running instance) while
  // Release() went to the oldest of them, so a real signal could be swallowed. WakeSignal hands the
  // same pending task back on every iteration, and its signal stays raised until the loop consumes
  // it, so a signal landing while every loop is busy still wakes the next iteration.
  private readonly Whizbang.Core.Async.WakeSignal _perspectiveWake = new();

  /// <summary>Number of parked wake waiters the consumer loop currently holds: 0 or 1, never more.</summary>
  internal int PendingWakeWaiters => _perspectiveWake.PendingWaiters;

  /// <summary>NOTIFY signal handler — wakes the consumer loop when a Perspective signal arrives (signals coalesce).</summary>
  private void _onPerspectiveSignal(Whizbang.Core.Notifications.WorkSignalCategory category) {
    if (category != Whizbang.Core.Notifications.WorkSignalCategory.Perspective) {
      return;
    }
    _perspectiveWake.Set();
  }

  /// <inheritdoc />
  /// <remarks>
  /// Once the worker has stopped it waits, for as long as the host's shutdown timeout allows, for the detached lifecycle
  /// stages (#1721) and the terminal stages of every batch (#3149) it started.
  /// </remarks>
  public override async Task StopAsync(CancellationToken cancellationToken) {
    foreach (var wake in _collectiveHoldWakes.Values) {
      wake.Timer.Dispose();
    }
    _collectiveHoldWakes.Clear();
    await base.StopAsync(cancellationToken).ConfigureAwait(false);
    // #2247: the loops have stopped, so the held models are flushed before the stages still running, the flush's own
    // among them, are waited for.
    await _stopWriteBehindAsync(cancellationToken).ConfigureAwait(false);
    await DetachedWork.DrainAsync(cancellationToken).ConfigureAwait(false);
  }
  private readonly LeaseRenewalWorkerOptions _leaseRenewalOptions = leaseRenewalOptions.Value;
  private readonly IDeadLetterStore _deadLetterStore = deadLetterStore;
  private readonly LogLevel _deadLetterLevel = DeadLetterLog.LevelFrom(deadLetterLogging);
  private readonly IGenerationProvider _generationProvider = generationProvider;
  private readonly Whizbang.Core.Observability.DeadLetterMetrics? _deadLetterMetrics = deadLetterMetrics;

  // Cache of streams that have been bootstrapped this session (skip re-check)
  private readonly ConcurrentDictionary<(Guid StreamId, string PerspectiveName), byte> _bootstrappedThisSession = new();

  // Two-phase TTL cache to prevent duplicate Apply when SQL re-delivers events during batched completion window
  private readonly ProcessedEventCache _processedEventCache = new(
    TimeSpan.FromSeconds(ArgumentGuard.NotNull(options).Value.LeaseSeconds),
    observer: processedEventCacheObserver,
    timeProvider: timeProvider
  );

  // Registry-based map: event type (CLR format) → all perspective CLR names that handle it.
  // Built once at startup from IPerspectiveRunnerRegistry. Used to register complete WhenAll
  // expectations per event so PostAllPerspectivesDetached fires once after ALL perspectives complete,
  // not once per batch cycle.
  private Dictionary<string, IReadOnlyList<string>>? _perspectivesPerEventType;

  // #2620: the foreign event types this host's perspectives fan out (IPerspectiveFanOutRegistry), read once at startup.
  // Their __collective__ rows are applied by the sink, as a collective's are, through ICollectiveDispatcher.
  private HashSet<Type> _fanOutEventTypes = [];
  // #2622: the fan-outs themselves, so the sink asks each one of an applied event's type to rewind the rows it reached late.
  private IReadOnlyList<PerspectiveFanOutEntry> _fanOutEntries = [];
  private HashSet<string> _fanOutEventTypeNames = new(StringComparer.Ordinal);


  // Cursor position cache for drain mode — eliminates redundant GetPerspectiveCursorAsync DB calls
  // Shares the PerspectiveStreamAffinityOptions instance so the cursor cache + the affinity
  // gate dictionary honor the same IdleEvictionWindow / SweepInterval. Subscription to
  // OnStreamsEvicted is established lazily on first gate access (see
  // _ensureCursorCacheEvictionSubscribed) so subscriber wiring doesn't depend on the field
  // initialization order between _cursorCache and _streamAffinityGates.
  private readonly PerspectiveCursorCache _cursorCache = new(streamAffinityOptions.Value);

  // #2366: a rewind asked for again on an unchanged stream is settled with the last one's completion.
  private readonly RewindRepeatGuard _rewindRepeats = new();

  /// <summary>
  /// Per-batch accumulators + lookups that drain-mode helpers thread through together.
  /// Groups the shared batch state (raw rows, type-name cache, processed-event and
  /// is-new dictionaries, and the optional lifecycle coordinator) so drain helpers
  /// don't need long parameter lists to pass identical data.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Positional record whose purpose is to group drain-mode batch accumulators — it is itself the fix for S107 on methods that would otherwise take these values individually.")]
  private readonly record struct DrainBatchContext(
    ILookup<Guid, StreamEventData> RawByEventId,
    Dictionary<Type, string> TypeNameCache,
    ConcurrentDictionary<Guid, (MessageEnvelope<IEvent> Envelope, Guid StreamId)> BatchProcessedEvents,
    ConcurrentDictionary<Guid, bool> BatchIsNewByEventId,
    ILifecycleCoordinator? LifecycleCoordinator,
    ConcurrentDictionary<(Guid StreamId, string PerspectiveName), byte> AppliedGroups,
    IReadOnlySet<Guid> CursorsReadFor);

  // Metrics tracking
  private int _consecutiveEmptyPolls;
  // int, not bool, so the idle<->active transition can be a single atomic compare-and-swap.
  // _updateWorkStateTracking runs on EVERY drain consumer concurrently; with a plain read-then-write
  // two pollers could both observe idle and both fire Started, and an idle transition on one thread
  // could land between another thread's flip and a handler's read of IsIdle -- so a handler invoked
  // for "work started" could observe IsIdle == true. 1 = idle, 0 = active. Starts idle.
  private int _isIdle = 1;
  private int _batchCycleCount;

  // Wake signal: allows external callers to interrupt the polling delay
  // so the worker processes new perspective events immediately.
  private readonly SemaphoreSlim _pollWakeSignal = new(0, 1);
  private int _wakeSignaled;  // Guard to prevent SemaphoreFullException on redundant wake calls

  // PostLifecycle runs fire-and-forget in a dedicated scope so the next drain cycle's
  // claim/apply phases can overlap with the prior cycle's PostLifecycle handlers. The
  // next cycle awaits this task before firing its own PostLifecycle so invocations
  // remain ordered. On shutdown, ExecuteAsync awaits this task to drain.
  private Task? _pendingPostLifecycle;

  /// <summary>
  /// Test-only accessor for the in-flight PostLifecycle task. Tests that assert
  /// PostLifecycle stages fired for a batch should await this (when non-null) after
  /// <see cref="OnBatchCycleComplete"/> signals to observe the background stages.
  /// </summary>
  internal Task? PendingPostLifecycle => _pendingPostLifecycle;

  /// <summary>
  /// Gets the number of consecutive empty work polls (no perspective work returned).
  /// Resets to 0 when work is found.
  /// </summary>
  public int ConsecutiveEmptyPolls => _consecutiveEmptyPolls;

  /// <summary>
  /// Gets whether the worker is currently in idle state (no work being processed).
  /// </summary>
  public bool IsIdle => Volatile.Read(ref _isIdle) == 1;

  /// <summary>
  /// Event fired when work processing starts (idle → active transition).
  /// Fires when work appears after consecutive empty polls.
  /// </summary>
  public event WorkProcessingStartedHandler? OnWorkProcessingStarted;

  /// <summary>
  /// Event fired when work processing becomes idle (active → idle transition).
  /// Fires after N consecutive polls returned no work (configured via IdleThresholdPolls).
  /// Useful for integration tests to wait for perspective processing completion.
  /// </summary>
  public event WorkProcessingIdleHandler? OnWorkProcessingIdle;

  /// <summary>
  /// Signals the worker to wake immediately and poll for new perspective events,
  /// instead of waiting for the next scheduled polling interval.
  /// </summary>
  /// <remarks>
  /// Use this when new events have been written to the event store (e.g., after a
  /// transport consumer processes a received message) and you want perspectives
  /// to materialize immediately. Safe to call from any thread; redundant calls are harmless.
  /// </remarks>
  /// <docs>operations/workers/perspective-worker#immediate-poll</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathChannelTests.cs:RequestImmediatePoll_CalledRepeatedly_CoalescesWithoutThrowingAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathChannelTests.cs:Worker_WithNotificationListener_SubscribesCoalescesAndUnsubscribesAsync</tests>
  public void RequestImmediatePoll() {
    if (Interlocked.CompareExchange(ref _wakeSignaled, 1, 0) == 0) {
      _pollWakeSignal.Release();
    }
  }

  /// <summary>
  /// Event fired after a complete batch cycle finishes, including all phases:
  /// drain mode processing, lifecycle stages (PostAllPerspectives, PostLifecycle),
  /// and metrics recording. Fires once per batch the worker processes, after every stream in it has been decided (run,
  /// rewound, bootstrapped, skipped or deferred); a tick that finds no work does not raise it.
  /// </summary>
  /// <remarks>
  /// Use for deterministic test synchronization when verifying lifecycle stages that fire
  /// in Phase 5 (after perspective processing). Also useful in production for batch-level
  /// monitoring and alerting on processing cadence.
  /// </remarks>
  /// <docs>operations/workers/perspective-worker#processing-hooks</docs>
  public event Action? OnBatchCycleComplete;

  /// <summary>
  /// Event fired after a perspective successfully processes events for a stream.
  /// Fires synchronously on the perspective worker thread after completion buffering.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Use this hook for deterministic test synchronization (replaces CountingPerspectiveReceptor
  /// and PerspectiveCompletionWaiter which depend on PostPerspectiveInline lifecycle stage).
  /// </para>
  /// <para>
  /// Also useful in production for monitoring perspective processing throughput,
  /// triggering downstream actions after materialization, or building custom completion gates.
  /// </para>
  /// </remarks>
  /// <docs>operations/workers/perspective-worker#processing-hooks</docs>
  public event PerspectiveEventProcessedHandler? OnPerspectiveEventProcessed;

  /// <summary>
  /// Fired the moment a worker thread finds the intra-pod stream-affinity gate for a
  /// <c>(streamId, perspectiveName)</c> already held and must wait for it — i.e., a second thread
  /// contended for the same stream's apply slot.
  /// </summary>
  /// <remarks>
  /// <para>
  /// In production a sustained rate of these for the same key signals same-stream apply pressure
  /// (events arriving faster than a single applier can drain the stream) — a useful ops/OTel signal.
  /// </para>
  /// <para>
  /// It is also a deterministic test-synchronization point: it fires exactly when a second consumer
  /// PARKS on the gate, letting a test observe serialization without polling or timing guesses.
  /// </para>
  /// </remarks>
  /// <docs>operations/workers/perspective-worker#processing-hooks</docs>
  public event Action<(Guid StreamId, string PerspectiveName)>? OnStreamAffinityGateContended;

  /// <summary>
  /// Fired each time an intra-pod stream-affinity gate for a <c>(streamId, perspectiveName)</c> is
  /// released: the apply that held it has ended and the gate no longer counts as held. The next applier
  /// takes the gate once the handlers return, so releases of one gate are raised in the order they
  /// happen; keep handlers short.
  /// </summary>
  /// <remarks>
  /// <para>
  /// <see cref="AffinityGateRelease.Abandoned"/> is true when the apply had been abandoned by its drain
  /// consumer (its lease ran out, or the worker was stopping) and the gate stayed held until the apply
  /// itself ended. In production a steady rate of abandoned releases names the perspectives whose
  /// handlers outlive their lease, and a release that never follows a long hold is a hung handler.
  /// </para>
  /// <para>
  /// It is also a deterministic synchronization point: it fires exactly when a gate goes free, so a
  /// test can wait for the release itself instead of a stop, a report or a delay that only correlates
  /// with it. A handler that throws is logged and the gate is still released.
  /// </para>
  /// </remarks>
  /// <docs>operations/workers/perspective-worker#processing-hooks</docs>
  public event Action<AffinityGateRelease>? OnStreamAffinityGateReleased;

  /// <summary>
  /// Groups per-stream perspective processing parameters that travel together through lifecycle phases.
  /// </summary>
  private readonly record struct PerspectiveStreamContext(
    Guid StreamId,
    string PerspectiveName,
    Guid? LastProcessedEventId,
    IServiceProvider ScopedProvider);

  /// <inheritdoc/>
  /// <remarks>
  /// The perspective NOTIFY handler is added and removed here, by the run that owns it. The host runs this method on a
  /// thread of its own, so a StopAsync that removed the handler could run while this was still adding it and leave it
  /// attached to a listener that outlives the worker; removing it in this method's own <c>finally</c> leaves none.
  /// </remarks>
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    // #2918: every model this worker loads, applies, snapshots and saves seals and opens its protected members with the
    // service's keys; named once here, so every flow the worker starts inherits them.
    using (var keysScope = _scopeFactory.CreateScope()) {
      Whizbang.Core.DataProtection.ProtectedDocuments.Use(
        Whizbang.Core.DataProtection.ProtectedPayloadLeases.From(keysScope.ServiceProvider));
    }
    // Slice 7a: hook the perspective NOTIFY signal so we wake on every new
    // wh_perspective_events insert instead of polling at PollingIntervalMilliseconds.
    var listensForSignals = _perspectiveNotificationListener.IsConfigured;
    if (listensForSignals) {
      _perspectiveNotificationListener.OnSignal += _onPerspectiveSignal;
    }
    try {
      await _runAsync(stoppingToken).ConfigureAwait(false);
    } finally {
      if (listensForSignals) {
        _perspectiveNotificationListener.OnSignal -= _onPerspectiveSignal;
      }
    }
  }

  /// <summary>The worker's run: startup repair, then the consumer loops until stopped.</summary>
  private async Task _runAsync(CancellationToken stoppingToken) {
    LogWorkerStarting(_logger, _instanceProvider.InstanceId, _instanceProvider.ServiceName, _instanceProvider.HostName, _instanceProvider.ProcessId, _options.PollingIntervalMilliseconds);

    // EVERYTHING below touches the database: registry initialization, the replay of unfinished
    // lifecycles, rewind repair, the drain loop. The host starts this worker at Accept commands
    // (#1636), so none of it begins before migrations have completed and the instance's row
    // says it is eligible for work.

    var isPerspectiveHost = await _initializePerspectiveRegistryAsync();
    if (isPerspectiveHost) {
      _processInitialCheckpoints();
    }
    // #3335: beside everything below, never ahead of it. It reads a day of events and runs what they left unfinished, with
    // no cap, so neither the read models nor the consumer loops may wait for it. It ends with the worker.
    using var replayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
    LifecycleReplay = Task.Run(() => _replayUnfinishedLifecyclesAsync(replayCts.Token), CancellationToken.None);
    try {
      await _runBesideTheReplayAsync(isPerspectiveHost, stoppingToken).ConfigureAwait(false);
    } finally {
      await replayCts.CancelAsync().ConfigureAwait(false);
      await LifecycleReplay.ConfigureAwait(false);
    }
  }

  /// <summary>The rest of the run: the startup rewind scan, then the consumer loops until stopped.</summary>
  private async Task _runBesideTheReplayAsync(bool isPerspectiveHost, CancellationToken stoppingToken) {
    var startupRewinds = isPerspectiveHost ? await _scanAndRepairRewindsOnStartupAsync(stoppingToken) : null;
    // The read-model barrier waits on exactly this: the scan is what makes the read models
    // trustworthy after a migration, and lens reads resume when it (and Migrate) complete. With no
    // registry there are no read models to protect, so it completes at once. With cursors flagged in
    // Blocking mode it waits for them below, while the consumer loops (which clear them) run (#2214).
    if (startupRewinds is null) {
      _startupScanTcs.TrySetResult();
    }

    // Turnkey park: the core worker pipeline hosts this worker unconditionally, so a host with NO
    // perspective registry runs no startup repair and, until it is handed work, costs nothing: no drain
    // loop, no poll cadence, no database connection. It is parked on its drain channel, not ended
    // (#2142): such a host still stores the collective events of the namespaces it subscribes to, the
    // store routes each to the __collective__ sink, and the claim leases those rows and hands their
    // streams to this channel like any other. The drain is the one place that concludes a row nothing
    // here applies. When the worker ended here instead, nothing read the channel and the rows were
    // leased, re-offered, released and leased again, for days, with nothing in the log.
    if (!isPerspectiveHost && !await _awaitFirstDrainWorkAsync(stoppingToken).ConfigureAwait(false)) {
      return;
    }

    // Subscribe to new perspective work signals so we poll immediately when events arrive. The channel writer is a
    // singleton that outlives this worker, so the run that adds the handler removes it (#2409).
    workChannelWriter.OnNewPerspectiveWorkAvailable += RequestImmediatePoll;
    try {
      await _runConsumersAsync(startupRewinds, stoppingToken).ConfigureAwait(false);
    } finally {
      workChannelWriter.OnNewPerspectiveWorkAvailable -= RequestImmediatePoll;
    }
  }

  /// <summary>
  /// The consumer loops, with the wait for the startup rewinds they perform, until stopped; then the shutdown drain.
  /// </summary>
  private async Task _runConsumersAsync(StartupRewindSet? startupRewinds, CancellationToken stoppingToken) {
    // The work-pump decomposition migrated perspective traffic to the channel architecture
    // (ClaimWorker → IPerspectiveChannelWriter / IPerspectiveDrainChannel → here). Channel deps
    // are optional in the constructor only so existing test fixtures compile unchanged; runtime
    // requires them. Wire them by calling AddWhizbang() (which auto-invokes AddWhizbangWorkers).

    // Started before the consumer loops and never awaited ahead of them: the rewinds it waits for are theirs to do.
    using var startupRewindCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
    var startupRewindWait = startupRewinds is null
      ? Task.CompletedTask
      : _awaitStartupRewindsAsync(startupRewinds, startupRewindCts.Token);
    try {
      // Slice 17: spawn N parallel consumer loops. Each independently reads batches from the
      // shared channels and processes them. ProcessChannelBatchAsync itself fans out per
      // (streamId, perspectiveName) up to MaxConcurrentPerspectives, so outer × inner gives
      // the steady-state concurrency ceiling. With outer=1 (pre-slice-17) the batch loop was
      // serial — when batch N was processing, batch N+1's items piled up in the channel until
      // batch N completed. Multiple consumers race for items, so different streams flow in
      // parallel without each having to wait for a prior batch to finish.
      var consumerCount = Math.Max(1, _options.MaxConcurrentDrainConsumers);
      // The watchdog ends with the consumer loops, whatever ends them: the stopping token, or a loop
      // that broke out on its own (a scope factory disposed mid-stream). It must never hold the
      // worker open on its own.
      using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
      var watchdog = _runAffinityWatchdogAsync(watchdogCts.Token);
      try {
        if (consumerCount == 1) {
          await _runChannelConsumerLoopAsync(stoppingToken).ConfigureAwait(false);
        } else {
          var consumers = new Task[consumerCount];
          for (var i = 0; i < consumerCount; i++) {
            // The token is NOT passed to Task.Run: the loop honors it itself and returns, exactly as
            // the single-consumer path above relies on. Handing it to Task.Run as well adds one more
            // way to end — a loop cancelled before it starts, which faults the await with an
            // exception this code would then have to swallow — so a clean stop looks the same here
            // as it does with one consumer.
            consumers[i] = Task.Run(() => _runChannelConsumerLoopAsync(stoppingToken), CancellationToken.None);
          }
          await Task.WhenAll(consumers).ConfigureAwait(false);
        }
      } finally {
        await watchdogCts.CancelAsync().ConfigureAwait(false);
        await watchdog.ConfigureAwait(false);
      }
    } finally {
      // The loops have ended, so nothing will clear the scan-time cursors any more: the wait settles the barrier as
      // canceled, and is awaited so the worker leaves nothing running behind it.
      await startupRewindCts.CancelAsync().ConfigureAwait(false);
      await startupRewindWait.ConfigureAwait(false);
      // The consumer loops have ended, so every abandoned apply has registered its release by now.
      await _awaitAbandonedApplyReleasesAsync().ConfigureAwait(false);
      // Graceful shutdown: drain any in-flight PostLifecycle task so background work
      // completes before the host disposes scoped services (DbContext, etc.) out from
      // under it. Stage guards ensure idempotence if the task already finished.
      // `finally` so OCE propagating out of the loop still runs the drain.
      var finalPending = Interlocked.Exchange(ref _pendingPostLifecycle, null);
      if (finalPending is not null) {
        try {
          await finalPending;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
          LogPriorPostLifecycleFaulted(_logger, ex);
        }
      }
    }

    LogWorkerStopping(_logger);
  }


  /// <summary>
  /// Phase C channel-consumer loop: blocks on the perspective channel reader, coalesces incoming
  /// items into batches (preserving the "PostLifecycle once per batch" semantics), and processes
  /// each batch via <see cref="ProcessChannelBatchAsync"/>. Replaces the legacy SQL polling loop
  /// when channels are wired.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "The consumer loop reads from two channels, coalesces each into its own batch under its own bound, decides whether the result is worth processing, and distinguishes shutdown, disposal and failure. The guarantee that PostLifecycle runs once per batch is what ties the two readers together.")]
  private async Task _runChannelConsumerLoopAsync(CancellationToken stoppingToken) {
    var workReader = _perspectiveChannelWriter.Reader;
    var drainReader = _perspectiveDrainChannel.Reader;
    var drainBatcherOpts = _options.DrainBatcher;
    // Every wake source of the loop, waited on together pass after pass with nothing left behind (#2613, #728): one
    // pending wait per channel and one for the signal, carried across passes, and one idle timer the set stops whenever
    // a channel or the signal wins. Racing both readers keeps drain mode from starving behind a quiet perspective
    // channel (or the reverse). Only the NOTIFY listener sets the signal, so with none wired it never fires. The set
    // lowers the signal on every wake, before the drain below looks for work, so a signal raised from there on wakes
    // the next pass. Disposing the set when the loop ends releases every wait it made.
    using var wakes = new Whizbang.Core.Async.WakeSet(_timeProvider, stoppingToken);
    wakes.Add(workReader);
    if (drainReader is not null) {
      wakes.Add(drainReader);
    }
    wakes.Add(_perspectiveWake);

    while (!stoppingToken.IsCancellationRequested) {
      // Slice 7a: when the NOTIFY listener is wired, use the relaxed cadence (safety net only); otherwise the legacy
      // tight cadence, so a NOTIFY outage adds no latency. The idle timeout keeps the database-readiness counter
      // ticking when no work arrives, and runs on the worker's clock, so a test that owns the clock decides when it ends.
      var pollMs = !_perspectiveNotificationListener.IsConfigured
        ? _options.PollingIntervalMilliseconds
        : Math.Max(_options.PollingIntervalMilliseconds, _options.NotifyHealthyPollingIntervalMilliseconds);
      var wake = await wakes.WaitAsync(TimeSpan.FromMilliseconds(pollMs)).ConfigureAwait(false);
      if (wake.IsStopped || stoppingToken.IsCancellationRequested) {
        break;
      }

      // Drain whatever is currently queued on both channels (non-blocking after the wait).
      var workBatch = new List<PerspectiveWork>(_options.MaxStreamsPerBatch);
      var drainStreamIds = new List<Guid>();

      while (workBatch.Count < _options.MaxStreamsPerBatch && workReader.TryRead(out var item)) {
        workBatch.Add(item);
      }
      if (drainReader is not null) {
        while (drainStreamIds.Count < drainBatcherOpts.MaxSize && drainReader.TryRead(out var streamId)) {
          drainStreamIds.Add(streamId);
        }
      }

      if (workBatch.Count == 0 && drainStreamIds.Count == 0) {
        // Idle tick: no work after wait. Flush any completions buffered from the prior batch
        // (the legacy poll loop flushed at the START of every cycle; the channel architecture
        // only triggers ProcessChannelBatchAsync when work arrives, so without this flush,
        // post-batch completions could sit in the queue forever).
        await _flushPendingCompletionsToChannelsAsync(stoppingToken).ConfigureAwait(false);
        // Track empty-poll state the way the legacy poll loop did so OnWorkProcessingIdle
        // fires + ConsecutiveEmptyPolls reflects reality.
        _updateWorkStateTracking(hasWork: false);
        continue;
      }

      // Sliding-window batching on the DRAIN channel only. After collecting the initial
      // drain items, wait up to SlidingWindow for additional stream_id signals to arrive,
      // bounded by MaxWait. This eliminates a cursor-inversion symptom seen in a consumer deployment:
      // events arriving at a consumer's inbox in two clumps milliseconds apart now accumulate
      // into one drain batch so the per-stream fetch returns events in monotonic order.
      // The work channel is NOT batched here — its dedup semantics depend on per-cycle
      // processing of PerspectiveWork items.
      if (drainReader is not null && drainStreamIds.Count > 0
          && drainStreamIds.Count < drainBatcherOpts.MaxSize) {
        await AccumulateDrainSignalsWithinWindowAsync(
          drainReader, drainStreamIds, drainBatcherOpts, _timeProvider, stoppingToken).ConfigureAwait(false);
      }

      var containedBefore = Volatile.Read(ref _containedBatchFailures);
      try {
        await ProcessChannelBatchAsync(workBatch, drainStreamIds, stoppingToken).ConfigureAwait(false);
        _periodicStaleTrackingCleanup();
        await _periodicGatherStatisticsAsync(stoppingToken).ConfigureAwait(false);
        if (Volatile.Read(ref _containedBatchFailures) == containedBefore) {
          // A batch that reached the end having contained nothing is the evidence that the database
          // is answering again. A batch whose drain pass was recovered mid-flight is not, so the
          // backoff keeps growing rather than resetting on the half of the batch that worked.
          _loopRecovery.Recovered();
          _databaseFailures.Succeeded();
        }
      } catch (ObjectDisposedException) {
        break;
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        break;
      } catch (Exception ex) {
        // Whatever the batch failed on, the loop survives it. Letting the exception out of here ends
        // the loop, and the host's default BackgroundServiceExceptionBehavior (StopHost) then stops
        // the process: one deadlock against a sibling instance's schema DDL used to cost a fleet an
        // instance for the length of a restart, over a failure the next attempt would have won.
        //
        // Deliberately unfiltered now that shutdown has an arm of its own above: a statement the
        // server canceled arrives as an OperationCanceledException with nothing cancelled here, and
        // a filter of `ex is not OperationCanceledException` let exactly that one out.
        try {
          await _recoverFailedBatchAsync(
            ex, _batchStreamIds(workBatch, drainStreamIds), stoppingToken).ConfigureAwait(false);
        } catch (OperationCanceledException) {
          break;   // the host asked to stop while the loop was backing off
        }
      }
    }
  }

  /// <summary>Every stream a batch was carrying, from both of its sources, without repeats.</summary>
  private static List<Guid> _batchStreamIds(List<PerspectiveWork> workItems, List<Guid> drainStreamIds) {
    var streamIds = new HashSet<Guid>(drainStreamIds);
    foreach (var item in workItems) {
      streamIds.Add(item.StreamId);
    }
    return [.. streamIds];
  }

  /// <summary>
  /// The one treatment every failed batch gets: the batch's leases handed back so a sibling can take
  /// the work, one report naming the classification and the streams that were lost with the batch,
  /// and a bounded backoff on the worker's clock before the loop tries again.
  /// </summary>
  /// <remarks>
  /// Used by the consumer loop for a batch of any shape and by the drain pass for its own fetch, so
  /// the two failures read the same way in a log and neither can end the loop.
  /// </remarks>
  private async Task _recoverFailedBatchAsync(
      Exception exception, List<Guid> streamIds, CancellationToken cancellationToken) {
    Interlocked.Increment(ref _containedBatchFailures);
    await ReleaseFailedBatchLeasesAsync(streamIds, cancellationToken).ConfigureAwait(false);
    var streams = string.Join(", ", streamIds);
    await _loopRecovery.RecoverAsync(
      exception,
      (transient, cause) => {
        LogTransientBatchFailure(_logger, transient.Reason, transient.SqlStateOrNone, streamIds.Count, streams, cause);
        _databaseFailures.Failed(transient);
      },
      cause => LogUnexpectedBatchFailure(_logger, streamIds.Count, streams, cause),
      cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Hands the failed batch's leased rows back to the unassigned pool so a sibling instance can take
  /// them now rather than after the lease lapses.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The release ends this instance's ownership of the streams, owner included (#2545), so each goes to
  /// the live instance its partition is assigned to: a sibling when the partition is assigned to one (a
  /// stream this instance kept across a change of assignment), and this instance again when it is assigned
  /// to it, which then claims it at its next poll with the attempt refunded rather than waiting out the lease.
  /// </para>
  /// <para>
  /// Best effort by design: a store that does not implement the release, and a release that fails
  /// against the same database that just failed, both leave the rows to their leases, which is what
  /// happened before this existed. Neither may raise out of the recovery path, because the recovery
  /// path is what keeps the loop alive.
  /// </para>
  /// <para>
  /// Internal for the same reason <see cref="ProcessChannelBatchAsync(List{PerspectiveWork}, CancellationToken)"/>
  /// is: the empty-batch arm cannot be driven through the consumer loop, which skips a cycle
  /// carrying neither work nor a drain signal, so both recovery call sites always hand this a
  /// non-empty list. It is a precondition on the store call rather than dead code, and it is
  /// asserted directly.
  /// </para>
  /// </remarks>
  internal async Task ReleaseFailedBatchLeasesAsync(
      List<Guid> streamIds, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(streamIds);
    if (streamIds.Count == 0) {
      // Nothing to hand back, and an empty release is still a round-trip to the database that just
      // failed.
      return;
    }

    try {
      await using var scope = _scopeFactory.CreateAsyncScope();
      var workCoordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      var released = await workCoordinator.ReleaseUnstartedLeasesAsync(
        _instanceProvider.InstanceId, [], streamIds, cancellationToken).ConfigureAwait(false);
      LogFailedBatchLeasesReleased(_logger, released.PerspectiveReleased, streamIds.Count);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogFailedBatchLeasesNotReleased(_logger, streamIds.Count, ex);
    }
  }

  /// <summary>
  /// Sliding-window accumulator for drain channel stream_id signals. After the initial drain
  /// has captured at least one stream_id, this method waits up to <c>SlidingWindow</c> for
  /// more signals (resetting on each new arrival) so the resulting batch represents a
  /// coherent set of streams whose events landed in <c>wh_perspective_events</c> close in
  /// time. Bounded by <c>MaxWait</c> from the first arrival and <c>MaxSize</c> on count.
  /// </summary>
  /// <param name="timeProvider">
  /// The worker's clock, NOT <see cref="TimeProvider.System"/>. This loop used the system clock
  /// directly in all four places while the worker already had an injected provider, so the one
  /// control a test has over this window did not reach the mechanism it names. The window was
  /// therefore only ever drivable by real elapsed time, and the test for the coalescing property had
  /// to write its second signal into a 150 ms wall-clock race -- which a loaded runner loses. That
  /// test dequeued a green pull request from the merge queue.
  /// </param>
  /// <remarks>
  /// Each window's wait for a further stream runs on a token of its own that is canceled once the race is decided, so a
  /// window closed by its deadline leaves no waiter on the channel; disposing the source alone would not release it
  /// (#2613). Internal so that property can be held directly.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/WindowWaitReleaseTests.cs:PerspectiveWorkerDrainWindow_WindowsClosedByTheDeadline_LeaveNoWaitOnTheChannelAsync</tests>
  internal static async Task AccumulateDrainSignalsWithinWindowAsync(
      System.Threading.Channels.ChannelReader<Guid> drainReader,
      List<Guid> drainStreamIds,
      SlidingWindowBatcherOptions opts,
      TimeProvider timeProvider,
      CancellationToken stoppingToken) {
    var firstArrival = timeProvider.GetTimestamp();
    var lastArrival = firstArrival;

    while (drainStreamIds.Count < opts.MaxSize) {
      var elapsedSinceLast = timeProvider.GetElapsedTime(lastArrival);
      var elapsedSinceFirst = timeProvider.GetElapsedTime(firstArrival);
      var slidingRemaining = opts.SlidingWindow - elapsedSinceLast;
      var maxWaitRemaining = opts.MaxWait - elapsedSinceFirst;
      var waitFor = slidingRemaining < maxWaitRemaining ? slidingRemaining : maxWaitRemaining;
      if (waitFor <= TimeSpan.Zero) {
        return;
      }

      // One wake set per window: the arrival wait and the window's deadline, on the injected clock so a fake clock
      // decides when the window closes. The set arms the deadline BEFORE the wait begins, so time that passes while the
      // wait is set up counts against the window, and disposing it releases the wait the deadline beat.
      using var window = new Whizbang.Core.Async.WakeSet(timeProvider, stoppingToken);
      window.Add(drainReader);
      var wake = await window.WaitAsync(waitFor).ConfigureAwait(false);

      if (stoppingToken.IsCancellationRequested || wake.IsTimeout) {
        return;
      }

      var moreDrained = false;
      while (drainStreamIds.Count < opts.MaxSize && drainReader.TryRead(out var streamId)) {
        drainStreamIds.Add(streamId);
        moreDrained = true;
      }
      if (moreDrained) {
        lastArrival = timeProvider.GetTimestamp();
      }
    }
  }

  /// <summary>
  /// Parks a host with no perspective registry until its claim hands it a drain stream (#2142). True once there is
  /// one to read; false when the host stops first or the channel is closed, and the worker then ends.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#unhandled-collective-events</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.UnreadableRows.cs:DrainMode_HostWithNoPerspectiveRegistry_CompletesTheCollectiveRowsItsClaimLeases_WarnedAndCountedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerNoPerspectivesParkTests.cs:NoRegistry_ParksCleanly_NoCoordinatorCalls_StartupScanCompletesAsync</tests>
  private async Task<bool> _awaitFirstDrainWorkAsync(CancellationToken stoppingToken) {
    try {
      return await _perspectiveDrainChannel.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false);
    } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
      return false;
    }
  }

  /// <summary>
  /// Initializes the per-event-type perspective map from the registry. Returns false ONLY when
  /// no <see cref="IPerspectiveRunnerRegistry"/> is registered at all — the host was never a
  /// perspective host and the caller skips startup repair and parks the worker until its claim hands
  /// it drain work (the collective rows the claim leases, #2142). A registry that is PRESENT but
  /// EMPTY (perspectives removed) returns true: orphan reconciliation skips on the empty map,
  /// but the rewind scan and drain loop still run to service leftover rows.
  /// </summary>
  private async Task<bool> _initializePerspectiveRegistryAsync() {
    await using var startupScope = _scopeFactory.CreateAsyncScope();
    _fanOutEntries = startupScope.ServiceProvider.GetPerspectiveFanOutEntries();
    _fanOutEventTypes = [.. _fanOutEntries.Select(e => e.EventType)];
    _fanOutEventTypeNames = new(
      _fanOutEventTypes.Select(t => EventTypeMatchingHelper.NormalizeTypeName(TypeNameFormatter.Format(t))), StringComparer.Ordinal);
    var registry = startupScope.ServiceProvider.GetService<IPerspectiveRunnerRegistry>();
    if (registry == null) {
      LogPerspectiveRegistryNotAvailableAtStartup(_logger);
      return false;
    }

    var registeredPerspectives = registry.GetRegisteredPerspectives();
    if (registeredPerspectives.Count == 0) {
      LogNoPerspectivesRegistered(_logger);
      return true;
    }

    LogRegisteredPerspectivesHeader(_logger, registeredPerspectives.Count);
    if (_logger.IsEnabled(LogLevel.Information)) {
      foreach (var p in registeredPerspectives) {
        var eventTypesStr = string.Join(", ", p.EventTypes);
        LogRegisteredPerspective(_logger, p.ClrTypeName, p.ModelType, p.EventTypes.Count, eventTypesStr);
      }
    }

    _perspectivesPerEventType = _buildPerspectivesPerEventTypeMap(registeredPerspectives);
    // #2247: before anything is applied, the write-behind bounds are checked and its cache made.
    _initWriteBehind(registeredPerspectives.Select(p => p.ClrTypeName));
    return true;
  }

  private static Dictionary<string, IReadOnlyList<string>> _buildPerspectivesPerEventTypeMap(
    IReadOnlyList<PerspectiveRegistrationInfo> registeredPerspectives) {
    var map = new Dictionary<string, List<string>>();
    foreach (var p in registeredPerspectives) {
      foreach (var eventType in p.EventTypes) {
        if (!map.TryGetValue(eventType, out var list)) {
          list = [];
          map[eventType] = list;
        }
        list.Add(p.ClrTypeName);
      }
    }
    return map.ToDictionary(
      kvp => kvp.Key,
      kvp => (IReadOnlyList<string>)kvp.Value);
  }

  private void _processInitialCheckpoints() {
    LogCheckingPendingCheckpoints(_logger);
    // Schema-ready gate is awaited at the top of ExecuteAsync (when DI supplies it), so by
    // this point migrations have completed.
    // ClaimWorker feeds work to the channel reader; the main loop picks up any
    // leftover work as soon as it starts.
    LogInitialCheckpointProcessingComplete(_logger);
  }

  private int _statsGaugeCounter;
  private PendingEventsStatisticsRefresh? _pendingEventsRefresh;

  private Task _periodicGatherStatisticsAsync(CancellationToken ct) {
    // Gather expensive stats every 60 ticks (~60 seconds)
    // These are COUNT(*) queries that we don't want on the hot path
    if (++_statsGaugeCounter % 60 != 0) {
      return Task.CompletedTask;
    }

    // A failed query never interrupts the loop, and is never silent either: the refresh warns once per failure streak,
    // naming the query and the stale gauge, and counts every failure (#1865).
    _pendingEventsRefresh ??= new PendingEventsStatisticsRefresh(_queryPendingEventsAsync, _metrics, _logger);
    return _pendingEventsRefresh.RefreshAsync(ct);
  }

  private async Task<long> _queryPendingEventsAsync(CancellationToken ct) {
    await using var scope = _scopeFactory.CreateAsyncScope();
    var workCoordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var stats = await workCoordinator.GatherStatisticsAsync(ct).ConfigureAwait(false);
    return stats.PendingPerspectiveEvents;
  }

  private void _periodicStaleTrackingCleanup() {
    if (++_batchCycleCount % 10 != 0) {
      return;
    }

    using var cleanupScope = _scopeFactory.CreateScope();
    var lifecycleCoordinator = cleanupScope.ServiceProvider.GetService<ILifecycleCoordinator>();
    var cleaned = lifecycleCoordinator?.CleanupStaleTracking(TimeSpan.FromMinutes(5)) ?? 0;
    if (cleaned > 0) {
      LogStaleTrackingCleaned(_logger, cleaned);
    }
  }

  /// <summary>
  /// Scans for streams needing rewind on startup. In Blocking mode, returns the cursors it found flagged, which the
  /// read-model barrier then waits on while the consumer loops rewind them (<see cref="_awaitStartupRewindsAsync"/>).
  /// In Background mode, or when nothing is flagged, logs the summary and returns null, so the barrier opens at once.
  /// </summary>
  /// <remarks>
  /// It never waits itself: the rewinds are performed by the consumer loops, which start after it returns. Waiting here
  /// held every lens read for the scan's full re-poll bound on each start, with nothing rewound (#2214).
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#startup-scan</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.cs:Startup_RewindScanClean_QueriesExactlyOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.cs:Startup_RewindScanBlockingMode_StartsConsumersAndHoldsOnlyTheBarrierAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.cs:Startup_RewindScanDisabled_NeverQueriesAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:BackgroundMode_OpensTheBarrierAfterTheScan_WithNoRereadAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:NoWorkCoordinatorRegistered_ScanHasNothingToWaitOn_BarrierOpens_AndConsumersStartAsync</tests>
  private async Task<StartupRewindSet?> _scanAndRepairRewindsOnStartupAsync(CancellationToken ct) {
    if (!_rewindOptions.StartupScanEnabled) {
      return null;
    }

    try {
      // Query cursors with RewindRequired flag
      await using var scope = _scopeFactory.CreateAsyncScope();
      var workCoordinator = scope.ServiceProvider.GetService<IWorkCoordinator>();
      if (workCoordinator is null) {
        return null;
      }

      var rewindCursors = await workCoordinator.GetCursorsRequiringRewindAsync(ct);
      if (rewindCursors.Count == 0) {
        PerspectiveStartupScanLog.LogStartupRewindScanClean(_startupScanLog);
        return null;
      }

      var rewinds = new StartupRewindSet(rewindCursors);
      PerspectiveStartupScanLog.LogStartupRewindScanStarted(_startupScanLog, rewinds.StreamCount, rewinds.ScanTimeCount);
      // #2811: a flag no queued work carries is rewound only once its trigger is queued. Carried here, so neither mode waits
      // a maintenance interval for the flags found at startup, and the Blocking barrier below clears as they are rewound.
      await _carryStartupRewindsAsync(workCoordinator, rewindCursors.Count, ct);
      // Background mode: the consumer loops pick them up and reads do not wait for them.
      return _rewindOptions.StartupRewindMode == RewindStartupMode.Blocking ? rewinds : null;
    } catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException) {
      PerspectiveStartupScanLog.LogStartupRewindScanError(_startupScanLog, ex);
      return null;
    }
  }

  /// <summary>
  /// #2811: carries the flags the startup scan found, in statements of
  /// <see cref="PerspectiveRewindOptions.MaxFlaggedRewindsCarriedPerPass"/> cursors and no more statements than it takes to
  /// carry every cursor found, stopping at a statement that carried less than its bound. A flag already carried by a
  /// queued row is not carried again (the carry takes only flags with nothing pending). A carry that fails is logged and
  /// leaves the flags to the maintenance pass; the scan's result stands.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#a-flag-with-no-queued-work</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Blocking_TheFlagsTheScanFinds_AreCarried_InStatementsOfTheBound_NoMoreThanTheScanFoundAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Background_TheFlagsTheScanFinds_AreCarried_StoppingAtAStatementShortOfTheBoundAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Startup_ACarryThatThrows_IsLogged_AndTheBarrierStillWaitsOnTheScanTimeCursorsAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Startup_CarriesNothing_WhenRewindsAreOff_OrTheBoundIsZeroAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.FlaggedWithNoQueuedWork.cs:AFlagOnASettledStream_FoundByABlockingStartup_IsRewound_AndTheBarrierOpensWithItClearedAsync</tests>
  private async Task _carryStartupRewindsAsync(IWorkCoordinator workCoordinator, int found, CancellationToken ct) {
    long bound = _rewindOptions.MaxFlaggedRewindsCarriedPerPass;
    if (!_rewindOptions.Enabled || bound <= 0) {
      return;
    }
    var (carried, cleared) = (0, 0);
    try {
      for (long statements = 0; statements * bound < found; statements++) {
        var carry = await workCoordinator.CarryFlaggedRewindsAsync(
          (int)bound, _rewindOptions.FlaggedRewindCarryRetryInterval, ct).ConfigureAwait(false);
        (carried, cleared) = (carried + carry.Carried, cleared + carry.Cleared);
        if (carry.Carried + carry.Cleared < bound) {
          break;
        }
      }
    } catch (Exception ex) {
      // Any failure, a stop included: the barrier wait that follows observes a stop itself, and the maintenance pass
      // carries what this did not.
      PerspectiveStartupScanLog.LogStartupRewindCarryFailed(_startupScanLog, ex);
    }
    FlaggedRewindCarryStep.Report(_startupScanLog, _metrics, new FlaggedRewindCarry(carried, cleared), "startup scan");
  }

  /// <summary>
  /// Holds the read-model barrier until every cursor the Blocking scan found flagged has cleared, then opens it (#2214).
  /// A cursor clears when this worker completes a rewind of it (<see cref="StartupRewindSet.MarkRewound"/>, the
  /// signal, no poll needed) or when a re-read of the remaining streams, by key, finds it no longer flagged (another
  /// instance rewound it). The re-read runs once per polling interval on the worker's clock, at most
  /// <see cref="MAX_STARTUP_REWIND_POLLS"/> times; at that cap the barrier opens with a Warning naming what is still
  /// rewinding. A failed re-read is logged and opens the barrier, as a failed scan does; a stop settles it canceled.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#startup-scan</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Blocking_BarrierHeldUntilEveryScanTimeCursorClears_RereadingOnlyThoseStreamsAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Blocking_ThisWorkersRewindOfTheScanTimeCursor_OpensTheBarrierWithoutAPollAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Blocking_AtTheCap_OpensTheBarrierAndWarnsNamingWhatIsStillRewindingAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Blocking_RereadThrows_LogsAndOpensTheBarrierAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Blocking_RereadOnDisposedServices_SettlesTheBarrierCanceledAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupRewindBarrierTests.cs:Blocking_StopWhileWaiting_SettlesTheBarrierCanceledAndStopsCleanlyAsync</tests>
  private async Task _awaitStartupRewindsAsync(StartupRewindSet rewinds, CancellationToken ct) {
    var started = _timeProvider.GetTimestamp();
    var poll = TimeSpan.FromMilliseconds(_options.PollingIntervalMilliseconds);
    _startupRewinds = rewinds;
    try {
      await using var scope = _scopeFactory.CreateAsyncScope();
      var workCoordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      for (var polls = 0; polls < MAX_STARTUP_REWIND_POLLS && !await _clearedBeforeNextPollAsync(rewinds.AllCleared, poll, ct); polls++) {
        rewinds.ClearUnflagged(await workCoordinator.GetPerspectiveCursorsBatchAsync(rewinds.RemainingStreamIds(), ct));
      }
      var waitedMs = (long)_timeProvider.GetElapsedTime(started).TotalMilliseconds;
      if (rewinds.AllCleared.IsCompleted) {
        PerspectiveStartupScanLog.LogStartupRewindScanCompleted(
          _startupScanLog, rewinds.ClearedCount, rewinds.ScanTimeCount, rewinds.StreamCount, waitedMs);
      } else {
        PerspectiveStartupScanLog.LogStartupRewindWaitCapped(
          _startupScanLog, waitedMs, rewinds.RemainingCount, rewinds.ScanTimeCount, rewinds.DescribeRemaining(20));
      }
      _startupScanTcs.TrySetResult();
    } catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) {
      // The worker is stopping: the barrier observes that rather than hanging or opening on unrepaired cursors.
      _startupScanTcs.TrySetCanceled(CancellationToken.None);
    } catch (Exception ex) {
      PerspectiveStartupScanLog.LogStartupRewindScanError(_startupScanLog, ex);
      _startupScanTcs.TrySetResult();
    } finally {
      _startupRewinds = null;
    }
  }

  /// <summary>
  /// Waits for the scan-time set to clear or for one polling interval on the worker's clock, whichever comes first.
  /// </summary>
  /// <returns>True when the set cleared; false when the interval elapsed and a re-read is due.</returns>
  private async Task<bool> _clearedBeforeNextPollAsync(Task allCleared, TimeSpan poll, CancellationToken ct) {
    using var wakes = new Whizbang.Core.Async.WakeSet(_timeProvider, ct);
    wakes.Add(allCleared);
    await wakes.WaitAsync(poll).ConfigureAwait(false);
    if (allCleared.IsCompleted) {
      return true;
    }
    ct.ThrowIfCancellationRequested(); // a stop surfaces here, as a cancellation
    return false;
  }

  /// <summary>
  /// Records a durable lifecycle completion marker for crash recovery.
  /// </summary>
  private static async Task _recordLifecycleCompletionAsync(
    Guid eventId,
    IServiceProvider scopedProvider,
    CancellationToken ct) {
    var workCoordinator = scopedProvider.GetService<IWorkCoordinator>();
    if (workCoordinator is not null) {
      await workCoordinator.RecordLifecycleCompletionAsync(eventId, ct);
    }
  }


  /// <summary>
  /// Channel-consumer entry point: processes a batch of perspective work items pulled from
  /// <see cref="IPerspectiveChannelWriter"/> (fed by <c>ClaimWorker</c>). Routes completions
  /// and failures through the channel surfaces (fire-and-forget); acks are local.
  /// </summary>
  /// <remarks>
  /// Drain mode is supported via the overload that takes drain stream IDs (sourced from
  /// <see cref="IPerspectiveDrainChannel"/>).
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/claim-loop</docs>
  internal Task ProcessChannelBatchAsync(
    List<PerspectiveWork> workItems, CancellationToken cancellationToken)
    => ProcessChannelBatchAsync(workItems, [], cancellationToken);

  /// <summary>
  /// Channel-consumer entry point that handles both normal per-event work AND drain-mode
  /// stream IDs. Drain stream IDs route through <see cref="_processDrainModeStreamsAsync"/>
  /// (batched fetch + RunWithEventsAsync) before per-event work is processed — same ordering
  /// as the legacy poll path.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "One channel batch handles drain-mode stream ids and per-event work under one activity, and per group it resolves the runner, chooses between the normal, replay and rewind paths, tracks which events were newly applied, and separates cancellation from failure at two levels. The paths share the batch's activity, its completion bookkeeping and its ordering guarantee, which is what keeps them in one method.")]
  internal async Task ProcessChannelBatchAsync(
    List<PerspectiveWork> workItems, List<Guid> drainStreamIds, CancellationToken cancellationToken) {

    var batchSw = System.Diagnostics.Stopwatch.StartNew();
    var parentContext = Activity.Current?.Context ?? default;
    var enableBatchSpan = _tracingOptions.CurrentValue.EnableWorkerBatchSpans;
    using var batchActivity = enableBatchSpan
      ? WhizbangActivitySource.Tracing.StartActivity("PerspectiveProcessWorker ProcessChannelBatch", ActivityKind.Internal)
      : null;
    if (batchActivity is not null) {
      batchActivity.SetTag("whizbang.worker", "PerspectiveProcessWorker");
      batchActivity.SetTag("whizbang.service.name", _instanceProvider.ServiceName);
      batchActivity.SetTag("whizbang.instance.id", _instanceProvider.InstanceId.ToString());
      batchActivity.SetTag("whizbang.batch.size", workItems.Count);
    }
    var effectiveParent = batchActivity?.Context ?? parentContext;

    await using var scope = _scopeFactory.CreateAsyncScope();
    _ = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    _ = scope.ServiceProvider.GetService<IReceptorInvoker>();
    var lifecycleCoordinator = scope.ServiceProvider.GetService<ILifecycleCoordinator>();

    _processedEventCache.EvictExpired();

    // Flush pending completions/failures through the new channels (fire-and-forget).
    // Returns the count we sent so we can ack the strategy locally — no SQL response to wait on.
    var (sentCompletionCount, sentFailureCount) = await _flushPendingCompletionsToChannelsAsync(
      cancellationToken).ConfigureAwait(false);

    // Synthesize a WorkBatch shaped to feed the existing reconciliation + processing helpers.
    // Outbox/inbox lists stay empty — those categories have their own workers.
    var workBatch = new WorkBatch {
      OutboxWork = [],
      InboxWork = [],
      PerspectiveWork = workItems,
      PerspectiveStreamIds = drainStreamIds,
    };

    // Issue #520: reservations taken by the dedup filter below are owned by THIS batch and are
    // released when the batch scope exits, whatever the outcome (see ClaimWindowScope).
    var claimWindowReservations = new List<Guid>();
    using var claimWindowScope = new ClaimWindowScope(
      _claimWindowWorkIds, claimWindowReservations, _completionMeter, workBatch.PerspectiveWork.Count, _reofferIfDeferred);

    var groupedWork = _reconcileAcknowledgementsAndPrepareWork(
      workBatch, sentCompletionCount: sentCompletionCount, sentFailureCount: sentFailureCount,
      claimWindowReservations);

    _recordBatchMetrics(batchActivity, workBatch, groupedWork, [], []);
    LogBatchComposition(_logger, workBatch, groupedWork);
    _updateWorkStateTracking(workBatch.PerspectiveWork.Count > 0 || workBatch.PerspectiveStreamIds.Count > 0);

    var batchProcessedEvents = new ConcurrentDictionary<Guid, (MessageEnvelope<IEvent> Envelope, Guid StreamId)>();
    var batchIsNewByEventId = new ConcurrentDictionary<Guid, bool>();

    // Drain mode (mirrors legacy _processWorkBatchAsync behavior): when ClaimWorker
    // forwarded SQL-detected drain stream IDs, batch-fetch + RunWithEventsAsync them.
    // If drain processed nothing, fall through to the per-event path so events don't
    // stay claimed forever.
    //
    // The two sources overlap only per (stream, perspective): a stream the drain pass actually
    // APPLIED has had its pending rows fetched and completed, so its claimed copy is redundant.
    // Every other claimed group still runs. The decision is keyed on applies, never on the
    // batch's processed-event bookkeeping: cooled events (skipped because their work id is in
    // the recently-processed cache) are signaled into that bookkeeping for lifecycle purposes
    // and are not progress. Gating on the bookkeeping discarded every claimed item whenever a
    // single cooled event was present, and the rows behind them stayed leased until the lease
    // lapsed, were re-claimed, and were discarded again (issue #700).
    var drainAppliedGroups = new ConcurrentDictionary<(Guid StreamId, string PerspectiveName), byte>();
    if (workBatch.PerspectiveStreamIds.Count > 0) {
      try {
        await _processDrainModeStreamsAsync(
          scope, workBatch.PerspectiveStreamIds, batchProcessedEvents, batchIsNewByEventId,
          lifecycleCoordinator, drainAppliedGroups, cancellationToken).ConfigureAwait(false);
      } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
        throw;
      } catch (Exception ex) {
        // The drain pass opens with one statement against the work table for every leased stream,
        // and that is the statement a sibling instance's schema DDL deadlocked. Its failure costs the
        // drained streams their leases and nothing else: the claimed per-event work that shares this
        // batch still runs below, and the loop that owns this batch keeps going either way.
        // #2591: one signal per event, so a stream can be listed more than once; it is reported and released once.
        await _recoverFailedBatchAsync(
          ex, [.. workBatch.PerspectiveStreamIds.Distinct()], cancellationToken).ConfigureAwait(false);
      }
      if (!drainAppliedGroups.IsEmpty) {
        groupedWork = [.. groupedWork.Where(g => !drainAppliedGroups.ContainsKey(g.Key))];
      }
    }

    // ⚠️ INTRA-POD STREAM-AFFINITY GAP — see plans/perspective-worker-stream-affinity.md
    //
    // This Parallel.ForEachAsync groups by (StreamId, PerspectiveName) and processes
    // each group in its own parallel task. Within a SINGLE invocation of this method,
    // one stream's events go to one task — correct in isolation.
    //
    // But PerspectiveWorker runs MULTIPLE _runChannelConsumerLoopAsync tasks in parallel
    // (see line ~328). Each consumer loop independently reads from the shared work channel
    // and calls ProcessChannelBatchAsync. Two consumer loops can each pick up events for
    // the same stream X — consumer A runs its Parallel.ForEachAsync for X, consumer B
    // runs its Parallel.ForEachAsync for X concurrently. Both load the projection row
    // from possibly-stale state, both Apply against their in-memory current, both UPSERT.
    // Last writer wins — and that "winner" may be a logically earlier event that just
    // committed later. This is the cross-pod stale-read race that stranded a production
    // saga — see CrossPodStaleReadRegressionRaceTests.
    //
    // The cross-pod half of the invariant (only one pod owns a stream at a time) is
    // handled by wh_active_streams ownership rows (mig 007). The intra-pod half (only
    // one thread inside the owning pod processes a stream at a time) is the missing piece.
    //
    // Fix: wire PerStreamSerializer (already used by ServiceBusConsumerWorker, line 62)
    // as a shared instance field on PerspectiveWorker so enqueues across consumer loops
    // funnel through the same per-stream channel + worker. Cross-stream parallelism is
    // preserved exactly as today (different streams → different per-stream workers); only
    // same-stream concurrency is serialized.
    var claimedBatch = new ClaimedBatchContext(batchActivity, effectiveParent, batchProcessedEvents, batchIsNewByEventId);
    if (groupedWork.Exists(g => _isBatched(_writeModeOf(g.Key.PerspectiveName)))) {
      // #2246: the batch's set-based pairs are prepared together, written with one statement per table and shape, and
      // completed; every other pair runs the per-pair path inside the same batch.
      await _processClaimedGroupsSetBasedAsync(groupedWork, claimedBatch, cancellationToken).ConfigureAwait(false);
    } else {
      await Parallel.ForEachAsync(
        groupedWork,
        new ParallelOptions {
          MaxDegreeOfParallelism = _effectiveWidth(),
          CancellationToken = cancellationToken
        },
        async (group, ct) => {
          var streamId = group.Key.StreamId;
          var perspectiveName = group.Key.PerspectiveName;

          // Intra-pod stream-affinity gate, serializes all perspective application for
          // this stream across consumer loops AND across batches within the same pod.
          // wh_active_streams pins streams to a single pod cross-pod; this gate closes
          // the same-pod hole that caused a production strand race. See
          // plans/perspective-worker-stream-affinity.md.
          _ensureCursorCacheEvictionSubscribed();
          var gateEntry = _getStreamAffinityGate(streamId, perspectiveName);
          await gateEntry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
          _markAffinityHeld(gateEntry, "standard");
          try {
            await _runClaimedGroupAsync(claimedBatch, group, ct).ConfigureAwait(false);
          } finally {
            _releaseStreamAffinityGate(streamId, perspectiveName, gateEntry, abandoned: false);
          }
        });
    }

    await StartBatchPostLifecycleAsync(
      batchProcessedEvents, groupedWork, batchIsNewByEventId, lifecycleCoordinator, cancellationToken).ConfigureAwait(false);

    _logBatchSummary([], [], workBatch);
    _metrics?.BatchesProcessed.Add(1);
    _metrics?.BatchDuration.Record(batchSw.Elapsed.TotalMilliseconds);
    if (_logger.IsEnabled(LogLevel.Debug)) {
      LogDrainCycleComplete(_logger, !IsIdle, batchProcessedEvents.Count, batchSw.ElapsedMilliseconds);
    }
    OnBatchCycleComplete?.Invoke();
  }

  /// <summary>
  /// Starts the batch-level post-lifecycle stages of the events a batch (or a write-behind flush, #2247) processed, after
  /// the previous batch's have ended, so they keep the order the batches applied in.
  /// </summary>
  /// <remarks>
  /// Every batch's stages are recorded in <see cref="DetachedWork"/>, which the stop drains (#3149). The one pending task
  /// is not enough for that: drain consumers get here concurrently, so a batch that waited for the previous one stores its
  /// task over that of a batch that started meanwhile, and a write-behind flush starts stages while the worker stops,
  /// after the consumer loops have ended. Stages the stop did not wait for ran on into a disposed service provider.
  /// </remarks>
  /// <docs>fundamentals/lifecycle/lifecycle-stages#detached-stages-at-host-stop</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDrainModeLifecycleTests.StopWaits.cs:Stop_WaitsForTheTerminalStagesOfEveryBatch_NotOnlyTheLastStartedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDrainModeLifecycleTests.StopWaits.cs:Stop_WaitsForTerminalStagesStartedOutsideTheConsumerLoopsAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDrainModeLifecycleTests.StopWaits.cs:Stop_WithATerminalStageThatOutlastsTheShutdownLimit_EndsAtTheLimitAsync</tests>
  internal async Task StartBatchPostLifecycleAsync(
      ConcurrentDictionary<Guid, (MessageEnvelope<IEvent> Envelope, Guid StreamId)> batchProcessedEvents,
      List<IGrouping<(Guid StreamId, string PerspectiveName), PerspectiveWork>> groupedWork,
      ConcurrentDictionary<Guid, bool> batchIsNewByEventId,
      ILifecycleCoordinator? lifecycleCoordinator,
      CancellationToken cancellationToken) {
    if (batchProcessedEvents.IsEmpty) {
      return;
    }
    var priorPostLifecycle = Interlocked.Exchange(ref _pendingPostLifecycle, null);
    if (priorPostLifecycle is not null) {
      try {
        await priorPostLifecycle;
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        LogPriorPostLifecycleFaulted(_logger, ex);
      }
    }
    var stages = BackgroundStageDispatch.StartLongRunning(async () => {
      await using var bgScope = _scopeFactory.CreateAsyncScope();
      var bgReceptorInvoker = bgScope.ServiceProvider.GetService<IReceptorInvoker>();
      await FirePostLifecycleDetachedAsync(
        batchProcessedEvents, lifecycleCoordinator, bgReceptorInvoker, groupedWork,
        bgScope.ServiceProvider, cancellationToken, batchIsNewByEventId);
    }, cancellationToken);
    DetachedWork.Track(stages);
    _pendingPostLifecycle = stages;
  }

  /// <summary>
  /// Subscribes to <see cref="PerspectiveCursorCache.OnStreamsEvicted"/> exactly once across
  /// the worker's lifetime so the cursor cache's eviction decisions cascade into the
  /// affinity-gate dictionary — when the cursor cache drops a stream, the gate for that
  /// stream goes with it, ensuring both caches stay in sync without each running its own
  /// time-based sweep against the same streams.
  /// </summary>
  private void _ensureCursorCacheEvictionSubscribed() {
    if (Interlocked.CompareExchange(ref _cursorCacheEvictionSubscribed, 1, 0) != 0) {
      return;
    }
    _cursorCache.OnStreamsEvicted += OnCursorCacheStreamsEvicted;
  }

  /// <summary>
  /// Handler for <see cref="PerspectiveCursorCache.OnStreamsEvicted"/> — drops every free
  /// affinity-gate entry whose key.StreamId matches a stream id in the eviction list.
  /// Multiple perspectives share a stream id, so a single eviction can clear several
  /// dictionary entries. Each removal disposes the semaphore so finalizers don't
  /// accumulate handles. A gate that is held is kept: an apply can outlive its cursor's
  /// idleness, and removing the gate under it would let a second applier in. The removal
  /// names the exact (key, entry) pair checked, like the idle sweep's.
  /// </summary>
  /// <remarks>
  /// Internal rather than private so the empty-list answer can be asserted: the cache raises this
  /// only when it evicted something, so a pass carrying nothing cannot arrive through the
  /// subscription — and the guard is what keeps such a pass from building a set and walking every
  /// live gate to match nothing.
  /// </remarks>
  internal void OnCursorCacheStreamsEvicted(IReadOnlyList<Guid> evictedStreams) {
    if (evictedStreams.Count == 0) {
      return;
    }
    var evictedSet = new HashSet<Guid>(evictedStreams);
    foreach (var (key, entry) in _streamAffinityGates) {
      // A gate an apply still holds stays: the cursor's idleness says nothing about an apply that
      // outlived it (a long or abandoned one), and dropping the gate would let the next applier take a
      // fresh one and run concurrently. The idle sweep collects it once it is free.
      if (!evictedSet.Contains(key.StreamId) || entry.Semaphore.CurrentCount != 1) {
        continue;
      }
      if (_streamAffinityGates.TryRemove(new KeyValuePair<(Guid StreamId, string PerspectiveName), StreamAffinityGateEntry>(key, entry))) {
        entry.Dispose();
      }
    }
  }

  /// <summary>
  /// The affinity gate for one stream and perspective, created on first use, with its activity stamped now
  /// on the worker's clock so the idle sweep ages it against the same clock it compares with.
  /// </summary>
  private StreamAffinityGateEntry _getStreamAffinityGate(Guid streamId, string perspectiveName) {
    var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
    var gateEntry = _streamAffinityGates.GetOrAdd(
      (streamId, perspectiveName), static (_, ticks) => new StreamAffinityGateEntry(ticks), nowTicks);
    Interlocked.Exchange(ref gateEntry.LastActivityTicks, nowTicks);
    return gateEntry;
  }

  /// <summary>Whether a gate is resident for (stream, perspective); read by tests of the eviction cascade.</summary>
  internal bool HasStreamAffinityGate(Guid streamId, string perspectiveName) =>
    _streamAffinityGates.ContainsKey((streamId, perspectiveName));

  /// <summary>
  /// Runs <paramref name="body"/> while holding the per-<c>(streamId, perspectiveName)</c> affinity
  /// semaphore, so at most one thread inside this pod applies for that key at a time. This is the
  /// intra-pod half of the "one applier per stream anywhere" invariant (the cross-pod half is
  /// <c>wh_active_streams</c> ownership). BOTH the standard per-event path and the drain path route
  /// their apply through this gate — if only one did (as was the case before the drain path was wired
  /// in), a second consumer draining the same stream would race the cooldown/cursor check while the
  /// first is mid-apply and double-apply on stale state (a production saga-strand race).
  /// See <c>plans/perspective-worker-stream-affinity.md</c>.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The gate belongs to the apply, not to the consumer running <paramref name="body"/>. The drain path
  /// runs its apply under <see cref="LeaseDispatchExecutor"/>, which stops waiting for an apply whose lease
  /// runs out (or whose worker is stopping) so the consumer can move on, but cannot stop the apply itself:
  /// it keeps running and has not yet marked its events processed. Releasing the gate when the body
  /// returned let a second consumer for the same key find those events fresh and apply them again,
  /// concurrently with the first. So the body is handed a callback, and an apply it hands back through it
  /// that is still running keeps the gate held until it ends, whether it completes, fails or is canceled.
  /// The hold then reads as path <c>drain-abandoned</c>, so the long-hold watchdog names a hung one.
  /// </para>
  /// <para>Internal so a test can hold several gates at chosen times and read them back through
  /// <see cref="SnapshotAffinityHolds"/>; the drain loop is its only production caller.</para>
  /// </remarks>
  internal async Task WithStreamAffinityGateAsync(
      Guid streamId, string perspectiveName, Func<Action<Task>, Task> body, CancellationToken ct) {
    _ensureCursorCacheEvictionSubscribed();
    var gateEntry = _getStreamAffinityGate(streamId, perspectiveName);
    // Fast path: take the gate synchronously when it's free (the common case — different streams, or
    // one applier per stream). Only when it's already HELD do we surface contention + park. A zero
    // timeout completes at once; it just reports whether the slot was free.
    if (!await gateEntry.Semaphore.WaitAsync(0, CancellationToken.None).ConfigureAwait(false)) {
      OnStreamAffinityGateContended?.Invoke((streamId, perspectiveName));
      await gateEntry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
    }
    _markAffinityHeld(gateEntry, "drain");
    var outstandingApply = Task.CompletedTask;
    try {
      await body(apply => outstandingApply = apply).ConfigureAwait(false);
    } finally {
      if (outstandingApply.IsCompleted) {
        _releaseStreamAffinityGate(streamId, perspectiveName, gateEntry, abandoned: false);
      } else {
        gateEntry.Path = "drain-abandoned";
        var release = outstandingApply.ContinueWith(
          static (_, state) => {
            var (worker, stream, perspective, entry) = ((PerspectiveWorker, Guid, string, StreamAffinityGateEntry))state!;
            worker._releaseStreamAffinityGate(stream, perspective, entry, abandoned: true);
          },
          (this, streamId, perspectiveName, gateEntry),
          CancellationToken.None,
          TaskContinuationOptions.ExecuteSynchronously,
          TaskScheduler.Default);
        // Tracked until it has run, so stopping the worker waits for it: a stopped worker holds no gate.
        _abandonedApplyReleases.TryAdd(release, 0);
        _ = release.ContinueWith(
          static (done, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(done, out _),
          _abandonedApplyReleases,
          CancellationToken.None,
          TaskContinuationOptions.ExecuteSynchronously,
          TaskScheduler.Default);
      }
    }
  }

  /// <summary>
  /// Frees a gate its apply has finished with, announces it through
  /// <see cref="OnStreamAffinityGateReleased"/>, and gives the idle sweep its chance to run.
  /// </summary>
  /// <remarks>
  /// The release is announced after the hold is cleared and before the semaphore lets the next applier
  /// in. Announced after it, the next applier could take the gate, finish and announce its own release
  /// on another thread first, so subscribers would see releases out of order.
  /// </remarks>
  private void _releaseStreamAffinityGate(
      Guid streamId, string perspectiveName, StreamAffinityGateEntry gateEntry, bool abandoned) {
    Interlocked.Exchange(ref gateEntry.LastActivityTicks, _timeProvider.GetUtcNow().UtcTicks);
    _markAffinityReleased(gateEntry);
    try {
      _raiseStreamAffinityGateReleased(new AffinityGateRelease(streamId, perspectiveName, abandoned));
    } finally {
      _ = gateEntry.Semaphore.Release();
    }
    _sweepIdleStreamAffinityGatesIfDue();
  }

  private void _raiseStreamAffinityGateReleased(AffinityGateRelease release) {
    var handler = OnStreamAffinityGateReleased;
    if (handler is null) {
      return;
    }
    try {
      handler(release);
    } catch (Exception ex) {
      // A monitoring subscriber must not break the release path; the gate is already free.
      LogAffinityGateReleasedHandlerFailed(_logger, ex, release.PerspectiveName, release.StreamId);
    }
  }

  /// <summary>
  /// Waits for every abandoned apply still holding a gate to end and release it. Runs as the worker
  /// stops, after its consumer loops have ended, so a stopped worker holds no gate and no apply of its
  /// is still running. A hung apply holds the stop only as long as the host's own stop timeout allows.
  /// </summary>
  private Task _awaitAbandonedApplyReleasesAsync() {
    var pending = _abandonedApplyReleases.Keys;
    if (pending.Count == 0) {
      return Task.CompletedTask;
    }
    LogAwaitingAbandonedApplies(_logger, pending.Count);
    return Task.WhenAll(pending);
  }

  [LoggerMessage(EventId = 75, Level = LogLevel.Warning,
    Message = "A handler of OnStreamAffinityGateReleased threw for perspective {PerspectiveName} on stream {StreamId}; the gate was released regardless")]
  static partial void LogAffinityGateReleasedHandlerFailed(ILogger logger, Exception ex, string perspectiveName, Guid streamId);

  [LoggerMessage(EventId = 77, Level = LogLevel.Warning,
    Message = "Disposing the scope of an abandoned apply failed for perspective {PerspectiveName} on stream {StreamId}; the affinity gate was released regardless")]
  static partial void LogAbandonedApplyScopeDisposeFailed(ILogger logger, Exception ex, string perspectiveName, Guid streamId);

  [LoggerMessage(EventId = 76, Level = LogLevel.Information,
    Message = "PerspectiveWorker stopping: waiting for {Count} abandoned apply(s) to end and release their affinity gates")]
  static partial void LogAwaitingAbandonedApplies(ILogger logger, int count);

  /// <summary>One affinity gate held by an apply in progress: who holds it, where it is, and for how long.</summary>
  /// <docs>operations/workers/perspective-worker#affinity-hold-watchdog</docs>
  public readonly record struct AffinityHold(Guid StreamId, string PerspectiveName, string Path, string Phase, TimeSpan Held);

  /// <summary>
  /// One release of an affinity gate, raised through <see cref="OnStreamAffinityGateReleased"/>.
  /// </summary>
  /// <param name="StreamId">The stream whose gate went free.</param>
  /// <param name="PerspectiveName">The perspective whose gate went free.</param>
  /// <param name="Abandoned">True when the apply that held the gate had been abandoned by its consumer
  /// and the gate was held until that apply ended.</param>
  /// <docs>operations/workers/perspective-worker#processing-hooks</docs>
  public readonly record struct AffinityGateRelease(Guid StreamId, string PerspectiveName, bool Abandoned);

  private void _markAffinityHeld(StreamAffinityGateEntry entry, string path) {
    entry.Path = path;
    entry.Phase = "entered";
    Interlocked.Exchange(ref entry.LastWarnedTicks, 0);
    Interlocked.Exchange(ref entry.HeldSinceTicks, _timeProvider.GetUtcNow().UtcTicks);
  }

  private static void _markAffinityReleased(StreamAffinityGateEntry entry) {
    Interlocked.Exchange(ref entry.HeldSinceTicks, 0);
    entry.Phase = string.Empty;
  }

  /// <summary>Records what the holder of (stream, perspective) is doing, for the watchdog to name.</summary>
  private void _markAffinityPhase(Guid streamId, string perspectiveName, string phase) {
    if (_streamAffinityGates.TryGetValue((streamId, perspectiveName), out var entry)) {
      entry.Phase = phase;
    }
  }

  /// <summary>The held gates aged against <paramref name="now"/>, longest first, with their entries.</summary>
  private List<(StreamAffinityGateEntry Entry, AffinityHold Hold)> _affinityHoldsOlderThan(long olderThanTicks, long now) {
    var holds = new List<(StreamAffinityGateEntry Entry, AffinityHold Hold)>();
    foreach (var (key, entry) in _streamAffinityGates) {
      var since = Interlocked.Read(ref entry.HeldSinceTicks);
      if (since == 0) {
        continue;
      }
      var held = now - since;
      if (held < olderThanTicks) {
        continue;
      }
      holds.Add((entry, new AffinityHold(key.StreamId, key.PerspectiveName, entry.Path, entry.Phase, TimeSpan.FromTicks(Math.Max(0L, held)))));
    }
    holds.Sort(static (a, b) => b.Hold.Held.CompareTo(a.Hold.Held));
    return holds;
  }

  /// <summary>
  /// The affinity gates held for at least <paramref name="olderThan"/>, longest first. A live stall
  /// read as one drain consumer holding a gate against an idle database, with nothing in the logs to
  /// say which stream, which perspective or which step; this answers that question.
  /// </summary>
  /// <param name="olderThan">Minimum hold age to include; <see cref="TimeSpan.Zero"/> lists every hold.</param>
  /// <param name="nowUtcTicks">The clock to age against; defaults to the worker's clock.</param>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerAffinityHoldWatchdogTests.cs</tests>
  internal IReadOnlyList<AffinityHold> SnapshotAffinityHolds(TimeSpan olderThan, long? nowUtcTicks = null) {
    var now = nowUtcTicks ?? _timeProvider.GetUtcNow().UtcTicks;
    return [.. _affinityHoldsOlderThan(olderThan.Ticks, now).Select(static h => h.Hold)];
  }

  /// <summary>
  /// Names, at Warning, every affinity gate held longer than
  /// <see cref="PerspectiveStreamAffinityOptions.LongHoldWarning"/>: once when the hold crosses the
  /// threshold and once per threshold thereafter while it persists. Returns how many were named.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerAffinityHoldWatchdogTests.cs</tests>
  internal int ReportLongAffinityHolds(long? nowUtcTicks = null) {
    var threshold = _streamAffinityOptions.LongHoldWarning;
    if (threshold <= TimeSpan.Zero) {
      return 0;
    }
    var now = nowUtcTicks ?? _timeProvider.GetUtcNow().UtcTicks;
    var reported = 0;
    foreach (var (entry, hold) in _affinityHoldsOlderThan(threshold.Ticks, now)) {
      var lastWarned = Interlocked.Read(ref entry.LastWarnedTicks);
      if (lastWarned != 0 && now - lastWarned < threshold.Ticks) {
        continue;
      }
      Interlocked.Exchange(ref entry.LastWarnedTicks, now);
      LogAffinityGateHeldTooLong(_logger, hold.PerspectiveName, hold.StreamId, hold.Held.TotalSeconds, hold.Phase, hold.Path);
      reported++;
    }
    return reported;
  }

  /// <summary>
  /// The one periodic task in this worker; it exists to speak when nothing else moves. The idle sweep
  /// runs on gate releases, so a consumer stuck inside an apply never triggers it. This timer does.
  /// </summary>
  private async Task _runAffinityWatchdogAsync(CancellationToken ct) {
    var threshold = _streamAffinityOptions.LongHoldWarning;
    if (threshold <= TimeSpan.Zero) {
      return;
    }
    var interval = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(5).Ticks, threshold.Ticks / 2));
    using var timer = new PeriodicTimer(interval, _timeProvider);
    // Cancellation disposes the timer, which completes a pending tick with false and ends the loop on
    // its normal path: no exception to catch, and a token already canceled ends it before the first tick.
    await using var stop = ct.Register(static state => ((PeriodicTimer)state!).Dispose(), timer);
    while (await timer.WaitForNextTickAsync(CancellationToken.None).ConfigureAwait(false)) {
      ReportLongAffinityHolds();
    }
  }

  /// <summary>
  /// Activity-triggered sweep of <see cref="_streamAffinityGates"/>. Called from every
  /// gate release; throttled to run at most once per
  /// <see cref="PerspectiveStreamAffinityOptions.SweepInterval"/> via a single CAS so a
  /// hot release path doesn't pay for a dictionary walk on every event.
  /// </summary>
  /// <remarks>
  /// An entry is eligible for eviction when:
  /// <list type="bullet">
  ///   <item><description>Its <c>LastActivityTicks</c> is older than now − <see cref="PerspectiveStreamAffinityOptions.IdleEvictionWindow"/>, AND</description></item>
  ///   <item><description>Its semaphore is currently free (<c>CurrentCount == 1</c>) — i.e., no waiter is parked and no holder is active.</description></item>
  /// </list>
  /// Removal uses the key+value overload of <see cref="ConcurrentDictionary{TKey,TValue}.TryRemove(System.Collections.Generic.KeyValuePair{TKey,TValue})"/>
  /// so a racing acquire that just touched the same entry can't be evicted under it —
  /// the racing path adds a fresh entry via <c>GetOrAdd</c> and proceeds.
  /// </remarks>
  private void _sweepIdleStreamAffinityGatesIfDue() {
    var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
    var prevSweepTicks = Interlocked.Read(ref _lastStreamAffinitySweepTicks);
    var sweepIntervalTicks = _streamAffinityOptions.SweepInterval.Ticks;
    if (nowTicks - prevSweepTicks < sweepIntervalTicks) {
      return;
    }
    SweepStreamAffinityGatesIfRaceWon(nowTicks, prevSweepTicks);
  }

  /// <summary>
  /// Performs the affinity-gate sweep only for the caller that wins the interval.
  /// </summary>
  /// <remarks>
  /// Internal rather than private so the losing side can be driven with a stale expected value
  /// instead of a real race between two releasers. A loser that swept anyway would dispose gates a
  /// concurrent applier is about to acquire.
  /// </remarks>
  internal void SweepStreamAffinityGatesIfRaceWon(long nowTicks, long prevSweepTicks) {
    // Single CAS so only one releaser performs the sweep this cycle; all others observe the
    // updated timestamp and short-circuit on their next release.
    if (Interlocked.CompareExchange(ref _lastStreamAffinitySweepTicks, nowTicks, prevSweepTicks) != prevSweepTicks) {
      return;
    }
    var idleCutoffTicks = nowTicks - _streamAffinityOptions.IdleEvictionWindow.Ticks;
    foreach (var (key, entry) in _streamAffinityGates) {
      var lastActivity = Interlocked.Read(ref entry.LastActivityTicks);
      if (lastActivity > idleCutoffTicks) {
        continue;
      }
      if (entry.Semaphore.CurrentCount != 1) {
        continue;
      }
      // KeyValuePair-overload TryRemove: a concurrent acquirer that re-stamped LastActivity
      // will have replaced the entry via GetOrAdd? No — GetOrAdd uses the same instance.
      // To prevent racing eviction, we re-check LastActivity once more *after* the candidate
      // selection and use the KVP overload so only the exact (key, entry) pair we identified
      // is removed. Any concurrent activity that re-touched the same entry will still be
      // visible to subsequent acquirers because they get a fresh entry from GetOrAdd if this
      // one is gone.
      if (Interlocked.Read(ref entry.LastActivityTicks) > idleCutoffTicks) {
        continue;
      }
      if (_streamAffinityGates.TryRemove(new KeyValuePair<(Guid StreamId, string PerspectiveName), StreamAffinityGateEntry>(key, entry))) {
        entry.Dispose();
      }
    }
  }

  /// <summary>
  /// Drains <see cref="_completionStrategy"/>'s pending queues + the perspective event completion
  /// queue, writes each item to the appropriate Phase C channel (fire-and-forget), and marks
  /// the strategy entries as "Sent". Returns counts for local acknowledgement.
  /// </summary>
  private async Task<(int CompletionCount, int FailureCount)> _flushPendingCompletionsToChannelsAsync(
    CancellationToken ct) {
    // #3008 (F3): a drain pair hands its completions over as it ends, beside the consumers' batch flushes; one flush at a
    // time, so two never take the same pending entries and send them twice.
    await _completionFlushGate.WaitAsync(ct).ConfigureAwait(false);
    try {
      return await _flushPendingCompletionsToChannelsUnderGateAsync(ct).ConfigureAwait(false);
    } finally {
      _completionFlushGate.Release();
    }
  }

  private readonly SemaphoreSlim _completionFlushGate = new(1, 1);

  private async Task<(int CompletionCount, int FailureCount)> _flushPendingCompletionsToChannelsUnderGateAsync(
    CancellationToken ct) {
    var pendingCompletions = _completionStrategy.GetPendingCompletions();
    var pendingFailures = _completionStrategy.GetPendingFailures();

    foreach (var tc in pendingCompletions) {
      await _perspectiveCompletionChannel.EnqueueCursorAsync(tc.Completion, ct).ConfigureAwait(false);
    }
    foreach (var f in pendingFailures.Select(tc => tc.Completion)) {
      await _failureChannel.EnqueueAsync(WorkCategory.PerspectiveEvent, new MessageFailure {
        MessageId = f.LastEventId,
        CompletedStatus = MessageProcessingStatus.None,
        Error = f.Error,
        Reason = MessageFailureReason.Unknown,
      }, ct).ConfigureAwait(false);
    }
    while (_pendingEventCompletions.TryDequeue(out var ec)) {
      await _perspectiveCompletionChannel.EnqueueEventWorkIdAsync(ec.EventWorkId, ct).ConfigureAwait(false);
    }

    _completionStrategy.MarkAsSent(pendingCompletions, pendingFailures, _timeProvider.GetUtcNow());
    return (pendingCompletions.Length, pendingFailures.Length);
  }

  /// <summary>
  /// Drain mode: processes perspective events for leased streams via batch-fetch + RunWithEventsAsync.
  /// Single SQL round-trip for all events, pre-deserialized, perspectives run with pre-fetched events.
  /// Full lifecycle chain: PrePerspective → RunWithEvents → PostPerspective → signal coordinator.
  /// PostAllPerspectives + PostLifecycle fire via FirePostLifecycleDetachedAsync after this returns.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#the-perspective-work-pipeline</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDrainModeLifecycleTests.cs</tests>
  private async Task _processDrainModeStreamsAsync(
      AsyncServiceScope scope,
      List<Guid> streamIds,
      ConcurrentDictionary<Guid, (MessageEnvelope<IEvent> Envelope, Guid StreamId)> batchProcessedEvents,
      ConcurrentDictionary<Guid, bool> batchIsNewByEventId,
      ILifecycleCoordinator? lifecycleCoordinator,
      ConcurrentDictionary<(Guid StreamId, string PerspectiveName), byte> appliedGroups,
      CancellationToken cancellationToken) {
    var workCoordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();

    // #3194: bracket the whole drain batch (fetch + cursor prefetch + apply) so claim cycles do not
    // re-offer streams whose fetch/rewind/apply is already actively in flight on this instance.
    foreach (var sid in streamIds) {
      _perspectiveDrainChannel.MarkDraining(sid);
    }
    try {
      var fetchResult = await _tryFetchAndDeserializeDrainModeEventsAsync(
        scope, workCoordinator, streamIds, lifecycleCoordinator, cancellationToken);
      if (fetchResult is null) {
        return;
      }
      var (typedEvents, rawByEventId) = fetchResult.Value;

      var typeNameCache = _buildDrainModeTypeNameCache(typedEvents);
      var eventsByStream = _groupAndDedupeDrainModeEventsByStream(typedEvents, rawByEventId);

      var cursorsReadFor = await _prefetchMissingDrainModeCursorsAsync(scope, eventsByStream.Keys, cancellationToken);

      var drainBatchContext = new DrainBatchContext(
        rawByEventId, typeNameCache, batchProcessedEvents, batchIsNewByEventId, lifecycleCoordinator, appliedGroups, cursorsReadFor);
      if (eventsByStream.Any(stream => _collectDrainModePerspectiveNames(stream.Value, typeNameCache)
            .Any(name => _isBatched(_writeModeOf(name))))) {
        // #2246: the first lap of every stream is applied as one set-based batch; later laps run per pair.
        await _processDrainModeStreamsSetBasedAsync(scope, workCoordinator, eventsByStream, drainBatchContext, cancellationToken).ConfigureAwait(false);
        return;
      }
      await Parallel.ForEachAsync(
        eventsByStream,
        new ParallelOptions {
          MaxDegreeOfParallelism = _effectiveWidth(),
          CancellationToken = cancellationToken
        },
        (streamGroup, ct) => new ValueTask(_processDrainModeStreamAsync(
          scope, workCoordinator, streamGroup.Key, streamGroup.Value, drainBatchContext, ct)));
    } finally {
      foreach (var sid in streamIds) {
        _perspectiveDrainChannel.MarkDrained(sid);
      }
    }
  }

  /// <summary>
  /// Drain-mode prerequisites + batch fetch + typed deserialization. Returns null whenever
  /// downstream processing should be skipped (missing dependencies, no rows, or zero typed envelopes produced) so the
  /// caller can short-circuit cleanly. Rows that cannot be read are failed for retry before it returns (#1983).
  /// </summary>
  private async Task<(List<MessageEnvelope<IEvent>> TypedEvents, ILookup<Guid, StreamEventData> RawByEventId)?> _tryFetchAndDeserializeDrainModeEventsAsync(
      AsyncServiceScope scope,
      IWorkCoordinator workCoordinator,
      List<Guid> streamIds,
      ILifecycleCoordinator? lifecycleCoordinator,
      CancellationToken cancellationToken) {
    var eventStore = scope.ServiceProvider.GetService<IEventStore>();

    // Only a missing store stops the drain before the fetch. A host with no event types or no perspective map (no
    // registry, or an empty one) still fetches what its claim leased, so the rows nothing here applies are concluded
    // below (#2142) rather than leased again for ever; it applies nothing, as before.
    if (eventStore is null) {
      LogDrainSkippedNoEventStore(_logger, streamIds.Count);
      return null;
    }

    // Batch-fetch all events for leased streams in a single SQL call.
    var rawEvents = await workCoordinator.GetStreamEventsAsync(
      _instanceProvider.InstanceId, [.. streamIds], cancellationToken);

    if (rawEvents.Count == 0) {
      // #679 reactive orphan disposal: an empty join for leased streams means the rows'
      // source events are absent from the event store. Rows attempted past
      // MaxPerspectiveEventAttempts with no surviving event are unprojectable orphans that
      // would otherwise re-claim forever (the hard wedge). Dispose them ON CONTACT here,
      // keyed on attempts — the joined-row dead-letter cap (FilterDeadLetteredAsync) can
      // never see them because the join is empty. The age-bounded maintenance sweep (#687)
      // is the backstop; this closes the burst-livelock window between sweeps.
      if (_options.MaxPerspectiveEventAttempts is int maxAttempts) {
        try {
          var reaped = await workCoordinator.ReapExhaustedOrphanedPerspectiveRowsAsync(
            _instanceProvider.InstanceId, streamIds, maxAttempts, cancellationToken).ConfigureAwait(false);
          if (reaped > 0) {
            LogOrphanedPerspectiveRowsReaped(_logger, reaped);
            _deadLetterMetrics?.Added.Add(reaped,
              new KeyValuePair<string, object?>("source_table", DeadLetterSourceTable.PERSPECTIVE_EVENTS),
              new KeyValuePair<string, object?>(METRIC_TAG_REASON, "PerspectiveSourceEventMissing"));
          }
        } catch (Exception ex) when (ex is not OperationCanceledException) {
#pragma warning disable CA1848
          _logger.LogWarning(ex, "Reactive orphan disposal failed for {StreamCount} stream(s) — the #687 maintenance sweep remains the backstop", streamIds.Count);
#pragma warning restore CA1848
        }
      }
      return null;
    }

    // v0.502 slice C.4c — pre-apply dead-letter filter. Any row whose attempts have
    // exceeded MaxPerspectiveEventAttempts gets moved to wh_dead_letters BEFORE we
    // pay the deserialization + apply cost. One-based attempts semantic (same as
    // wh_inbox + wh_outbox): the row arrives here post-claim with attempts=N on the
    // Nth attempt, so MaxPerspectiveEventAttempts=10 permits 10 attempts and dead-
    // letters on the 11th. Wired only when IDeadLetterStore + IGenerationProvider
    // are both present; otherwise the row stays in wh_perspective_events and is
    // re-claimed by the orphan path as before (legacy v0.501 behavior).
    rawEvents = await FilterDeadLetteredAsync(rawEvents, cancellationToken).ConfigureAwait(false);
    // #2591: a row the read returned without its event (a reaped body) is failed by name, alone; the rest go on.
    rawEvents = await FailRowsReadWithoutTheirEventAsync(rawEvents, cancellationToken).ConfigureAwait(false);
    if (rawEvents.Count == 0) {
      return null;
    }
    // #2601: a row leased again and again with no failure is one nothing runs; it is warned about and counted.
    _warnRowsLeasedWithoutFailure(rawEvents);

    // #1759: a row in the cooldown cache was applied by an earlier session of its stream and is only waiting for its
    // completion to delete it; the cooldown partition below would discard it after parsing. Parse only the rest. Every
    // row stays in the lookup, so a perspective whose own row is cooled still sees it as cooled.
    var rowsToParse = _rowsOutsideCooldown(rawEvents, _recentlyProcessedEventCache, lifecycleCoordinator);
    if (rowsToParse.Count == 0) {
      return null;
    }

    // Deserialize raw events into typed envelopes (AOT-safe). A row that cannot be read fails (#1983).
    var eventTypes = _eventTypeProvider.GetEventTypes();
    var rowErrors = new Dictionary<Guid, Exception>();
    // #2850: the keys every protected row of the batch needs, resolved in one call and held for the read, so the store's own
    // per-row entry finds each one cached.
    var leases = Whizbang.Core.DataProtection.ProtectedPayloadLeases.From(scope.ServiceProvider);
    await using var keys = await leases.PrefetchForStreamEventsAsync(rowsToParse, eventTypes, cancellationToken).ConfigureAwait(false);
    var typedEvents = _deserializeDrainRows(eventStore, rowsToParse, eventTypes, rowErrors);
    // #2918: the keys every protected model the batch's perspectives load, apply, snapshot and save is sealed under, for
    // the subjects its events name, resolved in one call before anything is applied, so no model waits for the key store.
    await leases.PrefetchDocumentKeysAsync(typedEvents.Select(static e => (object?)e.Payload), cancellationToken).ConfigureAwait(false);
    var converted = _readAgainAsStored(scope.ServiceProvider.GetService<MessageUpcasterPipeline>(), eventStore, rowsToParse, typedEvents, eventTypes, rowErrors);
    var nothingToApply = await _failUnreadableDrainRowsAsync(
      rowsToParse, typedEvents, eventTypes, converted, rowErrors,
      ConsumedMessageTypes.HandledCollectiveEventTypes(scope.ServiceProvider), cancellationToken).ConfigureAwait(false);

    if (_perspectivesPerEventType is null) {
      // No perspective here: concluding the rows nothing applies was all there was to do.
      _completeCollectiveSinkWorkRows([.. nothingToApply.Select(static row => row.EventWorkId)]);
      return null;
    }
    // #2601: a flagged cursor whose rows hold no event its perspective applies forms no pair below; it is rewound here.
    var settled = await _settleRowsWithNothingToApplyAsync(
      workCoordinator, rowsToParse, typedEvents, nothingToApply, converted, _perspectivesPerEventType, cancellationToken).ConfigureAwait(false);
    rawEvents = _withoutSettled(rawEvents, typedEvents, settled);
    if (typedEvents.Count == 0) {
      _warnNothingWasRead(rowsToParse.Count, settled.Count);
      return null;
    }

    // Build a lookup from raw event ID → StreamEventData list for work IDs (needed for completion).
    // The same event can appear multiple times when multiple perspectives reference it
    // (get_stream_events joins perspective_events × event_store). Each row has a unique EventWorkId
    // that must be completed individually.
    var rawByEventId = rawEvents.ToLookup(r => r.EventId);
    // #2933: each row's verdict against its perspective's cursor, carried to the runner on the event's envelope.
    FollowsCursorOrder.Carry(typedEvents, rawByEventId);
    return (typedEvents, rawByEventId);
  }

  // Rows that were settled explain themselves: a converter declined them, or what it made is another perspective's.
  private void _warnNothingWasRead(int rows, int settled) {
    if (settled == 0) {
#pragma warning disable CA1848
      _logger.LogWarning("Drain mode: DeserializeStreamEvents returned 0 typed events from {RawCount} raw events", rows);
#pragma warning restore CA1848
    }
  }

  // Settled rows are done, so no runner is given their events beside the ones it does apply.
  private static List<StreamEventData> _withoutSettled(List<StreamEventData> rows, List<MessageEnvelope<IEvent>> typedEvents, HashSet<Guid> settled) {
    if (settled.Count == 0) {
      return rows;
    }
    List<StreamEventData> left = [.. rows.Where(row => !settled.Contains(row.EventWorkId))];
    var events = left.Select(static row => row.EventId).ToHashSet();
    typedEvents.RemoveAll(e => !events.Contains(e.MessageId.Value));
    return left;
  }

  /// <summary>
  /// Takes each fetched row whose event the read could not return (<see cref="StreamEventData.UnreadableReason"/>) out of
  /// the batch, alone and by name, and returns the rest in their order (#2591):
  /// </summary>
  /// <remarks>
  /// <list type="bullet">
  /// <item><description>
  /// <b>An ephemeral event whose body was reaped</b> (<see cref="StreamEventData.BODY_REAPED"/>) is dead-lettered on
  /// first sight with <see cref="MessageFailureReason.EventBodyMissing"/>, and logged at Warning (EventId 84): the body
  /// never comes back, so a retry would only be spent. When this worker has no dead-letter store, or the move fails, the
  /// row is failed for the bounded retry instead (EventId 86), so it is never leased again with nothing recorded.
  /// </description></item>
  /// <item><description>
  /// <b>Any other event without a body</b> (<see cref="StreamEventData.BODY_MISSING"/>) is failed through the failure
  /// channel with <see cref="MessageFailureReason.EventBodyMissing"/> and logged at Error (EventId 85): a Sourced body is
  /// never reaped, so its absence means something else is wrong. The database backs the retry off, and the pre-apply
  /// dead-letter filter (<see cref="FilterDeadLetteredAsync"/>) moves the row once its failures pass
  /// <see cref="PerspectiveWorkerOptions.MaxPerspectiveEventAttempts"/>.
  /// </description></item>
  /// </list>
  /// Before, the read cast the missing body and threw, so the whole batch was lost, released, and leased again with the
  /// same row in it: nothing was ever recorded against the row, and every batch it joined failed.
  /// </remarks>
  /// <docs>operations/workers/perspective-worker#unreadable-stored-events</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerUnreadableFetchedRowTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.cs:AReapedStreamSharingABatch_FailsOnlyItself_AndIsDeadLetteredOnFirstSightAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.cs:AStreamMissingASourcedBody_FailsOnlyItself_IsRetriedBoundedly_AndIsDeadLetteredAtErrorAsync</tests>
  internal async Task<List<StreamEventData>> FailRowsReadWithoutTheirEventAsync(
      List<StreamEventData> rows, CancellationToken cancellationToken) {
    List<StreamEventData>? readable = null;
    for (var i = 0; i < rows.Count; i++) {
      var row = rows[i];
      if (row.UnreadableReason is null) {
        readable?.Add(row);
        continue;
      }
      readable ??= rows.GetRange(0, i);
      var error = $"Perspective {row.PerspectiveName} cannot read event {row.EventId} (version {row.Version}, type {row.EventType}) "
        + $"of stream {row.StreamId}: {row.UnreadableReason}";
      if (string.Equals(row.UnreadableReason, StreamEventData.BODY_REAPED, StringComparison.Ordinal)) {
        if (await _tryDeadLetterReapedRowAsync(row, error, cancellationToken).ConfigureAwait(false)) {
          continue;
        }
      } else {
        LogRowWithoutItsBody(_logger, row.PerspectiveName, row.StreamId, row.EventId, row.Version, row.EventType,
          row.UnreadableReason, row.Failures);
      }
      await _parkLeasedRowsAsync([row.EventWorkId], error, MessageFailureReason.EventBodyMissing, cancellationToken).ConfigureAwait(false);
    }
    return readable ?? rows;
  }

  /// <summary>
  /// Dead-letters a row whose ephemeral body was reaped, with the one dead-letter record and count. False, with a Warning
  /// that says why, when this worker has no dead-letter store or the move fails: the caller then fails the row for retry.
  /// </summary>
  private async Task<bool> _tryDeadLetterReapedRowAsync(StreamEventData row, string error, CancellationToken cancellationToken) {
    var (isHeld, failure) = await _tryDeadLetterRowAsync(row, MessageFailureReason.EventBodyMissing, error, cancellationToken).ConfigureAwait(false);
    if (isHeld) {
      LogReapedRowDeadLettered(_logger, row.PerspectiveName, row.StreamId, row.EventId, row.Version, row.EventType);
    } else {
      LogReapedRowNotDeadLettered(_logger, failure, row.PerspectiveName, row.StreamId, row.EventId, row.Version, row.EventType);
    }
    return isHeld;
  }

  /// <summary>
  /// Dead-letters one leased row under <paramref name="reason"/>, with its one record and count. False when this worker has
  /// no dead-letter store, or when the move failed, with what failed it: the caller logs that and fails the row for retry.
  /// </summary>
  private async Task<(bool IsHeld, Exception? Failure)> _tryDeadLetterRowAsync(
      StreamEventData row, MessageFailureReason reason, string error, CancellationToken cancellationToken) {
    if (!_deadLetterStore.IsConfigured) {
      return (false, null);
    }
    try {
      await _deadLetterStore.MoveAsync(
        deadLetterId: (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(),
        sourceTable: DeadLetterSourceTable.PERSPECTIVE_EVENTS,
        sourceId: row.EventWorkId,
        failureReason: reason,
        errorText: error,
        instanceId: _instanceProvider.InstanceId,
        generation: _generationProvider.GetGeneration(),
        ct: cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) {
      // Not swallowed: the caller logs it, and fails the row for retry.
      return (false, ex);
    }
    _deadLetterMetrics?.Added.Add(1,
      new KeyValuePair<string, object?>("source_table", DeadLetterSourceTable.PERSPECTIVE_EVENTS),
      new KeyValuePair<string, object?>(METRIC_TAG_REASON, reason.ToString()));
    DeadLetterLog.MessageDeadLettered(_logger, _deadLetterLevel, exception: null, row.EventWorkId, row.EventType, reason.ToString(), error);
    return (true, null);
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property.")]
  [LoggerMessage(EventId = 84, Level = LogLevel.Warning,
    Message = "Perspective {PerspectiveName} cannot read event {EventId} (version {Version}, type {EventType}) of stream {StreamId}: "
            + "the event is ephemeral and its body was reaped past its retention. The row is dead-lettered on first sight; "
            + "the rest of the batch is applied")]
  static partial void LogReapedRowDeadLettered(ILogger logger, string? perspectiveName, Guid streamId, Guid eventId, long? version,
    string eventType);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property.")]
  [LoggerMessage(EventId = 85, Level = LogLevel.Error,
    Message = "Perspective {PerspectiveName} cannot read event {EventId} (version {Version}, type {EventType}) of stream {StreamId}: "
            + "{Reason}. Something other than the ephemeral reap deleted it. The row is failed alone (failures before this "
            + "one: {Failures}) and dead-lettered once its failures pass MaxPerspectiveEventAttempts; the rest of the batch is applied")]
  static partial void LogRowWithoutItsBody(ILogger logger, string? perspectiveName, Guid streamId, Guid eventId, long? version,
    string eventType, string reason, int failures);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property.")]
  [LoggerMessage(EventId = 86, Level = LogLevel.Warning,
    Message = "Perspective {PerspectiveName} cannot read event {EventId} (version {Version}, type {EventType}) of stream {StreamId}: "
            + "the event is ephemeral and its body was reaped, but the row could not be dead-lettered (no dead-letter store "
            + "is registered, or the move failed). It is failed for the bounded retry instead")]
  static partial void LogReapedRowNotDeadLettered(ILogger logger, Exception? exception, string? perspectiveName, Guid streamId,
    Guid eventId, long? version, string eventType);

  /// <summary>
  /// Reads the fetched rows into typed envelopes. When the read throws for the batch (a store or decorator that does not skip a row
  /// it cannot read), each row is read on its own, so the rows that can be read still are and the one that cannot is
  /// identified; its exception is kept in <paramref name="rowErrors"/> for the failure recorded against it.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#unreadable-stored-events</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.UnreadableRows.cs:DrainMode_ReadThrowsForOneRow_AppliesTheRestAndFailsThatRowAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.UnreadableRows.cs:DrainMode_ReadThrowsForEveryRow_FailsEveryRowAsync</tests>
  private List<MessageEnvelope<IEvent>> _deserializeDrainRows(
      IEventStore eventStore, IReadOnlyList<StreamEventData> rows, IReadOnlyList<Type> eventTypes, Dictionary<Guid, Exception> rowErrors) {
    try {
      return eventStore.DeserializeStreamEvents(rows, eventTypes);
    } catch (Exception batchFailure) {
      LogDrainReadSplitByRow(_logger, batchFailure, rows.Count);
      var typed = new List<MessageEnvelope<IEvent>>(rows.Count);
      foreach (var row in rows) {
        try {
          typed.AddRange(eventStore.DeserializeStreamEvents([row], eventTypes));
        } catch (Exception rowFailure) {
          // Not swallowed: the row is failed with this exception and logged by _failUnreadableDrainRowsAsync.
          rowErrors[row.EventId] = rowFailure;
        }
      }
      return typed;
    }
  }

  /// <summary>
  /// Fails every fetched row whose event could not be read: the read threw for it, or the store skipped it. Each row
  /// is reported through the failure channel, so the database records the failure, backs the retry off, and the
  /// pre-apply dead-letter filter (<see cref="FilterDeadLetteredAsync"/>) moves it once its failures pass
  /// <see cref="PerspectiveWorkerOptions.MaxPerspectiveEventAttempts"/>, with the one dead-letter record (#1983).
  /// </summary>
  /// <remarks>
  /// A row whose event type this service does not register is not failed: a rolling deploy can lease an event of a
  /// type only the newer version knows to an older instance, and counting it toward the bound there would dead-letter
  /// an event an instance that can read it is about to apply. It stays leased as before and is picked up again.
  /// A <c>__collective__</c> row is the exception (#2142): the store routes every collective event it keeps to the
  /// sink, whether or not a handler here applies it, so an unknown type on that row means no handler on this service
  /// applies it. Left alone, such a row was claimed and re-offered on every poll and crowded the rest of the backlog
  /// out of the claim; it is completed without applying instead (<see cref="_completeUnhandledCollectiveRows"/>).
  /// Whether a handler here applies the type is the consumer registry's answer (#2145,
  /// <see cref="IConsumerRegistry.GetHandledCollectiveEventTypes"/>), the one the startup associations step gates the
  /// store on, so the two cannot disagree. A type the registry lists that this instance cannot resolve is left alone like
  /// any unknown type; a registry that cannot say leaves #2142's test: a type this service does not know.
  /// A row of a message local types only represent (#3374) is known by the refusal the store throws when none can hold it:
  /// that is this build's gap, so it is failed as one and a later build gets the event back. Skipped without one, another
  /// local type is what reads it, and this row, which the database queued by the message's name, has nothing to apply.
  /// Before, an unreadable row recorded nothing: its lease lapsed, it was claimed again and failed to read again,
  /// forever, and a read that threw held back every other row fetched with it.
  /// </remarks>
  /// <docs>operations/workers/perspective-worker#unreadable-stored-events</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.UnreadableRows.cs:DrainMode_StoreSkipsARowItCannotRead_FailsThatRowAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.UnreadableRows.cs:DrainMode_RowOfATypeThisServiceDoesNotKnow_IsNotFailedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.UnreadableRows.cs:DrainMode_CollectiveRowsNoHandlerHereApplies_AreCompletedWithoutApplying_WarnedOncePerTypeAndCountedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.CollectiveGate.cs:DrainMode_CollectiveRowOfAKnownTypeTheRegistrySaysNoHandlerApplies_IsCompleted_NotFailedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.CollectiveGate.cs:DrainMode_CollectiveRowOfAHandledType_ThatCannotBeRead_IsFailedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.CollectiveGate.cs:DrainMode_CollectiveRowOfAHandledTypeThisInstanceCannotResolve_IsLeftAloneAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.CollectiveGate.cs:DrainMode_RegistryThatCannotAnswer_CompletesACollectiveRowOfATypeThisServiceDoesNotKnowAsync</tests>
  /// <returns>The rows that were not read because there is nothing in them for their perspective.</returns>
  private async Task<List<StreamEventData>> _failUnreadableDrainRowsAsync(
      List<StreamEventData> rows, List<MessageEnvelope<IEvent>> typedEvents, IReadOnlyList<Type> eventTypes,
      ConvertedRows converted, Dictionary<Guid, Exception> rowErrors, IReadOnlyList<string>? handledCollectiveTypes, CancellationToken ct) {
    var read = new HashSet<Guid>(typedEvents.Count);
    foreach (var envelope in typedEvents) {
      read.Add(envelope.MessageId.Value);
    }
    if (read.Count >= rows.Count) {
      return [];
    }
    var typeMap = EventTypeMatchingHelper.BuildTypeLookup([.. eventTypes, .. converted.Types]);
    var failed = new List<StreamEventData>();
    var unhandled = new List<StreamEventData>();
    List<StreamEventData> nothingToApply = [.. rows.Where(row => converted.NothingToApply.Contains(row.EventId))];
    HashSet<string>? handledCollective = null;
    foreach (var row in rows.Where(row => !read.Contains(row.EventId) && !converted.NothingToApply.Contains(row.EventId))) {
      switch (_fateOf(row, typeMap, rowErrors.GetValueOrDefault(row.EventId), handledCollectiveTypes, ref handledCollective)) {
        case UnreadRowFate.UnhandledCollective:
          unhandled.Add(row);
          break;
        case UnreadRowFate.ReadAsAnother:
          nothingToApply.Add(row);
          break;
        case UnreadRowFate.Failed:
          failed.Add(row);
          await _failUnreadableRowAsync(row, typeMap, rowErrors.GetValueOrDefault(row.EventId), ct).ConfigureAwait(false);
          break;
        default:
          break;   // LeftAlone: an instance that knows the type picks it up
      }
    }
    if (failed.Count > 0) {
      LogUnreadableDrainRowsFailed(_logger, rowErrors.GetValueOrDefault(failed[0].EventId), failed.Count, failed[0].EventId, failed[0].EventType);
    }
    if (unhandled.Count > 0) {
      _completeUnhandledCollectiveRows(unhandled);
    }
    return nothingToApply;
  }

  /// <summary>The types converters read for this service's perspectives, and the events of them that are not for one.</summary>
  /// <param name="Types">What the converters read.</param>
  /// <param name="NothingToApply">The ids of the fetched events a converter declined, or made into something not read here.</param>
  private sealed record ConvertedRows(IReadOnlyList<Type> Types, HashSet<Guid> NothingToApply) {
    private readonly Dictionary<string, Type> _byName = EventTypeMatchingHelper.BuildTypeLookup(Types);

    /// <summary>Whether a converter reads events stored under this name.</summary>
    /// <param name="storedName">The stored type name.</param>
    public bool Read(string storedName) =>
      Types.Count > 0 && (EventTypeMatchingHelper.TryResolveType(_byName, storedName, out _) || RepresentedMessageReader.IsRepresentedAmong(_byName, storedName));
  }

  /// <summary>
  /// Tells the events a converter declined, or made into something no perspective here applies, from the ones that could not
  /// be read (#2837). Both come back as no event, and a store that skips an unreadable one only logs it; completed, such a
  /// row's event would be lost. So they are read once more, this time asking for every type they can be.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#unreadable-stored-events</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.UnreadableRows.cs:DrainMode_RowAConverterDeclined_IsCompleted_AndOneItsTypeCouldNotReadIsFailedAsync</tests>
  private ConvertedRows _readAgainAsStored(
      MessageUpcasterPipeline? upcasters, IEventStore eventStore, List<StreamEventData> rows, List<MessageEnvelope<IEvent>> typedEvents,
      IReadOnlyList<Type> eventTypes, Dictionary<Guid, Exception> rowErrors) {
    var converted = new ConvertedRows(upcasters?.ExtraInputTypesFor(eventTypes) ?? [], []);
    if (converted.Types.Count == 0) {
      return converted;
    }
    var read = typedEvents.Select(static e => e.MessageId.Value).ToHashSet();
    List<StreamEventData> unread = [.. rows.Where(row => !read.Contains(row.EventId) && !rowErrors.ContainsKey(row.EventId) && converted.Read(row.EventType))];
    if (unread.Count > 0) {
      var stored = _deserializeDrainRows(eventStore, unread, [.. eventTypes.Concat(converted.Types).Concat(upcasters!.ChangedTypes).Distinct()], rowErrors);
      converted.NothingToApply.UnionWith(stored.Select(static e => e.MessageId.Value));
    }
    return converted;
  }

  /// <summary>What becomes of a fetched row whose event was not read.</summary>
  private enum UnreadRowFate {
    /// <summary>Nothing here knows the type. An instance that does may be about to read it.</summary>
    LeftAlone,
    /// <summary>A collective event no handler here applies.</summary>
    UnhandledCollective,
    /// <summary>Another local type that represents the message reads it.</summary>
    ReadAsAnother,
    /// <summary>It is this service's to read, and it could not.</summary>
    Failed,
  }

  private UnreadRowFate _fateOf(
      StreamEventData row, Dictionary<string, Type> typeMap, Exception? error, IReadOnlyList<string>? handledCollectiveTypes,
      ref HashSet<string>? handledCollective) {
    // First: a refusal means a local type stands for the event, so no other answer about its name counts.
    if (error is MessageRepresentationRefusedException) {
      return UnreadRowFate.Failed;
    }
    var resolvable = EventTypeMatchingHelper.TryResolveType(typeMap, row.EventType, out _);
    // #2620: a fan-out's row is this service's work, so an unreadable one is failed like any other row.
    if (string.Equals(row.PerspectiveName, CollectiveRouting.SINK_PERSPECTIVE_NAME, StringComparison.Ordinal)
        && !_fanOutEventTypeNames.Contains(EventTypeMatchingHelper.NormalizeTypeName(row.EventType))
        && !_collectiveHandledHere(row.EventType, resolvable, handledCollectiveTypes, ref handledCollective)) {
      return UnreadRowFate.UnhandledCollective;
    }
    if (resolvable) {
      return UnreadRowFate.Failed;
    }
    return RepresentedMessageReader.IsRepresentedAmong(typeMap, row.EventType) ? UnreadRowFate.ReadAsAnother : UnreadRowFate.LeftAlone;
  }

  // A row that waits for a later build is held at its first failure: no retry of this one reads it, and its attempts would run
  // out under a reason no build's start releases. The events after it go on, and it is applied in its place when it is.
  private async Task _failUnreadableRowAsync(StreamEventData row, Dictionary<string, Type> typeMap, Exception? error, CancellationToken ct) {
    var detail = error is null
      ? $"Stored event {row.EventId} of type {row.EventType} could not be read; the event store skipped it"
      : $"Stored event {row.EventId} of type {row.EventType} could not be read: {error.Message}";
    var reason = _reasonOf(row, typeMap, error);
    if (reason != MessageFailureReason.SerializationError) {
      var (isHeld, failure) = await _tryDeadLetterRowAsync(row, reason, detail, ct).ConfigureAwait(false);
      if (isHeld) {
        return;
      }
      LogWaitingRowNotHeld(_logger, failure, row.PerspectiveName, row.StreamId, row.EventId, row.EventType, reason);
    }
    await _parkLeasedRowsAsync([row.EventWorkId], detail, reason, ct).ConfigureAwait(false);
  }

  private static MessageFailureReason _reasonOf(StreamEventData row, Dictionary<string, Type> typeMap, Exception? error) {
    if (error is MessageRepresentationRefusedException) {
      return MessageFailureReason.SerializerRegistrationMissing;   // no type here that stands for it can hold it
    }
    return EventTypeMatchingHelper.TryResolveType(typeMap, row.EventType, out var type)
        && MessageContracts.Registered.IsLaterThanThisBuilds(type, MessageContractStamp.InText(row.Metadata))
      ? MessageFailureReason.WrittenByALaterVersion
      : MessageFailureReason.SerializationError;
  }

  [LoggerMessage(EventId = 106, Level = LogLevel.Warning,
    Message = "Perspective {PerspectiveName} cannot read event {EventId} (type {EventType}) of stream {StreamId} until a later build "
            + "starts ({Reason}), but the row could not be held for it (no dead-letter store is registered, or the move failed). "
            + "It is failed for the bounded retry instead")]
  static partial void LogWaitingRowNotHeld(ILogger logger, Exception? exception, string? perspectiveName, Guid streamId, Guid eventId,
    string eventType, MessageFailureReason reason);

  /// <summary>
  /// Whether a handler on this service applies the collective event type of a sink row the drain could not read: the
  /// consumer registry's answer when it has one (#2145), otherwise whether this service knows the type at all (#2142).
  /// </summary>
  private static bool _collectiveHandledHere(
      string eventType, bool resolvable, IReadOnlyList<string>? handledTypes, ref HashSet<string>? handledSet) {
    if (handledTypes is null) {
      return resolvable;
    }
    handledSet ??= [.. handledTypes.Select(EventTypeMatchingHelper.NormalizeTypeName)];
    return handledSet.Contains(EventTypeMatchingHelper.NormalizeTypeName(eventType));
  }

  /// <summary>
  /// Completes the <c>__collective__</c> rows of collective events no handler on this service applies (#2142), as an
  /// event no perspective consumes is never queued, so the claim stops re-offering them. Counted on
  /// <c>whizbang.collectives.unhandled</c> and logged once per event type per batch, with its count and first stream.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#unhandled-collective-events</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.UnreadableRows.cs:DrainMode_CollectiveRowsNoHandlerHereApplies_AreCompletedWithoutApplying_WarnedOncePerTypeAndCountedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.UnreadableRows.cs:DrainMode_UnhandledCollectiveRowFetchedWithAReadableEvent_IsCompleted_AndTheEventAppliedAsync</tests>
  private void _completeUnhandledCollectiveRows(List<StreamEventData> rows) {
    _completeCollectiveSinkWorkRows([.. rows.Select(r => r.EventWorkId)]);
    _compositeMetrics?.CollectivesUnhandled.Add(rows.Count);
    foreach (var byType in rows.GroupBy(r => r.EventType, StringComparer.Ordinal)) {
      LogUnhandledCollectiveRowsCompleted(_logger, _instanceProvider.ServiceName, byType.Key, byType.Count(), byType.First().StreamId);
    }
  }

  [LoggerMessage(EventId = 81, Level = LogLevel.Warning,
    Message = "Drain mode skipped for {StreamCount} stream(s): no event store is registered, so the leased perspective rows cannot be read")]
  static partial void LogDrainSkippedNoEventStore(ILogger logger, int streamCount);

  [LoggerMessage(EventId = 80, Level = LogLevel.Warning,
    Message = "Service {ServiceName} has no local collective handler for {EventType}: completed {Count} __collective__ "
            + "row(s) without applying them (first stream {StreamId}). A perspective rebuild applies them once a "
            + "[CollectiveApplyFor] handler for the type is added")]
  static partial void LogUnhandledCollectiveRowsCompleted(ILogger logger, string serviceName, string eventType, int count, Guid streamId);

  [LoggerMessage(EventId = 79, Level = LogLevel.Debug,
    Message = "Drain mode: reading {Count} fetched row(s) threw; reading them one at a time to find the rows that cannot be read")]
  static partial void LogDrainReadSplitByRow(ILogger logger, Exception exception, int count);

  [LoggerMessage(EventId = 78, Level = LogLevel.Warning,
    Message = "Drain mode: {Count} stored event row(s) could not be read (first: event {EventId} of type {EventType}); "
            + "they are failed and retried with backoff, and dead-lettered once their failures pass MaxPerspectiveEventAttempts")]
  static partial void LogUnreadableDrainRowsFailed(ILogger logger, Exception? exception, int count, Guid eventId, string eventType);

  /// <summary>
  /// #1759: the fetched rows a drain session still has to parse: every row whose event_work_id is not in the cooldown
  /// cache, or every row when cooldown is off. A cached row was applied by an earlier session of its stream (ClaimWorker
  /// re-sends every stream it still leases, and the refetch loop re-reads a stream) and only waits for its completion.
  /// </summary>
  /// <remarks>
  /// A skipped row's perspective completion is signaled again on the lifecycle coordinator, as the cooldown path
  /// after parsing did (<see cref="_signalCooldownSkippedEvents"/>), so the WhenAll gate's bookkeeping never depends
  /// on whether the event was parsed. The signal needs only the row's event id and perspective name.
  /// </remarks>
  /// <param name="rawEvents">The rows the session fetched.</param>
  /// <param name="cache">The cooldown cache, or <see langword="null"/> when cooldown is off.</param>
  /// <param name="lifecycleCoordinator">The batch's lifecycle coordinator, when one is registered.</param>
  /// <returns>The rows to parse, in fetch order.</returns>
  /// <docs>operations/workers/perspective-worker#cooled-rows-are-not-parsed</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DrainRowsOutsideCooldownTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Diagnostics/MessageParseCountFlowTests.cs:LocalPublish_ASecondDrainSession_ParsesNothingForRowsInCooldownAsync</tests>
  internal static List<StreamEventData> _rowsOutsideCooldown(
      List<StreamEventData> rawEvents, RecentlyProcessedEventCache? cache, ILifecycleCoordinator? lifecycleCoordinator) {
    if (cache is null) {
      return rawEvents;
    }
    var rowsToParse = new List<StreamEventData>(rawEvents.Count);
    foreach (var raw in rawEvents) {
      if (!cache.WasRecentlyProcessed(raw.EventWorkId)) {
        rowsToParse.Add(raw);
      } else if (raw.PerspectiveName is { } perspectiveName) {
        lifecycleCoordinator?.SignalPerspectiveComplete(raw.EventId, perspectiveName);
      }
    }
    return rowsToParse;
  }

  /// <summary>
  /// v0.502 slice C.4c — splits the just-fetched <paramref name="rawEvents"/> into rows that
  /// stay in the apply set vs rows whose recorded apply failures exceeded
  /// <see cref="PerspectiveWorkerOptions.MaxPerspectiveEventAttempts"/>. For exceeded rows,
  /// calls <see cref="IDeadLetterStore.MoveAsync"/> (which atomically inserts into
  /// <c>wh_dead_letters</c> and deletes from <c>wh_perspective_events</c>). Returns the
  /// surviving rows for downstream deserialization + apply.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The decision reads <see cref="StreamEventData.Failures"/>, never
  /// <see cref="StreamEventData.Attempts"/> (issue #700). Attempts counts leases: every claim
  /// bumps it, and a lease can lapse without an apply when the worker skips the row, dies
  /// mid-batch, or classifies it as recently processed. Under a backlog that is scheduling churn,
  /// and counting it toward the threshold dead-lettered perfectly good events as thrash
  /// casualties. Failures moves only when <c>process_perspective_event_failures</c> records a
  /// failed apply, so the threshold means what its name says.
  /// </para>
  /// <para>
  /// No-ops to a pass-through when <see cref="_deadLetterStore"/> or
  /// <see cref="_generationProvider"/> aren't wired (legacy v0.501 path) or when
  /// <see cref="PerspectiveWorkerOptions.MaxPerspectiveEventAttempts"/> is null. If MoveAsync
  /// throws for a given row, the row stays in the apply set — best-effort, same fallback
  /// policy as <see cref="InboxDispatchWorker"/>.
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeadLetterFilterTests.cs:FailuresAboveMax_MovedToDeadLetters_LogsTheDeadLetterRecordAtErrorAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeadLetterFilterTests.cs:FailuresAboveMax_MoveThrows_LogsNoRecordAsync</tests>
  internal async Task<List<StreamEventData>> FilterDeadLetteredAsync(
      List<StreamEventData> rawEvents,
      CancellationToken cancellationToken) {
    var maxAttempts = _options.MaxPerspectiveEventAttempts;
    if (maxAttempts is null || !_deadLetterStore.IsConfigured) {
      return rawEvents;
    }
    var survivors = new List<StreamEventData>(rawEvents.Count);
    var generation = _generationProvider.GetGeneration();
    foreach (var raw in rawEvents) {
      if (raw.Failures > maxAttempts.Value) {
        try {
          var errorText = $"PerspectiveWorker dead-lettered perspective event: failures={raw.Failures} > max={maxAttempts.Value} (leases={raw.Attempts}) perspective={raw.PerspectiveName} stream={raw.StreamId} event={raw.EventId}";
          await _deadLetterStore.MoveAsync(
            deadLetterId: (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(),
            sourceTable: DeadLetterSourceTable.PERSPECTIVE_EVENTS,
            sourceId: raw.EventWorkId,
            failureReason: Whizbang.Core.Messaging.MessageFailureReason.MaxAttemptsExceeded,
            errorText: errorText,
            instanceId: _instanceProvider.InstanceId,
            generation: generation,
            ct: cancellationToken).ConfigureAwait(false);
          _deadLetterMetrics?.Added.Add(1,
            new KeyValuePair<string, object?>("source_table", DeadLetterSourceTable.PERSPECTIVE_EVENTS),
            new KeyValuePair<string, object?>(METRIC_TAG_REASON, "MaxAttemptsExceeded"));
          DeadLetterLog.MessageDeadLettered(_logger, _deadLetterLevel, exception: null, raw.EventWorkId, raw.EventType,
            nameof(Whizbang.Core.Messaging.MessageFailureReason.MaxAttemptsExceeded), errorText);
          // Row was DELETEd by move_to_dead_letters() inside the SQL function; do not
          // include it in survivors.
          continue;
        } catch (Exception ex) {
#pragma warning disable CA1848
          _logger.LogError(ex,
            "PerspectiveWorker dead-letter MoveAsync failed for EventWorkId={EventWorkId} — row stays in wh_perspective_events for retry",
            raw.EventWorkId);
#pragma warning restore CA1848
          // Fall through: keep the row in the apply set; the next claim cycle will retry.
        }
      }
      survivors.Add(raw);
    }
    return survivors;
  }

  /// <summary>Avoids N×M TypeNameFormatter.Format allocations inside the per-stream filter loops.</summary>
  private static Dictionary<Type, string> _buildDrainModeTypeNameCache(List<MessageEnvelope<IEvent>> typedEvents) {
    var typeNameCache = new Dictionary<Type, string>();
    foreach (var envelope in typedEvents) {
      var type = envelope.Payload.GetType();
      typeNameCache.TryAdd(type, TypeNameFormatter.Format(type));
    }
    return typeNameCache;
  }

  /// <summary>
  /// Groups typed events by streamId and dedupes by MessageId.
  /// get_stream_events joins perspective_events × event_store so the same event can appear
  /// multiple times (one row per queued perspective_events entry). Feeding those duplicates
  /// downstream causes the generated runner's ApplyEvent to fire once per envelope, which is
  /// where the Apply-exactly-once contract breaks. DistinctBy(MessageId) collapses duplicates
  /// before any Apply dispatch or lifecycle-coordinator tracking. Raw rows are preserved in
  /// rawByEventId so every queued EventWorkId still receives its own completion write.
  /// </summary>
  internal static Dictionary<Guid, List<MessageEnvelope<IEvent>>> _groupAndDedupeDrainModeEventsByStream(
      List<MessageEnvelope<IEvent>> typedEvents,
      ILookup<Guid, StreamEventData> rawByEventId) {
    return typedEvents
      .GroupBy(e => rawByEventId[e.MessageId.Value].First().StreamId)
      .ToDictionary(
        g => g.Key,
        // #2551: each stream by the version each event carries, never by id.
        g => StreamOrder.InStreamOrder(g.DistinctBy(e => e.MessageId.Value)));
  }

  /// <summary>
  /// Batch-fetches cursors for any streams not already in the local cache. Returns the streams it read: a pair of one of
  /// them that the read left out of the cache has no cursor, so its own read can be skipped (#2246).
  /// </summary>
  private async Task<IReadOnlySet<Guid>> _prefetchMissingDrainModeCursorsAsync(
      AsyncServiceScope scope,
      IEnumerable<Guid> streamIds,
      CancellationToken cancellationToken) {
    var cursorsNotCached = streamIds.Where(sid => !_cursorCache.HasStream(sid)).ToArray();
    if (cursorsNotCached.Length == 0) {
      return _noStreams;
    }
    var workCoordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var batchCursors = await workCoordinator.GetPerspectiveCursorsBatchAsync(cursorsNotCached, cancellationToken);
    foreach (var cursor in batchCursors) {
      _hydrateCursorCacheEntry(_cursorCache, cursor);
    }
    // Only a coordinator that reads the cursors makes a pair it left out one with no cursor.
    return workCoordinator.ReadsCursorsInBatches ? cursorsNotCached.ToHashSet() : _noStreams;
  }

  private static readonly IReadOnlySet<Guid> _noStreams = new HashSet<Guid>();

  /// <summary>
  /// Slice 26.13 — hydrates both halves of the cursor cache from a single
  /// <see cref="PerspectiveCursorInfo"/>. Without warming the commit_sequence half on
  /// cold caches (process start, post-rewind invalidate, eviction), the inversion detector
  /// falls back to event_id (UUIDv7 lex) comparison and re-introduces same-millisecond
  /// commit-order false positives. Extracted as <c>internal static</c> so the wiring is
  /// directly unit-testable without spinning up a worker.
  /// </summary>
  internal static void _hydrateCursorCacheEntry(PerspectiveCursorCache cache, PerspectiveCursorInfo cursor) {
    if (cursor.LastEventId.HasValue) {
      cache.Set(cursor.StreamId, cursor.PerspectiveName, cursor.LastEventId.Value);
    }
    if (cursor.LastCommitSequence.HasValue) {
      cache.SetCommitSequence(cursor.StreamId, cursor.PerspectiveName, cursor.LastCommitSequence.Value);
    }
    _hydrateReplayState(cache, cursor);
  }

  /// <summary>
  /// #2366: what the stored cursor says about rewinds: the frontier a completed replay read through, and the rewind it
  /// asks for (RewindRequired with a trigger), so the drain path honors the flag and covers what a replay already read.
  /// </summary>
  internal static void _hydrateReplayState(PerspectiveCursorCache cache, PerspectiveCursorInfo cursor) {
    if (cursor.ReplayedThroughCommitSequence is long replayedThrough) {
      cache.RecordReplayedThrough(cursor.StreamId, cursor.PerspectiveName, replayedThrough);
    }
    cache.SetRewindRequest(cursor.StreamId, cursor.PerspectiveName,
      cursor.Status.HasFlag(PerspectiveProcessingStatus.RewindRequired) ? cursor.RewindTriggerEventId : null);
    // #2788: the generation the drain compares each fetched row's with.
    cache.SetGeneration(cursor.StreamId, cursor.PerspectiveName, cursor.Generation ?? 0);
    // #2788: whether a rebuild of a strict perspective is rewriting the stream; the drain leaves a held pair.
    cache.SetHeldByRebuild(cursor.StreamId, cursor.PerspectiveName, cursor.HeldByRebuild);
  }

  /// <summary>
  /// Processes all perspectives for a single leased stream. Runs registered lifecycle tracking
  /// for the WhenAll PostAllPerspectives gate, then executes each applicable perspective runner
  /// in its own DI scope.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Per-stream orchestration coordinates the WhenAll lifecycle tracker registration + per-perspective scoped runner invocation + refetch gate. Splitting would force passing the batch context + tracker handles across helper boundaries and obscure the ordering invariants.")]
  private async Task _processDrainModeStreamAsync(
      AsyncServiceScope scope,
      IWorkCoordinator workCoordinator,
      Guid streamId,
      List<MessageEnvelope<IEvent>> streamEvents,
      DrainBatchContext batchContext,
      CancellationToken ct,
      bool firstLapApplied = false) {
    // firstLapApplied: a set-based batch already applied the first lap of this stream with the rest of its batch
    // (#2246); the drain continues from its refetch, exactly as it would after a first lap of its own.
    // scope + workCoordinator come from the parent _processDrainModeStreamsAsync; they were
    // used SAFELY there because the initial fetch happens BEFORE Parallel.ForEachAsync fans
    // out. Inside this method we run concurrently with up to MaxConcurrentPerspectives peers
    // — sharing the parent DbContext for refetch would produce
    // NpgsqlOperationInProgressException. The refetch helper creates its own scope per call.
    _ = scope;
    _ = workCoordinator;
    // Phase H step 6 slice 5: bracket the entire per-stream drain with the channel-level
    // in-flight marker so ClaimWorker's _distributeAsync skips re-emitting this stream while
    // we're still working on it. Symmetric with OutboxDrainWorker / InboxDrainWorker Part B.
    _perspectiveDrainChannel.MarkDraining(streamId);
    try {
      // Slice 30: loop-until-empty inside the drain. Consumer PERF data showed 22,318 single-
      // event drains × ~150 ms each = ~55 min of per-drain envelope overhead. The dominant cost
      // per drain (DI scope + LeaseHandle + BackgroundStageDispatch OS thread spawn + commit
      // strategy plumbing) is roughly the same whether we process 1 or 44 events. By refetching
      // pending events for THIS stream after the first pass — events that arrived from the
      // transport DURING this drain or that the prior fetch missed due to claim timing — we
      // amortize the envelope across all events for the stream in the same call.
      //
      // Termination: each iteration either processes ≥1 fresh event (cooldown filters
      // already-processed) or refetches empty. Iteration cap (DrainLoopMaxIterations) prevents
      // pathological scenarios where the transport feeds faster than apply can keep up. When
      // the cap is hit, ClaimWorker picks up the stream on the next tick and we drain again
      // with a fresh envelope — same throughput as today, no regression.
      var iter = 0;
      var currentEvents = streamEvents;
      var currentContext = batchContext;
      while (iter < _options.DrainLoopMaxIterations) {
        iter++;
        if (iter > 1 || !firstLapApplied) {
          await _drainLapAsync(streamId, currentEvents, currentContext, ct).ConfigureAwait(false);
        }

        // Slice 30 — refetch gate. Skip the refetch SQL roundtrip when this iteration only
        // processed a single event: that's the steady-state low-arrival-rate case where a
        // burst arrival during the drain is unlikely, and an empty refetch costs ~5-10 ms of
        // wasted SQL. Multi-event iterations (bursts) are exactly the case where MORE events
        // are likely still arriving — refetch is the right bet there.
        if (currentEvents.Count < _options.DrainLoopRefetchMinBatch) {
          break;
        }
        // Defensive: a refetch failure (transient DB error, lease cancellation, etc.) MUST
        // NOT abort the already-completed first-iteration processing. The first iteration's
        // work + completion enqueue have already landed; if refetch fails, just exit the loop
        // and let the next ClaimWorker tick re-issue the stream if work is still pending.
        (List<MessageEnvelope<IEvent>> Events, DrainBatchContext Context)? refetched;
        try {
          refetched = await _tryRefetchDrainModeStreamEventsAsync(streamId, currentContext, ct);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
          break;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
#pragma warning disable CA1848
          _logger.LogWarning(ex, "Drain mode: refetch threw for stream {StreamId} — exiting loop, ClaimWorker will re-issue", streamId);
#pragma warning restore CA1848
          break;
        }
        if (refetched is null) {
          break;
        }
        var (refetchedEvents, refetchedContext) = refetched.Value;
        currentEvents = refetchedEvents;
        currentContext = refetchedContext;
      }
    } finally {
      _perspectiveDrainChannel.MarkDrained(streamId);
    }
  }

  /// <summary>
  /// Slice 30 — refetches pending perspective events for one stream after an in-progress drain
  /// has processed its initial batch. Returns null when no fresh events came back (loop exits).
  /// Returns a typed-event list + a DrainBatchContext keyed to the refetched rows when there are
  /// still events to process. Reuses cross-stream shared accumulators (BatchProcessedEvents,
  /// BatchIsNewByEventId, LifecycleCoordinator) so PostAllPerspectives still fires correctly.
  /// Already-applied events come back too (until completion-flush DELETEs them); the cooldown
  /// cache short-circuits them inside _runDrainModePerspectiveAsync so we don't re-apply.
  /// </summary>
  private async Task<(List<MessageEnvelope<IEvent>> Events, DrainBatchContext Context)?> _tryRefetchDrainModeStreamEventsAsync(
      Guid streamId,
      DrainBatchContext sharedContext,
      CancellationToken ct) {
    _perspectiveDrainChannel.MarkDraining(streamId);
    // Create a fresh scope per refetch — the parent _processDrainModeStreamsAsync's scope
    // hosts the initial workCoordinator that handed events to ALL parallel streams; if N
    // streams' refetches share it we get Npgsql command-already-in-progress on the shared
    // DbContext. Each refetch gets an isolated DbContext / connection.
    await using var refetchScope = _scopeFactory.CreateAsyncScope();
    var refetchWorkCoordinator = refetchScope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var fetchResult = await _tryFetchAndDeserializeDrainModeEventsAsync(
      refetchScope, refetchWorkCoordinator, [streamId], sharedContext.LifecycleCoordinator, ct);
    if (fetchResult is null) {
      return null;
    }
    var (typedEvents, rawByEventId) = fetchResult.Value;
    var typeNameCache = _buildDrainModeTypeNameCache(typedEvents);
    var grouped = _groupAndDedupeDrainModeEventsByStream(typedEvents, rawByEventId);
    // "No typed events" is an operand of the lookup below rather than a guard of its own: the fetch
    // helper answers null for an empty deserialization, and an empty list groups to no entry here.
    if (typedEvents.Count == 0
        || !grouped.TryGetValue(streamId, out var eventsForStream) || eventsForStream.Count == 0) {
      return null;
    }
    var nextContext = new DrainBatchContext(
      rawByEventId,
      typeNameCache,
      sharedContext.BatchProcessedEvents,
      sharedContext.BatchIsNewByEventId,
      sharedContext.LifecycleCoordinator,
      sharedContext.AppliedGroups,
      // A refetch lap reads its cursors itself: the batch's read is older than the lap before it.
      _noStreams);
    return (eventsForStream, nextContext);
  }

  /// <summary>
  /// The registered perspectives an event's type feeds. The batch's type-name cache is built from the
  /// same events the drain iterates (_buildDrainModeTypeNameCache), so every payload's type is in it.
  /// </summary>
  private IReadOnlyList<string> _perspectivesFor(Dictionary<Type, string> typeNameCache, IEvent payload) =>
    PerspectivesFor(_perspectivesPerEventType!, typeNameCache[payload.GetType()]);

  /// <summary>
  /// The perspectives registered for an event type, or none when no registered perspective takes it: a
  /// stream can hold events this service registers no perspective for, and those feed nothing here.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveWorkerPerspectivesForTests.cs</tests>
  internal static IReadOnlyList<string> PerspectivesFor(
      IReadOnlyDictionary<string, IReadOnlyList<string>> perspectivesPerEventType, string eventTypeKey) =>
    perspectivesPerEventType.TryGetValue(eventTypeKey, out var perspectives) ? perspectives : [];

  /// <summary>Collects the set of perspective names that apply to the event types in this stream.</summary>
  private HashSet<string> _collectDrainModePerspectiveNames(
      List<MessageEnvelope<IEvent>> streamEvents,
      Dictionary<Type, string> typeNameCache) {
    var perspectiveNames = new HashSet<string>();
    foreach (var payload in streamEvents.Select(envelope => envelope.Payload)) {
      // Collective events route (mig 061) to the fixed __collective__ sink, which has no registered
      // IPerspectiveFor runner — only a [CollectiveApplyFor] handler. _perspectivesPerEventType maps
      // event types to registered IPerspectiveFor perspectives only, so it never surfaces the sink.
      // Add it explicitly so the drain guard (_runDrainModePerspectiveAsync) dispatches the event.
      if (payload is ICollectiveEvent) {
        perspectiveNames.Add(CollectiveRouting.SINK_PERSPECTIVE_NAME);
      } else {
        perspectiveNames.UnionWith(_perspectivesFor(typeNameCache, payload));
        // #2620: a fanned-out event feeds its own stream's perspectives and, through the sink, the rows it targets.
        if (_fanOutEventTypes.Contains(payload.GetType())) {
          perspectiveNames.Add(CollectiveRouting.SINK_PERSPECTIVE_NAME);
        }
      }
    }
    return perspectiveNames;
  }

  /// <summary>
  /// Coordinator tracking + ExpectPerspectiveCompletions set up the WhenAll gate that fires
  /// PostAllPerspectives once every perspective has completed.
  /// </summary>
  /// <remarks>
  /// PrePerspective receptor invocation is intentionally NOT done here. The generated
  /// IPerspectiveRunner (RunWithEventsAsync) fires PrePerspectiveDetached + PrePerspectiveInline
  /// itself at the start of its processing loop (see PerspectiveRunnerBase.cs). Firing them
  /// here too would double-invoke every registered Pre* receptor.
  /// </remarks>
  private void _registerDrainModeLifecycleTracking(
      List<MessageEnvelope<IEvent>> streamEvents,
      Dictionary<Type, string> typeNameCache,
      Guid streamId,
      ILifecycleCoordinator? lifecycleCoordinator) {
    if (lifecycleCoordinator is null) {
      return;
    }
    foreach (var envelope in streamEvents) {
      // Collective events bypass the per-stream runner and the PostAllPerspectives WhenAll gate:
      // _processCollectiveSinkAsync reports its own cursor completion and never signals the lifecycle
      // coordinator, so registering tracking here would leave a dangling (or empty, instantly-firing)
      // gate entry. The sink owns its completion lifecycle.
      if (envelope.Payload is ICollectiveEvent || _appliedOnlyByTheSink(envelope.Payload, typeNameCache)) {
        continue;
      }

      _ = lifecycleCoordinator.BeginTracking(
        LifecycleTrackingPath.Perspective, envelope.MessageId.Value, envelope,
        LifecycleStage.PrePerspectiveDetached, MessageSource.Local, streamId);

      if (typeNameCache.TryGetValue(envelope.Payload.GetType(), out var eventTypeKey)
          && _perspectivesPerEventType!.TryGetValue(eventTypeKey, out var expected)) {
        lifecycleCoordinator.ExpectPerspectiveCompletions(envelope.MessageId.Value, expected);
      }
    }
  }

  /// <summary>
  /// Whether only the sink applies this event here (#2620): a fan-out type no perspective of this service reads. Like a
  /// collective's, its lifecycle is not tracked by the drain (the receive path already fired it, as for any received
  /// event nothing here applies, ReceivedEventPostPerspectiveStages).
  /// </summary>
  private bool _appliedOnlyByTheSink(IEvent payload, Dictionary<Type, string> typeNameCache) =>
    _fanOutEventTypes.Contains(payload.GetType()) && _perspectivesFor(typeNameCache, payload).Count == 0;

  /// <summary>
  /// The sink's form of a stored event (#2620): a collective as itself, a fan-out wrapped as a
  /// <see cref="FanOutCollectiveEvent"/> of its stream and tenant, and null for an event the sink does not apply here.
  /// A fan-out of an event with no tenant targets nothing, so it is null too.
  /// </summary>
  private MessageEnvelope<IEvent>? _asSinkEvent(MessageEnvelope<IEvent> envelope, Guid streamId) {
    if (envelope.Payload is ICollectiveEvent) {
      return envelope;
    }
    if (!_fanOutEventTypes.Contains(envelope.Payload.GetType())
        || envelope.GetCurrentScope()?.Scope.TenantId is not { } tenantId) {
      return null;
    }
    // A copy, so an envelope another path read (the drain hands its own perspectives the foreign event) keeps its payload.
    return new MessageEnvelope<IEvent> {
      MessageId = envelope.MessageId,
      Payload = PerspectiveFanOutEntry.CollectiveEventFor(envelope.Payload, streamId, tenantId),
      Hops = envelope.Hops,
      DispatchContext = envelope.DispatchContext,
      Flags = envelope.Flags,
      LocalCommitSequence = envelope.LocalCommitSequence,
      LocalStreamVersion = envelope.LocalStreamVersion,
    };
  }

  /// <summary>
  /// Owns a drain group's scope. Disposed with the group as usual, except when an apply the lease
  /// executor abandoned still runs on the scope: then <see cref="DisposeAfterAsync"/> takes ownership
  /// and disposes the scope once the apply ends, and disposing this owner does nothing.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.BranchCoverage.cs:Stop_WhileAnAbandonedApplyStillRuns_KeepsItsScopeAliveUntilTheApplyEndsAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.BranchCoverage.cs:DrainMode_ApplyOutlivesItsLease_KeepsItsScopeAliveUntilTheApplyEndsAsync</tests>
  private sealed class DrainGroupScopeLifetime(
      AsyncServiceScope scope, ILogger logger, Guid streamId, string perspectiveName) : IAsyncDisposable {
    private bool _handedOff;

    /// <summary>
    /// Disposes the scope after <paramref name="apply"/> ends, whatever its outcome. Nothing awaits this
    /// task's result (the affinity gate only waits for it to end), so a disposal failure is logged here.
    /// </summary>
    public async Task DisposeAfterAsync(Task apply) {
      _handedOff = true;
      await apply.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
      try {
        await scope.DisposeAsync().ConfigureAwait(false);
      } catch (Exception ex) {
        LogAbandonedApplyScopeDisposeFailed(logger, ex, perspectiveName, streamId);
      }
    }

    public ValueTask DisposeAsync() => _handedOff ? ValueTask.CompletedTask : scope.DisposeAsync();
  }

  /// <summary>The leased work rows of one perspective's share of a drain group.</summary>
  private static IEnumerable<Guid> _drainGroupWorkIds(
      List<MessageEnvelope<IEvent>> events, DrainBatchContext batchContext, string perspectiveName) =>
    events
      .SelectMany(e => batchContext.RawByEventId[e.MessageId.Value])
      .Where(raw => string.Equals(raw.PerspectiveName, perspectiveName, StringComparison.Ordinal))
      .Select(raw => raw.EventWorkId)
      .Where(id => id != Guid.Empty)
      .Distinct();

  /// <summary>
  /// Classifies an apply failure as a stored form no reader takes and, when it is one, announces
  /// it once per perspective and stream, counts it, and parks every leased row of the group.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The read failure used to surface as a generic error per drain cycle with a stack trace as the
  /// only clue, and the rows were never marked failed: the cursor failure carries no event id, the
  /// coordinator skips it, the lease lapses, the rows are re-claimed, and the stream fails again on
  /// the next cycle. Reporting each leased row through the failure channel is what lets the
  /// database record the failure, schedule the retry with backoff, and dead-letter the row at the
  /// configured threshold.
  /// </para>
  /// <para>
  /// Returns the classified error for the cursor failure, or null when the exception is not a
  /// stored-form failure and the caller's generic handling applies.
  /// </para>
  /// </remarks>
  /// <docs>operations/infrastructure/migrations</docs>
  private async Task<string?> _tryRecordStoredFormFailureAsync(
      Exception exception, Guid streamId, string perspectiveName, IEnumerable<Guid> workIds, CancellationToken ct) {
    if (!Whizbang.Core.Perspectives.StoredFormUnreadable.TryClassify(exception, out var unreadable)) {
      return null;
    }

    var entry = _storedFormFailures.Record(perspectiveName, streamId, unreadable);
    var path = unreadable.Path ?? "(path not reported)";
    if (entry.Failures == 1) {
      LogStoredFormUnreadable(_logger, exception, perspectiveName, streamId, path, unreadable.Detail);
    } else {
      LogStoredFormUnreadableAgain(_logger, perspectiveName, streamId, entry.Failures);
    }
    _metrics?.ReadFailures.Add(1,
      new KeyValuePair<string, object?>(METRIC_TAG_PERSPECTIVE_NAME, perspectiveName),
      new KeyValuePair<string, object?>(METRIC_TAG_REASON, Whizbang.Core.Perspectives.StoredFormUnreadable.REASON));

    var error = $"Stored form unreadable at {path}: {unreadable.Detail}";
    await _parkLeasedRowsAsync(workIds, error, MessageFailureReason.SerializationError, ct).ConfigureAwait(false);
    return error;
  }

  /// <summary>
  /// Reports each leased row of a failed group through the failure channel, so the database records
  /// the failure against the row, schedules its retry with backoff, and dead-letters it at the
  /// configured threshold.
  /// </summary>
  /// <remarks>
  /// The cursor failure the drain path reports alongside names no event, so on its own it records
  /// nothing against the rows: the lease lapsed, the rows were re-claimed, and the same failure
  /// repeated every cycle with no backoff and no dead-letter. Every failure parks its rows the way
  /// the stored-form failure always did. Both callers run only on the channel surfaces, which the
  /// worker refuses to start without (see the failure-channel checks at the top of each consumer
  /// loop), so the channel is present.
  /// </remarks>
  private async Task _parkLeasedRowsAsync(
      IEnumerable<Guid> workIds, string error, MessageFailureReason reason, CancellationToken ct) {
    foreach (var workId in workIds) {
      await _failureChannel.EnqueueAsync(WorkCategory.PerspectiveEvent, new MessageFailure {
        MessageId = workId,
        CompletedStatus = MessageProcessingStatus.None,
        Error = error,
        Reason = reason,
      }, ct).ConfigureAwait(false);
    }
  }

  [LoggerMessage(EventId = 65, Level = LogLevel.Error,
    Message = "Perspective {PerspectiveName} cannot read its stored document for stream {StreamId} at {Path}: {Detail}. The document holds a stored form no reader of this release takes; the stream's events are parked with backoff and retried, and this is logged once per stream until it reads again. See the stored-form rewrite in the migrations documentation.")]
  static partial void LogStoredFormUnreadable(ILogger logger, Exception ex, string perspectiveName, Guid streamId, string path, string detail);

  [LoggerMessage(EventId = 66, Level = LogLevel.Debug,
    Message = "Perspective {PerspectiveName} still cannot read its stored document for stream {StreamId} (failure {Failures}); its events are parked again")]
  static partial void LogStoredFormUnreadableAgain(ILogger logger, string perspectiveName, Guid streamId, int failures);

  /// <summary>
  /// Cursor-inversion detector. Returns the earliest event_id in <paramref name="events"/>
  /// that is strictly less than <paramref name="cachedCursor"/>, or <c>null</c> if no inversion
  /// exists. UUIDv7 is lexicographic-and-time-ordered, so the canonical "D" string compare
  /// matches the time order — same comparison the runner template uses for its idempotency filter.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Slice 4 — Phase H step 6. Inversion means a pending event's event_id is older than where
  /// the cursor is — the perspective row's metadata advanced past an event that's still in the
  /// pending queue. The strict invariant model (decision (a) in the design) treats this as
  /// "model state is wrong, replay from before the violator". The earliest violator is the
  /// rewind anchor — picking any later one risks a snapshot already past one of the
  /// violating events.
  /// </para>
  /// <para>
  /// <strong>Equal cursor is NOT inversion.</strong> When <c>event_id == cachedCursor</c>, the
  /// runner just applied that event (cursor advanced synchronously) but the
  /// <c>wh_perspective_events</c> row's <c>processed_at</c> hasn't landed yet (the completion
  /// flusher coalesces ~10 ms before writing). That's the expected state during the
  /// cursor-flush window — the runner's idempotency filter inside RunWithEventsAsync skips
  /// the duplicate. Triggering rewind here was a slice 4 over-trigger that produced hot-loop
  /// full replays in a consumer's service on hot session streams.
  /// </para>
  /// </remarks>
  internal static Guid? _findCursorInversionAnchor(
      IReadOnlyList<MessageEnvelope<IEvent>> events,
      Guid cachedCursor) {
    if (cachedCursor == Guid.Empty) {
      return null;
    }
    var cursorStr = cachedCursor.ToString("D");
    Guid? earliest = null;
    foreach (var envelope in events) {
      var msgId = envelope.MessageId.Value;
      if (string.CompareOrdinal(msgId.ToString("D"), cursorStr) < 0
          && (earliest is null
              || string.CompareOrdinal(msgId.ToString("D"), earliest.Value.ToString("D")) < 0)) {
        earliest = msgId;
      }
    }
    return earliest;
  }

  /// <summary>
  /// Slice 26.13 — routes inversion detection to the authoritative detector based on what
  /// the cursor cache has. When <paramref name="lastProcessedCommitSequence"/> is set, the
  /// commit-sequence detector is the FINAL word — a null result from it means "no inversion,"
  /// not "I don't know," so we don't fall through to the event_id detector and re-introduce
  /// UUIDv7 same-millisecond false positives. The event_id detector is only used when
  /// commit_sequence cursor is unavailable (pre-slice-26 row, or cursor advanced to an
  /// unstamped event before slice 26.13 shipped).
  ///
  /// <para>
  /// Slice 26.18 — when commit_sequence cursor is missing but <em>any</em> pending event
  /// has a commit_sequence stamp, suppress the event_id fallback entirely. Mixing a
  /// stamped pending event against an unstamped cursor is meaningless and produced the
  /// dominant residual inversions in a consumer run (6 of 8 logged cursorSeq=-1). The runner
  /// template's idempotency filter already drops events with event_id ≤ apply cursor at
  /// apply time, so biasing toward "no rewind" here is safe — the worst case is one
  /// extra applied-then-skipped pass, never a stale cursor.
  /// </para>
  /// </summary>
  internal static Guid? _resolveInversionAnchor(
      IReadOnlyList<MessageEnvelope<IEvent>> filteredEvents,
      ILookup<Guid, StreamEventData> rawByEventId,
      Guid? lastProcessedEventId,
      long? lastProcessedCommitSequence,
      string? perspectiveName = null) {
    if (lastProcessedCommitSequence.HasValue) {
      return _findCursorInversionAnchorByCommitSequence(
        filteredEvents, rawByEventId, lastProcessedCommitSequence.Value, perspectiveName);
    }
    if (lastProcessedEventId.HasValue) {
      // Slice 26.18 — if any pending event is stamped, we can't reliably compare an
      // unstamped event_id cursor against a stamped commit_sequence world. Skip detection.
      foreach (var envelope in filteredEvents) {
        foreach (var raw in rawByEventId[envelope.MessageId.Value]) {
          if (raw.CommitSequence.HasValue) {
            return null;
          }
        }
      }
      return _findCursorInversionAnchor(filteredEvents, lastProcessedEventId.Value);
    }
    return null;
  }

  /// <summary>
  /// Slice 26 — commit-sequence-based inversion anchor. Compares each event's
  /// <see cref="StreamEventData.CommitSequence"/> against the cached commit_sequence cursor.
  /// Returns the event_id of the earliest violator (commit_sequence ≤ cached) for snapshot-aware
  /// rewind. Events without a CommitSequence (stamper hasn't caught up) are SKIPPED — they're
  /// not yet stable for cursor comparison; if the caller has a commit_sequence cursor, that's
  /// authoritative (an unstamped event is newer than any stamped cursor by construction).
  /// <para>
  /// #2933: an event below the cursor by commit sequence that the fetch found after it in the stream's order (its origin's
  /// order, the order a replay folds) is no inversion: applying it live is applying it in order. The fetch's verdict counts
  /// only for <paramref name="perspectiveName"/>'s row, judged against the same cursor this worker holds.
  /// </para>
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/CursorInversionDetectorTests.cs:AnEventTheFetchFoundAfterTheCursor_IsNoInversion_OnlyAgainstTheSameCursorAsync</tests>
  internal static Guid? _findCursorInversionAnchorByCommitSequence(
      IReadOnlyList<MessageEnvelope<IEvent>> events,
      ILookup<Guid, StreamEventData> rawByEventId,
      long cachedCommitSequence,
      string? perspectiveName = null) {
    Guid? earliestEventId = null;
    long earliestSeq = long.MaxValue;
    foreach (var envelope in events) {
      var msgId = envelope.MessageId.Value;
      var raw = rawByEventId[msgId].FirstOrDefault();
      if (raw?.CommitSequence is null) {
        continue;  // Unstamped — defer to event_id comparison path.
      }
      var seq = raw.CommitSequence.Value;
      // Strict < — equality means the pending event IS the cursor's last-applied event
      // (cursor-flush race: row applied but perspective_events delete still in flight).
      // That's an idempotent re-drain, not an inversion. The runner template's idempotency
      // filter handles it without a rewind.
      if (seq < cachedCommitSequence && seq < earliestSeq
          && (perspectiveName is null
              || !rawByEventId[msgId].Any(row => FollowsCursorOrder.FollowsTheCursor(row, perspectiveName, cachedCommitSequence)))) {
        earliestSeq = seq;
        earliestEventId = msgId;
      }
    }
    return earliestEventId;
  }

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Cursor inversion detected: pending event {AnchorEventId} ≤ cached cursor {CachedCursor} for stream {StreamId} / perspective {PerspectiveName}; triggering rewind")]
  private static partial void LogRewindTriggered(ILogger logger, Guid streamId, string perspectiveName, Guid anchorEventId, Guid cachedCursor);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Cursor for stream {StreamId} / perspective {PerspectiveName} is flagged for a rewind (trigger {TriggerEventId}); triggering rewind instead of applying its {PendingCount} pending event(s) live")]
  private static partial void LogFlaggedRewindTriggered(ILogger logger, Guid streamId, string perspectiveName, Guid triggerEventId, int pendingCount);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "{Count} event(s) for stream {StreamId} / perspective {PerspectiveName} were already handled by an earlier rewind (replayed, or dropped as a straggler it could not replay); their rows are completed without a new rewind (#1361)")]
  private static partial void LogEventsCoveredByRewind(ILogger logger, Guid streamId, string perspectiveName, int count);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Inversion diagnostics: stream={StreamId} perspective={PerspectiveName} anchor={AnchorEventId} cursorEventId={CachedCursor} pendingSeq={PendingSeq} cursorSeq={CursorSeq} cooled={CooledCount} fresh={FreshCount}")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "LoggerMessage source generator needs one parameter per placeholder; the structure mirrors the log template.")]
  private static partial void LogInversionDiagnostics(
    ILogger logger,
    Guid streamId,
    string perspectiveName,
    Guid anchorEventId,
    Guid cachedCursor,
    long pendingSeq,
    long cursorSeq,
    int cooledCount,
    int freshCount);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "[diag.cooldown] {CooledCount} events classified as cooled for stream {StreamId} / perspective {PerspectiveName}: eventIds=[{EventIds}] workIds=[{WorkIds}] — Apply will NOT run; rows will be deleted via PerspectiveCompletionFlushWorker")]
  private static partial void LogDiagnosticCooldown(
    ILogger logger,
    Guid streamId,
    string perspectiveName,
    int cooledCount,
    string eventIds,
    string workIds);

  /// <summary>
  /// Phase H step 7 slice 5: returns <c>true</c> when every event_work_id for the given filtered
  /// events is in the cooldown cache (recently processed within TTL). Drainer skips
  /// <c>RunWithEventsAsync</c> entirely in that case — the previous drain handled these events;
  /// the completion flush is in flight. Returns <c>false</c> when the cache is null (cooldown
  /// disabled), no events, or any work_id is fresh.
  /// </summary>
  /// <summary>
  /// When the cooldown gate skips apply (because a prior drain already applied these events
  /// within the cache TTL), this helper still asserts the lifecycle bookkeeping the apply
  /// success path normally would: it adds each filtered event to the current batch's
  /// <c>BatchProcessedEvents</c> dictionary and re-signals perspective completion on the
  /// lifecycle coordinator. Without this, cooldown-skipped events never satisfy
  /// <c>AreAllPerspectivesComplete</c> in the current batch, so the foreach in
  /// <c>_processBatchFinalizationAsync</c> never fires <c>PostAllPerspectivesInline</c> /
  /// <c>PostLifecycleInline</c> — and any <c>[FireAt(PostAllPerspectivesInline)]</c> receptor
  /// (e.g., saga completion dispatchers) never runs.
  /// </summary>
  /// <remarks>
  /// Both operations are idempotent under repeated calls: TryAdd no-ops on existing keys, and
  /// LifecycleCoordinator.SignalPerspectiveComplete uses a HashSet-style state per perspective
  /// name. Safe to call across batches or within the same batch.
  /// </remarks>
  internal static void _signalCooldownSkippedEvents(
      IReadOnlyList<MessageEnvelope<IEvent>> filteredEvents,
      string perspectiveName,
      Guid streamId,
      ConcurrentDictionary<Guid, (MessageEnvelope<IEvent> Envelope, Guid StreamId)> batchProcessedEvents,
      ILifecycleCoordinator? lifecycleCoordinator) {
    foreach (var envelope in filteredEvents) {
      batchProcessedEvents.TryAdd(envelope.MessageId.Value, (envelope, streamId));
      lifecycleCoordinator?.SignalPerspectiveComplete(envelope.MessageId.Value, perspectiveName);
    }
  }

  /// <summary>
  /// Returns true when EVERY event_work_id for the current perspective in the filtered batch
  /// is in the cooldown cache — meaning a previous drain already applied them and we should
  /// skip Apply.
  /// </summary>
  /// <param name="perspectiveName">The current perspective being drained. The decision MUST
  /// only consider work_ids belonging to THIS perspective. Multi-perspective silent-skip bug:
  /// without filtering, marking one perspective's work_id as cooled would also stop another
  /// perspective's Apply from running (since both perspectives share the same EventId in <paramref name="rawByEventId"/>
  /// but have distinct work_ids). When <paramref name="perspectiveName"/> is null (legacy
  /// callers), all entries for the EventId are considered — back-compat mode.</param>
  /// <summary>
  /// Slice 26.15 — partitions <paramref name="filteredEvents"/> into (cooled, fresh).
  /// "Cooled" events are those whose event_work_id is in <paramref name="cache"/> (just
  /// applied, perspective_events row not yet DELETEd by the flusher). "Fresh" events are
  /// the remainder. Drain path runs the inversion detector on the fresh remainder only —
  /// without this, the saga-batch race (44 events committed in two transactions 18ms
  /// apart, drainer re-fetches between completion-flush ticks) made the cooled events look
  /// like real inversions and produced ~1100 spurious rewinds per consumer bulk-import.
  ///
  /// <para>
  /// An envelope is treated as <strong>fresh</strong> when (a) <paramref name="cache"/> is
  /// null, (b) <paramref name="rawByEventId"/> has no row for it (mapping mismatch — same
  /// defensive default as <see cref="_shouldSkipApplyDueToCooldown"/>), or (c) any of its
  /// raw rows under the current perspective is NOT in the cache. An envelope is
  /// <strong>cooled</strong> only when at least one matching raw row exists and ALL such
  /// rows are cached.
  /// </para>
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerPartlyCooledEventDrainTests.cs:Drain_EventWithCooledRowForOnePerspectiveAndFreshRowForAnother_AppliesOnlyTheFreshOneAndLogsTheCooledRowAsync</tests>
  internal static (List<MessageEnvelope<IEvent>> cooled, List<MessageEnvelope<IEvent>> fresh) _partitionByCooldown(
      IReadOnlyList<MessageEnvelope<IEvent>> filteredEvents,
      ILookup<Guid, StreamEventData> rawByEventId,
      RecentlyProcessedEventCache? cache,
      string? perspectiveName = null) {
    var cooled = new List<MessageEnvelope<IEvent>>();
    var fresh = new List<MessageEnvelope<IEvent>>();
    if (cache is null) {
      fresh.AddRange(filteredEvents);
      return (cooled, fresh);
    }
    foreach (var envelope in filteredEvents) {
      var rawRows = rawByEventId[envelope.MessageId.Value];
      var rawSeen = false;
      var allCooled = true;
      foreach (var raw in rawRows) {
        if (perspectiveName is not null
            && raw.PerspectiveName is not null
            && !string.Equals(raw.PerspectiveName, perspectiveName, StringComparison.Ordinal)) {
          continue;
        }
        rawSeen = true;
        if (!cache.WasRecentlyProcessed(raw.EventWorkId)) {
          allCooled = false;
          break;
        }
      }
      if (rawSeen && allCooled) {
        cooled.Add(envelope);
      } else {
        fresh.Add(envelope);
      }
    }
    return (cooled, fresh);
  }

  internal static bool _shouldSkipApplyDueToCooldown(
      IReadOnlyList<MessageEnvelope<IEvent>> filteredEvents,
      ILookup<Guid, StreamEventData> rawByEventId,
      RecentlyProcessedEventCache? cache,
      string? perspectiveName = null) {
    if (cache is null || filteredEvents.Count == 0) {
      return false;
    }
    foreach (var envelope in filteredEvents) {
      var rawRows = rawByEventId[envelope.MessageId.Value];
      var rawSeen = false;
      foreach (var raw in rawRows) {
        // Per-perspective filter: when perspectiveName is supplied, only consider raw rows
        // whose PerspectiveName matches. Rows for OTHER perspectives' work_ids are irrelevant
        // to the current perspective's cooldown decision. See the multi-perspective
        // fanout silent-skip bug.
        if (perspectiveName is not null
            && raw.PerspectiveName is not null
            && !string.Equals(raw.PerspectiveName, perspectiveName, StringComparison.Ordinal)) {
          continue;
        }
        rawSeen = true;
        if (!cache.WasRecentlyProcessed(raw.EventWorkId)) {
          return false;
        }
      }
      // ILookup returns an empty enumerable for missing keys. If we never saw any raw row
      // for this envelope (after filtering), we cannot prove every event_work_id is cooled —
      // default to running the apply. Otherwise a mapping mismatch silently strands the event
      // and prevents PostAllPerspectives from firing (saga events in a consumer application, repro'd by
      // CooldownGateDecisionTests.ShouldSkip_EnvelopeMessageIdNotInRawLookup_ReturnsFalse).
      if (!rawSeen) {
        return false;
      }
    }
    return true;
  }

  /// <summary>
  /// #1862: retires the late events an ephemeral runner dropped instead of rewinding for them, and runs what is left of
  /// the batch. The runner names one straggler per skipped rewind, so a batch holding several is handed back until no
  /// straggler is left in it; every pass removes at least one event, so this ends.
  /// </summary>
  /// <remarks>
  /// A dropped event is retired the way an event a rewind already covered is: its rows are completed with nothing
  /// applied, it is marked in the cooldown and in the cursor cache's rewind memory (so a re-delivery under a new row is
  /// covered rather than dropped again), its lifecycle is signaled, and waiters on it are released without claiming it
  /// was applied. The cursor is not touched. A runner can only drop an event it was handed; a report that names none of
  /// the batch retires nothing.
  /// </remarks>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.StragglerDropped.cs</tests>
  private async Task<(PerspectiveCursorCompletion Result, List<MessageEnvelope<IEvent>> Remaining)> _retireDroppedStragglersAsync(
      IPerspectiveRunner runner,
      PerspectiveCursorCompletion result,
      List<MessageEnvelope<IEvent>> events,
      PerspectiveStreamContext streamCtx,
      DrainBatchContext batchContext,
      CancellationToken ct) {
    var remaining = events;
    while (result.DroppedStragglers.Length > 0) {
      var dropped = result.DroppedStragglers.ToHashSet();
      var retired = remaining.FindAll(e => dropped.Contains(e.MessageId.Value));
      if (retired.Count == 0) {
        break;
      }
      _retireDroppedStragglers(retired, streamCtx, batchContext);
      remaining = remaining.FindAll(e => !dropped.Contains(e.MessageId.Value));
      if (remaining.Count == 0) {
        break;
      }
      result = await runner.RunWithEventsAsync(
        streamCtx.StreamId, streamCtx.PerspectiveName, streamCtx.LastProcessedEventId, remaining, ct);
    }
    return (result, remaining);
  }

  private void _retireDroppedStragglers(
      List<MessageEnvelope<IEvent>> retired,
      PerspectiveStreamContext streamCtx,
      DrainBatchContext batchContext) {
    var retiredIds = retired.ConvertAll(e => e.MessageId.Value);
    _signalCooldownSkippedEvents(
      retired, streamCtx.PerspectiveName, streamCtx.StreamId,
      batchContext.BatchProcessedEvents, batchContext.LifecycleCoordinator);
    _markProcessedInCooldown(_recentlyProcessedEventCache, retired, batchContext.RawByEventId, streamCtx.PerspectiveName);
    _cursorCache.MarkReplayed(streamCtx.StreamId, streamCtx.PerspectiveName, (IEnumerable<Guid>)retiredIds);
    _enqueueDrainModePerspectiveCompletions(streamCtx.StreamId, streamCtx.PerspectiveName, retired, batchContext.RawByEventId);
    _syncEventTracker.MarkProcessedByPerspective((IEnumerable<Guid>)retiredIds, streamCtx.PerspectiveName);
    _recordStragglersDropped(streamCtx.PerspectiveName, retired.Count);
  }

  /// <summary>#1862: counts late events an ephemeral perspective dropped instead of rewinding for them.</summary>
  private void _recordStragglersDropped(string perspectiveName, int count) =>
    _metrics?.StragglersDropped.Add(count, new KeyValuePair<string, object?>(METRIC_TAG_PERSPECTIVE_NAME, perspectiveName));

  /// <summary>
  /// #1361 — removes from <paramref name="freshEvents"/>, and returns, the events a completed rewind was already
  /// run for on this (stream, perspective). Only those events: one the rewind was not run for keeps its own
  /// inversion check, even when it sorts below where the rewind left the stream.
  /// </summary>
  private List<MessageEnvelope<IEvent>> _takeReplayedEvents(
      List<MessageEnvelope<IEvent>> freshEvents,
      ILookup<Guid, StreamEventData> rawByEventId,
      Guid streamId,
      string perspectiveName) {
    var covered = new List<MessageEnvelope<IEvent>>();
    for (var i = freshEvents.Count - 1; i >= 0; i--) {
      var eventId = freshEvents[i].MessageId.Value;
      // #2366: or stamped at or below the frontier a completed replay read through, which the cursor stores, so the
      // copy is covered after a restart and after another path's rewind too.
      if (_cursorCache.WasReplayed(streamId, perspectiveName, eventId)
          || _cursorCache.WasReplayedThrough(streamId, perspectiveName, _commitSequenceOf(rawByEventId, eventId, perspectiveName))) {
        covered.Insert(0, freshEvents[i]);
        freshEvents.RemoveAt(i);
      }
    }
    return covered;
  }

  /// <summary>The commit sequence of an event's work row for the perspective, or null when its event is not stamped.</summary>
  private static long? _commitSequenceOf(ILookup<Guid, StreamEventData> rawByEventId, Guid eventId, string perspectiveName) =>
    rawByEventId[eventId]
      .Where(raw => raw.PerspectiveName is null || string.Equals(raw.PerspectiveName, perspectiveName, StringComparison.Ordinal))
      .Select(raw => raw.CommitSequence)
      .FirstOrDefault(seq => seq.HasValue);

  /// <summary>
  /// Marks every event_work_id for these envelopes (filtered by <paramref name="perspectiveName"/>
  /// when populated) as recently processed. Called after a successful apply or rewind so
  /// subsequent drain ticks within the TTL window short-circuit.
  /// </summary>
  /// <remarks>
  /// Multi-perspective silent-skip bug: marking ALL raw rows under an EventId — not just the
  /// current perspective's — would put OTHER perspectives' work_ids into the cooldown cache.
  /// On the next drain those perspectives would short-circuit before Apply, never updating
  /// their model. The per-perspective filter scopes the mark to the current perspective only.
  /// </remarks>
  internal static void _markProcessedInCooldown(
      RecentlyProcessedEventCache? cache,
      List<MessageEnvelope<IEvent>> filteredEvents,
      ILookup<Guid, StreamEventData> rawByEventId,
      string? perspectiveName = null) {
    if (cache is null || filteredEvents.Count == 0) {
      return;
    }
    foreach (var envelope in filteredEvents) {
      foreach (var raw in rawByEventId[envelope.MessageId.Value]) {
        if (perspectiveName is not null
            && raw.PerspectiveName is not null
            && !string.Equals(raw.PerspectiveName, perspectiveName, StringComparison.Ordinal)) {
          continue;
        }
        cache.MarkProcessed(raw.EventWorkId);
      }
    }
  }

  /// <summary>
  /// Runs immediately after a successful RunWithEventsAsync and before the coordinator's
  /// ReportCompletionAsync call. Covers cursor update, batch-tracker bookkeeping, the
  /// PostPerspectiveInline lifecycle receptor fan, and the WhenAll
  /// SignalPerspectiveComplete callouts.
  /// </summary>
  private async Task _applyDrainModePerspectiveCompletionAsync(
      PerspectiveStreamContext streamCtx,
      List<MessageEnvelope<IEvent>> filteredEvents,
      PerspectiveCursorCompletion result,
      DrainBatchContext batchContext,
      ProcessingMode? processingMode,
      CancellationToken ct) {
    // Slice 26.17: mark cooldown FIRST, BEFORE cursor cache update. Invariant: if cursor
    // cache advances, cooldown must already contain the work_ids of the events applied to
    // produce that advance. Reversing this order (cursor first, cooldown later) was the
    // dominant residual inversion cause in a consumer run: when a lifecycle receptor invoker
    // between cursor update and the deferred cooldown-mark call threw or the lease
    // canceled, cursor advanced but cooldown stayed empty. The next drain saw pending
    // events that weren't in cooldown, the inversion detector compared them against the
    // advanced cursor, and triggered a spurious full-replay rewind. With the order
    // flipped, the failure mode is safe: cooldown set + cursor not yet advanced means the
    // next drain finds all events cooled and short-circuits via _signalCooldownSkippedEvents.
    _markProcessedInCooldown(_recentlyProcessedEventCache, filteredEvents, batchContext.RawByEventId, streamCtx.PerspectiveName);

    _cursorCache.Set(streamCtx.StreamId, streamCtx.PerspectiveName, result.LastEventId);

    // Slice 26.11: track the commit_sequence cursor alongside the event_id one. The run reports where
    // it ended; the batch lookup is the fallback for a run that does not.
    //
    // The lookup alone was wrong for any run that did not apply the batch's own rows. A replay
    // re-reads the stream and finishes at its frontier, which is not a row this batch claimed, so the
    // lookup came back empty, this cursor kept its pre-rewind value, and the event-id cursor moved
    // without it. The detector reads the commit sequence whenever it has one, so it then judged every
    // later batch against a position the rewind had already replaced, and under-reported: an event out
    // of order against the new position read as forward progress and was dropped as already applied,
    // leaving the row short with nothing pending to repair it (#1365).
    if (result.LastEventId != Guid.Empty) {
      var lastSeq = result.LastCommitSequence
        ?? batchContext.RawByEventId[result.LastEventId]
          .Where(raw => raw.CommitSequence.HasValue)
          .Select(raw => (long?)raw.CommitSequence!.Value)
          .DefaultIfEmpty(null)
          .Max();
      if (lastSeq.HasValue) {
        _cursorCache.SetCommitSequence(streamCtx.StreamId, streamCtx.PerspectiveName, lastSeq);
      }
    }

    foreach (var envelope in filteredEvents) {
      var id = envelope.MessageId.Value;
      batchContext.BatchProcessedEvents.TryAdd(id, (envelope, streamCtx.StreamId));
      // Drain mode has no rewind: every event reaching here is new.
      batchContext.BatchIsNewByEventId.AddOrUpdate(id, true, (_, _) => true);
    }

    // Fire PostPerspectiveInline. The invoker is a no-op when no receptors exist at the stage
    // (compile-time or runtime), so skipping based on a startup-cached flag would miss
    // integration-test receptors registered later. ImmediateDetached is not fired here: a
    // perspective projects the event, it does not handle it (#1386).
    var replayOpts = new LifecycleReplayOptions(processingMode);
    await _invokeLifecycleReceptorsForEventsAsync(
      filteredEvents, streamCtx, result.PerspectiveType, result.LastEventId,
      LifecycleStage.PostPerspectiveInline, replayOpts, ct);

    if (batchContext.LifecycleCoordinator is not null) {
      foreach (var envelope in filteredEvents) {
        batchContext.LifecycleCoordinator.SignalPerspectiveComplete(envelope.MessageId.Value, streamCtx.PerspectiveName);
      }
    }
  }

  /// <summary>
  /// The work rows a drain pair completes for the events it handled: its own perspective's rows, and a row that names no
  /// perspective. A lap's pairs are formed from every perspective that applies its events and run in parallel, so a pair
  /// that completed every row of an event completed another perspective's row too: a flagged rewind's trigger row was
  /// completed by a pair that applied the event live, before the rewind ran, and a row whose own pair then failed was
  /// completed with nothing applied.
  /// </summary>
  /// <param name="perspectiveName">The pair's perspective.</param>
  /// <param name="handledEvents">The events the pair applied, or completed with nothing applied.</param>
  /// <param name="rawByEventId">The batch's fetched rows, by event.</param>
  /// <returns>The rows' work ids.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveWorkerDrainCompletionWorkIdsTests.cs</tests>
  internal static List<Guid> DrainCompletionWorkIds(
      string perspectiveName, List<MessageEnvelope<IEvent>> handledEvents, ILookup<Guid, StreamEventData> rawByEventId) {
    return [.. handledEvents
      .SelectMany(envelope => rawByEventId[envelope.MessageId.Value])
      .Where(raw => raw.PerspectiveName is null || string.Equals(raw.PerspectiveName, perspectiveName, StringComparison.Ordinal))
      .Select(raw => raw.EventWorkId)];
  }

  /// <summary>
  /// Enqueues one PerspectiveEventCompletion per raw row of the pair's perspective (<see cref="DrainCompletionWorkIds"/>), then fires
  /// OnPerspectiveEventProcessed when the stream produced any events. Splitting this off keeps
  /// the ordering of the original monolith's two "if Completed" blocks around ReportCompletion.
  /// </summary>
  private void _enqueueDrainModePerspectiveCompletions(
      Guid streamId,
      string perspectiveName,
      List<MessageEnvelope<IEvent>> filteredEvents,
      ILookup<Guid, StreamEventData> rawByEventId) {
    foreach (var workId in DrainCompletionWorkIds(perspectiveName, filteredEvents, rawByEventId)) {
      _pendingEventCompletions.Enqueue(new PerspectiveEventCompletion {
        EventWorkId = workId
      });
    }

    if (filteredEvents.Count > 0) {
      OnPerspectiveEventProcessed?.Invoke(new PerspectiveEventProcessedEvent {
        PerspectiveName = perspectiveName,
        StreamId = streamId,
        EventCount = filteredEvents.Count,
        EventIds = filteredEvents.ConvertAll(e => e.MessageId.Value)
      });
    }
  }


  /// <summary>
  /// <para>Reconciles completion state and groups work items for processing.</para>
  ///
  /// <para>Historically extracted acknowledgement counts from SQL-returned metadata
  /// (perspective_completions_processed / _failures_processed). That path is
  /// silently dropped when the SQL response has no perspective/outbox/inbox
  /// rows — post-burst idle cycles leave completions stuck in "Sent" state
  /// until ResetStale resets them (5–60 min backoff), producing repeating
  /// "Perspective batch: completed=N" log entries that resend the same
  /// completions indefinitely. Matches the bug fixed in the legacy
  /// WorkCoordinatorPublisherWorker (since removed).</para>
  ///
  /// <para>Fix: acknowledge the local sent-count captured at submission time. The
  /// SQL's perspective_completions_processed is just
  /// jsonb_array_length(p_perspective_completions), so it always equals
  /// what we sent — the round-trip is redundant.</para>
  /// </summary>
  /// <summary>
  /// WorkIds admitted by the dedup filter but not yet recorded in <see cref="_processedEventCache"/>
  /// — i.e. currently between CLAIM and APPLY (issue #520). The durable cache is only written after
  /// Apply, so without this the claim→Apply span is unguarded and a redelivery arriving inside it
  /// passes the filter and applies a second time. Entries live for exactly one batch: the batch
  /// releases them in a finally, after which either the completion path has recorded the WorkId in
  /// the durable cache (still deduped) or the work failed and must be retried (correctly admitted
  /// again). In-memory by design — a process restart clears it, which is the safe direction.
  /// </summary>
  private readonly ConcurrentDictionary<Guid, byte> _claimWindowWorkIds = new();

  /// <summary>
  /// Held sink rows whose predecessor wake fired while the run that held them still had them reserved: re-offered
  /// then, they would be deduped against that reservation and wait for their lease to lapse. The batch that releases
  /// the reservation re-offers them instead.
  /// </summary>
  private readonly ConcurrentDictionary<Guid, PerspectiveWork> _reofferOnRelease = new();

  /// <summary>
  /// Releases a batch's claim-window reservations when the batch scope exits — on the success
  /// path, on an exception, and on cancellation alike (a <c>using</c> declaration compiles to
  /// try/finally). Releasing unconditionally is deliberate: work that COMPLETED was already
  /// recorded in the durable <see cref="_processedEventCache"/> by the completion path and stays
  /// deduped, while work that did NOT complete must become claimable again or it would be
  /// silently un-retryable until process restart. Trading a duplicate-apply bug for a
  /// message-loss bug would be the worse outcome, so the release is never conditional.
  /// </summary>
  private readonly struct ClaimWindowScope(
      ConcurrentDictionary<Guid, byte> reservations,
      List<Guid> owned,
      WorkCompletionMeter? completionMeter,
      int workItemCount,
      Action<Guid> onReleased)
    : IDisposable {
    public void Dispose() {
      foreach (var workId in owned) {
        reservations.TryRemove(workId, out _);
        onReleased(workId);
      }

      // The batch has stopped occupying this instance, so the claim loop's outstanding budget can
      // count it as drained. Recorded here rather than at any individual completion path because
      // this scope already carries the guarantee needed — it releases "when the batch scope exits,
      // whatever the outcome" — and this worker reaches its end state through several modes (drain,
      // rewind, collective sink). Hooking those individually is how a completion path gets missed,
      // and a missed path under-reports drain, shrinks the budget, and throttles a healthy service.
      completionMeter?.Record(workItemCount);
    }
  }

  private List<IGrouping<(Guid StreamId, string PerspectiveName), PerspectiveWork>>
    _reconcileAcknowledgementsAndPrepareWork(
      WorkBatch workBatch,
      int sentCompletionCount,
      int sentFailureCount,
      List<Guid> claimWindowReservations) {

    // 5-6. Acknowledge the local sent-count (not the SQL-returned metadata).
    _completionStrategy.MarkAsAcknowledged(sentCompletionCount, sentFailureCount);

    // 6a. DB confirmed completion — start TTL countdown for in-flight dedup entries
    _processedEventCache.ActivateRetention();

    // 7. Clear only Acknowledged items
    _completionStrategy.ClearAcknowledged();

    // 8. Reset stale items (sent but not acknowledged for > timeout) back to Pending
    _completionStrategy.ResetStale(_timeProvider.GetUtcNow());

    // 9. Dedup: filter out work items already processed within retention window
    var dedupedWork = _filterDuplicateWorkItems(workBatch.PerspectiveWork, claimWindowReservations);

    // Group perspective work items by (StreamId, PerspectiveName)
    // Each work item represents a single event, but the runner processes ALL events for a stream
    // So we only call RunAsync() ONCE per (stream, perspective) pair
    var groupedWork = dedupedWork
      .GroupBy(w => (w.StreamId, w.PerspectiveName))
      .ToList();

    return groupedWork;
  }

  /// <summary>
  /// Records batch composition metrics and sets tracing tags on the batch activity.
  /// </summary>
  private void _recordBatchMetrics(
      Activity? batchActivity,
      WorkBatch workBatch,
      List<IGrouping<(Guid StreamId, string PerspectiveName), PerspectiveWork>> groupedWork,
      PerspectiveCursorCompletion[] completionsToSend,
      PerspectiveCursorFailure[] failuresToSend) {

    // perspectivesPerEventType is built once at startup from the registry.
    // It maps event_type → ALL perspective names, ensuring WhenAll expectations
    // are complete regardless of which perspectives are in this batch.

    // Record batch composition metrics
    _metrics?.BatchWorkItems.Record(workBatch.PerspectiveWork.Count);
    _metrics?.BatchStreamGroups.Record(groupedWork.Count);

    // Add batch metrics to parent span for tracing visibility
    batchActivity?.SetTag("whizbang.perspective.batch.work_items", workBatch.PerspectiveWork.Count);
    batchActivity?.SetTag("whizbang.perspective.batch.groups", groupedWork.Count);
    batchActivity?.SetTag("whizbang.perspective.batch.completions_sent", completionsToSend.Length);
    batchActivity?.SetTag("whizbang.perspective.batch.failures_sent", failuresToSend.Length);
  }

  /// <summary>
  /// Logs diagnostic information about the batch composition.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveWorkerBatchCompositionLoggingTests.cs</tests>
  internal static void LogBatchComposition(
      ILogger logger,
      WorkBatch workBatch,
      List<IGrouping<(Guid StreamId, string PerspectiveName), PerspectiveWork>> groupedWork) {
    // Runs on every batch with a line per group; with debug off it must not box a value per group (#1756)
    if (!logger.IsEnabled(LogLevel.Debug)) {
      return;
    }

#pragma warning disable CA1848, CA1873 // Diagnostic logging for perspective work batch
    logger.LogDebug("Perspective channel batch: PerspectiveWork count: {WorkCount}, Grouped into {GroupCount} unique (StreamId, PerspectiveName) pairs",
      workBatch.PerspectiveWork.Count, groupedWork.Count);
    foreach (var g in groupedWork) {
      logger.LogDebug("  - {PerspectiveName}/{StreamId}: {ItemCount} work items", g.Key.PerspectiveName, g.Key.StreamId, g.Count());
    }
    if (workBatch.PerspectiveWork.Count == 0) {
      logger.LogDebug("NO PERSPECTIVE WORK CLAIMED - check wh_message_associations and wh_perspective_cursors");
    }
#pragma warning restore CA1848, CA1873
  }

  /// <summary>
  /// Phase 1: Resolves runner, event store, loads upcoming events, and extracts trace context
  /// for a single perspective group. Returns null runner if resolution fails (caller should skip).
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Resolves one perspective group's dependencies inside a scope the caller owns. The scope, the coordinator and the invoker come from the caller's lifetime and cannot be re-resolved here; the rest names the group and the trace parent its work belongs under.")]
  private async Task<(PerspectiveCursorInfo? Checkpoint, IPerspectiveRunner? Runner, IEventStore? EventStore,
                       List<MessageEnvelope<IEvent>>? UpcomingEvents, ActivityContext PerspectiveParentContext)>
    _resolveDependenciesAndLoadEventsAsync(
      AsyncServiceScope scope,
      IWorkCoordinator workCoordinator,
      IReceptorInvoker? receptorInvoker,
      Guid streamId,
      string perspectiveName,
      Activity? batchActivity,
      ActivityContext effectiveParent,
      CancellationToken cancellationToken,
      ClaimedPrefetch? prefetched = null) {

    // Look up the checkpoint to get the LastProcessedEventId: a set-based batch read every group's with one statement
    // (#2246); otherwise the group's own read.
    PerspectiveCursorInfo? checkpoint;
    if (prefetched is { } batchRead) {
      checkpoint = batchRead.Checkpoint;
    } else {
      var checkpointSw = System.Diagnostics.Stopwatch.StartNew();
      checkpoint = await workCoordinator.GetPerspectiveCursorAsync(
        streamId, perspectiveName, cancellationToken);
      _metrics?.CheckpointDuration.Record(checkpointSw.Elapsed.TotalMilliseconds);
    }

    var lastProcessedEventId = checkpoint?.LastEventId;

    if (_logger.IsEnabled(LogLevel.Information)) {
      var lastProcessedStr = lastProcessedEventId?.ToString() ?? "null (never processed)";
      LogProcessingPerspectiveCursor(_logger, perspectiveName, streamId, lastProcessedStr);
    }

    // Resolve the generated IPerspectiveRunner for this perspective
    var registry = scope.ServiceProvider.GetService<IPerspectiveRunnerRegistry>();
    if (registry == null) {
      LogPerspectiveRunnerRegistryNotRegistered(_logger, perspectiveName);
      return (checkpoint, null, null, null, default);
    }

    // DIAGNOSTIC: Log registry resolution details
    if (_logger.IsEnabled(LogLevel.Debug)) {
      var registryType = TypeNameFormatter.DisplayName(registry.GetType());
      LogRunnerRegistryResolved(_logger, perspectiveName, registryType, registry.GetHashCode());
    }

    var runner = registry.GetRunner(perspectiveName, scope.ServiceProvider);
    if (runner == null) {
      LogNoPerspectiveRunnerFound(_logger, perspectiveName, streamId);
      return (checkpoint, null, null, null, default);
    }

    // DIAGNOSTIC: Log runner resolution details
    if (_logger.IsEnabled(LogLevel.Debug)) {
      var runnerType = TypeNameFormatter.DisplayName(runner.GetType());
      LogRunnerInstanceResolved(_logger, perspectiveName, runnerType, runner.GetHashCode());
    }

    // Resolve IEventStore from scope (it's registered as scoped, not singleton)
    var eventStore = scope.ServiceProvider.GetService<IEventStore>();

    // DIAGNOSTIC: Log lifecycle invocation dependencies for debugging
    LogLifecycleDependenciesResolved(_logger,
      perspectiveName, streamId,
      receptorInvoker is not null, eventStore is not null, _eventTypeProvider.IsAvailable);

    // Load events early to extract trace context for distributed tracing; a set-based batch read every group's events
    // with one read (#2246).
    var (upcomingEvents, perspectiveParentContext) = prefetched is { } batchEvents
      ? (batchEvents.Upcoming, _traceContextOf(batchEvents.Upcoming, batchActivity, effectiveParent))
      : await _loadUpcomingEventsAndExtractTraceContextAsync(
          eventStore, streamId, lastProcessedEventId, batchActivity, effectiveParent, cancellationToken);

    return (checkpoint, runner, eventStore, upcomingEvents, perspectiveParentContext);
  }

  /// <summary>
  /// Handles the collective-event sink. A collective event is routed (migration 061) to the fixed
  /// <see cref="CollectiveRouting.SINK_PERSPECTIVE_NAME"/> perspective rather than a per-stream runner.
  /// This loads the collective event(s) on the sink stream after its cursor, dispatches each through
  /// <see cref="ICollectiveDispatcher"/> exactly once (the dispatcher fans out to every matching model
  /// handler internally), and advances the sink cursor via the normal completion path. Bypasses the
  /// per-stream runner entirely — a collective event has no single target stream.
  /// </summary>
  /// <remarks>
  /// Returns without dispatching (leaving the work for a later, properly-configured instance) when the
  /// collective infrastructure isn't registered in this service — emitting a collective event a service
  /// doesn't handle is not an error.
  /// </remarks>
  /// <summary>
  /// Registers a <see cref="LeaseHandle"/> for each leased sink work row so the per-batch renewal
  /// enqueues survive <c>LeaseRenewalWorker</c>'s registry filter (mirrors OutboxPublishWorker's
  /// handle-per-work registration). TryGet-guarded: a re-offered row whose prior handle is still
  /// registered is skipped rather than thrown — the drain caller catches only
  /// <see cref="OperationCanceledException"/>, so a Register throw here would fault the host.
  /// </summary>
  private SinkLeaseScope _registerSinkLeases(Guid[] sinkWorkIds, CancellationToken cancellationToken) {
    if (_leaseRegistry is null || sinkWorkIds.Length == 0) {
      return new SinkLeaseScope([]);
    }
    var leaseDeadline = _timeProvider.GetUtcNow()
      + TimeSpan.FromSeconds(Math.Max(1, _leaseRenewalOptions.LeaseSeconds - _leaseHandleOptions.LeaseGraceSeconds));
    var handles = new List<LeaseHandle>(sinkWorkIds.Length);
    foreach (var workId in sinkWorkIds.Distinct()) {
      if (_leaseRegistry.TryGet(WorkCategory.PerspectiveEvent, workId, out _)) {
        continue;
      }
      var handle = new LeaseHandle(
        workId: workId,
        category: WorkCategory.PerspectiveEvent,
        deadline: leaseDeadline,
        // Uncapped: sink renewals are PROGRESS-GATED (one enqueue per committed apply batch), so a
        // hung apply stops enqueuing and its lease expires naturally — the cap exists to surface
        // renewals that fire regardless of progress and here would end renewal protection at batch
        // N+1 of any longer apply while warning once per remaining batch.
        maxRenewals: int.MaxValue,
        timeProvider: _timeProvider,
        linkedTokens: [cancellationToken]);
      _leaseRegistry.Register(handle);
      handles.Add(handle);
    }
    return new SinkLeaseScope(handles);
  }

  /// <summary>Disposes the sink's registered lease handles when the dispatch span ends (the registry
  /// auto-removes each handle on dispose).</summary>
  private readonly struct SinkLeaseScope(List<LeaseHandle> handles) : IDisposable {
    public void Dispose() {
      foreach (var handle in handles) {
        handle.Dispose();
      }
    }
  }

  private async Task _processCollectiveSinkAsync(
      AsyncServiceScope scope,
      IWorkCoordinator workCoordinator,
      Guid streamId,
      Guid[] sinkWorkIds,
      CancellationToken cancellationToken) {

    sinkWorkIds = _takeHeldBackSinkRows(streamId, sinkWorkIds);

    // Drain re-offer during the completion-flush window: a prior dispatch already completed these
    // rows (they sit in the processed-event cache until the DB acks their DELETE) but the refetch
    // still sees them and the cursor read may not reflect the advance yet. Without this guard the
    // sink re-reads the same collective envelope and dispatches it again: each handler's progress
    // record (#1969) skips an apply that finished and resumes one that did not, so nothing is applied
    // twice, but the guard still saves the dispatch and its per-handler record reads. Mirror of the
    // per-event path's _filterDuplicateWorkItems. Only the ALL-completed case skips — a mixed set
    // means a new collective event arrived and the cursor-driven dispatch below handles ordering.
    // Both producers drop Guid.Empty before calling, and held-back rows are earlier runs' ids, so
    // every id here is a real row; an empty set has nothing completed and is dispatched.
    if (sinkWorkIds.Length > 0 && sinkWorkIds.All(_processedEventCache.Contains)) {
      _processedEventCache.Observer.OnEventsDeduped(
        sinkWorkIds, CollectiveRouting.SINK_PERSPECTIVE_NAME, streamId);
      return;
    }

    var dispatcher = scope.ServiceProvider.GetService<ICollectiveDispatcher>();
    var sessionAccessor = scope.ServiceProvider.GetService<ICollectiveSessionAccessor>();
    var eventStore = scope.ServiceProvider.GetService<IEventStore>();
    var typeProvider = _eventTypeProvider;

    if (!_collectiveInfrastructureReady(streamId, dispatcher, sessionAccessor, eventStore)) {
      return;
    }

    // Per-batch renewal enqueues are filtered by LeaseRenewalWorker against the LeaseRegistry —
    // an id with no registered LeaseHandle is silently skipped, so without this the renewals
    // never reach wh_renew_held_leases and the DB lease still expires under a long multi-batch apply.
    using var sinkLeaseScope = _registerSinkLeases(sinkWorkIds, cancellationToken);

    var checkpoint = await workCoordinator.GetPerspectiveCursorAsync(
      streamId, CollectiveRouting.SINK_PERSPECTIVE_NAME, cancellationToken).ConfigureAwait(false);
    var lastProcessedEventId = checkpoint?.LastEventId;

    var batch = await _loadCollectiveSinkBatchAsync(
      workCoordinator, eventStore, typeProvider, streamId, sinkWorkIds, lastProcessedEventId, cancellationToken)
      .ConfigureAwait(false);
    if (batch is null) {
      return;
    }
    var collectiveEnvelopes = batch.Envelopes;
    var completedWorkIds = batch.WorkIds;
    var workIdByEventId = batch.WorkIdByEventId;
    if (collectiveEnvelopes.Count == 0) {
      // No collective event to dispatch, yet the sink rows were leased — the cursor already advanced
      // past them (a prior run applied the event and advanced the cursor without completing the row,
      // or a stale re-lease). Complete them anyway so claim_orphaned stops re-leasing them into a
      // no-op loop; leaving them keeps processed_at=NULL and re-spins the whole death-spiral.
      // Counted as skipped (#738): a rising count is that re-lease loop showing itself.
      _compositeMetrics?.CollectivesSkipped.Add(completedWorkIds.Length);
      _completeCollectiveSinkWorkRows(completedWorkIds);
      return;
    }
    _compositeMetrics?.CollectivesReceived.Add(collectiveEnvelopes.Count);

    // #1003: each collective goes after its predecessor when both are in this run, and the run stops at the first one
    // that has to wait for a predecessor this receiver has not seen yet.
    collectiveEnvelopes = _orderAfterPredecessors(collectiveEnvelopes);
    var (holdAt, holdFor) = await _findPredecessorHoldAsync(
      collectiveEnvelopes, batch.QueuedEventIds, workCoordinator, typeProvider, streamId, cancellationToken).ConfigureAwait(false);

    var session = sessionAccessor.GetSession(scope.ServiceProvider);
    var lastEventId = lastProcessedEventId ?? Guid.Empty;
    var applied = new List<MessageEnvelope<IEvent>>(collectiveEnvelopes.Count);
    var changes = new Dictionary<Guid, MessageChanges>(collectiveEnvelopes.Count);

    foreach (var envelope in holdAt < 0 ? collectiveEnvelopes : collectiveEnvelopes.GetRange(0, holdAt)) {
      var collectiveEvent = (ICollectiveEvent)envelope.Payload;
      try {
        var dispatched = await dispatcher.DispatchAsync(collectiveEvent, envelope.MessageId.Value, session,
          onBatchApplied: ct => _renewSinkLeasesAsync(sinkWorkIds, ct),
          cancellationToken: cancellationToken)
          .ConfigureAwait(false);
        changes[envelope.MessageId.Value] = MessageChanges.ForCollective(dispatched.ChangedProperties);
        await _rewindRowsAppliedLateAsync(scope, collectiveEvent, envelope.MessageId.Value, cancellationToken).ConfigureAwait(false);
      } catch (CollectiveApplyLockBusyException busy) when (!_options.CollectiveLockBusyCountsAsFailure) {
        // Busy, not failed (#964): another batch holds the apply lock for the same table and scope, and this one
        // waited out every renewal of its bounded wait. Nothing is wrong with the event, so no failure is reported
        // (the failure count drives dead-lettering) and its row is not completed: it applies later, resuming after the
        // last batch that committed, which its progress record names (#1969). The collectives this run applied before
        // it are complete (#1003), so the retry starts at this one.
        LogCollectiveApplyLockBusy(_logger, streamId, envelope.MessageId.Value, busy.Table, busy.WaitedSeconds);
        await _completeAppliedCollectivesAsync(
          scope, workCoordinator, streamId, new AppliedCollectives(applied, changes), _workIdsOfApplied(completedWorkIds, workIdByEventId, collectiveEnvelopes, applied.Count),
          reportCursor: true, cancellationToken).ConfigureAwait(false);
        return;
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        // A failing collective apply must NOT crash the host. Without this guard the exception propagates out
        // of the perspective batch, re-throws at the cursor catch, and trips BackgroundServiceExceptionBehavior
        // = StopHost — one poison collective event then crash-loops the whole service. Instead: report the
        // failure (records it + increments the __collective__ sink row's attempt count for eventual
        // dead-lettering), advance the cursor only to the last SUCCESSFUL event, and stop processing this
        // stream's collective batch without re-throwing. The collectives applied before it are complete (#1003).
        LogErrorProcessingPerspectiveCursor(_logger, ex, CollectiveRouting.SINK_PERSPECTIVE_NAME, streamId);
        _metrics?.Errors.Add(1);
        var failure = new PerspectiveCursorFailure {
          StreamId = streamId,
          PerspectiveName = CollectiveRouting.SINK_PERSPECTIVE_NAME,
          LastEventId = lastEventId,
          Status = PerspectiveProcessingStatus.Failed,
          Error = ex.Message,
        };
        await _completionStrategy.ReportFailureAsync(failure, workCoordinator, cancellationToken).ConfigureAwait(false);
        await _completeAppliedCollectivesAsync(
          scope, workCoordinator, streamId, new AppliedCollectives(applied, changes), _workIdsOfApplied(completedWorkIds, workIdByEventId, collectiveEnvelopes, applied.Count),
          reportCursor: false, cancellationToken).ConfigureAwait(false);
        return;
      }
      _compositeMetrics?.CollectivesApplied.Add(1);
      lastEventId = envelope.MessageId.Value;
      applied.Add(envelope);
      _collectivePredecessorHolds.Forget(lastEventId);
    }

    if (holdAt >= 0) {
      // The collectives before the held one are complete; the held one and every one behind it wait, held back for the
      // next run on the stream, which the predecessor's arrival starts, or the wake when the wait runs out.
      var appliedWorkIds = _workIdsOfApplied(completedWorkIds, workIdByEventId, collectiveEnvelopes, applied.Count);
      await _completeAppliedCollectivesAsync(
        scope, workCoordinator, streamId, new AppliedCollectives(applied, changes), appliedWorkIds, reportCursor: true, cancellationToken)
        .ConfigureAwait(false);
      var waiting = sinkWorkIds.Except(appliedWorkIds).ToArray();
      _settleHeldBackSinkRows(streamId, sinkWorkIds, waiting);
      _wakeAfterPredecessorHold(streamId, waiting, holdFor);
      return;
    }

    // Nothing on the stream is waiting any more, so a wake armed for an earlier hold has nothing left to re-offer.
    if (_collectiveHoldWakes.TryRemove(streamId, out var pendingWake)) {
      pendingWake.Timer.Dispose();
    }
    await _completeAppliedCollectivesAsync(
      scope, workCoordinator, streamId, new AppliedCollectives(applied, changes), completedWorkIds, reportCursor: true, cancellationToken)
      .ConfigureAwait(false);
  }

  /// <summary>
  /// After a fan-out's apply commits (#2622), asks each fan-out of the event's type to rewind the rows the apply reached
  /// that had already folded an own event committed after it, so each live row comes out as its replay. A failure here
  /// is a sink failure, as a failed apply is: the retry resumes after what committed (#1969) and asks again.
  /// A host whose driver registers no rewinds leaves every row as the apply left it.
  /// </summary>
  private async Task _rewindRowsAppliedLateAsync(
      AsyncServiceScope scope, ICollectiveEvent applied, Guid eventId, CancellationToken cancellationToken) {
    if (applied is not FanOutCollectiveEvent fanOut
        || scope.ServiceProvider.GetService<IFanOutLateApplyRewinds>() is not { } rewinds) {
      return;
    }
    var target = (FanOutScope)fanOut.Scope;
    foreach (var entry in _fanOutEntries.Where(e => e.EventType == target.EventType)) {
      await rewinds.RewindRowsAppliedLateAsync(entry, target.StreamId, target.TenantId, eventId, cancellationToken)
        .ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Signals each perspective a fanned-out event targets that the event is applied (#2637): once its set-based apply has
  /// committed, every row it reaches holds it, so a sync wait on the perspective for the event completes, however many
  /// rows it changed, none included. Marked applied and processed under each fan-out's perspective, as a perspective's
  /// own completion marks the events it folded.
  /// </summary>
  private void _signalFanOutPerspectivesApplied(List<MessageEnvelope<IEvent>> applied) {
    foreach (var envelope in applied.Where(static e => e.Payload is FanOutCollectiveEvent)) {
      Guid[] eventId = [envelope.MessageId.Value];
      var eventType = ((FanOutCollectiveEvent)envelope.Payload).Event.GetType();
      foreach (var perspectiveName in _fanOutEntries.Where(e => e.EventType == eventType).Select(e => e.PerspectiveName).Distinct(StringComparer.Ordinal)) {
        _syncEventTracker.MarkApplied(eventId, perspectiveName);
        _syncEventTracker.MarkProcessedByPerspective(eventId, perspectiveName);
      }
    }
  }

  /// <summary>Whether the collective sink can run; logs what is missing when it cannot.</summary>
  private bool _collectiveInfrastructureReady(
      Guid streamId,
      [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] ICollectiveDispatcher? dispatcher,
      [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] ICollectiveSessionAccessor? sessionAccessor,
      [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] IEventStore? eventStore) {
    if (dispatcher is not null && sessionAccessor is not null && eventStore is not null && _eventTypeProvider.IsAvailable) {
      return true;
    }
#pragma warning disable CA1848
    _logger.LogWarning(
      "Collective sink work for stream {StreamId} skipped — collective infrastructure not registered " +
      "(dispatcher={HasDispatcher}, sessionAccessor={HasSession}, eventStore={HasEventStore}, typeProvider={HasEventTypes}).",
      streamId, dispatcher is not null, sessionAccessor is not null, eventStore is not null, _eventTypeProvider.IsAvailable);
#pragma warning restore CA1848
    return false;
  }

  /// <summary>
  /// The run's collectives with each one moved after its predecessor when both are in the run (#1003). A receiver
  /// applies a key's collectives in the order it committed them, the order they arrived, and transport can deliver
  /// them in another order than they were sent; the predecessor link puts them back. Otherwise queue order is kept.
  /// </summary>
  private static List<MessageEnvelope<IEvent>> _orderAfterPredecessors(List<MessageEnvelope<IEvent>> envelopes) {
    var byId = new Dictionary<Guid, MessageEnvelope<IEvent>>(envelopes.Count);
    foreach (var envelope in envelopes) {
      byId[envelope.MessageId.Value] = envelope;
    }
    var ordered = new List<MessageEnvelope<IEvent>>(envelopes.Count);
    var placed = new HashSet<Guid>();
    foreach (var envelope in envelopes) {
      _placeAfterPredecessor(envelope, byId, placed, ordered);
    }
    return ordered;
  }

  /// <summary>Places a collective, its predecessor in the run first; a collective already placed is not placed again.</summary>
  private static void _placeAfterPredecessor(
      MessageEnvelope<IEvent> envelope, Dictionary<Guid, MessageEnvelope<IEvent>> byId, HashSet<Guid> placed,
      List<MessageEnvelope<IEvent>> ordered) {
    if (!placed.Add(envelope.MessageId.Value)) {
      return;
    }
    if (((ICollectiveEvent)envelope.Payload).PredecessorId is { } predecessorId
        && byId.TryGetValue(predecessorId, out var predecessor)) {
      _placeAfterPredecessor(predecessor, byId, placed, ordered);
    }
    ordered.Add(envelope);
  }

  /// <summary>
  /// The first of the run's collectives that has to wait for its predecessor, and how much longer, or -1 (#1003). A
  /// collective waits when it names a predecessor of a type this receiver handles that it has not seen: neither earlier
  /// in the run nor in its event store, or still queued behind a run that does not hold it. It waits at most
  /// <see cref="PerspectiveWorkerOptions.CollectivePredecessorWaitSeconds"/>, then applies with a warning and a count.
  /// A collective with no link, which is what a publisher that sends none produces, applies as it always did. Without
  /// the sink queue there is no ordering to restore, so nothing waits.
  /// </summary>
  private async Task<(int Index, TimeSpan HoldFor)> _findPredecessorHoldAsync(
      List<MessageEnvelope<IEvent>> envelopes, HashSet<Guid>? queuedEventIds, IWorkCoordinator workCoordinator,
      IEventTypeProvider typeProvider, Guid streamId, CancellationToken cancellationToken) {
    if (queuedEventIds is null || _options.CollectivePredecessorWaitSeconds <= 0) {
      return (-1, TimeSpan.Zero);
    }
    var wait = TimeSpan.FromSeconds(_options.CollectivePredecessorWaitSeconds);
    var handledTypes = EventTypeMatchingHelper.BuildTypeLookup(typeProvider.GetEventTypes());
    var seenInRun = new HashSet<Guid>();
    for (var i = 0; i < envelopes.Count; i++) {
      var eventId = envelopes[i].MessageId.Value;
      var collective = (ICollectiveEvent)envelopes[i].Payload;
      if (collective.PredecessorId is { } predecessorId
          && !seenInRun.Contains(predecessorId)
          && collective.PredecessorType is { } predecessorType
          && (EventTypeMatchingHelper.TryResolveType(handledTypes, predecessorType, out _)
              || RepresentedMessageReader.IsRepresentedAmong(handledTypes, predecessorType))
          && (queuedEventIds.Contains(predecessorId)
              || (await workCoordinator.FetchEventsByIdsAsync([predecessorId], cancellationToken).ConfigureAwait(false)).Count == 0)) {
        var holdFor = _collectivePredecessorHolds.HoldFor(eventId, wait);
        if (holdFor > TimeSpan.Zero) {
          LogCollectiveHeldForPredecessor(_logger, streamId, eventId, predecessorId);
          return (i, holdFor);
        }
        LogCollectivePredecessorTimedOut(_logger, streamId, eventId, predecessorId, _options.CollectivePredecessorWaitSeconds);
        _compositeMetrics?.CollectivesPredecessorTimedOut.Add(1);
      }
      seenInRun.Add(eventId);
    }
    return (-1, TimeSpan.Zero);
  }

  /// <summary>
  /// Re-offers a sink stream's held rows when its predecessor wait runs out (#1003), so a collective whose predecessor
  /// never arrives applies then rather than when its lease lapses. One wake per stream: a later hold replaces it.
  /// </summary>
  private void _wakeAfterPredecessorHold(Guid streamId, Guid[] waitingWorkIds, TimeSpan holdFor) {
    var wake = new CollectiveHoldWake(streamId, waitingWorkIds, _reofferHeldSinkRows);
    // Created disarmed and armed once it is in the map, so it cannot fire before it can be found and disposed.
    wake.Timer = _timeProvider.CreateTimer(
      static state => ((CollectiveHoldWake)state!).Fire(), wake, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    _collectiveHoldWakes.AddOrUpdate(streamId, wake, (_, replaced) => {
      replaced.Timer.Dispose();
      return wake;
    });
    wake.Timer.Change(holdFor, Timeout.InfiniteTimeSpan);
  }

  /// <summary>Puts a held stream's rows back on the perspective channel; the run they start takes the held rows over.</summary>
  private void _reofferHeldSinkRows(CollectiveHoldWake wake) {
    _collectiveHoldWakes.TryRemove(new KeyValuePair<Guid, CollectiveHoldWake>(wake.StreamId, wake));
    wake.Timer.Dispose();
    foreach (var workId in wake.WorkIds) {
      // Offered through the release hand-off: if the run that held the row has not released it yet, the row would be
      // deduped against its own reservation, so the release offers it instead (#1003).
      _reofferOnRelease[workId] = new PerspectiveWork {
        WorkId = workId,
        StreamId = wake.StreamId,
        PerspectiveName = CollectiveRouting.SINK_PERSPECTIVE_NAME,
      };
      _reofferIfDeferred(workId);
    }
  }

  /// <summary>
  /// Offers a held row waiting in <see cref="_reofferOnRelease"/> once nothing reserves it: called by its wake, and by
  /// every batch release, so whichever comes last offers it. TryRemove makes that exactly once.
  /// </summary>
  private void _reofferIfDeferred(Guid workId) {
    if (!_claimWindowWorkIds.ContainsKey(workId) && _reofferOnRelease.TryRemove(workId, out var work)) {
      _perspectiveChannelWriter.TryWrite(work);
    }
  }

  /// <summary>A pending predecessor wake: the stream, the rows it re-offers and the timer that fires it.</summary>
  private sealed class CollectiveHoldWake(Guid streamId, Guid[] workIds, Action<CollectiveHoldWake> onFire) {
    public Guid StreamId { get; } = streamId;
    public Guid[] WorkIds { get; } = workIds;
    public ITimer Timer { get; set; } = null!;
    public void Fire() => onFire(this);
  }

  /// <summary>
  /// The work rows to complete when a run stops after applying only the first <paramref name="appliedCount"/> of its
  /// collectives: every row the run completes except those of the collectives it did not apply. Without the queue the
  /// rows are not tied to collectives, so none is completed; the cursor alone records the progress.
  /// </summary>
  private static Guid[] _workIdsOfApplied(
      Guid[] completedWorkIds, Dictionary<Guid, Guid>? workIdByEventId,
      List<MessageEnvelope<IEvent>> collectiveEnvelopes, int appliedCount) {
    if (workIdByEventId is null) {
      return [];
    }
    var notApplied = new HashSet<Guid>();
    for (var i = appliedCount; i < collectiveEnvelopes.Count; i++) {
      notApplied.Add(workIdByEventId[collectiveEnvelopes[i].MessageId.Value]);
    }
    return [.. completedWorkIds.Where(id => !notApplied.Contains(id))];
  }

  /// <summary>
  /// Completes the collectives a sink run applied (#1003): a collective is complete as soon as every one of its batches
  /// has committed, whether or not the run goes on to apply the ones behind it. Reports the cursor at the last applied
  /// collective (unless a failure report already carries it), completes their work rows by event_work_id, and runs
  /// them through the post-apply lifecycle.
  /// </summary>
  private async Task _completeAppliedCollectivesAsync(
      AsyncServiceScope scope, IWorkCoordinator workCoordinator, Guid streamId,
      AppliedCollectives run, Guid[] workIds, bool reportCursor, CancellationToken cancellationToken) {
    var (applied, changes) = run;
    if (applied.Count == 0) {
      return;
    }
    if (reportCursor) {
      var completion = new PerspectiveCursorCompletion {
        StreamId = streamId,
        PerspectiveName = CollectiveRouting.SINK_PERSPECTIVE_NAME,
        LastEventId = applied[^1].MessageId.Value,
        Status = PerspectiveProcessingStatus.Completed,
        EventsProcessed = applied.Count,
        RowChanged = true,  // a collective apply reaching here has written its rows
        ProcessedEventIds = [.. applied.Select(e => e.MessageId.Value)],
      };
      await _reportCompletionAndSignalSyncAsync(
        completion, applied, workCoordinator, streamId,
        CollectiveRouting.SINK_PERSPECTIVE_NAME, cancellationToken).ConfigureAwait(false);
    }

    // Delete the sink's own __collective__ work rows by event_work_id. The cursor completion above only
    // advances the cursor + marks processed_at by event_id — it does NOT delete the wh_perspective_events
    // rows. Standard perspectives get the DELETE via _bufferCompletionsAndUpdateCache; the sink must do the
    // same here or claim_orphaned re-leases the row forever and re-dispatches the whole-cohort UPDATE — a
    // production death spiral (re-dispatch loop → ~95% table bloat → lock convoy).
    _completeCollectiveSinkWorkRows(workIds);

    // #2637: a fanned-out event's apply is the targeted perspectives' too, so a sync wait on one of them is answered here.
    _signalFanOutPerspectivesApplied(applied);

    // The apply is now durably complete. A collective event has no per-stream runner, so it never reaches
    // the normal PostAllPerspectives gate — but the apply finishing IS its "all perspectives complete"
    // moment. Run each applied event through the PostAllPerspectives + PostLifecycle lifecycle so
    // PostAllPerspectives receptors (e.g. a completion-notification emitter) fire and any [NotificationTag]
    // on the collective event is processed. Without this, a UI waiting on a completion tag never learns the
    // set-based apply finished (the "Template Activating" toast hang). Only applied collectives get here, so we
    // never signal completion for an apply that did not happen.
    // #2620: a fan-out's lifecycle belongs to its own stream's perspectives (or to the receive path when none reads it
    // here); only a collective's apply is its "all perspectives complete" moment.
    await _fireCollectivePostApplyLifecycleAsync(
      scope, streamId, [.. applied.Where(e => e.Payload is not FanOutCollectiveEvent)], changes, cancellationToken)
      .ConfigureAwait(false);
  }

  /// <summary>
  /// Renews the sink rows' leases after each committed batch of a collective apply. A tenant-wide collective apply can
  /// span many batches and outlive the sink work item's lease; renewing on every reported batch keeps the lease
  /// tracking the apply's true duration, so the (idempotent) work is not re-offered mid-apply.
  /// </summary>
  private async ValueTask _renewSinkLeasesAsync(Guid[] sinkWorkIds, CancellationToken ct) {
    foreach (var workId in sinkWorkIds) {
      await _leaseRenewalChannel.EnqueueAsync(WorkCategory.PerspectiveEvent, workId, ct).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// The collectives this sink run applies and the work rows it completes when they do, or null when the run has to
  /// wait its turn. #963: the stream's queue, in commit order, when the engine provides one. Collectives sharing an
  /// ordering key share this stream, and the queue is what keeps them in line; without it the stream is read after
  /// its cursor. #1524: an engine that provides the head of the queue is asked for the head and for the rows it
  /// names, never for the whole queue, which on a busy key costs the queue's length on every run.
  /// </summary>
  private async Task<CollectiveSinkBatch?> _loadCollectiveSinkBatchAsync(
      IWorkCoordinator workCoordinator, IEventStore eventStore, IEventTypeProvider typeProvider, Guid streamId,
      Guid[] sinkWorkIds, Guid? lastProcessedEventId, CancellationToken cancellationToken) {
    var head = await _readCollectiveQueueHeadAsync(workCoordinator, streamId, sinkWorkIds, cancellationToken).ConfigureAwait(false);
    if (head is not null) {
      return await _takeCollectiveQueueHeadAsync(
        new CollectiveQueueView(head, (workIds, eventIds) => workCoordinator.FetchCollectiveSinkQueueMembersAsync(streamId, workIds, eventIds, cancellationToken)),
        sinkWorkIds, workCoordinator, eventStore, typeProvider, streamId, cancellationToken).ConfigureAwait(false);
    }
    var queue = await workCoordinator.FetchCollectiveSinkQueueAsync(streamId, cancellationToken).ConfigureAwait(false);
    if (queue is not null) {
      return await _takeCollectiveQueueHeadAsync(
        new CollectiveQueueView(queue, (workIds, eventIds) => Task.FromResult<IReadOnlyList<CollectiveSinkQueueEntry>>(
          [.. queue.Where(e => workIds.Contains(e.EventWorkId) || eventIds.Contains(e.EventId))])),
        sinkWorkIds, workCoordinator, eventStore, typeProvider, streamId, cancellationToken).ConfigureAwait(false);
    }
    var events = await eventStore.GetEventsBetweenPolymorphicAsync(
      streamId, lastProcessedEventId, Guid.Empty, typeProvider.GetEventTypes(), cancellationToken)
      .ConfigureAwait(false);
    return new CollectiveSinkBatch([.. events.Select(e => _asSinkEvent(e, streamId)).OfType<MessageEnvelope<IEvent>>()], sinkWorkIds);
  }

  /// <summary>
  /// The head of the stream's queue for this run (#1524), or null when the engine does not provide one. The walk goes
  /// past the rows this run holds and stops at the first it does not; when that row is one this worker already applied
  /// (its completion not yet written), it is behind the run rather than ahead of it, so the walk goes past it too.
  /// </summary>
  private async Task<IReadOnlyList<CollectiveSinkQueueEntry>?> _readCollectiveQueueHeadAsync(
      IWorkCoordinator workCoordinator, Guid streamId, Guid[] sinkWorkIds, CancellationToken cancellationToken) {
    var through = new HashSet<Guid>(sinkWorkIds);
    while (true) {
      var head = await workCoordinator.FetchCollectiveSinkQueueHeadAsync(streamId, through, cancellationToken).ConfigureAwait(false);
      if (head is null || head.Count == 0) {
        return head;
      }
      var last = head[^1].EventWorkId;
      if (through.Contains(last) || !_processedEventCache.Contains(last)) {
        return head;
      }
      through.Add(last);
    }
  }

  /// <summary>
  /// The collectives this run applies from its stream's queue (#963), in queue order, and the work rows it completes
  /// when they apply. <c>view.Queue</c> is the stream's unprocessed collectives in commit order, or at least the
  /// head of them (#1524); this run takes the leading rows it holds and stops at the first it does not, because a
  /// collective ahead of it (leased elsewhere, or backing off after a failure) has to apply first. Returns null when
  /// the head of the queue is not this run's, so nothing applies and nothing is completed: the held rows are offered
  /// again once the one ahead has applied. Whether a row anywhere in the queue is still queued is asked of
  /// <c>view.MembersOf</c>, by work id or by event.
  /// </summary>
  /// <remarks>
  /// A leased row the queue no longer holds was already applied and completed; it is completed again, with no apply,
  /// so a stale lease cannot loop. A queued row whose event the store no longer returns is completed with the rest
  /// rather than blocking the queue forever. The events are read by id, never after the cursor, so a collective
  /// committed after one with a greater id is still applied, and in its place.
  /// </remarks>
  private async Task<CollectiveSinkBatch?> _takeCollectiveQueueHeadAsync(
      CollectiveQueueView view,
      Guid[] sinkWorkIds, IWorkCoordinator workCoordinator, IEventStore eventStore, IEventTypeProvider typeProvider,
      Guid streamId, CancellationToken cancellationToken) {
    var (queue, membersOf) = view;
    var held = new HashSet<Guid>(sinkWorkIds);
    // A row this worker already applied is still in the queue until its completion flushes; it is behind us, not
    // ahead, so it neither blocks the queue nor applies again.
    var pending = queue.Where(e => !_processedEventCache.Contains(e.EventWorkId)).ToList();
    var head = new List<CollectiveSinkQueueEntry>();
    foreach (var entry in pending) {
      if (!held.Contains(entry.EventWorkId)) {
        break;
      }
      head.Add(entry);
    }

    var heldQueued = (await membersOf(sinkWorkIds, []).ConfigureAwait(false))
      .Select(e => e.EventWorkId).Where(id => !_processedEventCache.Contains(id)).ToHashSet();
    // Held rows behind one this run does not hold wait for the run that holds it, which is usually this pod's next.
    _settleHeldBackSinkRows(streamId, sinkWorkIds,
      [.. sinkWorkIds.Where(id => heldQueued.Contains(id) && !head.Exists(e => e.EventWorkId == id))]);
    if (head.Count == 0 && heldQueued.Count > 0) {
      LogCollectiveSinkWaitingItsTurn(_logger, streamId, pending[0].EventId);
      return null;
    }

    // Rows this run holds that the queue does not were applied already; completing them is harmless and stops a loop.
    var completed = head.Select(e => e.EventWorkId).Concat(sinkWorkIds.Where(id => !heldQueued.Contains(id))).ToArray();
    if (head.Count == 0) {
      return new CollectiveSinkBatch([], completed);
    }

    var raw = await workCoordinator.FetchEventsByIdsAsync([.. head.Select(e => e.EventId)], cancellationToken).ConfigureAwait(false);
    var byId = _sinkEventsById(_deserializeDrainRows(eventStore, raw, typeProvider.GetEventTypes(), []), streamId);
    var envelopes = new List<MessageEnvelope<IEvent>>(head.Count);
    var workIdByEventId = new Dictionary<Guid, Guid>(head.Count);
    foreach (var entry in head) {
      if (byId.TryGetValue(entry.EventId, out var envelope)) {
        envelopes.Add(envelope);
        workIdByEventId[entry.EventId] = entry.EventWorkId;
      }
    }

    // #1003: a collective waits for a predecessor still queued on this stream, wherever it is in the queue.
    var predecessors = envelopes
      .Select(e => ((ICollectiveEvent)e.Payload).PredecessorId)
      .OfType<Guid>().ToHashSet();
    var queuedEventIds = pending.Select(e => e.EventId).ToHashSet();
    if (predecessors.Count > 0) {
      queuedEventIds.UnionWith((await membersOf([], predecessors).ConfigureAwait(false))
        .Where(e => !_processedEventCache.Contains(e.EventWorkId)).Select(e => e.EventId));
    }
    return new CollectiveSinkBatch(envelopes, completed, workIdByEventId, queuedEventIds);
  }

  /// <summary>
  /// The queued events the sink applies, by id, in their sink form (<see cref="_asSinkEvent"/>). A queued row for an event
  /// this build neither applies as a collective nor fans out (#2619: a fan-out a newer release declares, met by an
  /// instance that overrode its stand-down, or one since removed) is completed with the rest, as before, but never
  /// silently: it is counted and named.
  /// </summary>
  private Dictionary<Guid, MessageEnvelope<IEvent>> _sinkEventsById(List<MessageEnvelope<IEvent>> events, Guid streamId) {
    var byId = new Dictionary<Guid, MessageEnvelope<IEvent>>();
    List<MessageEnvelope<IEvent>>? notHere = null;
    foreach (var envelope in events) {
      if (_asSinkEvent(envelope, streamId) is { } sinkEvent) {
        byId.TryAdd(sinkEvent.MessageId.Value, sinkEvent);
      } else if (!_fanOutEventTypes.Contains(envelope.Payload.GetType())) {
        (notHere ??= []).Add(envelope);
      }
    }
    if (notHere is not null) {
      _reportSinkEventsNotAppliedHere(streamId, notHere);
    }
    return byId;
  }

  /// <summary>
  /// Counts and names the queued sink events this build does not apply (#2619), once per event type per run, on
  /// <c>whizbang.collectives.unhandled</c>.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#fan-out-events</docs>
  private void _reportSinkEventsNotAppliedHere(Guid streamId, List<MessageEnvelope<IEvent>> notHere) {
    _compositeMetrics?.CollectivesUnhandled.Add(notHere.Count);
    foreach (var byType in notHere.GroupBy(e => TypeNameFormatter.Format(e.Payload.GetType()), StringComparer.Ordinal)) {
      LogSinkEventsNotAppliedHere(_logger, _instanceProvider.ServiceName, byType.Key, byType.Count(), streamId);
    }
  }

  [LoggerMessage(EventId = 96, Level = LogLevel.Debug,
    Message = "Perspective {PerspectiveName} on stream {StreamId} is being rebuilt, which holds its cursor; its events are left "
            + "for the next lease, read again once the rebuild releases the stream or its hold lapses")]
  static partial void LogPairHeldByRebuild(ILogger logger, string perspectiveName, Guid streamId);

  [LoggerMessage(EventId = 98, Level = LogLevel.Information,
    Message = "Perspective {PerspectiveName} on stream {StreamId}: the write was fenced, since the partition's ownership moved on "
            + "after its work was claimed; nothing was written and the current owner applies the work")]
  static partial void LogDrainPairFenced(ILogger logger, string perspectiveName, Guid streamId);

  [LoggerMessage(EventId = 97, Level = LogLevel.Debug,
    Message = "Perspective {PerspectiveName} on stream {StreamId} wrote nothing: its cursor moved on since it was read (a rewind "
            + "or a rebuild was asked for meanwhile). Its events are left for the next lease, which reads the cursor again")]
  static partial void LogPairLeftForMovedCursor(ILogger logger, string perspectiveName, Guid streamId);

  [LoggerMessage(EventId = 95, Level = LogLevel.Warning,
    Message = "Service {ServiceName} neither applies {EventType} as a collective nor fans it out: completed {Count} queued "
            + "__collective__ row(s) on stream {StreamId} without applying them. An instance of an older release that "
            + "overrode its stand-down, or a fan-out removed since the rows were queued, leaves rows like these")]
  static partial void LogSinkEventsNotAppliedHere(ILogger logger, string serviceName, string eventType, int count, Guid streamId);

  /// <summary>
  /// A sink stream's queue as one run sees it (#1524): its rows in apply order (the whole queue, or at least its head),
  /// and the lookup that says which named rows, by work id or by event, are still queued anywhere in it.
  /// </summary>
  private readonly record struct CollectiveQueueView(
      IReadOnlyList<CollectiveSinkQueueEntry> Queue,
      Func<IReadOnlyCollection<Guid>, IReadOnlyCollection<Guid>, Task<IReadOnlyList<CollectiveSinkQueueEntry>>> MembersOf);

  /// <summary>The collectives a sink run applied, in order, and what each one's specs changed (#1045).</summary>
  private readonly record struct AppliedCollectives(
      List<MessageEnvelope<IEvent>> Envelopes,
      IReadOnlyDictionary<Guid, MessageChanges> Changes);

  /// <summary>
  /// The collectives a sink run applies, in order, and the work rows it completes when they do. From the queue (#963)
  /// it also maps each collective to its row, so a run that stops part-way completes only the rows of what it applied
  /// (#1003), and names every collective still queued on the stream, so a collective whose predecessor is queued but
  /// not in this run waits for it.
  /// </summary>
  private sealed record CollectiveSinkBatch(
      List<MessageEnvelope<IEvent>> Envelopes,
      Guid[] WorkIds,
      Dictionary<Guid, Guid>? WorkIdByEventId = null,
      HashSet<Guid>? QueuedEventIds = null);

  /// <summary>
  /// Runs each successfully-applied collective event through the terminal (PostAllPerspectives +
  /// PostLifecycle) lifecycle stages via <see cref="IReceptorInvoker"/>, so completion receptors and
  /// <c>[NotificationTag]</c> hooks fire now that the set-based apply is durably done. No-ops when no
  /// <see cref="IReceptorInvoker"/> is registered. Per-event failures are isolated + logged — the apply
  /// already committed and its work rows are completed, so a throwing post-apply receptor must neither crash
  /// the sink nor undo the completion.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A post-apply completion receptor failure must not crash the sink or undo the committed apply (L35: logged with context).")]
  private async Task _fireCollectivePostApplyLifecycleAsync(
      AsyncServiceScope scope,
      Guid streamId,
      List<MessageEnvelope<IEvent>> collectiveEnvelopes,
      IReadOnlyDictionary<Guid, MessageChanges> changes,
      CancellationToken cancellationToken) {
    var receptorInvoker = scope.ServiceProvider.GetService<IReceptorInvoker>();
    if (receptorInvoker is null) {
      return;
    }
    foreach (var envelope in collectiveEnvelopes) {
      try {
        await _establishSecurityContextAsync(envelope, scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
        var context = new LifecycleExecutionContext {
          CurrentStage = LifecycleStage.PostAllPerspectivesDetached,
          EventId = envelope.MessageId.Value,
          StreamId = streamId,
          MessageSource = MessageSource.Local,
          AttemptNumber = 1,
          IsNewEvent = true,
          Changes = changes.GetValueOrDefault(envelope.MessageId.Value),
        };
        await receptorInvoker.InvokeAsync(envelope, LifecycleStage.PostAllPerspectivesDetached,
          context, cancellationToken).ConfigureAwait(false);
        await receptorInvoker.InvokeAsync(envelope, LifecycleStage.PostAllPerspectivesInline,
          context with { CurrentStage = LifecycleStage.PostAllPerspectivesInline }, cancellationToken).ConfigureAwait(false);
        await receptorInvoker.InvokeAsync(envelope, LifecycleStage.PostLifecycleDetached,
          context with { CurrentStage = LifecycleStage.PostLifecycleDetached }, cancellationToken).ConfigureAwait(false);
        await receptorInvoker.InvokeAsync(envelope, LifecycleStage.PostLifecycleInline,
          context with { CurrentStage = LifecycleStage.PostLifecycleInline }, cancellationToken).ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        // The apply committed and the receptor is not run again, so this is a lifecycle failure, not a failed apply
        // attempt (#1976): it keeps the lifecycle line's Error.
        LogErrorInvokingLifecycleReceptors(_logger, ex, CollectiveRouting.SINK_PERSPECTIVE_NAME, streamId);
        _metrics?.Errors.Add(1);
      }
    }
  }

  /// <summary>
  /// The run's sink rows plus the rows an earlier run on this stream held back (#963) whose lease is still this pod's.
  /// Called under the stream's affinity gate, so no other sink run on the stream is between this and the settle.
  /// </summary>
  private Guid[] _takeHeldBackSinkRows(Guid streamId, Guid[] sinkWorkIds) {
    if (!_collectiveSinkHeldBack.TryGetValue(streamId, out var heldBack)) {
      return sinkWorkIds;
    }
    var now = _timeProvider.GetUtcNow();
    lock (heldBack) {
      return [.. sinkWorkIds.Concat(heldBack.Where(kv => kv.Value > now).Select(kv => kv.Key)).Distinct()];
    }
  }

  /// <summary>
  /// Records which of this run's sink rows are still waiting behind a collective the run did not hold (#963), for the
  /// next sink run on the stream; every other row of the run applied or was completed and is forgotten. A row keeps the
  /// deadline it was first held back with, the one a lease handle would get then, so it is taken over only while no
  /// other instance can have claimed it. Expired rows of every stream are dropped here, which bounds the map by the
  /// streams that have a row waiting right now.
  /// </summary>
  private static Guid[] _expired(Dictionary<Guid, DateTimeOffset> rows, DateTimeOffset now) =>
    [.. rows.Where(kv => kv.Value <= now).Select(kv => kv.Key)];

  private void _settleHeldBackSinkRows(Guid streamId, Guid[] runWorkIds, Guid[] stillWaiting) {
    var now = _timeProvider.GetUtcNow();
    if (stillWaiting.Length == 0) {
      if (_collectiveSinkHeldBack.TryGetValue(streamId, out var existing)) {
        lock (existing) {
          foreach (var workId in runWorkIds.Concat(_expired(existing, now))) {
            existing.Remove(workId);
          }
          if (existing.Count == 0) {
            _collectiveSinkHeldBack.TryRemove(new KeyValuePair<Guid, Dictionary<Guid, DateTimeOffset>>(streamId, existing));
          }
        }
      }
      return;
    }
    foreach (var (key, rows) in _collectiveSinkHeldBack) {
      lock (rows) {
        if (key != streamId && rows.Values.All(deadline => deadline <= now)) {
          _collectiveSinkHeldBack.TryRemove(new KeyValuePair<Guid, Dictionary<Guid, DateTimeOffset>>(key, rows));
        }
      }
    }
    var deadline = now + TimeSpan.FromSeconds(Math.Max(1, _leaseRenewalOptions.LeaseSeconds - _leaseHandleOptions.LeaseGraceSeconds));
    var held = _collectiveSinkHeldBack.GetOrAdd(streamId, static _ => []);
    lock (held) {
      foreach (var workId in runWorkIds.Except(stillWaiting).Concat(_expired(held, now))) {
        held.Remove(workId);
      }
      foreach (var workId in stillWaiting) {
        held.TryAdd(workId, deadline);
      }
    }
  }

  /// <summary>
  /// Enqueues the collective sink's own <c>__collective__</c> <c>wh_perspective_events</c> work rows for
  /// deletion by <c>event_work_id</c> — the same <c>complete_perspective_events</c> DELETE path every
  /// standard perspective uses (see <see cref="_bufferCompletionsAndUpdateCache"/>). Marks them in the
  /// dedup cache so a re-lease inside the flush window is short-circuited. Called on both the successful-
  /// dispatch path and the no-collective-event path of <see cref="_processCollectiveSinkAsync"/>.
  /// </summary>
  private void _completeCollectiveSinkWorkRows(Guid[] sinkWorkIds) {
    if (sinkWorkIds.Length == 0) {
      return;
    }
    var completedWorkIds = new List<Guid>(sinkWorkIds.Length);
    foreach (var workId in sinkWorkIds) {
      if (workId == Guid.Empty) {
        continue;
      }
      _pendingEventCompletions.Enqueue(new PerspectiveEventCompletion {
        EventWorkId = workId,
        StatusFlags = (int)PerspectiveProcessingStatus.Completed
      });
      completedWorkIds.Add(workId);
    }
    // In-flight (no TTL until the DB acks the DELETE) so claim_orphaned can't re-lease in the flush window.
    _processedEventCache.AddRange(completedWorkIds);
  }

  /// <summary>
  /// Loads upcoming events from the event store and extracts trace context from the first event's hops.
  /// This links perspective spans to the original request that created the events.
  /// </summary>
  private async Task<(List<MessageEnvelope<IEvent>>? UpcomingEvents, ActivityContext ParentContext)>
    _loadUpcomingEventsAndExtractTraceContextAsync(
      IEventStore? eventStore,
      Guid streamId,
      Guid? lastProcessedEventId,
      Activity? batchActivity,
      ActivityContext effectiveParent,
      CancellationToken cancellationToken) {

    List<MessageEnvelope<IEvent>>? upcomingEvents = null;
    var perspectiveParentContext = batchActivity is null ? effectiveParent : default;

    if (eventStore is not null && _eventTypeProvider.IsAvailable) {
      var eventTypes = _eventTypeProvider.GetEventTypes();
      if (eventTypes.Count > 0) {
        var eventLoadSw = System.Diagnostics.Stopwatch.StartNew();
        upcomingEvents = await eventStore.GetEventsBetweenPolymorphicAsync(
          streamId,
          lastProcessedEventId,
          Guid.Empty, // Read all events after lastProcessedEventId
          eventTypes,
          cancellationToken
        );
        _metrics?.EventLoadDuration.Record(eventLoadSw.Elapsed.TotalMilliseconds);
        _metrics?.BatchEventCount.Record(upcomingEvents.Count);

        perspectiveParentContext = _traceContextOf(upcomingEvents, batchActivity, effectiveParent);
      }
    }

    return (upcomingEvents, perspectiveParentContext);
  }

  /// <summary>
  /// The trace context a perspective span is parented under: the first event's current hop, when it carries one (this
  /// links perspective spans to the request that created the events), else the batch's parent.
  /// </summary>
  private static ActivityContext _traceContextOf(
      List<MessageEnvelope<IEvent>> upcomingEvents, Activity? batchActivity, ActivityContext effectiveParent) {
    var parent = batchActivity is null ? effectiveParent : default;
    var traceParent = upcomingEvents.Count == 0
      ? null
      : upcomingEvents[0].Hops
          .Where(h => h.Type == HopType.Current)
          .Select(h => h.TraceParent)
          .LastOrDefault(tp => tp is not null);
    return traceParent is not null && ActivityContext.TryParse(traceParent, null, out var extractedContext)
      ? extractedContext
      : parent;
  }

  /// <summary>
  /// Sets diagnostic tags on the perspective activity span.
  /// </summary>
  private static void _tagPerspectiveActivity(
      Activity? perspectiveActivity,
      string perspectiveName,
      Guid streamId,
      List<MessageEnvelope<IEvent>>? upcomingEvents,
      ActivityContext perspectiveParentContext) {

    perspectiveActivity?.SetTag("whizbang.perspective.name", perspectiveName);
    perspectiveActivity?.SetTag("whizbang.stream.id", streamId.ToString());

    // DIAGNOSTIC: Help debug orphaned perspective spans
    perspectiveActivity?.SetTag("whizbang.perspective.events_loaded", upcomingEvents?.Count ?? 0);
    perspectiveActivity?.SetTag("whizbang.perspective.has_parent_context", perspectiveParentContext != default);
    if (upcomingEvents is { Count: > 0 }) {
      var firstEventTraceParent = upcomingEvents[0].Hops
        .Where(h => h.Type == HopType.Current)
        .Select(h => h.TraceParent)
        .LastOrDefault();
      perspectiveActivity?.SetTag("whizbang.perspective.first_event_traceparent", firstEventTraceParent ?? "(none)");
    }
  }

  /// <summary>
  /// Phase 3.1: Invokes PrePerspective lifecycle stages via coordinator (exactly-once per event)
  /// or falls back to direct invocation when coordinator is not registered.
  /// </summary>
  private async Task _invokePrePerspectiveLifecycleAsync(
      List<MessageEnvelope<IEvent>>? upcomingEvents,
      bool enableLifecycleSpans,
      ILifecycleCoordinator? lifecycleCoordinator,
      IReceptorInvoker? receptorInvoker,
      PerspectiveStreamContext streamCtx,
      IPerspectiveRunner runner,
      CancellationToken cancellationToken) {

    using (enableLifecycleSpans ? WhizbangActivitySource.Tracing.StartActivity("Lifecycle PrePerspective", ActivityKind.Internal) : null) {
      if (upcomingEvents is { Count: > 0 }) {
        try {
          foreach (var envelope in upcomingEvents) {
            await _establishSecurityContextAsync(envelope, streamCtx.ScopedProvider, cancellationToken);

            if (lifecycleCoordinator is not null) {
              // Coordinator path: BeginTracking + AdvanceToAsync (stage guard = exactly-once)
              var tracking = lifecycleCoordinator.BeginTracking(
                LifecycleTrackingPath.Perspective, envelope.MessageId.Value, envelope, LifecycleStage.PrePerspectiveDetached,
                MessageSource.Local, streamCtx.StreamId, runner.PerspectiveType);

              // Stage guard ensures these fire once per event, not once per perspective group
              await tracking.AdvanceToAsync(LifecycleStage.PrePerspectiveDetached, streamCtx.ScopedProvider, cancellationToken);
              await tracking.AdvanceToAsync(LifecycleStage.PrePerspectiveInline, streamCtx.ScopedProvider, cancellationToken);
            } else if (receptorInvoker is not null) {
              // Fallback: direct invocation when coordinator not registered
              var context = new LifecycleExecutionContext {
                CurrentStage = LifecycleStage.PrePerspectiveDetached,
                StreamId = streamCtx.StreamId,
                LastProcessedEventId = streamCtx.LastProcessedEventId,
                MessageSource = MessageSource.Local,
                AttemptNumber = 1
              };
              // Detached: fire-and-forget with own DI scope
              _fireDetachedStage(envelope, LifecycleStage.PrePerspectiveDetached, context);
              // Inline: blocks pipeline
              await receptorInvoker.InvokeAsync(envelope, LifecycleStage.PrePerspectiveInline,
                context with { CurrentStage = LifecycleStage.PrePerspectiveInline }, cancellationToken);
            }
          }
        } catch (Exception ex) {
          LogErrorInvokingLifecycleReceptors(_logger, ex, streamCtx.PerspectiveName, streamCtx.StreamId);
          throw;
        }
      }
    }
  }

  /// <summary>
  /// Executes the perspective runner via the rewind path or normal path,
  /// including snapshot bootstrap when needed.
  /// Returns the result and the processing mode used.
  /// When the rewind path cannot acquire a lock, RewindLockSkipped=true is returned.
  /// </summary>
  private async Task<(PerspectiveCursorCompletion Result, ProcessingMode? Mode, bool RewindLockSkipped)>
    _executePerspectiveRunnerAsync(
      IGrouping<(Guid StreamId, string PerspectiveName), PerspectiveWork> group,
      IPerspectiveRunner runner,
      PerspectiveCursorInfo? checkpoint,
      PerspectiveStreamContext streamCtx,
      bool enablePerspectiveSpans,
      CancellationToken cancellationToken) {

    // Check if cursor has RewindRequired flag (set by Phase 4.6B when out-of-order events detected)
    var cursorStatus = checkpoint?.Status ?? PerspectiveProcessingStatus.None;
    var needsRewind = cursorStatus.HasFlag(PerspectiveProcessingStatus.RewindRequired);
    var rewindTriggerEventId = checkpoint?.RewindTriggerEventId;

    if (needsRewind && checkpoint is not null && rewindTriggerEventId.HasValue) {
      var eventsBehind = group.Count();
      LogRewindRequired(_logger, streamCtx.PerspectiveName, streamCtx.StreamId,
        checkpoint.LastEventId, rewindTriggerEventId.Value, eventsBehind);
      _metrics?.RewindEventsBehind.Record(eventsBehind,
        new KeyValuePair<string, object?>(METRIC_TAG_PERSPECTIVE_NAME, streamCtx.PerspectiveName));

      var (result, lockSkipped) = await _executeRewindPathAsync(
        runner, streamCtx, rewindTriggerEventId.Value, eventsBehind, enablePerspectiveSpans, cancellationToken);
      if (result.DroppedStragglers.Length == 0) {
        return (result, ProcessingMode.Replay, lockSkipped);
      }
      // #1862: an ephemeral runner with no snapshot floor skipped the rewind and dropped the late event. The work
      // item's rows are completed below whatever happens, and the events after the cursor it carries still need
      // applying, so they take the normal path instead of being skipped with the rewind.
      _recordStragglersDropped(streamCtx.PerspectiveName, result.DroppedStragglers.Length);
    }

    // Bootstrap snapshot if needed (existing stream with events but no snapshots)
    await _bootstrapSnapshotIfNeededAsync(runner, streamCtx.StreamId, streamCtx.PerspectiveName, streamCtx.LastProcessedEventId, cancellationToken);

    // Normal path
    var normalResult = await _executeNormalPathAsync(
      runner, streamCtx.StreamId, streamCtx.PerspectiveName, streamCtx.LastProcessedEventId,
      enablePerspectiveSpans, cancellationToken);
    return (normalResult, null, false);
  }

  /// <summary>
  /// Rewind path: acquire stream lock, restore from snapshot and replay events.
  /// A rewind that throws is logged as an attempt and rethrown, so the group's failure handler fails its rows (#1983).
  /// </summary>
  /// <docs>operations/workers/perspective-worker#rewind-failures</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathChannelTests.RewindFailure.cs:Rewind_ThatThrows_FailsItsRowsForRetry_InsteadOfCompletingThemAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathChannelTests.RewindFailure.cs:Rewind_ThatThrows_LogsTheAttemptAtWarningWithItsExceptionAsync</tests>
  private async Task<(PerspectiveCursorCompletion Result, bool LockSkipped)> _executeRewindPathAsync(
      IPerspectiveRunner runner,
      PerspectiveStreamContext streamCtx,
      Guid rewindTriggerEventId,
      int eventsBehind,
      bool enablePerspectiveSpans,
      CancellationToken cancellationToken) {
    var (streamId, perspectiveName) = (streamCtx.StreamId, streamCtx.PerspectiveName);

    PerspectiveCursorCompletion result;
    var lockAcquired = false;
    try {
      if (_streamLocker.IsConfigured) {
        lockAcquired = await _streamLocker.TryAcquireLockAsync(
          streamId, perspectiveName, _instanceProvider.InstanceId, "rewind", cancellationToken);
        if (!lockAcquired) {
          LogFailedToAcquireRewindLock(_logger, perspectiveName, streamId);
          return (new PerspectiveCursorCompletion {
            StreamId = streamId,
            PerspectiveName = perspectiveName,
            LastEventId = Guid.Empty,
            Status = PerspectiveProcessingStatus.None,
            RowChanged = false,  // the lock was not acquired, so no rewind ran
          }, LockSkipped: true);
        }
      }

      // Start keepalive if lock was acquired
      using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      var keepaliveTask = lockAcquired
        ? StartLockKeepaliveAsync(streamId, perspectiveName, keepaliveCts.Token)
        : Task.CompletedTask;

      try {
        result = await _rewindAndCountAsync(
          runner,
          new RewindRequest(streamId, perspectiveName, rewindTriggerEventId, TriggerCommitSequence: null, eventsBehind,
            streamCtx.ScopedProvider.GetService<IEventStore>()),
          enablePerspectiveSpans, cancellationToken);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        // #1983: the group's failure handler fails the work rows, so they are retried with backoff and dead-lettered
        // at MaxPerspectiveEventAttempts, as the drain path does for a rewind that throws. Returning an empty
        // completion here used to complete the rows with nothing applied and leave the cursor flagged, so every later
        // batch on the stream retried the rewind, without a bound, and discarded its rows too. The rewind itself is
        // counted as failed by the helper; this line is the attempt.
        LogRewindFailed(_logger, ex, perspectiveName, streamId, rewindTriggerEventId);
        throw;
      } finally {
        // Stop keepalive, whichever way the rewind ended.
        await keepaliveCts.CancelAsync();
        try { await keepaliveTask; } catch (OperationCanceledException) { /* expected */ }
      }
    } finally {
      if (lockAcquired) {
        await _streamLocker.ReleaseLockAsync(streamId, perspectiveName, _instanceProvider.InstanceId, cancellationToken);
      }
    }

    return (result, LockSkipped: false);
  }

  /// <summary>
  /// Which rewind: the stream and perspective, the event that triggered it, that event's commit sequence
  /// where the caller resolved one, and how far behind the cursor was where the caller knows.
  /// </summary>
  /// <remarks>
  /// One parameter rather than five because they describe one thing and always travel together, and
  /// because a call site that passes five positional values of which three are ids is a call site where
  /// two of them can be swapped without the compiler noticing.
  /// </remarks>
  private readonly record struct RewindRequest(
      Guid StreamId,
      string PerspectiveName,
      Guid TriggerEventId,
      long? TriggerCommitSequence,
      int? EventsBehind,
      IEventStore? EventStore) {
    /// <summary>
    /// The queued rows hold no event the perspective applies, so a replay remembered to have found nothing answers this one
    /// too (#3464). A request with an event it applies in hand is always run.
    /// </summary>
    public bool RowsHoldNothingItApplies { get; init; }
  }

  /// <summary>
  /// Invokes a rewind and records it. Every rewind the worker performs goes through here, whichever
  /// path decided to rewind, so the rewind telemetry describes rewinds rather than one route to them.
  /// </summary>
  /// <remarks>
  /// <para>
  /// There were two call sites and only one recorded anything, so <c>whizbang.perspective.rewinds</c>
  /// read zero while rewinds completed, and <c>rewind.duration</c> was absent rather than zero, because
  /// an unrecorded histogram is never exported at all (#1362). Lifecycle events still appeared, since
  /// the generated runner publishes those and both paths reach it, so the two signals disagreed and the
  /// telemetry was the one that was wrong. A counter that moves for some of the thing it names is worse
  /// than no counter, because it reads as a confident zero.
  /// </para>
  /// <para>
  /// Failures are counted here and re-thrown. What to do about a failed rewind belongs to the caller:
  /// the work-item path parks the item, the live apply path lets the lease handle it.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#metrics</docs>
  private async Task<PerspectiveCursorCompletion> _rewindAndCountAsync(
      IPerspectiveRunner runner,
      RewindRequest request,
      bool enablePerspectiveSpans,
      CancellationToken cancellationToken) {
    var (streamId, perspectiveName, rewindTriggerEventId, rewindTriggerCommitSequence, eventsBehind, eventStore) = request;

    // #2366: the same trigger on a stream with no event stored since the last rewind replays the same input to the same
    // state. Settled with the last rewind's completion, never run again.
    var streamVersion = eventStore is null ? -1 : await eventStore.GetLastSequenceAsync(streamId, cancellationToken).ConfigureAwait(false);
    if (_rememberedRewind(request, streamVersion) is { } repeat) {
      _metrics?.RewindRepeats.Add(1, new KeyValuePair<string, object?>(METRIC_TAG_PERSPECTIVE_NAME, perspectiveName));
      if (repeat.Repeats == _rewindOptions.RepeatWarningThreshold) {
        LogRewindRepeating(_logger, perspectiveName, streamId, rewindTriggerEventId, repeat.Repeats);
      }
      return repeat.Completion with { RowChanged = false, EventsProcessed = 0 };
    }

    using var activity = enablePerspectiveSpans
      ? WhizbangActivitySource.Tracing.StartActivity("Perspective RewindAndRunAsync", ActivityKind.Internal)
      : null;
    activity?.SetTag("whizbang.perspective.name", perspectiveName);
    activity?.SetTag("whizbang.stream.id", streamId.ToString());
    activity?.SetTag("whizbang.perspective.rewind_trigger_event_id", rewindTriggerEventId.ToString());

    // Counted before the replay runs, so a rewind that never returns is still visible as attempted.
    // Everything after this point either completes it or fails it, and the gauge is released in
    // either case, so triggered = completed + failed + in flight holds for an operator reading them.
    _metrics?.RewindsTriggered.Add(1,
      new KeyValuePair<string, object?>(METRIC_TAG_PERSPECTIVE_NAME, perspectiveName));
    _metrics?.RewindStarted();

    var runnerSw = System.Diagnostics.Stopwatch.StartNew();
    PerspectiveCursorCompletion result;
    try {
      result = await runner.RewindAndRunAsync(
        streamId, perspectiveName, rewindTriggerEventId, rewindTriggerCommitSequence, cancellationToken);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      _metrics?.RewindsFailed.Add(1,
        new KeyValuePair<string, object?>(METRIC_TAG_PERSPECTIVE_NAME, perspectiveName));
      activity?.SetTag("whizbang.perspective.rewind.error", ex.Message);
      activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
      throw;
    } finally {
      // Leaves flight whether it completed, threw or was cancelled. A gauge released only on the
      // success path reports phantom rewinds running forever.
      _metrics?.RewindFinished();
    }

    if (streamVersion >= 0 && _readTheStreamToItsEnd(result)) {
      _rewindRepeats.Remember(streamId, perspectiveName, rewindTriggerEventId, streamVersion, result);
    }
    // #2366: every event at or below the replay's frontier is applied. Held here for both paths that rewind (the drain's
    // and the claimed one), and stored on the cursor by the completion, so a copy queued again is not rewound for.
    if (result.Status == PerspectiveProcessingStatus.Completed && result.ReplayedThroughCommitSequence is long replayedThrough) {
      _cursorCache.RecordReplayedThrough(streamId, perspectiveName, replayedThrough);
    }

    var rewindDurationMs = runnerSw.Elapsed.TotalMilliseconds;
    _metrics?.RunnerDuration.Record(rewindDurationMs);

    // Rewind-specific meters
    var hasSnapshot = _snapshotStore.IsConfigured;
    _metrics?.Rewinds.Add(1,
      new KeyValuePair<string, object?>(METRIC_TAG_PERSPECTIVE_NAME, perspectiveName),
      new KeyValuePair<string, object?>("has_snapshot", hasSnapshot));
    _metrics?.RewindDuration.Record(rewindDurationMs,
      new KeyValuePair<string, object?>(METRIC_TAG_PERSPECTIVE_NAME, perspectiveName));
    _metrics?.RewindEventsReplayed.Record(result.EventsProcessed,
      new KeyValuePair<string, object?>(METRIC_TAG_PERSPECTIVE_NAME, perspectiveName));

    // Span enrichment
    activity?.SetTag("whizbang.perspective.status", result.Status.ToString());
    activity?.SetTag("whizbang.perspective.last_event_id", result.LastEventId.ToString());
    if (eventsBehind.HasValue) {
      // Only the work-item path knows how far behind the cursor was; the live path rewinds on an
      // inversion inside the batch it is already holding, where the question does not arise.
      activity?.SetTag("whizbang.perspective.rewind.events_behind", eventsBehind.Value);
    }
    activity?.SetTag("whizbang.perspective.rewind.events_replayed", result.EventsProcessed);
    activity?.SetTag("whizbang.perspective.rewind.has_snapshot", hasSnapshot);
    activity?.SetTag("whizbang.perspective.rewind.replay_source", hasSnapshot ? "snapshot" : "full");

    // Completion log — hasSnapshot indicates store availability, not actual usage.
    // The runner logs the actual snapshot decision (restore from snapshot vs full replay).
    LogRewindCompleted(_logger, perspectiveName, streamId, result.EventsProcessed,
      (long)rewindDurationMs, hasSnapshot ? "snapshot store available" : "no snapshot store");
    // The signal the read-model barrier waits on for a cursor the startup scan found flagged (#2214).
    _startupRewinds?.MarkRewound(streamId, perspectiveName, result.Status);

    return result;
  }

  /// <summary>
  /// The remembered rewind that answers <paramref name="request"/> without running it (#2366), or null when it must run.
  /// One that found nothing to apply answers only a request whose rows hold nothing the perspective applies (#3464).
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.EmptyReplay.cs:DrainMode_APairWithAnEventItApplies_IsRewound_WhateverAnEmptyReplayOfTheStreamFoundBeforeAsync</tests>
  private RewindRepeatGuard.Outcome? _rememberedRewind(RewindRequest request, long streamVersion) =>
    streamVersion >= 0
      && _rewindRepeats.Repeat(request.StreamId, request.PerspectiveName, request.TriggerEventId, streamVersion) is { } repeat
      && (request.RowsHoldNothingItApplies || !repeat.Completion.NothingToReplay)
        ? repeat
        : null;

  /// <summary>Whether a rewind replayed the stream, applying what it read or finding nothing to apply (#3464).</summary>
  private static bool _readTheStreamToItsEnd(PerspectiveCursorCompletion result) =>
    result.Status == PerspectiveProcessingStatus.Completed || result.NothingToReplay;

  /// <summary>
  /// Bootstrap snapshot for an existing stream that has events but no snapshots yet.
  /// Skips if already bootstrapped this session.
  /// </summary>
  private async Task _bootstrapSnapshotIfNeededAsync(
      IPerspectiveRunner runner,
      Guid streamId,
      string perspectiveName,
      Guid? lastProcessedEventId,
      CancellationToken cancellationToken) {

    if (!_snapshotStore.IsConfigured || !lastProcessedEventId.HasValue
        || _bootstrappedThisSession.ContainsKey((streamId, perspectiveName))) {
      return;
    }

    var lockAcquired = false;
    try {
      var hasSnapshots = await _snapshotStore.HasAnySnapshotAsync(streamId, perspectiveName, cancellationToken);
      if (!hasSnapshots) {
        if (_streamLocker.IsConfigured) {
          lockAcquired = await _streamLocker.TryAcquireLockAsync(
            streamId, perspectiveName, _instanceProvider.InstanceId, "bootstrap", cancellationToken);
        }
        // Bootstrap even without lock (graceful degradation)
        await runner.BootstrapSnapshotAsync(streamId, perspectiveName, lastProcessedEventId.Value, cancellationToken);
      }
      _bootstrappedThisSession.TryAdd((streamId, perspectiveName), 0);
    } finally {
      if (lockAcquired) {
        await _streamLocker.ReleaseLockAsync(streamId, perspectiveName, _instanceProvider.InstanceId, cancellationToken);
      }
    }
  }

  /// <summary>
  /// Normal path: run the perspective runner for the given stream/perspective.
  /// </summary>
  private async Task<PerspectiveCursorCompletion> _executeNormalPathAsync(
      IPerspectiveRunner runner,
      Guid streamId,
      string perspectiveName,
      Guid? lastProcessedEventId,
      bool enablePerspectiveSpans,
      CancellationToken cancellationToken) {

    using var activity = enablePerspectiveSpans
      ? WhizbangActivitySource.Tracing.StartActivity("Perspective RunAsync", ActivityKind.Internal)
      : null;
    activity?.SetTag("whizbang.perspective.name", perspectiveName);
    activity?.SetTag("whizbang.stream.id", streamId.ToString());
    activity?.SetTag("whizbang.perspective.last_processed_event_id", lastProcessedEventId?.ToString() ?? "null");

    var runnerSw = System.Diagnostics.Stopwatch.StartNew();
    var result = await runner.RunAsync(
      streamId, perspectiveName, lastProcessedEventId, cancellationToken);
    _metrics?.RunnerDuration.Record(runnerSw.Elapsed.TotalMilliseconds);

    activity?.SetTag("whizbang.perspective.status", result.Status.ToString());
    activity?.SetTag("whizbang.perspective.last_event_id", result.LastEventId.ToString());

    return result;
  }

  /// <summary>
  /// Phase 3a: Loads processed events with diagnostic logging.
  /// Only loads when receptor invoker and event store are available and processing completed.
  /// </summary>
  private async Task<List<MessageEnvelope<IEvent>>> _loadAndLogProcessedEventsAsync(
      ClaimedGroup group, PerspectiveCursorCompletion result, CancellationToken cancellationToken) {
    var (receptorInvoker, eventStore, streamId, perspectiveName) = (group.ReceptorInvoker, group.EventStore, group.StreamId, group.PerspectiveName);
    var lastProcessedEventId = group.Checkpoint?.LastEventId;
    var prefetched = group.Prefetched;

    var shouldLoadEvents = receptorInvoker is not null && eventStore is not null && result.Status == PerspectiveProcessingStatus.Completed;
    if (_logger.IsEnabled(LogLevel.Debug)) {
      var hasInvoker = receptorInvoker is not null;
      var hasStore = eventStore is not null;
      var statusStr = result.Status.ToString();
      var lastProcessed = lastProcessedEventId.GetValueOrDefault();
      var current = result.LastEventId;
      LogDiagnosticLoadingEvents(_logger, perspectiveName, streamId, shouldLoadEvents, hasInvoker, hasStore, statusStr, lastProcessed, current);
    }

    // A claimed set-based batch read the pair's events already (#2246): the processed ones are those up to the
    // completion's last event, as the range read below returns them.
    List<MessageEnvelope<IEvent>> processedEvents = [];
    if (shouldLoadEvents && prefetched is { } batchRead) {
      // #2551: the prefix of the stream, in stream order, through the completion's last event; never an id range.
      var through = batchRead.Upcoming.FindIndex(e => e.MessageId.Value == result.LastEventId);
      processedEvents = batchRead.Upcoming.GetRange(0, through + 1);
    } else if (shouldLoadEvents) {
      processedEvents = await _loadProcessedEventsAsync(eventStore!, streamId, perspectiveName, lastProcessedEventId, result.LastEventId, cancellationToken);
    }

    if (_logger.IsEnabled(LogLevel.Debug)) {
      var eventsCount = processedEvents.Count;
      LogDiagnosticLoadedEvents(_logger, eventsCount, perspectiveName, streamId);
    }

    return processedEvents;
  }

  /// <summary>
  /// Phase 3c: Reports completion via strategy and signals sync trackers.
  /// </summary>
  private async Task _reportCompletionAndSignalSyncAsync(
      PerspectiveCursorCompletion result,
      List<MessageEnvelope<IEvent>> processedEvents,
      IWorkCoordinator workCoordinator,
      Guid streamId,
      string perspectiveName,
      CancellationToken cancellationToken) {

    // NOTE: PostPerspectiveDetached is fired from the generated perspective runner, not here.
    // The runner fires it after flushing data but before returning the completion.
    // This ensures it fires before checkpoint commits, as designed.

    // Phase 3c: Report completion via strategy (saves checkpoint to database)
    LogReportingCompletion(_logger, perspectiveName, streamId, result.LastEventId);
    await _completionStrategy.ReportCompletionAsync(result, workCoordinator, cancellationToken);
    LogCompletionReported(_logger);

    // Phase 3c.0: Mark processed events in singleton tracker for cross-scope sync
    // This signals any WaitForPerspectiveEventsAsync callers that this perspective has processed these events
    // Note: Uses MarkProcessedByPerspective to only remove THIS perspective's entry, not all perspectives
    if (processedEvents.Count > 0) {
      var processedEventIds = processedEvents.ConvertAll(e => e.MessageId.Value);
#pragma warning disable CA1848
      if (_logger.IsEnabled(LogLevel.Debug)) {
        _logger.LogDebug("[SYNC_DEBUG] PerspectiveWorker MarkProcessedByPerspective: Perspective={Perspective}, StreamId={StreamId}, EventCount={Count}, EventIds=[{Ids}]",
          perspectiveName, streamId, processedEventIds.Count, string.Join(", ", processedEventIds));
      }
#pragma warning restore CA1848
      // Marked applied before the processed release (#959; see the drain-mode site). Only a committed apply
      // reaches here with events: they are loaded for a Completed result alone, and the collective sink, which
      // marks under its own name, reports only an apply that committed.
      _syncEventTracker.MarkApplied((IEnumerable<Guid>)processedEventIds, perspectiveName);
      _syncEventTracker.MarkProcessedByPerspective((IEnumerable<Guid>)processedEventIds, perspectiveName);
    } else if (_logger.IsEnabled(LogLevel.Debug)) {
#pragma warning disable CA1848
      _logger.LogDebug("[SYNC_DEBUG] PerspectiveWorker MarkProcessed SKIPPED: ProcessedCount={Count}",
        processedEvents.Count);
#pragma warning restore CA1848
    }

    // Belt-and-suspenders sweep — see drain-mode site for full rationale. The
    // per-event MarkProcessedByPerspective above is gated on processedEvents.Count
    // (which is zero whenever shouldLoadEvents above evaluated false — no receptor
    // invoker / no event store / non-Completed status), leaving waiters on tracked
    // events stuck until their 30s timeout. The stream-level sweep here ensures
    // every completion that reaches this seam wakes those waiters.
    _syncEventTracker.MarkPerspectiveStreamProcessed(perspectiveName, streamId);

    // Phase 3c.1: Signal checkpoint updated for perspective sync
    // This notifies any waiting sync awaiters that the perspective has processed up to this event
    if (result.PerspectiveType is not null) {
      _syncSignaler.SignalCheckpointUpdated(result.PerspectiveType, streamId, result.LastEventId);
    }
  }

  /// <summary>
  /// Groups the flag + optional per-batch metadata that the PostPerspective lifecycle invocation
  /// needs alongside the main processed-events/receptor-invoker pair.
  /// </summary>
  private readonly record struct PostPerspectiveLifecycleOptions(
    bool EnableLifecycleSpans,
    ProcessingMode? ProcessingMode,
    IReadOnlyDictionary<Guid, bool>? IsNewByEventId = null);

  private static bool _isNewEvent(IReadOnlyDictionary<Guid, bool>? isNewByEventId, Guid eventId) =>
    isNewByEventId is null
    || !isNewByEventId.TryGetValue(eventId, out var isNew)
    || isNew;

  /// <summary>
  /// Phase 3d: Invokes PostPerspective lifecycle receptors and processes tags.
  /// PostPerspective fires PER PERSPECTIVE via direct invoker (not coordinator).
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathReplayTests.cs:Worker_RewindWithReplayReader_AlreadyProcessedEventInProcessedSet_SuppressesTagsAndMarksNotNewAsync</tests>
  private async Task _invokePostPerspectiveLifecycleAsync(
      List<MessageEnvelope<IEvent>> processedEvents,
      IReceptorInvoker? receptorInvoker,
      PerspectiveStreamContext streamCtx,
      PerspectiveCursorCompletion result,
      PostPerspectiveLifecycleOptions options,
      CancellationToken cancellationToken) {

    LogCheckingPostPerspectiveInline(_logger, processedEvents.Count, receptorInvoker is not null);

    using (options.EnableLifecycleSpans ? WhizbangActivitySource.Tracing.StartActivity("Lifecycle PostPerspective", ActivityKind.Internal) : null) {
      if (processedEvents.Count > 0 && receptorInvoker is not null) {
        LogInvokingPostPerspectiveInline(_logger, processedEvents.Count, streamCtx.PerspectiveName, streamCtx.StreamId);

        var replayOpts = new LifecycleReplayOptions(options.ProcessingMode, options.IsNewByEventId);
        await _invokeLifecycleReceptorsForEventsAsync(
          processedEvents, streamCtx, result.PerspectiveType, result.LastEventId,
          LifecycleStage.PostPerspectiveInline, replayOpts, cancellationToken);
        LogPostPerspectiveInlineCompleted(_logger);

        await _processPostPerspectiveTagsAsync(processedEvents, streamCtx, options, cancellationToken).ConfigureAwait(false);
      } else {
        if (processedEvents.Count == 0) {
          LogSkippingPostPerspectiveInlineNoEvents(_logger);
        }
        if (receptorInvoker is null) {
          LogSkippingPostPerspectiveInlineNoInvoker(_logger);
        }
      }
    }
  }

  /// <summary>
  /// Returns <see langword="true"/> when tag processing at <see cref="LifecycleStage.PostPerspectiveInline"/>
  /// should be skipped because the event was already processed prior to a replay or rebuild (#3129).
  /// </summary>
  /// <docs>fundamentals/messages/message-tags#when-tag-processing-is-skipped</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathReplayTests.cs:ShouldSkipPostPerspectiveTags_RespectsProcessingModeAndIsNewAsync</tests>
  internal static bool ShouldSkipPostPerspectiveTags(
      ProcessingMode? processingMode,
      IReadOnlyDictionary<Guid, bool>? isNewByEventId,
      Guid eventId) =>
    processingMode is ProcessingMode.Replay or ProcessingMode.Rebuild
    && !_isNewEvent(isNewByEventId, eventId);

  private static async Task _processPostPerspectiveTagsAsync(
      List<MessageEnvelope<IEvent>> processedEvents,
      PerspectiveStreamContext streamCtx,
      PostPerspectiveLifecycleOptions options,
      CancellationToken cancellationToken) {
    // Process tags at PostPerspectiveInline (per-perspective, with scope context).
    // Already-processed events re-traversed during Replay or Rebuild must not re-fire tag hooks (#3129).
    var tagProcessor = streamCtx.ScopedProvider.GetService<IMessageTagProcessor>();
    if (tagProcessor is null) {
      return;
    }

    foreach (var envelope in processedEvents) {
      if (ShouldSkipPostPerspectiveTags(options.ProcessingMode, options.IsNewByEventId, envelope.MessageId.Value)) {
        continue;
      }
      var eventPayload = envelope.Payload;
      var eventType = eventPayload.GetType();
      var extractedScope = EnvelopeContextExtractor.ExtractScope(envelope.Hops);
      await tagProcessor.ProcessTagsAsync(
        eventPayload, eventType, LifecycleStage.PostPerspectiveInline,
        extractedScope, cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Buffers perspective event completions for next batch, updates dedup cache,
  /// and signals perspective completion for WhenAll tracking.
  /// </summary>
  private void _bufferCompletionsAndUpdateCache(
      IGrouping<(Guid StreamId, string PerspectiveName), PerspectiveWork> group,
      List<MessageEnvelope<IEvent>> processedEvents,
      ILifecycleCoordinator? lifecycleCoordinator,
      string perspectiveName) {

    // Buffer perspective event completions for next batch (triggers wh_perspective_events deletion)
    var completedWorkIds = new List<Guid>(group.Count());
    // S3267: Multi-statement loop body — LINQ would reduce readability
#pragma warning disable S3267
    foreach (var workItem in group) {
      // Guid.Empty is the "no work id" sentinel: it names no row to complete, and recording it in the
      // dedup cache would make the filter drop every later empty-id item as already processed.
      if (workItem.WorkId == Guid.Empty) {
        continue;
      }
      _pendingEventCompletions.Enqueue(new PerspectiveEventCompletion {
        EventWorkId = workItem.WorkId,
        StatusFlags = (int)PerspectiveProcessingStatus.Completed
      });
      completedWorkIds.Add(workItem.WorkId);
    }
#pragma warning restore S3267

    // Mark processed WorkIds as in-flight in dedup cache (no TTL until DB acks)
    _processedEventCache.AddRange(completedWorkIds);

    // Signal this perspective completed for WhenAll tracking
    // PostLifecycle fires only after ALL perspectives signal complete for each event
    if (lifecycleCoordinator is not null) {
      foreach (var envelope in processedEvents) {
        lifecycleCoordinator.SignalPerspectiveComplete(envelope.MessageId.Value, perspectiveName);
      }
    }
  }

  /// <summary>
  /// Phase 5: Fires PostLifecycle once per unique event after ALL perspectives complete (WhenAll).
  /// The coordinator guarantees exactly-once PostLifecycle via stage guards + perspective WhenAll.
  /// Falls back to direct invocation when coordinator is not registered.
  /// </summary>
  /// <remarks>
  /// Internal rather than private so the empty-batch answer can be asserted: the only call site
  /// checks the batch first, and the guard is what keeps a batch that processed nothing from
  /// registering a when-all gate no perspective will ever complete.
  /// </remarks>
  internal async Task FirePostLifecycleDetachedAsync(
      ConcurrentDictionary<Guid, (MessageEnvelope<IEvent> Envelope, Guid StreamId)> batchProcessedEvents,
      ILifecycleCoordinator? lifecycleCoordinator,
      IReceptorInvoker? receptorInvoker,
      List<IGrouping<(Guid StreamId, string PerspectiveName), PerspectiveWork>> groupedWork,
      IServiceProvider scopedProvider,
      CancellationToken cancellationToken,
      IReadOnlyDictionary<Guid, bool>? batchIsNewByEventId = null) {

    if (batchProcessedEvents.IsEmpty) {
      return;
    }

    if (lifecycleCoordinator is not null) {
      await _firePostLifecycleWithCoordinatorAsync(
        batchProcessedEvents, lifecycleCoordinator, groupedWork, scopedProvider, batchIsNewByEventId, cancellationToken);
    } else if (receptorInvoker is not null) {
      await _firePostLifecycleFallbackAsync(
        batchProcessedEvents, receptorInvoker, scopedProvider, DetachedWork.Track, batchIsNewByEventId, cancellationToken);
    }
  }

  /// <summary>
  /// Fires PostLifecycle via coordinator with WhenAll gate and stage guards.
  /// Registers expected perspective completions, replays signals, and advances lifecycle stages.
  /// </summary>
  private async Task _firePostLifecycleWithCoordinatorAsync(
      ConcurrentDictionary<Guid, (MessageEnvelope<IEvent> Envelope, Guid StreamId)> batchProcessedEvents,
      ILifecycleCoordinator lifecycleCoordinator,
      List<IGrouping<(Guid StreamId, string PerspectiveName), PerspectiveWork>> groupedWork,
      IServiceProvider scopedProvider,
      IReadOnlyDictionary<Guid, bool>? batchIsNewByEventId,
      CancellationToken cancellationToken) {

    // Register expected perspectives for each event using the FULL registry map.
    // This ensures WhenAll expectations include ALL perspectives that handle the event type,
    // not just the ones claimed in this batch. ExpectPerspectiveCompletions is idempotent (TryAdd).
    if (_perspectivesPerEventType is not null) {
      // S3267: Loop has side effects (logging/state mutation) — LINQ not appropriate
#pragma warning disable S3267
      foreach (var (eventId, (envelope, _)) in batchProcessedEvents) {
        var eventType = envelope.Payload.GetType();
        // Shared formatter — same "FullName, Assembly" key the registry is built with (see the
        // drain-mode twin at _buildDrainModeTypeNameCache). Hand-building it risked drift.
        var eventTypeKey = TypeNameFormatter.Format(eventType);
        if (_perspectivesPerEventType.TryGetValue(eventTypeKey, out var expected)) {
          // Only a tracked event can fire: an ended one (a cooled row re-signaling it) would get an expectation
          // nothing completes and nothing sweeps (#1797).
          if (lifecycleCoordinator.GetTracking(LifecycleTrackingPath.Perspective, eventId) is not null) {
            lifecycleCoordinator.ExpectPerspectiveCompletions(eventId, expected);
          }
        } else {
          LogEventTypeNotInPerspectiveRegistry(_logger, eventTypeKey);
        }
      }
#pragma warning restore S3267
    }

    // Replay signals — perspectives already completed during the group loop, but
    // expectations may have been registered just above. Replaying ensures WhenAll resolves.
    foreach (var groupKey in groupedWork.Select(g => g.Key)) {
      var gPerspectiveName = groupKey.PerspectiveName;
      foreach (var (eventId, _) in batchProcessedEvents.Where(e => e.Value.StreamId == groupKey.StreamId)) {
        lifecycleCoordinator.SignalPerspectiveComplete(eventId, gPerspectiveName);
      }
    }

    try {
      foreach (var (eventId, (envelope, _)) in batchProcessedEvents) {
        await _fireTerminalStagesAndEndAsync(
          eventId, envelope, lifecycleCoordinator, scopedProvider, _isNewEvent(batchIsNewByEventId, eventId), cancellationToken);
      }
    } catch (OperationCanceledException) {
      // Canceled mid-batch: every event whose gate is open ends here too. Nothing in memory finishes its stages
      // now; the missing durable completion marker replays them at the next startup (#1797).
      foreach (var eventId in batchProcessedEvents.Keys.Where(id => _isReadyToFire(id, lifecycleCoordinator))) {
        lifecycleCoordinator.AbandonTracking(LifecycleTrackingPath.Perspective, eventId);
      }
      throw;
    }
  }

  // #2769: the trackings whose terminal stages a batch has claimed (see _fireTerminalStagesAndEndAsync). Keyed weakly
  // by the tracking itself, so a claim ends with its tracking and nothing has to remove it.
  private readonly ConditionalWeakTable<ILifecycleTracking, object> _terminalStageOwners = [];
  private static readonly object _terminalStageClaim = new();

  /// <summary>
  /// The events a batch can fire: tracked, with every expected perspective reported. An untracked event has no
  /// lifecycle left in this process (a cooled row re-signaling an event whose tracking already ended).
  /// </summary>
  private static bool _isReadyToFire(Guid eventId, ILifecycleCoordinator lifecycleCoordinator) =>
    lifecycleCoordinator.GetTracking(LifecycleTrackingPath.Perspective, eventId) is not null && lifecycleCoordinator.AreAllPerspectivesComplete(eventId);

  /// <summary>
  /// Fires one event's PostAllPerspectives and PostLifecycle stages once its WhenAll gate is open, then ends its
  /// tracking. The end is the exit this path owns: the worker began the tracking, so it ends it once the
  /// lifecycle is done, when a terminal-stage receptor fails (the failure is isolated and not retried in memory)
  /// and when the stages are canceled. An event still waiting on a perspective keeps its entry for a later
  /// batch (#1797).
  /// </summary>
  /// <docs>fundamentals/lifecycle/lifecycle-coordinator#live-tracking</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDrainModeLifecycleTests.TrackingEnds.cs:DrainMode_EveryProjectedEventsTracking_EndsOnceItsLifecycleCompletesAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDrainModeLifecycleTests.TrackingEnds.cs:DrainMode_AnEventWaitingOnAPerspectiveThatHasNotReported_StaysTrackedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDrainModeLifecycleTests.TrackingEnds.cs:DrainMode_APostAllPerspectivesReceptorThatThrows_StillEndsItsEventsTrackingAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDrainModeLifecycleTests.TrackingEnds.cs:FirePostLifecycle_CanceledMidBatch_EndsEveryReadyEventsTrackingAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDrainModeLifecycleTests.TrackingEnds.cs:FirePostLifecycle_AnEventWhoseTrackingEnded_IsNeitherRegisteredNorFiredAgainAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDrainModeLifecycleTests.TrackingEnds.cs:FirePostLifecycle_TwoBatchesWithTheSameReadyEvent_OnlyOneRunsItsTerminalStagesAsync</tests>
  private async Task _fireTerminalStagesAndEndAsync(
      Guid eventId,
      MessageEnvelope<IEvent> envelope,
      ILifecycleCoordinator lifecycleCoordinator,
      IServiceProvider scopedProvider,
      bool isNewEvent,
      CancellationToken cancellationToken) {
    // WhenAll gate: PostAllPerspectives fires only when all perspectives signaled complete. Not complete yet: the
    // entry stays for a later batch, and its stage guard keeps PostAllPerspectivesDetached to exactly once. The
    // tracking (created during PrePerspective via BeginTracking) is read once: re-reading it after an await could find
    // it ended by another batch (#2769).
    var tracking = lifecycleCoordinator.GetTracking(LifecycleTrackingPath.Perspective, eventId);
    if (tracking is null || !lifecycleCoordinator.AreAllPerspectivesComplete(eventId)) {
      return;
    }

    // #2769: drain consumers run batches concurrently, and two can carry the same event, each having projected a
    // different perspective of it. The stage guard keeps each stage to one firing, but not the stages in order: a
    // second batch would run PostLifecycle while the first is still inside PostAllPerspectivesInline, and end the
    // tracking under it. The first batch to claim this tracking owns its terminal stages and its end; the claim lives
    // as long as the tracking, so a batch still holding the event after the owner ended it cannot claim it again.
    if (!_terminalStageOwners.TryAdd(tracking, _terminalStageClaim)) {
      return;
    }

    if (tracking is LifecycleTrackingState trackingState) {
      trackingState.IsNewEvent = isNewEvent;
      if (!isNewEvent) {
        trackingState.ProcessingMode = ProcessingMode.Replay;
      }
    }

    try {
      await _establishSecurityContextAsync(envelope, scopedProvider, cancellationToken);
      // PostAllPerspectives: fires once per event after ALL perspectives complete (new stage)
      await tracking.AdvanceToAsync(LifecycleStage.PostAllPerspectivesDetached, scopedProvider, cancellationToken);
      await tracking.AdvanceToAsync(LifecycleStage.PostAllPerspectivesInline, scopedProvider, cancellationToken);
      coordinatorMetrics?.PostAllPerspectivesFired.Add(1);

      // PostLifecycle: fires once per event as the final lifecycle stage
      await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleDetached, scopedProvider, cancellationToken);
      await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleInline, scopedProvider, cancellationToken);
      coordinatorMetrics?.PostLifecycleFired.Add(1);

      // Record durable lifecycle completion marker for crash recovery
      await _recordLifecycleCompletionAsync(eventId, scopedProvider, cancellationToken);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      // Isolate per-event errors: one failing receptor must not prevent other events
      // from firing PostLifecycle. Without this, a single throwing receptor kills the
      // entire batch loop and all subsequent events never get PostLifecycle.
      LogPostLifecycleError(_logger, ex, eventId);
      coordinatorMetrics?.PostLifecycleErrors.Add(1);
    } finally {
      lifecycleCoordinator.AbandonTracking(LifecycleTrackingPath.Perspective, eventId);
    }
  }

  /// <summary>
  /// Fallback: direct invocation of PostLifecycle when coordinator is not registered (no WhenAll guarantee).
  /// </summary>
  private static async Task _firePostLifecycleFallbackAsync(
      ConcurrentDictionary<Guid, (MessageEnvelope<IEvent> Envelope, Guid StreamId)> batchProcessedEvents,
      IReceptorInvoker receptorInvoker,
      IServiceProvider scopedProvider,
      Action<Task> trackDetachedTask,
      IReadOnlyDictionary<Guid, bool>? batchIsNewByEventId,
      CancellationToken cancellationToken) {

    foreach (var (eventId, (envelope, streamId)) in batchProcessedEvents) {
      var isNew = batchIsNewByEventId is null
        || !batchIsNewByEventId.TryGetValue(eventId, out var flag)
        || flag;
      var context = new LifecycleExecutionContext {
        CurrentStage = LifecycleStage.PostLifecycleDetached,
        StreamId = streamId,
        PerspectiveType = null,
        MessageSource = MessageSource.Local,
        AttemptNumber = 1,
        // When the batch tracked this event as already-processed, signal Replay mode so
        // the receptor filter suppresses non-idempotent receptors at the WhenAll gate.
        ProcessingMode = isNew ? null : Messaging.ProcessingMode.Replay,
        IsNewEvent = isNew
      };

      await _establishSecurityContextAsync(envelope, scopedProvider, cancellationToken);
      // Detached: fire-and-forget with own DI scope
      var scopeFactory = scopedProvider.GetRequiredService<IServiceScopeFactory>();
      var detachedTask = FireDetachedStageStaticAsync(scopeFactory, envelope, LifecycleStage.PostLifecycleDetached, context);
      trackDetachedTask(detachedTask);
      // Inline: blocks pipeline
      await receptorInvoker.InvokeAsync(envelope, LifecycleStage.PostLifecycleInline,
        context with { CurrentStage = LifecycleStage.PostLifecycleInline }, cancellationToken);
    }
  }

  /// <summary>
  /// Fires a Detached lifecycle stage as fire-and-forget with its own DI scope.
  /// </summary>
  /// <remarks>
  /// The stage outlives the batch that starts it, so it never runs on the batch's token; only the host stopping ends
  /// it, and the task is started without a token so a stage the stop ends is still logged (#2661).
  /// </remarks>
  private void _fireDetachedStage(
      MessageEnvelope<IEvent> envelope, LifecycleStage stage,
      LifecycleExecutionContext context) {
    var task = Task.Run(async () => {
      var ct = CancellationToken.None;
      try {
        await using var scope = _scopeFactory.CreateAsyncScope();
        ct = DetachedStageCancellation.HostStopping(scope.ServiceProvider);
        await _establishSecurityContextAsync(envelope, scope.ServiceProvider, ct);
        var invoker = scope.ServiceProvider.GetService<IReceptorInvoker>();
        if (invoker is null) {
          return;
        }
        var ctx = context with { CurrentStage = stage };
        await invoker.InvokeAsync(envelope, stage, ctx, ct);
      } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        LogDetachedStageStopped(_logger, stage, envelope.MessageId.Value);
      } catch (Exception ex) {
        LogDetachedStageError(_logger, ex, stage, envelope.MessageId.Value);
      }
    }, CancellationToken.None);
    DetachedWork.Track(task);
  }

  /// <summary>
  /// Waits for all in-flight detached tasks to complete.
  /// Used for graceful shutdown and testing.
  /// </summary>
  internal async ValueTask DrainDetachedAsync() {
    await DetachedWork.DrainAsync(CancellationToken.None).ConfigureAwait(false);
  }

  /// <summary>
  /// Fires a detached lifecycle stage on its own scope, with no ambient cancellation.
  /// </summary>
  /// <remarks>
  /// Internal rather than private so the last-resort error path can be asserted. Everything this
  /// runs normally reports its own failures through receptor telemetry; what is left is a throw
  /// BEFORE telemetry — a scope that cannot be created, a security context that will not
  /// establish — and the log written here from a fresh scope is then the only trace that the stage
  /// ran at all, on a task nobody awaits.
  /// </remarks>
  internal static Task FireDetachedStageStaticAsync(
      IServiceScopeFactory scopeFactory, MessageEnvelope<IEvent> envelope,
      LifecycleStage stage, LifecycleExecutionContext context) {
    return Task.Run(async () => {
      var ct = CancellationToken.None;
      try {
        await using var scope = scopeFactory.CreateAsyncScope();
        ct = DetachedStageCancellation.HostStopping(scope.ServiceProvider);
        await _establishSecurityContextAsync(envelope, scope.ServiceProvider, ct);
        var invoker = scope.ServiceProvider.GetService<IReceptorInvoker>();
        if (invoker is null) {
          return;
        }
        var ctx = context with { CurrentStage = stage };
        await invoker.InvokeAsync(envelope, stage, ctx, ct);
      } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        // The host's stop ran out the detached stages' grace period with this one still running (#2683)
        using var logScope = scopeFactory.CreateScope();
        ILogger stopLogger = logScope.ServiceProvider.GetLoggerOrNullLogger<PerspectiveWorker>();
        LogDetachedStageStopped(stopLogger, stage, envelope.MessageId.Value);
      } catch (OperationCanceledException ex) {
        // Its token was not canceled, so this cancellation is the receptor's own: the stage did not finish (#2661)
        using var logScope = scopeFactory.CreateScope();
        LogDetachedStageCanceled(logScope.ServiceProvider.GetLoggerOrNullLogger<PerspectiveWorker>(), ex, stage, envelope.MessageId.Value);
      } catch (Exception ex) {
        // Errors normally surface via receptor telemetry, but a throw BEFORE telemetry (DI scope /
        // security-context failure) would fail the detached stage invisibly. Resolve a logger from a
        // fresh scope (the work scope is already disposed here) and record it via the source-generated
        // LoggerMessage so a failed detached stage is always diagnosable.
        using var logScope = scopeFactory.CreateScope();
        ILogger detachedLogger = logScope.ServiceProvider.GetLoggerOrNullLogger<PerspectiveWorker>();
        LogDetachedStageError(detachedLogger, ex, stage, envelope.MessageId.Value);
      }
    });
  }

  [LoggerMessage(Level = LogLevel.Error, Message = "Detached lifecycle stage {Stage} failed for message {MessageId}")]
  private static partial void LogDetachedStageError(ILogger logger, Exception ex, LifecycleStage stage, Guid? messageId);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Detached lifecycle stage {Stage} for message {MessageId} was canceled by its receptor before it finished")]
  private static partial void LogDetachedStageCanceled(ILogger logger, Exception ex, LifecycleStage stage, Guid messageId);

  [LoggerMessage(Level = LogLevel.Information, Message = "Detached lifecycle stage {Stage} for message {MessageId} did not finish: the host is stopping")]
  private static partial void LogDetachedStageStopped(ILogger logger, LifecycleStage stage, Guid messageId);

  /// <summary>
  /// Logs a summary of perspective processing activity for the batch.
  /// </summary>
  private void _logBatchSummary(
      PerspectiveCursorCompletion[] completionsToSend,
      PerspectiveCursorFailure[] failuresToSend,
      WorkBatch workBatch) {

    int totalActivity = completionsToSend.Length + failuresToSend.Length + workBatch.PerspectiveWork.Count;
    if (totalActivity > 0) {
      LogPerspectiveBatchSummary(_logger, workBatch.PerspectiveWork.Count, completionsToSend.Length, failuresToSend.Length);
    } else {
      LogNoWorkClaimed(_logger);
    }
  }

  /// <summary>
  /// Tracks work state transitions for OnWorkProcessingStarted / OnWorkProcessingIdle callbacks.
  /// </summary>
  private void _updateWorkStateTracking(bool hasWork) {
    if (hasWork) {
      // Reset empty poll counter
      Interlocked.Exchange(ref _consecutiveEmptyPolls, 0);

      // Only the consumer that actually WINS the transition fires the event. The CAS makes the
      // flip and the claim one operation, so the state is already Active for every observer by the
      // time any handler runs.
      if (Interlocked.CompareExchange(ref _isIdle, 0, 1) == 1) {
        OnWorkProcessingStarted?.Invoke();
        LogPerspectiveProcessingStarted(_logger);
      }
    } else {
      // Increment empty poll counter
      Interlocked.Increment(ref _consecutiveEmptyPolls);
      _metrics?.EmptyBatches.Add(1);

      // Check if should transition to idle
      if (Volatile.Read(ref _consecutiveEmptyPolls) >= _options.IdleThresholdPolls
          && Interlocked.CompareExchange(ref _isIdle, 1, 0) == 0) {
        OnWorkProcessingIdle?.Invoke();
        LogPerspectiveProcessingIdle(_logger, _consecutiveEmptyPolls);
      }
    }
  }

  /// <summary>
  /// Starts a background keepalive task that periodically renews a stream lock.
  /// The task runs until the cancellation token is canceled.
  /// </summary>
  /// <remarks>
  /// Internal rather than private so the unconfigured answer can be asserted: the only call site
  /// starts a keepalive after a lock was acquired, which an unconfigured locker never grants, and
  /// the guard is what keeps a keepalive loop from renewing a lock that does not exist.
  /// </remarks>
  internal async Task StartLockKeepaliveAsync(Guid streamId, string perspectiveName, CancellationToken ct) {
    if (!_streamLocker.IsConfigured) {
      return;
    }
    try {
      while (!ct.IsCancellationRequested) {
        await Task.Delay(_streamLockOptions.KeepAliveInterval, _timeProvider, ct);
        await _streamLocker.RenewLockAsync(streamId, perspectiveName, _instanceProvider.InstanceId, ct);
      }
    } catch (OperationCanceledException) {
      // Expected when the operation completes and keepalive is stopped
    }
  }

  /// <summary>
  /// Loads events that were just processed by the perspective run.
  /// Loads once and reuses for both PostPerspectiveDetached and PostPerspectiveInline stages.
  /// </summary>
  private async Task<List<MessageEnvelope<IEvent>>> _loadProcessedEventsAsync(
      IEventStore eventStore,
      Guid streamId,
      string perspectiveName,
      Guid? lastProcessedEventId,
      Guid currentEventId,
      CancellationToken cancellationToken) {

    if (!_eventTypeProvider.IsAvailable) {
      LogWarningNoEventTypes(_logger, perspectiveName, streamId);
      return [];
    }

    try {
      // Get all known event types from the provider (required for AOT-compatible polymorphic deserialization)
      var eventTypes = _eventTypeProvider.GetEventTypes();
      if (eventTypes.Count == 0) {
        LogWarningNoEventTypes(_logger, perspectiveName, streamId);
        return [];
      }

      // Load all events that were just processed by this perspective run
      // Use polymorphic read since we don't know the concrete event types ahead of time
      if (_logger.IsEnabled(LogLevel.Debug)) {
        var eventTypesCount = eventTypes.Count;
        var lastProcessed = lastProcessedEventId.GetValueOrDefault();
        LogDiagnosticGetEventsBetween(_logger, perspectiveName, streamId, lastProcessed, currentEventId, eventTypesCount);
      }

      var processedEvents = await eventStore.GetEventsBetweenPolymorphicAsync(
        streamId,
        lastProcessedEventId,  // Exclusive start
        currentEventId,        // Inclusive end
        eventTypes,            // All known event types for deserialization
        cancellationToken
      );

      if (_logger.IsEnabled(LogLevel.Debug)) {
        var eventsCount = processedEvents.Count;
        LogDiagnosticGetEventsReturned(_logger, eventsCount, perspectiveName, streamId);
      }

      return processedEvents;

    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogErrorInvokingLifecycleReceptors(_logger, ex, perspectiveName, streamId);
      throw;
    }
  }

  /// <summary>
  /// Groups the replay-aware options (processing mode + per-event IsNew dictionary) that flow
  /// through lifecycle receptor invocation without inflating the parameter list.
  /// </summary>
  private readonly record struct LifecycleReplayOptions(
    ProcessingMode? ProcessingMode,
    IReadOnlyDictionary<Guid, bool>? IsNewByEventId = null);

  /// <summary>
  /// Invokes lifecycle receptors for the given events at the specified stage.
  /// Used for both PostPerspectiveDetached (before checkpoint save) and PostPerspectiveInline (after checkpoint save).
  /// </summary>
  private async Task _invokeLifecycleReceptorsForEventsAsync(
      List<MessageEnvelope<IEvent>> processedEvents,
      PerspectiveStreamContext streamCtx,
      Type? perspectiveType,
      Guid currentEventId,
      LifecycleStage stage,
      LifecycleReplayOptions replayOptions,
      CancellationToken cancellationToken) {

    var scopedReceptorInvoker = streamCtx.ScopedProvider.GetService<IReceptorInvoker>();
    if (scopedReceptorInvoker is null) {
      // No receptor invoker registered — no receptors can fire, so nothing to do.
      // This is valid for minimal hosts (e.g., tests or schema-only tools) that wire
      // perspectives without the full dispatcher/receptor stack.
      return;
    }

    try {
      foreach (var envelope in processedEvents) {
        var context = new LifecycleExecutionContext {
          CurrentStage = stage,
          StreamId = streamCtx.StreamId,
          PerspectiveType = perspectiveType,
          LastProcessedEventId = currentEventId,
          MessageSource = MessageSource.Local,
          AttemptNumber = 1,
          ProcessingMode = replayOptions.ProcessingMode,
          IsNewEvent = _isNewEvent(replayOptions.IsNewByEventId, envelope.MessageId.Value)
        };

        await _establishSecurityContextAsync(envelope, streamCtx.ScopedProvider, cancellationToken);

        await scopedReceptorInvoker.InvokeAsync(
          envelope,
          stage,
          context,
          cancellationToken
        );
      }

    } catch (Exception ex) when (ex is not OperationCanceledException) {
      // Log error but don't fail the entire perspective processing
      // Lifecycle receptor failures shouldn't prevent checkpoint progress
      LogErrorInvokingLifecycleReceptors(_logger, ex, streamCtx.PerspectiveName, streamCtx.StreamId);
      throw; // Never swallow exceptions
    }
  }

  /// <summary>
  /// Establishes security context from the envelope before lifecycle receptor invocation.
  /// Sets IScopeContextAccessor.Current and IMessageContextAccessor.Current.
  /// Same pattern as ReceptorInvoker for consistency.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#security-context</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerSecurityContextTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerSecurityContextTests.cs:PrePerspectiveDetached_WithSecurityProvider_EstablishesSecurityContextAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerSecurityContextTests.cs:EstablishSecurityContext_WhenExtractorSucceeds_ButEnvelopeHasNoScope_UsesExtractorResultForMessageContextAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerSecurityContextTests.cs:EstablishSecurityContext_WhenExtractorFails_FallsBackToEnvelopeGetCurrentScopeAsync</tests>
  private static async ValueTask _establishSecurityContextAsync(
      IMessageEnvelope envelope,
      IServiceProvider scopedProvider,
      CancellationToken cancellationToken) {

    // Hoist securityContext declaration so it can be used for MessageContext below
    IScopeContext? securityContext = null;

    // Establish security context from envelope (same pattern as ReceptorInvoker)
    var securityProvider = scopedProvider.GetService<IMessageSecurityContextProvider>();
    if (securityProvider is not null) {
      securityContext = await securityProvider
        .EstablishContextAsync(envelope, scopedProvider, cancellationToken)
        .ConfigureAwait(false);

      if (securityContext is not null) {
        var accessor = scopedProvider.GetService<IScopeContextAccessor>();
        if (accessor is not null) {
          accessor.Current = securityContext;
        }
      }
    }

    // Set message context with UserId and TenantId from scope context
    // FIX: Use extractor result first, fall back to envelope.GetCurrentScope()
    var scopeForMessageContext = securityContext ?? envelope.GetCurrentScope();

    // CRITICAL FIX: When extraction fails (securityContext is null) but envelope has scope,
    // we must:
    // 1. Wrap the scope in ImmutableScopeContext with ShouldPropagate=true so that
    //    CascadeContext.GetSecurityFromAmbient() can find it when lifecycle handlers append events
    // 2. Invoke callbacks manually so a consumer's security callback sets its tenant context
    if (securityContext is null && scopeForMessageContext is not null) {
      // Convert envelope scope to a propagating ImmutableScopeContext via the shared promotion.
      var immutableScope = ImmutableScopeContext.PromoteToPropagating(scopeForMessageContext);

      // Use the immutable scope for both accessor and message context
      scopeForMessageContext = immutableScope;

      // Set IScopeContextAccessor.Current with ImmutableScopeContext (required for GetSecurityFromAmbient)
      var accessor = scopedProvider.GetService<IScopeContextAccessor>();
      if (accessor is not null) {
        accessor.Current = immutableScope;
      }

      // Invoke callbacks with the immutable scope
      var callbacks = scopedProvider.GetServices<ISecurityContextCallback>();
      foreach (var callback in callbacks) {
        cancellationToken.ThrowIfCancellationRequested();
        await callback.OnContextEstablishedAsync(immutableScope, envelope, scopedProvider, cancellationToken)
          .ConfigureAwait(false);
      }
    }

    // Build + establish the message context via the ONE shared step (identity + scope + both accessors) — the
    // same helper ReceptorInvoker and SecurityContextHelper use, so this worker can't drift from them. Required
    // for CascadeContext.GetSecurityFromAmbient() to find the scope when lifecycle handlers append events via
    // SecurityContextEventStoreDecorator.
    Security.SecurityContextHelper.BuildAndEstablishMessageContext(envelope, scopeForMessageContext, scopedProvider);
  }

  // LoggerMessage definitions
  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Repair rewind of {PerspectiveName} stream {StreamId} (trigger {TriggerEventId}) left for a later claim: "
      + "{MaxConcurrentRepairRewinds} repair rewind(s) already run on this instance "
      + "(Whizbang:Perspectives:Rewind:MaxConcurrentRepairRewinds), and live work comes first (#3256)")]
  private static partial void LogRepairRewindDeferred(ILogger logger, string perspectiveName, Guid streamId, Guid triggerEventId,
    int maxConcurrentRepairRewinds);

  [LoggerMessage(
    EventId = 1,
    Level = LogLevel.Information,
    Message = "Perspective worker starting: Instance {InstanceId} ({ServiceName}@{HostName}:{ProcessId}), interval: {Interval}ms"
  )]
  static partial void LogWorkerStarting(ILogger logger, Guid instanceId, string serviceName, string hostName, int processId, int interval);

  [LoggerMessage(
    EventId = 2,
    Level = LogLevel.Debug,
    Message = "Checking for pending perspective cursors on startup..."
  )]
  static partial void LogCheckingPendingCheckpoints(ILogger logger);

  [LoggerMessage(
    EventId = 3,
    Level = LogLevel.Debug,
    Message = "Initial perspective cursor processing complete"
  )]
  static partial void LogInitialCheckpointProcessingComplete(ILogger logger);

  /// <summary>The event id of a batch lost to a database failure that passes of its own accord.</summary>
  internal const int TRANSIENT_BATCH_FAILURE_EVENT_ID = 67;

  /// <summary>The event id of a batch lost to a failure that is this framework's own defect.</summary>
  internal const int UNEXPECTED_BATCH_FAILURE_EVENT_ID = 68;

  // Event id 8 ("Error processing perspective cursors") retired with the rethrow it accompanied: it
  // named no stream, said nothing about what had failed, and the line after it was the host stopping.
  [LoggerMessage(EventId = TRANSIENT_BATCH_FAILURE_EVENT_ID, Level = LogLevel.Warning,
    Message = "Perspective batch lost to a transient database failure ({Reason}, SQLSTATE {SqlState}); "
            + "{StreamCount} stream(s) go back for a sibling to take and the loop backs off and continues: {StreamIds}")]
  static partial void LogTransientBatchFailure(
    ILogger logger, string reason, string sqlState, int streamCount, string streamIds, Exception ex);

  [LoggerMessage(EventId = UNEXPECTED_BATCH_FAILURE_EVENT_ID, Level = LogLevel.Error,
    Message = "Perspective batch lost to a failure that is not the database's: {StreamCount} stream(s) "
            + "go back for a sibling to take and the loop backs off and continues, but this one is a "
            + "defect and wants fixing: {StreamIds}")]
  static partial void LogUnexpectedBatchFailure(
    ILogger logger, int streamCount, string streamIds, Exception ex);

  [LoggerMessage(EventId = 69, Level = LogLevel.Debug,
    Message = "Released {ReleasedRows} unstarted row(s) across {StreamCount} stream(s) of the lost batch")]
  static partial void LogFailedBatchLeasesReleased(ILogger logger, int releasedRows, int streamCount);

  [LoggerMessage(EventId = 70, Level = LogLevel.Warning,
    Message = "The lost batch's {StreamCount} stream(s) could not be released; their leases lapse instead")]
  static partial void LogFailedBatchLeasesNotReleased(ILogger logger, int streamCount, Exception ex);

  [LoggerMessage(
    EventId = 9,
    Level = LogLevel.Information,
    Message = "Perspective worker stopping"
  )]
  static partial void LogWorkerStopping(ILogger logger);

  [LoggerMessage(
    EventId = 10,
    Level = LogLevel.Information,
    Message = "Processing perspective cursor: {PerspectiveName} for stream {StreamId}, last processed event: {LastProcessedEventId}"
  )]
  static partial void LogProcessingPerspectiveCursor(ILogger logger, string perspectiveName, Guid streamId, string lastProcessedEventId);

  [LoggerMessage(
    EventId = 11,
    Level = LogLevel.Error,
    Message = "IPerspectiveRunnerRegistry not registered. Call AddPerspectiveRunners() in service registration. Skipping perspective: {PerspectiveName}"
  )]
  static partial void LogPerspectiveRunnerRegistryNotRegistered(ILogger logger, string perspectiveName);

  [LoggerMessage(
    EventId = 12,
    Level = LogLevel.Warning,
    Message = "No IPerspectiveRunner found for perspective '{PerspectiveName}' (stream: {StreamId}). See startup log for registered perspectives."
  )]
  static partial void LogNoPerspectiveRunnerFound(ILogger logger, string perspectiveName, Guid streamId);

  [LoggerMessage(
    EventId = 13,
    Level = LogLevel.Debug,
    Message = "Perspective checkpoint completed: {PerspectiveName} for stream {StreamId}, last event: {LastEventId}"
  )]
  static partial void LogPerspectiveCursorCompleted(ILogger logger, string perspectiveName, Guid streamId, Guid lastEventId);

  // #1976: a failed apply is recorded against its leased rows, retried, and dead-lettered at the bound, which logs the
  // dead-letter record (EventId 1901). Each attempt is a Warning carrying its exception.
  [LoggerMessage(
    EventId = 14,
    Level = LogLevel.Warning,
    Message = "Error processing perspective cursor: {PerspectiveName} for stream {StreamId}"
  )]
  static partial void LogErrorProcessingPerspectiveCursor(ILogger logger, Exception ex, string perspectiveName, Guid streamId);

  [LoggerMessage(EventId = 61, Level = LogLevel.Warning,
    Message = "PerspectiveWorker MaxConcurrentDrainConsumers={Consumers} x drain width {Width} exceeds half of WorkCoordinatorGate.MaxConcurrent={GateMaxConcurrent}; per-consumer width clamped to {Effective} so the drain cannot hold every gate slot while the completion flusher and lease renewal wait behind it")]
  static partial void LogWidthClampedToGate(ILogger logger, int consumers, int width, int gateMaxConcurrent, int effective);

  [LoggerMessage(
    EventId = 15,
    Level = LogLevel.Information,
    Message = "Perspective batch: Claimed={Claimed}, completed={Completed}, failed={Failed}"
  )]
  static partial void LogPerspectiveBatchSummary(ILogger logger, int claimed, int completed, int failed);

  [LoggerMessage(
    EventId = 16,
    Level = LogLevel.Debug,
    Message = "Perspective checkpoint processing: no work claimed"
  )]
  static partial void LogNoWorkClaimed(ILogger logger);

  [LoggerMessage(
    EventId = 17,
    Level = LogLevel.Debug,
    Message = "Perspective processing started (idle → active)"
  )]
  static partial void LogPerspectiveProcessingStarted(ILogger logger);

  [LoggerMessage(
    EventId = 18,
    Level = LogLevel.Debug,
    Message = "Perspective processing idle (active → idle) after {EmptyPolls} empty polls"
  )]
  static partial void LogPerspectiveProcessingIdle(ILogger logger, int emptyPolls);

  [LoggerMessage(
    EventId = 19,
    Level = LogLevel.Error,
    Message = "Error processing work batch (database failure - completions will retry)"
  )]
  static partial void LogErrorProcessingWorkBatch(ILogger logger, Exception ex);

  /// <summary>
  /// Diagnostic log entry for tracing runner registry resolution.
  /// Used to debug DI container isolation issues where multiple services share the same host.
  /// HashCode helps verify that each service resolves its own registry instance.
  /// </summary>
  [LoggerMessage(
    EventId = 20,
    Level = LogLevel.Debug,
    Message = "DIAGNOSTIC: Resolved runner registry for perspective '{PerspectiveName}': Type={RegistryType}, HashCode={RegistryHashCode}"
  )]
  static partial void LogRunnerRegistryResolved(ILogger logger, string perspectiveName, string registryType, int registryHashCode);

  /// <summary>
  /// Diagnostic log entry for tracing runner instance resolution.
  /// Used to debug scenarios where the wrong service's runner is used for perspective processing.
  /// HashCode helps verify that the correct runner instance is resolved for the current service.
  /// </summary>
  [LoggerMessage(
    EventId = 21,
    Level = LogLevel.Debug,
    Message = "DIAGNOSTIC: Resolved runner instance for perspective '{PerspectiveName}': Type={RunnerType}, HashCode={RunnerHashCode}"
  )]
  static partial void LogRunnerInstanceResolved(ILogger logger, string perspectiveName, string runnerType, int runnerHashCode);

  /// <summary>
  /// Error invoking lifecycle receptors after perspective processing.
  /// Lifecycle receptor failures are logged but don't prevent checkpoint progress.
  /// </summary>
  [LoggerMessage(
    EventId = 22,
    Level = LogLevel.Error,
    Message = "Error invoking lifecycle receptors for perspective {PerspectiveName} on stream {StreamId}"
  )]
  static partial void LogErrorInvokingLifecycleReceptors(ILogger logger, Exception ex, string perspectiveName, Guid streamId);

  [LoggerMessage(
    EventId = 23,
    Level = LogLevel.Warning,
    Message = "No event types available from IEventTypeProvider for perspective {PerspectiveName} on stream {StreamId}. Skipping lifecycle receptor invocation."
  )]
  static partial void LogWarningNoEventTypes(ILogger logger, string perspectiveName, Guid streamId);

  /// <summary>
  /// Diagnostic log entry for debugging lifecycle invocation dependencies.
  /// Helps diagnose why PostPerspective lifecycle stages might not be firing.
  /// </summary>
  [LoggerMessage(
    EventId = 24,
    Level = LogLevel.Debug,
    Message = "DIAGNOSTIC: Lifecycle dependencies for perspective '{PerspectiveName}' on stream {StreamId}: LifecycleInvoker={HasLifecycleInvoker}, EventStore={HasEventStore}, EventTypeProvider={HasEventTypeProvider}"
  )]
  static partial void LogLifecycleDependenciesResolved(ILogger logger, string perspectiveName, Guid streamId, bool hasLifecycleInvoker, bool hasEventStore, bool hasEventTypeProvider);

  /// <summary>
  /// Debug log for reporting perspective completion to coordinator.
  /// Traces when checkpoint is about to be saved to database.
  /// </summary>
  [LoggerMessage(
    EventId = 25,
    Level = LogLevel.Debug,
    Message = "[PerspectiveWorker] Reporting completion for {PerspectiveName} on stream {StreamId}, lastEventId={LastEventId}"
  )]
  static partial void LogReportingCompletion(ILogger logger, string perspectiveName, Guid streamId, Guid lastEventId);

  /// <summary>
  /// Debug log for successful completion report.
  /// Confirms checkpoint was saved to database via completion strategy.
  /// </summary>
  [LoggerMessage(
    EventId = 26,
    Level = LogLevel.Debug,
    Message = "[PerspectiveWorker] Completion reported successfully"
  )]
  static partial void LogCompletionReported(ILogger logger);

  /// <summary>
  /// Debug log for checking PostPerspectiveInline preconditions.
  /// Shows whether conditions are met for invoking PostPerspectiveInline lifecycle stage.
  /// </summary>
  [LoggerMessage(
    EventId = 27,
    Level = LogLevel.Debug,
    Message = "[PerspectiveWorker] Checking PostPerspectiveInline: processedEvents.Count={EventCount}, lifecycleInvoker={HasInvoker}"
  )]
  static partial void LogCheckingPostPerspectiveInline(ILogger logger, int eventCount, bool hasInvoker);

  /// <summary>
  /// Debug log for invoking PostPerspectiveInline receptors.
  /// Critical for test synchronization - fires AFTER checkpoint is saved.
  /// </summary>
  [LoggerMessage(
    EventId = 28,
    Level = LogLevel.Debug,
    Message = "[PerspectiveWorker] Invoking PostPerspectiveInline for {EventCount} events on {PerspectiveName}/{StreamId}"
  )]
  static partial void LogInvokingPostPerspectiveInline(ILogger logger, int eventCount, string perspectiveName, Guid streamId);

  /// <summary>
  /// Debug log for successful PostPerspectiveInline completion.
  /// Confirms all blocking lifecycle receptors have finished.
  /// </summary>
  [LoggerMessage(
    EventId = 29,
    Level = LogLevel.Debug,
    Message = "[PerspectiveWorker] PostPerspectiveInline invocation completed"
  )]
  static partial void LogPostPerspectiveInlineCompleted(ILogger logger);

  /// <summary>
  /// Debug log explaining why PostPerspectiveInline was skipped (no processed events).
  /// </summary>
  [LoggerMessage(
    EventId = 30,
    Level = LogLevel.Debug,
    Message = "[PerspectiveWorker] Skipping PostPerspectiveInline: no processed events"
  )]
  static partial void LogSkippingPostPerspectiveInlineNoEvents(ILogger logger);

  /// <summary>
  /// Debug log explaining why PostPerspectiveInline was skipped (no lifecycle invoker).
  /// </summary>
  [LoggerMessage(
    EventId = 31,
    Level = LogLevel.Debug,
    Message = "[PerspectiveWorker] Skipping PostPerspectiveInline: no lifecycle invoker registered"
  )]
  static partial void LogSkippingPostPerspectiveInlineNoInvoker(ILogger logger);

  /// <summary>
  /// DIAGNOSTIC: Log which service is processing work batch (service name maps to schema).
  /// </summary>
  [LoggerMessage(
    EventId = 32,
    Level = LogLevel.Debug,
    Message = "[PerspectiveWorker SCHEMA DIAGNOSTIC] Service={ServiceName} (InstanceId={InstanceId}) is processing checkpoints"
  )]
  static partial void LogProcessingWorkBatchForService(ILogger logger, string serviceName, Guid instanceId);

  /// <summary>
  /// Logs the header line indicating how many perspectives are registered at startup.
  /// </summary>
  [LoggerMessage(
    EventId = 33,
    Level = LogLevel.Information,
    Message = "Registered {Count} perspective(s):"
  )]
  static partial void LogRegisteredPerspectivesHeader(ILogger logger, int count);

  /// <summary>
  /// Logs details of a single registered perspective at startup.
  /// Shows CLR type name, model type, number of event handlers, and event type names.
  /// </summary>
  [LoggerMessage(
    EventId = 34,
    Level = LogLevel.Information,
    Message = "  - {PerspectiveName} (Model: {ModelType}, Events: {EventCount}) [{EventTypes}]"
  )]
  static partial void LogRegisteredPerspective(ILogger logger, string perspectiveName, string modelType, int eventCount, string eventTypes);

  /// <summary>
  /// Logs when no perspectives are registered at startup (potential configuration issue).
  /// </summary>
  [LoggerMessage(
    EventId = 35,
    Level = LogLevel.Warning,
    Message = "No perspectives registered. Ensure AddPerspectiveRunners() is called during service registration."
  )]
  static partial void LogNoPerspectivesRegistered(ILogger logger);

  /// <summary>
  /// Logs when IPerspectiveRunnerRegistry is not available at startup.
  /// </summary>
  [LoggerMessage(
    EventId = 36,
    Level = LogLevel.Debug,
    Message = "IPerspectiveRunnerRegistry not available at startup (perspectives may be registered lazily)"
  )]
  static partial void LogPerspectiveRegistryNotAvailableAtStartup(ILogger logger);

  // Diagnostic logging - Debug level only
#pragma warning disable S107 // LoggerMessage-generated method — parameter count cannot be reduced
  [LoggerMessage(
    EventId = 37,
    Level = LogLevel.Debug,
    Message = "[DIAGNOSTIC] Loading events for {PerspectiveName}/{StreamId}: shouldLoad={ShouldLoad}, invoker={HasInvoker}, store={HasStore}, status={Status}, lastProcessed={LastProcessed}, current={Current}"
  )]
  static partial void LogDiagnosticLoadingEvents(ILogger logger, string perspectiveName, Guid streamId, bool shouldLoad, bool hasInvoker, bool hasStore, string status, Guid lastProcessed, Guid current);
#pragma warning restore S107

  [LoggerMessage(
    EventId = 38,
    Level = LogLevel.Debug,
    Message = "[DIAGNOSTIC] Loaded {Count} events for {PerspectiveName}/{StreamId}"
  )]
  static partial void LogDiagnosticLoadedEvents(ILogger logger, int count, string perspectiveName, Guid streamId);

  [LoggerMessage(
    EventId = 39,
    Level = LogLevel.Debug,
    Message = "[DIAGNOSTIC] Skipping PostPerspectiveInline for {PerspectiveName}/{StreamId}: NO EVENTS (lastProcessed={LastProcessed}, current={Current})"
  )]
  static partial void LogDiagnosticNoEvents(ILogger logger, string perspectiveName, Guid streamId, Guid lastProcessed, Guid current);

  [LoggerMessage(
    EventId = 40,
    Level = LogLevel.Debug,
    Message = "[DIAGNOSTIC] Skipping PostPerspectiveInline for {PerspectiveName}/{StreamId}: NO INVOKER"
  )]
  static partial void LogDiagnosticNoInvoker(ILogger logger, string perspectiveName, Guid streamId);

  [LoggerMessage(
    EventId = 41,
    Level = LogLevel.Debug,
    Message = "[DIAGNOSTIC] Calling GetEventsBetweenPolymorphicAsync for {PerspectiveName}/{StreamId}: lastProcessed={LastProcessed}, current={Current}, eventTypes={EventTypesCount}"
  )]
  static partial void LogDiagnosticGetEventsBetween(ILogger logger, string perspectiveName, Guid streamId, Guid lastProcessed, Guid current, int eventTypesCount);

  [LoggerMessage(
    EventId = 42,
    Level = LogLevel.Debug,
    Message = "[DIAGNOSTIC] GetEventsBetweenPolymorphicAsync returned {Count} events for {PerspectiveName}/{StreamId}"
  )]
  static partial void LogDiagnosticGetEventsReturned(ILogger logger, int count, string perspectiveName, Guid streamId);

  [LoggerMessage(
    EventId = 43,
    Level = LogLevel.Warning,
    Message = "Failed to acquire stream lock for rewind on {PerspectiveName} stream {StreamId}, deferring"
  )]
  static partial void LogFailedToAcquireRewindLock(ILogger logger, string perspectiveName, Guid streamId);

  [LoggerMessage(EventId = 63, Level = LogLevel.Warning,
    Message = "Reactive orphan disposal reaped {Reaped} unprojectable perspective-event row(s) whose source event is absent from the event store (#679)")]
  static partial void LogOrphanedPerspectiveRowsReaped(ILogger logger, int reaped);

  [LoggerMessage(EventId = 64, Level = LogLevel.Warning,
    Message = "Perspective {PerspectiveName} on stream {StreamId} has held its affinity gate for {HeldSeconds:F0} s in phase {Phase} ({Path} path). The consumer applying it is not making progress; the rows claimed for this stream stay leased meanwhile and are re-offered when the lease lapses")]
  static partial void LogAffinityGateHeldTooLong(ILogger logger, string perspectiveName, Guid streamId, double heldSeconds, string phase, string path);

  [LoggerMessage(
    EventId = 44,
    Level = LogLevel.Debug,
    Message = "Dedup: skipped {SkippedCount} already-processed work items out of {TotalCount}"
  )]
  static partial void LogDedupSkipped(ILogger logger, int skippedCount, int totalCount);

  /// <summary>
  /// Filters out work items whose WorkIds are already in the processed event cache.
  /// Notifies the observer for each group of deduped items.
  /// </summary>
  private List<PerspectiveWork> _filterDuplicateWorkItems(
      List<PerspectiveWork> workItems, List<Guid> claimWindowReservations) {
    if (workItems.Count == 0) {
      return workItems;
    }

    var dedupedWork = new List<PerspectiveWork>(workItems.Count);
    var skippedWork = new List<PerspectiveWork>();

    foreach (var item in workItems) {
      if (_processedEventCache.Contains(item.WorkId)) {
        skippedWork.Add(item);
        continue;
      }
      // Guid.Empty is not an identity — it is the "no work id" sentinel, and the completion path
      // skips it for the same reason. Reserving it would let the FIRST empty-id item claim the
      // sentinel and every subsequent one dedup against it, silently dropping real work: exactly
      // the message-loss failure mode the batch-scoped release exists to prevent.
      if (item.WorkId == Guid.Empty) {
        dedupedWork.Add(item);
        continue;
      }
      // Issue #520: admission and marking must be ONE atomic step. The durable cache is only
      // written after Apply, so a plain Contains() check leaves the claim→Apply span unguarded —
      // a redelivery arriving there sees "not processed", is admitted, and applies twice.
      // TryAdd is the test-and-set: whoever wins admits the work, everyone else dedups. This also
      // covers two batches racing concurrently, which a check-then-act cannot.
      if (!_claimWindowWorkIds.TryAdd(item.WorkId, 0)) {
        skippedWork.Add(item);
        continue;
      }
      claimWindowReservations.Add(item.WorkId);
      dedupedWork.Add(item);
    }

    // Notify observer for each group of deduped items
    if (skippedWork.Count > 0) {
      foreach (var g in skippedWork.GroupBy(w => new { w.StreamId, w.PerspectiveName })) {
        var skippedIds = g.Select(w => w.WorkId).ToList();
        _processedEventCache.Observer.OnEventsDeduped(skippedIds, g.Key.PerspectiveName, g.Key.StreamId);
      }

      LogDedupSkipped(_logger, skippedWork.Count, workItems.Count);
    }

    return dedupedWork;
  }

  [LoggerMessage(
    EventId = 45,
    Level = LogLevel.Warning,
    Message = "Event type key '{EventTypeKey}' not found in perspective registry. PostAllPerspectives/PostLifecycle will fire without WhenAll gate."
  )]
  static partial void LogEventTypeNotInPerspectiveRegistry(ILogger logger, string eventTypeKey);

  [LoggerMessage(
    EventId = 46,
    Level = LogLevel.Information,
    Message = "Cleaned {Count} stale lifecycle tracking entries (inactive > 5 minutes)"
  )]
  static partial void LogStaleTrackingCleaned(ILogger logger, int count);

  [LoggerMessage(
    EventId = 47,
    Level = LogLevel.Error,
    Message = "PostLifecycle stage failed for event {EventId}. Error isolated — other events continue processing."
  )]
  static partial void LogPostLifecycleError(ILogger logger, Exception exception, Guid eventId);

  [LoggerMessage(
    EventId = 48,
    Level = LogLevel.Information,
    Message = "Replaying the terminal lifecycle stages that events stored between {From} and {To} never finished"
  )]
  static partial void LogReconciliationStarting(ILogger logger, DateTimeOffset from, DateTimeOffset to);

  [LoggerMessage(
    EventId = 49,
    Level = LogLevel.Debug,
    Message = "Reconciliation completed for event {EventId}"
  )]
  static partial void LogReconciliationCompleted(ILogger logger, Guid eventId);

  [LoggerMessage(
    EventId = 50,
    Level = LogLevel.Error,
    Message = "Reconciliation failed for event {EventId}. Error isolated — other events continue."
  )]
  static partial void LogReconciliationError(ILogger logger, Exception exception, Guid eventId);

  [LoggerMessage(
    EventId = 51,
    Level = LogLevel.Error,
    Message = "Lifecycle reconciliation scan failed. Will retry on next startup."
  )]
  static partial void LogReconciliationFailed(ILogger logger, Exception exception);

  [LoggerMessage(
    EventId = 72,
    Level = LogLevel.Information,
    Message = "Collective {EventId} on sink stream {StreamId} did not get its apply lock for {Table} after waiting {WaitedSeconds}s; it stays queued and is not counted as a failure")]
  static partial void LogCollectiveApplyLockBusy(ILogger logger, Guid streamId, Guid eventId, string table, int waitedSeconds);

  [LoggerMessage(
    EventId = 73,
    Level = LogLevel.Debug,
    Message = "Collective {EventId} on sink stream {StreamId} is waiting for its predecessor {PredecessorId}, which this receiver handles and has not seen yet")]
  static partial void LogCollectiveHeldForPredecessor(ILogger logger, Guid streamId, Guid eventId, Guid predecessorId);

  [LoggerMessage(
    EventId = 74,
    Level = LogLevel.Warning,
    Message = "Collective {EventId} on sink stream {StreamId} waited {WaitSeconds}s for its predecessor {PredecessorId}, which has not arrived; applying it without the predecessor")]
  static partial void LogCollectivePredecessorTimedOut(ILogger logger, Guid streamId, Guid eventId, Guid predecessorId, int waitSeconds);

  [LoggerMessage(
    EventId = 71,
    Level = LogLevel.Debug,
    Message = "Collective sink stream {StreamId} is waiting for collective {HeadEventId}, which is ahead of it in commit order and not held by this run")]
  static partial void LogCollectiveSinkWaitingItsTurn(ILogger logger, Guid streamId, Guid headEventId);

  [LoggerMessage(
    EventId = 83,
    Level = LogLevel.Warning,
    Message = "Perspective {PerspectiveName} was asked to rewind stream {StreamId} again for trigger {TriggerEventId} with nothing stored since ({Repeats} repeats); each repeat is settled without replaying. Something keeps flagging this stream"
  )]
  static partial void LogRewindRepeating(ILogger logger, string perspectiveName, Guid streamId, Guid triggerEventId, int repeats);

  [LoggerMessage(
    EventId = 52,
    Level = LogLevel.Warning,
    Message = "Perspective rewind required for {PerspectiveName} stream {StreamId} — cursor at {CursorEventId}, late event {TriggerEventId} ({EventsBehind} events behind)"
  )]
  static partial void LogRewindRequired(ILogger logger, string perspectiveName, Guid streamId, Guid? cursorEventId, Guid triggerEventId, int eventsBehind);

  [LoggerMessage(
    EventId = 53,
    Level = LogLevel.Warning,
    Message = "Perspective rewind completed for {PerspectiveName} stream {StreamId} — replayed {EventsReplayed} events in {DurationMs}ms (from {ReplaySource})"
  )]
  static partial void LogRewindCompleted(ILogger logger, string perspectiveName, Guid streamId, int eventsReplayed, long durationMs, string replaySource);

  [LoggerMessage(
    EventId = 58,
    Level = LogLevel.Warning,
    Message = "Perspective rewind failed for {PerspectiveName} stream {StreamId}, trigger event {TriggerEventId}. Its rows are failed and retried with backoff, and dead-lettered once their failures pass MaxPerspectiveEventAttempts."
  )]
  static partial void LogRewindFailed(ILogger logger, Exception exception, string perspectiveName, Guid streamId, Guid triggerEventId);

  [LoggerMessage(
    EventId = 59,
    Level = LogLevel.Warning,
    Message = "Prior-cycle PostLifecycle faulted; current cycle continues. Stage guards ensure exactly-once semantics for any events that completed stages before the fault."
  )]
  static partial void LogPriorPostLifecycleFaulted(ILogger logger, Exception exception);

  [LoggerMessage(
    EventId = 60,
    Level = LogLevel.Debug,
    Message = "Drain cycle complete: drainMode={DrainModeActive} eventsProcessed={EventsProcessed} cycleDurationMs={CycleDurationMs}"
  )]
  static partial void LogDrainCycleComplete(ILogger logger, bool drainModeActive, int eventsProcessed, long cycleDurationMs);

  // Declared here with every other log method of this class, not beside its caller in PerspectiveWorker.ClaimedGroups.cs:
  // the net10.0 logging generator orders two declarations of one class differently from build to build (#2484).
  [LoggerMessage(EventId = 82, Level = LogLevel.Warning,
    Message = "The claimed batch's one read of its {PairCount} set-based pair(s) failed; each pair reads its own cursor and events")]
  static partial void LogClaimedBatchReadFailed(ILogger logger, Exception exception, int pairCount);

  // Called from PerspectiveWorker.WriteBehind.cs; declared here for the same reason (#2484).
  [LoggerMessage(EventId = 90, Level = LogLevel.Warning,
    Message = "Write-behind perspective flush failed; the batches it held were released unwritten and replay from their checkpoints")]
  static partial void LogWriteBehindFlushFailed(ILogger logger, Exception exception);

  [LoggerMessage(EventId = 91, Level = LogLevel.Warning,
    Message = "Write-behind model of {PerspectiveName} on stream {StreamId} outlived its lease and is dropped unwritten; its {BatchCount} held batch(es) replay from the checkpoint wherever the stream is claimed next")]
  static partial void LogWriteBehindDropped(ILogger logger, string perspectiveName, Guid streamId, int batchCount);

  [LoggerMessage(EventId = 92, Level = LogLevel.Debug,
    Message = "Write-behind model of {PerspectiveName} on stream {StreamId} was fenced: its partition's ownership moved on, so it is dropped unwritten and its {BatchCount} held batch(es) are replayed by the current owner")]
  static partial void LogWriteBehindFenced(ILogger logger, string perspectiveName, Guid streamId, int batchCount);

  // Called from PerspectiveWorker.FlaggedRewinds.cs; declared here for the same reason (#2484).
  [LoggerMessage(EventId = 93, Level = LogLevel.Information,
    Message = "Cursor for stream {StreamId} / perspective {PerspectiveName} is flagged for a rewind (trigger {TriggerEventId}) and "
            + "its {RowCount} queued row(s) hold no event it applies: rewinding from the stored trigger (#2601)")]
  private static partial void LogFlaggedRewindWithNothingToApply(
    ILogger logger, Guid streamId, string perspectiveName, Guid triggerEventId, int rowCount);

  // Called from PerspectiveWorker.LifecycleReplay.cs; declared here for the same reason (#2484).
  [LoggerMessage(EventId = 99, Level = LogLevel.Information,
    Message = "Replayed the terminal lifecycle stages of {Replayed} of the {Found} event(s) found unfinished. The others failed "
            + "(each is logged, and a later start tries it again) or were finished meanwhile")]
  static partial void LogLifecycleReplayFinished(ILogger logger, int replayed, int found);

  [LoggerMessage(EventId = 100, Level = LogLevel.Warning,
    Message = "{Count} event(s) stored before {WindowStart} never finished their terminal lifecycle stages and are too old to be replayed "
            + "(the look-back is {Lookback}): their PostAllPerspectives and PostLifecycle receptors and hooks did not run. To replay "
            + "them, raise Whizbang:Workers:Perspective:LifecycleReplay:Lookback and start again")]
  static partial void LogLifecyclesOutsideTheWindow(ILogger logger, long count, DateTimeOffset windowStart, TimeSpan lookback);

  [LoggerMessage(EventId = 101, Level = LogLevel.Warning,
    Message = "The lifecycle replay's look-back of {Lookback} is longer than completion markers are kept ({RetentionDays} day(s), "
            + "Whizbang:Workers:Maintenance:LifecycleCompletionRetentionDays). It looks back that far only: past it, a finished event "
            + "cannot be told from an unfinished one")]
  static partial void LogLifecycleReplayLookbackCut(ILogger logger, TimeSpan lookback, int retentionDays);

  [LoggerMessage(EventId = 102, Level = LogLevel.Debug,
    Message = "The lifecycle replay waits for its duty ({Refusal}: {Detail})")]
  static partial void LogLifecycleReplayWaiting(ILogger logger, Whizbang.Core.Startup.DutyRefusal? refusal, string? detail);

  [LoggerMessage(EventId = 103, Level = LogLevel.Information,
    Message = "The lifecycle replay lost its duty to another instance and stopped; it asks for it again and goes on with what is left")]
  static partial void LogLifecycleReplayDutyLost(ILogger logger);

  // Called from PerspectiveWorker.FlaggedRewinds.cs; declared here for the same reason (#2484).
  [LoggerMessage(EventId = 104, Level = LogLevel.Information,
    Message = "Rewind of {PerspectiveName} on stream {StreamId} (trigger {TriggerEventId}) found no event to apply: its flag is "
            + "cleared and its {RowCount} queued row(s) completed; the row and the cursor's position are left as they are (#3464)")]
  private static partial void LogEmptyRewindSettled(
    ILogger logger, string perspectiveName, Guid streamId, Guid triggerEventId, int rowCount);

  [LoggerMessage(EventId = 105, Level = LogLevel.Debug,
    Message = "Rewind of {PerspectiveName} on stream {StreamId} (trigger {TriggerEventId}) found no event to apply here, but the store "
            + "holds a newer rewind or an event the perspective reads: its queued rows are left for the next lease (#3464)")]
  private static partial void LogEmptyRewindNotSettled(ILogger logger, string perspectiveName, Guid streamId, Guid triggerEventId);

  // Called from PerspectiveWorker.LeasedWithoutFailure.cs; declared here for the same reason (#2484).
  [LoggerMessage(EventId = 94, Level = LogLevel.Warning,
    Message = "Perspective {PerspectiveName} row for stream {StreamId}, event {EventId}, has been leased {Attempts} times with "
            + "no failure recorded: nothing applies, fails or completes it, so the dead-letter bound never sees it. Warned "
            + "once per row (#2601)")]
  private static partial void LogRowLeasedWithoutFailure(ILogger logger, string? perspectiveName, Guid streamId, Guid eventId, int attempts);
}

/// <summary>
/// Log messages for perspective startup rewind scan.
/// Separate category from PerspectiveWorker so log level can be configured independently.
/// Configure via: "Whizbang.Core.Workers.PerspectiveStartupScan": "Information"
/// </summary>
/// <docs>fundamentals/perspectives/rewind#startup-scan</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.cs:Startup_RewindScanClean_QueriesExactlyOnceAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.cs:Startup_RewindScanBackgroundMode_DoesNotRepollAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.cs:Startup_RewindScanBlockingMode_StartsConsumersAndHoldsOnlyTheBarrierAsync</tests>
internal static partial class PerspectiveStartupScanLog {
  [LoggerMessage(
    EventId = 54,
    Level = LogLevel.Information,
    Message = "Startup rewind scan started: {StreamCount} streams require rewind across {PerspectiveCount} perspectives"
  )]
  internal static partial void LogStartupRewindScanStarted(ILogger logger, int streamCount, int perspectiveCount);

  [LoggerMessage(
    EventId = 55,
    Level = LogLevel.Information,
    Message = "Startup rewind scan completed: {ClearedCount} of {PerspectiveCount} flagged cursors on {StreamCount} streams cleared in {DurationMs}ms; lens reads resume"
  )]
  internal static partial void LogStartupRewindScanCompleted(ILogger logger, int clearedCount, int perspectiveCount, int streamCount, long durationMs);

  [LoggerMessage(
    EventId = 62,
    Level = LogLevel.Warning,
    Message = "Startup rewind wait reached its cap after {DurationMs}ms: {RemainingCount} of {PerspectiveCount} flagged cursors are still rewinding, and lens reads resume now. Still rewinding: {StillRewinding}"
  )]
  internal static partial void LogStartupRewindWaitCapped(ILogger logger, long durationMs, int remainingCount, int perspectiveCount, string stillRewinding);

  [LoggerMessage(
    EventId = 57,
    Level = LogLevel.Information,
    Message = "Startup rewind scan: no streams require rewind"
  )]
  internal static partial void LogStartupRewindScanClean(ILogger logger);

  [LoggerMessage(
    EventId = 96,
    Level = LogLevel.Warning,
    Message = "Startup rewind scan could not queue the work that carries the flags it found; the maintenance pass carries them (#2811)"
  )]
  internal static partial void LogStartupRewindCarryFailed(ILogger logger, Exception exception);

  [LoggerMessage(
    EventId = 56,
    Level = LogLevel.Warning,
    Message = "Error during startup rewind scan — rewinds will be processed during normal polling"
  )]
  internal static partial void LogStartupRewindScanError(ILogger logger, Exception exception);

}

/// <summary>
/// Configuration options for the Perspective worker.
/// </summary>
public class PerspectiveWorkerOptions {
  /// <summary>
  /// Milliseconds to wait between polling for perspective cursor work.
  /// Default: 1000 (1 second). Used as the WAKE cadence when no NOTIFY
  /// signal is in flight AND the NOTIFY listener is unavailable.
  /// </summary>
  public int PollingIntervalMilliseconds { get; set; } = 1000;

  /// <summary>
  /// Safety-net cadence when LISTEN/NOTIFY is verified healthy. The
  /// <see cref="WorkSignalCategory.Perspective"/> signal already fires on
  /// every perspective_event insert, so the polling loop's primary role is
  /// to catch anything the signal may have missed.
  /// Default: equal to <see cref="PollingIntervalMilliseconds"/> (1 s).
  /// Set higher to relax the safety-net cadence — production environments
  /// with reliable LISTEN connections can safely use 30000+ to reduce poll
  /// volume; the NOTIFY signal handles the wake. The legacy 1 s default is
  /// kept because new streams not yet in <c>wh_active_streams</c> receive no
  /// per-instance NOTIFY on their first batch, so the safety net must catch
  /// them quickly.
  /// </summary>
  /// <remarks>
  /// When the NOTIFY listener is unavailable (or this option is &lt;= the
  /// short polling interval), the worker falls back to <see cref="PollingIntervalMilliseconds"/>
  /// automatically so a NOTIFY outage doesn't introduce latency.
  /// </remarks>
  public int NotifyHealthyPollingIntervalMilliseconds { get; set; } = 1_000;

  /// <summary>
  /// Dead-letter threshold for wh_perspective_events rows. Number of recorded apply failures
  /// permitted before the row is moved into wh_dead_letters via IDeadLetterStore.MoveAsync.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Default <c>10</c> (v0.502). Prior versions had no max — failed perspective_event rows
  /// accumulated indefinitely. Set to <c>null</c> explicitly to restore the prior no-limit
  /// behavior.
  /// </para>
  /// <para>
  /// Compared against <c>wh_perspective_events.failures</c> (migration 139), which only a failed
  /// apply moves, not against <c>attempts</c>, which every lease bumps. A lease that lapses
  /// without an apply is scheduling, not evidence that the event is poison; counting it here
  /// dead-lettered good events under a backlog (issue #700). The reactive orphan disposal for
  /// rows whose source event is missing still keys on <c>attempts</c>, because such a row never
  /// reaches an apply and its lease count is the only signal it has.
  /// </para>
  /// </remarks>
  public int? MaxPerspectiveEventAttempts { get; set; } = 10;

  /// <summary>
  /// #2601: the leases after which a queued perspective row with no failure recorded is warned about, once per row and
  /// process, and counted on <c>whizbang.perspective.rows_leased_without_failure</c>. <c>null</c> turns the warning off.
  /// </summary>
  /// <remarks>
  /// A lease that ends in an apply completes the row, and one that ends in a failure counts toward
  /// <see cref="MaxPerspectiveEventAttempts"/>. A row leased again and again with neither is one nothing runs, which the
  /// dead-letter bound never sees. Default <c>25</c>: well past the leases a busy backlog or a rolling deploy charges a
  /// healthy row. Bound from <c>Whizbang:Workers:Perspective:LeasedWithoutFailureWarningAttempts</c>.
  /// </remarks>
  /// <docs>operations/workers/perspective-worker#rows-leased-without-a-failure</docs>
  public int? LeasedWithoutFailureWarningAttempts { get; set; } = DEFAULT_LEASED_WITHOUT_FAILURE_WARNING_ATTEMPTS;

  /// <summary>The default <see cref="LeasedWithoutFailureWarningAttempts"/>.</summary>
  public const int DEFAULT_LEASED_WITHOUT_FAILURE_WARNING_ATTEMPTS = 25;

  /// <summary>
  /// #3335: the replay, at a start, of the terminal lifecycle stages events never finished. Bound from
  /// <c>Whizbang:Workers:Perspective:LifecycleReplay</c>; looks back 24 hours by default.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#startup-sequence</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.LifecycleReplay.cs</tests>
  public LifecycleReplayOptions LifecycleReplay { get; set; } = new();

  /// <summary>
  /// #2601: the maintenance step that removes the cursors, queued rows and snapshots of a perspective no service runs any
  /// more. Bound from <c>Whizbang:Workers:Perspective:UnregisteredPerspectiveCleanup</c>.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#perspectives-no-longer-registered</docs>
  public UnregisteredPerspectiveCleanupOptions UnregisteredPerspectiveCleanup { get; set; } = new();

  /// <summary>
  /// #2810, TRANSITIONAL (removed before 1.0): the one-time catch-up pass that rewinds read models applied in an order other
  /// than the replay order. Bound from <c>Whizbang:Workers:Perspective:ReplayOrderCatchUp</c>; declares by default, capped per pass.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
  // Transitional (#2810): remove before 1.0.
  public ReplayOrderCatchUpOptions ReplayOrderCatchUp { get; set; } = new();

  /// <summary>
  /// Whether a collective that did not get its apply lock counts as a failed apply (#964). Default <c>false</c>.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A <see cref="Whizbang.Core.Perspectives.CollectiveApplyLockBusyException"/> means another batch holds the lock
  /// for the same table and scope and this one waited out every bounded wait, renewing its lease through each. By
  /// default that is busy, not failed: no failure is reported, so the count that drives dead-lettering does not move,
  /// and the collective's rows stay to be applied later. Set <c>true</c> to restore the accounting from before, where
  /// a busy lock was reported like any failed apply.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerCollectiveSinkTests.cs:CollectiveSink_BusyApplyLock_IsNotReportedAsAFailure_AndKeepsItsRowAsync</tests>
  public bool CollectiveLockBusyCountsAsFailure { get; set; }

  /// <summary>
  /// How long a collective waits for its predecessor on its ordering key, in seconds (#1003). Default 30; zero or less
  /// applies every collective at once, as before the link existed.
  /// </summary>
  /// <remarks>
  /// A publisher links each keyed collective to the one it sent before it on the key. A receiver that handles the
  /// predecessor's type and has not seen it holds the collective, then applies the two in order when the predecessor
  /// arrives. When the wait runs out it logs a warning, counts it on <c>whizbang.collectives.predecessor_timed_out</c>,
  /// and applies the collective without it. Keep the wait well under <see cref="LeaseSeconds"/>: a held collective's
  /// rows are this instance's only while their lease lasts.
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events#ordering-across-services</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerCollectiveSinkTests.Predecessor.cs:CollectiveSink_Predecessor_WaitDisabled_AppliesAtOnceAsync</tests>
  public int CollectivePredecessorWaitSeconds { get; set; } = 30;

  /// <summary>
  /// Lease duration in seconds.
  /// Perspective cursors claimed will be locked for this duration.
  /// Default: 300 (5 minutes)
  /// </summary>
  public int LeaseSeconds { get; set; } = 300;

  /// <summary>
  /// Grace period before a non-heartbeating instance is abandoned, in seconds (default: 30).
  /// After this, the instance's message leases are released and its stream ownership no longer
  /// blocks other instances from claiming fresh work.
  /// </summary>
  public int AbandonStaleInstanceThresholdSeconds { get; set; } = 30;

  /// <summary>
  /// Keep completed checkpoints for debugging (default: false).
  /// When enabled, completed checkpoints are preserved instead of deleted.
  /// </summary>
  public bool DebugMode { get; set; }

  /// <summary>
  /// Number of partitions for work distribution.
  /// Default: 10000
  /// </summary>
  public int PartitionCount { get; set; } = 10_000;

  /// <summary>
  /// Number of consecutive empty work polls required to trigger OnWorkProcessingIdle callback.
  /// Default: 2
  /// </summary>
  public int IdleThresholdPolls { get; set; } = 2;

  /// <summary>
  /// Number of events to process in a single batch before saving model + checkpoint.
  /// Higher values = fewer database writes but longer transactions.
  /// Lower values = more frequent saves but higher DB overhead.
  /// Default: 100
  /// </summary>
  public int PerspectiveBatchSize { get; set; } = 100;

  /// <summary>
  /// Maximum number of perspective groups to process concurrently within a single batch.
  /// Higher values improve throughput when multiple perspectives/streams have pending work.
  /// Different (streamId, perspectiveName) pairs are independent and can safely run in parallel.
  /// Default: 30
  /// </summary>
  public int MaxConcurrentPerspectives { get; set; } = 30;

  /// <summary>
  /// How the service writes its perspectives' rows (#2246). <see cref="PerspectiveWriteMode.SetBased"/>, the default,
  /// prepares every (stream, perspective) pair of a batch and writes the batch's rows with a few set-based statements
  /// per table; <see cref="PerspectiveWriteMode.PerStream"/> writes each pair on its own, as before set-based writes. A
  /// perspective overrides it with <see cref="PerspectiveWriteModeAttribute"/>; a perspective with no generated runner
  /// is always written per stream. A rebuild in place follows the same mode for each batch of streams it reads (#2522).
  /// </summary>
  /// <docs>fundamentals/perspectives/write-modes#selection</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveWriteModesTests.cs:WorkerOptions_DefaultToSetBasedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBatchedWriteTests.cs:Rebuild_InPlace_OfAServiceThatWritesPerStream_WritesEachRowOnItsOwnAsync</tests>
  public PerspectiveWriteMode WriteMode { get; set; } = PerspectiveWriteMode.SetBased;

  /// <summary>
  /// What the service's perspective rows promise about the order their events were folded in when a writer asks for a
  /// rewind while the worker applies the stream (#2788). <see cref="PerspectiveOrderGuarantee.RepairsAfter"/>, the
  /// default, lets a row show arrival order until the rewind repairs it, at no extra cost;
  /// <see cref="PerspectiveOrderGuarantee.NeverShowsStaleOrder"/> fences every row write by the cursor's generation.
  /// A perspective overrides it with <see cref="PerspectiveOrderGuaranteeAttribute"/>.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveOrderGuaranteeTests.cs:WorkerOptions_DefaultToRepairsAfterAsync</tests>
  public PerspectiveOrderGuarantee OrderGuarantee { get; set; } = PerspectiveOrderGuarantee.RepairsAfter;

  /// <summary>
  /// The bounds of the write-behind model cache (#2247), bound from <c>Whizbang:Workers:Perspective:WriteBehind</c>.
  /// Required (<see cref="PerspectiveWriteBehindOptions.MaxModels"/> and <see cref="PerspectiveWriteBehindOptions.MaxBytes"/>)
  /// whenever any perspective writes behind; the worker does not start without them.
  /// </summary>
  /// <docs>fundamentals/perspectives/write-modes#write-behind</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveWriteBehindOptionsTests.cs</tests>
  public PerspectiveWriteBehindOptions WriteBehind { get; set; } = new();

  /// <summary>
  /// Slice 17: number of parallel consumer loops running on the channel reader. Each loop
  /// independently waits for work, builds a batch, and runs <c>ProcessChannelBatchAsync</c>
  /// (which itself parallelizes per-stream-perspective up to <see cref="MaxConcurrentPerspectives"/>).
  /// Outer × inner gives the steady-state concurrency ceiling. Default 4 (so ~120 concurrent
  /// stream-perspective applies at peak).
  /// <para>
  /// Sized to break the single-consumer batch loop bottleneck observed in a consumer's service where
  /// saga fan-out enqueued perspective work faster than one consumer could drain (draining
  /// at a small fraction of the arrival rate). Set to 1 to restore the pre-slice-17 single-consumer
  /// behavior.
  /// </para>
  /// </summary>
  public int MaxConcurrentDrainConsumers { get; set; } = 4;

  /// <summary>
  /// Maximum number of streams to return per batch from the SQL function.
  /// Controls how many distinct streams are claimed and processed per tick.
  /// Default: 300
  /// </summary>
  public int MaxStreamsPerBatch { get; set; } = 300;

  /// <summary>
  /// Slice 30 — caps the per-stream drain loop introduced to amortize per-drain envelope
  /// overhead (DI scope + LeaseHandle + BackgroundStageDispatch OS thread) across events
  /// that arrive from the transport DURING an in-progress drain. After the first iteration
  /// processes the initially-fetched batch, the loop refetches the stream and runs again if
  /// more events came back; cooldown filters already-processed rows so the next iteration
  /// only runs for genuinely fresh work. The cap bounds latency for streams that receive a
  /// sustained high arrival rate — when hit, the partially-processed remainder is picked up
  /// by ClaimWorker on the next tick. Set to 1 to disable the loop and restore pre-slice-30
  /// single-pass behavior.
  /// <para>
  /// Sized from consumer PERF data: 22 318 single-event drains × ~150 ms envelope cost
  /// dominated the import wall time. Each loop iteration is a single SQL refetch (~5-10 ms)
  /// plus the per-perspective apply path; even at the cap (5) the loop costs at most a few
  /// hundred ms per stream vs the multi-second savings from skipping 5× drain envelopes.
  /// </para>
  /// </summary>
  public int DrainLoopMaxIterations { get; set; } = 5;

  /// <summary>
  /// Slice 30 — minimum batch size that triggers a refetch in the per-stream drain loop.
  /// When the current iteration processed fewer events than this threshold, the loop exits
  /// without refetching to avoid wasting ~5-10 ms of SQL on the steady-state low-arrival
  /// case (single-event drains, which dominated a consumer run: 22 318 of ~30 000 total drains).
  /// Set to 1 to refetch unconditionally; set above <see cref="DrainLoopMaxIterations"/> to
  /// disable the loop entirely (functionally identical to <c>DrainLoopMaxIterations = 1</c>).
  /// </summary>
  public int DrainLoopRefetchMinBatch { get; set; } = 2;

  /// <summary>
  /// Sliding-window batching policy for stream_id signals from the perspective drain
  /// channel: the coalescing window that forms a drain batch. After the first
  /// signal arrives, the worker waits up to
  /// <see cref="SlidingWindowBatcherOptions.SlidingWindow"/> for additional signals
  /// before fetching events — letting more arrivals accumulate so the per-stream
  /// fetch returns a coherent in-order chunk and ONE apply cycle processes everything
  /// pending. Bounded by <see cref="SlidingWindowBatcherOptions.MaxWait"/> and
  /// <see cref="SlidingWindowBatcherOptions.MaxSize"/>. The work channel (legacy
  /// <see cref="PerspectiveWork"/> items) is read in the same WhenAny loop but is
  /// NOT batched — the dedup tests assert per-cycle work-item processing semantics.
  /// </summary>
  /// <remarks>
  /// Defaults: 300 ms debounce / 3 s hard cap / 1000 signal ceiling. Tuned for a consumer's
  /// bulk-import case where a single stream receives ~46
  /// events in rapid succession — without the longer window, each event triggers a
  /// separate apply cycle. With 300 ms the window almost always coalesces all 46
  /// into one apply pass.
  /// </remarks>
  /// <docs>operations/workers/perspective-worker#sliding-window-drain-batching</docs>
  public SlidingWindowBatcherOptions DrainBatcher { get; set; } = new() {
    SlidingWindow = TimeSpan.FromMilliseconds(300),
    MaxWait = TimeSpan.FromSeconds(3),
    MaxSize = 1000,
  };

  /// <summary>
  /// Retry configuration for completion acknowledgement.
  /// Controls exponential backoff for completions left in 'Sent' status without acknowledgement.
  /// </summary>
  public WorkerRetryOptions RetryOptions { get; set; } = new();
}
