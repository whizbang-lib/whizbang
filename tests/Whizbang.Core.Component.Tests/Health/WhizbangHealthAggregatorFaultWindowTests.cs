// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.RunControl;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Tests.Health;

/// <summary>
/// #2960: an observed dependency failure (a source that does not answer, throws or is canceled, and a connectivity probe
/// that fails) reads Degraded until the dependency has had no success for <see cref="WhizbangHealthOptions.FaultAfter"/>,
/// then Faulted. One success resets it. Every instance of a service shares its database, so a brief slowdown that faulted
/// readiness at once took every instance out of rotation together; the window absorbs that, and a dependency that stays
/// down still turns the instance not-ready once the window has passed.
/// </summary>
/// <remarks>
/// Every deadline and every window runs on a <see cref="FakeTimeProvider"/>: a test decides when a deadline elapses and
/// how much of the window has passed by advancing it. Sources answer, throw or hang on the test's command, so nothing here
/// depends on how fast the machine is.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Health/WhizbangHealthAggregator.cs</code-under-test>
[Category("Health")]
public class WhizbangHealthAggregatorFaultWindowTests {
  private static readonly TimeSpan _sourceTimeout = TimeSpan.FromSeconds(2);
  private static readonly TimeSpan _faultAfter = TimeSpan.FromSeconds(30);

  [Test]
  public async Task ASourceThatDoesNotAnswer_IsDegraded_InsideTheFaultWindowAsync() {
    var clock = new FakeTimeProvider();
    var source = new ScriptedSource("event-store") { Behavior = ScriptedSource.Deaf() };
    var aggregator = _aggregator(clock, source);

    var result = await _timedOutAsync(aggregator, clock, HealthProbe.Readiness);

    var report = result.Components.Single();
    await Assert.That(report.State).IsEqualTo(ComponentState.Degraded)
      .Because("a dependency that has been silent for less than the fault window is slow, not down");
    await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded)
      .Because("Degraded is HTTP 200: the instance stays in rotation and the slowdown stays visible");
    await Assert.That(report.Detail).Contains("did not answer within 2s");
    await Assert.That(report.Detail).Contains("failing for 0s of a 30s fault window");
  }

  [Test]
  public async Task ASourceThatHasNotAnsweredForTheFaultWindow_IsFaultedAsync() {
    var clock = new FakeTimeProvider();
    var source = new ScriptedSource("event-store") { Behavior = ScriptedSource.Deaf() };
    var aggregator = _aggregator(clock, source);

    _ = await _timedOutAsync(aggregator, clock, HealthProbe.Readiness);
    clock.Advance(TimeSpan.FromSeconds(20));
    var inside = await _timedOutAsync(aggregator, clock, HealthProbe.Readiness);
    clock.Advance(TimeSpan.FromSeconds(6));
    var past = await _timedOutAsync(aggregator, clock, HealthProbe.Readiness);

    await Assert.That(inside.Components.Single().State).IsEqualTo(ComponentState.Degraded)
      .Because("22s of a 30s window has passed");
    await Assert.That(inside.Components.Single().Detail).Contains("failing for 22s of a 30s fault window");
    await Assert.That(past.Components.Single().State).IsEqualTo(ComponentState.Faulted)
      .Because("a dependency silent for the whole window is down, and the instance must say so");
    await Assert.That(past.Status).IsEqualTo(HealthStatus.Unhealthy);
    await Assert.That(past.Components.Single().Detail).Contains("failing for 30s, past the 30s fault window");
  }

  [Test]
  public async Task OneAnsweredProbe_ResetsTheWindowAsync() {
    var clock = new FakeTimeProvider();
    var source = new ScriptedSource("event-store") { Behavior = ScriptedSource.Throws() };
    var aggregator = _aggregator(clock, source);

    var first = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);
    clock.Advance(TimeSpan.FromSeconds(20));
    source.Behavior = ScriptedSource.Answers(ComponentState.Operational);
    var answered = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);
    clock.Advance(TimeSpan.FromSeconds(5));
    source.Behavior = ScriptedSource.Throws();
    var again = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);
    clock.Advance(TimeSpan.FromSeconds(25));
    var later = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(first.Components.Single().State).IsEqualTo(ComponentState.Degraded);
    await Assert.That(answered.Status).IsEqualTo(HealthStatus.Healthy);
    await Assert.That(again.Components.Single().Detail).Contains("failing for 0s of a 30s fault window")
      .Because("the answer in between reset the window, so this failure starts a new one");
    await Assert.That(later.Components.Single().State).IsEqualTo(ComponentState.Degraded)
      .Because("50s after the first failure but only 25s after the last success, so still inside the window");
  }

  [Test]
  public async Task TheWindowIsTime_NotProbeCount_ManyEvaluationsDoNotAdvanceItAsync() {
    var clock = new FakeTimeProvider();
    var source = new ScriptedSource("event-store") { Behavior = ScriptedSource.Throws() };
    var aggregator = _aggregator(clock, source);

    var results = new List<AggregatedHealth>();
    for (var i = 0; i < 50; i++) {
      results.Add(await aggregator.EvaluateAsync(HealthProbe.Liveness, CancellationToken.None));
      results.Add(await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None));
    }
    clock.Advance(_faultAfter);
    var past = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(results.All(r => r.Components.Single().State == ComponentState.Degraded)).IsTrue()
      .Because("the aggregator is shared by every probe endpoint, so a count would advance at whatever rate probes "
        + "arrive; the window is measured on the clock");
    await Assert.That(results.Where((_, i) => i % 2 == 0).All(r => r.Status == HealthStatus.Healthy)).IsTrue()
      .Because("liveness stays Healthy for every state");
    await Assert.That(past.Components.Single().State).IsEqualTo(ComponentState.Faulted);
  }

  [Test]
  public async Task ATimeoutAndAThrow_ShareOneWindowAsync() {
    var clock = new FakeTimeProvider();
    var gate = new TaskCompletionSource<ComponentHealth>(TaskCreationOptions.RunContinuationsAsynchronously);
    var source = new ScriptedSource("event-store") { Behavior = _ => gate.Task };
    var aggregator = _aggregator(clock, source);

    var timedOut = await _timedOutAsync(aggregator, clock, HealthProbe.Readiness);
    // The hung report now fails, and every report after it throws: one failure after another, of two kinds.
    source.Behavior = ScriptedSource.Throws();
    gate.SetException(new InvalidOperationException("connection reset"));
    clock.Advance(TimeSpan.FromSeconds(20));
    var thrown = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);
    // The window opened when the first deadline elapsed, 2s in; 30s later the outage is past it.
    clock.Advance(TimeSpan.FromSeconds(10));
    var past = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(timedOut.Components.Single().State).IsEqualTo(ComponentState.Degraded);
    await Assert.That(thrown.Components.Single().State).IsEqualTo(ComponentState.Degraded);
    await Assert.That(thrown.Components.Single().Detail).Contains("failing for 20s of a 30s fault window")
      .Because("a throw after a timeout is the same outage, not a new one");
    await Assert.That(past.Components.Single().State).IsEqualTo(ComponentState.Faulted);
  }

  [Test]
  public async Task AnObservedConnectivityFailure_IsWindowedAsync() {
    var clock = new FakeTimeProvider();
    var source = ConnectivityHealthSource.AlwaysRequired(
      "event-store", _ => new ValueTask<bool>(false), new FakeLifecycle(LifecyclePhase.Running), "database unreachable");
    var aggregator = _aggregator(clock, source);

    var inside = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);
    clock.Advance(_faultAfter);
    var past = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(inside.Components.Single().State).IsEqualTo(ComponentState.Degraded)
      .Because("a failed reachability probe observes a shared dependency, which every instance observes at once");
    await Assert.That(inside.Components.Single().Detail).Contains("database unreachable");
    await Assert.That(inside.Components.Single().Detail).Contains("failing for 0s of a 30s fault window");
    await Assert.That(past.Components.Single().State).IsEqualTo(ComponentState.Faulted);
    await Assert.That(past.Status).IsEqualTo(HealthStatus.Unhealthy);
  }

  [Test]
  public async Task AConnectivityFailureWithNoDetail_IsStillNamedAsync() {
    var source = ConnectivityHealthSource.AlwaysRequired(
      "event-store", _ => new ValueTask<bool>(false), new FakeLifecycle(LifecyclePhase.Running));
    var aggregator = _aggregator(new FakeTimeProvider(), source);

    var result = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(result.Components.Single().Detail).StartsWith("dependency check failed; failing for 0s");
  }

  [Test]
  public async Task ALifecycleFault_IsFaultedAtOnceAsync() {
    var source = ConnectivityHealthSource.AlwaysRequired(
      "event-store", _ => new ValueTask<bool>(true), new FakeLifecycle(LifecyclePhase.Halted), "halted");
    var aggregator = _aggregator(new FakeTimeProvider(), source);

    var result = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(result.Components.Single().State).IsEqualTo(ComponentState.Faulted)
      .Because("a halted lifecycle is this instance's own state, not a shared dependency: no window applies");
    await Assert.That(result.Components.Single().Detail).IsEqualTo("halted");
  }

  [Test]
  public async Task AFaultedAnswerThatIsNotAnObservation_IsFaultedAtOnceAsync() {
    // Schema Halted, a failed blocking startup step and every other source's own Faulted answer: not windowed.
    var source = new ScriptedSource("schema") {
      Behavior = _ => Task.FromResult(new ComponentHealth(ComponentState.Faulted, "schema initialization halted"))
    };
    var aggregator = _aggregator(new FakeTimeProvider(), source);

    var result = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(result.Components.Single().State).IsEqualTo(ComponentState.Faulted);
    await Assert.That(result.Components.Single().Detail).IsEqualTo("schema initialization halted");
    await Assert.That(result.Status).IsEqualTo(HealthStatus.Unhealthy);
  }

  [Test]
  public async Task AnObservationFlagOnANonFaultedAnswer_IsAnAnswerAsync() {
    var clock = new FakeTimeProvider();
    var source = new ScriptedSource("event-store") { Behavior = ScriptedSource.Throws() };
    var aggregator = _aggregator(clock, source);

    _ = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);
    clock.Advance(TimeSpan.FromSeconds(20));
    source.Behavior = _ => Task.FromResult(new ComponentHealth(ComponentState.Degraded, "slow") { IsObservation = true });
    var degraded = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);
    clock.Advance(TimeSpan.FromSeconds(20));
    source.Behavior = ScriptedSource.Throws();
    var again = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(degraded.Components.Single().Detail).IsEqualTo("slow")
      .Because("only a Faulted answer is an observed failure; a Degraded one is the source's own answer");
    await Assert.That(again.Components.Single().State).IsEqualTo(ComponentState.Degraded)
      .Because("the answer reset the window, so 40s after the first failure is not past it");
  }

  [Test]
  public async Task ASourceWithADegradedCeiling_IsNeverFaulted_EvenPastTheWindowAsync() {
    var clock = new FakeTimeProvider();
    var source = new ScriptedSource("roles", worstState: ComponentState.Degraded) { Behavior = ScriptedSource.Deaf() };
    var aggregator = _aggregator(clock, source);

    _ = await _timedOutAsync(aggregator, clock, HealthProbe.Readiness);
    clock.Advance(TimeSpan.FromMinutes(5));
    var result = await _timedOutAsync(aggregator, clock, HealthProbe.Readiness);

    await Assert.That(result.Components.Single().State).IsEqualTo(ComponentState.Degraded)
      .Because("the source declares it never reports worse than Degraded, and a timeout must not override that");
    await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
    await Assert.That(result.Components.Single().Detail).Contains("past the 30s fault window");
  }

  [Test]
  public async Task ASourcesOwnAnswer_IsHeldToItsCeilingAsync() {
    var faulted = new ScriptedSource("roles", worstState: ComponentState.Degraded) {
      Behavior = _ => Task.FromResult(new ComponentHealth(ComponentState.Faulted, "no holder"))
    };
    var degraded = new ScriptedSource("advisory", worstState: ComponentState.Operational) {
      Behavior = ScriptedSource.Answers(ComponentState.Degraded)
    };
    var paused = new ScriptedSource("locks", worstState: ComponentState.Operational) {
      Behavior = ScriptedSource.Answers(ComponentState.PausedByDesign)
    };
    var aggregator = _aggregator(new FakeTimeProvider(), faulted, degraded, paused);

    var result = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(result.Components[0].State).IsEqualTo(ComponentState.Degraded);
    await Assert.That(result.Components[0].Detail).IsEqualTo("no holder");
    await Assert.That(result.Components[1].State).IsEqualTo(ComponentState.Operational);
    await Assert.That(result.Components[2].State).IsEqualTo(ComponentState.PausedByDesign)
      .Because("an intentional state is not worse than any ceiling");
  }

  [Test]
  public async Task TheSourceIsCanceledAtTheDeadlineAsync() {
    var clock = new FakeTimeProvider();
    var source = new ScriptedSource("event-store") { Behavior = ScriptedSource.HangsUntilCanceled() };
    var aggregator = _aggregator(clock, source);

    var evaluation = aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None).AsTask();
    var token = await source.Entered;
    var canceledBefore = token.IsCancellationRequested;
    clock.Advance(_sourceTimeout);
    var result = await evaluation;

    await Assert.That(canceledBefore).IsFalse();
    await Assert.That(token.IsCancellationRequested).IsTrue()
      .Because("a query the probe gave up on must stop, not keep running against a database that is already slow");
    await Assert.That(result.Components.Single().Detail).Contains("did not answer within 2s")
      .Because("a source that stops because its deadline passed did not answer in time; it was not canceled by anyone");
  }

  [Test]
  public async Task OneReportInFlight_ALaterProbeStartsNoSecondOneAsync() {
    var clock = new FakeTimeProvider();
    var gate = new TaskCompletionSource<ComponentHealth>(TaskCreationOptions.RunContinuationsAsynchronously);
    var source = new ScriptedSource("event-store") { Behavior = ScriptedSource.Answers(ComponentState.Operational) };
    var aggregator = _aggregator(clock, source);

    _ = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);
    source.Behavior = _ => gate.Task;
    clock.Advance(TimeSpan.FromSeconds(10));
    _ = await _timedOutAsync(aggregator, clock, HealthProbe.Readiness);
    // That probe started the second report on a thread-pool thread and gave up on it at its deadline, which can come
    // before that thread is scheduled. Wait until the report is inside the source, so the count below counts it.
    await source.CallStartedAsync(2);
    clock.Advance(TimeSpan.FromSeconds(5));
    var joined = await _timedOutAsync(aggregator, clock, HealthProbe.Liveness);

    // The joined probe names the running report, which only a probe that joined it can; and no third call started.
    await Assert.That(source.Calls).IsEqualTo(2)
      .Because("while a report is still running, a later probe asks for no second one");
    var detail = joined.Components.Single().Detail;
    await Assert.That(detail).Contains("its previous report, started 9s ago, is still running");
    await Assert.That(detail).Contains("last answer: Operational 19s ago");
    await Assert.That(detail).Contains("failing for 7s of a 30s fault window");

    // A probe that joins the running report takes its answer when it arrives inside its own deadline.
    var waiting = aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None).AsTask();
    gate.SetResult(new ComponentHealth(ComponentState.Operational, "back"));
    var answered = await waiting;
    var fresh = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(answered.Components.Single().Detail).IsEqualTo("back");
    await Assert.That(answered.Status).IsEqualTo(HealthStatus.Healthy);
    await Assert.That(source.Calls).IsEqualTo(3)
      .Because("once the running report finished, the next probe asks again");
    await Assert.That(fresh.Status).IsEqualTo(HealthStatus.Healthy);
  }

  [Test]
  public async Task AProbeThatJoinsAnAbandonedReport_AsksAgain_OnceThatReportStopsAsync() {
    // #3088: the first report sits on a stalled dependency and stops, observing its canceled token, only once the
    // dependency answers again. A probe that joined it in the meantime got back the first probe's deadline failure and
    // read Degraded, although the dependency had already recovered and this probe's own deadline was nowhere near.
    var clock = new FakeTimeProvider();
    var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var source = new ScriptedSource("event-store") {
      Behavior = async cancellationToken => {
        await stalled.Task.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new ComponentHealth(ComponentState.Operational, "stale");
      }
    };
    var aggregator = _aggregator(clock, source);

    var slow = await _timedOutAsync(aggregator, clock, HealthProbe.Readiness);
    await source.CallStartedAsync(1);
    source.Behavior = _ => Task.FromResult(new ComponentHealth(ComponentState.Operational, "recovered"));
    // EvaluateAsync joins the first report before it returns, and that report is still waiting on the stall.
    var after = aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None).AsTask();
    stalled.SetResult();
    var result = await after;

    await Assert.That(slow.Components.Single().State).IsEqualTo(ComponentState.Degraded);
    await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy)
      .Because("the joined report stopped because the first probe gave up on it, which says nothing about the "
        + "dependency now; this probe still had time, so it asks for itself: " + result.Components.Single().Detail);
    await Assert.That(result.Components.Single().Detail).IsEqualTo("recovered");
    await Assert.That(source.Calls).IsEqualTo(2)
      .Because("the second report starts only once the abandoned one has stopped, so one report is in flight at a time");
  }

  [Test]
  public async Task AnUnansweredSourceWithNoEarlierAnswer_NamesNoLastAnswerAsync() {
    var clock = new FakeTimeProvider();
    var source = new ScriptedSource("event-store") { Behavior = ScriptedSource.Deaf() };
    var aggregator = _aggregator(clock, source);

    var result = await _timedOutAsync(aggregator, clock, HealthProbe.Readiness);

    await Assert.That(result.Components.Single().Detail).DoesNotContain("last answer");
    await Assert.That(result.Components.Single().Detail).DoesNotContain("still running");
  }

  [Test]
  public async Task ACanceledCaller_IsCanceled_AndTheReportItStartedStopsAsync() {
    var clock = new FakeTimeProvider();
    var source = new ScriptedSource("event-store") { Behavior = ScriptedSource.HangsUntilCanceled() };
    var aggregator = _aggregator(clock, source);
    using var caller = new CancellationTokenSource();

    var evaluation = aggregator.EvaluateAsync(HealthProbe.Readiness, caller.Token).AsTask();
    var token = await source.Entered;
    await caller.CancelAsync();

    await Assert.ThrowsAsync<OperationCanceledException>(() => evaluation);
    await Assert.That(token.IsCancellationRequested).IsTrue()
      .Because("nobody is waiting for the report any more");
  }

  [Test]
  public async Task FaultAfterZero_FaultsAtTheFirstObservedFailureAsync() {
    var source = new ScriptedSource("event-store") { Behavior = ScriptedSource.Throws() };
    var aggregator = new WhizbangHealthAggregator(
      [source], new WhizbangHealthOptions { SourceTimeout = _sourceTimeout, FaultAfter = TimeSpan.Zero },
      NullStartupStageReporter.Instance, new FakeTimeProvider());

    var result = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(result.Components.Single().State).IsEqualTo(ComponentState.Faulted)
      .Because("a zero window is the earlier behavior: the first failure is a fault");
  }

  [Test]
  public async Task ANegativeFaultAfter_IsRejectedAsync() {
    var options = new WhizbangHealthOptions { FaultAfter = TimeSpan.FromSeconds(-1) };

    var thrown = Assert.Throws<ArgumentOutOfRangeException>(
      () => _ = new WhizbangHealthAggregator([], options, NullStartupStageReporter.Instance, new FakeTimeProvider()));

    await Assert.That(thrown.Message).Contains("FaultAfter");
  }

  [Test]
  public async Task FaultAfter_DefaultsTo30SecondsAsync() =>
    await Assert.That(new WhizbangHealthOptions().FaultAfter).IsEqualTo(TimeSpan.FromSeconds(30));

  /// <summary>Starts an evaluation, lets its deadline elapse on the fake clock, and returns the answer.</summary>
  /// <remarks>
  /// Every deadline is armed before <c>EvaluateAsync</c> returns its task, so advancing at once always elapses it. The
  /// report itself runs on a thread-pool thread and may not have reached the source yet: a test that depends on the
  /// source having been called waits for <see cref="ScriptedSource.CallStartedAsync"/>, never on this returning.
  /// </remarks>
  private static async Task<AggregatedHealth> _timedOutAsync(
      WhizbangHealthAggregator aggregator, FakeTimeProvider clock, HealthProbe probe) {
    var evaluation = aggregator.EvaluateAsync(probe, CancellationToken.None).AsTask();
    clock.Advance(_sourceTimeout);
    return await evaluation;
  }

  private static WhizbangHealthAggregator _aggregator(TimeProvider clock, params IWhizbangHealthSource[] sources)
    => new(
      sources, new WhizbangHealthOptions { SourceTimeout = _sourceTimeout, FaultAfter = _faultAfter },
      NullStartupStageReporter.Instance, clock);

  /// <summary>A source that does what the test last told it to, counting the reports it is asked for.</summary>
  private sealed class ScriptedSource(string component, ComponentState worstState = ComponentState.Faulted)
      : IWhizbangHealthSource {
    private readonly TaskCompletionSource<CancellationToken> _entered =
      new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _lock = new();
    private readonly List<TaskCompletionSource> _callStarted = [];
    private int _calls;

    public string Component { get; } = component;

    public ComponentState WorstState { get; } = worstState;

    public Func<CancellationToken, Task<ComponentHealth>> Behavior { get; set; } = Answers(ComponentState.Operational);

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>The token the first report was handed, once that report has started.</summary>
    public Task<CancellationToken> Entered => _entered.Task;

    /// <summary>Completes once the <paramref name="call"/>th report (1-based) has reached this source.</summary>
    public Task CallStartedAsync(int call) => _signalFor(call).Task;

    public ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken) {
      var call = Interlocked.Increment(ref _calls);
      _entered.TrySetResult(cancellationToken);
      var behavior = Behavior;
      _signalFor(call).TrySetResult();
      return new(behavior(cancellationToken));
    }

    private TaskCompletionSource _signalFor(int call) {
      lock (_lock) {
        while (_callStarted.Count < call) {
          _callStarted.Add(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        return _callStarted[call - 1];
      }
    }

    public static Func<CancellationToken, Task<ComponentHealth>> Answers(ComponentState state)
      => _ => Task.FromResult(new ComponentHealth(state));

    public static Func<CancellationToken, Task<ComponentHealth>> Throws()
      => _ => Task.FromException<ComponentHealth>(new InvalidOperationException("connection refused"));

    /// <summary>Never answers and ignores its token: a library call that does not observe cancellation.</summary>
    public static Func<CancellationToken, Task<ComponentHealth>> Deaf()
      => _ => new TaskCompletionSource<ComponentHealth>().Task;

    /// <summary>Waits until its token is canceled, then stops: a query that observes cancellation.</summary>
    public static Func<CancellationToken, Task<ComponentHealth>> HangsUntilCanceled() => async cancellationToken => {
      var canceled = new TaskCompletionSource<ComponentHealth>(TaskCreationOptions.RunContinuationsAsynchronously);
      await using var registration = cancellationToken.Register(() => canceled.TrySetCanceled(cancellationToken));
      return await canceled.Task.ConfigureAwait(false);
    };
  }

  private sealed class FakeLifecycle(LifecyclePhase phase) : IWhizbangLifecycleState {
    public LifecyclePhase Phase { get; } = phase;
    public ValueTask AdvanceToAsync(LifecyclePhase phase, CancellationToken cancellationToken) => default;
    public ValueTask FaultAsync(CancellationToken cancellationToken) => default;
  }
}
