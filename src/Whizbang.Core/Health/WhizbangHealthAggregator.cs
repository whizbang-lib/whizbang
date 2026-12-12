// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Whizbang.Core.Health;

/// <summary>One managed resource's contribution to an aggregated evaluation.</summary>
/// <docs>resilience/managed-resource-health</docs>
public readonly record struct ComponentReport(
  string Component, ComponentState State, HealthStatus Status, string? Detail);

/// <summary>
/// The aggregated result for a probe: the worst <see cref="Status"/> across all components (which is
/// the overall answer) plus each <see cref="Components"/> contribution for diagnostics.
/// </summary>
/// <docs>resilience/managed-resource-health</docs>
public readonly record struct AggregatedHealth(HealthStatus Status, IReadOnlyList<ComponentReport> Components) {
  /// <summary>
  /// The startup stage the instance is in when the evaluation ran, or <see langword="null"/> when no stage reporter is
  /// registered or no stage has been entered yet (#1636).
  /// </summary>
  /// <docs>operations/startup/startup-status#startup-stages</docs>
  public Startup.StartupStageSnapshot? Stage { get; init; }
}

/// <summary>
/// Aggregates every <see cref="IWhizbangHealthSource"/> into a single liveness/readiness answer.
/// Each source's raw <see cref="ComponentState"/> is mapped through its effective
/// <see cref="HealthPolicy"/> (per <see cref="WhizbangHealthOptions"/>), and the overall status is
/// the worst mapped status — so one genuinely Faulted resource fails the probe while intentional
/// states (migrating, paused) stay healthy under the default policy.
/// </summary>
/// <remarks>
/// <para>
/// An observed dependency failure (a source that does not answer within <see cref="WhizbangHealthOptions.SourceTimeout"/>,
/// throws or is canceled, and an answer marked <see cref="ComponentHealth.IsObservation"/>) is Degraded until the source
/// has had no success for <see cref="WhizbangHealthOptions.FaultAfter"/>, then Faulted; one success resets it (#2960).
/// Every instance of a service shares its dependencies, so a brief slowdown that faulted readiness at once took every
/// instance out of rotation together. A Faulted answer that is not an observation (a halted lifecycle, a failed blocking
/// startup step) is this instance's own state and is Faulted at once.
/// </para>
/// <para>
/// No component is reported worse than its source's <see cref="IWhizbangHealthSource.WorstState"/>, and a source has at
/// most one report running: while one is, a later probe waits for that one instead of starting another.
/// </para>
/// </remarks>
/// <docs>resilience/managed-resource-health</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Health/WhizbangHealthAggregatorFaultWindowTests.cs</tests>
/// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/SharedDependencySlowdownTests.cs</tests>
public sealed class WhizbangHealthAggregator {
  private readonly IReadOnlyList<IWhizbangHealthSource> _sources;
  private readonly SourceState[] _states;
  private readonly WhizbangHealthOptions _options;
  private readonly Startup.IStartupStageReporter _stages;
  private readonly TimeProvider _timeProvider;

  /// <summary>Creates an aggregator over the given health sources and policy options, timed by the system clock.</summary>
  /// <param name="sources">The health sources.</param>
  /// <param name="options">The per-component policies.</param>
  /// <param name="stages">
  /// The startup stage reporter, whose current stage every evaluation carries. A host with no stages passes
  /// <see cref="Startup.NullStartupStageReporter.Instance"/>.
  /// </param>
  public WhizbangHealthAggregator(
      IEnumerable<IWhizbangHealthSource> sources, WhizbangHealthOptions options,
      Startup.IStartupStageReporter stages)
    : this(sources, options, stages, TimeProvider.System) {
  }

  /// <summary>
  /// Creates an aggregator over the given health sources and policy options, timing each source's
  /// <see cref="WhizbangHealthOptions.SourceTimeout"/> and <see cref="WhizbangHealthOptions.FaultAfter"/> on
  /// <paramref name="timeProvider"/>.
  /// </summary>
  /// <param name="sources">The health sources.</param>
  /// <param name="options">The per-component policies.</param>
  /// <param name="stages">
  /// The startup stage reporter, whose current stage every evaluation carries. A host with no stages passes
  /// <see cref="Startup.NullStartupStageReporter.Instance"/>.
  /// </param>
  /// <param name="timeProvider">
  /// The clock the per-source deadline and the fault window run on. The container passes its registered
  /// <see cref="TimeProvider"/>, or <see cref="TimeProvider.System"/> when there is none; a test passes a fake clock to
  /// decide when a deadline elapses and how much of the window has passed.
  /// </param>
  /// <exception cref="ArgumentOutOfRangeException"><see cref="WhizbangHealthOptions.FaultAfter"/> is negative.</exception>
  /// <docs>resilience/managed-resource-health</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Health/HealthProbeMustAlwaysAnswerTests.cs:SeveralHangingSourcesDoNotAddUpAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Health/WhizbangHealthAggregatorFaultWindowTests.cs:ANegativeFaultAfter_IsRejectedAsync</tests>
  public WhizbangHealthAggregator(
      IEnumerable<IWhizbangHealthSource> sources, WhizbangHealthOptions options,
      Startup.IStartupStageReporter stages, TimeProvider timeProvider) {
    ArgumentNullException.ThrowIfNull(sources);
    ArgumentNullException.ThrowIfNull(options);
    // Materialised once: the sources are asked concurrently and then indexed to pair each
    // result with its component, which a lazily-enumerated sequence cannot support.
    _sources = sources as IReadOnlyList<IWhizbangHealthSource> ?? [.. sources];
    ArgumentNullException.ThrowIfNull(stages);
    ArgumentNullException.ThrowIfNull(timeProvider);
    ArgumentOutOfRangeException.ThrowIfLessThan(options.FaultAfter, TimeSpan.Zero);
    _options = options;
    _stages = stages;
    _timeProvider = timeProvider;
    // One per source, not per component: two sources may report under one component name.
    _states = new SourceState[_sources.Count];
    for (var i = 0; i < _states.Length; i++) {
      _states[i] = new SourceState();
    }
  }

  /// <summary>Evaluates every source for the given probe and returns the aggregated (worst-wins) result.</summary>
  public async ValueTask<AggregatedHealth> EvaluateAsync(HealthProbe probe, CancellationToken cancellationToken) {
    // Every source is asked at once and each is bounded. Both halves matter.
    //
    // Bounded, because a source reports on a dependency and a dependency probe can block forever:
    // a network call inside a library that does not observe cancellation neither returns nor
    // throws. Awaiting it unbounded took the whole health response with it, so the policy below --
    // which says liveness is healthy for every state, precisely so a dependency fault never
    // restarts a pod -- never got to run. Kubelet killed processes that were running perfectly well.
    //
    // At once, because a per-source timeout that runs sequentially still accumulates: five
    // unresponsive sources at two seconds each is ten seconds, and the probe times out anyway.
    // Each source is asked off this stack for the same reason (#1811): one that blocks before it
    // returns a task would otherwise hold the loop before any later source is asked.
    var sources = _sources;
    var tasks = new Task<ComponentHealth>[sources.Count];
    for (var i = 0; i < sources.Count; i++) {
      tasks[i] = _reportBoundedAsync(i, cancellationToken);
    }
    await Task.WhenAll(tasks).ConfigureAwait(false);

    var reports = new List<ComponentReport>(sources.Count);
    // HealthStatus is ordered Unhealthy(0) < Degraded(1) < Healthy(2), so the worst is the minimum.
    var worst = HealthStatus.Healthy;
    for (var i = 0; i < sources.Count; i++) {
      var health = tasks[i].Result;
      var status = _options.PolicyFor(sources[i].Component).Map(health.State, probe);
      reports.Add(new ComponentReport(sources[i].Component, health.State, status, health.Detail));
      if (status < worst) {
        worst = status;
      }
    }
    return new AggregatedHealth(worst, reports) { Stage = _stages.Current };
  }

  /// <summary>
  /// Asks one source, answering within <see cref="WhizbangHealthOptions.SourceTimeout"/> whatever the source does.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A source that does not answer is never reported as healthy: that would hide the one component that needs looking
  /// at. It is an observed failure, Degraded inside the fault window and Faulted after it, and named in the detail. It is
  /// never rethrown, because a probe that throws is a probe that does not answer, which is the failure being fixed.
  /// </para>
  /// <para>
  /// The source is asked on a thread-pool thread, not the caller's: a source can block before it returns a task (a
  /// synchronous library call, or a wait on an asynchronous one), and there is no task to bound until it returns. Asked
  /// on the caller's stack it held the whole probe there.
  /// </para>
  /// <para>
  /// The report is handed a token canceled at this probe's deadline, so a query that observes cancellation stops when the
  /// probe gives up on it instead of adding load to a dependency that is already slow. While a report is still running a
  /// later probe starts no second one: it waits, within its own deadline, for the running one, so a source that ignores
  /// cancellation has at most one report in flight.
  /// </para>
  /// <para>
  /// A joined report can stop only because the probe that started it gave up on it: its query observed the canceled
  /// token, which happens only once the query runs again, typically when the dependency recovers. That outcome is the
  /// earlier probe's deadline, not this probe's answer, so the joining probe asks again, within its own deadline, once the
  /// abandoned report has finished (#3088). Reporting it read Degraded on a probe made after the dependency recovered.
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Component.Tests/Health/HealthProbeMustAlwaysAnswerTests.cs:NoSourceRunsOnTheProbesOwnStackAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Health/HealthProbeMustAlwaysAnswerTests.cs:ASourceThatBlocksBeforeItReturnsIsTimedOutAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Health/WhizbangHealthAggregatorFaultWindowTests.cs:TheSourceIsCanceledAtTheDeadlineAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Health/WhizbangHealthAggregatorFaultWindowTests.cs:OneReportInFlight_ALaterProbeStartsNoSecondOneAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Health/WhizbangHealthAggregatorFaultWindowTests.cs:AProbeThatJoinsAnAbandonedReport_AsksAgain_OnceThatReportStopsAsync</tests>
  /// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/SharedDependencySlowdownTests.cs:ABriefSlowdown_LeavesEveryInstanceReady_AndRecoveryIsHealthyAsync</tests>
  private async Task<ComponentHealth> _reportBoundedAsync(int index, CancellationToken cancellationToken) {
    var source = _sources[index];
    var state = _states[index];
    // Armed before the first await, so every source's deadline is armed by the time EvaluateAsync has asked them all.
    var deadline = new CancellationTokenSource(_options.SourceTimeout, _timeProvider);
    try {
      var deadlineToken = deadline.Token;
      RunningReport report;
      bool joined;
      ReportOutcome? outcome;
      do {
        (report, joined) = state.JoinOrStart(() => _startReport(source, state, deadlineToken), _timeProvider);
        outcome = await _outcomeWithinAsync(report, deadlineToken, cancellationToken).ConfigureAwait(false);
        // A joined report that stopped because the probe that started it gave up says nothing about the dependency now,
        // only that an earlier deadline passed. That report has finished, so asking again keeps one report in flight.
      } while (joined && outcome is { Abandoned: true });
      var health = state.Settle(report, joined, outcome, _timeProvider.GetUtcNow(), _options);
      return _cap(health, source.WorstState);
    } finally {
      // Nobody waits any longer for a report this probe started: a caller that gave up stops it too. Once the report has
      // finished, or the deadline has already canceled it, this does nothing.
      await deadline.CancelAsync().ConfigureAwait(false);
      deadline.Dispose();
    }
  }

  /// <summary>The report's outcome, or <see langword="null"/> when this probe's deadline passes first.</summary>
  private static async Task<ReportOutcome?> _outcomeWithinAsync(
      RunningReport report, CancellationToken deadline, CancellationToken cancellationToken) {
    try {
      using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline);
      return await report.Outcome.WaitAsync(wait.Token).ConfigureAwait(false);
    } catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
      // The report never throws, so this is the deadline passing before it answered.
      return null;
    }
  }

  /// <summary>Runs one report off the caller's stack and records what it found; the returned task never faults.</summary>
  private Task<ReportOutcome> _startReport(IWhizbangHealthSource source, SourceState state, CancellationToken deadline)
    => Task.Run(async () => {
      ReportOutcome outcome;
      try {
        var health = await source.ReportAsync(deadline).ConfigureAwait(false);
        outcome = new ReportOutcome(
          health, Failed: health.State == ComponentState.Faulted && health.IsObservation, Answered: true);
      } catch (OperationCanceledException) when (deadline.IsCancellationRequested) {
        // Stopped because its deadline passed: it did not answer in time, nobody else canceled it.
        outcome = ReportOutcome.Failure(_didNotAnswer(_options)) with { Abandoned = true };
      } catch (OperationCanceledException) {
        outcome = ReportOutcome.Failure("health source was canceled");
      } catch (Exception ex) {
        // A throwing source is a failed component, not a failed probe.
        outcome = ReportOutcome.Failure(TypeNameFormatter.SimpleName(ex.GetType()));
      }
      state.Record(outcome, _timeProvider.GetUtcNow());
      return outcome;
    }, CancellationToken.None);

  private static string _didNotAnswer(WhizbangHealthOptions options) => string.Create(
    CultureInfo.InvariantCulture, $"health source did not answer within {options.SourceTimeout.TotalSeconds:0.##}s");

  /// <summary>Holds a report to the worst state its source declares it can report.</summary>
  private static ComponentHealth _cap(ComponentHealth health, ComponentState ceiling)
    => _severity(health.State) > _severity(ceiling) ? health with { State = ceiling } : health;

  private static int _severity(ComponentState state) => state switch {
    ComponentState.Faulted => 2,
    ComponentState.Degraded => 1,
    _ => 0,
  };

  /// <summary>What one finished report found.</summary>
  /// <param name="Health">The answer, or the failure in its place.</param>
  /// <param name="Failed">Whether it observed a failure, which the fault window holds.</param>
  /// <param name="Answered">Whether the source returned an answer, rather than throwing or being canceled.</param>
  private sealed record ReportOutcome(ComponentHealth Health, bool Failed, bool Answered) {
    /// <summary>
    /// Whether the report stopped because the probe that started it stopped waiting (its deadline passed, or its caller
    /// gave up), which is a fact about that probe and not about the dependency.
    /// </summary>
    public bool Abandoned { get; init; }

    public static ReportOutcome Failure(string detail)
      => new(new ComponentHealth(ComponentState.Faulted, detail), Failed: true, Answered: false);
  }

  /// <summary>A report in flight, or the last one.</summary>
  private sealed record RunningReport(Task<ReportOutcome> Outcome, DateTimeOffset StartedAt);

  /// <summary>One source's report in flight, its fault window and its last answer.</summary>
  private sealed class SourceState {
    private readonly Lock _lock = new();
    private RunningReport? _report;
    private DateTimeOffset? _failingSince;
    private ComponentHealth _lastAnswer;
    private DateTimeOffset? _lastAnsweredAt;

    /// <summary>The report still running, or a new one when none is.</summary>
    public (RunningReport Report, bool Joined) JoinOrStart(Func<Task<ReportOutcome>> start, TimeProvider time) {
      lock (_lock) {
        if (_report is { Outcome.IsCompleted: false } running) {
          return (running, true);
        }
        _report = new RunningReport(start(), time.GetUtcNow());
        return (_report, false);
      }
    }

    /// <summary>Records a finished report: a failure opens the window if it is not open, anything else closes it.</summary>
    public void Record(ReportOutcome outcome, DateTimeOffset at) {
      lock (_lock) {
        if (outcome.Failed) {
          _failingSince ??= at;
        } else {
          _failingSince = null;
        }
        if (outcome.Answered) {
          _lastAnswer = outcome.Health;
          _lastAnsweredAt = at;
        }
      }
    }

    /// <summary>
    /// What this probe reports: the answer, or for a failure (<paramref name="outcome"/> null when the report did not
    /// answer by the deadline) Degraded inside the fault window and Faulted after it.
    /// </summary>
    public ComponentHealth Settle(
        RunningReport report, bool joined, ReportOutcome? outcome, DateTimeOffset now, WhizbangHealthOptions options) {
      lock (_lock) {
        if (outcome is { Failed: false }) {
          return outcome.Health;
        }
        var failingSince = _failingSince ??= now;
        var detail = outcome is null ? _unanswered(report, joined, now, options) : outcome.Health.Detail ?? "dependency check failed";
        var failing = now - failingSince;
        var window = options.FaultAfter;
        return failing >= window
          ? new ComponentHealth(ComponentState.Faulted, string.Create(CultureInfo.InvariantCulture,
            $"{detail}; failing for {failing.TotalSeconds:0}s, past the {window.TotalSeconds:0}s fault window"))
          : new ComponentHealth(ComponentState.Degraded, string.Create(CultureInfo.InvariantCulture,
            $"{detail}; failing for {failing.TotalSeconds:0}s of a {window.TotalSeconds:0}s fault window"));
      }
    }

    private string _unanswered(RunningReport report, bool joined, DateTimeOffset now, WhizbangHealthOptions options) {
      var detail = _didNotAnswer(options);
      if (joined) {
        detail += string.Create(CultureInfo.InvariantCulture,
          $"; its previous report, started {(now - report.StartedAt).TotalSeconds:0}s ago, is still running");
      }
      if (_lastAnsweredAt is { } answeredAt) {
        detail += string.Create(CultureInfo.InvariantCulture,
          $"; last answer: {_lastAnswer.State} {(now - answeredAt).TotalSeconds:0}s ago");
      }
      return detail;
    }
  }
}
