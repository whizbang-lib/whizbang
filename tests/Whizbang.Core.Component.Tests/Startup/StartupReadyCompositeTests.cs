// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Startup;

/// <summary>
/// Increment 4: <c>Ready</c> is a composite, not a boolean somebody sets. The pipeline state
/// derives "the blocking steps have drained" from the run plan the runner announces; the
/// <see cref="StartupReadyService"/> composes that with every registered readiness contributor
/// (transport subscription readiness among them) on the <c>IHostedLifecycleService.StartedAsync</c>
/// seam — the one hook that runs after every <c>StartAsync</c> has returned, which the framework
/// had never claimed.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Startup/StartupReadiness.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Startup/StartupPipelineState.cs</code-under-test>
[Category("Startup")]
[NotInParallel(Order = 104)]
public class StartupReadyCompositeTests {

  private static StartupStepDescriptor _step(string name, bool blocking = true) =>
    new() { Name = name, Blocking = blocking };

  private static StartupStepResult _completed(string name) =>
    new(name, StartupStepOutcome.Completed, TimeSpan.Zero, null);

  private static StartupStepResult _failed(string name) =>
    new(name, StartupStepOutcome.Failed, TimeSpan.Zero, "boom");

  private static async Task _driveAsync(StartupPipelineState state, StartupRunPlan plan, params StartupStepResult[] results) {
    await state.OnRunStartingAsync(plan, CancellationToken.None);
    foreach (var result in results) {
      await state.OnStepStartingAsync(new StartupStepContext(_step(result.Name)), CancellationToken.None);
      await state.OnStepCompletedAsync(result, CancellationToken.None);
    }
  }

  // ── the state's readiness: blocking band only ──────────────────────────

  [Test]
  public async Task State_IsReady_WhenBlockingStepsDrain_WhileNonBlockingStillRunAsync() {
    var state = new StartupPipelineState();
    var plan = new StartupRunPlan([_step("Migrate"), _step("Reconcile"), _step("Rewrite", blocking: false)]);

    await _driveAsync(state, plan, _completed("Migrate"), _completed("Reconcile"));

    await Assert.That(state.IsReady).IsTrue()
      .Because("non-blocking steps live in the post-ready band — they must never gate Ready");
    await Assert.That(state.IsComplete).IsFalse()
      .Because("the run itself is still going: Rewrite has not finished, only readiness has fired");
    await state.WaitForReadyAsync(CancellationToken.None);
  }

  [Test]
  public async Task State_IsNotReady_WhileABlockingStepIsStillPendingAsync() {
    var state = new StartupPipelineState();
    var plan = new StartupRunPlan([_step("Migrate"), _step("Reconcile")]);

    await _driveAsync(state, plan, _completed("Migrate"));

    await Assert.That(state.IsReady).IsFalse()
      .Because("Reconcile is blocking and has not drained — ready now would be ready too early");
  }

  [Test]
  public async Task State_NeverReady_WhenABlockingStepFailsAsync() {
    var state = new StartupPipelineState();
    var plan = new StartupRunPlan([_step("Migrate"), _step("Reconcile")]);

    await _driveAsync(state, plan, _failed("Migrate"), _completed("Reconcile"));
    await state.OnPipelineCompletedAsync(new StartupSummary([]), CancellationToken.None);

    await Assert.That(state.IsReady).IsFalse()
      .Because("fail-closed: a failed blocking step means this run never reports ready, exactly "
             + "as the schema gate never opens on a failed migration");
    await Assert.That(state.IsComplete).IsTrue()
      .Because("the run finished — completion and readiness are different facts");
  }

  [Test]
  public async Task State_SkippedBlockingStep_CountsAsDrainedAsync() {
    var state = new StartupPipelineState();
    var plan = new StartupRunPlan([_step("Migrate"), _step("Repair")]);

    await _driveAsync(state, plan,
      _completed("Migrate"),
      new StartupStepResult("Repair", StartupStepOutcome.Skipped, TimeSpan.Zero, "nothing to repair"));

    await Assert.That(state.IsReady).IsTrue()
      .Because("a step that deliberately did nothing has drained — Skipped is an outcome, not a failure");
  }

  [Test]
  public async Task State_ReEntry_ResetsReadinessAsync() {
    var state = new StartupPipelineState();
    var plan = new StartupRunPlan([_step("Migrate")]);

    await _driveAsync(state, plan, _completed("Migrate"));
    await Assert.That(state.IsReady).IsTrue();

    // A reviving instance re-enters the pipeline; reporting the OLD run as ready would tell it
    // it is up when it is not.
    await state.OnRunStartingAsync(plan, CancellationToken.None);
    await Assert.That(state.IsReady).IsFalse()
      .Because("re-entry must reset readiness — the previous run's answer is no longer true");

    await state.OnStepStartingAsync(new StartupStepContext(_step("Migrate")), CancellationToken.None);
    await state.OnStepCompletedAsync(_completed("Migrate"), CancellationToken.None);
    await Assert.That(state.IsReady).IsTrue();
  }

  [Test]
  public async Task State_PlanWithNoBlockingSteps_IsReadyAtRunStartAsync() {
    var state = new StartupPipelineState();

    await state.OnRunStartingAsync(new StartupRunPlan([_step("Rewrite", blocking: false)]), CancellationToken.None);

    await Assert.That(state.IsReady).IsTrue()
      .Because("with nothing blocking there is nothing to drain");
  }

  // ── the runner announces the plan ───────────────────────────────────────

  private sealed class RecordingObserver : IStartupStepObserver {
    public List<string> Events { get; } = [];
    public StartupRunPlan? Plan { get; private set; }
    public ValueTask OnRunStartingAsync(StartupRunPlan plan, CancellationToken cancellationToken) {
      Events.Add("run-starting");
      Plan = plan;
      return ValueTask.CompletedTask;
    }
    public ValueTask OnStepStartingAsync(StartupStepContext context, CancellationToken cancellationToken) {
      Events.Add($"starting:{context.Descriptor.Name}");
      return ValueTask.CompletedTask;
    }
    public ValueTask OnStepCompletedAsync(StartupStepResult result, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public ValueTask OnPipelineCompletedAsync(StartupSummary summary, CancellationToken cancellationToken) => ValueTask.CompletedTask;
  }

  private sealed class InertStep : IStartupStep {
    public InertStep(string name, bool blocking = true) {
      Descriptor = new StartupStepDescriptor { Name = name, Blocking = blocking };
    }
    public StartupStepDescriptor Descriptor { get; }
    public ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) =>
      new(new StartupStepReport(StartupStepOutcome.Completed));
  }

  [Test]
  public async Task Runner_AnnouncesThePlan_BeforeTheFirstStepAsync() {
    var observer = new RecordingObserver();
    var runner = new StartupPipelineRunner(steps: [new InertStep("A"), new InertStep("B", blocking: false)], observers: [observer], dutyElector: NullDutyElector.Instance);

    await runner.RunAsync(CancellationToken.None);

    await Assert.That(observer.Events[0]).IsEqualTo("run-starting")
      .Because("readiness is only computable by an observer that knows which steps are coming");
    await Assert.That(observer.Plan!.Steps.Count).IsEqualTo(2);
  }

  [Test]
  public async Task Runner_DrivenState_ReportsReadyThroughTheRealNotificationsAsync() {
    var state = new StartupPipelineState();
    var runner = new StartupPipelineRunner(steps: [new InertStep("A"), new InertStep("B", blocking: false)], observers: [state], dutyElector: NullDutyElector.Instance);

    await runner.RunAsync(CancellationToken.None);

    await Assert.That(state.IsReady).IsTrue()
      .Because("the state derives readiness from the same notifications every observer gets");
  }

  // ── the composite service on the StartedAsync seam ─────────────────────

  private sealed class TcsContributor(string name) : IStartupReadinessContributor {
    private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string ContributorName => name;
    public void MarkReady() => _tcs.TrySetResult();
    public Task WaitForContributorReadyAsync(CancellationToken cancellationToken) => _tcs.Task.WaitAsync(cancellationToken);
  }

  [Test]
  [Timeout(30000)]
  public async Task ReadyService_SignalsOnlyAfterTheStateAndEveryContributorAsync(CancellationToken cancellationToken) {
    var state = new StartupPipelineState();
    var signal = new StartupReadySignal();
    var subscriptions = new TcsContributor("subscriptions");
    var clock = new ProbeClock();
    var service = new StartupReadyService(pipelineState: state, signal: signal, contributors: [subscriptions], logger: NullLogger<StartupReadyService>.Instance, timeProvider: clock);

    var started = service.StartedAsync(cancellationToken);

    // Each wait arms its first narration probe as it begins, and the clock never moves, so an armed
    // probe says exactly which wait the service is parked in.
    _ = await clock.NextArmedAsync(cancellationToken);   // parked on the pipeline
    await Assert.That(signal.IsReady).IsFalse()
      .Because("neither the blocking steps nor the contributor have answered yet");

    await _driveAsync(state, new StartupRunPlan([_step("Migrate")]), _completed("Migrate"));
    _ = await clock.NextArmedAsync(cancellationToken);   // past the pipeline, parked on the contributor
    await Assert.That(signal.IsReady).IsFalse()
      .Because("the pipeline drained but the transport has not subscribed — Ready is a composite, "
             + "not the pipeline alone");

    subscriptions.MarkReady();
    await started;
    await Assert.That(signal.IsReady).IsTrue();
    await signal.WaitForReadyAsync(CancellationToken.None);
  }

  [Test]
  public async Task ReadyService_IsInertOnEveryLifecyclePhaseButStartedAsync() {
    // The service hooks IHostedLifecycleService but only acts on StartedAsync — readiness is a
    // composite of the drained pipeline and the contributors, and neither is known before then.
    // The other five phases are deliberately no-ops, and they must stay that way: doing work in
    // StartingAsync would signal ready before the pipeline had run at all.
    var service = new StartupReadyService(pipelineState: new StartupPipelineState(), signal: new StartupReadySignal(), contributors: [], logger: NullLogger<StartupReadyService>.Instance, timeProvider: new ProbeClock());

    await service.StartingAsync(CancellationToken.None);
    await service.StartAsync(CancellationToken.None);
    await service.StoppingAsync(CancellationToken.None);
    await service.StopAsync(CancellationToken.None);
    await service.StoppedAsync(CancellationToken.None);

    await Assert.That(new StartupReadySignal().IsReady).IsFalse()
      .Because("none of these phases may mark readiness — signalling before the pipeline has run "
             + "tells the host a service is serving when nothing has been migrated or subscribed");
  }

  [Test]
  [Timeout(30000)]
  public async Task ReadyService_NarratesWhichBlockingStepIsHoldingItUpAsync(CancellationToken cancellationToken) {
    // While waiting, the service logs what it is waiting ON. A wait that says only "still waiting"
    // leaves an operator to guess which step stalled a deploy, which is the question they have.
    var state = new StartupPipelineState();
    var signal = new StartupReadySignal();
    var logger = new ReadyServiceLog();
    var clock = new ProbeClock();
    var service = new StartupReadyService(pipelineState: state, signal: signal, contributors: [], logger: logger, timeProvider: clock);

    // A plan whose blocking step never completes: the description must name it rather than
    // reporting the generic "the startup pipeline".
    await _driveAsync(state, new StartupRunPlan([_step("Migrate")]));

    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var started = service.StartedAsync(cts.Token);
    await clock.DriveUntilAsync(logger.Logged("Migrate (Pending)"), cancellationToken);
    // The first narration is at the third probe, and the clock moved only as far as this test moved it.
    await Assert.That(logger.First("Migrate (Pending)")).Contains($"after {(service.WaitProbeInterval * 3).TotalSeconds:F0}s")
      .Because("the probes and the elapsed time both run on the injected clock, never on real time");
    await cts.CancelAsync();
    await started;   // a canceled wait returns quietly; it never signals

    await Assert.That(signal.IsReady).IsFalse()
      .Because("an incomplete blocking step must hold readiness — signalling anyway is how a host "
             + "starts serving against a half-migrated schema");
  }

  [Test]
  public async Task ReadyService_WithNoContributors_SignalsOnBlockingDrainAloneAsync() {
    var state = new StartupPipelineState();
    var signal = new StartupReadySignal();
    var service = new StartupReadyService(pipelineState: state, signal: signal, contributors: [], logger: NullLogger<StartupReadyService>.Instance, timeProvider: new ProbeClock());

    await _driveAsync(state, new StartupRunPlan([_step("Migrate")]), _completed("Migrate"));
    await service.StartedAsync(CancellationToken.None);

    await Assert.That(signal.IsReady).IsTrue();
  }

  // ── the workers really are contributors over SubscriptionsReady ────────

  [Test]
  public async Task TransportConsumerWorker_ContributesItsSubscriptionsReadySignalAsync() {
    await using var sp = new ServiceCollection().BuildServiceProvider();
    var options = new TransportConsumerOptions();
    options.Destinations.Add(new Whizbang.Core.Transports.TransportDestination("dest-a"));
    var worker = new TransportConsumerWorker(
      transport: new Whizbang.Core.Transports.InProcessTransport(),
      options: options,
      resilienceOptions: new Whizbang.Core.Resilience.SubscriptionResilienceOptions(),
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      jsonOptions: JsonContextRegistry.CreateCombinedOptions(),
      orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
      metrics: null,
      logger: NullLogger<TransportConsumerWorker>.Instance,
      serviceInstanceProvider: new Whizbang.Core.Observability.ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
      routingOptions: Options.Create(new RoutingOptions()),
      workChannelWriter: new WorkChannelWriter(),
      claimWorkerOptions: Options.Create(new ClaimWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
      eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
      controlClass: Options.Create(new ControlClassOptions()));
    IStartupReadinessContributor contributor = worker;

    await Assert.That(contributor.ContributorName).IsEqualTo("transport-consumer");

    using var cts = new CancellationTokenSource();
    // Read before the worker is started (the host starts it at Accept commands, #1636): its
    // contribution waits for the subscriptions, so it cannot have settled yet.
    var waiting = contributor.WaitForContributorReadyAsync(cts.Token);
    await Assert.That(waiting.IsCompleted).IsFalse()
      .Because("the worker has not subscribed yet, so its contribution must not be settled");

    await worker.StartAsync(cts.Token);
    await waiting.WaitAsync(TimeSpan.FromSeconds(5));

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task ServiceBusConsumerWorker_ContributesItsSubscriptionsReadySignalAsync() {
    await using var sp = new ServiceCollection().BuildServiceProvider();
    var worker = new ServiceBusConsumerWorker(
      transport: new Whizbang.Core.Transports.InProcessTransport(),
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      logger: NullLogger<ServiceBusConsumerWorker>.Instance,
      orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance),
      lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
      envelopeSerializer: new EnvelopeSerializer(),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
      ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
      routingOptions: Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Routing.RoutingOptions()),
      options: new ServiceBusConsumerOptions { Subscriptions = [new TopicSubscription("t", "s")] });
    IStartupReadinessContributor contributor = worker;

    await Assert.That(contributor.ContributorName).IsEqualTo("servicebus-consumer");

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await contributor.WaitForContributorReadyAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// Issue #493: a fail-closed wait must never be a SILENT wait. While the composite is blocked
  /// on a contributor, it says so — naming the contributor — on a backoff.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task StartedAsync_WhileBlockedOnAContributor_NarratesWhatItIsWaitingOnAsync(CancellationToken cancellationToken) {
    var state = new StartupPipelineState();
    await new StartupPipelineRunner(steps: [], observers: [state], dutyElector: NullDutyElector.Instance).RunAsync(cancellationToken);   // pipeline drained
    var slow = new TcsContributor("slow-transport");
    var logger = new ReadyServiceLog();
    var clock = new ProbeClock();
    var service = new StartupReadyService(state, new StartupReadySignal(), [slow], logger, clock);

    var started = service.StartedAsync(cancellationToken);
    await clock.DriveUntilAsync(logger.Logged("slow-transport"), cancellationToken);
    // The first narration is at the third probe, and the clock moved only as far as this test moved it.
    await Assert.That(logger.First("slow-transport")).Contains($"after {(service.WaitProbeInterval * 3).TotalSeconds:F0}s")
      .Because("the probes and the elapsed time both run on the injected clock, never on real time");

    await Assert.That(logger.Entries.Any(e =>
        e.Contains("not ready") && e.Contains("slow-transport"))).IsTrue()
      .Because("a 16-minute hang that logs nothing gives a consumer nothing to bisect against — "
             + "the wait must name what it is waiting on");

    slow.MarkReady();
    await started.WaitAsync(cancellationToken);
  }

  /// <summary>The other silent shape: the pipeline never even started (a host without the
  /// pipeline worker, a gate that never opens). The narration must say THAT, not nothing.</summary>
  [Test]
  [Timeout(30000)]
  public async Task StartedAsync_WhenThePipelineNeverStarted_SaysSoAsync(CancellationToken cancellationToken) {
    var logger = new ReadyServiceLog();
    var clock = new ProbeClock();
    var service = new StartupReadyService(new StartupPipelineState(), new StartupReadySignal(), [], logger, clock);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

    var started = service.StartedAsync(cts.Token);
    await clock.DriveUntilAsync(logger.Logged("no run has started"), cancellationToken);
    // The first narration is at the third probe, and the clock moved only as far as this test moved it.
    await Assert.That(logger.First("no run has started")).Contains($"after {(service.WaitProbeInterval * 3).TotalSeconds:F0}s")
      .Because("the probes and the elapsed time both run on the injected clock, never on real time");
    await cts.CancelAsync();
    try { await started; } catch (OperationCanceledException) { /* fail-closed, as designed */ }

    await Assert.That(logger.Entries.Any(e => e.Contains("no run has started"))).IsTrue()
      .Because("'not started' and 'started but stuck' are different diagnoses; the narration must distinguish them");
  }

  // ── cancellation during startup is a graceful stop, not a crash ────────

  /// <summary>
  /// A host told to stop while startup is still waiting (SIGTERM mid-rollout, a liveness
  /// restart, an operator cancelling a slow boot) must exit gracefully. StartedAsync runs on
  /// IHostedLifecycleService, and Host.StartAsync aborts on the first exception and rethrows —
  /// so propagating the cancellation out of the readiness wait turns an ordinary "we are
  /// shutting down" into an UNHANDLED exception and a non-zero process exit. Under an
  /// orchestrator that reads as a crash and restarts the pod, which cancels the next startup
  /// the same way: a self-sustaining crash loop out of a routine rollout. Readiness must simply
  /// not be signalled — the composite stays fail-closed, and the process leaves quietly.
  /// </summary>
  [Test]
  public async Task ReadyService_CanceledWhileWaiting_ReturnsGracefullyWithoutSignallingAsync() {
    var state = new StartupPipelineState();
    var signal = new StartupReadySignal();
    // Never drained: the wait is still pending when cancellation arrives.
    var service = new StartupReadyService(pipelineState: state, signal: signal, contributors: [], logger: NullLogger<StartupReadyService>.Instance, timeProvider: new ProbeClock());

    using var cts = new CancellationTokenSource();
    var started = service.StartedAsync(cts.Token);
    await cts.CancelAsync();

    await started;

    await Assert.That(started.IsCompletedSuccessfully).IsTrue()
      .Because("cancellation during startup is a graceful stop — rethrowing it crashes the host "
             + "(Host.StartAsync aborts on first exception) and turns a routine rollout into a crash loop");
    await Assert.That(signal.IsReady).IsFalse()
      .Because("the composite is fail-closed: a canceled startup never became ready");
  }

  /// <summary>A contributor that never answers must cancel just as gracefully as the pipeline wait.</summary>
  [Test]
  public async Task ReadyService_CanceledWaitingOnContributor_ReturnsGracefullyAsync() {
    var state = new StartupPipelineState();
    var signal = new StartupReadySignal();
    var stuck = new TcsContributor("subscriptions");
    var service = new StartupReadyService(pipelineState: state, signal: signal, contributors: [stuck], logger: NullLogger<StartupReadyService>.Instance, timeProvider: new ProbeClock());

    await _driveAsync(state, new StartupRunPlan([_step("Migrate")]), _completed("Migrate"));

    using var cts = new CancellationTokenSource();
    var started = service.StartedAsync(cts.Token);
    await cts.CancelAsync();

    await started;

    await Assert.That(started.IsCompletedSuccessfully).IsTrue()
      .Because("the contributor leg must fail closed and quiet, exactly like the pipeline leg");
    await Assert.That(signal.IsReady).IsFalse();
  }

  /// <summary>
  /// A stop while waiting ends the wait; it is not a probe (#2387). The probe delay shares the
  /// stopping token, so on a stop it completes at once, canceled. Counting that as a probe spun
  /// the loop through three "probes" in no time and logged "Startup is not ready after 0s" after the
  /// host had already been told to stop. The contributor here ignores cancellation, as a slow one
  /// can, so only the probe can notice the stop; it answers once anything says "not ready", which
  /// is what turns the old spin into a visible failure instead of a hang.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task ReadyService_StoppedWhileWaiting_DoesNotNarrateTheStopAsAProbeAsync(CancellationToken cancellationToken) {
    var state = new StartupPipelineState();
    var signal = new StartupReadySignal();
    var logger = new ReadyServiceLog();
    var deaf = new CancellationDeafContributor("deaf-transport");
    var service = new StartupReadyService(pipelineState: state, signal: signal, contributors: [deaf], logger: logger, timeProvider: new ProbeClock());
    await _driveAsync(state, new StartupRunPlan([_step("Migrate")]), _completed("Migrate"));
    _ = logger.Logged("not ready").ContinueWith(_ => deaf.Answer(), cancellationToken, TaskContinuationOptions.None, TaskScheduler.Default);

    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var started = service.StartedAsync(cts.Token);
    await cts.CancelAsync();
    await started;

    await Assert.That(logger.Entries.Where(e => e.Contains("not ready", StringComparison.Ordinal))).IsEmpty()
      .Because("the clock never moved, so no probe interval passed: the only thing that happened was the stop");
    await Assert.That(signal.IsReady).IsFalse()
      .Because("a stopped startup never became ready, even if a contributor answers afterwards");
  }

  /// <summary>A contributor whose wait does not observe cancellation; it answers only when told to.</summary>
  private sealed class CancellationDeafContributor(string name) : IStartupReadinessContributor {
    private readonly TaskCompletionSource _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string ContributorName => name;
    public void Answer() => _answered.TrySetResult();
    public Task WaitForContributorReadyAsync(CancellationToken cancellationToken) => _answered.Task;
  }

  /// <summary>Genuine faults must still surface — the graceful path is cancellation ONLY.</summary>
  [Test]
  public async Task ReadyService_ContributorFaults_StillPropagatesAsync() {
    var state = new StartupPipelineState();
    var signal = new StartupReadySignal();
    var faulting = new FaultingContributor("broken");
    var service = new StartupReadyService(pipelineState: state, signal: signal, contributors: [faulting], logger: NullLogger<StartupReadyService>.Instance, timeProvider: new ProbeClock());

    await _driveAsync(state, new StartupRunPlan([_step("Migrate")]), _completed("Migrate"));

    await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.StartedAsync(CancellationToken.None))
      .Because("a broken contributor is a real failure — swallowing it would hide a fail-closed host");
    await Assert.That(signal.IsReady).IsFalse();
  }

  private sealed class FaultingContributor(string name) : IStartupReadinessContributor {
    public string ContributorName => name;
    public Task WaitForContributorReadyAsync(CancellationToken cancellationToken) =>
      Task.FromException(new InvalidOperationException("contributor is broken"));
  }
}
