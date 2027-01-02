// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.RunRequests;

namespace Whizbang.Core.Workers;

/// <summary>
/// Periodic timer that calls <see cref="IWorkCoordinator.PerformMaintenanceAsync"/> on a
/// configurable interval. Mirrors the legacy publisher's <c>_runPeriodicMaintenanceAsync</c>
/// (lines 476-488) — same behavior, decoupled from the polling loop.
/// </summary>
/// <remarks>
/// Maintenance is a no-op on most engines that ship default <c>PerformMaintenanceAsync</c>
/// (returns an empty list). Engines with active housekeeping (stale-instance purge,
/// dead-letter cleanup, dedup pruning) light up automatically.
/// </remarks>
/// <docs>fundamentals/workers/maintenance-steps</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerIntegritySweepTests.cs</tests>
public sealed partial class MaintenanceWorker(
  IServiceScopeFactory scopeFactory,
  IOptions<MaintenanceWorkerOptions> options,
  ILogger<MaintenanceWorker> logger,
  Whizbang.Core.Observability.MaintenanceMetrics? metrics = null,
  HousekeepingCoordinator? housekeeping = null) : BackgroundService {
  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  private readonly MaintenanceWorkerOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly ILogger<MaintenanceWorker> _logger = ArgumentGuard.NotNull(logger);

  /// <summary>
  /// The most journal batches (each <see cref="MaintenanceWorkerOptions.RowCascadeDrainLimit"/> rows) one cycle drains
  /// when no stream group is registered (#2726): a backlog drains across cycles, so a cycle never stalls on it.
  /// </summary>
  internal const int UNCASCADED_DRAIN_BATCHES_PER_CYCLE = 20;

  /// <summary>The heavy-work kind of the scan for the bodies about to be reaped (#2913).</summary>
  internal const string EPHEMERAL_REAP_SCAN = "ephemeral-reap-scan";

  /// <summary>The heavy-work kind of the scan for the pairs owed a snapshot before the reap (#2913).</summary>
  internal const string EPHEMERAL_SNAPSHOT_SCAN = "ephemeral-snapshot-scan";

  // #2752: the passes this process has run, so a step can tell the first after the start from the ones on the interval.
  // A tick that was deferred or was not this instance's turn is not a pass and does not count.
  private long _passes;

  // Optional by design: a host that constructs this worker directly keeps prior behavior rather
  // than failing to start. A missing collaborator must never silently switch maintenance OFF.
  private readonly HousekeepingCoordinator? _housekeeping = housekeeping;

  /// <summary>The wait between ticks. A test replaces it to observe the loop reaching its wait and to release the next
  /// tick on a signal, instead of waiting out a real interval.</summary>
  internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; init; } = RealDelayAsync;

  /// <summary>Draws the first pass's wait after a start (#2911). A test replaces it with a fixed draw.</summary>
  internal Random Random { get; init; } = Random.Shared;

  /// <summary>The production wait between ticks.</summary>
  internal static readonly Func<TimeSpan, CancellationToken, Task> RealDelayAsync = static (delay, ct) => Task.Delay(delay, ct);

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    LogStarted(_logger, _options.IntervalMinutes);

    if (!_options.Enabled) {
      LogDisabled(_logger);
      try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { /* stopping is the normal way out of this wait */ }
      return;
    }

    // #3290: a recorded run request rings a doorbell on the signal bus; it wakes this loop for a request tick.
    using var runRequestSubscription = _subscribeToRunRequests();

    // #2911: the first pass waits a drawn share of the interval, so a fleet restarted together does not run every
    // database's first cycle at the same instant.
    var firstWait = TimeSpan.FromMinutes(_options.IntervalMinutes * _options.FirstPassJitter * Random.NextDouble());
    if (firstWait > TimeSpan.Zero) {
      try {
        await DelayAsync(firstWait, stoppingToken);
      } catch (OperationCanceledException) {
        LogStopped(_logger);
        return;
      }
    }

    while (!stoppingToken.IsCancellationRequested) {
      try {
        await RunMaintenanceOnceAsync(stoppingToken);
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        break;
      } catch (Exception ex) {
        LogError(_logger, ex);
      }

      try {
        // #3290: a recorded run request wakes the wait for a request tick; the interval's own tick still comes on time.
        await _waitForNextTickAsync(TimeSpan.FromMinutes(_options.IntervalMinutes), stoppingToken).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        break;
      }
    }

    LogStopped(_logger);
  }

  /// <summary>
  /// Whether this instance runs the sweep: always, unless role assignment manages the maintainer duty, in
  /// which case only on its holder (#1377).
  /// </summary>
  private static bool _isThisInstancesTurn(IServiceProvider services) =>
    Startup.MaintainerDuty.IsThisInstancesTurn(services);

  [LoggerMessage(Level = LogLevel.Debug, Message = "Maintenance cycle skipped: another instance holds the maintainer duty")]
  private static partial void LogSkippedNotMaintainer(ILogger logger);

  /// <summary>
  /// Publishes the integrity ledger's reading to the convergence gauges (#2024): unhealed buckets, those past their
  /// repair budget, the age of the oldest, and the per-origin verified watermarks.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Runs at the start of every tick, on every instance, ahead of the maintainer check and the idle gate. Every
  /// instance exports these gauges and every instance reads the same ledger, so a refresh that only the maintainer's
  /// unblocked sweep made left the others reporting the empty reading, 0 unhealed, indefinitely, and left all of them
  /// at 0 for up to <c>MaxDeferral</c> after a restart under load: the value of a fully healed service, exactly when a
  /// backlog of divergences most needs watching. Reading the ledger is not the fleet-wide work the duty guards.
  /// </para>
  /// <para>
  /// It rides the tick's scope rather than a timer of its own: a standalone collector would be one more background
  /// service acquiring a connection on a schedule in every host, and small pools feel that immediately. One query
  /// against two small tables per tick. Best-effort: a failed read is logged and leaves the previous reading, and never
  /// fails the tick; a canceled read is a stopping host and propagates.
  /// </para>
  /// </remarks>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerIntegrityGaugeTests.cs:AnInstanceThatIsNotTheMaintainer_StillPublishesTheLedgerReadingAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerIntegrityGaugeTests.cs:ATickTheIdleGateDefers_StillPublishesTheLedgerReadingAsync</tests>
  private async Task _refreshLedgerGaugesAsync(IServiceProvider sp, CancellationToken ct) {
    var integrity = sp.GetService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Messaging.StreamIntegrityOptions>>()?.Value;
    var integrityMetrics = sp.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
    if (integrity is null || integrityMetrics is null) {
      return;
    }
    var coordinator = sp.GetRequiredService<IWorkCoordinator>();   // the tick requires one anyway, just below
    try {
      var summary = await coordinator.GetIntegrityLedgerSummaryAsync(integrity.MaxRepairAttemptsPerBucket, ct).ConfigureAwait(false);
      integrityMetrics.UpdateLedgerGauges(summary);
      _reportLedgerBackpressure(summary.Backpressure, (sp.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());
      // #2365: whether each opt-in check is on, so an alert can tell a check that is off from one that stopped.
      integrityMetrics.UpdateChecksEnabled(integrity.SealRecheck.Enabled, integrity.FullHistoryCompare.Enabled);
      // #2261: derived from the seals just read, on every instance as sealed_through is.
      integrityMetrics.UpdateVerifiedPercent(integrity.VerifiedPercentGaugeEnabled
        ? Whizbang.Core.Observability.IntegrityCompletion.Verified(summary.Seals)
        : null);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogLedgerGaugeRefreshFailed(_logger, ex);
    }
  }

  // #3083: the backpressure activations already alerted, by origin and start; one Warning each, and one note when it lifts.
  private readonly Dictionary<Guid, DateTimeOffset> _backpressureAlerted = [];

  /// <summary>
  /// #3083: says once, at Warning, that an origin's ledger reached its cap (its audit opens no new stream row until rows
  /// close), naming the origin, the lane and how long it has been active; and once, at Information, when it lifts.
  /// </summary>
  /// <param name="backpressure">The origins under backpressure now.</param>
  /// <param name="now">The clock.</param>
  private void _reportLedgerBackpressure(IReadOnlyList<Whizbang.Core.Observability.LedgerBackpressure> backpressure, DateTimeOffset now) {
    lock (_backpressureAlerted) {
      foreach (var held in backpressure) {
        if (!_backpressureAlerted.TryGetValue(held.OriginServiceId, out var since) || since != held.Since) {
          _backpressureAlerted[held.OriginServiceId] = held.Since;
          var activeMinutes = (long)(now - held.Since).TotalMinutes;
          LogLedgerBackpressure(_logger, held.OriginServiceId, held.OpenRows, held.Since, activeMinutes);
        }
      }
      foreach (var origin in _backpressureAlerted.Keys.Where(o => !backpressure.Any(b => b.OriginServiceId == o)).ToList()) {
        _ = _backpressureAlerted.Remove(origin);
        LogLedgerBackpressureLifted(_logger, origin);
      }
    }
  }

  [LoggerMessage(EventId = 87, Level = LogLevel.Warning,
    Message = "Integrity ledger at its cap for origin {OriginServiceId}: {OpenRows} open stream divergence row(s). Its audit opens " +
              "no new stream row (lane: stream) until rows close; the differences are not lost, the next audit after the drain " +
              "finds them again. Active since {Since} ({ActiveMinutes} minutes) (#3083)")]
  static partial void LogLedgerBackpressure(ILogger logger, Guid originServiceId, long openRows, DateTimeOffset since, long activeMinutes);

  [LoggerMessage(EventId = 88, Level = LogLevel.Information,
    Message = "Integrity ledger backpressure lifted for origin {OriginServiceId}: its audit opens new stream rows again (#3083)")]
  static partial void LogLedgerBackpressureLifted(ILogger logger, Guid originServiceId);

  /// <summary>
  /// Publishes the open repair backlog to its gauges (#2256): the ledger's buckets by origin and state, and the integrity
  /// delivery queue's depth, from one grouped read.
  /// </summary>
  /// <remarks>
  /// Unlike the convergence gauges above, read only on the instance whose turn it is to do the maintainer's work, ahead
  /// of the idle gate. The backlog gauges are meant to be summed or read as one series per service, and every instance
  /// reads the same ledger: N reporters would report the backlog N times, and run the grouped read N times for one
  /// answer. An instance without the turn withdraws its reading instead (no series, never a zero). Best-effort: a failed
  /// read is logged and withdraws the reading, since a frozen one would read as progress stopped; a canceled read is a
  /// stopping host and propagates.
  /// </remarks>
  /// <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerIntegrityBacklogTests.cs</tests>
  private async Task _refreshLedgerBacklogAsync(IServiceProvider sp, CancellationToken ct) {
    var integrity = sp.GetService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Messaging.StreamIntegrityOptions>>()?.Value;
    var integrityMetrics = sp.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
    if (integrity is null || integrityMetrics is null) {
      return;
    }
    try {
      var coordinator = sp.GetRequiredService<IWorkCoordinator>();
      var backlog = await coordinator.GetIntegrityLedgerBacklogAsync(integrity.MaxRepairAttemptsPerBucket, ct).ConfigureAwait(false);
      integrityMetrics.UpdateLedgerBacklog(backlog);
      integrityMetrics.UpdateRepairRates(await _readRepairRatesAsync(sp, coordinator, integrity, backlog, ct).ConfigureAwait(false));
      // #2365: each lane's seal and the re-check's coverage, read by the holder as the backlog is.
      var clock = sp.GetService<TimeProvider>() ?? TimeProvider.System;
      integrityMetrics.UpdateSealReading(await coordinator.GetIntegritySealReadingAsync(
        integrity.SealRecheck.Lookback, integrity.SealRecheck.RecheckEvery, clock.GetUtcNow(), ct).ConfigureAwait(false));
      // #2365: the streams due for a cut that the seal gate holds, a bounded count per task.
      sp.GetService<Whizbang.Core.Observability.MaintenanceMetrics>()?.UpdateCutsAwaitingSeal(
        await coordinator.GetCutsAwaitingSealAsync(CUTS_AWAITING_SEAL_COUNT_CAP, ct).ConfigureAwait(false));
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      integrityMetrics.UpdateLedgerBacklog(null);
      integrityMetrics.UpdateRepairRates(null);
      integrityMetrics.UpdateSealReading(null);
      sp.GetService<Whizbang.Core.Observability.MaintenanceMetrics>()?.UpdateCutsAwaitingSeal(null);
      LogLedgerBacklogRefreshFailed(_logger, ex);
    }
  }

  /// <summary>
  /// #3164: reads the integrity health findings, publishes them to their gauges, and hands the report built from the
  /// gauges' readings to the health log, on the instance holding the maintainer duty, ahead of the idle gate, so a service
  /// too busy for the sweep still states its health.
  /// </summary>
  /// <remarks>
  /// Its own read, after the backlog's, so a failure withdraws only this reading: logged with what failed, and nothing is
  /// reported for the tick. A canceled read is a stopping host and propagates.
  /// </remarks>
  /// <docs>resilience/stream-integrity#integrity-health-report</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerIntegrityHealthTests.cs</tests>
  private async Task _reportIntegrityHealthAsync(IServiceProvider sp, CancellationToken ct) {
    var integrity = sp.GetService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Messaging.StreamIntegrityOptions>>()?.Value;
    var integrityMetrics = sp.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
    if (integrity is null || integrityMetrics is null) {
      return;
    }
    try {
      integrityMetrics.UpdateIntegrityHealth(await sp.GetRequiredService<IWorkCoordinator>()
        .GetIntegrityHealthAsync(integrity.MaxRepairAttemptsPerBucket, ct).ConfigureAwait(false));
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      integrityMetrics.UpdateIntegrityHealth(null);
      LogIntegrityHealthReadFailed(_logger, ex);
      return;
    }
    sp.GetService<Whizbang.Core.Observability.IntegrityHealthLog>()?.Observe(
      integrityMetrics.HealthReport(sp.GetService<Whizbang.Core.Observability.MaintenanceMetrics>()),
      (sp.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());
  }

  [LoggerMessage(EventId = 89, Level = LogLevel.Warning,
    Message = "Integrity health read failed; the health gauges report nothing and no integrity health report is logged until a " +
              "later maintenance tick reads it (#3164)")]
  static partial void LogIntegrityHealthReadFailed(ILogger logger, Exception ex);

  // #2261, #2317: the close ratio and ETA over the rolling window, from the service's shared tally; null (no reading) when both are
  // switched off or the tally cannot be read.
  private static async Task<Whizbang.Core.Observability.RepairRatesReading?> _readRepairRatesAsync(
      IServiceProvider sp, IWorkCoordinator coordinator, Whizbang.Core.Messaging.StreamIntegrityOptions integrity,
      Whizbang.Core.Observability.LedgerBacklogSnapshot backlog, CancellationToken ct) {
    if (!_tallies(integrity)) {
      return null;
    }
    var window = TimeSpan.FromMinutes(integrity.CompletionWindowMinutes);
    var now = (sp.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
    if (await coordinator.GetIntegrityLedgerTallyAsync(now - window, ct).ConfigureAwait(false) is not { } tally) {
      return null;
    }
    var open = Whizbang.Core.Observability.IntegrityCompletion.RepairableOpenBuckets(backlog);
    return new Whizbang.Core.Observability.RepairRatesReading {
      Reported = true,
      CloseRatioPercent = integrity.RepairCloseRatioGaugeEnabled
        ? Whizbang.Core.Observability.IntegrityCompletion.RepairCloseRatioPercent(tally.Opened, tally.Closed)
        : null,
      EtaSeconds = integrity.BacklogEtaGaugeEnabled && open is { } buckets
        ? Whizbang.Core.Observability.IntegrityCompletion.BacklogEtaSeconds(buckets, tally.Opened, tally.Closed, window)
        : null,
    };
  }

  /// <summary>#2365: the most rows one task's count of the cuts the seal holds reads; at the cap it reads as at least that.</summary>
  private const int CUTS_AWAITING_SEAL_COUNT_CAP = 100_000;

  private static bool _tallies(Whizbang.Core.Messaging.StreamIntegrityOptions integrity) =>
    integrity.RepairCloseRatioGaugeEnabled || integrity.BacklogEtaGaugeEnabled;

  /// <summary>
  /// Adds the ledger buckets this instance's counters opened and closed since its last write to the service's shared
  /// tally (#2261), on every instance and every tick, ahead of the maintainer check.
  /// </summary>
  /// <remarks>
  /// The opened and closed counters are per process and start over on a restart; the progress and ETA gauges are per
  /// service and read a rolling window, so each instance contributes its own counts to one table the reporting instance
  /// reads. Only what the counters moved is written, and nothing when they did not move. A write that does not land is
  /// retried on the next tick with the counts it carried, so none are lost while the process lives; the counts of a
  /// process that stops between two ticks are. Skipped when both derived gauges are switched off.
  /// </remarks>
  /// <docs>resilience/stream-integrity#derived-completion-meters</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerIntegrityCompletionTests.cs</tests>
  private async Task _flushLedgerTallyAsync(IServiceProvider sp, CancellationToken ct) {
    var integrity = sp.GetService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Messaging.StreamIntegrityOptions>>()?.Value;
    var integrityMetrics = sp.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
    if (integrity is null || integrityMetrics is null || !_tallies(integrity)) {
      return;
    }
    var (opened, closed) = integrityMetrics.PendingLedgerTally();
    if (opened == 0 && closed == 0) {
      return;
    }
    var now = (sp.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
    var keepSince = now - (2 * TimeSpan.FromMinutes(integrity.CompletionWindowMinutes));
    try {
      if (await sp.GetRequiredService<IWorkCoordinator>()
            .IntegrityAddLedgerTallyAsync(now, opened, closed, keepSince, ct).ConfigureAwait(false)) {
        integrityMetrics.MarkLedgerTallied(opened, closed);
      }
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogLedgerTallyWriteFailed(_logger, ex);
    }
  }

  /// <summary>
  /// #3219: drains the sealed-epoch refold queue (#3205) and publishes the drain's reading, on every running instance and
  /// every tick, ahead of the maintainer check and the idle gate, whatever the integrity options say.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A commit that writes into a sealed digest epoch while another transaction holds the epoch's lock queues the refold
  /// instead of waiting for it, wherever a sealed epoch exists. The drain used to ride the closure, which runs only with
  /// sealing on and only once the idle gate lets the cycle through, so a host with sealing off never drained, and a busy
  /// host, the one whose contention fills the queue, deferred it. Draining is not the fleet-wide sweep the duty guards:
  /// each epoch is drained under a lock the drain only tries, so instances draining together never wait on each other or
  /// refold an epoch twice, and an instance of an older release holding the duty during a rolling deploy leaves nothing
  /// behind. A paused instance drains nothing.
  /// </para>
  /// <para>
  /// An epoch still queued after two intervals outlived at least one whole tick of every instance: the drain records it
  /// as the health fact <see cref="Observability.IntegrityHealthFacts.SEALED_EPOCH_REFOLDS_UNDRAINED"/>. A failed drain
  /// is logged with what failed and withdraws the gauges; a canceled one is a stopping host and propagates.
  /// </para>
  /// </remarks>
  /// <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerSealedEpochRefoldDrainTests.cs</tests>
  private async Task _drainSealedEpochRefoldsAsync(IServiceProvider sp, CancellationToken ct) {
    if (sp.GetService<Whizbang.Core.RunControl.WhizbangRunPermit>() is { IsRunning: false }) {
      return;
    }
    var integrityMetrics = sp.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
    try {
      var drain = await sp.GetRequiredService<IWorkCoordinator>().DrainSealedEpochRefoldsAsync(
        _options.SealedEpochRefoldsPerTick, 2 * TimeSpan.FromMinutes(_options.IntervalMinutes), ct).ConfigureAwait(false);
      integrityMetrics?.UpdateSealedEpochRefoldDrain(drain);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      integrityMetrics?.UpdateSealedEpochRefoldDrain(null);
      LogSealedEpochRefoldDrainFailed(_logger, ex);
    }
  }

  [LoggerMessage(EventId = 90, Level = LogLevel.Warning,
    Message = "Draining the sealed-epoch refold queue failed; the epochs it holds keep their stale folds, and a cut that " +
              "reaches them waits, until a later maintenance tick drains it (#3219)")]
  static partial void LogSealedEpochRefoldDrainFailed(ILogger logger, Exception ex);

  internal async Task RunMaintenanceOnceAsync(CancellationToken ct) {
    // #3290: the run requests that do not wait for the idle gate, on every tick and ahead of the gate below. #3344: before
    // the tick borrows its slot, because what a request runs may borrow a heavy one itself.
    await _isolatedAsync(RUN_REQUESTS_TASK, () => _runPendingRequestsAsync(ct)).ConfigureAwait(false);
    // #2910: on the maintainer, the pass and every step run on a heavy maintenance-lane slot, whose connection is closed
    // after the pass, so the backend that compiled the maintenance functions exits. Elsewhere, a plain scope.
    await using var scope = await MaintenanceLaneScope.CreateAsync(_scopeFactory, MaintenanceLaneSlot.Heavy, nameof(MaintenanceWorker), ct).ConfigureAwait(false);
    var sp = scope.ServiceProvider;
    // #2024: the integrity gauges first of the tick's own work, on every instance and every tick, ahead of the duty check and the idle gate.
    await _refreshLedgerGaugesAsync(sp, ct).ConfigureAwait(false);
    // #2261: this instance's opened and closed buckets into the service's tally, whoever reports it.
    await _flushLedgerTallyAsync(sp, ct).ConfigureAwait(false);
    // #3219: the sealed-epoch refold queue, on every running instance and ahead of the idle gate, whatever is configured.
    await _drainSealedEpochRefoldsAsync(sp, ct).ConfigureAwait(false);
    // The sweep is fleet-wide work on shared tables: with the maintainer duty assigned, its holder does it
    // once, rather than every instance sweeping the same rows (#1377), as the vacuum already does
    if (!_isThisInstancesTurn(sp)) {
      // #2256: the backlog is the holder's to report; a reading left from when this instance had the turn is withdrawn.
      var withdrawn = sp.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
      withdrawn?.UpdateLedgerBacklog(null);
      withdrawn?.UpdateRepairRates(null);
      withdrawn?.UpdateSealReading(null);
      var maintenance = sp.GetService<Whizbang.Core.Observability.MaintenanceMetrics>();
      maintenance?.UpdateCutsAwaitingSeal(null);
      // #3442: and the damaged indexes.
      maintenance?.UpdateDamagedIndexes(null);
      // #3378: the streams that wait for the end-of-life step are the holder's to report too.
      maintenance?.UpdateStreamDispositionBacklog(null, default);
      // #3164: the health report is the holder's too; what this instance logged is forgotten, so it states the whole
      // picture at once when it holds the duty again.
      withdrawn?.UpdateIntegrityHealth(null);
      sp.GetService<Whizbang.Core.Observability.IntegrityHealthLog>()?.Reset();
      LogSkippedNotMaintainer(_logger);
      return;
    }
    await _refreshLedgerBacklogAsync(sp, ct).ConfigureAwait(false);
    // #3164: the integrity health report, read and logged by the holder ahead of the idle gate, after the backlog and
    // seal readings it states.
    await _reportIntegrityHealthAsync(sp, ct).ConfigureAwait(false);
    var coordinator = sp.GetRequiredService<IWorkCoordinator>();

    // #1738: the append-to-archived policies, on every tick and ahead of the idle gate below. A background write to an
    // archived stream is refused inside the store, which reads the stored policy, so a policy must be in force soon after
    // a start even on a service too busy for the sweep. One small statement, and nothing to contend with.
    await _syncStreamTypePoliciesAsync(coordinator, sp, ct).ConfigureAwait(false);
    // #1725: the stored-metadata settings, for the same reason: every write path decides each event's metadata from them.
    await _syncEventStoreMetadataSettingsAsync(coordinator, sp, ct).ConfigureAwait(false);
    // #1739: the policies for rows of archived streams, for the same reason: an archive can run at any time, and it reads
    // them inside the database.
    await _syncArchivedStreamRowPoliciesAsync(coordinator, sp, ct).ConfigureAwait(false);
    // #2958: the safety sweep, for the same reason: a lease a release missed matters most while the service is busy,
    // which is exactly when the gated sweep below waits.
    await _releaseLapsedLeasesAsync(coordinator, ct).ConfigureAwait(false);
    // #3217: the tick steps, on every tick and ahead of the idle gate below: light, bounded work that has to keep moving
    // while the service is busy, such as the origin-position walk's asks. Resolved inside the isolation, so a step that
    // cannot be built fails this task by name and never the tick.
    await _isolatedAsync("maintenance_tick_steps", () => _runTickStepsAsync(sp, ct)).ConfigureAwait(false);

    if (_housekeeping is null) {
      await _runPassWithWaitingRequestsAsync(coordinator, sp, MaintenanceRunAdmission.Ungated, ct).ConfigureAwait(false);
      return;
    }

    // Settledness is measured SERVICE-wide from the shared store. An instance reading its own
    // local view sees "idle" the moment it finishes its slice, while peers still hold leases on
    // the very rows this sweep would contend with.
    ServiceBacklog? backlog;
    try {
      backlog = await coordinator.CountServiceBacklogAsync(ct).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      // Unmeasured, not busy. Falling through as null keeps prior behavior; treating a failed
      // read as "busy" would let one broken query disable cleanup for the life of the process.
      LogSettlednessProbeFailed(_logger, ex);
      backlog = null;
    }

    var decision = _housekeeping.TryBegin(HousekeepingCoordinator.Activity.Maintenance, backlog);
    // #2288: the first deferral of a run goes to the store, so the forced-pass ceiling survives a restart.
    await HousekeepingDeferralStore.RecordAsync(coordinator, decision, _logger, ct).ConfigureAwait(false);
    if (!decision.Granted) {
      var logged = _orUnmeasured(backlog);
      LogMaintenanceDeferred(
        _logger, decision.Reason,
        logged.UnprocessedInboxRows, logged.ActiveLeasedRows,
        logged.PendingOutboxRows, logged.PendingPerspectiveRows, logged.PendingIdleRows, logged.NonIntegrityWorkRows ?? -1);
      return;
    }

    if (decision.Reason == HousekeepingCoordinator.Verdict.ProceedDeferralLimit) {
      // Reaching this branch means the service did not settle once across the whole deferral
      // window — worth surfacing on its own, separately from the sweep it is about to run.
      var logged = _orUnmeasured(backlog);
      LogMaintenanceForcedAfterDeferrals(
        _logger, logged.UnprocessedInboxRows, logged.ActiveLeasedRows,
        logged.PendingOutboxRows, logged.PendingPerspectiveRows, logged.PendingIdleRows, logged.NonIntegrityWorkRows ?? -1);
    }

    try {
      await _runPassWithWaitingRequestsAsync(coordinator, sp, _admissionOf(decision.Reason), ct).ConfigureAwait(false);
    } finally {
      // In a finally: a sweep that throws and never releases its slot would disable maintenance
      // for the lifetime of the process.
      _housekeeping.End(HousekeepingCoordinator.Activity.Maintenance);
      // A pass that ended re-arms the stored ceiling for every instance (#2288), as End re-arms the in-memory one.
      await HousekeepingDeferralStore.ClearAsync(coordinator, decision, _logger).ConfigureAwait(false);
    }
  }

  // #2752: what started a pass; #3290: one a run request asked for is on demand.
  private static MaintenanceRunTrigger _triggerOf(long pass, bool onDemand) {
    if (onDemand) {
      return MaintenanceRunTrigger.OnDemand;
    }
    return pass == 1 ? MaintenanceRunTrigger.FirstAfterStart : MaintenanceRunTrigger.Interval;
  }

  // #2752: how the gate let the pass through, for its steps. Only a granted verdict reaches here.
  private static MaintenanceRunAdmission _admissionOf(HousekeepingCoordinator.Verdict granted) => granted switch {
    HousekeepingCoordinator.Verdict.ProceedDeferralLimit => MaintenanceRunAdmission.ForcedAfterDeferrals,
    HousekeepingCoordinator.Verdict.ProceedUnmeasured => MaintenanceRunAdmission.Unmeasured,
    _ => MaintenanceRunAdmission.Settled,
  };

  /// <summary>
  /// Starts a pass (#2752): counts it, makes the context its steps are given, and logs and meters why it runs.
  /// </summary>
  /// <docs>fundamentals/workers/maintenance-steps#observing-a-pass</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceRunContextTests.cs:EachPass_LogsItsTriggerAndAdmissionAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceRunContextTests.cs:EachPass_IsCounted_TaggedByTriggerAndAdmissionAsync</tests>
  private MaintenanceRunContext _beginPass(IServiceProvider sp, MaintenanceRunAdmission admission, bool onDemand, CancellationToken ct) {
    // #3290: a pass a run request asked for is not one of the interval's passes, so it leaves their count alone.
    var pass = onDemand ? Interlocked.Read(ref _passes) : Interlocked.Increment(ref _passes);
    var context = new MaintenanceRunContext {
      Services = sp,
      Trigger = _triggerOf(pass, onDemand),
      Admission = admission,
      StartedAt = (sp.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow(),
      Pass = pass,
      Role = MaintenanceRunContext.RoleOf(sp),
      Interval = TimeSpan.FromMinutes(_options.IntervalMinutes),
      CancellationToken = ct,
    };
    LogPassStarted(_logger, pass, context.Trigger, admission, context.Role);
    metrics?.RecordPass(context.Trigger, admission);
    return context;
  }

  // A guard decides only the rows it names; a row it leaves out is deferred and asked again later,
  // never destroyed by omission.
  private static Whizbang.Core.Lifecycle.PerspectiveRowDecision _decisionFor(
      IReadOnlyDictionary<Guid, Whizbang.Core.Lifecycle.PerspectiveRowDecision> decisions, Guid rowId, DateTimeOffset defaultDefer) =>
    decisions.TryGetValue(rowId, out var decision) ? decision : Whizbang.Core.Lifecycle.PerspectiveRowDecision.Defer(defaultDefer);

  // What a log line reports for a backlog the probe could not measure: -1 in every count, so
  // "unmeasured" never reads as "empty".
  private static readonly ServiceBacklog _unmeasuredBacklog = new() {
    UnprocessedInboxRows = -1,
    ActiveLeasedRows = -1,
    PendingOutboxRows = -1,
    PendingPerspectiveRows = -1,
    PendingIdleRows = -1,
    NonIntegrityWorkRows = -1,
  };

  // The backlog a log line reports. One place, because only a deferral can see an unmeasured backlog (a
  // slot already held refuses before settledness is asked); the forced pass is always measured.
  private static ServiceBacklog _orUnmeasured(ServiceBacklog? backlog) => backlog ?? _unmeasuredBacklog;

  /// <summary>Type names for a log line: the simple name of each normalized assembly-qualified name.</summary>
  private static string _shortTypeNames(IReadOnlyList<string> normalizedNames)
    => string.Join(", ", normalizedNames.Select(n => n.Split(',')[0].Split('.')[^1]));

  /// <summary>
  /// A stream-integrity feature that is off leaves nothing behind. The dispatch seams enforce that for
  /// the rows they reach; rows parked by retry backoff, minted before the operator opted out, or delivered
  /// by a peer that does not know would otherwise wait out their schedule (or sit unpublished for as long
  /// as the feature is off), so the sweep drops them here. A feature that is on is never touched.
  /// Best-effort: a failing sweep is logged with its consequence and the cycle continues; cancellation
  /// is shutdown and propagates.
  /// </summary>
  private async Task _sweepIntegrityTrafficAsync(
      IWorkCoordinator coordinator, IServiceProvider sp,
      Whizbang.Core.Messaging.StreamIntegrityOptions? integrity, CancellationToken ct) {
    var inboxTypes = IntegrityTraffic.InboxTypesToDiscard(integrity);
    var outboxTypes = IntegrityTraffic.OutboxTypesToDiscard(integrity);
    if (inboxTypes.Count == 0 && outboxTypes.Count == 0) {
      return;
    }
    try {
      var inboxDiscarded = inboxTypes.Count == 0 ? 0
        : await coordinator.DiscardPendingInboxMessagesAsync(inboxTypes, ct).ConfigureAwait(false);
      var outboxDiscarded = outboxTypes.Count == 0 ? 0
        : await coordinator.DiscardPendingOutboxMessagesAsync(outboxTypes, ct).ConfigureAwait(false);
      var sweepMetrics = sp.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
      _recordIntegrityDiscard(sweepMetrics, inboxDiscarded, "inbox", inboxTypes);
      _recordIntegrityDiscard(sweepMetrics, outboxDiscarded, "outbox", outboxTypes);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogIntegritySweepFailed(_logger, ex);
    }
  }

  private void _recordIntegrityDiscard(
      Whizbang.Core.Observability.StreamIntegrityMetrics? metrics, long discarded, string table, IReadOnlyList<string> types) {
    if (discarded <= 0) {
      return;
    }
    if (_logger.IsEnabled(LogLevel.Information)) {
      var typeNames = _shortTypeNames(types);
      LogIntegrityRowsDiscarded(_logger, discarded, table, typeNames);
    }
    metrics?.RepairTrafficDiscarded.Add(discarded,
      new KeyValuePair<string, object?>("role", "maintenance_sweep"), new KeyValuePair<string, object?>("table", table));
  }

  /// <summary>
  /// One maintenance cycle: its tasks in order, each run through <see cref="_isolatedAsync"/>.
  /// </summary>
  /// <remarks>
  /// <para>
  /// #2174: a task that threw used to end the cycle, so every task after it was skipped. When the maintenance call timed
  /// out on a large backlog, a service ran none of the perspective row sweeps, the lifecycle-completion cleanup, the
  /// offload sweep, bloat detection, the stuck-row sentinel or the registered steps for days, although none of them
  /// depended on it. The cycle is therefore a list of named tasks and the loop isolates each one: a failure is logged by
  /// the task's name with its exception and the next task runs. A task added to the list is isolated without asking.
  /// </para>
  /// <para>
  /// The one dependency is kept in the data, not in the order: the reap may delete only what the destruction hooks were
  /// given, so the batch starts empty and a failed read leaves it empty (nothing is reaped this cycle), and the
  /// PostDestruction hooks fire only after a maintenance call that committed.
  /// </para>
  /// </remarks>
  /// <docs>operations/infrastructure/maintenance#a-failed-task-does-not-stop-the-cycle</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs</tests>
  private async Task _runMaintenanceCycleAsync(
      IWorkCoordinator coordinator, IServiceProvider sp, MaintenanceRunAdmission admission, CancellationToken ct,
      MaintenancePassRecorder? recorder = null) {
    var pass = _beginPass(sp, admission, onDemand: recorder?.OnDemand == true, ct);
    // The ledger gauges are published at the start of every tick (_refreshLedgerGaugesAsync, #2024), not here.
    var integrity = sp.GetService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Messaging.StreamIntegrityOptions>>()?.Value;
    // #2174: empty until the destruction read succeeds, so a failed read reaps nothing rather than everything.
    var destruction = DestructionBatch.Seen([]);

    (string Name, Func<Task> Run)[] tasks = [
      // Publish debug retention and every configured retention window BEFORE the sweep reads them. The sweep decides
      // from stored settings, not from this process's options, and nothing used to write them, so enabling debug
      // retention marked rows the sweep then deleted, and every other window needed hand-written SQL. One write per
      // cycle rather than at startup, so a configuration change takes effect without a restart and a stale value cannot
      // outlive the option that set it.
      ("retention_settings_sync", () => _syncRetentionSettingsAsync(coordinator, sp, ct)),
      // Reap-driven ephemeral snapshots: run BEFORE perform_maintenance so a snapshot rewind-floor exists for every
      // (stream, perspective) whose consumed, aged-past-grace ephemeral bodies the reaper (Task 8) is about to delete.
      // This is what makes the coverage gate safe on low-volume / idle streams.
      ("reap_driven_snapshots", () => _reapDrivenEphemeralSnapshotAsync(coordinator, sp, ct)),
      // E2 PreDestruction hooks: run BEFORE the reap so a registered IDestructionHook can preserve / compact / archive
      // each ephemeral body before Task 8 deletes it. Its preserve-work commits before the subsequent
      // PerformMaintenanceAsync (a separate call), satisfying the "durable before delete" ordering. Inert without a
      // registered hook.
      ("ephemeral_destruction_hooks", async () => destruction = await _runPreDestructionHooksAsync(coordinator, sp, ct)),
      ("digest_epoch_closure", () => _closeDigestEpochsAsync(
        coordinator, integrity, sp.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>(), ct)),
      ("integrity_traffic_sweep", () => _sweepIntegrityTrafficAsync(coordinator, sp, integrity, ct)),
      // The maintenance call, then the E2 PostDestruction hooks (detached, after the reap committed).
      ("perform_maintenance", () => _performMaintenanceAsync(coordinator, sp, destruction, ct)),
      ("lifecycle_completion_cleanup", () => _cleanupLifecycleCompletionsAsync(coordinator, ct)),
      // #2354: what cleanup and integrity record about their own work rests for its category's period, then goes.
      ("operational_retention", () => _sweepOperationalRetentionAsync(coordinator, sp, ct)),
      // #2273: the handled ledger, kept to the repair receptor lookback. The completion records every handled event on
      // any driver, so this runs whether or not integrity is on. Before the steps, so the coverage start moves before the
      // partition step drops the partitions behind it.
      ("handled_ledger_sweep", () => _sweepHandledLedgerAsync(coordinator, sp, integrity, ct)),
      ("ephemeral_pointer_prune", () => _pruneAncientEphemeralPointersAsync(coordinator, sp, ct)),
      // Passive offload-claim sweep: drain the expired half of the blob ledger (delete the blob, then remove the row,
      // successes only). Age-based (fan-out safe: no consumer's action can break a sibling's download) and fleet-elected
      // (settings CAS watermark), so N replicas never issue N delete storms against one container.
      ("offload_claim_sweep", () => _sweepExpiredOffloadClaimsAsync(coordinator, sp, ct)),
      // The perspective-row retention sweeps (the [RowTtl]/max-age ladder and the [RowCap] overflow eviction), fronted by
      // the pre-destruction seam: registered guards are offered the exact set the sweeps would destroy and may defer or
      // cancel per row before anything dies. This is the sweeps' production invocation; the SQL alone has no caller.
      ("perspective_row_sweeps", () => _sweepPerspectiveRowsAsync(coordinator, sp, ct)),
      // Detect space held but unusable: churn leaves free space inside pages that autovacuum returns to the free space
      // map but never to the OS, and a dropped column leaves bytes that autovacuum can never reclaim at all. Detection
      // RECORDS the rewrite request; the post-ready Rewrite startup step performs it.
      ("table_rewrite_detection", () => _rewriteBloatedTablesAsync(coordinator, sp, ct)),
      // v0.657 slice 5: structural stuck-row sentinel, after the regular maintenance cycle so backings that don't
      // implement it (default no-op returning empty list) pay zero cost.
      ("stuck_row_sentinel", () => _options.StuckRowSentinelEnabled ? _runStuckRowSentinelAsync(coordinator, ct) : Task.CompletedTask),
      // #2117: the rows the sentinel reports past the dispatcher's ceiling are concluded here, since the dispatcher that
      // enforces it never saw them.
      ("exhausted_inbox_conclusion",
        () => _options.ConcludeExhaustedInboxRows ? _concludeExhaustedInboxRowsAsync(coordinator, sp, ct) : Task.CompletedTask),
      // Steps other packages add. Last, so everything they read has been through this cycle's own housekeeping first.
      ("maintenance_steps", () => _runMaintenanceStepsAsync(pass, recorder)),
    ];

    foreach (var (name, run) in tasks) {
      // #3290: a request names tasks and steps; the steps' task runs whenever any step may, and filters them itself.
      if (name == MAINTENANCE_STEPS_TASK) {
        await _isolatedAsync(name, run).ConfigureAwait(false);
      } else if (recorder?.Runs(name) != false) {
        await _isolatedAsync(name, run, recorder).ConfigureAwait(false);
      }
    }
  }

  /// <summary>
  /// Runs one task of the cycle. A failure is logged with the task's name and its exception, and the cycle goes on to
  /// the next task (#2174); cancellation is shutdown and propagates.
  /// </summary>
  /// <docs>operations/infrastructure/maintenance#a-failed-task-does-not-stop-the-cycle</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:AFailedTask_IsLoggedByName_AndEveryLaterTaskStillRunsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:Cancellation_StillStopsTheCycleAsync</tests>
  private async Task _isolatedAsync(string taskName, Func<Task> run, MaintenancePassRecorder? recorder = null) {
    var started = recorder?.Start();
    try {
      await run().ConfigureAwait(false);
      _ran(taskName);
      recorder?.Record(taskName, started!.Value, RunTaskOutcome.Ran);
    } catch (OperationCanceledException) {
      // Shutdown, as every step of the cycle treats it: it ends the cycle instead of being logged and passed over.
      throw;
    } catch (Exception ex) {
      LogMaintenanceTaskFailed(_logger, taskName, ex);
      _failed(taskName);
      recorder?.Record(taskName, started!.Value, RunTaskOutcome.Failed, ex.Message);
    }
  }

  // Round 11 (#3068): the cycles in a row each task or step has failed, by name. A name leaves once it runs again, so the
  // map holds only what is failing now.
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _failedInARow = new(StringComparer.Ordinal);

  /// <summary>
  /// Round 11 (#3068): a task or step that failed is counted by name, and the failure that makes
  /// <see cref="MaintenanceWorkerOptions.FailedCyclesBeforeError"/> in a row is reported once, as an error. A step that
  /// fails every cycle was only a warning per cycle: the origin-position fill timed out cycle after cycle and stopped the
  /// walks it runs, and nothing but a log search showed it.
  /// </summary>
  /// <docs>operations/infrastructure/maintenance#a-task-that-keeps-failing-is-reported</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:AStepFailingCycleAfterCycle_IsCountedEachCycle_AndReportedOnceAtTheConfiguredRunAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:ABuiltInTaskFailingCycleAfterCycle_IsReportedByItsNameAsync</tests>
  private void _failed(string name) {
    var run = _failedInARow.AddOrUpdate(name, 1, static (_, n) => n + 1);
    metrics?.RecordTaskFailed(name, run);
    if (run == Math.Max(1, _options.FailedCyclesBeforeError)) {
      LogMaintenanceTaskFailingRepeatedly(_logger, name, run);
    }
  }

  /// <summary>
  /// Round 11 (#3068): a task or step that ran ends its run of failures; one whose run had been reported says it recovered.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:AStepThatRecovers_ReportsItsRecovery_AndAFreshRunCountsFromOneAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:AStepThatRecovers_WithNoMetrics_StillReportsItsRecoveryAsync</tests>
  private void _ran(string name) {
    if (!_failedInARow.TryRemove(name, out var run)) {
      return;
    }
    metrics?.RecordTaskRan(name);
    if (run >= Math.Max(1, _options.FailedCyclesBeforeError)) {
      LogMaintenanceTaskRecovered(_logger, name, run);
    }
  }

  /// <summary>
  /// The maintenance call, its per-task report, and the PostDestruction hooks once the reap it ran has committed. A task
  /// the database reports failed (status <c>failed: ...</c>, #2174) is a warning by name; the call's other tasks ran.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:ATaskTheDatabaseReportsFailed_IsLoggedAsAWarningByNameAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:TheDestructionReadFailing_GivesTheReapNothing_AndTheCycleGoesOnAsync</tests>
  private async Task _performMaintenanceAsync(
      IWorkCoordinator coordinator, IServiceProvider sp, DestructionBatch destruction, CancellationToken ct) {
    var results = destruction.ReapOnly is null
      ? await coordinator.PerformMaintenanceAsync(ct)
      : await coordinator.PerformMaintenanceAsync(destruction.ReapOnly, ct);
    var sweptRows = 0L;
    foreach (var r in results) {
      sweptRows += Math.Max(0, r.RowsAffected);
      if (r.Status.StartsWith(FAILED_STATUS, StringComparison.Ordinal)) {
        LogMaintenanceTaskFailedInDatabase(_logger, r.TaskName, r.DurationMs, r.Status);
      } else {
        LogMaintenanceResult(_logger, r.TaskName, r.RowsAffected, r.DurationMs);
      }
      // Fleet-visible per-task outcomes (row retention's "is it working" signal rides
      // task=reap_expired_perspective_rows). Optional: null when metrics aren't registered.
      metrics?.Record(r.TaskName, r.RowsAffected, r.DurationMs);
      _recordLedgerTrim(sp, r);
    }
    // Volume rollup: total rows the sweep touched, on the cross-activity housekeeping meter.
    sp.GetService<Whizbang.Core.Observability.HousekeepingMetrics>()
      ?.RecordItems(HousekeepingCoordinator.Activity.Maintenance, sweptRows);

    await _firePostDestructionHooksAsync(sp, destruction, ct);
  }

  /// <summary>
  /// Digest-epoch closure (migration 092). The substrate is inert without a caller: nothing else advances the frontier,
  /// and an unclosed frontier means manifests keep re-aggregating live history. The settle window is the AUDIT's settle
  /// window on purpose: closure and the audit must agree on what "settled" means, or a seal could disagree with a
  /// manifest folded over the same range. Best-effort: the frontier just advances on a later cycle.
  /// </summary>
  private async Task _closeDigestEpochsAsync(
      IWorkCoordinator coordinator, Whizbang.Core.Messaging.StreamIntegrityOptions? integrity,
      Whizbang.Core.Observability.StreamIntegrityMetrics? metrics, CancellationToken ct) {
    if (integrity is null) {
      return;
    }
    try {
      // #2363: a cut waits for the seal only while sealing runs, so turning sealing off never leaves cuts waiting for a
      // seal that cannot come. Written every cycle; the store rewrites a setting only when it changed.
      await coordinator.SetCutGatesAsync(integrity.Sealing.Enabled, integrity.Sealing.CutWaitsForConsumers, ct)
        .ConfigureAwait(false);
      if (!integrity.Sealing.Enabled) {
        return;
      }
      // #3087: one epoch per statement, up to the cycle's cap, and the heal queue drained once beside them.
      var closed = await coordinator.CloseDigestEpochCycleAsync(
        integrity.AuditSettleWindowMinutes * 60, integrity.Sealing.MaxClosuresPerCycle, integrity.Sealing.EpochWidth, ct);
      if (closed > 0) {
        metrics?.EpochsSealed.Add(closed);
        LogEpochsClosed(_logger, closed);
      }
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogEpochClosureFailed(_logger, ex);
    }
  }

  /// <summary>
  /// #2354: the operational retention sweep. Each batch removes, per Rolling table, the closed rows past their
  /// category's resting period; the cycle repeats while a table came back with a full batch, up to
  /// <see cref="OperationalRetentionOptions.MaxBatchesPerCycle"/>, so a backlog drains over several cycles instead of
  /// holding one. The last batch's reading is what the per-category gauges report. A host that registered no options
  /// sweeps with the defaults, so bookkeeping rolls off without configuration.
  /// </summary>
  private static async Task _sweepOperationalRetentionAsync(IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    var options = sp.GetService<IOptions<OperationalRetentionOptions>>()?.Value ?? new OperationalRetentionOptions();
    if (!options.Enabled) {
      return;
    }
    var metrics = sp.GetService<MaintenanceMetrics>();
    var retention = options.RetentionByCategory();
    IReadOnlyList<OperationalRetentionSweepResult> reading = [];
    for (var batch = 0; batch < options.MaxBatchesPerCycle; batch++) {
      reading = await coordinator.SweepOperationalRetentionAsync(retention, options.BatchSize, ct).ConfigureAwait(false);
      foreach (var result in reading) {
        metrics?.RecordOperationalRowsExpired(result.Category, result.Expired);
      }
      if (!reading.Any(r => r.Expired >= options.BatchSize)) {
        break;
      }
    }
    metrics?.UpdateOperationalRetention(reading);
    // #2363: the carried detail of cuts rests like every operational record, then rolls off. It is columns on digest
    // buckets that stay, not rows the table sweep removes, so it has its own bounded pass.
    var carriedRest = options.RetentionFor(OperationalCategory.CarriedDetail);
    for (var batch = 0; batch < options.MaxBatchesPerCycle; batch++) {
      var cleared = await coordinator.RollOffCarriedDetailAsync(carriedRest, options.BatchSize, ct).ConfigureAwait(false);
      metrics?.RecordOperationalRowsExpired(OperationalCategory.CarriedDetail, cleared);
      if (cleared < options.BatchSize) {
        break;
      }
    }
  }

  /// <summary>
  /// Lifecycle-completion markers. IWorkCoordinator has always exposed this sweep and migration 035 documented the table
  /// as periodically cleaned, but no production path ever called it, so the table grew once per event forever while
  /// appearing to have retention. Best-effort: a failed sweep is logged with the retention it was trying to apply so a
  /// permanently detached sweep is visible instead of silently reverting to unbounded growth.
  /// </summary>
  private async Task _cleanupLifecycleCompletionsAsync(IWorkCoordinator coordinator, CancellationToken ct) {
    if (_options.LifecycleCompletionRetentionDays <= 0) {
      return;
    }
    try {
      var retention = TimeSpan.FromDays(_options.LifecycleCompletionRetentionDays);
      var removed = await coordinator.CleanupLifecycleCompletionsAsync(retention, ct);
      if (removed > 0) {
        LogLifecycleCompletionsPurged(_logger, removed, _options.LifecycleCompletionRetentionDays);
      }
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogLifecycleCompletionPurgeFailed(_logger, _options.LifecycleCompletionRetentionDays, ex);
    }
  }

  /// <summary>
  /// Tier-2 deep maintenance (E1 #13b3): prune ancient ephemeral pointers. The backing SQL self-gates on the opt-in flag
  /// (disabled by default) and a ~monthly interval, so this per-cycle call is a cheap no-op when disabled or not due.
  /// While a drain has more to read, short calls follow one another within the cycle's budget (#3354).
  /// Best-effort: a prune failure is logged and never fails the cycle.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerPointerPruneTests.cs</tests>
  private async Task _pruneAncientEphemeralPointersAsync(IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    var rows = 0L;
    try {
      var budget = _ephemeralOptions(sp).PointerPrune.CycleBudget;
      var deferred = await EphemeralPointerPruneDrain.RunAsync(
        coordinator, sp.GetService<IHeavyWorkAdmission>(), budget, sp.GetService<TimeProvider>() ?? TimeProvider.System,
        pruned => rows += pruned, ct).ConfigureAwait(false);
      if (deferred) {
        LogHeavyWorkDeferred(_logger, "ephemeral_pointer_prune", EphemeralPointerPruneDrain.HEAVY_WORK_KIND);
      }
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogPointerPruneFailed(_logger, ex);
    } finally {
      if (rows > 0) {
        LogPointerPrune(_logger, rows);
      }
    }
  }

  /// <summary>
  /// Keeps the handled ledger to the repair receptor lookback (#2273). Best-effort: a failed sweep is logged with the
  /// window it was applying and retried next cycle; cancellation is shutdown and propagates.
  /// </summary>
  /// <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerBestEffortStepsTests.cs:HandledLedger_IsSweptEveryCycle_ToTheRepairReceptorLookback_AtTheHostsTimeAsync</tests>
  private async Task _sweepHandledLedgerAsync(
      IWorkCoordinator coordinator, IServiceProvider sp, Whizbang.Core.Messaging.StreamIntegrityOptions? integrity, CancellationToken ct) {
    var keep = (integrity ?? new Whizbang.Core.Messaging.StreamIntegrityOptions()).RepairReceptorLookback;
    var now = (sp.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
    try {
      var removed = await coordinator.SweepHandledLedgerAsync(now, keep, ct).ConfigureAwait(false);
      if (removed > 0) {
        LogHandledLedgerSwept(_logger, removed, keep);
      }
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogHandledLedgerSweepFailed(_logger, keep, ex);
    }
  }

  /// <summary>
  /// #3217: runs the registered tick steps (<see cref="IMaintenanceTickStep"/>), in registration order, each given the
  /// tick's context and isolated by its name: one that throws is logged and counted as a failed task, and the next runs;
  /// cancellation is shutdown and propagates.
  /// </summary>
  /// <docs>fundamentals/workers/maintenance-steps#maintenance-steps</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTickStepTests.cs:ATickStep_RunsOnEveryTick_WhileTheIdleGateDefers_AndAPassStepOnlyInTheAdmittedPassAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTickStepTests.cs:ATickStepThatThrows_IsLoggedByName_AndTheNextTickStepAndThePassStillRunAsync</tests>
  private async Task _runTickStepsAsync(IServiceProvider sp, CancellationToken ct) {
    var steps = sp.GetServices<IMaintenanceTickStep>().ToList();
    if (steps.Count == 0) {
      return;
    }
    var context = new MaintenanceTickContext {
      Services = sp,
      StartedAt = (sp.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow(),
      Interval = TimeSpan.FromMinutes(_options.IntervalMinutes),
      CancellationToken = ct,
    };
    foreach (var step in steps) {
      await _isolatedAsync(step.Name, () => step.RunTickAsync(context)).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Runs the steps other packages registered, in registration order, each given the pass's context (#2752). Best-effort
  /// per step: a step that throws is logged by name and the next one runs; cancellation is shutdown and propagates.
  /// </summary>
  /// <remarks>
  /// The steps are resolved here, inside the isolated task, so a step whose construction throws fails this task by name
  /// rather than the pass.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceRunContextTests.cs:TheContext_CarriesTheCyclesFacts_ScopeClockTokenIntervalAndStepCountAsync</tests>
  private async Task _runMaintenanceStepsAsync(MaintenanceRunContext pass, MaintenancePassRecorder? recorder = null) {
    // #3290: a request runs only the steps it names.
    var steps = pass.Services.GetServices<IMaintenanceStep>().Where(s => recorder?.Runs(s.Name) != false).ToList();
    var context = pass with { StepCount = steps.Count };
    foreach (var step in steps) {
      var started = recorder?.Start();
      try {
        if (await _runStepAsync(step, context).ConfigureAwait(false)) {
          _ran(step.Name);
          recorder?.Record(step.Name, started!.Value, RunTaskOutcome.Ran);
        } else {
          recorder?.Record(step.Name, started!.Value, RunTaskOutcome.Skipped, HEAVY_STEP_PUT_OFF);
        }
      } catch (OperationCanceledException) {
        throw;
      } catch (Exception ex) {
        LogMaintenanceStepFailed(_logger, step.Name, ex);
        _failed(step.Name);
        recorder?.Record(step.Name, started!.Value, RunTaskOutcome.Failed, ex.Message);
      }
    }
  }

  /// <summary>
  /// Runs one step; a heavy step (#2913) only inside a server-wide admission, released when it returns or throws, and
  /// not at all for this pass when the admission defers it. Says whether the step ran: one put off neither ran nor failed.
  /// </summary>
  private async Task<bool> _runStepAsync(IMaintenanceStep step, MaintenanceRunContext context) {
    if (step is not IHeavyMaintenanceStep heavy) {
      await step.RunAsync(context).ConfigureAwait(false);
      return true;
    }
    if (context.Pass < _firstHeavyPass(context.Services)) {
      LogHeavyStepPutOffAfterStart(_logger, step.Name, context.Pass);
      return false;
    }
    var (admitted, lease) = await _admitAsync(context.Services, heavy.HeavyWorkKind, context.CancellationToken).ConfigureAwait(false);
    if (!admitted) {
      LogHeavyWorkDeferred(_logger, step.Name, heavy.HeavyWorkKind);
      return false;
    }
    await using (lease) {
      await step.RunAsync(context).ConfigureAwait(false);
    }
    return true;
  }

  /// <summary>
  /// The first pass after a start on which heavy steps run (#2914): 2 plus a share of
  /// <see cref="HeavyWorkOptions.StartupDeferralPasses"/> drawn once per start, so a fleet restarted or upgraded together
  /// does not run every database's catch-up work in its first pass; 1 when the deferral is 0.
  /// </summary>
  private long _firstHeavyPass(IServiceProvider services) {
    if (_firstHeavyPassDrawn == 0) {
      var passes = (services.GetService<IOptions<HeavyWorkOptions>>()?.Value ?? new HeavyWorkOptions()).StartupDeferralPasses;
      _firstHeavyPassDrawn = passes <= 0 ? 1 : 2 + (long)(Random.NextDouble() * passes);
    }
    return _firstHeavyPassDrawn;
  }

  // #2914: drawn on the first heavy step of this process; 0 until then.
  private long _firstHeavyPassDrawn;

  /// <summary>
  /// Asks the server-wide admission of heavy work (#2913) to run <paramref name="kind"/>: admitted, with a lease to
  /// dispose (none where no admission is registered), or deferred.
  /// </summary>
  private static async Task<(bool Admitted, IAsyncDisposable? Lease)> _admitAsync(IServiceProvider services, string kind, CancellationToken ct) {
    if (services.GetService<IHeavyWorkAdmission>() is not { } admission) {
      return (true, null);
    }
    var lease = await admission.TryAdmitAsync(kind, ct).ConfigureAwait(false);
    return (lease is not null, lease);
  }

  // Snapshots each (stream, perspective) the reaper is about to strand, using the runner's bootstrap hook.
  // No-op without a runner registry (non-perspective host) or without ephemeral bodies. Per-pair failures
  // are logged, never fatal — a snapshot failure just leaves the body for a later cycle (the coverage gate
  // holds it), it never loses data.

  /// <summary>
  /// Detects tables holding space they cannot use, and RECORDS that a rewrite is owed — it never
  /// performs one. Executing a rewrite takes an ACCESS EXCLUSIVE lock, and the runtime
  /// maintenance cadence was always the wrong window for that; the post-ready <c>Rewrite</c>
  /// startup step performs the recorded requests under the maintainer duty, in the window they
  /// should always have had (see <c>TableRewriteStartupStep</c>).
  /// </summary>
  /// <remarks>
  /// Candidates come from <c>wh_tables_needing_rewrite()</c>, which re-measures each one, so an
  /// already-rewritten table yields nothing. Recording is what makes the next boot's step pick
  /// the table up deterministically instead of depending on the bloat still measuring over
  /// threshold at that moment; a candidate already recorded is not re-recorded.
  /// </remarks>
  /// <summary>
  /// Drains the expired half of the offload-claim ledger. The invariant: the ledger row outlives
  /// the blob, never the reverse — rows are removed ONLY for blobs whose delete succeeded (missing
  /// counts; <c>IMessageBodyStore.DeleteAsync</c> is idempotent on not-found), so a failed delete
  /// keeps its row and is retried next sweep. A claim whose provider has no registered store keeps
  /// its row as the operator's signal rather than being silently dropped.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "The sweep's invariant is that a ledger row outlives its blob, so every branch is about whether a row may be removed: no expiry configured, no claim, no registered store for the provider, a delete that threw, or a short page that ends the sweep. The branches are the invariant.")]
  private async Task _sweepExpiredOffloadClaimsAsync(
      IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    var opts = sp.GetService<Microsoft.Extensions.Options.IOptionsMonitor<Whizbang.Core.Offloads.MessageBodyOffloadOptions>>()?.CurrentValue;
    var expiry = opts?.PassiveExpiry;
    if (expiry is null) {
      return; // null is the off switch: the provider-side lifecycle rule is the only cleanup.
    }
    try {
      if (!await coordinator.TryClaimOffloadSweepAsync(opts!.PassiveSweepClaimWindow, ct)) {
        return; // another replica won this window's sweep.
      }
      for (var batch = 0; batch < opts.PassiveSweepMaxBatchesPerCycle; batch++) {
        var expired = await coordinator.GetExpiredOffloadClaimsAsync(expiry.Value, opts.PassiveSweepBatchSize, ct);
        if (expired.Count == 0) {
          break;
        }
        var deleted = new List<string>(expired.Count);
        foreach (var group in expired.GroupBy(c => c.ProviderName)) {
          var store = sp.GetKeyedService<Whizbang.Core.Offloads.IMessageBodyStore>(group.Key);
          if (store is null) {
            LogOffloadSweepProviderMissing(_logger, group.Key, group.Count());
            continue;
          }
          foreach (var claim in group) {
            ct.ThrowIfCancellationRequested();
            try {
              // Delete keys off StorageKey + provider; the remaining claim fields are upload-time
              // metadata a delete does not need, so they are reconstructed as defaults.
              await store.DeleteAsync(
                new Whizbang.Core.Offloads.MessageBodyClaim(
                  claim.ProviderName, claim.StorageKey, 0, string.Empty, string.Empty, default),
                options: null, ct);
              deleted.Add(claim.StorageKey);
            } catch (OperationCanceledException) {
              throw;
            } catch (Exception ex) {
              LogOffloadBlobDeleteFailed(_logger, ex, claim.StorageKey, claim.ProviderName);
            }
          }
        }
        if (deleted.Count > 0) {
          await coordinator.RemoveOffloadClaimsAsync(deleted, ct);
          LogOffloadSweepBatch(_logger, deleted.Count, expired.Count - deleted.Count);
        }
        if (expired.Count < opts.PassiveSweepBatchSize) {
          break;
        }
      }
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogOffloadSweepFailed(_logger, ex);
    }
  }

  /// <summary>
  /// The automatic half of the retention adoption gate (issue #712). The enrolled reap withholds
  /// every perspective until it is acknowledged, so a deploy cannot silently drain a historical
  /// backlog; nothing in the framework acknowledged, so a declared window never started reaping.
  /// Immediately before the reap, adopt every enrolled perspective still gated: the coordinator
  /// reads the backlog, opens the gate, and reports one row per perspective, which becomes an
  /// Information line and a meter reading. The surprise the gate exists for is now a signal
  /// instead of a manual step; the load is already bounded by the reap's batch size. Off when
  /// <see cref="Whizbang.Core.Configuration.PerspectiveRowRetentionOptions.AutoAcknowledge"/> is
  /// false, which restores the manual gate exactly.
  /// </summary>
  private async Task _adoptDeclaredRetentionAsync(
      IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    var retention = sp.GetOptionsValue<Whizbang.Core.Configuration.PerspectiveRowRetentionOptions>();
    if (retention is { AutoAcknowledge: false }) {
      return;
    }
    var adopted = await coordinator.AdoptEnrolledPerspectiveRetentionAsync(ct).ConfigureAwait(false);
    foreach (var adoption in adopted) {
      LogRetentionAdopted(_logger, adoption.ClrTypeName, adoption.Backlog, _options.RowReapBatchSize);
      metrics?.RecordRetentionAdopted(adoption.ClrTypeName, adoption.Backlog);
    }
  }

  /// <summary>
  /// The perspective-row retention step: offers about-to-die rows to registered guards (the
  /// pre-destruction seam), applies their per-row decisions as durable holds, adopts any newly
  /// declared window, then invokes the two sweeps — the expiry ladder every cycle, the cap
  /// eviction behind a fleet watermark. Without a registered guard the offering is skipped
  /// entirely and the sweeps keep their pure-SQL path. Best-effort: any failure is logged and
  /// retried next cycle.
  /// </summary>
  private async Task _sweepPerspectiveRowsAsync(
      IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    try {
      var releasedByGuard = await _offerRowsToGuardsAsync(coordinator, sp, ct);

      await _adoptDeclaredRetentionAsync(coordinator, sp, ct).ConfigureAwait(false);
      var ttlResult = await coordinator.ReapEnrolledPerspectiveRowsAsync(_options.RowReapBatchSize, ct)
        .ConfigureAwait(false);
      Whizbang.Core.Messaging.PerspectiveRowReapResult? capResult = null;
      if (await coordinator.TryClaimRowCapSweepAsync(
            TimeSpan.FromMinutes(_options.RowCapSweepClaimWindowMinutes), ct).ConfigureAwait(false)) {
        capResult = await coordinator.ReapPerspectiveRowCapsAsync(_options.RowReapBatchSize, ct).ConfigureAwait(false);
      }
      if (ttlResult.RowsAffected > 0 || (capResult?.RowsAffected ?? 0) > 0) {
        LogRowSweepCompleted(_logger, ttlResult.RowsAffected, ttlResult.Status,
          capResult?.RowsAffected ?? 0, capResult?.Status ?? "not claimed");
      }

      // The stream-group cascade: expand what the sweeps just destroyed (the journal) through the
      // group closure and evict the same streams from sibling perspectives — same cycle, through
      // the same guards. Zero-cost when no perspective declared a group.
      releasedByGuard.AddRange(await _cascadeStreamGroupEvictionsAsync(coordinator, sp, ct).ConfigureAwait(false));

      // Settled apply-path folding: streams idle past the window fold their shape once (the
      // watermark makes once a mechanism). Non-destructive, fleet-claimed, bounded.
      if (await coordinator.TryClaimSettledFoldSweepAsync(
            TimeSpan.FromHours(_options.SettledFoldClaimWindowHours), ct).ConfigureAwait(false)) {
        var folded = await coordinator.FoldSettledApplyPathsAsync(
          TimeSpan.FromDays(_options.SettledFoldIdleDays), _options.SettledFoldBatchSize, ct).ConfigureAwait(false);
        if (folded > 0) {
          LogSettledFold(_logger, folded);
        }
      }

      // PostDestruction for the seam: the rows this cycle released, after the sweeps ran. Never
      // blocks destruction — a throwing observer is logged and ignored.
      foreach (var (guard, targets) in releasedByGuard) {
        try {
          await guard.OnAfterReapAsync(targets, ct).ConfigureAwait(false);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
          throw;
        } catch (Exception ex) {
          LogRowGuardAfterFailed(_logger, ex);
        }
      }
    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
      throw;
    } catch (Exception ex) {
      LogRowSweepFailed(_logger, ex);
    }
  }

  // The GUARDS phase: collect the exact set the sweeps would destroy for guarded perspectives,
  // offer each guard its batch, and make the decisions durable — Proceed releases any prior hold,
  // Defer/Cancel hold (absent decision = Defer: the guard exists to prevent orphaned external
  // resources, so silence fails safe). A throwing guard gets the destruction retry ladder.
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Offering rows to the destruction guards is a three-level walk (guard, guarded model, target row) whose inner switch has one arm per guard decision, and the deferred rows are grouped by release time so the journal records one row per time. The structure follows the decision type.")]
  private async Task<List<(Whizbang.Core.Lifecycle.IPerspectiveRowDestructionGuard Guard, List<Whizbang.Core.Lifecycle.PerspectiveRowDestructionTarget> Released)>>
      _offerRowsToGuardsAsync(IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    var releasedByGuard = new List<(Whizbang.Core.Lifecycle.IPerspectiveRowDestructionGuard, List<Whizbang.Core.Lifecycle.PerspectiveRowDestructionTarget>)>();
    var guards = sp.GetService<IEnumerable<Whizbang.Core.Lifecycle.IPerspectiveRowDestructionGuard>>() ?? [];
    var guardsByType = new Dictionary<string, Whizbang.Core.Lifecycle.IPerspectiveRowDestructionGuard>(StringComparer.Ordinal);
    foreach (var guard in guards) {
      foreach (var model in guard.GuardedModels) {
        if (TypeNameFormatter.TryFormatClrTypeName(model, out var name)) {
          guardsByType[name] = guard;
        }
      }
    }
    if (guardsByType.Count == 0) {
      return releasedByGuard;
    }

    var targets = await coordinator.GetPerspectiveRowsAboutToReapAsync(
      [.. guardsByType.Keys], _options.RowGuardCollectLimit, ct).ConfigureAwait(false);
    foreach (var group in targets.GroupBy(t => guardsByType[t.ClrTypeName])) {
      var guard = group.Key;
      var batch = group.ToList();
      try {
        var decisions = await guard.OnBeforeReapAsync(batch, ct).ConfigureAwait(false);
        var proceed = new List<Whizbang.Core.Lifecycle.PerspectiveRowRef>();
        var proceedTargets = new List<Whizbang.Core.Lifecycle.PerspectiveRowDestructionTarget>();
        var canceled = new List<Whizbang.Core.Lifecycle.PerspectiveRowRef>();
        var deferred = new Dictionary<DateTimeOffset, List<Whizbang.Core.Lifecycle.PerspectiveRowRef>>();
        var defaultDefer = DateTimeOffset.UtcNow.AddSeconds(_options.DestructionRetryBackoffSeconds);
        foreach (var target in batch) {
          var rowRef = new Whizbang.Core.Lifecycle.PerspectiveRowRef(target.TableName, target.RowId);
          var decision = _decisionFor(decisions, target.RowId, defaultDefer);
          switch (decision.Kind) {
            case Whizbang.Core.Lifecycle.PerspectiveRowDispositionKind.Proceed:
              proceed.Add(rowRef);
              proceedTargets.Add(target);
              break;
            case Whizbang.Core.Lifecycle.PerspectiveRowDispositionKind.Cancel:
              canceled.Add(rowRef);
              break;
            default:
              var until = decision.DeferUntil ?? defaultDefer;
              if (!deferred.TryGetValue(until, out var list)) {
                deferred[until] = list = [];
              }
              list.Add(rowRef);
              break;
          }
        }
        if (proceed.Count > 0) {
          await coordinator.ReleasePerspectiveRowHoldsAsync(proceed, ct).ConfigureAwait(false);
          releasedByGuard.Add((guard, proceedTargets));
        }
        foreach (var (until, refs) in deferred) {
          await coordinator.HoldPerspectiveRowDestructionAsync(refs, until, ct).ConfigureAwait(false);
        }
        if (canceled.Count > 0) {
          await coordinator.HoldPerspectiveRowDestructionAsync(canceled, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        }
        LogRowGuardDecisions(_logger, batch.Count, proceed.Count,
          batch.Count - proceed.Count - canceled.Count, canceled.Count);
      } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        throw;
      } catch (Exception ex) {
        var refs = batch.ConvertAll(t => new Whizbang.Core.Lifecycle.PerspectiveRowRef(t.TableName, t.RowId));
        var attempt = await coordinator.RecordPerspectiveRowDestructionFailureAsync(
          refs, TimeSpan.FromSeconds(_options.DestructionRetryBackoffSeconds),
          _options.MaxDestructionRetries, _options.OnDestroyFailure, ct).ConfigureAwait(false);
        LogRowGuardFailed(_logger, ex, batch.Count, attempt, _options.MaxDestructionRetries);
      }
    }
    return releasedByGuard;
  }

  /// <summary>
  /// Drains the eviction journal when no stream group is registered (#2726), in batches of
  /// <see cref="MaintenanceWorkerOptions.RowCascadeDrainLimit"/> until one comes back short, and at most
  /// <see cref="UNCASCADED_DRAIN_BATCHES_PER_CYCLE"/> of them, so a backlog drains across cycles.
  /// </summary>
  private async Task _drainUncascadedEvictionsAsync(IWorkCoordinator coordinator, CancellationToken ct) {
    var limit = Math.Max(1, _options.RowCascadeDrainLimit);
    var drained = 0;
    for (var batch = 0; batch < UNCASCADED_DRAIN_BATCHES_PER_CYCLE; batch++) {
      var rows = await coordinator.DrainRowEvictionJournalAsync(limit, ct).ConfigureAwait(false);
      drained += rows.Count;
      if (rows.Count < limit) {
        break;
      }
    }
    if (drained > 0) {
      LogUncascadedEvictionsDrained(_logger, drained);
    }
  }

  // The stream-group cascade (proposal consumer 2): drain the origin-eviction journal, map entries
  // to registered group members, compute the Announce/Follow/Bridge closure, offer cascaded rows of
  // GUARDED perspectives to their guards (holds honored), then execute the hold-aware cascade
  // deletes. Deferred cascades re-queue their seeds so the next cycle re-offers — convergence, not
  // loss. Best-effort: any failure is logged and the journal retries next cycle.
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "A cascade resolves model names to types, computes the closure, groups it by model, maps each model to its table and its guard, and then applies the same per-decision switch the direct offer uses. Each stage narrows what the next one needs, and every stage can legitimately produce nothing and end the cascade.")]
  private async Task<List<(Whizbang.Core.Lifecycle.IPerspectiveRowDestructionGuard Guard, List<Whizbang.Core.Lifecycle.PerspectiveRowDestructionTarget> Released)>>
      _cascadeStreamGroupEvictionsAsync(IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    var released = new List<(Whizbang.Core.Lifecycle.IPerspectiveRowDestructionGuard, List<Whizbang.Core.Lifecycle.PerspectiveRowDestructionTarget>)>();
    try {
      var models = Whizbang.Core.Perspectives.PerspectiveStreamGroupRegistry.RegisteredModels();
      if (models.Count == 0) {
        // #2726: the sweeps journal every eviction whether or not a group follows it; with no cascade to feed, the
        // journal is drained here (each drained eviction recorded as covered) instead of growing for good.
        await _drainUncascadedEvictionsAsync(coordinator, ct).ConfigureAwait(false);
        return released;
      }

      var drained = await coordinator.DrainRowEvictionJournalAsync(_options.RowCascadeDrainLimit, ct).ConfigureAwait(false);
      if (drained.Count == 0) {
        return released;
      }

      // clr name ↔ table ↔ model type maps, from the registry + the group declarations.
      var clrNames = TypeNameFormatter.ClrTypeNamesOf(models).ToList();
      var tableNames = await coordinator.GetPerspectiveTableNamesAsync(clrNames, ct).ConfigureAwait(false);
      var typeByClr = models.Where(m => TypeNameFormatter.TryFormatClrTypeName(m, out _)).ToDictionary(m => TypeNameFormatter.FormatClrTypeName(m), m => m, StringComparer.Ordinal);
      var typeByTable = new Dictionary<string, Type>(StringComparer.Ordinal);
      var tableByType = new Dictionary<Type, string>();
      foreach (var entry in tableNames) {
        if (typeByClr.TryGetValue(entry.ClrTypeName, out var type)) {
          typeByTable[entry.TableName] = type;
          tableByType[type] = entry.TableName;
        }
      }

      var seeds = drained
        .Where(d => typeByTable.ContainsKey(d.TableName))
        .Select(d => (typeByTable[d.TableName], d.RowId))
        .ToList();
      if (seeds.Count == 0) {
        return released;
      }

      var memberships = models.ToDictionary(m => m, Whizbang.Core.Perspectives.PerspectiveStreamGroupRegistry.Resolve);
      var cascade = Whizbang.Core.Perspectives.StreamGroupClosure.Compute(
        seeds, memberships.ToDictionary(kv => kv.Key, kv => kv.Value));
      if (cascade.Count == 0) {
        return released;
      }

      var guards = sp.GetService<IEnumerable<Whizbang.Core.Lifecycle.IPerspectiveRowDestructionGuard>>() ?? [];
      var guardByType = new Dictionary<Type, Whizbang.Core.Lifecycle.IPerspectiveRowDestructionGuard>();
      foreach (var guard in guards) {
        foreach (var guarded in guard.GuardedModels) {
          guardByType[guarded] = guard;
        }
      }

      var anyDeferred = false;
      var deleted = 0;
      foreach (var group in cascade.GroupBy(c => c.Model)) {
        if (!tableByType.TryGetValue(group.Key, out var table)) {
          continue;
        }
        var rowIds = group.Select(g => g.RowId).ToList();

        if (guardByType.TryGetValue(group.Key, out var guard) && TypeNameFormatter.TryFormatClrTypeName(group.Key, out var guardedClr)) {
          // Cascaded rows of a guarded perspective pass through the same guard as sweep-selected
          // ones — a resource-referencing row cannot slip out through the cascade path.
          var targets = await coordinator.GetPerspectiveRowsByIdsAsync(guardedClr, table, rowIds, ct).ConfigureAwait(false);
          try {
            var decisions = await guard.OnBeforeReapAsync(targets, ct).ConfigureAwait(false);
            var proceedIds = new List<Guid>();
            var proceedTargets = new List<Whizbang.Core.Lifecycle.PerspectiveRowDestructionTarget>();
            var held = new List<Whizbang.Core.Lifecycle.PerspectiveRowRef>();
            var defaultDefer = DateTimeOffset.UtcNow.AddSeconds(_options.DestructionRetryBackoffSeconds);
            foreach (var target in targets) {
              var decision = _decisionFor(decisions, target.RowId, defaultDefer);
              switch (decision.Kind) {
                case Whizbang.Core.Lifecycle.PerspectiveRowDispositionKind.Proceed:
                  proceedIds.Add(target.RowId);
                  proceedTargets.Add(target);
                  break;
                case Whizbang.Core.Lifecycle.PerspectiveRowDispositionKind.Cancel:
                  await coordinator.HoldPerspectiveRowDestructionAsync(
                    [new Whizbang.Core.Lifecycle.PerspectiveRowRef(table, target.RowId)], DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
                  break;
                default:
                  held.Add(new Whizbang.Core.Lifecycle.PerspectiveRowRef(table, target.RowId));
                  await coordinator.HoldPerspectiveRowDestructionAsync(
                    [new Whizbang.Core.Lifecycle.PerspectiveRowRef(table, target.RowId)],
                    decision.DeferUntil ?? defaultDefer, ct).ConfigureAwait(false);
                  anyDeferred = true;
                  break;
              }
            }
            if (proceedIds.Count > 0) {
              deleted += await coordinator.CascadeDeletePerspectiveRowsAsync(table, proceedIds, ct).ConfigureAwait(false);
              released.Add((guard, proceedTargets));
            }
          } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
          } catch (Exception ex) {
            anyDeferred = true;
            var refs = rowIds.ConvertAll(id => new Whizbang.Core.Lifecycle.PerspectiveRowRef(table, id));
            var attempt = await coordinator.RecordPerspectiveRowDestructionFailureAsync(
              refs, TimeSpan.FromSeconds(_options.DestructionRetryBackoffSeconds),
              _options.MaxDestructionRetries, _options.OnDestroyFailure, ct).ConfigureAwait(false);
            LogRowGuardFailed(_logger, ex, rowIds.Count, attempt, _options.MaxDestructionRetries);
          }
        } else {
          deleted += await coordinator.CascadeDeletePerspectiveRowsAsync(table, rowIds, ct).ConfigureAwait(false);
        }
      }

      // A deferred cascade re-queues its seeds: the next cycle recomputes the closure and
      // re-offers, so coherence converges instead of losing the deferred rows from the pipeline.
      if (anyDeferred) {
        var reseed = seeds
          .Where(s => tableByType.ContainsKey(s.Item1))
          .Select(s => new Whizbang.Core.Lifecycle.PerspectiveRowRef(tableByType[s.Item1], s.RowId))
          .ToList();
        await coordinator.RequeueRowEvictionsAsync(reseed, ct).ConfigureAwait(false);
      }

      if (deleted > 0) {
        LogStreamGroupCascade(_logger, seeds.Count, cascade.Count, deleted);
      }
    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
      throw;
    } catch (Exception ex) {
      LogStreamGroupCascadeFailed(_logger, ex);
    }
    return released;
  }

  private async Task _rewriteBloatedTablesAsync(IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    IReadOnlyList<Whizbang.Core.Messaging.TableRewriteCandidate> candidates;
    try {
      candidates = await coordinator.GetTablesNeedingRewriteAsync(ct);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogRewriteScanFailed(_logger, ex);
      return;
    }

    // The catalog estimate shortlists; while pgstattuple is Ready, pgstattuple_approx confirms before a table is
    // queued (#1807). Without it, the estimate queues the table as it always has.
    var approxReady = ApproxBloatMeasurement.IsReady(sp.GetService<Whizbang.Core.Capabilities.ICapabilityRegistry>());
    var measured = new Dictionary<string, Whizbang.Core.Observability.BloatMeasurement>(StringComparer.Ordinal);
    foreach (var c in candidates) {
      if (ct.IsCancellationRequested) {
        return;
      }
      if (c.Reason == Whizbang.Core.Messaging.TableRewriteReason.FillFactorDecrease) {
        // Queued and compact: it waits for one online rewrite at its lowered fillfactor (#2300), so it is not
        // reported as holding space it cannot use.
        continue;
      }
      if (c.Requested) {
        _reportQueuedRewrite(c, measured);
        continue;
      }
      try {
        await _recordRewriteAsync(coordinator, c, approxReady, measured, ct);
      } catch (OperationCanceledException) {
        throw;
      } catch (Exception ex) {
        LogRewriteFailed(_logger, c.TableName, ex);
      }
    }
    sp.GetService<Whizbang.Core.Observability.TableStatisticsMetrics>()?.UpdateMeasuredTableBloat(measured);
  }

  /// <summary>
  /// Reports a table already on the books. Reported either way: an operator who never looks at this still gets the bloat
  /// gauge, and a row queued with a measurement keeps reporting it while it waits.
  /// </summary>
  private void _reportQueuedRewrite(
      Whizbang.Core.Messaging.TableRewriteCandidate candidate,
      Dictionary<string, Whizbang.Core.Observability.BloatMeasurement> measured) {
    LogRewriteNeeded(_logger, candidate.TableName, candidate.BloatRatio);
    if (candidate.Method != Whizbang.Core.Observability.BloatMeasurementMethod.Estimate) {
      measured[candidate.TableName] = new(candidate.BloatRatio, candidate.Method);
    }
  }

  /// <summary>
  /// Queues one shortlisted table: from its estimate when pgstattuple is not Ready or the measurement has no answer,
  /// otherwise with its pgstattuple_approx measurement, and not at all when that measurement is under the threshold.
  /// </summary>
  private async Task _recordRewriteAsync(
      IWorkCoordinator coordinator, Whizbang.Core.Messaging.TableRewriteCandidate candidate, bool approxReady,
      Dictionary<string, Whizbang.Core.Observability.BloatMeasurement> measured, CancellationToken ct) {
    var approx = approxReady
      ? await ApproxBloatMeasurement.TryMeasureAsync(coordinator, candidate.TableName, _logger, ct)
      : null;
    if (approx is not { } ratio) {
      LogRewriteNeeded(_logger, candidate.TableName, candidate.BloatRatio);
      await coordinator.RequestTableRewriteAsync(candidate.TableName, ct);
      return;
    }

    var measurement = new Whizbang.Core.Observability.BloatMeasurement(
      ratio, Whizbang.Core.Observability.BloatMeasurementMethod.Approx);
    measured[candidate.TableName] = measurement;
    ApproxBloatMeasurement.ReportDisagreement(_logger, candidate.TableName, candidate.BloatRatio, measurement);
    var method = measurement.Method.ToValue();
    if (ratio < candidate.RewriteThreshold) {
      LogRewriteNotConfirmed(_logger, candidate.TableName, candidate.BloatRatio, ratio, method, candidate.RewriteThreshold);
      return;
    }
    LogRewriteNeededMeasured(_logger, candidate.TableName, ratio, method, candidate.BloatRatio);
    await coordinator.RequestMeasuredTableRewriteAsync(candidate.TableName, measurement, candidate.BloatRatio, ct);
  }

  private async Task _reapDrivenEphemeralSnapshotAsync(IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    var registry = sp.GetService<Whizbang.Core.Perspectives.IPerspectiveRunnerRegistry>();
    if (registry is null) {
      return;
    }
    // #2913: the scan for the pairs owed a snapshot is heavy work, read under the server-wide admission; a busy server
    // defers it to the next cycle, and the reap's coverage gate keeps every body those snapshots would have covered.
    var (admitted, lease) = await _admitAsync(sp, EPHEMERAL_SNAPSHOT_SCAN, ct).ConfigureAwait(false);
    if (!admitted) {
      LogHeavyWorkDeferred(_logger, "reap_driven_snapshots", EPHEMERAL_SNAPSHOT_SCAN);
      return;
    }
    IReadOnlyList<EphemeralSnapshotTarget> targets;
    await using (lease) {
      targets = await coordinator.GetEphemeralPairsNeedingSnapshotAsync(ct);
    }
    foreach (var target in targets) {
      ct.ThrowIfCancellationRequested();
      var runner = registry.GetRunner(target.PerspectiveName, sp);
      if (runner is null) {
        continue;
      }
      try {
        // #2294: success is reported only for a snapshot that was written. A bootstrap that found no row used to be
        // logged as one, and the bodies it was meant to cover were held for good.
        // #2296: through the reap boundary, so the snapshot is a floor for a late event below the cursor too.
        var outcome = await runner.TryBootstrapSnapshotThroughAsync(
          target.StreamId, target.PerspectiveName, target.LastEventId, target.BoundaryEventId ?? target.LastEventId, ct);
        switch (outcome) {
          case SnapshotBootstrapOutcome.Written:
            LogReapDrivenSnapshot(_logger, target.PerspectiveName, target.StreamId);
            break;
          case SnapshotBootstrapOutcome.RowMissing:
            LogReapDrivenSnapshotRowMissing(_logger, target.PerspectiveName, target.StreamId);
            break;
          default:
            LogReapDrivenSnapshotNotWritten(_logger, target.PerspectiveName, target.StreamId, outcome);
            break;
        }
      } catch (Exception ex) {
        LogReapDrivenSnapshotFailed(_logger, ex, target.PerspectiveName, target.StreamId);
      }
    }
  }

  // E2 PreDestruction: fire the registered IDestructionHook for each ephemeral body about to be reaped this
  // cycle, BEFORE the reap. Inert without a hook (returns empty → today's blunt reap). Per-target failures
  // are logged, never fatal (the retry policy lands in a later increment). Returns the targets so the
  // detached PostDestruction step can fire after the reap. The hook's Cancel/Defer decision is captured and
  // logged; ENFORCEMENT (holding the body / rescheduling) lands in the next increment via a SQL hold-gate.
  /// <summary>
  /// The events about to be reaped this cycle, those loaded for the destruction-stage receptors (#1381), and the only
  /// bodies the reap may delete (#1999): every body read for the hook, whatever it decided, or <c>null</c> when no batch
  /// was read because nothing is registered to see one.
  /// </summary>
  private sealed record DestructionBatch(
      IReadOnlyList<Whizbang.Core.Messaging.EphemeralDestructionTarget> Targets,
      IReadOnlyList<Whizbang.Core.Observability.MessageEnvelope<IEvent>> Envelopes,
      IReadOnlyCollection<Guid>? ReapOnly) {
    public static readonly DestructionBatch None = new([], [], null);

    /// <summary>A batch was read but nothing in it may be reaped this cycle (held, deferred, failed or empty).</summary>
    public static DestructionBatch Seen(IReadOnlyCollection<Guid> reapOnly) => new([], [], reapOnly);
  }

  private async Task<DestructionBatch> _runPreDestructionHooksAsync(
      IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    var hook = sp.GetService<Whizbang.Core.Lifecycle.IDestructionHook>();
    // The destruction-stage receptors run beside the hook (#1381); with neither, nothing is read
    var stageTypes = Whizbang.Core.Lifecycle.DestructionStageReceptors.TypesWithReceptors(sp);
    if (hook is null && stageTypes.Count == 0) {
      return DestructionBatch.None;
    }
    // #2913: the read of the bodies about to be reaped is heavy work, under the server-wide admission. A busy server
    // defers it, and the reap then deletes nothing this cycle (an empty batch was seen), never every eligible body.
    var (admitted, lease) = await _admitAsync(sp, EPHEMERAL_REAP_SCAN, ct).ConfigureAwait(false);
    if (!admitted) {
      LogHeavyWorkDeferred(_logger, "ephemeral_destruction_hooks", EPHEMERAL_REAP_SCAN);
      return DestructionBatch.Seen([]);
    }
    IReadOnlyList<Whizbang.Core.Messaging.EphemeralDestructionTarget> targets;
    await using (lease) {
      targets = await coordinator.GetEphemeralBodiesAboutToReapAsync(ct);
    }
    // #1999: the reap deletes only what was read here, so a body that becomes eligible while the hook or the compaction
    // handler runs waits for the next cycle's read instead of going unseen. Held bodies stay in the list: their hold keeps
    // them, and a forced delete after a failing hook must still reach them.
    var seen = new List<Guid>(targets.Count);
    foreach (var t in targets) {
      seen.Add(t.EventId);
    }
    if (targets.Count == 0) {
      return DestructionBatch.Seen(seen);
    }
    // Batched: fire the hook ONCE for the whole set of about-to-reap events, then HONOR its decision.
    try {
      // Loaded before the delete: the Post stages run after the data is gone
      var envelopes = await Whizbang.Core.Lifecycle.DestructionStageReceptors.LoadAsync(sp, targets, stageTypes, ct).ConfigureAwait(false);
      var context = _destructionContext(targets);
      var result = hook is null
        ? Whizbang.Core.Lifecycle.DestructionResult.Proceed()
        : await hook.OnBeforeDestructionAsync(context, ct).ConfigureAwait(false);
      LogPreDestruction(_logger, targets.Count, result.Cancel, result.DeferUntil.HasValue);
      if (result.Cancel || result.DeferUntil.HasValue) {
        // E2-3: hold the whole batch — Cancel keeps it far-future, Defer holds it to that instant. Task 8
        // skips held bodies, so nothing is reaped this cycle and PostDestruction does NOT fire (return []).
        var until = result.DeferUntil ?? DateTimeOffset.MaxValue;
        await coordinator.HoldEphemeralDestructionAsync(seen, until, ct).ConfigureAwait(false);
        return DestructionBatch.Seen(seen);
      }
      // #1735: the disposition runs, or the batch is held when the reaper cannot carry it out
      if (!await _runDispositionAsync(coordinator, sp, context, result, envelopes, ct).ConfigureAwait(false)) {
        return DestructionBatch.Seen(seen);
      }
      return new DestructionBatch(targets, envelopes, seen);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      // E2-5: a throwing PreDestruction hook no longer fails open. The batch is HELD for a backoff (re-offered
      // to the hook next cycle) up to MaxDestructionRetries; past that a FORCED delete lets the reap proceed,
      // so a permanently-broken hook can never leak storage. RecordDestructionFailureAsync increments the
      // batch's attempt count and returns its highest; on engines without the hold infra it returns int.MaxValue
      // (⇒ forced delete ⇒ the prior fail-open behaviour). No PostDestruction fires on failure.
      var retryUntil = DateTimeOffset.UtcNow.AddSeconds(_options.DestructionRetryBackoffSeconds);
      var policy = _options.OnDestroyFailure;
      var attempt = await coordinator.RecordDestructionFailureAsync(
        seen, retryUntil, _options.MaxDestructionRetries, policy, ct).ConfigureAwait(false);
      var exhausted = attempt > _options.MaxDestructionRetries;
      var outcome = policy switch {
        Lifecycle.OnDestroyFailure.ForceDeleteImmediately => "FORCED DELETE (policy=ForceDeleteImmediately)",
        Lifecycle.OnDestroyFailure.RetryThenKeep when exhausted => "KEPT (retries exhausted, policy=RetryThenKeep)",
        _ when exhausted => "FORCED DELETE (retries exhausted)",
        _ => "held for retry",
      };
      LogPreDestructionFailed(_logger, ex, targets.Count, attempt, _options.MaxDestructionRetries, outcome);
      return DestructionBatch.Seen(seen);
    }
  }

  // #1735: the disposition the hook returned, or the declared one (Delete: every Destruction value that names another
  // disposition is refused at compile time by WHIZ137). One the reaper cannot carry out holds the batch and returns false;
  // otherwise the Pre stages run, then the compaction handler for Compact, and the reap may proceed. A throwing Pre Inline
  // receptor or compaction handler propagates to the caller's failure path, as a throwing hook does.
  private async Task<bool> _runDispositionAsync(IWorkCoordinator coordinator, IServiceProvider sp,
      Whizbang.Core.Lifecycle.DestructionContext context, Whizbang.Core.Lifecycle.DestructionResult result,
      IReadOnlyList<Whizbang.Core.Observability.MessageEnvelope<IEvent>> envelopes, CancellationToken ct) {
    var disposition = result.Disposition ?? context.DeclaredDefault;
    if (disposition == Whizbang.Core.Lifecycle.Disposition.CryptoShred) {
      // #2980: the batch goes as a delete once every key its protected events are sealed under is destroyed; while one is
      // held, or the key store does not answer, it is held, never forced through the failure path's delete.
      if (!await _shreddedAsync(sp, context.Targets, ct).ConfigureAwait(false)) {
        await _holdUnavailableDispositionAsync(coordinator, sp, context.Targets, disposition, ct).ConfigureAwait(false);
        return false;
      }
      disposition = Whizbang.Core.Lifecycle.Disposition.Delete;
    }
    var compactor = disposition == Whizbang.Core.Lifecycle.Disposition.Compact
      ? sp.GetService<Whizbang.Core.Lifecycle.ICompactionHandler>()
      : null;
    if (disposition != Whizbang.Core.Lifecycle.Disposition.Delete && compactor is null) {
      await _holdUnavailableDispositionAsync(coordinator, sp, context.Targets, disposition, ct).ConfigureAwait(false);
      return false;
    }
    await Whizbang.Core.Lifecycle.DestructionStageReceptors.FirePreAsync(sp, envelopes, ct).ConfigureAwait(false);
    if (compactor is not null) {
      await compactor.CompactAsync(context, ct).ConfigureAwait(false);
    }
    return true;
  }

  // #2980: whether every key the batch's protected events are sealed under is destroyed; a key store that does not answer
  // counts as not, logged, since unavailable is not erased.
  private async Task<bool> _shreddedAsync(IServiceProvider sp,
      IReadOnlyList<Whizbang.Core.Messaging.EphemeralDestructionTarget> targets, CancellationToken ct) {
    try {
      return await Whizbang.Core.Lifecycle.CryptoShredKeys.LiveAsync(sp, targets, ct).ConfigureAwait(false) == 0;
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogCryptoShredUnchecked(_logger, ex, targets.Count);
      return false;
    }
  }

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "CryptoShred of {Count} ephemeral event(s) could not ask the key store whether their subject keys are destroyed; the batch is held")]
  private static partial void LogCryptoShredUnchecked(ILogger logger, Exception exception, int count);

  // #1735: a disposition the reaper cannot carry out keeps the batch: Compact with no ICompactionHandler registered,
  // Archive (the archive store moves a stream's prefix or whole stream, never event bodies across streams), CryptoShred
  // (not shipped). Held for the retry backoff on the host's clock, so a handler registered later picks it up, and logged
  // each time with the reason.
  private async Task _holdUnavailableDispositionAsync(IWorkCoordinator coordinator, IServiceProvider sp,
      IReadOnlyList<Whizbang.Core.Messaging.EphemeralDestructionTarget> targets, Whizbang.Core.Lifecycle.Disposition disposition,
      CancellationToken ct) {
    var eventIds = new List<Guid>(targets.Count);
    foreach (var t in targets) {
      eventIds.Add(t.EventId);
    }
    var until = (sp.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().AddSeconds(_options.DestructionRetryBackoffSeconds);
    await coordinator.HoldEphemeralDestructionAsync(eventIds, until, ct).ConfigureAwait(false);
    var reason = disposition switch {
      Whizbang.Core.Lifecycle.Disposition.Compact => "it needs an ICompactionHandler registered, and none is",
      Whizbang.Core.Lifecycle.Disposition.Archive => "the reaper cannot archive event bodies; archive a stream through IArchiveStore or a prefix truncate",
      _ => "a subject key one of its events is sealed under is not destroyed, or cannot be checked",
    };
    LogDispositionUnavailable(_logger, targets.Count, disposition, reason, until);
  }

  [LoggerMessage(EventId = 64, Level = LogLevel.Warning,
    Message = "Ephemeral reap of {Count} event(s) held until {Until}: their disposition is {Disposition}, which the reaper cannot carry out: {Reason}")]
  private static partial void LogDispositionUnavailable(ILogger logger, int count, Whizbang.Core.Lifecycle.Disposition disposition, string reason, DateTimeOffset until);

  // E2 PostDestruction: fire the registered IDestructionHook's detached post-hook ONCE for the reaped batch,
  // after the reap committed. Failure is logged, never fatal.
  private async Task _firePostDestructionHooksAsync(IServiceProvider sp, DestructionBatch batch, CancellationToken ct) {
    if (batch.Targets.Count == 0) {
      return;
    }
    var hook = sp.GetService<Whizbang.Core.Lifecycle.IDestructionHook>();
    try {
      if (hook is not null) {
        await hook.OnAfterDestructionAsync(_destructionContext(batch.Targets), ct).ConfigureAwait(false);
      }
      // The Post stages get the envelopes loaded before the delete: the stored data is gone now (#1381)
      await Whizbang.Core.Lifecycle.DestructionStageReceptors.FirePostAsync(sp, batch.Envelopes, ct).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogPostDestructionFailed(_logger, ex, batch.Targets.Count);
    }
  }

  private static Whizbang.Core.Lifecycle.DestructionContext _destructionContext(
      IReadOnlyList<Whizbang.Core.Messaging.EphemeralDestructionTarget> targets) =>
    new() {
      Reason = Whizbang.Core.Lifecycle.DestructionReason.ConsumptionComplete,
      Granularity = Whizbang.Core.Lifecycle.DestructionGranularity.Event,
      Targets = targets,
    };

  private async Task _runStuckRowSentinelAsync(IWorkCoordinator coordinator, CancellationToken ct) {
    var max = _options.StuckRowSentinelMaxAttempts;
    var limit = _options.StuckRowSentinelLimit;
    var stuckOutbox = await coordinator.FindStuckOutboxRowsAsync(max, limit, ct);
    foreach (var row in stuckOutbox) {
      LogStuckOutboxRow(_logger, row.MessageId, row.MessageType, row.StreamId, row.Attempts, row.ClaimedSince);
    }
    var stuckInbox = await coordinator.FindStuckInboxRowsAsync(max, limit, ct);
    foreach (var row in stuckInbox) {
      LogStuckInboxRow(_logger, row.MessageId, row.MessageType, row.StreamId, row.Attempts, row.ClaimedSince);
    }
  }

  /// <summary>
  /// Concludes the inbox rows past <c>MaxInboxAttempts</c> that no dispatcher concluded (#2117): a domain message is
  /// moved to the dead-letter store as <see cref="MessageFailureReason.MaxAttemptsExceeded"/>, where its last recorded
  /// error is kept, and control-plane traffic, which is never stored (<see cref="DeadLetterDropPolicy"/>), is dropped.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The ceiling is enforced where a row is dispatched. A row the claim acquires and charges an attempt but never hands to
  /// a dispatcher (a stream the re-offer passed over, an event held back behind its stream's unheld head) lapsed, was
  /// taken again by the next claim, and climbed attempts for days without completing or being dead-lettered, while the
  /// stuck-row sentinel only reported it. A row past the ceiling never runs a handler anywhere, since the dispatcher
  /// concludes it before dispatch, so concluding it here cannot race a handler; a row its dispatcher concluded in the
  /// meantime is found gone and left alone.
  /// </para>
  /// <para>
  /// A host with no inbox dispatch, or with no ceiling, has nothing to conclude. A domain row on a host with no
  /// dead-letter store is kept and reported. A failed move or drop is logged and retried on the next cycle; cancellation
  /// is shutdown and propagates.
  /// </para>
  /// </remarks>
  /// <docs>operations/observability/stuck-row-sentinel#exhausted-rows-are-concluded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerExhaustedInboxConclusionTests.cs</tests>
  private async Task _concludeExhaustedInboxRowsAsync(IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    if (sp.GetService<IOptions<InboxDispatchWorkerOptions>>()?.Value.MaxInboxAttempts is not int maxAttempts) {
      return;
    }
    var exhausted = await coordinator.FindStuckInboxRowsAsync(maxAttempts, _options.ExhaustedInboxConcludeLimit, ct).ConfigureAwait(false);
    var controlPlane = new List<Whizbang.Core.Messaging.StuckRow>();
    var domain = new List<Whizbang.Core.Messaging.StuckRow>();
    foreach (var row in exhausted) {
      (DeadLetterDropPolicy.ShouldDropInsteadOfStore(row.MessageType) ? controlPlane : domain).Add(row);
    }
    if (controlPlane.Count > 0) {
      await _dropExhaustedControlPlaneAsync(coordinator, controlPlane, maxAttempts, ct).ConfigureAwait(false);
    }
    if (domain.Count > 0) {
      await _deadLetterExhaustedAsync(sp, domain, maxAttempts, ct).ConfigureAwait(false);
    }
  }

  private async Task _dropExhaustedControlPlaneAsync(
      IWorkCoordinator coordinator, List<Whizbang.Core.Messaging.StuckRow> rows, int maxAttempts, CancellationToken ct) {
    try {
      var dropped = await coordinator.DropExhaustedInboxRowsAsync([.. rows.Select(r => r.MessageId)], maxAttempts, ct).ConfigureAwait(false);
      LogExhaustedControlPlaneDropped(_logger, dropped, rows.Count, maxAttempts);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogExhaustedDropFailed(_logger, rows.Count, ex);
    }
  }

  private async Task _deadLetterExhaustedAsync(
      IServiceProvider sp, List<Whizbang.Core.Messaging.StuckRow> rows, int maxAttempts, CancellationToken ct) {
    var store = sp.GetService<IDeadLetterStore>();
    if (store?.IsConfigured != true) {
      LogExhaustedNotStored(_logger, rows.Count, maxAttempts);
      return;
    }
    var instanceId = sp.GetService<IServiceInstanceProvider>()?.InstanceId ?? Guid.Empty;
    var generation = (sp.GetService<IGenerationProvider>() ?? new DefaultGenerationProvider()).GetGeneration();
    var dlqMetrics = sp.GetService<DeadLetterMetrics>();
    foreach (var row in rows) {
      var errorText = "MaintenanceWorker dead-lettered an inbox row the claim kept charging and no dispatcher concluded: "
        + $"attempts={row.Attempts} > max={maxAttempts}";
      try {
        var moved = await store.MoveAsync(
          deadLetterId: (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(),
          sourceTable: DeadLetterSourceTable.INBOX,
          sourceId: row.MessageId,
          failureReason: MessageFailureReason.MaxAttemptsExceeded,
          errorText: errorText,
          instanceId: instanceId,
          generation: generation,
          ct: ct).ConfigureAwait(false);
        if (moved is null) {
          continue;   // its dispatcher concluded it meanwhile and logged its record there
        }
        dlqMetrics?.Added.Add(1,
          new KeyValuePair<string, object?>(DeadLetterMetrics.SOURCE_TABLE_TAG, DeadLetterSourceTable.INBOX),
          new KeyValuePair<string, object?>(DeadLetterMetrics.REASON_TAG, nameof(MessageFailureReason.MaxAttemptsExceeded)));
        dlqMetrics?.RecordArrival(DeadLetterSourceTable.INBOX, (int)MessageFailureReason.MaxAttemptsExceeded, errorText);
        LogExhaustedDeadLettered(_logger, row.MessageId, row.MessageType, row.Attempts, maxAttempts);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        LogExhaustedMoveFailed(_logger, row.MessageId, ex);
      }
    }
  }

  private static bool _coordinatorDebugMode(IServiceProvider sp) =>
    sp.GetService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Messaging.WorkCoordinatorOptions>>()
      ?.Value.DebugMode ?? false;

  // A host that never registered the ephemeral options has no opinion on its keys: unset leaves them alone.
  private static Whizbang.Core.Configuration.EphemeralOptions _ephemeralOptions(IServiceProvider sp) =>
    sp.GetService<IOptions<Whizbang.Core.Configuration.EphemeralOptions>>()?.Value
      ?? new Whizbang.Core.Configuration.EphemeralOptions();

  /// <summary>
  /// Publishes debug retention and each configured retention window in one write. Best-effort: the sweep decides
  /// from what is stored, so a failed write means it keeps the previous values, which is never a reason to lose
  /// the cycle. The warning names the keys that were not published. Cancellation is shutdown and propagates.
  /// </summary>
  private async Task _syncRetentionSettingsAsync(IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    string? keys = null;
    try {
      // Resolved inside the guard: options that fail validation are reported here rather than failing the cycle.
      var settings = RetentionSettingsBridge.SettingsFor(
        _coordinatorDebugMode(sp), _options.Retention, _ephemeralOptions(sp), _options.Partitioning);
      keys = string.Join(", ", settings.Select(s => s.Key));
      await coordinator.SyncRetentionSettingsAsync(settings, ct).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogRetentionSettingsSyncFailed(_logger, keys ?? "none; settings not resolved", ex);
    }
  }

  /// <summary>
  /// Stores the configured append-to-archived policies, replacing the stored set. Best-effort: the write paths keep the
  /// set already stored, so a failed write is logged with the types it left unstored and the tick goes on. Cancellation
  /// is shutdown and propagates.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#the-policy-per-stream-type</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerStreamTypePolicySyncTests.cs</tests>
  /// <summary>
  /// The safety sweep (#2958): releases the leases that ran out more than one maintenance interval ago on a partition
  /// their holder does not own (what a reap, a deregistration or a handover missed) and records that it ran, so a claim
  /// may leave other holders' lapsed leases to it. Best-effort: a failed sweep is logged and retried on the next tick,
  /// and until a sweep runs again the claims reclaim lapsed leases themselves. Cancellation is shutdown and propagates.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/claim-loop#the-safety-sweep</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerLapsedLeaseSweepTests.cs</tests>
  private async Task _releaseLapsedLeasesAsync(IWorkCoordinator coordinator, CancellationToken ct) {
    var grace = TimeSpan.FromMinutes(_options.IntervalMinutes);
    try {
      var released = await coordinator.ReleaseLapsedLeasesAsync(grace, ct).ConfigureAwait(false);
      if (released > 0) {
        LogLapsedLeasesReleased(_logger, released, grace);
      }
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogLapsedLeaseSweepFailed(_logger, grace, ex);
    }
  }

  [LoggerMessage(EventId = 83, Level = LogLevel.Information,
    Message = "The safety sweep released {Released} work rows whose leases ran out more than {Grace} ago on partitions their holders no longer own; their owners were rung.")]
  static partial void LogLapsedLeasesReleased(ILogger logger, int released, TimeSpan grace);

  [LoggerMessage(EventId = 84, Level = LogLevel.Warning,
    Message = "The safety sweep of lapsed leases (grace {Grace}) failed; it runs again on the next tick, and until it does the claims reclaim lapsed leases themselves.")]
  static partial void LogLapsedLeaseSweepFailed(ILogger logger, TimeSpan grace, Exception ex);

  private async Task _syncStreamTypePoliciesAsync(IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    var policies = (sp.GetService<IOptions<Whizbang.Core.Archival.StreamLifecycleOptions>>()?.Value
      ?? new Whizbang.Core.Archival.StreamLifecycleOptions()).AppendToArchivedPolicies();
    try {
      await coordinator.SyncStreamTypePoliciesAsync(policies, ct).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogStreamTypePolicySyncFailed(_logger, string.Join(", ", policies.Select(p => $"{p.StreamType}={p.AppendToArchived}")), ex);
    }
  }

  /// <summary>
  /// Publishes the stored-metadata write form, the full-for list (configuration joined with the
  /// <c>[StoredMetadata(StoredMetadataForm.Full)]</c> types) and the staging window. Best-effort: the write paths keep
  /// the values already stored, so a failed write is logged with the keys it left unpublished and the tick goes on.
  /// Cancellation is shutdown and propagates.
  /// </summary>
  /// <docs>data/event-store#stored-metadata</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerEventStoreMetadataSyncTests.cs</tests>
  private async Task _syncEventStoreMetadataSettingsAsync(IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    string? published = null;
    try {
      // Resolved inside the guard: options that fail validation are reported here rather than failing the tick.
      var metadataOptions = sp.GetService<IOptions<Whizbang.Core.Messaging.EventStoreMetadataOptions>>()?.Value
        ?? new Whizbang.Core.Messaging.EventStoreMetadataOptions();
      var settings = Whizbang.Core.Messaging.EventStoreMetadataSettings.SettingsFor(
        metadataOptions, Whizbang.Core.Messaging.StoredMetadataRegistry.FullTypeNames());
      published = string.Join(", ", settings.Select(s => $"{s.Key}={s.Value}"));
      await coordinator.SyncRetentionSettingsAsync(settings, ct).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogEventStoreMetadataSyncFailed(_logger, published ?? "none; settings not resolved", ex);
    }
  }

  /// <summary>
  /// Publishes the per-perspective policies for rows of archived streams (the declarations joined with
  /// <c>Whizbang:Perspectives:ArchivedStreamRows</c>) to <c>wh_settings</c>, where the whole-stream archive reads them.
  /// Best-effort: the archive keeps the policies already stored, so a failed write is logged with the policies it left
  /// unstored and the tick goes on. Cancellation is shutdown and propagates.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#perspective-rows</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerArchivedStreamRowsSyncTests.cs</tests>
  private async Task _syncArchivedStreamRowPoliciesAsync(IWorkCoordinator coordinator, IServiceProvider sp, CancellationToken ct) {
    string? published = null;
    try {
      // Resolved inside the guard: options that cannot be bound are reported here rather than failing the tick.
      var overrides = sp.GetService<IOptions<Whizbang.Core.Archival.ArchivedStreamRowsOptions>>()?.Value.Perspectives;
      var setting = Whizbang.Core.Archival.ArchivedStreamRowPolicies.SettingFor(
        Whizbang.Core.Archival.ArchivedStreamRowPolicies.Effective(overrides));
      published = setting.Value.Replace('\n', ' ');
      await coordinator.SyncRetentionSettingsAsync([setting], ct).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogArchivedStreamRowPolicySyncFailed(_logger, published ?? "none; policies not resolved", ex);
    }
  }

  [LoggerMessage(EventId = 65, Level = LogLevel.Warning,
    Message = "Failed to publish the policies for rows of archived streams to wh_settings ({Policies}); a whole-stream archive keeps the policies already stored until a later tick succeeds.")]
  static partial void LogArchivedStreamRowPolicySyncFailed(ILogger logger, string policies, Exception ex);

  [LoggerMessage(EventId = 63, Level = LogLevel.Warning,
    Message = "Failed to publish the stored-metadata settings to wh_settings ({Settings}); the write paths keep the settings already stored until a later tick succeeds.")]
  static partial void LogEventStoreMetadataSyncFailed(ILogger logger, string settings, Exception ex);

  [LoggerMessage(EventId = 62, Level = LogLevel.Warning,
    Message = "Failed to store the append-to-archived policies in wh_stream_type_policies (configured: {Policies}); the write paths keep the policies already stored until a later tick succeeds.")]
  static partial void LogStreamTypePolicySyncFailed(ILogger logger, string policies, Exception ex);

  [LoggerMessage(EventId = 50, Level = LogLevel.Warning,
    Message = "Failed to publish database-side settings to wh_settings (keys: {Keys}); the maintenance sweep keeps the values already stored. If debug retention was just enabled, completed rows may still be purged; a retention window just changed in configuration is not yet in effect.")]
  static partial void LogRetentionSettingsSyncFailed(ILogger logger, string keys, Exception ex);

  [LoggerMessage(EventId = 47, Level = LogLevel.Information,
    Message = "Maintenance sweep deferred ({Reason}): service has {UnprocessedRows} unprocessed inbox row(s), {ActiveLeases} active lease(s), {PendingOutboxRows} pending outbox row(s), {PendingPerspectiveRows} pending perspective event(s) and {PendingIdleRows} idle-band row(s); work besides the framework's integrity traffic: {NonIntegrityWorkRows}. The sweep contends with the statements that publish, apply and mark work complete, so it waits for the service to settle. -1 means unmeasured.")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A generated log method: each count is its own structured field, which operators filter and chart on. A parameter object would log as one opaque value.")]
  static partial void LogMaintenanceDeferred(ILogger logger, HousekeepingCoordinator.Verdict reason, long unprocessedRows, long activeLeases, long pendingOutboxRows, long pendingPerspectiveRows, long pendingIdleRows, long nonIntegrityWorkRows);

  [LoggerMessage(EventId = 48, Level = LogLevel.Warning,
    Message = "Maintenance sweep forced through after repeated deferrals: the service has not settled once across the deferral window ({UnprocessedRows} unprocessed inbox row(s), {ActiveLeases} active lease(s), {PendingOutboxRows} pending outbox row(s), {PendingPerspectiveRows} pending perspective event(s), {PendingIdleRows} idle-band row(s); work besides the framework's integrity traffic: {NonIntegrityWorkRows}). Cleanup has no deadline but it does have a limit: space still has to be reclaimed. Sustained busyness at every cycle is itself worth investigating.")]
  static partial void LogMaintenanceForcedAfterDeferrals(ILogger logger, long unprocessedRows, long activeLeases, long pendingOutboxRows, long pendingPerspectiveRows, long pendingIdleRows, long nonIntegrityWorkRows);

  [LoggerMessage(EventId = 49, Level = LogLevel.Warning,
    Message = "Service-settledness probe failed; maintenance proceeds UNGATED for this cycle rather than deferring, so a failing probe cannot disable cleanup.")]
  static partial void LogSettlednessProbeFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "MaintenanceWorker started: intervalMinutes={IntervalMinutes}")]
  static partial void LogStarted(ILogger logger, int intervalMinutes);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "MaintenanceWorker stopped")]
  static partial void LogStopped(ILogger logger);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "MaintenanceWorker disabled via options — maintenance skipped")]
  static partial void LogDisabled(ILogger logger);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "MaintenanceWorker tick failed; will retry on next interval")]
  static partial void LogError(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 20, Level = LogLevel.Debug,
    Message = "Reap-driven ephemeral snapshot written for perspective {Perspective} on stream {StreamId}")]
  static partial void LogReapDrivenSnapshot(ILogger logger, string perspective, Guid streamId);

  [LoggerMessage(EventId = 71, Level = LogLevel.Information,
    Message = "Reap-driven ephemeral snapshot not taken for perspective {Perspective} on stream {StreamId}: the stream has no row to snapshot")]
  static partial void LogReapDrivenSnapshotRowMissing(ILogger logger, string perspective, Guid streamId);

  [LoggerMessage(EventId = 72, Level = LogLevel.Debug,
    Message = "Reap-driven ephemeral snapshot not written for perspective {Perspective} on stream {StreamId} ({Outcome})")]
  static partial void LogReapDrivenSnapshotNotWritten(ILogger logger, string perspective, Guid streamId, SnapshotBootstrapOutcome outcome);

  [LoggerMessage(EventId = 21, Level = LogLevel.Warning,
    Message = "Reap-driven ephemeral snapshot failed for perspective {Perspective} on stream {StreamId} (non-fatal — body held for a later cycle)")]
  static partial void LogReapDrivenSnapshotFailed(ILogger logger, Exception ex, string perspective, Guid streamId);

  [LoggerMessage(EventId = 22, Level = LogLevel.Information,
    Message = "Tier-2 deep maintenance pruned {RowsPruned} ancient ephemeral event-store pointers (an application stream keeps its newest pointer)")]
  static partial void LogPointerPrune(ILogger logger, long rowsPruned);

  [LoggerMessage(EventId = 23, Level = LogLevel.Warning,
    Message = "Tier-2 ephemeral pointer prune failed (non-fatal: a later cycle goes on from where the last call that ended stopped)")]
  static partial void LogPointerPruneFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 51, Level = LogLevel.Information,
    Message = "Purged {Removed} lifecycle-completion markers older than {RetentionDays} days")]
  static partial void LogLifecycleCompletionsPurged(ILogger logger, int removed, int retentionDays);

  [LoggerMessage(EventId = 52, Level = LogLevel.Warning,
    Message = "Lifecycle-completion purge failed at {RetentionDays}-day retention; wh_lifecycle_completions keeps growing until a later cycle succeeds")]
  static partial void LogLifecycleCompletionPurgeFailed(ILogger logger, int retentionDays, Exception ex);

  /// <summary>The maintenance task that trims the integrity ledger to its row cap (migration 221).</summary>
  private const string TRIM_INTEGRITY_LEDGER_TASK = "trim_integrity_ledger";
  // #2174: the status prefix wh_perform_maintenance reports for a task it rolled back alone.
  private const string FAILED_STATUS = "failed";

  // #2256: rows the ledger's row-cap trim removed are buckets closed without a heal. The trim counts every row it removes,
  // so a row already closed by an unhealable mark is counted again; the cap is reached only by a ledger past
  // integrity_ledger_max_entries rows, and the open gauge stays exact either way.
  private static void _recordLedgerTrim(IServiceProvider sp, MaintenanceResult result) {
    if (result.TaskName != TRIM_INTEGRITY_LEDGER_TASK || result.RowsAffected <= 0) {
      return;
    }
    sp.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>()?.LedgerBucketsClosed.Add(result.RowsAffected,
      new KeyValuePair<string, object?>(
        Whizbang.Core.Observability.StreamIntegrityMetrics.HOW_TAG, Whizbang.Core.Observability.StreamIntegrityMetrics.CLOSED_FORGOTTEN));
  }

  [LoggerMessage(EventId = 75, Level = LogLevel.Debug,
    Message = "Stream-integrity ledger tally write failed; this instance's opened and closed buckets are written on the next cycle")]
  static partial void LogLedgerTallyWriteFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 76, Level = LogLevel.Debug,
    Message = "Stream-integrity repair backlog read failed; the backlog gauges report nothing until the next cycle")]
  static partial void LogLedgerBacklogRefreshFailed(ILogger logger, Exception ex);
  [LoggerMessage(EventId = 77, Level = LogLevel.Information,
    Message = "Removed {Removed} handled ledger records older than the {Lookback} repair receptor lookback")]
  static partial void LogHandledLedgerSwept(ILogger logger, long removed, TimeSpan lookback);

  [LoggerMessage(EventId = 78, Level = LogLevel.Warning,
    Message = "The handled ledger sweep failed at the {Lookback} repair receptor lookback; the ledger keeps its records until a later cycle succeeds")]
  static partial void LogHandledLedgerSweepFailed(ILogger logger, TimeSpan lookback, Exception ex);

  [LoggerMessage(EventId = 24, Level = LogLevel.Debug,
    Message = "Stream-integrity ledger gauge refresh failed — convergence gauges will read stale until the next cycle")]
  static partial void LogLedgerGaugeRefreshFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 25, Level = LogLevel.Information,
    Message = "Digest-epoch closure sealed {EpochsClosed} epoch(s) — manifest answers for those ranges now read immutable folds")]
  static partial void LogEpochsClosed(ILogger logger, int epochsClosed);

  [LoggerMessage(EventId = 26, Level = LogLevel.Warning,
    Message = "Digest-epoch closure failed (non-fatal — the frontier advances on a later cycle)")]
  static partial void LogEpochClosureFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 53, Level = LogLevel.Information,
    Message = "Discarded {Count} pending stream-integrity {Table} rows of features that are off ({Types}): minted or delivered for a feature this service has turned off")]
  static partial void LogIntegrityRowsDiscarded(ILogger logger, long count, string table, string types);

  [LoggerMessage(EventId = 54, Level = LogLevel.Warning,
    Message = "Stream-integrity sweep failed; pending rows of features that are off stay until the next cycle (repair rows are still discarded at dispatch when their schedule arrives)")]
  static partial void LogIntegritySweepFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 55, Level = LogLevel.Information,
    Message = "Row retention adopted for {ClrTypeName}: {Backlog} rows past the declared window, draining at up to {BatchSize} per maintenance cycle")]
  static partial void LogRetentionAdopted(ILogger logger, string clrTypeName, long backlog, int batchSize);

  [LoggerMessage(EventId = 30, Level = LogLevel.Warning,
    Message = "Table {Table} holds {Ratio}x the space its live rows need. Autovacuum cannot reclaim this; a rewrite can. Recorded; Whizbang:Workers:Maintenance:TableRewriteStrategy decides what rewrites it: PgSqueeze rewrites it online from the maintenance cycle, and otherwise the post-ready Rewrite step performs it on the next boot as AllowTableRewrite permits (VACUUM FULL takes an ACCESS EXCLUSIVE lock), or rewrite it manually.")]
  static partial void LogRewriteNeeded(ILogger logger, string table, double ratio);

  [LoggerMessage(EventId = 60, Level = LogLevel.Information,
    Message = "Table {Table} was estimated at {Estimate}x but measures {Measured}x by {Method}, under the rewrite threshold of {Threshold}x; it is not queued")]
  static partial void LogRewriteNotConfirmed(ILogger logger, string table, double estimate, double measured, string method, double threshold);

  [LoggerMessage(EventId = 61, Level = LogLevel.Warning,
    Message = "Table {Table} holds {Ratio}x the space its live rows need, measured by {Method} (estimated at {Estimate}x). Autovacuum cannot reclaim this; a rewrite can. Recorded; Whizbang:Workers:Maintenance:TableRewriteStrategy decides what rewrites it: PgSqueeze rewrites it online from the maintenance cycle, and otherwise the post-ready Rewrite step performs it on the next boot as AllowTableRewrite permits (VACUUM FULL takes an ACCESS EXCLUSIVE lock), or rewrite it manually.")]
  static partial void LogRewriteNeededMeasured(ILogger logger, string table, double ratio, string method, double estimate);

  [LoggerMessage(EventId = 33, Level = LogLevel.Warning, Message = "Recording the rewrite request for {Table} failed")]
  static partial void LogRewriteFailed(ILogger logger, string table, Exception ex);

  [LoggerMessage(EventId = 34, Level = LogLevel.Debug, Message = "Could not scan for tables needing rewrite")]
  static partial void LogRewriteScanFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 56, Level = LogLevel.Debug,
    Message = "PreDestruction hook ran for a batch of {TargetCount} ephemeral events (cancel={Cancel}, defer={Defer}) — decision not yet enforced (E2-2)")]
  static partial void LogPreDestruction(ILogger logger, int targetCount, bool cancel, bool defer);

  [LoggerMessage(EventId = 57, Level = LogLevel.Warning,
    Message = "PreDestruction hook threw for a batch of {TargetCount} ephemeral events — attempt {Attempt}/{MaxRetries}; {Outcome}")]
  static partial void LogPreDestructionFailed(ILogger logger, Exception ex, int targetCount, int attempt, int maxRetries, string outcome);

  [LoggerMessage(EventId = 58, Level = LogLevel.Warning,
    Message = "PostDestruction hook threw for a batch of {TargetCount} ephemeral events (non-fatal)")]
  static partial void LogPostDestructionFailed(ILogger logger, Exception ex, int targetCount);

  // #2174: a task of the cycle failed; the cycle's other tasks still run.
  [LoggerMessage(EventId = 79, Level = LogLevel.Warning,
    Message = "Maintenance task '{TaskName}' failed; the cycle's other tasks still run, and this one is tried again next cycle")]
  private static partial void LogMaintenanceTaskFailed(ILogger logger, string taskName, Exception exception);

  // #2174: a task inside the maintenance call failed and was rolled back alone; the call's other tasks committed.
  [LoggerMessage(EventId = 80, Level = LogLevel.Warning,
    Message = "Maintenance task '{TaskName}' failed in the database after {DurationMs}ms and was rolled back alone; the other tasks committed: {Status}")]
  private static partial void LogMaintenanceTaskFailedInDatabase(ILogger logger, string taskName, double durationMs, string status);

  [LoggerMessage(EventId = 5, Level = LogLevel.Information,
    Message = "Maintenance task '{TaskName}' affected {RowsAffected} rows in {DurationMs}ms")]
  static partial void LogMaintenanceResult(ILogger logger, string taskName, long rowsAffected, double durationMs);

  // v0.657 slice 5: stuck-row sentinel. One Warning per stuck row so operators
  // can grep by MessageId, GROUP BY MessageType to find spammy producers, and
  // correlate ClaimedSince against deploy boundaries.
  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "Stuck outbox row sentinel: message_id={MessageId} type={MessageType} stream={StreamId} attempts={Attempts} since={ClaimedSince:o} — row claimed past MaxOutboxAttempts but never drained. Investigate; see operations/observability/stuck-row-sentinel.")]
  static partial void LogStuckOutboxRow(ILogger logger, Guid messageId, string messageType, Guid? streamId, int attempts, DateTime claimedSince);

  [LoggerMessage(EventId = 35, Level = LogLevel.Warning,
    Message = "Offload sweep: no IMessageBodyStore registered under provider '{ProviderName}' — {ClaimCount} expired claim(s) left in the ledger as the operator's signal")]
  private static partial void LogOffloadSweepProviderMissing(ILogger logger, string providerName, int claimCount);

  [LoggerMessage(EventId = 36, Level = LogLevel.Warning,
    Message = "Offload sweep: blob delete failed for {StorageKey} on provider '{ProviderName}'; the ledger row is retained and retried next sweep")]
  private static partial void LogOffloadBlobDeleteFailed(ILogger logger, Exception ex, string storageKey, string providerName);

  [LoggerMessage(EventId = 37, Level = LogLevel.Information,
    Message = "Offload sweep: deleted {DeletedCount} expired blob(s); {FailedCount} left for retry")]
  private static partial void LogOffloadSweepBatch(ILogger logger, int deletedCount, int failedCount);

  [LoggerMessage(EventId = 38, Level = LogLevel.Warning,
    Message = "Offload sweep failed; it retries next maintenance cycle")]
  private static partial void LogOffloadSweepFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 39, Level = LogLevel.Information,
    Message = "Row guard decisions: offered {Offered}, proceeded {Proceeded}, deferred {Deferred}, canceled {Canceled}")]
  private static partial void LogRowGuardDecisions(ILogger logger, int offered, int proceeded, int deferred, int canceled);

  [LoggerMessage(EventId = 40, Level = LogLevel.Warning,
    Message = "Row guard offering failed for {RowCount} row(s) (attempt {Attempt}/{MaxRetries}); the batch is held and re-offered next cycle")]
  private static partial void LogRowGuardFailed(ILogger logger, Exception ex, int rowCount, int attempt, int maxRetries);

  [LoggerMessage(EventId = 41, Level = LogLevel.Information,
    Message = "Perspective-row sweeps: expiry {TtlRows} row(s) ({TtlStatus}); cap {CapRows} row(s) ({CapStatus})")]
  private static partial void LogRowSweepCompleted(ILogger logger, int ttlRows, string ttlStatus, int capRows, string capStatus);

  [LoggerMessage(EventId = 42, Level = LogLevel.Warning,
    Message = "A row guard's OnAfterReap failed; ignored — observers never block destruction")]
  private static partial void LogRowGuardAfterFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 43, Level = LogLevel.Warning,
    Message = "Perspective-row sweep step failed; it retries next maintenance cycle")]
  private static partial void LogRowSweepFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 44, Level = LogLevel.Information,
    Message = "Stream-group cascade: {SeedCount} origin eviction(s) expanded to {CascadeCount} sibling row(s), {DeletedCount} destroyed")]
  private static partial void LogStreamGroupCascade(ILogger logger, int seedCount, int cascadeCount, int deletedCount);

  [LoggerMessage(EventId = 45, Level = LogLevel.Warning,
    Message = "Stream-group cascade failed; the journal retries next maintenance cycle")]
  private static partial void LogStreamGroupCascadeFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 81, Level = LogLevel.Debug,
    Message = "Row-eviction journal: drained {DrainedCount} eviction(s) with no stream group to cascade to; each is recorded as covered for the coverage audit")]
  private static partial void LogUncascadedEvictionsDrained(ILogger logger, int drainedCount);

  [LoggerMessage(EventId = 46, Level = LogLevel.Information,
    Message = "Settled apply-path fold: {FoldedCount} idle stream(s) folded into the signature counts")]
  private static partial void LogSettledFold(ILogger logger, int foldedCount);

  [LoggerMessage(EventId = 82, Level = LogLevel.Information,
    Message = "Maintenance pass {Pass} running: trigger={Trigger}, admission={Admission}, role={Role}")]
  private static partial void LogPassStarted(
    ILogger logger, long pass, MaintenanceRunTrigger trigger, MaintenanceRunAdmission admission, MaintenanceRunRole role);

  [LoggerMessage(EventId = 85, Level = LogLevel.Error,
    Message = "Maintenance task '{TaskName}' has failed {Cycles} cycles in a row, so its work has not been done since; it is " +
              "tried again every cycle and each failure is a warning with its exception. whizbang.maintenance.consecutive_failures " +
              "carries the run (Whizbang:Workers:Maintenance:FailedCyclesBeforeError)")]
  private static partial void LogMaintenanceTaskFailingRepeatedly(ILogger logger, string taskName, int cycles);

  [LoggerMessage(EventId = 86, Level = LogLevel.Information,
    Message = "Maintenance task '{TaskName}' ran again after failing {Cycles} cycles in a row: recovered")]
  private static partial void LogMaintenanceTaskRecovered(ILogger logger, string taskName, int cycles);

  [LoggerMessage(EventId = 59, Level = LogLevel.Warning,
    Message = "Maintenance step {StepName} failed; the remaining steps still ran and it retries next cycle")]
  private static partial void LogMaintenanceStepFailed(ILogger logger, string stepName, Exception exception);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Heavy maintenance step {Step} put off on pass {Pass} after the start, so a fleet started together does not catch up at once")]
  private static partial void LogHeavyStepPutOffAfterStart(ILogger logger, string step, long pass);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Maintenance {Work} deferred to a later cycle: the database server is too busy for heavy work ({Kind})")]
  private static partial void LogHeavyWorkDeferred(ILogger logger, string work, string kind);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "Stuck inbox row sentinel: message_id={MessageId} type={MessageType} stream={StreamId} attempts={Attempts} since={ClaimedSince:o} — row claimed past MaxInboxAttempts but never drained. Investigate; see operations/observability/stuck-row-sentinel.")]
  static partial void LogStuckInboxRow(ILogger logger, Guid messageId, string messageType, Guid? streamId, int attempts, DateTime claimedSince);

  [LoggerMessage(EventId = 66, Level = LogLevel.Warning,
    Message = "Exhausted inbox row {MessageId} ({MessageType}) dead-lettered by maintenance: attempts={Attempts} > max={MaxAttempts}, "
            + "and no dispatcher concluded it; its last recorded error is kept on the dead letter")]
  static partial void LogExhaustedDeadLettered(ILogger logger, Guid messageId, string messageType, int attempts, int maxAttempts);

  [LoggerMessage(EventId = 67, Level = LogLevel.Warning,
    Message = "Maintenance could not dead-letter exhausted inbox row {MessageId}; it is tried again next cycle")]
  static partial void LogExhaustedMoveFailed(ILogger logger, Guid messageId, Exception exception);

  [LoggerMessage(EventId = 68, Level = LogLevel.Warning,
    Message = "Maintenance dropped {Dropped} of {Count} exhausted control-plane inbox row(s) past max={MaxAttempts} that no "
            + "dispatcher concluded; control-plane traffic is never stored and its sender re-issues it")]
  static partial void LogExhaustedControlPlaneDropped(ILogger logger, int dropped, int count, int maxAttempts);

  [LoggerMessage(EventId = 69, Level = LogLevel.Warning,
    Message = "Maintenance could not drop {Count} exhausted control-plane inbox row(s); they are tried again next cycle")]
  static partial void LogExhaustedDropFailed(ILogger logger, int count, Exception exception);

  [LoggerMessage(EventId = 70, Level = LogLevel.Warning,
    Message = "{Count} exhausted inbox row(s) past max={MaxAttempts} were not concluded: no dead-letter store is configured, "
            + "so they are kept and reported by the stuck-row sentinel")]
  static partial void LogExhaustedNotStored(ILogger logger, int count, int maxAttempts);

  [LoggerMessage(EventId = 91, Level = LogLevel.Warning,
    Message = "A run-request tick failed; the requests it held are reclaimed once their lease lapses, and the next tick tries again (#3290)")]
  static partial void LogRunRequestTickFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 92, Level = LogLevel.Information,
    Message = "A maintenance run request waits for the idle gate ({Reason}); it runs in the first pass the gate admits, or " +
              "pass SkipIdleGate to run it now (#3290)")]
  static partial void LogRunRequestWaitsForIdleGate(ILogger logger, HousekeepingCoordinator.Verdict reason);
}

/// <summary>Configuration for <see cref="MaintenanceWorker"/>.</summary>
/// <docs>fundamentals/work-coordinator/configuration-reference</docs>
// Removed with the legacy publisher worker. Maintenance now runs on the idle-gated cadence: an admission interval, a
// settled dwell, and a forced run once deferrals have lasted MaxDeferral.
[Whizbang.Core.Configuration.RemovedConfigurationKey("Whizbang:WorkCoordinator:MaintenanceInterval",
  "Whizbang:Workers:Maintenance:IntervalMinutes", "Whizbang:Housekeeping:SettledCooldown", "Whizbang:Housekeeping:MaxDeferral")]
public sealed class MaintenanceWorkerOptions {
  /// <summary>
  /// Killswitch. Set to <c>false</c> to disable the maintenance loop. Default <c>true</c>.
  /// </summary>
  public bool Enabled { get; set; } = true;

  /// <summary>
  /// Whether maintenance may rewrite a table to reclaim space it holds but cannot use.
  /// Default <c>false</c> — detect and report only.
  /// </summary>
  /// <remarks>
  /// A rewrite takes an ACCESS EXCLUSIVE lock for its duration, and the framework cannot know how
  /// large a consumer's table is. Taking that lock unattended is the operator's decision, so the
  /// default reports the need and does nothing. The backing SQL re-measures every candidate at
  /// call time, so enabling this cannot trigger a rewrite of a table that is already lean.
  /// </remarks>
  public bool AllowTableRewrite { get; set; }

  /// <summary>
  /// How the post-ready <c>Rewrite</c> step reclaims the space of recorded tables
  /// (<c>Whizbang:Workers:Maintenance:TableRewriteStrategy</c>). Default <see cref="Workers.TableRewriteStrategy.Auto"/>:
  /// an online rewrite from the maintenance cycle when pg_squeeze, or pg_repack with its client in process, is Ready
  /// (#2319); otherwise <c>VACUUM FULL</c> at boot when <see cref="AllowTableRewrite"/> permits it, and otherwise detect
  /// and report. <see cref="Workers.TableRewriteStrategy.PgSqueeze"/> requires the pg_squeeze extension.
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#table-rewrite-strategy</docs>
  public TableRewriteStrategy TableRewriteStrategy { get; set; } = TableRewriteStrategy.Auto;

  /// <summary>
  /// The most heap bytes one maintenance cycle rewrites online when <see cref="TableRewriteStrategy"/> is
  /// <see cref="Workers.TableRewriteStrategy.PgSqueeze"/> (<c>Whizbang:Workers:Maintenance:OnlineRewriteMaxBytesPerCycle</c>).
  /// Default 1 GiB. pg_squeeze writes a full copy of each table it rewrites, plus the WAL for it, so this bounds the extra
  /// disk and WAL one cycle can cause. Queued tables are taken largest bloat first; one that does not fit what is left
  /// waits for a later cycle. One larger than the whole budget gets a cycle of its own (#2434): the cycle that reaches it
  /// before any other table rewrites it alone, so a cycle never copies more than the larger of the budget and that one
  /// table. <c>0</c> rewrites nothing.
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#online-rewrite</docs>
  public long OnlineRewriteMaxBytesPerCycle { get; set; } = 1L << 30;

  /// <summary>
  /// The most perspective tables one maintenance cycle rewrites by a blue-green rebuild when
  /// <see cref="TableRewriteStrategy"/> is <see cref="Workers.TableRewriteStrategy.Online"/> and no online extension is
  /// usable (<c>Whizbang:Workers:Maintenance:BlueGreenRewriteMaxPerCycle</c>). Default 1: a rebuild replays every
  /// stream of its perspective, so several large perspectives are not rebuilt at once. The heap bytes still count
  /// against <see cref="OnlineRewriteMaxBytesPerCycle"/>. <c>0</c> rebuilds nothing.
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#blue-green-rewrite</docs>
  public int BlueGreenRewriteMaxPerCycle { get; set; } = 1;

  /// <summary>
  /// How long the table a blue-green rebuild replaced is kept as the way back before the maintenance cycle drops it (#3358)
  /// (<c>Whizbang:Workers:Maintenance:KeptPerspectiveTableRetention</c>). Default 14 days; above zero. Counted from the swap
  /// that kept it; a table no swap recorded (kept before this release) is counted from the first cycle that finds it, and is
  /// dropped only when the swap's own names show on it. To keep none, set
  /// <see cref="Perspectives.BlueGreenRebuildOptions.KeepPreviousTable"/> to false instead.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#the-kept-table-has-a-time-limit</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/KeptPerspectiveTableStepTests.cs:TheSettings_HaveDefaults_AndAreValidatedNamingTheirKeysAsync</tests>
  public TimeSpan KeptPerspectiveTableRetention { get; set; } = TimeSpan.FromDays(14);

  /// <summary>
  /// The longest the drop of a kept table waits for its lock before it leaves the table to a later cycle (#3358)
  /// (<c>Whizbang:Workers:Maintenance:KeptPerspectiveTableDropLockTimeout</c>, applied as <c>lock_timeout</c>). Default 2
  /// seconds; above zero.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#the-kept-table-has-a-time-limit</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/KeptPerspectiveTableStepTests.cs:TheSettings_HaveDefaults_AndAreValidatedNamingTheirKeysAsync</tests>
  public TimeSpan KeptPerspectiveTableDropLockTimeout { get; set; } = TimeSpan.FromSeconds(2);

  /// <summary>
  /// How many times its expected size an index on a queue table that churns to empty may grow before the maintenance
  /// cycle rebuilds it with <c>REINDEX INDEX CONCURRENTLY</c> (<c>Whizbang:Workers:Maintenance:ReindexBloatThreshold</c>).
  /// Default <c>3.0</c>, the same line a table is queued for rewrite at; <c>0</c> turns the rebuild off. Any other value
  /// must be finite and greater than 1, because a freshly built index measures about 1 and would be rebuilt every cycle.
  /// One index is rebuilt per cycle, fleet-wide, the one with the most bytes to give back (#1746).
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#queue-index-rebuild</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/QueueIndexReindexStepTests.cs</tests>
  public double ReindexBloatThreshold { get; set; } = QueueIndexReindexStep.DEFAULT_THRESHOLD;

  /// <summary>
  /// The longest the queue-index rebuild, or the drop of a leftover, waits for any one lock
  /// (<c>Whizbang:Workers:Maintenance:ReindexLockTimeout</c>, applied as <c>lock_timeout</c>). Default one minute. A
  /// concurrent rebuild waits for every transaction older than it while it holds a lock on the table that blocks
  /// <c>ANALYZE</c>, so an idle transaction would otherwise hold both for as long as it stays open. Past the bound the
  /// rebuild gives up, warns naming the sessions it waited on, drops the invalid copy it left, and is tried again on a later
  /// cycle (#2611). Must be positive.
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#a-rebuild-never-waits-for-hours</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/QueueIndexReindexStepTests.cs:TheLockTimeout_DefaultsToOneMinute_AndBindsFromConfigurationAsync</tests>
  public TimeSpan ReindexLockTimeout { get; set; } = QueueIndexRebuild.DefaultLockTimeout;

  /// <summary>
  /// The longest a pg_squeeze rewrite waits for the brief exclusive lock that makes a table safe to squeeze
  /// (<c>Whizbang:Workers:Maintenance:SqueezeLockTimeout</c>, applied as <c>lock_timeout</c>). Default 2 seconds. Needed
  /// once per table, and only for one with a column default PostgreSQL never wrote into its older rows, which pg_squeeze
  /// would otherwise index as empty (#3442). Every statement on the table queues behind the wait, so keep it short; past it
  /// the table is left for a later cycle. Must be positive.
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PgSqueezeTableRewriterTests.cs:TheLockTimeout_DefaultsToTwoSeconds_AndBindsFromConfigurationAsync</tests>
  public TimeSpan SqueezeLockTimeout { get; set; } = SqueezeLockTimeouts.Default.Guard;

  /// <summary>
  /// The most streams one maintenance cycle rebuilds from their events to repair a perspective table whose damaged index let
  /// a second row in under one key (<c>Whizbang:Workers:Maintenance:DamagedIndexStreamsPerCycle</c>). Default 100; the rest
  /// follow on later cycles. <c>0</c> rebuilds none, so such a table is only reported (#3442).
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DamagedIndexRepairStepTests.cs:TheStreamsPerCycle_DefaultTo100_BindFromConfiguration_AndAreValidatedAsync</tests>
  public int DamagedIndexStreamsPerCycle { get; set; } = 100;

  /// <summary>
  /// The bloat ratio at or above which a table is offered for rewrite
  /// (<c>Whizbang:Workers:Maintenance:TableRewriteBloatThreshold</c>, written to <c>wh_settings.table_rewrite_bloat_threshold</c>).
  /// Unset (the default), it is 2.0 when this start rewrites with an online tool (pg_squeeze, pg_repack,
  /// <see cref="Workers.TableRewriteStrategy.Online"/>, or <see cref="Workers.TableRewriteStrategy.Auto"/> resolved to one)
  /// and 3.0 for <c>VACUUM FULL</c> or detection only. When set it must be finite and greater than 1.
  /// </summary>
  /// <remarks>
  /// Configuration is the source of truth: the boot-time <c>Rewrite</c> step writes the effective value to
  /// <c>wh_settings</c> on every start, so a value edited there by hand is put back on the next start (#2319).
  /// </remarks>
  /// <docs>operations/infrastructure/storage-maintenance#rewrite-thresholds</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TableRewriteSettingsTests.cs</tests>
  public double? TableRewriteBloatThreshold { get; set; }

  /// <summary>
  /// The fewest rows a table must hold to be measured for rewrite (<c>Whizbang:Workers:Maintenance:TableRewriteMinRows</c>,
  /// written to <c>wh_settings.table_rewrite_min_rows</c>). Unset (the default), 1,000: with fewer rows the per-row
  /// average is dominated by page overhead. A TOAST relation is measured against at least this many chunks. When set it
  /// must be zero or greater. Written on every start, as <see cref="TableRewriteBloatThreshold"/> is.
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#rewrite-thresholds</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TableRewriteSettingsTests.cs</tests>
  public long? TableRewriteMinRows { get; set; }

  /// <summary>
  /// The size, in bytes of heap, TOAST and indexes together, at which a table with fewer rows than
  /// <see cref="TableRewriteMinRows"/> is measured for rewrite anyway (<c>Whizbang:Workers:Maintenance:TableRewriteMinBytes</c>,
  /// written to <c>wh_settings.table_rewrite_min_bytes</c>). Unset (the default), 64 MiB. A table of few rows that keeps
  /// the out-of-line space of values it no longer holds, such as a dead-letter store whose large envelopes were purged,
  /// otherwise never reached the row floor, and nothing returned its space (#3085). When set it must be zero or greater.
  /// Written on every start, as <see cref="TableRewriteBloatThreshold"/> is.
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#rewrite-thresholds</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TableRewriteSettingsTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableRewriteDetectionSqlTests.cs</tests>
  public long? TableRewriteMinBytes { get; set; }

  /// <summary>
  /// How far past the ratio its last rewrite left it a table must regrow before it is offered again
  /// (<c>Whizbang:Workers:Maintenance:TableRewriteRegrowthFactor</c>, written to
  /// <c>wh_settings.table_rewrite_regrowth_factor</c>). Unset (the default), 1.5. When set it must be finite and
  /// greater than 1. Written on every start, as <see cref="TableRewriteBloatThreshold"/> is.
  /// </summary>
  /// <remarks>
  /// The estimate cannot see page headers, alignment or the fillfactor reserve, so a table rewritten a moment ago can read
  /// 1.5x to 2x and stay there. With a threshold below that it would be rewritten every cycle for nothing. A table whose
  /// last rewrite (<c>wh_table_rewrite_history.bloat_after</c>) left it at F is offered only once it reads
  /// F times this factor, or the threshold if that is higher: the churn stops, and real regrowth is still caught. A
  /// table with no recorded rewrite is offered at the threshold, and a lowered fillfactor is owed its rewrite whatever
  /// the floor says (#2319).
  /// </remarks>
  /// <docs>operations/infrastructure/storage-maintenance#post-rewrite-floor</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TableRewriteSettingsTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteRegrowthFloorSqlTests.cs</tests>
  public double? TableRewriteRegrowthFactor { get; set; }

  /// <summary>
  /// Settings of the individual rewrite strategies (<c>Whizbang:Workers:Maintenance:TableRewrite</c>): today, how
  /// <see cref="Workers.TableRewriteStrategy.PgRepack"/> runs.
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#pg-repack</docs>
  public TableRewriteOptions TableRewrite { get; } = new();

  /// <summary>
  /// Whether an instance that takes the maintainer duty over from another instance (a hand-off, or a
  /// takeover after the holder lapsed) vacuums the work tables, as a first assignment always does.
  /// Default <c>true</c>.
  /// </summary>
  /// <remarks>
  /// The vacuum runs when an instance acquires the duty, never merely because it started, so an
  /// instance joining a fleet that already has a holder never runs it (#1351). Turn this off when
  /// hand-offs are frequent and the regular maintenance cycle and autovacuum are enough between them.
  /// The previous holder is the last instance the duty recorded, so after the whole fleet stops, the
  /// next cold start counts as a reassignment too.
  /// </remarks>
  /// <docs>operations/startup/capabilities-and-duties#vacuum-on-acquiring-the-maintainer-duty</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/WorkTableVacuumOnAcquisitionTests.cs</tests>
  public bool MaintainOnReassignment { get; set; } = true;

  /// <summary>
  /// A work table vacuumed (by any instance, or by autovacuum) within this long is not vacuumed again when an instance
  /// acquires the maintainer duty (#2140). Default 10 minutes; <see cref="TimeSpan.Zero"/> vacuums on every acquisition.
  /// </summary>
  /// <remarks>
  /// A restart can move the duty more than once in a minute; each acquisition used to vacuum every work table again. The
  /// database records when each table was last vacuumed, for the whole fleet, so a hand-off that follows a takeover
  /// finds the tables just vacuumed and leaves them.
  /// </remarks>
  /// <docs>operations/startup/capabilities-and-duties#vacuum-on-acquiring-the-maintainer-duty</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/WorkTableVacuumOnAcquisitionTests.cs:SkipAcquisitionVacuumWithin_DefaultsToTenMinutesAsync</tests>
  public TimeSpan SkipAcquisitionVacuumWithin { get; set; } = TimeSpan.FromMinutes(10);

  /// <summary>
  /// Interval between maintenance runs, in minutes. Default 10.
  /// <para>
  /// perform_maintenance is the only path that cleans abandoned <c>wh_active_streams</c> rows
  /// (rows whose owning instance is no longer in <c>wh_service_instances</c>). When an instance
  /// dies or is scaled in, its ownership rows persist until this loop runs. >10 min lets that
  /// accumulate, degrading owner-preferring claim. The audit gap #5 lock test in
  /// <c>MaintenanceWorkerTests.DefaultIntervalMinutes_IsLessThanOrEqualTo10MinutesAsync</c>
  /// fails if a future refactor weakens this default.
  /// </para>
  /// </summary>
  public int IntervalMinutes { get; set; } = 10;

  /// <summary>
  /// How long the first maintenance pass after a start waits, at most, as a share of <see cref="IntervalMinutes"/>,
  /// drawn at random for each start (#2911). A pass that ran the moment every instance started put every database on a
  /// shared server through its first cycle together after a fleet-wide restart. From 0 (run at once) to 1.
  /// </summary>
  /// <remarks>
  /// Configuration key <c>Whizbang:Workers:Maintenance:FirstPassJitter</c>, environment variable
  /// <c>Whizbang__Workers__Maintenance__FirstPassJitter</c>. Default 0.5.
  /// </remarks>
  /// <docs>fundamentals/workers/maintenance-steps#the-first-pass-after-a-start</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/MaintenanceWorkerLifecycleTests.cs:ExecuteAsync_TheFirstPass_WaitsADrawnShareOfTheInterval_BeforeItRunsAsync</tests>
  public double FirstPassJitter { get; set; } = 0.5;

  /// <summary>
  /// The cycles in a row a maintenance task or step may fail before the failure is reported as an error
  /// (<c>Whizbang:Workers:Maintenance:FailedCyclesBeforeError</c>, default 3, #3068). Every failure is a warning with its
  /// exception and is counted (<c>whizbang.maintenance.task_failures</c>); the run is a gauge
  /// (<c>whizbang.maintenance.consecutive_failures</c>). The failure that makes this many in a row is logged once as an
  /// error, and the task's next run after it logs that it recovered. At least 1.
  /// </summary>
  /// <docs>operations/infrastructure/maintenance#a-task-that-keeps-failing-is-reported</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:AStepThatRecovers_ReportsItsRecovery_AndAFreshRunCountsFromOneAsync</tests>
  public int FailedCyclesBeforeError { get; set; } = 3;

  /// <summary>
  /// The most sealed digest epochs one maintenance tick of one instance drains from the sealed-epoch refold queue
  /// (<c>Whizbang:Workers:Maintenance:SealedEpochRefoldsPerTick</c>, default 64, #3219). A commit that writes into a sealed
  /// epoch while its lock is held queues the refold instead of waiting (#3205); every running instance drains the queue on
  /// every tick, oldest first, whatever the integrity options and however busy the service is. An epoch left waiting
  /// longer than two intervals is reported as a health fact. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerSealedEpochRefoldDrainTests.cs:TheBudget_DefaultsTo64_BindsFromConfiguration_AndIsAtLeastOneAsync</tests>
  public int SealedEpochRefoldsPerTick { get; set; } = 64;

  /// <summary>
  /// v0.657 slice 5: structural stuck-row sentinel killswitch. When <c>true</c>
  /// (default), the maintenance worker calls
  /// <see cref="IWorkCoordinator.FindStuckOutboxRowsAsync"/> and
  /// <see cref="IWorkCoordinator.FindStuckInboxRowsAsync"/> once per cycle and
  /// emits a Warning per row. Set to <c>false</c> if the canary ever becomes
  /// noisy and you want to disable it independently of the rest of maintenance.
  /// </summary>
  /// <docs>operations/observability/stuck-row-sentinel</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerStuckRowSentinelTests.cs:MaintenanceTick_SentinelDisabled_DoesNotInvokeSentinelMethodsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerStuckRowSentinelTests.cs:MaintenanceTick_NoStuckRows_EmitsNoSentinelWarningsAsync</tests>
  public bool StuckRowSentinelEnabled { get; set; } = true;

  /// <summary>
  /// Attempts threshold for the stuck-row sentinel. A row is "stuck" when
  /// <c>attempts &gt; StuckRowSentinelMaxAttempts</c> AND <c>processed_at IS NULL</c>.
  /// Default 10 — matches the
  /// <see cref="OutboxDrainWorkerOptions.MaxOutboxAttempts"/> default.
  /// </summary>
  /// <docs>operations/observability/stuck-row-sentinel</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerStuckRowSentinelTests.cs:MaintenanceTick_StuckOutboxRow_EmitsWarningPerRowAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerStuckRowSentinelTests.cs:MaintenanceTick_NoStuckRows_EmitsNoSentinelWarningsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerStuckRowSentinelTests.cs:MaintenanceTick_SentinelDisabled_DoesNotInvokeSentinelMethodsAsync</tests>
  public int StuckRowSentinelMaxAttempts { get; set; } = 10;

  /// <summary>
  /// Cap on returned stuck rows per cycle so Warning emission is bounded under
  /// saturation. Default 50 — high enough to catch a typical incident,
  /// low enough that log volume stays manageable.
  /// </summary>
  /// <docs>operations/observability/stuck-row-sentinel</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerStuckRowSentinelTests.cs:MaintenanceTick_StuckOutboxRow_EmitsWarningPerRowAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerStuckRowSentinelTests.cs:MaintenanceTick_MultipleStuckRows_OneWarningEachAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerStuckRowSentinelTests.cs:MaintenanceTick_SentinelDisabled_DoesNotInvokeSentinelMethodsAsync</tests>
  public int StuckRowSentinelLimit { get; set; } = 50;

  /// <summary>
  /// Whether each maintenance cycle concludes the inbox rows past <c>MaxInboxAttempts</c> that no dispatcher concluded
  /// (#2117): a domain message is moved to the dead-letter store, keeping its last recorded error, and control-plane
  /// traffic is dropped. Default <c>true</c>. The attempt ceiling is enforced where a row is dispatched, so a row the
  /// claim keeps charging that never reaches a dispatcher is otherwise retried for ever.
  /// </summary>
  /// <docs>operations/observability/stuck-row-sentinel#exhausted-rows-are-concluded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerExhaustedInboxConclusionTests.cs:Disabled_ConcludesNothingAsync</tests>
  public bool ConcludeExhaustedInboxRows { get; set; } = true;

  /// <summary>
  /// The most exhausted inbox rows one maintenance cycle concludes. Default 500; the rest are concluded on later cycles.
  /// </summary>
  /// <docs>operations/observability/stuck-row-sentinel#exhausted-rows-are-concluded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerExhaustedInboxConclusionTests.cs:ExhaustedDomainRow_IsMovedToTheDeadLetterStore_AsMaxAttemptsExceededAsync</tests>
  public int ExhaustedInboxConcludeLimit { get; set; } = 500;

  /// <summary>
  /// Backoff (seconds) before a FAILED destruction batch (a throwing <c>PreDestruction</c> hook) is retried.
  /// The batch is held for this long, so the next maintenance cycle re-offers it to the hook. Default 300 (5m).
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  public int DestructionRetryBackoffSeconds { get; set; } = 300;

  /// <summary>
  /// Max retries of a failing destruction batch before a FORCED delete (the reaper deletes the batch despite
  /// the failing hook, so a permanently-broken hook can never leak storage). Default 5.
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  public int MaxDestructionRetries { get; set; } = 5;

  /// <summary>
  /// The failure policy applied when a <c>PreDestruction</c> hook keeps failing: retry-then-forced-delete
  /// (default), retry-then-keep (never lose the data), or force-delete-immediately. The global default; a
  /// per-type <c>[Ephemeral(OnDestroyFailure)]</c> override is a later refinement.
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  public Lifecycle.OnDestroyFailure OnDestroyFailure { get; set; } = Lifecycle.OnDestroyFailure.RetryThenForcedDelete;

  /// <summary>
  /// Rows deleted per perspective per cycle by the expiry sweep, so a historical backlog drains
  /// across cycles instead of in one statement. Default 5000.
  /// </summary>
  public int RowReapBatchSize { get; set; } = 5000;

  /// <summary>
  /// Days a lifecycle-completion marker is kept before <c>MaintenanceWorker</c> sweeps it.
  /// </summary>
  /// <remarks>
  /// Matches the 7 days migration 035 documented when it created the table and its
  /// <c>completed_at</c> index. The marker only has to outlive the window in which startup
  /// reconciliation would look back for an event whose perspectives finished while PostLifecycle
  /// never fired; past that it is dead weight on a table that grows once per event.
  /// Set to 0 to disable the sweep.
  /// </remarks>
  public int LifecycleCompletionRetentionDays { get; set; } = 7;

  /// <summary>
  /// Minimum minutes between cap sweeps service-wide (fleet watermark). The cap eviction ranks
  /// with a window function no index avoids, so it runs on a slower cadence than the expiry
  /// ladder. Default 60.
  /// </summary>
  public int RowCapSweepClaimWindowMinutes { get; set; } = 60;

  /// <summary>
  /// Rows offered per guarded perspective per cycle to a registered
  /// <see cref="Lifecycle.IPerspectiveRowDestructionGuard"/>. Default 500.
  /// </summary>
  public int RowGuardCollectLimit { get; set; } = 500;

  /// <summary>
  /// Origin evictions claimed from the journal per cycle for stream-group cascade processing.
  /// Default 1000; leftovers are claimed next cycle.
  /// </summary>
  public int RowCascadeDrainLimit { get; set; } = 1000;

  /// <summary>Idle days before a stream counts as settled and folds its apply path. Default 90.</summary>
  public int SettledFoldIdleDays { get; set; } = 90;

  /// <summary>Streams folded per settled-fold sweep. Default 1000.</summary>
  public int SettledFoldBatchSize { get; set; } = 1000;

  /// <summary>Minimum hours between settled folds service-wide (fleet watermark). Default 24.</summary>
  public int SettledFoldClaimWindowHours { get; set; } = 24;

  /// <summary>
  /// Retention windows the sweep reads from <c>wh_settings</c>, published by each cycle, under
  /// <c>Whizbang:Workers:Maintenance:Retention</c>. Every window is unset by default, which leaves the stored value alone.
  /// </summary>
  /// <docs>operations/configuration/configuration-reference#database-side-settings</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBindingTests.cs:MaintenanceRetention_BindsFromItsEnvironmentVariablesAsync</tests>
  public MaintenanceRetentionOptions Retention { get; set; } = new();

  /// <summary>
  /// The built-in partition manager, under <c>Whizbang:Workers:Maintenance:Partitioning</c>: off by default, three
  /// intervals created ahead. See <see cref="MaintenancePartitioningOptions"/>.
  /// </summary>
  /// <docs>operations/infrastructure/partitioned-ledgers#enabling-it</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PartitioningOptionsTests.cs:Partitioning_BindsFromItsEnvironmentVariablesAsync</tests>
  public MaintenancePartitioningOptions Partitioning { get; set; } = new();
}
