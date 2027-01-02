// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Workers;

/// <summary>
/// Stream-integrity Phases A + L: the scheduled deep audit (default daily, ON by default).
/// Each cycle runs two halves, the cross-service one first (#3382), so the walk of a large store never holds a seal back:
/// <list type="bullet">
/// <item><b>Local (L)</b> — perspective coverage gaps (settled history a registered perspective
/// never folded: no cursor, no pending work) → <see cref="PerspectiveCoverageGapDetected"/>
/// reports; at <see cref="IntegrityRepairMode.AutoRepairCapped"/> a capped rebuild per gap, run in this service through
/// <see cref="Perspectives.IPerspectiveRebuildRequestHandler"/> and never put on the transport (#2344).</item>
/// <item><b>Cross-service (A)</b> — for every origin this consumer knows (the checkpoint
/// tracker's origin set), a DIRECTED <see cref="RequestIntegrityManifest"/> asking for its
/// identity digests of the event types this consumer consumes (#2058: its consumer registry, plus the
/// namespaces it absorbs; never every type it knows). The manifests come back targeted;
/// comparison happens in the manifest receptor.</item>
/// </list>
/// Runs on the instance holding the maintainer duty, and only once the housekeeping idle gate admits integrity work
/// (forced through after <c>Whizbang:Housekeeping:MaxDeferral</c>): the audit's recomputes and requests compete with
/// live traffic for the same store (#2001). A cycle it could not run is retried on the startup window.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <docs>resilience/stream-integrity#a-lap-of-a-large-store-takes-several-audits</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityAuditWorkerTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/IntegrityAuditWorkerBranchCoverageTests.CoverageBudget.cs</tests>
public sealed partial class IntegrityAuditWorker(
  IServiceScopeFactory scopeFactory,
  IOptions<StreamIntegrityOptions> options,
  ILogger<IntegrityAuditWorker> logger) : BackgroundService, IIntegritySweepRunner {
  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  private readonly StreamIntegrityOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly ILogger<IntegrityAuditWorker> _logger = ArgumentGuard.NotNull(logger);
  private int _cycleCount;
  private readonly PerspectiveGapRepairLedger _gapLedger = new();

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    if (!_options.AuditEnabled) {
      LogDisabled(_logger);
      try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { /* stopping is the normal way out of this wait */ }
      return;
    }
    LogStarted(_logger, _options.AuditIntervalMinutes);

    var firstCycle = true;
    // A cycle that reached no origins has not audited across services; the next delay re-arms the
    // startup window rather than the steady interval.
    var askedNobody = false;
    while (!stoppingToken.IsCancellationRequested) {
      // Startup-first by default: the first audit fires after a jittered startup window so
      // historical divergence heals minutes after a deploy — the jitter de-synchronizes a fleet
      // rollout and A1c's type-level exchange keeps each audit at O(types) wire cost. Opting out
      // (AuditOnStartup=false) restores interval-first scheduling; Phase B covers the fresh
      // window either way.
      var delay = ComputeNextAuditDelay(_options, Random.Shared.NextDouble, askedNobody: firstCycle || askedNobody);
      firstCycle = false;
      try {
        await Task.Delay(delay, stoppingToken);
      } catch (OperationCanceledException) {
        break;
      }
      try {
        askedNobody = await _runAuditCoreAsync(forceFullCompare: false, forceRecheck: false, stoppingToken);
      } catch (OperationCanceledException) {
        break;
      } catch (Exception ex) {
        LogError(_logger, ex);
      }
    }
  }

  /// <summary>
  /// The first cycle's delay: a jittered startup window (30s floor + up to
  /// <see cref="StreamIntegrityOptions.StartupAuditMaxJitterSeconds"/> splay) when
  /// <see cref="StreamIntegrityOptions.AuditOnStartup"/> is on; the full interval otherwise.
  /// </summary>
  /// <param name="options">Integrity options.</param>
  /// <param name="jitter">Uniform [0,1) source (injectable for deterministic tests).</param>
  internal static TimeSpan ComputeFirstAuditDelay(StreamIntegrityOptions options, Func<double> jitter) =>
    ComputeNextAuditDelay(options, jitter, askedNobody: true);

  /// <summary>
  /// The delay before the next cycle. The jittered startup window is used for the first cycle and
  /// again after any cycle that had no origins to ask — such a cycle audited nothing across
  /// services, and waiting out the full interval (a day by default) to discover the fleet is
  /// indistinguishable from never discovering it. The jitter is retained on the retry so a fleet
  /// that all asked nobody does not then all retry in unison.
  /// </summary>
  /// <param name="options">Integrity options.</param>
  /// <param name="jitter">Uniform [0,1) source (injectable for deterministic tests).</param>
  /// <param name="askedNobody">Whether the cycle just completed reached no origins at all.</param>
  internal static TimeSpan ComputeNextAuditDelay(
      StreamIntegrityOptions options, Func<double> jitter, bool askedNobody) =>
    options.AuditOnStartup && askedNobody
      ? TimeSpan.FromSeconds(30 + (Math.Max(0, options.StartupAuditMaxJitterSeconds) * jitter()))
      : TimeSpan.FromMinutes(options.AuditIntervalMinutes);

  /// <summary>One audit cycle: the cross-service manifest requests, then the local coverage half.</summary>
  public Task RunAuditOnceAsync(CancellationToken cancellationToken) =>
    _runAuditCoreAsync(forceFullCompare: false, forceRecheck: false, cancellationToken);

  /// <summary>
  /// One audit cycle an operator asked for now (#3290): it takes no cycle claim, asks every origin (or only
  /// <paramref name="originServiceId"/>) whether or not its window moved, and leaves the every-Nth counter alone. It still
  /// runs only on the maintainer and only when the idle gate admits it.
  /// </summary>
  /// <param name="fullHistoryCompare">Run the full-history compare in this cycle (when it is enabled).</param>
  /// <param name="originServiceId">The one origin to ask, or null for every origin.</param>
  /// <param name="cancellationToken">Shutdown.</param>
  /// <returns>The cycle.</returns>
  /// <docs>operations/infrastructure/run-on-demand#running-integrity-checks-now</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/IntegrityAuditOnRequestTests.cs</tests>
  public Task RunOnRequestAsync(bool fullHistoryCompare, Guid? originServiceId, CancellationToken cancellationToken) =>
    _runAuditCoreAsync(forceFullCompare: fullHistoryCompare, forceRecheck: false, cancellationToken, new AuditOnRequest(originServiceId));

  /// <summary>The ask reason of an audit asked for on demand (#3290).</summary>
  internal const string ON_REQUEST_ASK_REASON = "on_request";

  // The metric tag that names the perspective a coverage measurement is about.
  private const string PERSPECTIVE_TAG = "perspective";

  /// <summary>#3290: an audit an operator asked for, limited to one origin or not.</summary>
  private sealed record AuditOnRequest(Guid? OriginServiceId);

  /// <inheritdoc />
  /// <remarks>#80-D: the scheduled idle-time entry point. The cycle claim still applies, so a
  /// just-swept service's next steady audit is naturally deduped too.</remarks>
  public async Task RunSweepOnceAsync(CancellationToken cancellationToken) {
    if (_options.FullHistoryCompare.Enabled) {
      // The audit cycle runs the re-check too, when it is on, so the two share one admission.
      await _runAuditCoreAsync(forceFullCompare: true, forceRecheck: true, cancellationToken).ConfigureAwait(false);
    } else if (_options.SealRecheck.Enabled) {
      await _runSealRecheckAloneAsync(cancellationToken).ConfigureAwait(false);
    }
  }

  /// <inheritdoc />
  public Task RunCheckOnceAsync(IntegrityCheck check, CancellationToken cancellationToken) =>
    check switch {
      IntegrityCheck.FullHistoryCompare when _options.FullHistoryCompare.Enabled =>
        _runAuditCoreAsync(forceFullCompare: true, forceRecheck: false, cancellationToken),
      IntegrityCheck.SealRecheck when _options.SealRecheck.Enabled => _runSealRecheckAloneAsync(cancellationToken),
      _ => Task.CompletedTask,
    };

  /// <summary>
  /// The sealed-history re-check outside an audit cycle: local, so it asks no origin and claims no cycle, but it runs
  /// on the maintainer and only when the idle gate admits it, like the rest of the integrity work.
  /// </summary>
  private async Task _runSealRecheckAloneAsync(CancellationToken cancellationToken) {
    // #2910: on the maintainer, the sweep runs on a heavy maintenance-lane slot, recycled after it.
    await using var scope = await MaintenanceLaneScope.CreateAsync(_scopeFactory, MaintenanceLaneSlot.Heavy, $"{nameof(IntegrityAuditWorker)}.SealRecheck", cancellationToken).ConfigureAwait(false);
    using var priorityScope = Whizbang.Core.Priority.PriorityContext.Enter(Whizbang.Core.Priority.WorkPriority.BACKGROUND);
    var services = scope.ServiceProvider;
    var coordinator = services.GetService<IWorkCoordinator>();
    if (coordinator is null || !MaintainerDuty.IsThisInstancesTurn(services)) {
      return;
    }
    await using var admission = await IntegrityAdmission.TryAdmitAsync(
      services, coordinator, nameof(IntegrityAuditWorker), _logger, cancellationToken).ConfigureAwait(false);
    if (!admission.Granted) {
      return;
    }
    await _recheckSealsAsync(services, coordinator, TimeSpan.FromMinutes(_options.AuditSettleWindowMinutes),
      cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// One sealed-history re-check with the configured limits (#2353): counted, timed and logged by its check. A drift
  /// refolded is also counted as healed (<c>epoch-refolded</c>); a report-only drift is not, because nothing moved.
  /// </summary>
  private async Task _recheckSealsAsync(
      IServiceProvider services, IWorkCoordinator coordinator, TimeSpan settle, CancellationToken cancellationToken) {
    var metrics = services.GetService<Observability.StreamIntegrityMetrics>();
    var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    var started = clock.GetTimestamp();
    using var span = Observability.IntegrityTracing.StartRecheck(Observability.StreamIntegrityMetrics.CHECK_SEAL_RECHECK);
    var result = await coordinator.RecheckDigestEpochsAsync(
      SealRecheckRequest.From(_options.SealRecheck, settle), cancellationToken).ConfigureAwait(false);
    var check = new KeyValuePair<string, object?>(Observability.StreamIntegrityMetrics.CHECK_TAG, Observability.StreamIntegrityMetrics.CHECK_SEAL_RECHECK);
    metrics?.CheckDuration.Record(clock.GetElapsedTime(started).TotalSeconds, check);
    metrics?.EpochsRechecked.Add(result.EpochsChecked, check);
    metrics?.RecordCheckRan(Observability.StreamIntegrityMetrics.CHECK_SEAL_RECHECK, clock.GetUtcNow());
    metrics?.CheckDriftFound.Add(result.EpochsDrifted, check);
    Observability.IntegrityTracing.SetCount(span, Observability.IntegrityTracing.ATTR_EPOCHS, result.EpochsChecked);
    Observability.IntegrityTracing.SetOutcome(span, result.EpochsDrifted > 0
      ? Observability.IntegrityTracing.OUTCOME_DRIFT : Observability.IntegrityTracing.OUTCOME_CLEAN);
    if (result.EpochsDrifted > 0 && _options.SealRecheck.OnDrift == SealDriftAction.Refold) {
      metrics?.DigestDriftHealed.Add(result.EpochsDrifted, new KeyValuePair<string, object?>("kind", "epoch-refolded"));
      LogEpochDrift(_logger, result.EpochsDrifted, result.EpochsChecked);
    } else if (result.EpochsDrifted > 0) {
      LogEpochDriftReported(_logger, result.EpochsDrifted, result.EpochsChecked);
    } else if (result.EpochsChecked > 0) {
      LogEpochsVerified(_logger, result.EpochsChecked);
    }
  }

  /// <summary>
  /// One page of the coverage walk (#2913): it reads every stream of the store, in queries of
  /// <see cref="StreamIntegrityOptions.MaxCoverageWalkStreamsPerQuery"/> streams each (#3087), so it is heavy work under the
  /// server-wide admission, and it takes its turn among the service's walks (#3349). It walks for at most
  /// <see cref="StreamIntegrityOptions.CoverageWalkBudgetPerAudit"/> (#3382), so a large store never keeps the slot this
  /// audit holds from the rest of the maintenance work. Null when it ended before it read anything; a walk that ended early
  /// later keeps its gaps, and the next audit goes on from where it stopped.
  /// </summary>
  private async Task<CoverageWalkResult?> _walkCoverageAsync(
      IServiceProvider services, IWorkCoordinator coordinator, TimeSpan settle, int maxGapReports, CancellationToken cancellationToken) {
    // The budget is the audit's alone: a bulk catch-up keeps no position to go on from, so it walks to the end of the store.
    var limits = CoverageWalkLimits.From(_options) with { Budget = _options.CoverageWalkBudgetPerAudit };
    await using var walk = new PerspectiveCoverageWalk(coordinator, limits, COVERAGE_AUDIT,
      services.GetService<IHeavyWorkAdmission>(), services.GetService<TimeProvider>());
    var from = _gapLedger.ResumeFrom;
    var found = await walk.RunAsync(settle, maxGapReports, _gapLedger.ResumeAfter, from, cancellationToken).ConfigureAwait(false);
    if (found.Queries > 0) {
      return found;
    }
    // A walk that ended before it read anything found nothing to report and has nowhere new to go on from.
    if (found.Deferred) {
      LogCoverageAuditDeferred(_logger);
    } else {
      LogCoverageWalkGotNoTurn(_logger, _options.CoverageWalkBudgetPerAudit);
    }
    return null;
  }

  /// <summary>
  /// The local half of a cycle: one page of coverage gaps, resumed after the previous cycle's page (#2719), each reported,
  /// and at <see cref="IntegrityRepairMode.AutoRepairCapped"/> a capped rebuild per gap the rebuilder can repair.
  /// </summary>
  /// <remarks>
  /// A gap on a stream the rebuilder refuses as state-based (#2720), judged by the rule the rebuilder itself applies
  /// (<see cref="Perspectives.PerspectiveRebuildRefusals"/>), and a gap an earlier rebuild left unchanged (#2719, backed
  /// off by <see cref="PerspectiveGapRepairLedger"/>) spend no budget: each is counted and summarized per perspective for an
  /// operator, and the budget goes to the next gap.
  /// <para>
  /// #3294: a perspective whose repairable gaps in the walk's current lap pass
  /// <see cref="StreamIntegrityOptions.CoverageCatchUpThreshold"/> is caught up in bulk instead: one catch-up queued through
  /// the rebuild handling (<see cref="Perspectives.RebuildMode.CoverageCatchUp"/>), and its gaps spend no budget while it
  /// runs. Each page logs one line per perspective with a sample of its streams, and the lap's total is the health fact.
  /// </para>
  /// </remarks>
  private async Task _auditCoverageAsync(CoverageAudit audit, IDispatcher dispatcher, CancellationToken cancellationToken) {
    var (services, coordinator, metrics, settle, maxGapReports, _) = audit;
    // Both the query and the report loop are bounded by MaxCoverageGapReportsPerAudit: a
    // systematically-uncovered perspective can surface thousands of gaps in one cycle, and an
    // unbounded report loop flooded a live consumer's dispatcher at startup (crashloop). The
    // next cycle resumes after this page, so the gaps past the cap are reached too.
    var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    var startedAt = clock.GetUtcNow();
    // #3496: a store that keeps what the audit verified gives it the open list to report from; any other is walked whole.
    var kept = coordinator.CoverageVerification;
    var walk = kept is null
      ? _walkCoverageAsync(services, coordinator, settle, maxGapReports, cancellationToken)
      : _verifyCoverageAsync(kept, audit, cancellationToken);
    if (await walk.ConfigureAwait(false) is not { } walked) {
      return;
    }
    if (kept is null) {
      _gapLedger.Walked(startedAt, walked.Queries);
      metrics?.CoverageWalkQueries.Add(walked.Queries);
    }
    var gaps = walked.Gaps;
    if (gaps.Count >= maxGapReports) {
      LogCoverageGapsCapped(_logger, maxGapReports);
    }
    // #2344: the repair runs in this service, through the same rebuild handling the rebuild command's receptor runs
    // (routing to the streams' owners and the background queue included), and puts nothing on the transport. The gap is
    // in this service's own perspective; a command sent through the dispatcher is a system command, broadcast to every
    // service, and each one hosting a perspective of that name would rebuild a stream it never found missing. An
    // operator's command stays broadcast: it names a perspective without knowing which service hosts it.
    var rebuilds = services.GetService<Perspectives.IPerspectiveRebuildRequestHandler>();
    var autoRepair = _options.RepairMode == IntegrityRepairMode.AutoRepairCapped;
    if (autoRepair && rebuilds is null && gaps.Count > 0) {
      LogNoRebuildHandling(_logger, gaps.Count);
    }
    var repairing = autoRepair && rebuilds is not null;
    await _settleCatchUpsAsync(services, cancellationToken).ConfigureAwait(false);
    var refused = repairing ? await _stateBasedGapsAsync(services, gaps, cancellationToken).ConfigureAwait(false) : _noRefusals;
    var plan = _gapLedger.Plan(gaps, maxGapReports, repairing ? _options.MaxAutoRebuildsPerAudit : 0,
      gap => refused.Contains((gap.PerspectiveName, gap.StreamId)), repairing ? _options.CoverageCatchUpThreshold : 0, walked.StoppedAt);
    foreach (var due in plan.CatchUpsDue) {
      await _queueCatchUpAsync(rebuilds!, metrics, due, cancellationToken).ConfigureAwait(false);
    }
    await _reportGapsAsync(audit, dispatcher, rebuilds, gaps, plan.Decisions, cancellationToken).ConfigureAwait(false);
    _reportWithheld(metrics, gaps, plan.Decisions);
    _logCoveragePage(plan.Lap, gaps, plan.Decisions);
    if (kept is not null) {
      return;   // its state is reported with the verification, and its laps are the full passes
    }
    _reportLap(metrics, plan.Lap, clock.GetUtcNow() - plan.Lap.StartedAt, walked);
    if (plan.Lap.Record) {
      await _recordCoverageFactsAsync(services, coordinator, plan.Lap.Streams, atLeast: !plan.Lap.Completed, overdueHours: null, cancellationToken)
        .ConfigureAwait(false);
    }
  }

  /// <summary>What one audit's coverage half runs with.</summary>
  private sealed record CoverageAudit(
    IServiceProvider Services, IWorkCoordinator Coordinator, Observability.StreamIntegrityMetrics? Metrics, TimeSpan Settle,
    int MaxGapReports, bool FullPassNow);

  /// <summary>Counts and publishes each gap of the page, and asks for the rebuild of those the plan gave one.</summary>
  private static async Task _reportGapsAsync(
      CoverageAudit audit, IDispatcher dispatcher, Perspectives.IPerspectiveRebuildRequestHandler? rebuilds,
      IReadOnlyList<PerspectiveCoverageGap> gaps, IReadOnlyList<CoverageGapDecision> decisions, CancellationToken cancellationToken) {
    var metrics = audit.Metrics;
    for (var i = 0; i < gaps.Count; i++) {
      var gap = gaps[i];
      var autoRebuild = decisions[i] == CoverageGapDecision.Rebuild;
      metrics?.CoverageGapsDetected.Add(1, new KeyValuePair<string, object?>(PERSPECTIVE_TAG, gap.PerspectiveName));
      if (autoRebuild) {
        metrics?.RebuildsRequested.Add(1, new KeyValuePair<string, object?>(PERSPECTIVE_TAG, gap.PerspectiveName));
        await rebuilds!.HandleAsync(new RebuildPerspectiveCommand(
          PerspectiveNames: [gap.PerspectiveName],
          IncludeStreamIds: [gap.StreamId],
          // #2724: recorded in the operations ledger as the audit's own repair
          RequestedBy: Operations.OperationRequesters.INTEGRITY_AUDIT), cancellationToken).ConfigureAwait(false);
      }
      await dispatcher.PublishAsync(new PerspectiveCoverageGapDetected {
        ReportStreamId = TrackedGuid.New().Value,
        PerspectiveName = gap.PerspectiveName,
        GapStreamId = gap.StreamId,
        EventCount = gap.EventCount,
        // a gap left to its perspective's bulk catch-up has a rebuild requested too, the catch-up's (#3294)
        AutoRebuildRequested = autoRebuild || decisions[i] == CoverageGapDecision.CatchingUp,
      }).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// #2719, #2720: the page's gaps reported for an operator instead of rebuilt, counted and logged once per perspective and
  /// reason.
  /// </summary>
  private void _reportWithheld(
      Observability.StreamIntegrityMetrics? metrics, IReadOnlyList<PerspectiveCoverageGap> gaps,
      IReadOnlyList<CoverageGapDecision> decisions) {
    var withheld = gaps.Select((gap, i) => (gap.PerspectiveName, Decision: decisions[i]))
      .Where(g => g.Decision is CoverageGapDecision.StateBased or CoverageGapDecision.UnchangedAfterRebuild)
      .GroupBy(g => g);
    foreach (var group in withheld) {
      var (perspective, decision) = group.Key;
      var count = group.Count();
      metrics?.CoverageGapsNeedingOperator.Add(count,
        new KeyValuePair<string, object?>(PERSPECTIVE_TAG, perspective),
        new KeyValuePair<string, object?>(Observability.StreamIntegrityMetrics.COVERAGE_GAP_REASON_TAG, _withheldTag(decision)));
      LogCoverageGapsNeedOperator(_logger, count, perspective, _withheldReason(decision));
    }
  }

  /// <summary>
  /// #3382: how far the walk's lap is, once an audit: a lap of a large store takes several, so one under way says how long
  /// it has gone on and why this audit's walk stopped, and one that ended says how long it took and what it found.
  /// </summary>
  private void _reportLap(
      Observability.StreamIntegrityMetrics? metrics, CoverageLap lap, TimeSpan elapsed, CoverageWalkResult walked) {
    if (!lap.Completed) {
      var reason = _whyTheWalkStopped(walked);
      LogCoverageLapGoesOn(_logger, reason, lap.Audits, lap.Queries, elapsed, lap.Streams);
      return;
    }
    metrics?.CoverageLapsCompleted.Add(1);
    metrics?.CoverageLapDuration.Record(elapsed.TotalSeconds);
    var byPerspective = lap.GapsByPerspective.Count == 0
      ? "none"
      : string.Join(", ", lap.GapsByPerspective.Select(p =>
          string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{p.Key}={p.Value}")));
    LogCoverageLapCompleted(_logger, lap.Audits, lap.Queries, elapsed, lap.Streams, byPerspective);
  }

  private string _whyTheWalkStopped(CoverageWalkResult walked) {
    if (walked.BudgetSpent) {
      return string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"its budget of {_options.CoverageWalkBudgetPerAudit:c} was spent");
    }
    return walked.Deferred ? "the database server is too busy for heavy work" : "the audit's report cap was filled";
  }

  /// <summary>
  /// #3294: one line per perspective on the page, with a sample of its streams, never one per gap.
  /// </summary>
  private void _logCoveragePage(
      CoverageLap lap, IReadOnlyList<PerspectiveCoverageGap> gaps, IReadOnlyList<CoverageGapDecision> decisions) {
    var pages = new SortedDictionary<string, CoveragePageSummary>(StringComparer.Ordinal);
    for (var i = 0; i < gaps.Count; i++) {
      if (!pages.TryGetValue(gaps[i].PerspectiveName, out var summary)) {
        summary = new CoveragePageSummary();
        pages[gaps[i].PerspectiveName] = summary;
      }
      summary.Add(gaps[i].StreamId, decisions[i]);
    }
    var lapGaps = lap.GapsByPerspective.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
    foreach (var (perspective, summary) in pages) {
      LogCoverageGapsOnPage(_logger, summary.Gaps, perspective, summary.Rebuilt, summary.CatchingUp, summary.Withheld,
        lapGaps[perspective], string.Join(", ", summary.Sample));
    }
  }

  /// <summary>The most stream ids one page's per-perspective coverage line names (#3294).</summary>
  internal const int COVERAGE_LOG_SAMPLE = 5;

  /// <summary>One perspective's gaps on one page of the walk, for its one log line (#3294).</summary>
  private sealed class CoveragePageSummary {
    public int Gaps { get; private set; }
    public int Rebuilt { get; private set; }
    public int CatchingUp { get; private set; }
    public int Withheld { get; private set; }
    public List<Guid> Sample { get; } = [];

    public void Add(Guid stream, CoverageGapDecision decision) {
      Gaps++;
      if (Sample.Count < COVERAGE_LOG_SAMPLE) {
        Sample.Add(stream);
      }
      switch (decision) {
        case CoverageGapDecision.Rebuild:
          Rebuilt++;
          break;
        case CoverageGapDecision.CatchingUp:
          CatchingUp++;
          break;
        case CoverageGapDecision.StateBased or CoverageGapDecision.UnchangedAfterRebuild:
          Withheld++;
          break;
        default:
          break;
      }
    }
  }

  /// <summary>
  /// #3294: queues one bulk catch-up of a perspective past the threshold, through the same rebuild handling a per-stream
  /// repair uses, which hands it to the rebuild queue; the audit remembers it until it finishes.
  /// </summary>
  private async Task _queueCatchUpAsync(
      Perspectives.IPerspectiveRebuildRequestHandler rebuilds, Observability.StreamIntegrityMetrics? metrics,
      CoverageCatchUpDue due, CancellationToken cancellationToken) {
    Guid requestId = TrackedGuid.New();
    await rebuilds.HandleAsync(new RebuildPerspectiveCommand(
      PerspectiveNames: [due.PerspectiveName],
      Mode: Perspectives.RebuildMode.CoverageCatchUp,
      RequestId: requestId,
      RequestedBy: Operations.OperationRequesters.INTEGRITY_AUDIT), cancellationToken).ConfigureAwait(false);
    _gapLedger.CatchUpQueued(due.PerspectiveName, requestId);
    metrics?.CoverageCatchUpsRequested.Add(1, new KeyValuePair<string, object?>(PERSPECTIVE_TAG, due.PerspectiveName));
    LogCoverageCatchUpQueued(_logger, due.PerspectiveName, due.LapGaps, _options.CoverageCatchUpThreshold,
      Math.Max(1, _options.CoverageCatchUpBatchStreams), Operations.OperationIds.ForRebuild(requestId, due.PerspectiveName));
  }

  /// <summary>
  /// #3294: forgets each queued catch-up the operations ledger no longer shows queued or running, so its perspective may
  /// have another once its wait is over. A catch-up the ledger does not hold (a host without one ran it in place, or it
  /// was reaped) is finished too.
  /// </summary>
  private async Task _settleCatchUpsAsync(IServiceProvider services, CancellationToken cancellationToken) {
    var inFlight = _gapLedger.CatchUpsInFlight();
    if (inFlight.Count == 0) {
      return;
    }
    var ledger = services.GetService<Operations.IOperationLedger>();
    foreach (var (perspective, requestId) in inFlight) {
      var operation = ledger is null
        ? null
        : await ledger.ReadOperationAsync(Operations.OperationIds.ForRebuild(requestId, perspective), cancellationToken).ConfigureAwait(false);
      if (operation is { State: Operations.OperationState.Requested or Operations.OperationState.Running }) {
        continue;
      }
      _gapLedger.CatchUpFinished(perspective);
      var state = operation is null ? "not recorded" : operation.State.ToString();
      LogCoverageCatchUpFinished(_logger, perspective, state);
    }
  }

  /// <summary>
  /// #3164, #3294, #3496: records the streams with a coverage gap as the service's
  /// <see cref="IntegrityHealthFacts.COVERAGE_GAP_STREAMS"/> fact, for the health report: what the audit found, never a walk
  /// of its own. While the store has not been read whole the count is a floor, and
  /// <see cref="IntegrityHealthFacts.COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS"/> says so beside a count above zero. A
  /// store that keeps what it verified also records by how many hours its full pass is over its period. A failed write is
  /// logged and costs the report one audit's count; the audit goes on.
  /// </summary>
  private async Task _recordCoverageFactsAsync(
      IServiceProvider services, IWorkCoordinator coordinator, long streams, bool atLeast, long? overdueHours, CancellationToken cancellationToken) {
    var at = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
    try {
      await coordinator.IntegrityRecordHealthFactAsync(Guid.Empty, IntegrityHealthFacts.COVERAGE_GAP_STREAMS, streams, at,
        cancellationToken).ConfigureAwait(false);
      await coordinator.IntegrityRecordHealthFactAsync(Guid.Empty, IntegrityHealthFacts.COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS,
        atLeast && streams > 0 ? 1 : 0, at, cancellationToken).ConfigureAwait(false);
      if (overdueHours is { } hours) {
        await coordinator.IntegrityRecordHealthFactAsync(Guid.Empty, IntegrityHealthFacts.COVERAGE_FULL_PASS_OVERDUE_HOURS, hours, at,
          cancellationToken).ConfigureAwait(false);
      }
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogCoverageGapFactNotRecorded(_logger, streams, ex);
    }
  }

  [LoggerMessage(EventId = 102, Level = LogLevel.Warning,
    Message = "Integrity audit found {Streams} coverage-gap stream(s) but could not record the count for the integrity health " +
              "report; the report states the previous audit's count until the next audit records one (#3164)")]
  private static partial void LogCoverageGapFactNotRecorded(ILogger logger, long streams, Exception ex);

  private static readonly IReadOnlySet<(string Perspective, Guid Stream)> _noRefusals = new HashSet<(string, Guid)>();

  /// <summary>The page's (perspective, stream) pairs the rebuilder would refuse as state-based (#2720), asked once per
  /// perspective through the rule the rebuilder applies.</summary>
  private static async Task<IReadOnlySet<(string Perspective, Guid Stream)>> _stateBasedGapsAsync(
      IServiceProvider services, IReadOnlyList<PerspectiveCoverageGap> gaps, CancellationToken cancellationToken) {
    var registry = services.GetService<Perspectives.IPerspectiveRunnerRegistry>();
    var refused = new HashSet<(string, Guid)>();
    foreach (var perspective in gaps.GroupBy(g => g.PerspectiveName, StringComparer.Ordinal)) {
      var stateBased = await Perspectives.PerspectiveRebuildRefusals.StateBasedAmongAsync(
        services, registry, perspective.Key, [.. perspective.Select(g => g.StreamId)], cancellationToken).ConfigureAwait(false);
      foreach (var stream in stateBased) {
        refused.Add((perspective.Key, stream));
      }
    }
    return refused;
  }

  private static string _withheldTag(CoverageGapDecision decision) =>
    decision == CoverageGapDecision.StateBased
      ? Observability.StreamIntegrityMetrics.COVERAGE_GAP_STATE_BASED
      : Observability.StreamIntegrityMetrics.COVERAGE_GAP_UNCHANGED_AFTER_REBUILD;

  private static string _withheldReason(CoverageGapDecision decision) =>
    decision == CoverageGapDecision.StateBased
      ? "the stream is state-based (ephemeral or compacted), and a rebuild refuses it"
      : "an earlier auto-rebuild left the gap unchanged, so the audit is backing off";

  /// <summary>
  /// One audit cycle. Returns <see langword="true"/> when the cross-service half had origins it
  /// could reach but asked <em>none</em> of them — a cycle that audited nothing and should be
  /// retried on the startup window rather than the full interval. A deployment with no
  /// cross-service infrastructure at all returns <see langword="false"/>: that is a configuration,
  /// not a cold start, and retrying sooner would never help.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "One audit cycle runs the local half (verification, epoch drift, gap reports, optional rebuild) and the cross-service half (ask each reachable origin), and its return value distinguishes a cycle that asked nobody from a deployment with nobody to ask. Both halves feed that one answer.")]
  private async Task<bool> _runAuditCoreAsync(bool forceFullCompare, bool forceRecheck, CancellationToken cancellationToken,
      AuditOnRequest? onRequest = null) {
    // #2910: on the maintainer, the sweep runs on a heavy maintenance-lane slot, recycled after it.
    await using var scope = await MaintenanceLaneScope.CreateAsync(_scopeFactory, MaintenanceLaneSlot.Heavy, $"{nameof(IntegrityAuditWorker)}.Audit", cancellationToken).ConfigureAwait(false);
    using var priorityScope = Whizbang.Core.Priority.PriorityContext.Enter(Whizbang.Core.Priority.WorkPriority.BACKGROUND);   // system work nobody waits on: everything dispatched here inherits background
    var services = scope.ServiceProvider;
    var coordinator = services.GetService<IWorkCoordinator>();
    var dispatcher = services.GetService<IDispatcher>();
    if (coordinator is null || dispatcher is null) {
      return false;
    }
    // #2001: fleet-wide integrity work runs on the maintainer, and only when the idle gate admits it. A cycle that did
    // not run audited nothing, so it reports so and is retried on the startup window, not a full interval later.
    if (!MaintainerDuty.IsThisInstancesTurn(services)) {
      return true;
    }
    await using var admission = await IntegrityAdmission.TryAdmitAsync(
      services, coordinator, nameof(IntegrityAuditWorker), _logger, cancellationToken).ConfigureAwait(false);
    if (!admission.Granted) {
      return true;
    }
    var settle = TimeSpan.FromMinutes(_options.AuditSettleWindowMinutes);
    var metrics = services.GetService<Observability.StreamIntegrityMetrics>();

    // ── one audit per SERVICE per cycle ──────────────────────────────────
    // The same first-instance-wins discipline schema init (advisory lock) and the deep prune
    // (settings CAS) already apply: replicas race a shared watermark, one wins the cycle, the
    // rest skip. Without this every replica runs its own full-store digest recompute — identical
    // results, multiplied load. Half the interval: replicas starting together dedupe, and the
    // next legitimate cycle is never blocked by its own previous claim.
    var claimWindow = TimeSpan.FromMinutes(Math.Max(1, _options.AuditIntervalMinutes) / 2.0);
    // #3290: an audit an operator asked for runs on the one instance that claimed the request, so it takes no cycle claim:
    // the claim would refuse it whenever the scheduled cycle ran in the last half interval, which is when a fix is checked.
    if (onRequest is null && !await coordinator.TryClaimIntegrityAuditCycleAsync(claimWindow, cancellationToken).ConfigureAwait(false)) {
      LogAuditCycleAlreadyClaimed(_logger, claimWindow.TotalMinutes);
      return false;
    }
    // #2365: the cycle's span; every manifest ask below carries its trace link, so the answers and any repair they lead
    // to join this trace.
    using var cycleSpan = Observability.IntegrityTracing.StartAuditCycle();

    // ── the opt-in checks (#2353) ────────────────────────────────────────
    // Steady-state cycles run on the incrementally maintained digest table and ask windowed from each seal; neither
    // grows with history. Two checks do, so each is off by default and has its own section and schedule:
    //   - the full-history compare heals this service's own digest table against a full recompute (non-zero drift is
    //     an unaccounted write path) and asks each origin for its full history, so buckets whose steady traffic
    //     settle-skips them get their coverage too;
    //   - the sealed-history re-check recomputes sealed epochs, which answers trust without re-verifying.
    // Each runs when its schedule fires (forced), or on every Nth cycle when its schedule is not registered on the
    // temporal engine (hosts without the engine). Otherwise the heaviest work would run on both cadences.
    var schedule = services.GetService<IntegritySweepScheduleState>();
    // #3290: an audit asked for on demand is not one of the counted cycles, so it neither runs nor moves the every-Nth checks.
    var counterDue = onRequest is null && _options.FullSweepEveryNthAudit > 0
      && Interlocked.Increment(ref _cycleCount) % _options.FullSweepEveryNthAudit == 0;
    var sweep = _options.FullHistoryCompare.Enabled && (forceFullCompare || (counterDue && schedule?.CronActive != true));
    var recheck = _options.SealRecheck.Enabled && (forceRecheck || (counterDue && schedule?.SealRecheckCronActive != true));
    if (sweep) {
      var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
      var started = clock.GetTimestamp();
      // #2361: one slice of streams after the stored cursor, within the lookback; the next run resumes after it.
      var verification = await coordinator.VerifyDigestTableSliceAsync(
        FullHistoryCompareRequest.From(_options.FullHistoryCompare, settle), cancellationToken).ConfigureAwait(false);
      var check = new KeyValuePair<string, object?>(Observability.StreamIntegrityMetrics.CHECK_TAG, Observability.StreamIntegrityMetrics.CHECK_FULL_HISTORY_COMPARE);
      metrics?.CheckDuration.Record(clock.GetElapsedTime(started).TotalSeconds, check);
      metrics?.CheckDriftFound.Add(verification.TotalDrift, check);
      metrics?.DigestBucketsVerified.Add(verification.BucketsChecked);
      metrics?.CompareStreamsCovered.Add(verification.StreamsChecked);
      metrics?.CompareSlices.Add(1);
      metrics?.RecordCheckRan(Observability.StreamIntegrityMetrics.CHECK_FULL_HISTORY_COMPARE, clock.GetUtcNow());
      if (verification.PassCompleted) {
        metrics?.ComparePassesCompleted.Add(1);
        metrics?.ComparePassRuns.Record(verification.PassRuns);
      }
      if (verification.TotalDrift > 0) {
        metrics?.DigestDriftHealed.Add(verification.DriftUpdated, new KeyValuePair<string, object?>("kind", "updated"));
        metrics?.DigestDriftHealed.Add(verification.DriftRemoved, new KeyValuePair<string, object?>("kind", "removed"));
        metrics?.DigestDriftHealed.Add(verification.DriftAdded, new KeyValuePair<string, object?>("kind", "added"));
        LogDigestDrift(_logger, verification.TotalDrift, verification.DriftUpdated,
          verification.DriftRemoved, verification.DriftAdded, verification.BucketsChecked);
      } else {
        LogDigestVerified(_logger, verification.BucketsChecked);
      }
    }
    if (recheck) {
      await _recheckSealsAsync(services, coordinator, settle, cancellationToken).ConfigureAwait(false);
    }

    try {
      return await _compareWithOriginsAsync(services, coordinator, metrics, cycleSpan, sweep, onRequest, cancellationToken)
        .ConfigureAwait(false);
    } finally {
      // ── L: local perspective coverage ──────────────────────────────────
      // Last (#3382): the comparison only sends its asks and needs nothing the walk finds, while the walk may take its whole
      // budget, or fail on a slow store, and neither may hold the seals back. In a finally, so an origin that cannot be
      // asked does not cost this service its own coverage audit either.
      // Both the query and the report loop are bounded by MaxCoverageGapReportsPerAudit: a
      // systematically-uncovered perspective can surface thousands of gaps in one cycle, and an
      // unbounded report loop flooded a live consumer's dispatcher at startup (crashloop). The
      // remainder re-audits next cycle as repairs shrink it.
      var maxGapReports = Math.Max(1, _options.MaxCoverageGapReportsPerAudit);
      // #3496: an audit asked for now reads the whole store now; one asked for a single origin is about that origin.
      await _auditCoverageAsync(
        new CoverageAudit(services, coordinator, metrics, settle, maxGapReports, FullPassNow: onRequest is { OriginServiceId: null }),
        dispatcher, cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// The cross-service half of a cycle: forgets the repair-ledger rows nobody can answer, and asks each origin this service
  /// knows for its manifest. Returns what <see cref="_runAuditCoreAsync"/> does.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "One pass over the origins, each asked, skipped or withheld for its own reason, and one answer for the cycle: whether anybody was asked.")]
  private async Task<bool> _compareWithOriginsAsync(
      IServiceProvider services, IWorkCoordinator coordinator, Observability.StreamIntegrityMetrics? metrics,
      System.Diagnostics.Activity? cycleSpan, bool sweep, AuditOnRequest? onRequest, CancellationToken cancellationToken) {
    // ── the integrity surface: what this service consumes (#2058) ────────
    // The events something here consumes, plus the namespaces it absorbs (stored though nothing consumes them): the
    // receive boundary's keep decision. A type outside it is never stored here, so every bucket of it reads as a deficit
    // whose redelivery the receive boundary discards; it is neither audited nor kept on the repair ledger.
    var consumed = ConsumedMessageTypes.EventTypeNames(services);
    var absorbed = ConsumedMessageTypes.AbsorbedNamespaces(services);
    var forgotten = await coordinator.IntegrityForgetUnconsumedEventTypesAsync(consumed, absorbed, cancellationToken)
      .ConfigureAwait(false);
    if (forgotten > 0) {
      LogForgotUnconsumedLedgerRows(_logger, forgotten);
    }
    // A row recorded under an origin that does not own its type (written before #2032, when a service still reported
    // events it had only received as its own) is never compared again: that origin's answers leave the type out (#2008)
    // and the owner's land under the owner's id. It can neither heal nor clear, so it is forgotten by the same rule the
    // comparison uses to ignore such an origin.
    var ownership = new IntegrityDomainOwnership(
      await coordinator.GetIntegrityDomainClaimsAsync(cancellationToken).ConfigureAwait(false));
    var ownDomains = services.GetService<IOptions<Whizbang.Core.Routing.RoutingOptions>>()?.Value.OwnedDomains
      ?? (IReadOnlyCollection<string>)[];
    // #2185: in the same sweep, a row for a type no service owns goes once the origin that reported it has been silent
    // past the threshold: no owner can repair it, and its origin no longer answers. #2703: silent about that type, judged by
    // the pair's own reports, so an origin that keeps checkpointing the types it owns cannot hold the row forever.
    var silenceDays = _options.UnownedTypeOriginSilenceDays;
    var silentBefore = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().AddDays(-silenceDays);
    var forgottenNonOwner = await coordinator.IntegrityForgetNonOwnerLedgerRowsAsync(
      (origin, eventType, lastReportedAt) => ownership.IsNotAuthoritative(eventType, origin, ownDomains)
        || (lastReportedAt < silentBefore && ownership.HasNoOwner(eventType, ownDomains)),
      cancellationToken).ConfigureAwait(false);
    if (forgottenNonOwner > 0) {
      LogForgotNonOwnerLedgerRows(_logger, forgottenNonOwner, silenceDays);
    }
    if (consumed.Count == 0 && absorbed.Count == 0) {
      LogNothingConsumed(_logger);
      return false;   // nothing to audit across services: a configuration, not a cold fleet.
    }

    // ── A: cross-service manifest requests ───────────────────────────────
    var tracker = services.GetService<IntegrityGapTracker>();
    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    var requester = instanceProvider?.ServiceName;
    var topic = RepairTopicResolver.Resolve(_options.RepairTopic, services);
    if (tracker is null || transport is null || serializer is null
        || string.IsNullOrEmpty(requester) || string.IsNullOrEmpty(topic)) {
      return false;   // no cross-service infrastructure: the local half runs all the same.
    }
    // #3215: every ask is measured against the transport's limit before it is sent.
    var wire = IntegrityWire.From(services, transport, serializer, _options);

    // The assembly-qualified WIRE form ("Type, Assembly") — the origin matches these against its
    // event_type/digest columns, which store that form; a CLR-FullName-only list silently
    // matches nothing and every origin answers with silence. Never null: null asks for every type.
    var eventNamespaces = absorbed.Count > 0 ? absorbed : null;
    var requested = 0;
    var skipped = 0;
    var pairGuard = IntegrityPairGuard.Resolve(services);
    var auditClock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    var maxSkip = TimeSpan.FromMinutes(Math.Max(0, _options.MaxAskSkipMinutes));
    // #2104: a restarted process asks the origins the store kept, not only those whose checkpoint arrived since.
    await tracker.EnsureHydratedAsync(coordinator, cancellationToken).ConfigureAwait(false);
    foreach (var (originId, originName, originRequestTopic) in tracker.GetOrigins()) {
      if (string.IsNullOrEmpty(originRequestTopic)) {
        // Directed or not at all: without the origin-carried address the only other topic on
        // hand is this consumer's own, and publishing there fans the request out to every
        // service on the shared topic. The origin's next checkpoint teaches the address.
        LogManifestRequestSkippedNoTopic(_logger, originName, originId);
        continue;
      }
      // #3290: an audit asked for one origin asks only that origin.
      if (onRequest?.OriginServiceId is { } onlyOrigin && originId != onlyOrigin) {
        continue;
      }
      // #2349: the window above the seal changes only when the origin emits (its checkpoint position moves), this service
      // receives (the highest position held moves), history is rewritten (the generation or the seal moves) or a verified
      // window advances the seal. While none of those moved since the last full match, the ask would fold the same window
      // on both sides and match again, so it is skipped; the store still says ask once the last ask is MaxAskSkipMinutes
      // old, so what no remembered value tracks (an origin event that settles after the match) is still found. The
      // full-history compare re-verifies below the seal, which an unchanged open window says nothing about.
      var reason = sweep ? "sweep" : "every_cycle";
      // #3044: the streams of this origin whose start this service cannot settle alone, due an ask, ride on it, stamped
      // with its id so its answer is read against them. An origin due them is asked even when nothing else moved.
      Guid requestId = TrackedGuid.New();
      var askLink = Observability.IntegrityTracing.LinkFrom(cycleSpan, requestId);
      // #3215: only as many questions as fit beside the types, measured with the real serializer on the ask with the
      // widest values its numbers can take; the rest stay unclaimed and are asked first by the next audit.
      var probe = _ask(requester, topic, consumed, eventNamespaces, sweep, long.MaxValue, long.MaxValue, long.MaxValue,
        pairGuard.StampFor(originName, IntegrityPairSide.Consumer, consumed), askLink);
      var questionsThatFit = wire.MostThatFit(RequestIntegrityManifest.MAX_STREAM_START_QUESTIONS,
        count => probe with { StreamStartQuestions = [.. Enumerable.Repeat(Guid.Empty, count)] }, originName);
      var startQuestions = await coordinator.IntegrityClaimStreamStartQuestionsAsync(originId, requestId,
        auditClock.GetUtcNow(), STREAM_START_REASK_AFTER, questionsThatFit, cancellationToken)
        .ConfigureAwait(false);
      if (!sweep && startQuestions.Count > 0) {
        reason = STREAM_STARTS_ASK_REASON;
      } else if (!sweep && onRequest is not null) {
        // #3290: an audit asked for now asks now; skipping an unchanged window would leave a local fix unconfirmed.
        reason = ON_REQUEST_ASK_REASON;
      } else if (!sweep && maxSkip > TimeSpan.Zero) {
        var decision = await coordinator.IntegrityDecideOriginAskAsync(originId, auditClock.GetUtcNow(), maxSkip, cancellationToken)
          .ConfigureAwait(false);
        if (decision == IntegrityAskDecision.Skip) {
          metrics?.ManifestAsksSkipped.Add(1, new KeyValuePair<string, object?>("origin", originName));
          LogManifestAskSkipped(_logger, originName, originId, _options.MaxAskSkipMinutes);
          skipped++;
          continue;
        }
        reason = _askReason(decision);
      }
      // #80-B/C: steady-state cycles ask WINDOWED from the stored seal — verified history is
      // never re-shipped or re-verified. The sweep re-verifies below the seal: it is trust-but-verify for exactly the
      // state the seals assume is fine. #2361: it reaches back to the oldest epoch sealed within its lookback, not to the
      // start of history, and never above the seal, so a clean answer still advances it. An origin that predates the
      // protocol ignores the extra fields and answers unwindowed; the comparator then compares legacy and the seal
      // simply stays put.
      var seal = await coordinator.GetIntegritySealAsync(originId, cancellationToken).ConfigureAwait(false);
      var since = sweep
        ? await coordinator.GetFullHistoryCompareStartAsync(
            originId, _options.FullHistoryCompare.Lookback, _options.Sealing.EpochWidth, seal, cancellationToken).ConfigureAwait(false)
        : seal;
      // #2262: the generation recorded beside the seal, so the origin answers how far its history was rewritten since and
      // a new generation lowers the seal only that far. A sweep's answer passes the same guard, so it names it too.
      var knownGeneration = await coordinator.GetIntegritySealGenerationAsync(originId, cancellationToken).ConfigureAwait(false);
      // Publish the DIRECTED request to the ORIGIN-carried address (a topic the origin actually
      // consumes) — never to the requester's own topics (observed live: requests published
      // there were never received by any origin, only fanned out as noise).
      var ask = _ask(requester, topic, consumed, eventNamespaces, sweep, since, seal, knownGeneration, probe.RuleFingerprint!, askLink) with {
        // #3044: the open stream starts the origin is asked about; null asks nothing.
        StreamStartQuestions = startQuestions.Count > 0 ? startQuestions : null,
      };
      var sent = await wire.PublishAsync(ask, new IntegrityWireAddress(originName, originRequestTopic, null), cancellationToken)
        .ConfigureAwait(false);
      if (sent.Parts == 0) {
        // #3215: it could not be made to fit; the wire logged it and the health fact counts it. The origin was reached as
        // far as this service can reach it, so the cycle is not retried on the startup window for it.
        skipped++;
        continue;
      }
      metrics?.ManifestsRequested.Add(1,
        new KeyValuePair<string, object?>("origin", originName),
        new KeyValuePair<string, object?>("sweep", sweep),
        new KeyValuePair<string, object?>(Observability.StreamIntegrityMetrics.ASK_REASON_TAG, reason));
      LogManifestRequested(_logger, originName, originId);
      requested++;
    }

    // Nobody to ask. On a cold fleet start the origin set is still empty — it fills only from
    // inbound checkpoints — so this cycle audited nothing across services. Saying so lets the
    // caller retry on the startup window instead of sleeping out the full interval. An origin skipped as unchanged
    // (#2349) was reached: its last full match still stands.
    if (requested == 0 && skipped == 0) {
      LogNoOriginsToAsk(_logger);
      return true;
    }
    return false;
  }

  /// <summary>One audit ask of an origin's type-level window from <paramref name="since"/> (#80-B, #2816, #2262, #2362, #2365).</summary>
  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "One ask: who asks and where it is answered, what it asks about, the window and seal, the rules and the trace link.")]
  private static RequestIntegrityManifest _ask(string requester, string topic, IReadOnlyList<string> consumed,
      IReadOnlyList<string>? eventNamespaces, bool sweep, long since, long seal, long? knownGeneration, RuleFingerprint rules,
      Observability.IntegrityTraceLink link) => new() {
        RequesterService = requester,
        Topic = topic,
        EventTypes = consumed,
        EventNamespaces = eventNamespaces,
        Level = ManifestLevel.Types,
        UseRecompute = sweep,
        Windowed = true,
        // #2927: an answer aligned to the origin's epoch grid is read as asked; over cut history only it can match.
        AlignsToEpochs = true,
        SinceSequence = since,
        // #2816: the seal this service holds, which the origin records; a sweep's window starts below it.
        ConsumerSealedThrough = seal,
        // #2813: the walk counts the positions its windows cover from here, against the audit's budget.
        AuditPositionsWalked = 0,
        KnownOriginGeneration = knownGeneration,
        // #2362: this service's rules for the types it asks about; the origin halts the pair when its own differ.
        RuleFingerprint = rules,
        // #2365: the ask's id and the cycle's trace link, echoed by the origin's answer.
        RequestId = link.RequestId,
        TraceParent = link.TraceParent,
      };

  /// <summary>
  /// #3044: how long a stream start that is still open waits between two asks of its origin: an answer that settles it
  /// closes it at once, and one that cannot (an origin that predates the question, or holds nothing either) is asked again
  /// a week later, so an origin upgraded since is heard.
  /// </summary>
  internal static readonly TimeSpan STREAM_START_REASK_AFTER = TimeSpan.FromDays(7);

  /// <summary>#3044: the ask reason of an ask made for the stream start questions it carries.</summary>
  internal const string STREAM_STARTS_ASK_REASON = "stream_starts";

  private static string _askReason(IntegrityAskDecision decision) => decision switch {
    IntegrityAskDecision.Moved => "moved",
    IntegrityAskDecision.BoundReached => "bound_reached",
    _ => "nothing_remembered",
  };

  /// <summary>The heavy-work kind of the coverage audit's walk of the store (#2913).</summary>
  internal const string COVERAGE_AUDIT = "coverage-audit";

  [LoggerMessage(EventId = 101, Level = LogLevel.Information,
    Message = "Perspective coverage audit deferred to the next audit: the database server is too busy for heavy work")]
  private static partial void LogCoverageAuditDeferred(ILogger logger);

  [LoggerMessage(EventId = 100, Level = LogLevel.Debug,
    Message = "Integrity manifest ask to origin '{OriginServiceName}' ({OriginServiceId}) skipped: nothing moved since the "
            + "last full match; it is asked again at the latest {MaxAskSkipMinutes} minute(s) after the last ask")]
  static partial void LogManifestAskSkipped(ILogger logger, string originServiceName, Guid originServiceId, int maxAskSkipMinutes);

  [LoggerMessage(EventId = 97, Level = LogLevel.Information,
    Message = "Integrity audit forgot {RowCount} repair-ledger row(s) of event types this service does not consume: "
            + "they can never heal, because their redelivery is discarded on receive.")]
  static partial void LogForgotUnconsumedLedgerRows(ILogger logger, int rowCount);

  [LoggerMessage(EventId = 99, Level = LogLevel.Information,
    Message = "Integrity audit forgot {RowCount} repair-ledger row(s) recorded under an origin that does not own the event type, "
            + "or for a type no service owns from an origin silent for over {SilenceDays} day(s): no owner will ever answer them, "
            + "so the rows could never heal or clear.")]
  static partial void LogForgotNonOwnerLedgerRows(ILogger logger, int rowCount, int silenceDays);

  [LoggerMessage(EventId = 98, Level = LogLevel.Debug,
    Message = "Integrity audit asked no origin: this service consumes no events and absorbs no namespace.")]
  static partial void LogNothingConsumed(ILogger logger);

  [LoggerMessage(EventId = 96, Level = LogLevel.Information,
    Message = "Integrity audit reached no origins — none have checkpointed yet. Retrying on the "
            + "startup window rather than the full interval.")]
  static partial void LogNoOriginsToAsk(ILogger logger);

  [LoggerMessage(EventId = 80, Level = LogLevel.Information,
    Message = "Integrity audit started (interval {IntervalMinutes}m)")]
  static partial void LogStarted(ILogger logger, int intervalMinutes);

  [LoggerMessage(EventId = 81, Level = LogLevel.Information,
    Message = "Integrity audit disabled by configuration")]
  static partial void LogDisabled(ILogger logger);

  [LoggerMessage(EventId = 93, Level = LogLevel.Warning,
    Message = "Integrity audit: {GapCount} coverage gap(s) found at AutoRepairCapped, but this host has no rebuild handling registered (a data layer registers it), so they are reported and not repaired. Nothing is sent to other services: each one audits its own perspectives.")]
  private static partial void LogNoRebuildHandling(ILogger logger, int gapCount);

  [LoggerMessage(EventId = 95, Level = LogLevel.Warning,
    Message = "Integrity audit: {GapCount} coverage gap(s) on perspective '{PerspectiveName}' were reported for an operator and not auto-rebuilt: {Reason}. The rebuild budget went to other gaps.")]
  private static partial void LogCoverageGapsNeedOperator(ILogger logger, int gapCount, string perspectiveName, string reason);

  // EventIds 82 and 94 were one line per coverage gap, retired by #3294 for the one line per perspective per page below.

  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A source-generated log message: each parameter is a structured field an operator filters or alerts on (the perspective and each of the page's counts), so a parameter object would hide them from the log.")]
  [LoggerMessage(EventId = 103, Level = LogLevel.Warning,
    Message = "Integrity audit: {GapCount} LOCAL coverage gap(s) of perspective '{PerspectiveName}' on this page of the coverage " +
              "walk (settled history it never folded): {Rebuilt} auto-rebuilt one stream each, {CatchingUp} left to its bulk " +
              "catch-up, {Withheld} for an operator, the rest reported only; {LapGaps} found so far this lap. Sample streams: " +
              "{SampleStreamIds} (#3294)")]
  private static partial void LogCoverageGapsOnPage(ILogger logger, int gapCount, string perspectiveName, int rebuilt,
    int catchingUp, int withheld, long lapGaps, string sampleStreamIds);

  [LoggerMessage(EventId = 104, Level = LogLevel.Information,
    Message = "Integrity audit completed a lap of the coverage walk, over {Audits} audit(s), {Queries} query(ies), {Elapsed}: " +
              "{Streams} stream(s) with coverage gaps; gaps per perspective: {GapsByPerspective} (#3294, #3382)")]
  private static partial void LogCoverageLapCompleted(ILogger logger, int audits, long queries, TimeSpan elapsed, long streams,
    string gapsByPerspective);

  [LoggerMessage(EventId = 111, Level = LogLevel.Information,
    Message = "Integrity audit's coverage walk has not reached the end of the store: {Reason}. The next audit goes on from " +
              "there. This lap so far: {Audits} audit(s), {Queries} query(ies), {Elapsed}, {Streams} stream(s) with coverage " +
              "gaps (#3382)")]
  private static partial void LogCoverageLapGoesOn(ILogger logger, string reason, int audits, long queries, TimeSpan elapsed,
    long streams);

  [LoggerMessage(EventId = 112, Level = LogLevel.Information,
    Message = "Integrity audit's coverage walk got no turn within its budget of {Budget}: other coverage walks of this service, " +
              "such as a bulk catch-up, had them all. The next audit tries again from the same position (#3382)")]
  private static partial void LogCoverageWalkGotNoTurn(ILogger logger, TimeSpan budget);

  [LoggerMessage(EventId = 105, Level = LogLevel.Warning,
    Message = "Integrity audit queued a bulk coverage catch-up of perspective '{PerspectiveName}': this lap found {LapGaps} " +
              "gap(s) a rebuild can repair, more than CoverageCatchUpThreshold ({Threshold}). The rebuild queue rebuilds its " +
              "gap streams in batches of up to {BatchStreams}, each admitted as heavy work (operation {OperationId}, #3294)")]
  private static partial void LogCoverageCatchUpQueued(ILogger logger, string perspectiveName, long lapGaps, int threshold,
    int batchStreams, Guid operationId);

  [LoggerMessage(EventId = 106, Level = LogLevel.Information,
    Message = "Bulk coverage catch-up of perspective '{PerspectiveName}' is no longer queued or running ({State}); the next " +
              "lap of the coverage walk measures what is left (#3294)")]
  private static partial void LogCoverageCatchUpFinished(ILogger logger, string perspectiveName, string state);

  [LoggerMessage(EventId = 83, Level = LogLevel.Debug,
    Message = "Integrity manifest requested from origin '{OriginServiceName}' ({OriginServiceId})")]
  static partial void LogManifestRequested(ILogger logger, string originServiceName, Guid originServiceId);

  [LoggerMessage(EventId = 84, Level = LogLevel.Error,
    Message = "Integrity audit cycle failed; will retry next interval")]
  static partial void LogError(ILogger logger, Exception exception);

  [LoggerMessage(EventId = 85, Level = LogLevel.Warning,
    Message = "DIGEST DRIFT healed on sweep: {TotalDrift} bucket(s) (updated {DriftUpdated}, removed {DriftRemoved}, " +
              "added {DriftAdded}) of {BucketsChecked} checked — an unaccounted write path touched audited rows")]
  static partial void LogDigestDrift(ILogger logger, int totalDrift, int driftUpdated, int driftRemoved,
    int driftAdded, int bucketsChecked);

  [LoggerMessage(EventId = 86, Level = LogLevel.Information,
    Message = "Digest table verified clean on sweep ({BucketsChecked} settled bucket(s))")]
  static partial void LogDigestVerified(ILogger logger, int bucketsChecked);

  [LoggerMessage(EventId = 87, Level = LogLevel.Warning,
    Message = "Coverage-gap reports reached the per-cycle cap ({MaxGapReports}) — more gaps likely remain; they re-audit next cycle as repairs shrink the set")]
  static partial void LogCoverageGapsCapped(ILogger logger, int maxGapReports);

  [LoggerMessage(EventId = 88, Level = LogLevel.Information,
    Message = "Manifest request to '{OriginServiceName}' ({OriginServiceId}) withheld — no origin-carried " +
              "request address yet; the origin's next checkpoint teaches it")]
  static partial void LogManifestRequestSkippedNoTopic(ILogger logger, string originServiceName, Guid originServiceId);

  [LoggerMessage(EventId = 89, Level = LogLevel.Debug,
    Message = "Audit cycle skipped — a sibling instance claimed it within the last {ClaimWindowMinutes} minute(s)")]
  static partial void LogAuditCycleAlreadyClaimed(ILogger logger, double claimWindowMinutes);

  [LoggerMessage(EventId = 90, Level = LogLevel.Warning,
    Message = "SWEEP: {EpochsDrifted} of {EpochsChecked} sealed epoch(s) DRIFTED and were refolded — " +
              "an unaccounted write path touched sealed history; manifest answers served from those seals were wrong until now")]
  static partial void LogEpochDrift(ILogger logger, int epochsDrifted, int epochsChecked);

  [LoggerMessage(EventId = 91, Level = LogLevel.Information,
    Message = "SWEEP: {EpochsChecked} sealed epoch(s) verified clean against the store recompute")]
  static partial void LogEpochsVerified(ILogger logger, int epochsChecked);

  [LoggerMessage(EventId = 92, Level = LogLevel.Warning,
    Message = "SEAL RE-CHECK: {EpochsDrifted} of {EpochsChecked} sealed epoch(s) DRIFTED and were left as sealed " +
              "(SealRecheck:OnDrift is ReportOnly); an unaccounted write path touched sealed history, and answers served from those seals disagree with the store")]
  static partial void LogEpochDriftReported(ILogger logger, int epochsDrifted, int epochsChecked);

  [LoggerMessage(EventId = 113, Level = LogLevel.Information,
    Message = "Integrity audit: {Coverage}. This audit judged {NewEvents} new event(s) in {Queries} query(ies) (#3496)")]
  static partial void LogCoverageVerification(ILogger logger, CoverageVerificationStatus coverage, long newEvents, int queries);

  [LoggerMessage(EventId = 114, Level = LogLevel.Information,
    Message = "Integrity audit completed a full coverage pass over the store in {Elapsed}: it found {Gaps} gap(s), which are on the open list (#3496)")]
  static partial void LogCoverageFullPassCompleted(ILogger logger, TimeSpan elapsed, long gaps);

  [LoggerMessage(EventId = 115, Level = LogLevel.Warning,
    Message = "Integrity audit: the full coverage pass has run {Overdue} over its period of {Period}: the store is too large " +
              "for the audits within it, each of which walks for at most {Budget}. Raise CoverageWalkBudgetPerAudit or " +
              "CoverageFullPassPeriod, or lower AuditIntervalMinutes. New events and the open list are still judged at every audit (#3496)")]
  static partial void LogCoverageFullPassOverdue(ILogger logger, TimeSpan period, TimeSpan overdue, TimeSpan budget);
}
