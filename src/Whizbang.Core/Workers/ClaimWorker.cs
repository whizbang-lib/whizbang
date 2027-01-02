// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.RunControl;
using Whizbang.Core.Signals;

#pragma warning disable IDE0290  // Allow explicit constructor for optional channel writers

namespace Whizbang.Core.Workers;

/// <summary>
/// The polling worker. The only place that calls <see cref="IWorkCoordinator.ClaimWorkAsync"/>.
/// It claims at least once a second while nothing wakes it, so work whose doorbell was lost waits no longer than that;
/// the wake semaphore lets external producers (NOTIFY listener, local channel writes) interrupt the wait so burst latency
/// stays low. Only failures back off.
/// Distributes claimed work to the existing channel writers.
/// Phase C of work-pump decomposition.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerAttemptAccountingTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerMetricsTests.cs:AClaim_RecordsItsDurationAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerCalmCadenceTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/LostDoorbellIntegrationTests.cs</tests>
public sealed partial class ClaimWorker : BackgroundService, Whizbang.Core.RunControl.IObeysRunPermit, Whizbang.Core.RunControl.IReleasesHeldWork {
  private readonly IServiceScopeFactory _scopeFactory;
  private readonly IServiceInstanceProvider _instanceProvider;
  private readonly IWorkNotificationListener _notificationListener;
  private readonly INotifySignalingGate _signalingGate;
  private readonly IWorkChannelWriter _outboxChannel;
  private readonly IInboxChannelWriter _inboxChannel;
  private readonly IPerspectiveChannelWriter _perspectiveChannel;
  private readonly IPerspectiveDrainChannel _perspectiveDrainChannel;
  private readonly IOutboxDrainChannel _outboxDrainChannel;
  private readonly IInboxDrainChannel _inboxDrainChannel;
  private readonly Whizbang.Core.Priority.PriorityHookChain? _priorityHooks;
  private readonly ClaimWorkerOptions _options;
  private readonly AdaptiveClaimWindow _claimWindow;
  private readonly ClaimCycleReport _cycleReport;
  private readonly ClaimChurnFeedback? _churnFeedback;
  /// <summary>Clock for the claim's own duration (#714); injectable so the latency feedback is testable without waiting.</summary>
  private readonly TimeProvider _time;
  private readonly DatabaseFailureEscalation _databaseFailures;

  /// <summary>The tracker this worker's transient database failures are reported to (#1986).</summary>
  internal DatabaseFailureEscalation DatabaseFailures => _databaseFailures;
  private readonly PerspectiveMetrics? _perspectiveMetrics;
  private readonly AdaptiveOutstandingBudget _outstandingBudget;

  /// <summary>
  /// How stale a settledness reading may be and still admit the idle band at full width. Readings
  /// arrive on the MAINTENANCE cadence (default ten minutes), not the claim's, so this has to
  /// exceed that interval or a quiet service would spend most of its time unable to act on the
  /// last reading it took.
  /// </summary>
  /// <remarks>
  /// Acting on a reading up to this old is safe because the bands share one budget and are walked
  /// most-urgent-first: if the service went busy since the reading, interactive and standard work
  /// takes that budget before the idle band is reached, so the worst a stale "settled" can do is
  /// let idle work use what is left over. A service whose maintenance interval is longer than this
  /// simply never drains on quiet and falls back to the store's time bounds, which is a slower
  /// band, not a stalled one.
  /// </remarks>
  private static readonly TimeSpan _idleSettledReadingMaxAge = TimeSpan.FromMinutes(12);

  /// <summary>Observed inbox rows per claimed stream, smoothed. Converts a row budget into streams.</summary>
  private double _rowsPerStream = 1.0;
  private int _lastOutstanding;

  /// <summary>
  /// Outbox rows this instance held at the last measured claim, or null when nothing has measured
  /// them. Sizes the outbox acquisition bound (#917): a full claim is followed at once by another,
  /// and this reading is what stops that loop leasing more than <see cref="ClaimWorkerOptions.MaxOutstandingOutboxRows"/>.
  /// </summary>
  private long? _lastOutboxOutstanding;

  /// <summary>Set by a claim whose outbox acquisition filled its bound; the loop then claims again without waiting.</summary>
  private bool _claimAgainNow;
  private long _lastDrainTicks;
  private readonly ILogger<ClaimWorker> _logger;
  private readonly IPinnedConnectionPool _pinnedPool;
  private readonly ISignalBus _signalBus;
  private readonly SignalBusLivenessState? _busLiveness;
  private readonly WorkCompletionMeter? _completionMeter;
  private int _doorbellSinceLastClaim;

  /// <summary>
  /// Every new-work doorbell ever rung (#2958). Read before and after a claim, it says whether one rang while the claim
  /// ran: only such a doorbell is kept for the next claim; one that rang before the claim is spent by it.
  /// </summary>
  private long _doorbellsRung;
  private bool _lastClaimWasEmpty;

  /// <summary>The streams in flight the last claim named to <c>claim_work</c> (#3194).</summary>
  private ClaimInFlightStreams _lastClaimInFlight;

  /// <summary>
  /// The streams in flight the last EMPTY claim named (#3218). A claim that then offers only those streams again found
  /// nothing new: it is the stream coming back once its drain ended, not work a doorbell should have announced.
  /// </summary>
  private ClaimInFlightStreams _emptyClaimInFlight;

  /// <summary>
  /// The drain lanes' in-flight streams the last claim was told of, the inbox work channel's dispatches left out (#3314):
  /// a doorbell's claim owes each of them a claim once its drain ends. A dispatch in flight ends in a completion, which
  /// already wakes the loop.
  /// </summary>
  private ClaimInFlightStreams _lastClaimDrainsInFlight;

  private readonly StreamsOwedAClaim _owedOutbox;
  private readonly StreamsOwedAClaim _owedInbox;
  private readonly StreamsOwedAClaim _owedPerspective;
  private ISignalSubscription? _outboxSignalSub;
  private ISignalSubscription? _inboxSignalSub;
  private ISignalSubscription? _perspectiveSignalSub;
  private readonly SemaphoreSlim _wake = new(0, 1);

  // The current repeat-claim spacing nap, when one is in progress. SignalNewWork and a gate
  // transition (either direction) cancel it so a genuinely NEW row, or work that accumulated
  // during a NOTIFY outage, never sits out the nap; completion-feedback wakes
  // (RequestImmediatePoll) deliberately cannot reach it. Null outside the nap window.
  private CancellationTokenSource? _napCts;

  // #2770: set by every nap-interrupting wake (SignalNewWork, a gate transition), cleared as each claim
  // begins. The nap's cancel reaches only a nap that has already published its token, so a wake that
  // lands after the claim began and before the nap starts would otherwise be lost to the nap. The loop
  // re-reads this after publishing the token, and the waker sets it before reading the token: with
  // both writes fenced, at least one side sees the other, so the wake is never lost.
  private int _napInterruptPending;
  private int _consecutiveEmptyPolls;

  /// <summary>
  /// Claims that failed one after another (#3495). Kept apart from the empty ones: an empty claim is followed by another
  /// within a second, and a failing database must not be tried that often.
  /// </summary>
  private int _consecutiveFailures;

  // #665 drain linger: _time.GetTimestamp() of the last claim that found FRESH work. While within
  // NotifyDrainLingerSeconds of it, empty polls run at LINGER_POLL_MS so a doorbell the SQL
  // debounce suppressed is picked up inside the margin. Repeats do not stamp — re-offer
  // damping must not hold the tight cadence open.
  private long _lastFreshWorkTimestamp;
  private int _hasFreshWorkTimestamp;

  // Half the debounce margin (linger 8 s minus SQL window 7 s): the loop can serve a nap AND
  // a wake wait between claims, so the per-wait value must be half the worst-case spacing.
  private const int LINGER_POLL_MS = 500;

  /// <summary>
  /// Identity of the previous claim's work set. A claim that returns exactly what the last one
  /// did is a re-offer, not progress — see the cadence handling in the run loop.
  /// </summary>
  private int _lastWorkSignature;

  /// <summary>True when the most recent claim re-offered the previous claim's work set.</summary>
  private bool _lastClaimWasRepeat;

  /// <summary>First timestamp at which each repeating stream began its current repeat streak (#3194).</summary>
  private readonly Dictionary<Guid, long> _repeatingStreamFirstSeen = [];

  /// <summary>
  /// Set once the work coordinator has been asked for outstanding work and answered that it cannot
  /// measure it. Latched rather than re-probed: a backend either implements the count or it does
  /// not, and retrying it every poll would add a round trip per cycle to say the same thing.
  /// </summary>
  private bool _outstandingUnmeasurable;

  /// <summary>
  /// Whether the outstanding bound is doing anything. Every precondition must hold: the operator
  /// enabled it, drain is measurable, and the store can report what this instance holds. Missing any
  /// one of them means the budget would be sized from a number nobody read — worse than no bound,
  /// because it throttles silently and presents as an unexplained performance problem.
  /// </summary>
  private bool _budgetEngaged =>
    _options.AdaptiveOutstandingBudget && _completionMeter is not null && !_outstandingUnmeasurable;

  /// <summary>The run permit every claim takes a hold of (#2045).</summary>
  public Whizbang.Core.RunControl.WhizbangRunPermit RunPermit { get; }

  /// <summary>The last claim's batch: the streams this instance holds, which the run-control path releases (#2045).</summary>
  private WorkBatch? _lastClaimed;

  /// <summary>Constructor.</summary>
#pragma warning disable S107 // ClaimWorker is the central poller — its channel/option dependencies are unavoidable.
  public ClaimWorker(
    IServiceScopeFactory scopeFactory,
    IServiceInstanceProvider instanceProvider,
    IWorkNotificationListener notificationListener,
    IOptions<ClaimWorkerOptions> options,
    ILogger<ClaimWorker> logger,
    IWorkChannelWriter outboxChannel,
    IInboxChannelWriter inboxChannel,
    IPerspectiveChannelWriter perspectiveChannel,
    IPerspectiveDrainChannel perspectiveDrainChannel,
    IOutboxDrainChannel outboxDrainChannel,
    IInboxDrainChannel inboxDrainChannel,
    INotifySignalingGate signalingGate,
    IPinnedConnectionPool pinnedPool,
    ISignalBus signalBus,
    SignalBusLivenessState? busLiveness = null,
    WorkCompletionMeter? completionMeter = null,
    ClaimChurnFeedback? churnFeedback = null,
    TimeProvider? timeProvider = null,
    // Priority step 1: the batch hooks run over each claim's inbox streams before they reach the drain.
    Whizbang.Core.Priority.PriorityHookChain? priorityHooks = null,
    // #1535: each claim's round trip is recorded as whizbang.perspective.claim.duration.
    PerspectiveMetrics? perspectiveMetrics = null,
    // #1986: when a run of transient database failures escalates to one Error; null takes the defaults.
    DatabaseFailureEscalationOptions? databaseFailureEscalation = null,
    // #2045: the instance's run permit; every claim is a hold of it. A worker built without one is under no run control.
    Whizbang.Core.RunControl.WhizbangRunPermit? runPermit = null) {
    RunPermit = runPermit ?? new Whizbang.Core.RunControl.WhizbangRunPermit();
    _priorityHooks = priorityHooks;
    _perspectiveMetrics = perspectiveMetrics;
#pragma warning restore S107
    ArgumentNullException.ThrowIfNull(scopeFactory);
    _scopeFactory = scopeFactory;
    ArgumentNullException.ThrowIfNull(instanceProvider);
    _instanceProvider = instanceProvider;
    ArgumentNullException.ThrowIfNull(notificationListener);
    _notificationListener = notificationListener;
    _signalingGate = signalingGate;
    _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    _claimWindow = new AdaptiveClaimWindow(
      ceiling: _options.MaxStreamsPerBatch,
      floor: _options.MinStreamsPerBatch,
      additiveStep: _options.ClaimWindowGrowthStep);
    _outstandingBudget = new AdaptiveOutstandingBudget(
      leaseSeconds: _options.LeaseSeconds,
      ceiling: _options.MaxOutstandingInboxRows,
      floor: _options.MinOutstandingInboxRows,
      safetyFactor: _options.OutstandingBudgetSafetyFactor);
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
    _outboxChannel = outboxChannel;
    _inboxChannel = inboxChannel;
    _perspectiveChannel = perspectiveChannel;
    _perspectiveDrainChannel = perspectiveDrainChannel;
    _outboxDrainChannel = outboxDrainChannel;
    _inboxDrainChannel = inboxDrainChannel;
    // #3314: a doorbell whose claim found its stream in flight is answered when that stream's drain ends.
    _owedOutbox = new StreamsOwedAClaim(outboxDrainChannel.IsInFlight, _wakeForDrainEnd);
    _owedInbox = new StreamsOwedAClaim(inboxDrainChannel.IsInFlight, _wakeForDrainEnd);
    _owedPerspective = new StreamsOwedAClaim(perspectiveDrainChannel.IsInFlight, _wakeForDrainEnd);
    outboxDrainChannel.StreamDrained += _owedOutbox.Answer;
    inboxDrainChannel.StreamDrained += _owedInbox.Answer;
    perspectiveDrainChannel.StreamDrained += _owedPerspective.Answer;
    _pinnedPool = pinnedPool;
    _signalBus = signalBus;
    _busLiveness = busLiveness;
    _completionMeter = completionMeter;
    _churnFeedback = churnFeedback;
    _time = timeProvider ?? TimeProvider.System;
    _cycleReport = new ClaimCycleReport(
      repeatStreakThreshold: 8, TimeSpan.FromSeconds(_options.RepeatStallWarningSeconds), _time);
    _databaseFailures = new DatabaseFailureEscalation(
      nameof(ClaimWorker), databaseFailureEscalation ?? new DatabaseFailureEscalationOptions(), _time, logger);

    // F1 unify-now: bus signals for outbox/inbox/perspective work-available replace the raw
    // WorkSignalCategory subscription for those categories. Push transport (NOTIFY) and pull
    // source (5s DB backstop) both raise the typed signal, so ClaimWorker wakes uniformly on
    // either path. The IWorkNotificationListener.OnSignal subscription is preserved for the
    // orphan + deadletter categories that don't have typed signals yet.
    if (_signalBus.IsConfigured) {
      _outboxSignalSub = _signalBus.Subscribe<WorkOutboxAvailableSignal>(_wakeOnSignal);
      _inboxSignalSub = _signalBus.Subscribe<WorkInboxAvailableSignal>(_wakeOnSignal);
      _perspectiveSignalSub = _signalBus.Subscribe<WorkPerspectiveAvailableSignal>(_wakeOnSignal);
    }

    // Subscribe to the listener for orphan+deadletter wake categories (still legacy path) —
    // outbox/inbox/perspective now come via the bus above.
    _notificationListener.OnSignal += _onSignal;

    // Slice 33.6 — pick up the gate's availability transitions so a polling-to-NOTIFY-available
    // recovery immediately polls (any work that accumulated during the unavailable window
    // would otherwise wait for the next backoff tick).
    _signalingGate.OnAvailabilityChanged += _onGateAvailabilityChanged;

    // Wake immediately when a strategy persists new outbox/inbox rows — eliminates the
    // ~250 ms poll-tick lag for the legacy synchronous-store-and-publish path that the
    // removed process_work_batch function used to provide. Must remain attached for the lifetime of the
    // worker; BackgroundService disposal handles cleanup.
    _outboxChannel.OnNewWorkAvailable += SignalNewWork;
    _inboxChannel.OnNewInboxWorkAvailable += SignalNewWork;
  }

  private void _onSignal(WorkSignalCategory category) {
    // OrphanRedistribute reaches the claim worker through the work listener (#2046: the listener hears
    // WorkOrphanedSignal on the bus); a lost orphan doorbell is covered by the backstop poll.
    // Outbox/Inbox/Perspective: post-unify-now they wake via the bus (see ctor
    // _signalBus.Subscribe calls). When the bus isn't wired (legacy DI / tests), fall through
    // to the legacy wake so the pre-unify-now NOTIFY→ClaimWorker regression tests stay green.
    // Perspective matters here: ClaimWorker is the only claimer of perspective streams, and
    // the post-stamp doorbell (migration 117) rings with the 'perspective' payload — dropping
    // it quantizes fenced perspective visibility to the poll cadence.
    if (category is WorkSignalCategory.OrphanRedistribute) {
      RequestImmediatePoll();
      return;
    }
    if (!_signalBus.IsConfigured && category is WorkSignalCategory.Outbox or WorkSignalCategory.Inbox or WorkSignalCategory.Perspective) {
      SignalNewWork();
    }
  }

  private ValueTask _wakeOnSignal<TSignal>(TSignal signal) where TSignal : ISignal {
    _ = signal;
    SignalNewWork();
    return ValueTask.CompletedTask;
  }

  private void _onGateAvailabilityChanged(bool nowAvailable) {
    // Slice 33.6 — on either transition (available → unavailable OR unavailable → available)
    // wake the poll loop immediately. Unavailable→available: drain any work that accumulated
    // during the unavailable window. Available→unavailable: shorten the next wait cycle so
    // we start tight-polling without waiting out the current adaptive backoff.
    //
    // v0.502 — make the catch-up visible. The unavailable→available transition is the
    // moment work might have accumulated during a NOTIFY outage; we want operators to see
    // the catch-up in logs (and the metric below) so the path is observably exercised, not
    // hidden inside the next regular poll. The actual catch-up SQL runs implicitly via the
    // semaphore-wakeup chain: RequestImmediatePoll → _wake.Release → WaitAsync returns →
    // next loop iteration calls _claimOnceAsync → ClaimWorkAsync → claim_orphaned_*.
    if (nowAvailable) {
      var unavailableSince = Interlocked.Exchange(ref _lastUnavailableAtTicks, 0);
      if (unavailableSince > 0) {
        var elapsedMs = (DateTimeOffset.UtcNow.Ticks - unavailableSince) / TimeSpan.TicksPerMillisecond;
        LogReconnectCatchUp(_logger, elapsedMs);
        Interlocked.Increment(ref _reconnectCatchUpCount);
      }
    } else {
      Interlocked.Exchange(ref _lastUnavailableAtTicks, DateTimeOffset.UtcNow.Ticks);
    }
    // Either wait, not just the semaphore: after an empty poll with the gate healthy the loop is
    // in its spacing nap, and a wake that only releases the semaphore lets that nap run out before
    // the catch-up poll. An outage edge is new work in effect — interrupt the nap too.
    _wakeNow();
  }

  // Tracks the wall-clock ticks at which the gate last flipped to unavailable. Used to
  // compute the "unavailable for N ms" duration that gets logged when we transition back
  // to available. 0 means "currently available" or "never been unavailable yet."
  private long _lastUnavailableAtTicks;

  // Observable counter of NOTIFY-reconnect catch-up triggers. Exposed as a property for
  // test inspection and OTEL bridging (see slice B.6).
  private long _reconnectCatchUpCount;

  /// <summary>
  /// Total number of times this worker has executed a catch-up claim after a NOTIFY-gate
  /// availability transition from unavailable → available. Exposed for observability and
  /// regression testing. Resets on process restart.
  /// </summary>
  public long ReconnectCatchUpCount => Interlocked.Read(ref _reconnectCatchUpCount);

  // Whether the worker has logged its startup catch-up. Incremented once per pod lifetime.
  // Exposed via StartupCatchUpCount for regression testing.
  private long _startupCatchUpCount;

  /// <summary>
  /// Whether this worker has run the startup catch-up claim (always exactly <c>1</c> after
  /// the first <see cref="ExecuteAsync"/> iteration; remains <c>0</c> if the worker is
  /// disabled, schema-gated, or perspective-only). Exposed for tests.
  /// </summary>
  public long StartupCatchUpCount => Interlocked.Read(ref _startupCatchUpCount);

  private long _immediateReclaimCount;

  /// <summary>
  /// How many times a full outbox acquisition made the loop claim again without waiting (#917).
  /// Exposed for observability and tests. Resets on process restart.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerAcquisitionBoundsTests.cs:FullOutboxAcquisition_ClaimsAgainWithoutSpacingAsync</tests>
  public long ImmediateReclaimCount => Interlocked.Read(ref _immediateReclaimCount);

  /// <summary>
  /// Observable: the most recent <see cref="WorkBatch"/> distributed by the worker.
  /// Set whenever a tick produces a non-empty batch. Useful for wiring up downstream
  /// consumers in tests.
  /// </summary>
  public event Action<WorkBatch>? OnBatchClaimed;

  /// <summary>
  /// Raised as the loop starts a spacing nap, with its length in milliseconds, once the nap can be cut short by
  /// <see cref="SignalNewWork"/>. The signal a test waits on to know the next claim is being spaced out.
  /// </summary>
  internal event Action<int>? SpacingNapStarted;

  /// <summary>
  /// Raised as the loop starts waiting for a wake, with the wait's timeout in milliseconds. The signal a test reads to
  /// know the loop reached its wait, and how long it would wait without a wake, without waiting on a clock.
  /// </summary>
  internal event Action<int>? WakeWaitStarted;

  /// <summary>
  /// Wake for NEW work (a store-level doorbell or a strategy persisting fresh rows) — as opposed
  /// to <see cref="RequestImmediatePoll"/>, which the system's own completion-feedback traffic
  /// also pulls. The distinction matters to the repeat-claim spacing: completion feedback must
  /// not defeat the spacing (see ClaimWorkerReemissionBackoffTests), but a genuinely new row
  /// must not sit out the spacing nap either.
  /// </summary>
  public void SignalNewWork() {
    Interlocked.Increment(ref _doorbellsRung);
    Volatile.Write(ref _doorbellSinceLastClaim, 1);
    _wakeNow();
  }

  /// <summary>
  /// Wakes the loop from EITHER wait: releases the semaphore and cancels a spacing nap in progress.
  /// New-work signals and gate transitions use this; completion-feedback wakes deliberately do not
  /// (see <see cref="RequestImmediatePoll"/>), so a burst of completions cannot turn the nap into a
  /// tight loop.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerGateCadenceTests.cs:GateFlipsToAvailable_TriggersImmediatePollAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerGateCadenceTests.cs:GateFlipsToAvailableWhileClaimIsInFlight_StillWakesTheLoopAsync</tests>
  private void _wakeNow() {
    RequestImmediatePoll();
    Interlocked.Exchange(ref _napInterruptPending, 1);
    CancelNapIgnoringDisposal(Volatile.Read(ref _napCts));
  }

  /// <summary>
  /// Cancels the spacing nap, treating a nap that has already ended as nothing to do.
  /// </summary>
  /// <remarks>
  /// Internal and static rather than inline so the already-disposed answer can be asserted: the
  /// loop disposes each nap source as the nap ends, so reaching the disposed case needs a waker
  /// to land in the window between the volatile read and the cancel, which no test can schedule.
  /// Swallowing it is correct rather than merely convenient — the permit released just above is
  /// what actually wakes the loop, so a nap that has already ended needs no cancel, and throwing
  /// here would propagate out of a notification callback.
  /// </remarks>
  internal static void CancelNapIgnoringDisposal(CancellationTokenSource? nap) {
    try {
      nap?.Cancel();
    } catch (ObjectDisposedException) {
      // The nap ended between the read and the cancel — the permit above covers the wake.
    }
  }

  /// <summary>How many times a drain's end woke the loop for a doorbell whose claim passed its stream over (#3314).</summary>
  internal int DrainEndWakes => Volatile.Read(ref _drainEndWakes);

  private int _drainEndWakes;

  /// <summary>
  /// Wakes the loop for a doorbell whose claim passed a stream over while its drain was in flight, now that the drain has
  /// ended (#3314). The doorbell announced new work, so the wake reaches a spacing nap as a doorbell does.
  /// </summary>
  private void _wakeForDrainEnd() {
    Interlocked.Increment(ref _drainEndWakes);
    _wakeNow();
  }

  /// <summary>External wake — call from notification listener or local channel writer.</summary>
  public void RequestImmediatePoll() {
    if (_wake.CurrentCount == 0) {
      try { _wake.Release(); } catch (SemaphoreFullException) { /* already pending */ }
    }
  }

  /// <inheritdoc />
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Startup is a sequence of preconditions that each have their own reason to skip or stop (the adaptive budget report, the killswitch, instance registration, perspective-only mode), and the poll loop then adapts its cadence on four signals: the startup catch-up, the doorbell, a repeat claim and the drain linger. Every branch carries the comment explaining the policy it implements, and moving them apart would separate each policy from the loop that applies it.")]
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    LogStarted(_logger, _options.PollingIntervalMilliseconds, _options.PollingMaxIntervalMilliseconds, _instanceProvider.InstanceId);

    // Say at startup whether the bound is on, and if not, exactly which precondition is missing.
    // Store measurability is only knowable after the first claim, so a coordinator that cannot
    // report outstanding work logs its own line then (EventId 14) rather than being guessed at here.
    if (!_options.AdaptiveOutstandingBudget) {
      LogOutstandingBudgetInactive(_logger, "disabled via AdaptiveOutstandingBudget");
    } else if (_completionMeter is null) {
      LogOutstandingBudgetInactive(_logger, "no WorkCompletionMeter registered, so drain is unmeasurable");
    } else {
      LogOutstandingBudgetActive(
        _logger,
        _options.MinOutstandingInboxRows,
        _options.MaxOutstandingInboxRows,
        _options.LeaseSeconds,
        _options.OutstandingBudgetSafetyFactor);
    }

    // Killswitch: ops can disable this worker via ClaimWorkerOptions.Enabled = false
    // (e.g., maintenance window, isolating a misbehaving instance) without removing the
    // registration from DI.
    if (!_options.Enabled) {
      LogDisabled(_logger);
      try {
        await Task.Delay(Timeout.InfiniteTimeSpan, _time, stoppingToken);
      } catch (OperationCanceledException) {
        // expected on shutdown
      }
      return;
    }

    // Hold off on any SQL until the schema is provisioned. The driver's initializer
    // (WhizbangDatabaseInitializerService) signals the gate after migrations succeed.
    // This decouples worker startup from hosted-service registration order — even if
    // this worker's StartAsync runs before the initializer, we still wait here.

    // Register the instance in wh_service_instances before the first claim_work call.
    // HeartbeatWorker performs the UPSERT but ticks on its own cadence, so without this the
    // registry would briefly carry no row for this pod — which skews peers' rank denominators
    // and delays instance-lifecycle signals. This is an optimization, not a correctness
    // requirement: a claim that finds the row missing or stale says so, and the claim loop
    // registers again right after it (#1226), so a missed or failed registration here is put
    // back after the first claim. Failures are non-fatal.
    try {
      await _initialHeartbeatAsync(stoppingToken);
    } catch (OperationCanceledException) {
      return;
    } catch (Exception ex) {
      LogInitialHeartbeatFailed(_logger, ex);
    }

    // PerspectiveOnly mode: another poller is the sole claimer, so this worker claims nothing
    // and idles until shutdown. The mode was added for the legacy WorkCoordinatorPublisherWorker,
    // whose process_work_batch call (both since removed) ran the event-store chain over orphan
    // rows; a second claim_work caller would lease those rows first.
    if (_options.PerspectiveOnly) {
      try {
        await Task.Delay(Timeout.InfiniteTimeSpan, _time, stoppingToken);
      } catch (OperationCanceledException) {
        // expected on shutdown
      }
      LogStopped(_logger);
      return;
    }

    // v0.502 slice B.2 — the first claim is implicitly a startup catch-up: any work that
    // was sitting in wh_*box / wh_perspective_events before this pod started (orphaned by
    // a previously-crashed pod, scheduled retries that elapsed during downtime, etc.) gets
    // discovered on the first call. Log + counter for observability so operators can verify
    // the pod actually drained pre-existing state.
    var startupCatchUpFired = false;
    while (!stoppingToken.IsCancellationRequested) {
      try {
        // #2045: no claim while the run permit is closed, and the claim and its hand-off are a hold the run-control path
        // waits for. A stopped permit cancels the wait and ends the loop below.
        using var hold = await RunPermit.EnterAsync(stoppingToken);
        // A wake before this claim is served by it; only one that lands from here on must cut the next nap.
        Interlocked.Exchange(ref _napInterruptPending, 0);
        // #2958: which doorbells ring while this claim runs. One that rang before it is spent by it, whatever it finds;
        // only one that rings during it can have raced past it, and only that one is kept for the next claim (below).
        var doorbellsBeforeClaim = Volatile.Read(ref _doorbellsRung);
        var batch = await _claimOnceAsync(stoppingToken);
        Volatile.Write(ref _lastClaimed, batch);
        // The claim reached the database and came back: whatever run of failures came before has ended.
        _databaseFailures.Succeeded();
        _consecutiveFailures = 0;
        var hadWork = batch.OutboxWork.Count > 0
                   || batch.InboxWork.Count > 0
                   || batch.PerspectiveStreamIds.Count > 0
                   || batch.OutboxStreamIds.Count > 0
                   || batch.InboxStreamIds.Count > 0;

        if (!startupCatchUpFired) {
          startupCatchUpFired = true;
          var picked = batch.OutboxStreamIds.Count + batch.InboxStreamIds.Count
                     + batch.PerspectiveStreamIds.Count + batch.OutboxWork.Count + batch.InboxWork.Count;
          LogStartupCatchUp(_logger, picked);
          Interlocked.Increment(ref _startupCatchUpCount);
        }

        // A claim that returns exactly the previous claim's work set is a RE-OFFER, not
        // progress. claim_work's eligible CTEs match every leased-but-uncompleted row
        // (instance_id = me AND lease_expiry > NOW() AND processed_at IS NULL), so a row that
        // is leased and awaiting its completion flush is re-emitted on every poll — by design,
        // because the in-memory in-flight filter that used to suppress it proved unrecoverable
        // (see _distributeAsync); since #3194 only a stream whose drain is in flight is held back, and
        // only until its marker lapses (#3218). Treating "non-empty" as "there was work" therefore pins the
        // empty-poll streak at zero forever: the backoff never engages and the loop re-claims as
        // fast as the database can answer, a rate set by query latency rather than by workload.
        //
        // So a repeat counts toward the idle streak for CADENCE purposes only. Emission is
        // deliberately left untouched — every stream_id is still distributed on every cycle, so
        // nothing can wedge waiting on a suppressed emit. Only the wait adapts.
        var signature = _workSignature(batch);
        // #917: an outbox acquisition that filled its bound took NEW rows, whatever stream ids they
        // share with the last claim, so it is progress and never a re-offer. Claiming again at once is
        // safe only while holdings are measured: the bound is then sized from them, and it falls to
        // zero (no longer full) when the instance holds its ceiling. Unmeasured, the loop keeps its
        // cadence rather than lease without limit.
        var outboxFull = batch.OutboxAcquisitionFull && _lastOutboxOutstanding.HasValue;
        _claimAgainNow = outboxFull;
        _lastClaimWasRepeat = hadWork && signature == _lastWorkSignature && !outboxFull;

        // A sustained run of repeats means rows are leased to this instance and are NOT completing,
        // so the backlog cannot drain even though the process is healthy and polling. From outside
        // that is indistinguishable from an idle service — modest CPU, no errors, no restarts — so
        // nothing reports it today. See ClaimCycleReport.
        var repeatDetails = _buildRepeatDetails(batch, hadWork, _lastClaimWasRepeat);
        _cycleReport.Record(hadWork, _lastClaimWasRepeat, _logger, repeatDetails);
        _lastWorkSignature = signature;

        // Doorbell-liveness accounting (issue #505): on the empty→non-empty edge the store
        // guarantees a doorbell rings, so FRESH work discovered there by a plain poll — while the
        // gate believes NOTIFY is healthy — means doorbells are being dropped somewhere between
        // pg_notify and this worker. The flag is consumed per claim; a doorbell-preceded discovery
        // resets the streak. Startup catch-up never counts: it requires a previously-observed
        // empty claim, and _lastClaimWasEmpty starts false.
        var doorbellRang = Interlocked.Exchange(ref _doorbellSinceLastClaim, 0) == 1;
        // #3314: the doorbell that brought this claim may be for a stream the claim passed over because its drain is in
        // flight, and that drain may have read the stream before the doorbell's work was visible. Each such stream is owed
        // a claim when its drain ends; nothing else would run one.
        if (doorbellRang) {
          _owedOutbox.Owe(_lastClaimDrainsInFlight.Outbox);
          _owedInbox.Owe(_lastClaimDrainsInFlight.Inbox);
          _owedPerspective.Owe(_lastClaimDrainsInFlight.Perspective);
        }
        var rangDuringClaim = Volatile.Read(ref _doorbellsRung) != doorbellsBeforeClaim;
        // A doorbell that lands DURING an empty claim raced past the claim it was meant to cause:
        // an empty batch cannot have served it. Consuming it here would both charge the NEXT
        // discovery as a missed doorbell and let the idle spacing below nap through a genuinely
        // fresh row (SignalNewWork's cancel only reaches a nap that has already registered its
        // token). Put it back so the next cycle sees it — for the spacing skip and for liveness.
        // A REPEAT claim is the same case: it re-offered only what this instance already held, so it
        // cannot have served new work either, and consuming the doorbell there made the new work wait
        // out the whole repeat spacing (up to PollingMaxIntervalMilliseconds). Liveness is unchanged:
        // it reads the doorbell only on a fresh claim after an empty one, so a doorbell put back here is
        // credited to the next such claim, the one it caused. Completion-feedback wakes
        // (RequestImmediatePoll) never set the flag, so they still cannot shorten the spacing (#635).
        // #2958: only a doorbell that rang DURING this claim is put back. One that rang before it brought this claim and
        // is spent by it: putting it back after every repeat kept one ring alive through a whole streak of repeats, so
        // none was spaced and a service re-claimed many times a second on its own drains' wakes.
        if ((!hadWork || _lastClaimWasRepeat) && rangDuringClaim) {
          Volatile.Write(ref _doorbellSinceLastClaim, 1);
        }
        // #3218: a claim is empty when every stream the instance holds is in flight, and the claim after the drains end
        // offers those streams again. That return is no discovery and rings no doorbell, so it is not judged; a claim that
        // also found a stream not in flight then is judged as before.
        if (_busLiveness is not null && _lastClaimWasEmpty && hadWork && !_lastClaimWasRepeat
            && !_emptyClaimInFlight.OnlyReoffers(batch)
            && _signalingGate.IsAvailable) {
          if (doorbellRang) {
            _busLiveness.RecordDoorbellWake();
          } else if (!_withinDrainLinger()) {
            // Inside the linger a poll-discovered edge is the SQL debounce working as
            // designed (the doorbell was deliberately suppressed) — recording it would
            // flag the debounce itself as a NOTIFY outage.
            _busLiveness.RecordMissedDoorbell();
          }
        }
        _lastClaimWasEmpty = !hadWork;
        if (!hadWork) {
          _emptyClaimInFlight = _lastClaimInFlight;
        }

        if (hadWork) {
          if (_lastClaimWasRepeat) {
            Interlocked.Increment(ref _consecutiveEmptyPolls);
            // A sustained re-offer with idle consumers is the #724 livelock: the rows are leased to
            // this instance, nothing is draining them, and nobody else may touch them while this
            // instance heartbeats. Give back what has not been started. Emission below is untouched,
            // so anything a consumer IS working on keeps flowing.
            await _releaseUnstartedIfStuckAsync(batch, stoppingToken);
          } else {
            _consecutiveEmptyPolls = 0;
            _releasedThisStreak = false;
            _inboxConsumersIdleSince = null;
            _perspectiveConsumersIdleSince = null;
            Volatile.Write(ref _lastFreshWorkTimestamp, _time.GetTimestamp());
            Volatile.Write(ref _hasFreshWorkTimestamp, 1);
          }
          await _distributeAsync(batch, stoppingToken);
          OnBatchClaimed?.Invoke(batch);
        } else {
          Interlocked.Increment(ref _consecutiveEmptyPolls);
        }
      } catch (OperationCanceledException) {
        break;
      } catch (Exception ex) {
        // A deadlock, a canceled statement or a dropped connection inside one claim says something
        // about the database at that moment, not about this loop; the shared classifier names it so
        // an operator can tell a passing failure from a defect. This loop already had a cadence of
        // its own, so it reports and lets the empty-poll backoff below carry the waiting.
        WorkerLoopRecovery.Report(ex,
          (transient, cause) => {
            LogTransientFailure(_logger, transient.Reason, transient.SqlStateOrNone, cause);
            _databaseFailures.Failed(transient);
          },
          cause => LogError(_logger, cause));
        _consecutiveFailures++;
        _claimAgainNow = false;
      }

      // #917: a full outbox acquisition is proof there is more work, so claim again as soon as the
      // batch is handed off instead of waiting out a spacing nap or a poll interval. A backlog that
      // was inserted before the loop reached it rings no further doorbells, so without this the loop
      // took one bounded batch per interval. The acquisition bound (sized from what this instance
      // holds) is what ends the run of immediate claims.
      if (_claimAgainNow) {
        Interlocked.Increment(ref _immediateReclaimCount);
        continue;
      }

      // The pause before the next claim. Doorbells cut it short; nothing else makes the loop claim sooner, and nothing but a
      // failure makes it claim later than the claim interval (#3495). Doorbells can be lost, and some work rings none at
      // all (a lease that ran out, work with no owner), so this is what bounds how long work waits. Inside the drain
      // linger (#665) the wait is the linger cadence (#2958): the linger is a tail of real polls after work.
      try {
        // A pending wake permit short-circuits both waits below, and the system's own completion
        // traffic keeps setting one: publishes complete, completions signal, the permit is
        // released, and the loop re-enters immediately — even when the claim is only re-offering
        // work it already emitted. That feedback path is why the spin rate tracks query latency
        // rather than workload, and why an almost-empty store sustains it as readily as a large
        // one. When the last claim was a pure re-offer, space the next one out BEFORE waiting on
        // the permit. New work stays responsive: it sets the permit during this delay, so the
        // wait below returns immediately and the added latency is bounded by the delay itself.
        // #635: a pure-EMPTY claim spaces out exactly like a re-offer, but only while the
        // signaling gate reports NOTIFY healthy — the doorbell will announce new work, so the
        // permit-per-completion feedback that keeps short-circuiting the wait below must not set
        // the idle cadence. Measured before this: ~27 claim cycles/sec fleet-wide on a deployment
        // with zero application traffic, each cycle a rank + claim + outstanding-count round trip.
        // When the gate is unavailable (or absent), idle polling stays tight, because polling is
        // then the only way work is discovered at all.
        // A doorbell that rang between the claim above and this point must skip the nap outright:
        // SignalNewWork's cancel only reaches a nap that has already registered its token, so
        // without this check a doorbell in that window would wait out the full floor. The flag is
        // not consumed here — the next claim's liveness accounting still reads it.
        // #3495: a claim that failed is spaced out whatever else is pending: it kept its doorbell, and answering that at
        // once would turn a failing database into a busy loop. A doorbell that rings from here on still cuts the nap.
        var doorbellPending = Volatile.Read(ref _doorbellSinceLastClaim) == 1;
        var failed = _consecutiveFailures > 0;
        var spaceOut = failed
          || (!doorbellPending
            && (_lastClaimWasRepeat
              || (Volatile.Read(ref _consecutiveEmptyPolls) > 0 && _signalingGate.IsAvailable)));
        var pauseStarted = _time.GetTimestamp();
        if (spaceOut) {
          var floorMs = failed
            ? _failureBackoffMs()
            : Math.Min(_computeAdaptivePollWaitMs(), _options.PollingMaxIntervalMilliseconds);
          if (floorMs > 0) {
            // Interruptible nap: a NEW-WORK doorbell (SignalNewWork) cancels it so a fresh row
            // proceeds straight to the wake wait below, where the permit the doorbell released
            // is already pending. Completion-feedback wakes cannot reach this token — letting
            // them would reintroduce the re-offer spin loop this spacing exists to damp.
            using var napCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            Interlocked.Exchange(ref _napCts, napCts);
            // #2770: a wake that landed after the claim began read no nap token to cancel. Its flag is
            // set; honor it here, so the nap ends at once and the wait below takes the pending permit.
            if (Volatile.Read(ref _napInterruptPending) == 1) {
              await napCts.CancelAsync();
            }
            SpacingNapStarted?.Invoke(floorMs);
            try {
              await Task.Delay(TimeSpan.FromMilliseconds(floorMs), _time, napCts.Token);
            } catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) {
              // Nap cut short by new work — fall through to the wake wait.
            } finally {
              Volatile.Write(ref _napCts, null);
            }
          }
        }
        // #3495: the nap above is part of the pause, not added to it: what follows waits only for what is left of it.
        if (failed) {
          await _waitForWakeAsync(_leftOf(_failureBackoffMs(), pauseStarted), stoppingToken);
        } else if (_signalBus.IsConfigured) {
          var wakeWaitMs = _claimIntervalMs is { } interval ? _leftOf(interval, pauseStarted) : _options.PollingMaxIntervalMilliseconds;
          // #2958, restoring #665: inside the drain linger the wake wait is the linger cadence, so the loop really
          // polls while producers may be suppressing doorbells toward it (its watermark is fresh). Waiting out the claim
          // interval here let a suppressed doorbell's work sit longer than the linger promises. A repeat claim does not
          // linger (the nap above damps re-offer spin), and the cap stays the longest wait, never the shortest.
          if (_lingerPolls) {
            wakeWaitMs = Math.Min(LINGER_POLL_MS, _options.PollingMaxIntervalMilliseconds);
          }
          await _waitForWakeAsync(wakeWaitMs, stoppingToken);
        } else {
          var adaptiveWaitMs = _computeAdaptivePollWaitMs();
          await _waitForWakeAsync(
            _claimIntervalMs is not null && !_lingerPolls ? _leftOf(adaptiveWaitMs, pauseStarted) : adaptiveWaitMs, stoppingToken);
        }
      } catch (OperationCanceledException) {
        break;
      }
    }

    LogStopped(_logger);
  }

  /// <summary>
  /// Waits for a wake permit on <see cref="_wake"/> bounded by <paramref name="waitMs"/> on <see cref="_time"/>,
  /// canceling the internal wait token on timeout so no waiter stays parked on the semaphore.
  /// </summary>
  /// <remarks>With nothing left to wait it only takes a permit that is already there, so a wake the nap outlasted is spent.</remarks>
  private async Task _waitForWakeAsync(int waitMs, CancellationToken stoppingToken) {
    WakeWaitStarted?.Invoke(waitMs);
    if (waitMs <= 0) {
      _ = await _wake.WaitAsync(0, stoppingToken);
      return;
    }
    using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(waitMs), _time);
    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, timeoutCts.Token);
    try {
      await _wake.WaitAsync(linkedCts.Token);
    } catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) {
      // Timeout on _time elapsed before a wake permit arrived.
    }
  }

  private async Task _distributeAsync(WorkBatch batch, CancellationToken ct) {
    // #2551: each category is handed on in the order the claim returned it, never re-sorted by id. A claimed item is a
    // signal that its stream has work; the drain fetches the stream's rows in stream order (StreamOrder).
    foreach (var ow in batch.OutboxWork) {
      await _outboxChannel.WriteAsync(ow, ct);
    }
    // The claim already charged an attempt against every row here. If this loop is cut short —
    // shutdown, a full channel, a faulting writer — the rows never handed off have spent an
    // attempt for a dispatch that never happened, and will spend another on every future claim
    // until they dead-letter as MaxAttemptsExceeded having never reached a receptor. Hand them
    // back instead: the refund is only ever taken by a worker that KNOWS it did not dispatch,
    // so a process that dies here still (correctly) leaves its charge standing.
    // Skip rows already in flight. claim_work re-emits every row still leased to this instance and
    // unprocessed on EVERY poll, so without this the same row is queued again each cycle —
    // duplicate copies of work already being dispatched.
    //
    // Safe ONLY because in-flight entries now age out. An earlier IsInFlight write-time filter on
    // this path proved unrecoverable in production: a flag stranded by a hung or canceled task
    // made this worker discard that row's emits forever, and only restarting the process cleared
    // it. With ageing, a stranded flag stops mattering once the lease has lapsed — the row becomes
    // eligible again on its own, so the failure is self-healing rather than permanent.
    var ordered = batch.InboxWork
      .Where(w => !_inboxChannel.IsInFlight(w.MessageId))
      .ToList();
    var handedOff = 0;
    try {
      for (; handedOff < ordered.Count; handedOff++) {
        await _inboxChannel.WriteAsync(ordered[handedOff], ct);
      }
    } finally {
      // Only rows THIS loop failed to deliver are refunded. A row filtered out above was handed
      // off on an earlier poll and is being processed — refunding it would credit an attempt for
      // work that is genuinely in progress.
      if (handedOff < ordered.Count) {
        await _releaseUndispatchedAsync([.. ordered.Skip(handedOff).Select(w => w.MessageId)]);
      }
    }
    foreach (var pw in batch.PerspectiveWork) {
      await _perspectiveChannel.WriteAsync(pw, ct);
    }
    // Per-stream-drain emit: signal the drainer workers with stream_ids. The coordinator
    // populates WorkBatch.OutboxStreamIds / InboxStreamIds / PerspectiveStreamIds for us —
    // we just forward every stream_id the claim returned. We deliberately do NOT consult IsInFlight
    // here — Phase H step 6 slice 5 / Part B introduced an IsInFlight write-time filter that
    // turned out to be unrecoverable in production: a drain task that hung past its try/finally
    // (or crashed before MarkDrained ran, or got canceled mid-`_drainStreamInnerAsync`) left
    // the in-memory flag stuck forever, and ClaimWorker silently discarded every subsequent
    // claim_work emit for that stream. Observed in production — thousands of inbox rows leased to a
    // healthy instance with zero drain progress; only restart unstuck them.
    //
    // #3194 moved the in-flight test into the claim itself: _claimOnceAsync names the streams in flight
    // and claim_work does not re-offer them. What keeps that recoverable is the markers' age (#3218):
    // a marker no drain refreshes or clears lapses after ClaimWorkerOptions.InFlightDrainMaxAgeSeconds
    // (default 120 s), and the stream is re-offered on the next claim, so a hung drain stalls its stream
    // for at most that long, never for the life of the process. Every leased row whose stream is not in
    // flight is still re-offered on every poll, and the drainer's session-local seen-set + idempotent
    // fetch_*_batch (filters processed_at IS NULL) keep a duplicate write harmless.
    foreach (var streamId in batch.PerspectiveStreamIds) {
      await _perspectiveDrainChannel.WriteAsync(streamId, ct);
    }
    foreach (var sid in batch.OutboxStreamIds) {
      await _outboxDrainChannel.WriteAsync(sid, ct);
    }
    foreach (var sid in _orderForDispatch(batch)) {
      await _inboxDrainChannel.WriteAsync(sid, ct);
    }
  }

  /// <summary>
  /// The order the claim's inbox streams reach the drain (priority step 1): the claim's own bucket order, unless
  /// batch hooks are registered, in which case each stream's folded number (most urgent row, oldest arrival, rows
  /// in the batch) is offered to the hooks and the streams are handed over by the adjusted number, stable within
  /// equal numbers. A hook sets a stream's number, never a row's position, so per-stream order holds.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Priority/ClaimWorkerPriorityBatchHookTests.cs</tests>
  private List<Guid> _orderForDispatch(WorkBatch batch) {
    if ((_priorityHooks?.IsEmpty ?? true) || batch.InboxStreams.Count == 0) {
      return batch.InboxStreamIds;
    }
    var now = _time.GetUtcNow();
    var entries = batch.InboxStreams
      .Select(s => new Whizbang.Core.Priority.PriorityBatchEntry(
        s.StreamId, s.FoldedPriority, s.OldestReceivedAt is { } oldest ? now - oldest : TimeSpan.Zero, s.PendingRows))
      .ToList();
    var adjusted = new Dictionary<Guid, int>(entries.Count);
    foreach (var entry in entries) {
      adjusted[entry.StreamId] = _priorityHooks.Adjust(entry, entries);
    }
    return [.. batch.InboxStreamIds
      .Select((id, index) => (Id: id, Number: adjusted.TryGetValue(id, out var n) ? n : Whizbang.Core.Priority.WorkPriority.STANDARD, Index: index))
      .OrderBy(x => x.Number).ThenBy(x => x.Index)
      .Select(x => x.Id)];
  }

  /// <summary>
  /// Hands claimed-but-undispatched inbox rows back, refunding the attempt the claim charged.
  /// </summary>
  /// <remarks>
  /// Deliberately does NOT take the caller's cancellation token: this runs on the shutdown path,
  /// where that token is already canceled. Using it would skip the release precisely when it
  /// matters most and leave the rows to burn their budget. Failures are swallowed and logged — a
  /// release that does not happen costs an attempt, which is strictly better than a shutdown that
  /// throws.
  /// </remarks>
  private async Task _releaseUndispatchedAsync(List<Guid> messageIds) {
    // No empty-guard here: the sole call site only fires when rows were left undelivered, and
    // ReleaseUnprocessedInboxAsync already returns 0 without opening a connection for an empty list
    // (locked by Coordinator_ReleaseUnprocessedInbox_EmptyList_IsANoOpAsync).
    try {
      using var scope = _scopeFactory.CreateScope();
      var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      var released = await coordinator.ReleaseUnprocessedInboxAsync(
        _instanceProvider.InstanceId, messageIds, CancellationToken.None);
      LogReleasedUndispatched(_logger, released, messageIds.Count);
    } catch (Exception ex) {
      LogReleaseUndispatchedFailed(_logger, ex, messageIds.Count);
    }
  }

  /// <summary>Feeds the drain rate that sizes the outstanding budget.</summary>
  /// <remarks>
  /// Deliberately conservative: this counts only the NET decrease in outstanding work between
  /// samples, so work arriving in the same interval masks some completions and the measured rate
  /// comes out low. That understates capacity and therefore sizes the budget smaller — the safe
  /// direction to be wrong in, since the failure being prevented is holding too much.
  /// </remarks>
  /// <summary>Own-residue claims that must come back without inbox work before stealing is allowed (#725).</summary>
  internal const int STEAL_AFTER_EMPTY_CLAIMS = 2;

  /// <summary>
  /// How long an instance's consumers of a kind must have been idle, while the claim kept re-offering the same work set,
  /// before the leased-but-unstarted rows of that kind are released (#724, #2958).
  /// </summary>
  /// <remarks>
  /// Measured in time, never in claims: claims are as frequent as the loop's wakes, and counted in claims the release
  /// fired on ordinary drain latency (a stream waits its turn, or is applied, for half a second to a dozen seconds). Thirty
  /// seconds is well past that and a tenth of the default lease.
  /// </remarks>
  internal static readonly TimeSpan ReleaseUnstartedAfterIdle = TimeSpan.FromSeconds(30);

  // #724, #2958: since when each kind's consumers have been idle while the claim re-offered the same work set; null while
  // they are busy, or since the last claim that made progress.
  private long? _inboxConsumersIdleSince;
  private long? _perspectiveConsumersIdleSince;

  private int _consecutiveInboxEmptyClaims;

  /// <summary>True once the #724 release has fired for the current repeat streak; a productive claim clears it.</summary>
  private bool _releasedThisStreak;

  /// <summary>
  /// The row bound for inbox acquisition this cycle (#714). Headroom when the budget governs, else
  /// the stream window scaled by the running rows-per-stream estimate, never past the outstanding
  /// ceiling, never below one.
  /// </summary>
  private int _acquireRowBound(int maxStreams) {
    double rows = _budgetEngaged
      ? _outstandingBudget.Headroom(_lastOutstanding)
      : maxStreams * Math.Max(1.0, _rowsPerStream);
    var bounded = Math.Min(rows, _options.MaxOutstandingInboxRows);
    return (int)Math.Max(1, Math.Min(int.MaxValue, Math.Ceiling(bounded)));
  }

  /// <summary>
  /// The row bound for outbox acquisition this cycle (#917): the configured batch, narrowed to the
  /// headroom under <see cref="ClaimWorkerOptions.MaxOutstandingOutboxRows"/> once holdings have been
  /// measured. Zero while the instance holds its ceiling, so the claim only re-offers. Null when the
  /// option is off, which leaves the store's previous bound (the stream window) in force.
  /// </summary>
  private int? _outboxAcquireRowBound() {
    if (_options.MaxOutboxRowsPerBatch <= 0) {
      return null;
    }
    if (_lastOutboxOutstanding is not long held) {
      return _options.MaxOutboxRowsPerBatch;
    }
    var headroom = Math.Max(0L, _options.MaxOutstandingOutboxRows - held);
    return (int)Math.Min(_options.MaxOutboxRowsPerBatch, headroom);
  }

  /// <summary>
  /// True while the perspective drain channel holds more stream ids than the configured cap (#719).
  /// A channel that cannot count reports false, so a store without the cap behaves as before.
  /// </summary>
  private bool _perspectiveDrainBacklogAboveCap() {
    if (_options.MaxPerspectiveDrainBacklog <= 0) {
      return false;
    }
    var reader = _perspectiveDrainChannel.Reader;
    return reader.CanCount && reader.Count > _options.MaxPerspectiveDrainBacklog;
  }

  /// <summary>
  /// The #724 release: when this loop keeps re-offering the same work set while the consumers of a kind have been idle for
  /// <see cref="ReleaseUnstartedAfterIdle"/>, the rows of that kind it leased but never started are given back so a sibling
  /// can take them. Streams whose drain has begun are never released, and nothing is released with ownership by map. The
  /// store does the row selection; this only names the streams.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A stuck instance looks idle from outside, and today nothing else can act: siblings cannot take
  /// work from a heartbeating instance (by design, #722), so the instance itself has to let go of
  /// what it is not working on. The release is scoped to this instance's own leases, refunds the
  /// attempt the claim charged, and ends its ownership of the released streams, owner included (#2545).
  /// One release per streak; the streak resets on any productive claim.
  /// </para>
  /// <para>
  /// Who takes a released stream next is the partition assignment's answer, not this release's (the
  /// published assignment, or the claim's own ranking while none is published). An inbox stream goes to
  /// the instance its partition is assigned to, or to an idle sibling allowed to steal (#725). A
  /// perspective stream goes to the instance its partition is assigned to and nothing steals it, so a
  /// stream of a partition assigned to this instance comes back to it, with its attempt refunded.
  /// </para>
  /// <para>
  /// #2958: the release waits for what #724 asked for, idle consumers, measured in time. Inbox consumers are idle while no
  /// inbox stream is draining and the inbox working set holds no row; perspective consumers while no perspective stream is
  /// draining. A busy consumer means the held streams are queued behind its work, not stuck. With ownership by map only a
  /// partition's owner may take its rows, which is the releaser, so a release would hand them straight back and charge
  /// their attempts again: it never runs there.
  /// </para>
  /// </remarks>
  private async Task _releaseUnstartedIfStuckAsync(WorkBatch batch, CancellationToken ct) {
    // A map-mode claim carries the epochs of its streams' partitions.
    if (batch.StreamEpochs.Count > 0) {
      return;
    }
    var inboxIdle = _idleLongEnough(ref _inboxConsumersIdleSince,
      busy: _inboxDrainChannel.InFlightStreams.Any() || _inboxChannel.HeldPayloadBytes > 0);
    var perspectiveIdle = _idleLongEnough(ref _perspectiveConsumersIdleSince,
      busy: _perspectiveDrainChannel.InFlightStreams.Any());
    if (_releasedThisStreak || !(inboxIdle || perspectiveIdle)) {
      return;
    }
    _releasedThisStreak = true;

    var streak = _cycleReport.CurrentRepeatStreak;
    List<Guid> inboxStreams = inboxIdle ? _notInFlight(batch.InboxStreamIds, _inboxDrainChannel.IsInFlight) : [];
    List<Guid> perspectiveStreams = perspectiveIdle ? _notInFlight(batch.PerspectiveStreamIds, _perspectiveDrainChannel.IsInFlight) : [];
    if (inboxStreams.Count == 0 && perspectiveStreams.Count == 0) {
      return;
    }

    try {
      using var scope = _scopeFactory.CreateScope();
      var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      var released = await coordinator.ReleaseUnstartedLeasesAsync(
        _instanceProvider.InstanceId, inboxStreams, perspectiveStreams, ct);
      LogReleasedUnstarted(_logger, streak, released.InboxReleased, inboxStreams.Count, released.PerspectiveReleased, perspectiveStreams.Count);
    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
      throw;
    } catch (Exception ex) {
      // Not implemented by this store, or a transient failure: the rows stay leased and lapse on
      // their own, which is today's behavior. Logged so the gap is visible, never fatal.
      LogReleaseUnstartedFailed(_logger, ex, inboxStreams.Count + perspectiveStreams.Count);
    }
  }

  /// <summary>
  /// The run-control path's held-work step (#2045): once no claim is in hand, the streams of the last claim that no drain
  /// has started are released, as the #724 release does, so a peer takes them over at once. A stream a drain has begun is
  /// finished here, never released under it.
  /// </summary>
  /// <remarks>
  /// The release clears this instance's ownership of each stream (#2545), and a pausing, standing-down or stopping
  /// instance is no longer eligible for work, so its partitions are assigned to the peers and the peer each released
  /// stream's partition is assigned to claims it at its next poll, perspective streams included.
  /// </remarks>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the release is done.</returns>
  public async Task ReleaseHeldWorkAsync(CancellationToken cancellationToken) {
    if (Volatile.Read(ref _lastClaimed) is not { } held) {
      return;
    }
    var inboxStreams = _notInFlight(held.InboxStreamIds, _inboxDrainChannel.IsInFlight);
    var perspectiveStreams = _notInFlight(held.PerspectiveStreamIds, _perspectiveDrainChannel.IsInFlight);
    using var scope = _scopeFactory.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var released = await coordinator.ReleaseUnstartedLeasesAsync(
      _instanceProvider.InstanceId, inboxStreams, perspectiveStreams, cancellationToken).ConfigureAwait(false);
    LogReleasedHeldWork(_logger, released.InboxReleased, released.PerspectiveReleased);
  }

  /// <summary>The streams of the last claim this instance still holds leased, for the exit's account (#2126).</summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerRunPermitTests.cs:ReleaseHeldWork_ReleasesTheLastClaimsStreamsThatNoDrainHasStartedAsync</tests>
  public int HeldLeases => Volatile.Read(ref _lastClaimed) is { } held
    ? held.InboxStreamIds.Count + held.PerspectiveStreamIds.Count
    : 0;

  [LoggerMessage(EventId = 21, Level = LogLevel.Information,
    Message = "Run control: released {InboxReleased} inbox and {PerspectiveReleased} perspective rows this instance had leased and not started, so a peer takes them over")]
  private static partial void LogReleasedHeldWork(ILogger logger, int inboxReleased, int perspectiveReleased);

  /// <summary>
  /// Whether a kind's consumers have been idle for <see cref="ReleaseUnstartedAfterIdle"/>: a busy reading clears the
  /// idle mark, an idle one starts it if it is not running, and the answer is whether it has run that long.
  /// </summary>
  private bool _idleLongEnough(ref long? idleSince, bool busy) {
    if (busy) {
      idleSince = null;
      return false;
    }
    var now = _time.GetTimestamp();
    idleSince ??= now;
    return _time.GetElapsedTime(idleSince.Value, now) >= ReleaseUnstartedAfterIdle;
  }

  // Both callers pass a drain channel's IsInFlight method group, so the predicate always exists.
  private static List<Guid> _notInFlight(List<Guid> streamIds, Func<Guid, bool> isInFlight) =>
    [.. streamIds.Where(id => !isInFlight(id))];

  private void _observeDrain(int outstanding) {
    var now = Stopwatch.GetTimestamp();

    if (_lastDrainTicks != 0 && _completionMeter is not null) {
      // Real completions, not a difference between outstanding readings. Rows arriving inside the
      // same interval would mask completions in a delta, so the measured rate would read low and
      // the budget would shrink for no reason — and a delta-based rate makes the control loop
      // untestable without wall-clock sleeps.
      var completed = (int)Math.Min(int.MaxValue, _completionMeter.ReadAndReset());
      _outstandingBudget.Observe(completed, Stopwatch.GetElapsedTime(_lastDrainTicks, now));
    }

    _lastOutstanding = outstanding;
    _lastDrainTicks = now;
  }

  private async Task<WorkBatch> _claimOnceAsync(CancellationToken ct) {
    await using var pin = await _pinnedPool.TryPinForAsync(typeof(ClaimWorker), ct);
    using var __ctx = PinnedConnectionContext.Push(pin.Connection);
    using var scope = _scopeFactory.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var maxStreams = _boundedMaxStreams();

    // Acquisition is bounded in ROWS, not streams (#714). The stream count doubled as the row cap in
    // the store, which made a fat stream one row per cycle and a backlog of singleton streams a full
    // batch of them. The row bound is the budget's headroom when the budget governs, else the stream
    // window scaled by the running rows-per-stream estimate; either way never past the configured
    // outstanding ceiling, so a wide window cannot lease more than the drain can hold.
    var maxAcquireRows = _acquireRowBound(maxStreams);

    // The outbox has its own row bound (#917). The stream window above bounds how many streams move.
    // Handed to the outbox acquisition as a row cap, it leased one row on each of the oldest streams
    // per claim, so a backlog on a few long streams drained one row per stream per cycle.
    var maxOutboxRows = _outboxAcquireRowBound();

    // Stealing (#725) is a last resort, never a first move. Only after this instance's own residue
    // has come back empty twice running does it reach for unowned rows assigned to other residues —
    // a live sibling's owned streams are never touched (the store enforces that). Under normal load
    // the residues stay disjoint and ownership stays stable.
    var allowSteal = Volatile.Read(ref _consecutiveInboxEmptyClaims) >= STEAL_AFTER_EMPTY_CLAIMS;

    // Perspective acquisition pauses while the drain channel is above its cap (#719). Re-emission
    // of held work continues so the drain keeps moving; only NEW perspective leases wait.
    var maxPerspectiveStreams = _perspectiveDrainBacklogAboveCap() ? 0 : (int?)null;

    // 167: the idle band drains at full width while the SERVICE reads settled. Settledness is a
    // service property measured from the shared store, so it is read from the coordinator that
    // already takes that measurement on the maintenance cadence rather than counted here -- a
    // service-wide count on every poll is the cost this band exists to avoid. A reading older
    // than the window below is not acted on, so a service that has gone busy since cannot have
    // its band drained on stale evidence; the time bounds in the store still guarantee the band
    // makes progress regardless.
    var idleSettled = scope.ServiceProvider.GetService<HousekeepingCoordinator>()
      ?.ServiceReadsSettled(_idleSettledReadingMaxAge) ?? false;

    // #1254: the assignment's version, from memory while the cached copy is current. Null when there is none, it has
    // expired, or this instance is not in it: the claim then ranks itself, so a missing assignment never stops a claim.
    // Resolved from the claim's scope, as the coordinator is. Every Postgres driver runs the elected assigner (#2559); a
    // host with no source registered ranks every claim itself, as before.
    var partitionAssignments = scope.ServiceProvider.GetService<IPartitionAssignmentSource>();
    // #1286: whether this instance holds its alive-lock. A direct instance holding it beats on the slow cadence and is
    // ranked by the lock, so the claim does not ask it to re-register between beats. Resolved from the claim's scope;
    // a host without a lock source holds none, as before.
    var aliveLockHeld = scope.ServiceProvider.GetService<IInstanceAliveLockSource>()?.IsAliveLockHeld ?? false;
    var assignment = partitionAssignments is null
      ? null
      : await partitionAssignments.ForClaimAsync(_instanceProvider.InstanceId, ct);

    // #1853: no new inbox rows while the working set has turned rows away for its byte budget and has not drained to
    // where the smallest of them fits. The drain would fetch, turn away and release every row leased meanwhile, a
    // claim, a fetch and a release on every poll under memory pressure. Held inbox work is still re-offered.
    var acquireInbox = !_inboxChannel.InboxAcquisitionDeferred;
    _reportInboxAcquisition(acquireInbox);

    var inFlightOutbox = _collectInFlightStreams(_outboxDrainChannel.InFlightStreams);
    var drainsInFlightInbox = _collectInFlightStreams(_inboxDrainChannel.InFlightStreams);
    var inFlightInbox = _collectInFlightStreams(drainsInFlightInbox ?? [], _inboxChannel.InFlightStreams);
    var inFlightPerspective = _collectInFlightStreams(_perspectiveDrainChannel.InFlightStreams);
    _lastClaimInFlight = new ClaimInFlightStreams(inFlightOutbox, inFlightInbox, inFlightPerspective);
    _lastClaimDrainsInFlight = new ClaimInFlightStreams(inFlightOutbox, drainsInFlightInbox, inFlightPerspective);

    var claimStarted = _time.GetTimestamp();
    var batch = await coordinator.ClaimWorkAsync(new ClaimWorkRequest(
      InstanceId: _instanceProvider.InstanceId,
      ServiceName: _instanceProvider.ServiceName,
      HostName: _instanceProvider.HostName,
      ProcessId: _instanceProvider.ProcessId,
      MaxStreams: maxStreams,
      PartitionCount: _options.PartitionCount,
      LeaseSeconds: _options.LeaseSeconds,
      // #635: the budget reads these counts every cycle; carrying them on the claim's own round
      // trip removes a per-cycle call. Stores that ignore the flag leave batch.Outstanding null
      // and the fallback probe below still runs.
      IncludeOutstanding: _budgetEngaged,
      FreshWorkShare: _options.FreshWorkShare,
      MaxAcquireRows: maxAcquireRows,
      AllowSteal: allowSteal,
      MaxPerspectiveStreams: maxPerspectiveStreams,
      IdleSettled: idleSettled,
      MaxOutboxAcquireRows: maxOutboxRows,
      OutboxRunLength: Math.Max(1, _options.OutboxRunLength),
      PartitionAssignment: assignment,
      // #1636: no phase is announced. The stage record is the only writer of the recorded phase and writes a lost
      // write again on the next accepted beat, and a registration never overwrites a recorded phase, so a claim that
      // compared the two could only report the row stale on every claim until the next transition.
      AliveLockHeld: aliveLockHeld,
      AcquireInbox: acquireInbox) {
      // #2958 (D5): the inbox drain fetches through FetchInboxBatchStoredAsync, which stores what it fetches, so the claim
      // runs no store pass of its own and hands the drain the streams whose events are still unstored.
      DrainStores = true,
      // #3007: the share of the acquisition's bound fresh and re-taken rows each get while both have rows.
      MinimumWorkShare = _options.MinimumWorkShare,
      // #2845: candidate outbox heads per head, so a claimer that loses a stream to a concurrent claim takes the next one.
      OutboxHeadOverfetch = Math.Max(1, _options.OutboxHeadOverfetch),
      // #3194: skip re-offering leased streams whose drain, rewind, or dispatch is actively in flight on this instance.
      InFlightOutboxStreams = inFlightOutbox,
      InFlightInboxStreams = inFlightInbox,
      InFlightPerspectiveStreams = inFlightPerspective,
    }, ct);
    var claimElapsed = _time.GetElapsedTime(claimStarted);
    _perspectiveMetrics?.ClaimDuration.Record(claimElapsed.TotalMilliseconds);

    // #1226: the claim reads this instance's registration and never writes it, because a write inside
    // the claim's transaction held the row until the claim committed and every heartbeat for this
    // instance waited behind it. When the claim found the row missing or stale, register now: the
    // claim has returned, so this is a statement of its own, on the same pinned connection.
    if (batch.InstanceRegistrationStale) {
      await _refreshRegistrationAsync(coordinator, scope.ServiceProvider, ct);
    }

    // #1254: the version this claim presented was superseded or expired; the next claim reads the published one.
    if (batch.PartitionAssignmentStale) {
      partitionAssignments?.MarkStale();
    }

    _recordClaimShape(batch, allowSteal, acquireInbox);
    if (_budgetEngaged) {
      await _observeOutstandingAsync(batch, coordinator, ct);
    }
    if (_options.AdaptiveClaimWindow) {
      _observeClaimLatency(claimElapsed);
      _observeChurn(batch);
    }
    return batch;
  }

  /// <summary>True while the last claim leased no new inbox rows because the working set was full (#1853).</summary>
  private bool _inboxAcquisitionPaused;

  /// <summary>Logs the claim pausing and resuming inbox acquisition for the working-set budget (#1853), once each way.</summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerAcquisitionBoundsTests.cs:WorkingSetFull_ClaimsLeaseNoNewInboxRows_UntilItDrainsAsync</tests>
  private void _reportInboxAcquisition(bool acquireInbox) {
    if (acquireInbox != _inboxAcquisitionPaused) {
      return;
    }
    _inboxAcquisitionPaused = !acquireInbox;
    if (acquireInbox) {
      LogInboxAcquisitionResumed(_logger, _inboxChannel.HeldPayloadBytes);
    } else {
      LogInboxAcquisitionPaused(_logger, _inboxChannel.HeldPayloadBytes);
    }
  }

  /// <summary>
  /// The stream window for this claim: the adaptive window (or the configured ceiling when adaptation
  /// is off), narrowed to what the outstanding budget can afford and never below one stream.
  /// </summary>
  private int _boundedMaxStreams() {
    // Opting out of the adaptive window means claiming at the operator's configured ceiling, not
    // at whatever value the window happens to hold. Previously this always read the window and
    // relied on it having been constructed AT the ceiling — so "disabled" meant "frozen wherever it
    // started" rather than "bypassed". That was invisible while the window started wide; once it
    // starts at the floor, the distinction is the difference between honouring the opt-out and
    // silently pinning every claim to the minimum.
    var maxStreams = _options.AdaptiveClaimWindow ? _claimWindow.Current : _options.MaxStreamsPerBatch;

    // Bound the TOTAL outstanding, not just this batch — a loop that claims and immediately claims
    // again accumulates held work across cycles regardless of batch size.
    //
    // The outstanding figure comes from the STORE, never from an in-memory flag. That is not a
    // stylistic preference: an earlier in-memory IsInFlight filter on this path proved unrecoverable
    // in production (see the emit loop below) — a flag stranded by a hung or canceled task made
    // this worker silently discard every later emit for that stream, and only a restart cleared it.
    // Any counter we maintain ourselves can be stranded the same way. claim_work's eligible_* CTEs
    // re-emit every row still leased to us and unprocessed on EVERY poll, so the previous claim's
    // counts are the outstanding total according to SQL, and it re-derives itself each cycle. A
    // wrong value cannot persist.
    //
    // No meter means no measured drain. Rather than let the rate read zero forever and pin every
    // deployment at the floor, the bound simply does not engage — an unmeasured budget is worse
    // than none, because it throttles silently and looks like a performance problem.
    if (!_budgetEngaged) {
      return maxStreams;
    }
    var headroomRows = _outstandingBudget.Headroom(_lastOutstanding);

    // Convert the row budget into streams: the store claims by stream, and rows-per-stream varies
    // by orders of magnitude, so a fixed assumption would be wrong in one direction or the other.
    var streamsAffordable = (int)Math.Ceiling(headroomRows / Math.Max(1.0, _rowsPerStream));

    // NEVER drop to zero. Skipping the claim entirely is how the previous design deadlocked: the
    // poll is the only thing that observes outstanding work, so a worker that stops polling stops
    // being able to discover that it has recovered. Re-emitting rows we already hold costs no new
    // attempt — they are already leased to us — so polling at the floor is cheap and self-healing.
    return Math.Max(1, Math.Min(maxStreams, streamsAffordable));
  }

  /// <summary>
  /// Bookkeeping on the claim's shape: the empty-claim streak that licenses stealing, the steal log,
  /// and the running rows-per-stream estimate the budget converts rows into streams with.
  /// </summary>
  private void _recordClaimShape(WorkBatch batch, bool allowSteal, bool acquiredInbox) {
    var foundInbox = batch.InboxWork.Count > 0 || batch.InboxStreamIds.Count > 0;
    if (foundInbox) {
      Volatile.Write(ref _consecutiveInboxEmptyClaims, 0);
    } else if (acquiredInbox) {
      // #1853: a claim that leased no inbox rows did not look in this instance's residue, so coming back empty proves
      // nothing about it and does not count toward the license to steal.
      Interlocked.Increment(ref _consecutiveInboxEmptyClaims);
    }
    // #2958: only when stealing could have happened and the claim leased new rows. With ownership by map the store never
    // steals (only a partition's owner claims; the epochs a map-mode claim carries say which mode it ran in), and a
    // claim returns the streams it re-offers with the ones it acquired, so only the acquisition's own count says it took
    // anything. A store that does not report it logs nothing.
    if (allowSteal && batch.StreamEpochs.Count == 0 && batch.InboxRowsAcquired is int acquired and > 0) {
      LogStoleWork(_logger, acquired);
    }

    // Keep the rows-per-stream estimate current. The store claims by stream while the budget is in
    // rows, and the ratio is workload-specific — mostly-singleton streams and a few thousand-row
    // streams both occur, so a fixed assumption would be wrong in one direction or the other.
    if (batch.InboxStreamIds.Count > 0 && batch.InboxWork.Count > 0) {
      var observed = (double)batch.InboxWork.Count / batch.InboxStreamIds.Count;
      _rowsPerStream = (0.2 * observed) + (0.8 * _rowsPerStream);
    }
  }

  /// <summary>
  /// Feeds the store's outstanding inbox count to the drain observer. An unmeasurable count stands
  /// the budget down rather than reading as zero.
  /// </summary>
  private async Task _observeOutstandingAsync(WorkBatch batch, IWorkCoordinator coordinator, CancellationToken ct) {
    // Outstanding, straight from the store. claim_work re-emits everything still leased to this
    // instance and unprocessed, so these counts ARE the current outstanding total — re-derived every
    // poll rather than accumulated, which is what makes it impossible to strand.
    //
    // All three work kinds count. Every one of them is leased and charges an attempt, so bounding
    // only the inbox would leave the identical over-claim arithmetic free to recur in another
    // column — the failure would simply move rather than stop.
    //
    // Ask the store what this instance is actually holding. The batch counts CANNOT answer that:
    // claim_work truncates its eligible_* CTEs to the limit computed above, so a figure taken
    // from them can never exceed that limit no matter how much work is held. Sizing the budget
    // from it means reading our own output instead of the system state — the budget stays wide
    // open, more work is claimed each poll, and held work grows without the number ever moving.
    // Prefer the counts the claim itself carried (#635) — same round trip, same snapshot. Null
    // means the store did not measure them there, so probe separately; it never means zero.
    var outstanding = batch.Outstanding
      ?? await coordinator.CountOutstandingWorkAsync(_instanceProvider.InstanceId, ct);
    if (outstanding is null) {
      // Unmeasurable is not zero. Zero would license a full-size claim on the strength of a
      // reading that was never taken, so the bound stands down instead — loudly, once.
      _outstandingUnmeasurable = true;
      LogOutstandingUnmeasurable(_logger);
      return;
    }
    // INBOX rows only (#719). The budget bounds inbox acquisition and is sized in inbox rows,
    // so its headroom must be read against inbox rows. Folding outbox and perspective rows into
    // the same figure let a perspective backlog close the inbox headroom (the inbox then starved
    // behind work it could not affect) and, in the other direction, let a large inbox holding
    // hide behind a drained perspective set. Perspective has its own cap above.
    _observeDrain((int)Math.Min(int.MaxValue, outstanding.InboxRows));
    // The outbox is bounded on its own count (#917), for the same reason the inbox is: a full outbox
    // claim is followed immediately by another, and only what the instance holds can stop that.
    _lastOutboxOutstanding = outstanding.OutboxRows;
  }

  /// <summary>
  /// The claim's own duration is the acquisition-cost signal (#714). Churn says whether the batch
  /// drained; this says whether it was affordable to ACQUIRE, and a slow claim halves the window
  /// regardless of how clean the batch was.
  /// </summary>
  private void _observeClaimLatency(TimeSpan claimElapsed) {
    var beforeLatency = _claimWindow.Current;
    _claimWindow.ObserveLatency(claimElapsed);
    if (_claimWindow.Current != beforeLatency) {
      LogClaimWindowNarrowedOnLatency(_logger, beforeLatency, _claimWindow.Current, claimElapsed.TotalMilliseconds);
    }
  }

  /// <summary>
  /// Feeds the claim back into the window. A row arriving with attempts > 1 is work already claimed
  /// and not finished, so a high share means the batch outruns what this instance can dispatch
  /// inside its lease — and every one of those rows has silently spent a retry attempt it never
  /// used. Narrowing here is what stops a backlog consuming its own budget and dead-lettering
  /// healthy messages as MaxAttemptsExceeded.
  /// </summary>
  private void _observeChurn(WorkBatch batch) {
    // Churn is measured across BOTH claim representations. Iterating InboxWork alone reads zero
    // on the stream-id path — where rows arrive as stream ids and are fetched separately — so the
    // window saw "no work, no churn" and Observe() short-circuited on claimedRows <= 0, never
    // adapting for the life of the process. See ClaimChurnSignal.
    var attempts = new int[batch.InboxWork.Count];
    for (var i = 0; i < batch.InboxWork.Count; i++) {
      attempts[i] = batch.InboxWork[i].Attempts;
    }
    // Attempts are not available at claim time on the stream-id path — the claim returns stream
    // ids and never sees a row. The drain worker fetches them and reports what it saw, which is
    // the ONLY place the churn signal exists. Without this the window observes zero churn forever.
    var churn = ClaimChurnSignal.Measure(
      materializedAttempts: attempts,
      streamIdCount: batch.InboxStreamIds.Count,
      fetchedAttempts: _fetchedAttempts(_churnFeedback?.Take() ?? (0, 0)));
    var reclaimed = churn.Reclaimed;
    var previous = _claimWindow.Current;
    // Gate growth on measured drain ONLY while the budget is the governing control. When the
    // budget is not engaged at all (disabled, or no meter to measure with) it will never produce
    // a sample, and gating on one would freeze the window at its floor forever — turning a
    // cold-start guard into a permanent throughput ceiling for every deployment without a meter.
    // Unmeasured must not silently disable an unrelated control. See AdaptiveClaimWindow.Observe.
    // Unmeasured churn must not read as a clean cycle. Growing on evidence nobody gathered is
    // how a window widens on top of an unobserved thrash, so an unmeasurable cycle blocks growth
    // exactly as an unmeasured drain does. Shrinking stays ungated — backing off is always safe.
    var drainMeasured = (!_budgetEngaged || _outstandingBudget.HasDrainSample) && churn.IsMeasurable;
    _claimWindow.Observe(churn.ClaimedItems, reclaimed, drainMeasured);
    if (_claimWindow.Current != previous) {
      LogClaimWindowResized(_logger, previous, _claimWindow.Current, reclaimed, churn.ClaimedItems);
    }
  }

  /// <summary>
  /// The drain worker's churn report reconstructed as attempt counts, the shape the signal measures;
  /// only the re-claim COUNT is meaningful, not which specific rows churned. Null when nothing was
  /// fetched, so the signal treats the stream-id path as unmeasured rather than as clean.
  /// </summary>
  private static int[]? _fetchedAttempts((int Observed, int Reclaimed) fed) {
    if (fed.Observed <= 0) {
      return null;
    }
    var fetchedAttempts = new int[fed.Observed];
    for (var i = 0; i < fed.Reclaimed && i < fetchedAttempts.Length; i++) {
      fetchedAttempts[i] = 2;
    }
    for (var i = fed.Reclaimed; i < fetchedAttempts.Length; i++) {
      fetchedAttempts[i] = 1;
    }
    return fetchedAttempts;
  }

  private async Task _initialHeartbeatAsync(CancellationToken ct) {
    await using var pin = await _pinnedPool.TryPinForAsync(typeof(ClaimWorker), ct);
    using var __ctx = PinnedConnectionContext.Push(pin.Connection);
    using var scope = _scopeFactory.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    await _registerAsync(coordinator, scope.ServiceProvider, ct);
  }

  /// <summary>
  /// Registers again after a claim that found this instance's row missing or stale. A failure is
  /// reported and the claim's batch is still returned: the work it leased is this instance's either
  /// way, and the next claim that finds the row stale asks again.
  /// </summary>
  private async Task _refreshRegistrationAsync(IWorkCoordinator coordinator, IServiceProvider services, CancellationToken ct) {
    try {
      await _registerAsync(coordinator, services, ct);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogRegistrationRefreshFailed(_logger, ex);
    }
  }

  /// <summary>
  /// The registration: this instance's identity through <c>record_heartbeat</c>, with the phase it announces (#1638).
  /// A row it inserts records that phase rather than none, which would read as an older build. A row that records a
  /// phase keeps it (#1636): the stage record is its only writer. Without a lifecycle nothing is said of the phase.
  /// A registration the registry refuses means the fleet evicted this instance: it exits through the one exit path
  /// (#2126) so its host restarts it under a new instance id, rather than claiming on as an instance nobody counts.
  /// </summary>
  private async Task _registerAsync(IWorkCoordinator coordinator, IServiceProvider services, CancellationToken ct) {
    var accepted = await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(
      InstanceId: _instanceProvider.InstanceId,
      ServiceName: _instanceProvider.ServiceName,
      HostName: _instanceProvider.HostName,
      ProcessId: _instanceProvider.ProcessId,
      LifecyclePhase: _announcedPhase(services)), ct);
    if (!accepted) {
      services.GetService<IWhizbangInstanceExit>()?.RequestExit(new InstanceExitRequest(ExitCause.ClusterEviction,
        "the claim worker's registration was refused: the fleet evicted this instance (a peer reaped it and tombstoned it)"));
    }
  }

  /// <summary>
  /// The phase this instance announces (<see cref="IWhizbangLifecycleState.AnnouncedPhase"/>), resolved from the
  /// claim's scope as the coordinator is; null in a host without a lifecycle, whose row is then judged by liveness alone.
  /// </summary>
  private static string? _announcedPhase(IServiceProvider services) =>
    services.GetService<IWhizbangLifecycleState>()?.AnnouncedPhase.ToString();


  /// <summary>
  /// Cheap identity for a claimed batch: the emitted stream_id sets plus the direct work counts.
  /// Two consecutive claims sharing a signature carried the same work, so the second made no
  /// progress. If claim_work ever returned these in an unstable order the signatures would
  /// differ and the loop would simply fall back to today's cadence — the degradation is toward
  /// the existing behaviour, never toward suppressing work.
  /// </summary>
  private static int _workSignature(WorkBatch batch) {
    var hash = new HashCode();
    hash.Add(batch.OutboxWork.Count);
    hash.Add(batch.InboxWork.Count);
    hash.Add(batch.PerspectiveWork.Count);
    foreach (var id in batch.OutboxStreamIds) { hash.Add(id); }
    foreach (var id in batch.InboxStreamIds) { hash.Add(id); }
    foreach (var id in batch.PerspectiveStreamIds) { hash.Add(id); }
    return hash.ToHashCode();
  }

  private static List<Guid>? _collectInFlightStreams(params IEnumerable<Guid>[] sources) {
    HashSet<Guid>? seen = null;
    List<Guid>? result = null;
    foreach (var source in sources) {
      foreach (var id in source) {
        if (id == Guid.Empty) {
          continue;
        }
        seen ??= [];
        if (seen.Add(id)) {
          result ??= [];
          result.Add(id);
        }
      }
    }
    return result;
  }

  private ClaimRepeatDetails? _buildRepeatDetails(WorkBatch batch, bool hadWork, bool isRepeat) {
    if (!hadWork) {
      _repeatingStreamFirstSeen.Clear();
      return null;
    }

    var now = _time.GetTimestamp();
    if (!isRepeat) {
      _repeatingStreamFirstSeen.Clear();
      _seedFirstSeen(batch.OutboxStreamIds, now);
      _seedFirstSeen(batch.InboxStreamIds, now);
      _seedFirstSeen(batch.PerspectiveStreamIds, now);
      return null;
    }

    var oldestAge = _oldestRepeatAge(batch, now);
    var perspectives = _collectActivePerspectives(batch.PerspectiveStreamIds);
    return new ClaimRepeatDetails(
      batch.OutboxStreamIds,
      batch.InboxStreamIds,
      batch.PerspectiveStreamIds,
      oldestAge,
      perspectives);
  }

  private void _seedFirstSeen(IReadOnlyList<Guid> streams, long now) {
    foreach (var id in streams) {
      _repeatingStreamFirstSeen.TryAdd(id, now);
    }
  }

  private TimeSpan? _oldestRepeatAge(WorkBatch batch, long now) {
    TimeSpan? oldest = null;
    _accumulateOldestAge(batch.OutboxStreamIds, now, ref oldest);
    _accumulateOldestAge(batch.InboxStreamIds, now, ref oldest);
    _accumulateOldestAge(batch.PerspectiveStreamIds, now, ref oldest);
    return oldest;
  }

  private void _accumulateOldestAge(IReadOnlyList<Guid> streams, long now, ref TimeSpan? oldest) {
    foreach (var id in streams) {
      var firstSeen = _repeatingStreamFirstSeen.GetValueOrDefault(id, now);
      var age = _time.GetElapsedTime(firstSeen);
      if (oldest is null || age > oldest.Value) {
        oldest = age;
      }
    }
  }

  private List<string> _collectActivePerspectives(IReadOnlyList<Guid> perspectiveStreams) {
    var perspectives = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var sid in perspectiveStreams) {
      if (_perspectiveDrainChannel.GetActivePerspective(sid) is { Length: > 0 } name && seen.Add(name)) {
        perspectives.Add(name);
      }
    }
    return perspectives;
  }

  /// <summary>
  /// The longest the loop goes without a claim while nothing wakes it (#3495): one second by default, after an empty claim
  /// and after one that only offered the same work again. Null while the safety net is off and NOTIFY is healthy, or when
  /// no interval is configured; the cadence is then the adaptive one below.
  /// </summary>
  /// <remarks>
  /// It never grows while the service is idle: an idle service is where a lost doorbell waits longest. Do not bring an idle
  /// backoff back to save load; a claim with nothing to take is about as cheap as asking whether there is anything to
  /// take. See ai-docs/quiet-when-idle.md.
  /// </remarks>
  private int? _claimIntervalMs =>
    _options.NotifyHealthyPollingIntervalMilliseconds is { } interval && (_options.EnableSafetyNetPoll || !_signalingGate.IsAvailable)
      ? Math.Min(Math.Max(interval, _options.PollingIntervalMilliseconds), _options.PollingMaxIntervalMilliseconds)
      : null;

  /// <summary>What is left of a pause of <paramref name="pauseMs"/> that began at <paramref name="started"/>; zero when it is over.</summary>
  private int _leftOf(int pauseMs, long started) =>
    (int)Math.Max(0, Math.Ceiling(pauseMs - _time.GetElapsedTime(started).TotalMilliseconds));

  /// <summary>
  /// How long to wait after the latest of a run of failed claims (#3495): the claim interval first, so one passing failure
  /// delays nothing, then doubling to the cap.
  /// </summary>
  private int _failureBackoffMs() {
    var first = _claimIntervalMs ?? _options.PollingIntervalMilliseconds;
    return (int)Math.Min((long)first << Math.Min(_consecutiveFailures - 1, 10), _options.PollingMaxIntervalMilliseconds);
  }

  /// <summary>Whether the loop is polling at the linger's cadence: inside the linger, and the last claim was no re-offer.</summary>
  private bool _lingerPolls => !_lastClaimWasRepeat && _withinDrainLinger();

  // The linger (8 s) is longer than the longest the store holds a doorbell back (notify_debounce_seconds, 7 s), on
  // purpose: no held-back doorbell may outlive the polling that covers it. See ai-docs/quiet-when-idle.md.
  private bool _withinDrainLinger() {
    var lingerMs = (long)_options.NotifyDrainLingerSeconds * 1000;
    return lingerMs > 0
      && Volatile.Read(ref _hasFreshWorkTimestamp) == 1
      && _time.GetElapsedTime(Volatile.Read(ref _lastFreshWorkTimestamp)) < TimeSpan.FromMilliseconds(lingerMs);
  }

  private int _computeAdaptivePollWaitMs() {
    var baseMs = _options.PollingIntervalMilliseconds;
    // Slice 33.6 — when the gate has flipped NOTIFY availability to false, the listener
    // won't wake us when work arrives, so we MUST keep polling at the tight base cadence
    // (do not let the adaptive backoff stretch out to PollingMaxIntervalMilliseconds —
    // that would silently increase latency to up to 10 s while NOTIFY is broken).
    if (_signalingGate.IsConfigured && !_signalingGate.IsAvailable) {
      return baseMs;
    }
    // #665 drain linger: freshly-found work means producers may be suppressing doorbells
    // toward this instance (its watermark is fresh) — poll tight until the SQL window has
    // self-expired. Takes precedence over the notify-healthy elevation AND poll-off mode:
    // during the linger, polling IS the delivery mechanism. A REPEAT claim opts out: the
    // spacing nap exists to damp re-offer spin, and the linger must not revive it — a
    // suppressed store during a repeat streak is floored by the backstop poll instead.
    if (_lingerPolls) {
      return Math.Min(LINGER_POLL_MS, _options.PollingMaxIntervalMilliseconds);
    }
    if (!_options.EnableSafetyNetPoll && _signalingGate.IsAvailable) {
      return int.MaxValue;
    }
    // #3495: with NOTIFY healthy the pause is the claim interval, however long the service has been idle. Without a
    // notification driver the loop starts tighter and stretches to the same interval.
    if (_claimIntervalMs is { } interval && _signalingGate.IsAvailable) {
      return interval;
    }
    var maxMs = _claimIntervalMs ?? _options.PollingMaxIntervalMilliseconds;
    var empty = Volatile.Read(ref _consecutiveEmptyPolls);
    if (maxMs <= baseMs || empty <= 0) {
      return baseMs;
    }
    var shift = Math.Min(empty - 1, 10);
    var doubled = (long)baseMs << shift;
    return (int)Math.Min(doubled, maxMs);
  }

  /// <inheritdoc />
  public override void Dispose() {
    _outboxDrainChannel.StreamDrained -= _owedOutbox.Answer;
    _inboxDrainChannel.StreamDrained -= _owedInbox.Answer;
    _perspectiveDrainChannel.StreamDrained -= _owedPerspective.Answer;
    _outboxSignalSub?.Dispose();
    _inboxSignalSub?.Dispose();
    _perspectiveSignalSub?.Dispose();
    _outboxSignalSub = null;
    _inboxSignalSub = null;
    _perspectiveSignalSub = null;
    base.Dispose();
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "ClaimWorker started: pollMs={PollMs}, maxBackoffMs={MaxMs}, instance={InstanceId}")]
  static partial void LogStarted(ILogger logger, int pollMs, int maxMs, Guid instanceId);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "ClaimWorker tick failed; will back off and retry")]
  static partial void LogError(ILogger logger, Exception ex);

  /// <summary>The event id of the tick failure a <see cref="TransientDatabaseFailure"/> explains.</summary>
  internal const int TRANSIENT_FAILURE_EVENT_ID = 19;

  [LoggerMessage(EventId = TRANSIENT_FAILURE_EVENT_ID, Level = LogLevel.Warning,
    Message = "ClaimWorker tick hit a transient database failure ({Reason}, SQLSTATE {SqlState}); will back off and retry")]
  static partial void LogTransientFailure(ILogger logger, string reason, string sqlState, Exception ex);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "ClaimWorker stopped")]
  static partial void LogStopped(ILogger logger);

  [LoggerMessage(EventId = 8, Level = LogLevel.Information,
    Message = "ClaimWorker resized its claim window {Previous} -> {Current} "
            + "(re-claimed {Reclaimed} of {Claimed} inbox rows last cycle)")]
  static partial void LogClaimWindowResized(
    ILogger logger, int previous, int current, int reclaimed, int claimed);

  [LoggerMessage(EventId = 9, Level = LogLevel.Information,
    Message = "ClaimWorker handed back {Released} of {Attempted} undispatched inbox rows, "
            + "refunding the attempt each claim charged")]
  static partial void LogReleasedUndispatched(ILogger logger, int released, int attempted);


  [LoggerMessage(EventId = 10, Level = LogLevel.Warning,
    Message = "ClaimWorker could not hand back {Attempted} undispatched inbox rows; "
            + "they keep the attempt their claim charged and will be re-claimed")]
  static partial void LogReleaseUndispatchedFailed(ILogger logger, Exception ex, int attempted);

  [LoggerMessage(EventId = 15, Level = LogLevel.Information,
    Message = "ClaimWorker took unowned work from other residues after its own came back empty: "
            + "{Rows} inbox rows (#725)")]
  static partial void LogStoleWork(ILogger logger, int rows);

  [LoggerMessage(EventId = 16, Level = LogLevel.Information,
    Message = "ClaimWorker narrowed the claim window from {Previous} to {Current} streams: the claim itself "
            + "took {ElapsedMs:F0} ms, far above the learned norm, so acquisition is paying for the backlog (#714)")]
  static partial void LogClaimWindowNarrowedOnLatency(ILogger logger, int previous, int current, double elapsedMs);

  [LoggerMessage(EventId = 17, Level = LogLevel.Warning,
    Message = "ClaimWorker re-offered the same work set {Streak} times while its consumers sat idle and released its "
            + "unstarted leases: {InboxReleased} inbox rows in {InboxStreams} streams, {PerspectiveReleased} "
            + "perspective rows in {PerspectiveStreams} streams, so a sibling may take them (#724)")]
  static partial void LogReleasedUnstarted(
    ILogger logger, int streak, int inboxReleased, int inboxStreams, int perspectiveReleased, int perspectiveStreams);

  [LoggerMessage(EventId = 18, Level = LogLevel.Warning,
    Message = "ClaimWorker could not release its unstarted leases in {Streams} streams; they stay leased "
            + "to this instance until they lapse (#724)")]
  static partial void LogReleaseUnstartedFailed(ILogger logger, Exception ex, int streams);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "ClaimWorker disabled via options — claim loop skipped")]
  static partial void LogDisabled(ILogger logger);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "ClaimWorker initial registration failed; the first claim will report the row missing and the claim loop will register again after it")]
  static partial void LogInitialHeartbeatFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 22, Level = LogLevel.Information,
    Message = "Inbox acquisition paused: the inbox working set holds {HeldBytes} payload bytes and turned rows away for its "
            + "byte budget, so claims lease no new inbox rows until it drains; inbox work already held is still offered")]
  static partial void LogInboxAcquisitionPaused(ILogger logger, long heldBytes);

  [LoggerMessage(EventId = 23, Level = LogLevel.Information,
    Message = "Inbox acquisition resumed: the inbox working set drained to {HeldBytes} payload bytes")]
  static partial void LogInboxAcquisitionResumed(ILogger logger, long heldBytes);

  [LoggerMessage(EventId = 20, Level = LogLevel.Warning,
    Message = "ClaimWorker could not register after a claim found this instance's registration missing or stale; "
            + "the next claim that finds it stale asks again, and HeartbeatWorker beats on its own cadence")]
  static partial void LogRegistrationRefreshFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 6, Level = LogLevel.Information,
    Message = "ClaimWorker NOTIFY gate reconnected after {UnavailableMs}ms — running catch-up claim")]
  static partial void LogReconnectCatchUp(ILogger logger, long unavailableMs);

  [LoggerMessage(EventId = 7, Level = LogLevel.Information,
    Message = "ClaimWorker startup catch-up complete: picked up {ItemsPicked} pre-existing work item(s)")]
  static partial void LogStartupCatchUp(ILogger logger, int itemsPicked);

  // A bound that silently fails to engage is indistinguishable from one that is working, which is
  // how a previous version of this shipped, deployed, and looked correct while holding twelve times
  // the work it permitted. State it plainly at startup, and say WHICH precondition is missing.
  [LoggerMessage(EventId = 12, Level = LogLevel.Information,
    Message = "ClaimWorker outstanding budget ACTIVE: floor={Floor} rows, ceiling={Ceiling} rows, "
            + "leaseSeconds={LeaseSeconds}, safetyFactor={SafetyFactor}")]
  static partial void LogOutstandingBudgetActive(
    ILogger logger, int floor, int ceiling, int leaseSeconds, double safetyFactor);

  [LoggerMessage(EventId = 13, Level = LogLevel.Warning,
    Message = "ClaimWorker outstanding budget INACTIVE ({Reason}) — claimed work is not bounded by "
            + "measured drain; a backlog can be leased faster than it can be dispatched")]
  static partial void LogOutstandingBudgetInactive(ILogger logger, string reason);

  [LoggerMessage(EventId = 14, Level = LogLevel.Warning,
    Message = "ClaimWorker outstanding budget DISENGAGED: the work coordinator does not report "
            + "outstanding work, so the bound has nothing to measure against")]
  static partial void LogOutstandingUnmeasurable(ILogger logger);
}

/// <summary>Configuration for <see cref="ClaimWorker"/>.</summary>
/// <docs>fundamentals/work-coordinator/configuration-reference</docs>
public sealed class ClaimWorkerOptions {
  /// <summary>
  /// Killswitch. Set to <c>false</c> to disable the claim loop entirely; the worker still
  /// runs as a hosted service but skips its <see cref="ExecuteAsync"/> body. Useful for
  /// maintenance windows or isolating a misbehaving instance without redeploying. Default <c>true</c>.
  /// </summary>
  public bool Enabled { get; set; } = true;

  /// <summary>
  /// When <c>true</c> (default), the claim loop claims every
  /// <see cref="NotifyHealthyPollingIntervalMilliseconds"/> (default one second) even when LISTEN/NOTIFY is healthy, so
  /// work whose doorbell was lost waits no longer than that.
  /// </summary>
  /// <remarks>
  /// <para>
  /// <strong>Setting it to <c>false</c> gives up that guarantee.</strong> Work whose doorbell is lost while NOTIFY reads
  /// healthy then waits up to twice <see cref="PollingMaxIntervalMilliseconds"/> (20 seconds) on a host with the signal
  /// bus wired, and without one until something else wakes the loop.
  /// </para>
  /// <para>
  /// Set to <c>false</c> for pure NOTIFY-only operation: when the gate reports NOTIFY
  /// healthy, the loop sleeps until an actual signal arrives (Outbox/Inbox/Perspective/
  /// OrphanRedistribute) or a drain channel writes new work. Reduces idle DB load to
  /// essentially zero, at the cost of giving up the "what if we missed a NOTIFY?" backstop.
  /// The orphan-detection NOTIFY (slice B.3) + ScheduledRetryWorker (slice B.4) +
  /// reconnect catch-up (slice B.1) + startup catch-up (slice B.2) together cover every
  /// case the safety-net poll exists for, so disabling it is safe when those workers are
  /// running and NOTIFY is verified solid.
  /// </para>
  /// <para>
  /// When the gate flips unavailable, the safety net automatically re-engages at the
  /// tight <see cref="PollingIntervalMilliseconds"/> cadence regardless of this setting —
  /// a listener outage never causes silent claim-latency degradation.
  /// </para>
  /// </remarks>
  public bool EnableSafetyNetPoll { get; set; } = true;

  /// <summary>
  /// Share of each inbox claim batch reserved for fresh-head streams — streams whose earliest
  /// unprocessed row has never been attempted. Strict oldest-first ordering let a large retry
  /// backlog starve every new arrival (a production 28k-row control-plane backlog put a user's
  /// brand-new stream hours out); the claim is a weighted-fair merge instead. Work-conserving:
  /// when either class is empty the other takes the whole batch. 0.5 balances real-time work
  /// against backlog drain; raise it on services where interactive latency outranks backlog
  /// (1.0 = every fresh stream claims before any retry). Default 0.5.
  /// </summary>
  public double FreshWorkShare { get; set; } = 0.5;

  /// <summary>Base polling cadence in ms. Default 250.</summary>
  public int PollingIntervalMilliseconds { get; set; } = 250;
  /// <summary>The longest pause in ms, whatever asks for it: the cap of a run of failures. Default 10 000 (10 s).
  /// Constrained at startup to <c>AbandonStaleInstanceThresholdSeconds × 1000 / 3</c>
  /// to preserve heartbeat-budget freshness.</summary>
  public int PollingMaxIntervalMilliseconds { get; set; } = 10_000;

  /// <summary>
  /// Drain linger (issue #665): after a claim finds fresh work, empty polls keep a tight
  /// (~500 ms) cadence for this many seconds before the notify-healthy elevation and the
  /// adaptive backoff resume. Pairs with the SQL-side <c>notify_debounce_seconds</c>
  /// setting (default 7): producers suppress doorbells toward an instance whose watermark
  /// is fresher than that window, and the linger polls are the guaranteed pickup. MUST stay
  /// ABOVE the SQL window so the suppression self-expires while the drainer still polls.
  /// Default 8; 0 disables the linger (and the SQL setting should then be 0 too).
  /// On a host with the signal bus wired the linger also shortens the wait for a wake to the same cadence (#2958); before,
  /// that wait was the 10 s backstop whatever the linger said, so the linger polled only where the bus was not wired.
  /// </summary>
  public int NotifyDrainLingerSeconds { get; set; } = 8;

  /// <summary>
  /// The longest, in milliseconds, this instance goes without claiming while nothing wakes it (#3495). Default 1000; at
  /// least 250; never shorter than <see cref="PollingIntervalMilliseconds"/> or longer than
  /// <see cref="PollingMaxIntervalMilliseconds"/>.
  /// </summary>
  /// <remarks>
  /// <para>
  /// It is how long saved work waits when its doorbell was lost: the sender died between its commit and its ring, or the
  /// listening connection dropped and nothing noticed yet. It holds after an empty claim and after a claim that only
  /// offered the same work again, and it does not grow while the service is idle. A host without a notification driver gets
  /// the same interval. Failed claims back off on a count of their own.
  /// </para>
  /// <para>
  /// One second was tried before and raised to five (v0.684), because each claim then read the whole backlog. A claim with
  /// nothing to take now ends at its short-circuit and writes nothing. Raising this trades delivery latency for load; see
  /// <c>ai-docs/quiet-when-idle.md</c> first.
  /// </para>
  /// <para>
  /// <c>null</c> sets no interval: the loop backs off from <see cref="PollingIntervalMilliseconds"/> to
  /// <see cref="PollingMaxIntervalMilliseconds"/> while idle, and the guarantee is gone.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/claim-loop#one-second-between-claims</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerCalmCadenceTests.cs:Calm_ItClaimsEverySecond_AndNeverSlowsDownAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ClaimWorkerOptionsValidatorTests.cs</tests>
  public int? NotifyHealthyPollingIntervalMilliseconds { get; set; } = 1_000;

  /// <summary>The shortest <see cref="NotifyHealthyPollingIntervalMilliseconds"/> accepted.</summary>
  public const int MINIMUM_NOTIFY_HEALTHY_POLLING_INTERVAL_MILLISECONDS = 250;

  /// <summary>
  /// How long, in seconds, the claim loop may keep offering the same work again before it warns that the work is not
  /// completing. Default 75; at least 1.
  /// </summary>
  /// <remarks>
  /// Measured in time, and after at least eight such claims: counted in claims alone, the warning would come sooner the
  /// more often the loop claims, and ordinary work that takes a few seconds would be reported as stuck.
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/claim-loop#what-is-measured-in-time</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerCalmCadenceTests.cs:WorkOfferedAgainAndAgain_IsReportedByHowLong_NotByHowManyClaimsAsync</tests>
  public int RepeatStallWarningSeconds { get; set; } = 75;

  /// <summary>Cap on rows returned per claim_work call. Default 1000.</summary>
  public int MaxStreamsPerBatch { get; set; } = 1000;

  /// <summary>
  /// Row bound on outbox acquisition per claim, independent of <see cref="MaxStreamsPerBatch"/> and the
  /// adaptive stream window. Default 1000. Zero or less restores the previous bound: the stream window
  /// used as a row cap.
  /// </summary>
  /// <remarks>
  /// The stream window bounds how many streams move per claim; it starts at
  /// <see cref="MinStreamsPerBatch"/> and grows on inbox evidence. As a row cap on the outbox it leased
  /// one row on each of the oldest streams per claim, so a backlog fanned onto a few long streams
  /// drained one row per stream per claim cycle while the database and the broker sat idle (#917). A
  /// claim whose outbox acquisition fills this bound is followed at once by another; the bound is
  /// narrowed to the headroom under <see cref="MaxOutstandingOutboxRows"/>, which is what ends that run.
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/configuration-reference</docs>
  public int MaxOutboxRowsPerBatch { get; set; } = 1000;

  /// <summary>
  /// How many consecutive rows of one outbox stream a claim may lease. Default 100, the drain's
  /// per-stream page (<see cref="OutboxDrainWorkerOptions.MaxPerStream"/>). 1 is the previous behavior.
  /// </summary>
  /// <remarks>
  /// The oldest pending rows still choose which streams move; each chosen stream then leases up to this
  /// many of its next rows, as an even share of <see cref="MaxOutboxRowsPerBatch"/> when the chosen
  /// streams cannot all have a full run (or as many as it has among the oldest rows, when that is more).
  /// Ordering holds because one instance holds the stream lease for the whole run and the drain publishes
  /// a stream's rows in order. At any run length what a claim leases of a stream is a prefix of its pending
  /// rows: it starts at the first one and stops at the first it may not take, so it never leaves a gap (#2995).
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/configuration-reference</docs>
  public int OutboxRunLength { get; set; } = 100;

  /// <summary>The default <see cref="OutboxHeadOverfetch"/>: three candidates per head.</summary>
  public const int DEFAULT_OUTBOX_HEAD_OVERFETCH = 3;

  /// <summary>
  /// How many candidate outbox heads a claim reads for each head it may take (#2845). Default 3; below 1 is 1.
  /// </summary>
  /// <remarks>
  /// The oldest pending rows choose which outbox streams move. Claimers whose windows overlap (instances that see no live
  /// peer, in the legacy partition mode) choose the same oldest streams, so each claim takes a stream by a transaction-scoped
  /// token first, oldest first; a claim that finds a stream's token held by a concurrent claim skips it and takes the next
  /// candidate, so it does not come back short. This is how many candidates there are to move on to: a claim reads this many
  /// times its heads, within the window it already reads. In map mode only a partition's owner claims its rows, so no
  /// token is taken and the extra candidates are not read.
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/configuration-reference</docs>
  public int OutboxHeadOverfetch { get; set; } = DEFAULT_OUTBOX_HEAD_OVERFETCH;

  /// <summary>
  /// Ceiling on the outbox rows this instance may hold claimed and unpublished. Default 10000. Sizes the
  /// outbox acquisition bound once holdings are measured, so back-to-back full claims stop when the
  /// drain falls behind rather than leasing the whole backlog.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/configuration-reference</docs>
  public int MaxOutstandingOutboxRows { get; set; } = 10_000;

  /// <summary>
  /// Narrows the claim batch when work is being re-claimed rather than finished. Default true.
  /// </summary>
  /// <remarks>
  /// A claim charges an attempt per row, so rows claimed but never reached inside the lease window
  /// are re-claimed at another attempt each cycle and eventually dead-lettered as
  /// <see cref="Whizbang.Core.Messaging.MessageFailureReason.MaxAttemptsExceeded"/> having never
  /// reached a receptor. Without this, a backlog larger than one instance's throughput consumes its
  /// own retry budget and destroys healthy messages. Set false to pin the batch at
  /// <see cref="MaxStreamsPerBatch"/> — appropriate only where throughput is known to exceed
  /// arrival rate.
  /// </remarks>
  public bool AdaptiveClaimWindow { get; set; } = true;

  /// <summary>
  /// Floor for the adaptive claim window, so a struggling instance still makes progress. Default 25.
  /// </summary>
  public int MinStreamsPerBatch { get; set; } = 25;

  /// <summary>
  /// Bounds how many claimed-but-unprocessed inbox ROWS this instance may hold at once. Default false.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Distinct from <see cref="AdaptiveClaimWindow"/>, and not substitutable for it. The window bounds
  /// the size of each individual claim; this bounds the <i>total outstanding</i> across claims. A loop
  /// that claims and immediately claims again accumulates outstanding work every cycle no matter how
  /// small each batch is, until the whole backlog is held and its leases lapse together — so a batch
  /// bound alone changes only how long that takes, never whether it happens.
  /// </para>
  /// <para>
  /// On by default. The budget is per category and row-bound: it samples inbox completions and reads
  /// its headroom against the inbox rows this instance holds, never against outbox or perspective
  /// rows, so a perspective backlog cannot collapse inbox acquisition; and the headroom is passed to
  /// the store as a row bound on acquisition (<see cref="ClaimWorkRequest.MaxAcquireRows"/>), so a
  /// collapse can no longer turn into one row per cycle. Perspective acquisition has its own cap,
  /// <see cref="MaxPerspectiveDrainBacklog"/>. The failure mode the budget prevents is silent (rows
  /// dead-letter as <see cref="Whizbang.Core.Messaging.MessageFailureReason.MaxAttemptsExceeded"/>
  /// having never reached a receptor, and consumers are OOM-killed holding work they cannot drain),
  /// which is why it is no longer opt-in. Set false to fall back to the churn-based claim window alone.
  /// </para>
  /// </remarks>
  public bool AdaptiveOutstandingBudget { get; set; } = true;

  /// <summary>
  /// Cap on the perspective drain channel's backlog (stream ids queued and not yet drained) above
  /// which the claim loop stops leasing NEW perspective work. Re-emission of work already held is
  /// unaffected, so the drain keeps moving while acquisition waits. Zero disables the cap.
  /// </summary>
  /// <remarks>
  /// The perspective drain channel is unbounded by design (a bounded channel deadlocked the drain in
  /// an earlier design), so without this a bulk ingest queues every perspective stream it touches in
  /// process memory ahead of a fixed-parallelism drain. Default 2,000 stream ids: far more than any
  /// drain parallelism consumes between two claims, small enough that the queue never becomes the
  /// process's largest allocation.
  /// </remarks>
  public int MaxPerspectiveDrainBacklog { get; set; } = 2_000;

  /// <summary>
  /// Minimum outstanding inbox rows, retained even when stalled. Default 100.
  /// </summary>
  /// <remarks>
  /// Also the cold-start value: a restarting instance has no drain history, and a restart carrying a
  /// large backlog is exactly when unbounded claiming does its damage, so capacity is earned from
  /// observed completions rather than assumed.
  /// </remarks>
  public int MinOutstandingInboxRows { get; set; } = 100;

  /// <summary>
  /// Hard ceiling on outstanding inbox rows, whatever the measured drain rate suggests. Default 10000.
  /// </summary>
  public int MaxOutstandingInboxRows { get; set; } = 10_000;

  /// <summary>
  /// Fraction of the lease window to plan against when sizing the outstanding budget. Default 0.5.
  /// </summary>
  /// <remarks>
  /// Below 1.0 buys deliberate headroom. Lease expiry is a cliff rather than a gradual degradation —
  /// at the full computed capacity any slowdown tips straight into mass expiry, and every expired row
  /// is re-claimed at another attempt. Raise it only if drain rate is very stable.
  /// </remarks>
  public double OutstandingBudgetSafetyFactor { get; set; } = 0.5;

  /// <summary>
  /// Streams added back per fully clean cycle. Default 25 — additive on purpose, since recovering
  /// multiplicatively would re-enter the overload that caused the shrink.
  /// </summary>
  public int ClaimWindowGrowthStep { get; set; } = 25;

  /// <summary>
  /// When true, ClaimWorker does not call <c>claim_work</c> at all: it records its initial
  /// heartbeat and then idles until shutdown, leaving claiming to another poller. The mode was
  /// added for the legacy <c>WorkCoordinatorPublisherWorker</c>, whose <c>process_work_batch</c>
  /// call ran the event-store chain over orphan rows; both have since been removed.
  /// </summary>
  public bool PerspectiveOnly { get; set; }
  /// <summary>Modulo partition count. Default 10000.</summary>
  public int PartitionCount { get; set; } = 10_000;
  /// <summary>Lease duration applied to claimed work. Default 300 s.</summary>
  public int LeaseSeconds { get; set; } = 300;

  /// <summary>The default <see cref="InFlightDrainMaxAgeSeconds"/>: two minutes.</summary>
  public const int DEFAULT_IN_FLIGHT_DRAIN_MAX_AGE_SECONDS = 120;

  /// <summary>
  /// How long, in seconds, a stream whose drain marked it in flight stays out of the claim's re-offer while the drain
  /// neither refreshes nor clears its marker (#3218). At least 1; default 120.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The claim tells <c>claim_work</c> which streams the outbox, inbox and perspective drains are working on, and those
  /// are not re-offered (#3194). A drain marks its stream when it starts, refreshes the mark as it fetches again, and
  /// clears it when it ends. A drain that hangs, or a task that dies before clearing its mark, leaves the stream out of
  /// the re-offer until the mark lapses, so this is the longest such a stream waits to be offered again.
  /// </para>
  /// <para>
  /// Too short costs little: a drain that runs past it has its stream re-offered on every poll, as every held stream was
  /// before #3194, and the drain's own in-flight checks skip the rows it is already working on. Too long stalls a stream
  /// behind a hung drain for the whole age. The default sits far above a healthy drain pass, which takes seconds, and
  /// well inside the claim's lease.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ClaimWorkerOptionsValidatorTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InFlightDrainMaxAgeBindingTests.cs</tests>
  public int InFlightDrainMaxAgeSeconds { get; set; } = DEFAULT_IN_FLIGHT_DRAIN_MAX_AGE_SECONDS;

  /// <summary>The default <see cref="MinimumWorkShare"/>: a quarter.</summary>
  public const double DEFAULT_MINIMUM_WORK_SHARE = 0.25;

  /// <summary>
  /// The share of each inbox claim's row bound, and of the inbox dispatch's consumers, that fresh work and re-taken work
  /// are each guaranteed while both have work (#3007). In the claim, fresh work is an unowned row and re-taken work a row
  /// under a lease that lapsed; in dispatch, a row is re-taken work when its claim charged a second attempt or later. Above
  /// zero and at most 0.5; default 0.25.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The claim's lanes order its rows (interactive before standard before background, commands before events) but never
  /// share them: while interactive commands kept arriving they took every row of every claim, and rows whose lease had
  /// lapsed were re-taken only when no command was waiting; inside one lane a set of older re-taken events took every row
  /// ahead of fresh ones. In dispatch, a command queued behind a re-taken event whose handler outran its lease waited for
  /// that handler. With the share, each class gets at least this much of the bound while both have rows and the rest goes
  /// in lane order; a class with nothing waiting leaves its share to the other.
  /// </para>
  /// <para>
  /// In dispatch the share is counted in consumers (<see cref="InboxDispatchWorkerOptions.MaxConcurrentDispatch"/>),
  /// rounded up, and re-taken work never takes the consumers reserved for fresh work, so a fresh row never waits behind a
  /// slow re-taken one. With one consumer nothing can be reserved. 0.5 splits both evenly while both are busy and leaves
  /// nothing to the lane order; a smaller share leaves more of it to the lanes.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/claim-loop#fresh-and-re-taken-work</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ClaimWorkerOptionsValidatorTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldSetFairShareClaimSqlTests.cs</tests>
  public double MinimumWorkShare { get; set; } = DEFAULT_MINIMUM_WORK_SHARE;
}
