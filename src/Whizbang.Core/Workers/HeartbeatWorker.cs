// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.RunControl;
using Whizbang.Core.Signals;

namespace Whizbang.Core.Workers;

/// <summary>
/// Decoupled heartbeat timer. Fires <see cref="IWorkCoordinator.RecordHeartbeatAsync"/>
/// on its own cadence independent of the polling claim worker. Replaces
/// the legacy "heartbeat embedded in <c>process_work_batch</c>" coupling (that function has since been removed).
/// Phase C of work-pump decomposition.
/// </summary>
/// <remarks>
/// <para>
/// The cadence is adaptive: the fast interval while the heartbeat row is the liveness signal, the
/// slow interval while the session alive-lock is (see <see cref="IInstanceAliveLockSource"/>). The
/// readers' stale threshold derives from the same options through
/// <see cref="HeartbeatLivenessThreshold"/>, so the two sides can never disagree.
/// </para>
/// <para>
/// Belt and suspenders on the writer side: the worker remembers when its last beat was accepted
/// and plans each wake from that. If a beat ran late (a stalled tick, a slow round trip, a paused
/// process) and the row's age approaches the threshold minus one fast interval, the next beat is
/// forced immediately rather than at the next cadence boundary, on the dedicated pinned connection
/// when one is available. A watchdog beat is logged and counted so an operator can see how often
/// the regular cadence needed rescuing.
/// </para>
/// <para>
/// The heartbeat starts at registration (#2126): the host starts it at <see cref="StartsAt"/>, right after Preflight
/// registers the instance, not when the schema is ready. Until the schema-ready gate opens a beat goes through
/// <see cref="IWorkCoordinator.RecordStartupHeartbeatAsync"/>, which needs only what Preflight created, carries the
/// instance's connection mode and liveness window, and never writes the stage or the lifecycle phase; it writes no held
/// stage and announces no join. The first beat after the gate opens is due at once and is the full heartbeat.
/// </para>
/// <para>
/// A refused beat, startup or full, means the fleet evicted this instance (a peer reaped it and tombstoned it). The
/// instance exits through the one exit path (#2126) with <see cref="ExitCause.ClusterEviction"/>, exit code 3, so its
/// host restarts it under a new instance id; nothing keeps running sidelined, and nothing re-registers in place.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/configuration-reference</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HeartbeatWorkerTickPlanTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/HeartbeatWorkerStartupBeatTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StartingInstanceHeartbeatE2ETests.cs:AnInstanceEvictedWhileStarting_ExitsOnce_WithCodeThree_AndRecordsWhoEvictedItAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StartingInstanceHeartbeatE2ETests.cs:AnInstanceEvictedWhileRunning_ExitsOnce_WithCodeThree_AndRecordsWhoEvictedItAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Dependency-injection constructor: every parameter is a registered service or an optional seam the container fills, and a parameter object would only move the list. Same reasoning as Dispatcher.")]
public partial class HeartbeatWorker(
  IServiceScopeFactory scopeFactory,
  IServiceInstanceProvider instanceProvider,
  IOptions<HeartbeatWorkerOptions> options,
  ILogger<HeartbeatWorker> logger,
  IWhizbangLifecycleState lifecycleState,
  ILibraryVersionProvider libraryVersion,
  Whizbang.Core.Versioning.IApplicationVersionProvider applicationVersion,
  IPinnedConnectionPool pinnedPool,
  IInstanceAliveLockSource aliveLockSource,
  ISignalBus signalBus,
  ISchemaReadyGate schemaReady,
  IWhizbangInstanceExit instanceExit,
  TimeProvider? timeProvider = null,
  InstanceLivenessMetrics? metrics = null
) : BackgroundService, ILastAcceptedHeartbeat {
  /// <summary>
  /// Where the host starts the heartbeat (#2126): <see cref="Startup.StartupStage.Elect"/>, the first stage after
  /// Preflight, whose last step registers the instance. A starting instance beats through Elect, Migrate, Converge and
  /// Coordinate, so a peer's reap judges it by beats it really sends. The worker pipeline hosts it here.
  /// </summary>
  /// <docs>operations/startup/startup-status#what-runs-in-each-stage</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Startup/HeartbeatStartPointTests.cs</tests>
  public static Startup.StartupStage StartsAt => Startup.StartupStage.Elect;

  // #2126: until this gate opens a beat is the startup beat. A host with no schema to wait for passes an open gate.
  private readonly ISchemaReadyGate _schemaReady = ArgumentGuard.NotNull(schemaReady);
  // #2126: an evicted instance exits through the one exit path, so its host restarts it under a new instance id.
  private readonly IWhizbangInstanceExit _instanceExit = ArgumentGuard.NotNull(instanceExit);
  // The last accepted beat was a startup beat, so the first beat after the gate opens is due at once.
  private bool _lastBeatWasStartupBeat;

  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  private readonly IServiceInstanceProvider _instanceProvider = ArgumentGuard.NotNull(instanceProvider);
  private readonly HeartbeatWorkerOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly ILogger<HeartbeatWorker> _logger = ArgumentGuard.NotNull(logger);
  private readonly IPinnedConnectionPool _pinnedPool = pinnedPool;
  private readonly IInstanceAliveLockSource _aliveLockSource = aliveLockSource;
  private readonly ISignalBus _signalBus = signalBus;
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
  // Required, not optional: the registry row these feed is what peers and operators read to tell a
  // live instance from a dead one, and an optional dependency is silently null wherever the worker
  // is hand-built. The worker pipeline registers defaults for both.
  private readonly IWhizbangLifecycleState _lifecycleState = ArgumentGuard.NotNull(lifecycleState);
  private readonly ILibraryVersionProvider _libraryVersion = ArgumentGuard.NotNull(libraryVersion);
  // #2027: both versions are recorded on the instance row; either one can be part of a rollout.
  private readonly Whizbang.Core.Versioning.IApplicationVersionProvider _applicationVersion = ArgumentGuard.NotNull(applicationVersion);
  private readonly InstanceLivenessMetrics? _metrics = metrics;
  private int _joinedAnnounced;

  private DateTimeOffset? _lastAcceptedAt;
  private DateTimeOffset? _lastAttemptAt;
  private bool _lastAttemptFailed;

  /// <summary>Test seam: records an accepted beat at <paramref name="at"/> without touching the database.</summary>
  /// <param name="at">When the beat was accepted.</param>
  internal void MarkAcceptedForTests(DateTimeOffset at) {
    _lastAcceptedAt = at;
    _lastAttemptAt = at;
    _lastAttemptFailed = false;
  }

  /// <summary>Test seam: records a failed attempt at <paramref name="at"/> without touching the database.</summary>
  /// <param name="at">When the attempt failed.</param>
  internal void MarkFailedAttemptForTests(DateTimeOffset at) {
    _lastAttemptAt = at;
    _lastAttemptFailed = true;
  }

  /// <summary>Internal hook for tests to query the current cadence decision.</summary>
  internal int CurrentCadenceSeconds => _resolveCadenceSeconds();

  /// <summary>When the most recent beat was accepted, or null before the first.</summary>
  public DateTimeOffset? LastAcceptedAt => _lastAcceptedAt;

  /// <summary>How long the most recent beat's round trip took.</summary>
  public TimeSpan LastBeatDuration { get; private set; }

  private int _resolveCadenceSeconds() {
    if (_options.LivenessSourceMode == HeartbeatLivenessSourceMode.HeartbeatTableOnly) {
      return _options.IntervalSeconds;
    }
    var lockHeld = _aliveLockSource.IsAliveLockHeld;
    return lockHeld ? _options.SlowIntervalSeconds : _options.IntervalSeconds;
  }

  /// <summary>
  /// Fires after every successful <c>RecordHeartbeatAsync</c> call. Slice 4 of
  /// zero-idle-polling subscribes <see cref="IIdleActivityTracker.Touch"/> to
  /// this so the <see cref="BackupTickCoordinator"/> never engages POLLING
  /// during a brand-new pod's startup window before any real work has
  /// arrived.
  /// </summary>
  public event Action? OnHeartbeatRecorded;

  /// <summary>
  /// Decides, from the clock alone, whether to beat now and otherwise how long to wait before
  /// asking again. Pure: no I/O, so the whole cadence and watchdog contract is testable with a
  /// sequence of timestamps.
  /// </summary>
  /// <remarks>
  /// Rules, in order: a failed attempt is not retried tighter than half the smaller of the fast
  /// interval and the cadence; once the schema-ready gate has opened after a startup beat, the full beat is immediate;
  /// before any accepted beat the first beat is immediate; a row whose
  /// age has reached the stale threshold minus one fast interval is beaten immediately as a
  /// watchdog; a row older than the cadence is beaten as a regular tick; otherwise wait until the
  /// earlier of the cadence boundary and the watchdog deadline, capped at one fast interval so a
  /// change in lock state is re-planned promptly.
  /// </remarks>
  /// <param name="now">The current time.</param>
  /// <returns>The plan for this wake.</returns>
  public HeartbeatTickPlan PlanNextTick(DateTimeOffset now) {
    var cadence = TimeSpan.FromSeconds(Math.Max(1, _resolveCadenceSeconds()));
    var threshold = HeartbeatLivenessThreshold.StaleThreshold(_options);
    var lead = HeartbeatLivenessThreshold.WatchdogLead(_options);
    var deadline = threshold - lead;

    if (_lastAttemptFailed && _lastAttemptAt is { } attemptedAt) {
      var retrySpacing = TimeSpan.FromTicks(Math.Min(lead.Ticks, cadence.Ticks) / 2);
      var sinceAttempt = now - attemptedAt;
      if (sinceAttempt < retrySpacing) {
        return new HeartbeatTickPlan(false, retrySpacing - sinceAttempt, HeartbeatBeatReason.Regular);
      }
    }

    // #2126: the gate opened after a startup beat. The full heartbeat registers the row and writes any held stage, so
    // it is not left to the next cadence boundary.
    if (_lastBeatWasStartupBeat && _isSchemaReady) {
      return new HeartbeatTickPlan(true, TimeSpan.Zero, HeartbeatBeatReason.SchemaReady);
    }

    if (_lastAcceptedAt is not { } acceptedAt) {
      return new HeartbeatTickPlan(true, TimeSpan.Zero, HeartbeatBeatReason.Initial);
    }

    var elapsed = now - acceptedAt;
    if (elapsed >= deadline) {
      return new HeartbeatTickPlan(true, TimeSpan.Zero, HeartbeatBeatReason.Watchdog);
    }
    if (elapsed >= cadence) {
      return new HeartbeatTickPlan(true, TimeSpan.Zero, HeartbeatBeatReason.Regular);
    }

    // The cadence boundary always precedes the watchdog deadline: the deadline is two of the slowest
    // cadence (HeartbeatLivenessThreshold: threshold minus lead), and the cadence in force is never
    // slower than the slowest one.
    var wait = cadence - elapsed;
    if (wait > lead) {
      wait = lead;
    }
    return new HeartbeatTickPlan(false, wait, HeartbeatBeatReason.Regular);
  }

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    LogStarted(_logger, _options.IntervalSeconds, _instanceProvider.InstanceId);

    // Diagnostic: dump the receptor-registry snapshot at startup so operators can verify
    // the multi-assembly [ModuleInitializer] pattern populated correctly. If the
    // contribution count or receptor-type count is zero, the receive-boundary drop-gate
    // will silently drop every message and chat / cascades will not work.
    var (Contributions, AnyConsumerTypes, InboxHandlerTypes, StageTypeCount) = Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.GetDiagnosticSnapshot();
    LogReceptorRegistrySnapshot(_logger,
      Contributions, AnyConsumerTypes, InboxHandlerTypes, StageTypeCount);

    if (!_options.Enabled) {
      LogDisabled(_logger);
      try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { /* stopping is the normal way out of this wait */ }
      return;
    }

    await _beatUntilStoppedOrEvictedAsync(HeartbeatLivenessThreshold.WatchdogLead(_options), stoppingToken);

    LogStopped(_logger);
  }

  /// <summary>
  /// The beat loop: plans each tick, waits or beats, and returns when the host stops or the registry refuses a beat
  /// (the instance was evicted and has asked to exit).
  /// </summary>
  private async Task _beatUntilStoppedOrEvictedAsync(TimeSpan lead, CancellationToken stoppingToken) {
    while (!stoppingToken.IsCancellationRequested) {
      var plan = PlanNextTick(_time.GetUtcNow());
      if (!plan.BeatNow) {
        try {
          await WaitForNextTickAsync(plan.Wait, stoppingToken);
        } catch (OperationCanceledException) {
          return;
        }
        continue;
      }

      bool accepted;
      try {
        accepted = await _beatAsync(plan, lead, stoppingToken);
      } catch (OperationCanceledException) {
        return;
      }

      if (!accepted) {
        // This instance was reaped and tombstoned (migration 106): the beat was refused. Retrying can never succeed (the
        // tombstone does not expire on this instance's clock), and nothing may keep running sidelined: #2126, the
        // instance exits with ClusterEviction (code 3) so its host restarts it, and the new process registers under a
        // new instance id. The exit's one entry says when, by which peer and why.
        _instanceExit.RequestExit(new InstanceExitRequest(ExitCause.ClusterEviction,
          _isSchemaReady
            ? "its heartbeat was refused: the fleet evicted this instance (a peer reaped it and tombstoned it)"
            : "its startup heartbeat was refused: the fleet evicted this instance while it was still starting (a peer reaped it and tombstoned it)"));
        return;
      }
    }
  }

  /// <summary>Whether the schema-ready gate has opened.</summary>
  private bool _isSchemaReady => _schemaReady.IsReady;

  /// <summary>
  /// The wait between two plans: <paramref name="wait"/> on the injected clock, ended early when the schema-ready gate
  /// opens while it is still closed (#2126), so the first full beat follows the gate rather than the cadence.
  /// </summary>
  /// <param name="wait">How long the plan says to wait.</param>
  /// <param name="cancellationToken">Ends the wait when the host stops.</param>
  /// <returns>A task that completes when the wait is over, or is canceled with the token.</returns>
  internal async Task WaitForNextTickAsync(TimeSpan wait, CancellationToken cancellationToken) {
    if (_schemaReady.IsReady) {
      if (_lastBeatWasStartupBeat) {
        // The gate opened between the plan and this wait: the full beat it owes is due now, so the loop plans again.
        return;
      }
      await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
      return;
    }
    // The cadence is the set's timeout; the gate's wait runs on the set's token, so it is released when the cadence wins.
    using var either = new Whizbang.Core.Async.WakeSet(_time, cancellationToken);
    either.Add(_schemaReady.WaitForReadyAsync(either.Token));
    await either.WaitAsync(wait).ConfigureAwait(false);
    // Rethrows the stop's cancellation; a cadence or a gate that ended normally completes the wait.
    cancellationToken.ThrowIfCancellationRequested();
  }

  /// <summary>
  /// One beat under a plan: records the attempt, beats, and on acceptance records the beat's
  /// duration and reason (watchdog beats and slow beats are counted and logged). A failed beat is
  /// logged and reported as accepted so the loop keeps trying on the retry spacing, and so is one that ends canceled
  /// while nothing stopped the worker (#3445); the stop's own cancellation propagates. Returns false only when the registry evicted this instance.
  /// </summary>
  private async Task<bool> _beatAsync(HeartbeatTickPlan plan, TimeSpan lead, CancellationToken ct) {
    _lastAttemptAt = _time.GetUtcNow();
    _lastAttemptFailed = false;
    var started = _time.GetTimestamp();
    try {
      var accepted = await _heartbeatOnceAsync(ct);
      LastBeatDuration = _time.GetElapsedTime(started);
      if (accepted) {
        _lastAcceptedAt = _time.GetUtcNow();
        if (plan.Reason == HeartbeatBeatReason.Watchdog) {
          _metrics?.WatchdogBeats.Add(1);
          LogWatchdogBeat(_logger, _instanceProvider.InstanceId, (int)HeartbeatLivenessThreshold.StaleThreshold(_options).TotalSeconds);
        }
        if (LastBeatDuration >= lead) {
          _metrics?.SlowBeats.Add(1);
          LogSlowBeat(_logger, (long)LastBeatDuration.TotalMilliseconds, (int)lead.TotalSeconds);
        }
      }
      return accepted;
    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
      throw;
    } catch (Exception ex) {
      // Heartbeat failures are non-fatal: peers may flag this instance stale,
      // which is the correct behavior. Log and retry on the plan's spacing.
      _lastAttemptFailed = true;
      LogError(_logger, ex);
      return true;
    }
  }

  /// <summary>
  /// One tick without the wait: plans against the injected clock and beats when the plan says so.
  /// Lets a test drive the watchdog and slow-beat paths with a fake clock instead of real time.
  /// </summary>
  /// <returns>The plan that was applied.</returns>
  internal async Task<HeartbeatTickPlan> TickForTestsAsync(CancellationToken cancellationToken) {
    var lead = HeartbeatLivenessThreshold.WatchdogLead(_options);
    var plan = PlanNextTick(_time.GetUtcNow());
    if (plan.BeatNow) {
      _ = await _beatAsync(plan, lead, cancellationToken);
    }
    return plan;
  }

  /// <summary>One heartbeat tick. Returns whether it was accepted; <see langword="false"/> means
  /// this instance has been reaped and tombstoned, and the caller must stop retrying.</summary>
  private async Task<bool> _heartbeatOnceAsync(CancellationToken ct) {
    await using var pin = await _pinnedPool.TryPinForAsync(typeof(HeartbeatWorker), ct);
    using var __ctx = PinnedConnectionContext.Push(pin.Connection);
    using var scope = _scopeFactory.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    // #1254: the registration records how this instance reaches the database, resolved from the beat's scope as the
    // coordinator is. A host whose driver does not say registers pooled.
    var connectionMode = scope.ServiceProvider.GetService<IInstanceConnectionModeSource>()?.ConnectionMode
      ?? InstanceConnectionMode.Pooled;
    var request = BuildRequest() with {
      ConnectionMode = connectionMode,
      // #3478: what this instance's perspectives read, so rows none of the fleet reads can be told from a newer release's.
      PerspectiveReads = Perspectives.PerspectiveReads.DigestOf(scope.ServiceProvider.GetService<Perspectives.IPerspectiveRunnerRegistry>()),
    };
    if (!_isSchemaReady) {
      // #2126: still starting. The beat needs only what Preflight created; it writes no stage (it does not prove the row
      // exists) and announces no join (the instance joins the working fleet once its schema is ready).
      var acceptedWhileStarting = await coordinator.RecordStartupHeartbeatAsync(request, ct);
      if (acceptedWhileStarting) {
        _lastBeatWasStartupBeat = true;
        OnHeartbeatRecorded?.Invoke();
      }
      return acceptedWhileStarting;
    }
    var accepted = await coordinator.RecordHeartbeatAsync(request, ct);
    if (!accepted) {
      return false;
    }
    _lastBeatWasStartupBeat = false;
    OnHeartbeatRecorded?.Invoke();
    // #1636: an accepted beat means the row exists, so a startup stage held since before it did, or since its write
    // was lost, is written now. Nothing to do (and no wait) when nothing is held.
    if (scope.ServiceProvider.GetService<Startup.IStartupStageReporter>() is { } stages) {
      await stages.InstanceRegisteredAsync(ct);
    }

    // Announce InstanceJoined once, after the first successful heartbeat (which is the
    // moment wh_service_instances first has a row for this pod). Subscribers use this to
    // warm caches, rebalance topology, etc.
    if (_signalBus.IsConfigured && Interlocked.CompareExchange(ref _joinedAnnounced, 1, 0) == 0) {
      try {
        await _signalBus.PublishAsync(new InstanceJoinedSignal(), SignalTarget.Broadcast, ct);
      } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch (Exception ex) {
        // Failure to announce is non-fatal: reconciling consumers will pick it up via the
        // heartbeat scan. Reset the flag so a later tick retries.
        Interlocked.Exchange(ref _joinedAnnounced, 0);
        LogJoinedPublishFailed(_logger, ex);
      }
    }

    return true;
  }

  /// <summary>
  /// The request one beat sends: identity, the current lifecycle phase and library version (so a
  /// registry row created before the first phase transition is backfilled), and the stale
  /// threshold this writer's cadence implies for the opportunistic peer reap.
  /// </summary>
  /// <returns>The heartbeat request.</returns>
  public HeartbeatRequest BuildRequest() => new(
    InstanceId: _instanceProvider.InstanceId,
    ServiceName: _instanceProvider.ServiceName,
    HostName: _instanceProvider.HostName,
    ProcessId: _instanceProvider.ProcessId,
    // #1638: the announced phase, not the settled one: a beat built while a transition's acks are awaited would
    // otherwise write the phase before it over the one the transition just recorded.
    LifecyclePhase: _lifecycleState.AnnouncedPhase.ToString(),
    LibraryVersion: _libraryVersion.LibraryVersion,
    // #2027: the window the one liveness rule judges this instance by, derived from its own cadence.
    StaleThresholdSeconds: HeartbeatLivenessThreshold.StaleThresholdSeconds(_options),
    ApplicationVersion: _applicationVersion.ApplicationVersion.Recorded);

  /// <inheritdoc />
  public override async Task StopAsync(CancellationToken cancellationToken) {
    // Best-effort InstanceLeaving on graceful shutdown so peers can rebalance without waiting
    // for the stale-heartbeat threshold. Failures are silent: the InstanceDied monitor will
    // still detect this pod's departure via the lease/heartbeat expiry.
    if (_signalBus.IsConfigured) {
      try {
        await _signalBus.PublishAsync(new InstanceLeavingSignal(), SignalTarget.Broadcast, cancellationToken);
      } catch (OperationCanceledException) {
        // shutdown cancellation is fine
      } catch (Exception ex) {
        LogLeavingPublishFailed(_logger, ex);
      }
    }
    await base.StopAsync(cancellationToken);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "HeartbeatWorker started: interval={IntervalSeconds}s, instance={InstanceId}")]
  static partial void LogStarted(ILogger logger, int intervalSeconds, Guid instanceId);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "HeartbeatWorker call failed; will retry on next tick")]
  static partial void LogError(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "HeartbeatWorker stopped")]
  static partial void LogStopped(ILogger logger);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "HeartbeatWorker disabled via options; heartbeat skipped")]
  static partial void LogDisabled(ILogger logger);

  [LoggerMessage(EventId = 5, Level = LogLevel.Information,
    Message = "Whizbang receptor registry: {Contributions} assembly contribution(s), {AnyConsumerTypes} any-consumer type(s), {InboxHandlerTypes} inbox-handler type(s), {StageTypeCount} lifecycle-stage receptor type(s) across all stages. Zero values mean the multi-assembly [ModuleInitializer] pattern did not populate; every message will be dropped at the receive boundary.")]
  static partial void LogReceptorRegistrySnapshot(ILogger logger, int contributions, int anyConsumerTypes, int inboxHandlerTypes, int stageTypeCount);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "HeartbeatWorker failed to publish InstanceJoinedSignal; will retry on next heartbeat")]
  static partial void LogJoinedPublishFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "HeartbeatWorker failed to publish InstanceLeavingSignal on graceful stop; peers will detect via heartbeat expiry")]
  static partial void LogLeavingPublishFailed(ILogger logger, Exception ex);

  // EventId 8 was the eviction's own entry; since #2126 the exit's one entry (WhizbangInstanceExit) states the eviction.

  [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
    Message = "HeartbeatWorker forced a watchdog beat for instance {InstanceId}: the regular beat ran late enough to approach the {ThresholdSeconds}s stale threshold. Peers would have read this instance as dead without it; look for the stall that delayed the tick.")]
  static partial void LogWatchdogBeat(ILogger logger, Guid instanceId, int thresholdSeconds);

  [LoggerMessage(EventId = 10, Level = LogLevel.Warning,
    Message = "HeartbeatWorker beat took {DurationMs}ms, at least one fast interval ({LeadSeconds}s). The heartbeat shares the database with the work it reports on; a slow beat means the database or the connection pool is saturated.")]
  static partial void LogSlowBeat(ILogger logger, long durationMs, int leadSeconds);
}

/// <summary>Why a beat is being sent now.</summary>
/// <docs>fundamentals/workers/instance-liveness</docs>
public enum HeartbeatBeatReason {
  /// <summary>No beat has been accepted yet.</summary>
  Initial,
  /// <summary>The cadence boundary was reached.</summary>
  Regular,
  /// <summary>The row's age approached the stale threshold before the cadence boundary.</summary>
  Watchdog,
  /// <summary>
  /// The schema-ready gate opened since the last beat, which was a startup beat: the full heartbeat is due now, so the
  /// row is registered and any held stage written without waiting for the next cadence boundary (#2126).
  /// </summary>
  SchemaReady,
}

/// <summary>The outcome of <see cref="HeartbeatWorker.PlanNextTick"/>.</summary>
/// <param name="BeatNow">True to beat immediately; false to wait <paramref name="Wait"/> and plan again.</param>
/// <param name="Wait">How long to wait when not beating now.</param>
/// <param name="Reason">Why the beat is due, when it is.</param>
/// <docs>fundamentals/workers/instance-liveness</docs>
public readonly record struct HeartbeatTickPlan(bool BeatNow, TimeSpan Wait, HeartbeatBeatReason Reason);

/// <summary>
/// Configuration for <see cref="HeartbeatWorker"/>.
/// </summary>
/// <docs>fundamentals/work-coordinator/configuration-reference</docs>
public class HeartbeatWorkerOptions {
  /// <summary>
  /// Killswitch. Set to <c>false</c> to disable the heartbeat loop entirely. The worker
  /// stays registered as a hosted service but skips its <see cref="ExecuteAsync"/> body.
  /// Without heartbeats, peers will eventually flag this instance stale; useful for
  /// gracefully draining an instance ahead of decommission. Default <c>true</c>.
  /// </summary>
  public bool Enabled { get; set; } = true;

  /// <summary>
  /// Heartbeat cadence in seconds. Default 30.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Slice 5 of zero-idle-polling raised this from 5 s to 30 s. Safe because
  /// orphan detection now has two independent freshness signals: the
  /// timer-driven <c>wh_service_instances.last_heartbeat_at</c> column AND
  /// the TCP-fresh LISTEN connection in <c>pg_stat_activity</c> joined
  /// via the <c>wh_live_instances</c> view (migration 052). The
  /// <c>claim_orphaned_*</c> functions (migrations 024/025/027 after
  /// Slice 2b) consult both, so a 30 s gap between heartbeat row UPDATEs
  /// doesn't weaken orphan detection while the pod's LISTEN connection
  /// stays alive.
  /// </para>
  /// <para>
  /// The readers' stale threshold is derived from this and <see cref="SlowIntervalSeconds"/>
  /// by <see cref="HeartbeatLivenessThreshold"/> (two of the slowest cadence plus one fast
  /// interval), so raising the cadence raises the threshold with it.
  /// </para>
  /// </remarks>
  public int IntervalSeconds { get; set; } = 30;

  /// <summary>
  /// Slow heartbeat cadence in seconds, used by the adaptive path when the
  /// session-level alive-lock (see migration 055 and <see cref="IInstanceAliveLockSource"/>)
  /// is held. The lock is the primary liveness signal in that mode; TCP keepalive
  /// detects pod death within ~10-30 s without depending on the heartbeat row's
  /// freshness, so the table write can run at a relaxed cadence. Default 60.
  /// </summary>
  public int SlowIntervalSeconds { get; set; } = 60;

  /// <summary>
  /// Selects between the adaptive (lock-aware) cadence and the legacy (table-only)
  /// cadence. Default <see cref="HeartbeatLivenessSourceMode.AdvisoryLockWhenAvailable"/>.
  /// Setting <see cref="HeartbeatLivenessSourceMode.HeartbeatTableOnly"/> forces the
  /// fast cadence even when a lock source is registered; opt-out for environments
  /// that don't trust the adaptive behavior.
  /// </summary>
  public HeartbeatLivenessSourceMode LivenessSourceMode { get; set; } = HeartbeatLivenessSourceMode.AdvisoryLockWhenAvailable;
}

/// <summary>
/// Controls how <see cref="HeartbeatWorker"/> decides between fast and slow
/// heartbeat cadence.
/// </summary>
public enum HeartbeatLivenessSourceMode {
  /// <summary>Use the slow cadence when the alive-lock is held; fast otherwise. Default.</summary>
  AdvisoryLockWhenAvailable,
  /// <summary>Always use the fast (<see cref="HeartbeatWorkerOptions.IntervalSeconds"/>) cadence regardless of lock state. Legacy / opt-out behavior.</summary>
  HeartbeatTableOnly,
}
