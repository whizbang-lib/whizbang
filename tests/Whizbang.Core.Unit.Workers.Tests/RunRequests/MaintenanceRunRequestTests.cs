// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.RunRequests;

/// <summary>
/// #3290: a maintenance run request runs the cycle's tasks and steps it names, on the duty holder. "Now" is the next tick
/// without waiting for the interval; the idle gate still decides unless the request passes over it, and a step keeps its
/// own preconditions either way.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#running-maintenance-now</docs>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.RunRequests.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
[Category("Workers")]
[NotInParallel("WhizbangBackgroundServiceTests")]
public sealed class MaintenanceRunRequestTests {
  private static readonly Guid _request = Guid.Parse("03000000-0000-0000-0000-000000000001");
  private static readonly Guid _other = Guid.Parse("03000000-0000-0000-0000-000000000002");
  private static readonly ServiceBacklog _busy = new() { UnprocessedInboxRows = 50_000, ActiveLeasedRows = 12 };

  private static void _steps(IServiceCollection services) {
    services.AddMaintenanceStep<AlphaStep>();
    services.AddMaintenanceStep<BetaStep>();
  }

  [Test]
  public async Task TaskNames_AreTheCyclesTasks_InTheOrderAPassRunsThemAsync() {
    await using var host = new RunRequestHost(_steps);
    await host.SubmitAsync(RunRequestHost.Maintenance(_request));

    await host.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    var row = host.Store.Row(_request);
    await Assert.That(string.Join(",", row.Results.Select(r => r.Name)))
      .IsEqualTo(string.Join(",", [.. MaintenanceWorker.TaskNames, AlphaStep.NAME, BetaStep.NAME]))
      .Because("the names a request may name are exactly what a pass runs, in its order; a drifted list would refuse a real task");
  }

  [Test]
  public async Task ARequestThatPassesOverTheGate_RunsOnlyWhatItNames_WhileTheServiceIsBusyAsync() {
    await using var host = new RunRequestHost(_steps, withHousekeeping: true);
    host.Coordinator.Backlog = _busy;
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, BetaStep.NAME, "operational_retention") with { SkipIdleGate = true });

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(host.Journal.Ran).IsEquivalentTo([BetaStep.NAME]).Because("the steps it does not name do not run");
    var row = host.Store.Row(_request);
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(string.Join(",", row.Results.Select(r => r.Name))).IsEqualTo($"operational_retention,{BetaStep.NAME}");
    await Assert.That(row.Results.All(r => r.Outcome == RunTaskOutcome.Ran)).IsTrue();
  }

  [Test]
  public async Task APassOverTheGate_GivesItsStepsTheOnDemandTriggerAndThePassedOverAdmissionAsync() {
    await using var host = new RunRequestHost(_steps);
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, AlphaStep.NAME) with { SkipIdleGate = true });

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    var context = host.Journal.Contexts.Single();
    await Assert.That(context.Trigger).IsEqualTo(MaintenanceRunTrigger.OnDemand);
    await Assert.That(context.Admission).IsEqualTo(MaintenanceRunAdmission.PassedOver)
      .Because("a step that waits for a settled pass for its heavy, optional work still can");
    await Assert.That(context.Pass).IsEqualTo(0).Because("an on-demand pass is not one of the interval's passes");
  }

  [Test]
  public async Task TheIdleGateHolds_ARequestThatDoesNotPassOverIt_UntilAPassItAdmitsAsync() {
    await using var host = new RunRequestHost(_steps, withHousekeeping: true);
    host.Coordinator.Backlog = _busy;
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, AlphaStep.NAME));

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(host.Journal.Ran).IsEmpty().Because("the gate exists for contention with live work");
    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Pending);
    await Assert.That(host.WorkerLogger.Saw("waits for the idle gate")).IsTrue();

    host.Coordinator.Backlog = new ServiceBacklog();
    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(host.Journal.Ran).IsEquivalentTo([AlphaStep.NAME])
      .Because("once the gate admits a pass, the request runs only what it names");
    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(host.Journal.Contexts.Single().Admission).IsEqualTo(MaintenanceRunAdmission.Settled);
  }

  [Test]
  public async Task AnUnmeasuredBacklog_StillAdmitsTheWaitingRequestAsync() {
    await using var host = new RunRequestHost(_steps, withHousekeeping: true);
    host.Coordinator.Backlog = null;
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, AlphaStep.NAME));

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(host.Journal.Ran).IsEquivalentTo([AlphaStep.NAME]);
  }

  [Test]
  public async Task ABacklogProbeThatFails_IsUnmeasured_AndTheRequestStillRunsAsync() {
    await using var host = new RunRequestHost(s => {
      _steps(s);
      s.AddSingleton<IWorkCoordinator>(new ThrowingBacklogCoordinator());
    }, withHousekeeping: true);
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, AlphaStep.NAME));

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(host.Journal.Ran).IsEquivalentTo([AlphaStep.NAME]);
  }

  [Test]
  public async Task AScheduledPass_ServesAWaitingRequest_WithItsNamedTasksOutcomesAsync() {
    await using var host = new RunRequestHost(_steps, withHousekeeping: true);
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, BetaStep.NAME) with { ReportBack = true });

    await host.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(host.Journal.Ran).IsEquivalentTo([AlphaStep.NAME, BetaStep.NAME]).Because("the scheduled pass runs whole");
    var completed = host.Completions.Single();
    await Assert.That(completed.RequestId).IsEqualTo(_request);
    await Assert.That(completed.Results.Select(r => r.Name)).IsEquivalentTo([BetaStep.NAME])
      .Because("the request reports the tasks it named, not the whole pass");
  }

  [Test]
  public async Task AnUngatedHost_ServesWaitingRequestsOnARequestTickAsync() {
    await using var host = new RunRequestHost(_steps);
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, AlphaStep.NAME));
    await host.SubmitAsync(RunRequestHost.Maintenance(_other));

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(host.Journal.Ran).IsEquivalentTo([AlphaStep.NAME, BetaStep.NAME])
      .Because("one of the requests names everything, so the pass runs everything once");
    await Assert.That(host.Store.Row(_request).Results.Select(r => r.Name)).IsEquivalentTo([AlphaStep.NAME]);
    await Assert.That(host.Store.Row(_other).Results).Count().IsEqualTo(MaintenanceWorker.TaskNames.Count + 2);
  }

  [Test]
  public async Task AFailingStep_IsReportedByName_AndTheRestStillRunAsync() {
    await using var host = new RunRequestHost(s => {
      s.AddMaintenanceStep<FailingStep>();
      s.AddMaintenanceStep<AlphaStep>();
    });
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, FailingStep.NAME, AlphaStep.NAME) with { SkipIdleGate = true });

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(host.Journal.Ran).IsEquivalentTo([FailingStep.NAME, AlphaStep.NAME]);
    var row = host.Store.Row(_request);
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Failed);
    await Assert.That(row.Error).IsEqualTo($"failed: {FailingStep.NAME}");
    await Assert.That(row.Results.Single(r => r.Name == FailingStep.NAME).Detail).IsEqualTo("the failing step failed");
  }

  [Test]
  public async Task AFailingBuiltInTask_IsReportedByNameAsync() {
    await using var host = new RunRequestHost(s => s.AddSingleton<IWorkCoordinator>(new ThrowingMaintenanceCoordinator()));
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, "perform_maintenance") with { SkipIdleGate = true });

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    var result = host.Store.Row(_request).Results.Single();
    await Assert.That(result.Outcome).IsEqualTo(RunTaskOutcome.Failed);
    await Assert.That(result.Detail).IsEqualTo("the maintenance call failed");
  }

  [Test]
  public async Task AHeavyStepItsOwnAdmissionDefers_IsSkipped_NotForcedAsync() {
    await using var host = new RunRequestHost(s => {
      s.AddMaintenanceStep<DeferredHeavyStep>();
      s.AddSingleton<IHeavyWorkAdmission>(new RefusingHeavyAdmission());
      s.Configure<HeavyWorkOptions>(o => o.StartupDeferralPasses = 0);
    });
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, DeferredHeavyStep.NAME) with { SkipIdleGate = true });

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(host.Journal.Ran).IsEmpty().Because("a step's own preconditions are never forced, even past the idle gate");
    var result = host.Store.Row(_request).Results.Single();
    await Assert.That(result.Outcome).IsEqualTo(RunTaskOutcome.Skipped);
    await Assert.That(result.Detail).IsEqualTo(MaintenanceWorker.HEAVY_STEP_PUT_OFF);
  }

  [Test]
  public async Task OnlyTheDutyHolderRuns_ARequestTickElsewhereClaimsNothingAsync() {
    var permit = new Whizbang.Core.RunControl.WhizbangRunPermit();
    await using var host = new RunRequestHost(s => {
      _steps(s);
      s.AddSingleton(permit);
    });
    await host.SubmitAsync(RunRequestHost.Integrity(_request, RunNowActionNames.CHECKPOINT));
    await permit.ChangeAsync(Whizbang.Core.RunControl.RunState.Paused, CancellationToken.None);

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);
    await host.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Pending)
      .Because("an instance whose turn it is not leaves the request for the holder");
    await Assert.That(host.WorkerLogger.Saw("another instance holds the maintainer duty")).IsTrue();
  }

  [Test]
  public async Task ARequestThatPassesOverTheGate_NamingNothing_RunsEveryTaskAndStep_OnTheSystemClockAsync() {
    await using var host = new RunRequestHost(_steps, withClock: false);
    await host.SubmitAsync(RunRequestHost.Maintenance(_request) with { SkipIdleGate = true });

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(host.Journal.Ran).IsEquivalentTo([AlphaStep.NAME, BetaStep.NAME]);
    await Assert.That(host.Store.Row(_request).Results).Count().IsEqualTo(MaintenanceWorker.TaskNames.Count + 2);
  }

  [Test]
  public async Task AWaitingRequestTheClaimCannotTake_RunsNothingAsync() {
    var store = new InMemoryRunRequestStore();
    await using var host = new RunRequestHost(_steps, store: store);
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, AlphaStep.NAME));
    store.FailClaims = true;

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(host.Journal.Ran).IsEmpty().Because("the claim failed, so no pass runs for a request it did not take");
    await Assert.That(store.Row(_request).Status).IsEqualTo(RunRequestStatus.Pending);
  }

  [Test]
  public async Task ARequestTick_WithNoWaitingRequest_AsksNoGateAsync() {
    await using var host = new RunRequestHost(_steps, withHousekeeping: true);
    host.Coordinator.Backlog = _busy;

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(host.WorkerLogger.Saw("waits for the idle gate")).IsFalse();
    await Assert.That(host.Journal.Ran).IsEmpty();
  }

  [Test]
  public async Task ARequestTick_WithoutTheRunRequestServices_DoesNothingAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(new BacklogCoordinator());
    await using var provider = services.BuildServiceProvider();
    var worker = new MaintenanceWorker(provider.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(new MaintenanceWorkerOptions()), new EntryLogger<MaintenanceWorker>());
    var completed = 0;
    worker.RequestTickCompleted += () => completed++;

    await worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(completed).IsEqualTo(1).Because("the tick still signals that it ended");
  }

  [Test]
  [Timeout(60_000)]
  public async Task ARequestedTick_WakesTheWait_AndTheIntervalsTickStillComesOnTimeAsync(CancellationToken cancellationToken) {
    var interval = new TaskCompletionSource();
    var reachedWait = new TaskCompletionSource();
    var secondWait = new TaskCompletionSource();
    var delays = 0;
    await using var host = new RunRequestHost(_steps);
    var worker = new MaintenanceWorker(host.Provider.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 10, FirstPassJitter = 0 }),
      host.WorkerLogger) {
      DelayAsync = (_, ct) => {
        delays++;
        if (delays == 1) {
          reachedWait.TrySetResult();
          return interval.Task.WaitAsync(ct);
        }
        secondWait.TrySetResult();
        return new TaskCompletionSource().Task.WaitAsync(ct);
      },
    };
    var requestTick = new TaskCompletionSource();
    worker.RequestTickCompleted += () => requestTick.TrySetResult();
    using var stop = new CancellationTokenSource();
    await worker.StartAsync(stop.Token);
    // The first tick runs at start; the request is recorded once the loop waits on the interval.
    await reachedWait.Task.WaitAsync(cancellationToken);
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, AlphaStep.NAME) with { SkipIdleGate = true });

    worker.RequestImmediateTick();
    await requestTick.Task.WaitAsync(cancellationToken);

    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Done)
      .Because("the request ran on the request tick, without waiting for the interval");
    await Assert.That(delays).IsEqualTo(1).Because("the request tick did not restart the interval's wait");
    interval.SetResult();
    await secondWait.Task.WaitAsync(cancellationToken);
    await Assert.That(delays).IsEqualTo(2).Because("the interval's tick still came, and the loop waited again after it");
    await stop.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(60_000)]
  public async Task TheRunRequestDoorbell_OnTheSignalBus_WakesTheWorkerAsync(CancellationToken cancellationToken) {
    var bus = new SignalBus([], []);
    var reachedWait = new TaskCompletionSource();
    await using var host = new RunRequestHost(s => {
      _steps(s);
      s.AddSingleton<ISignalBus>(bus);
    });
    var worker = new MaintenanceWorker(host.Provider.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 10, FirstPassJitter = 0 }),
      host.WorkerLogger) {
      DelayAsync = (_, ct) => {
        reachedWait.TrySetResult();
        return new TaskCompletionSource().Task.WaitAsync(ct);
      },
    };
    var requestTick = new TaskCompletionSource();
    worker.RequestTickCompleted += () => requestTick.TrySetResult();
    using var stop = new CancellationTokenSource();
    await worker.StartAsync(stop.Token);
    await reachedWait.Task.WaitAsync(cancellationToken);
    await host.Store.SubmitAsync(RunRequestHost.Integrity(_request, RunNowActionNames.CHECKPOINT) with { RequestId = _request },
      RunRequestHost.Start, CancellationToken.None);

    await ((ISignalSink)bus).ReceiveAsync(new RunRequestSubmittedSignal(), CancellationToken.None);
    await requestTick.Task.WaitAsync(cancellationToken);

    await Assert.That(host.Store.Row(_request).Status).IsNotEqualTo(RunRequestStatus.Pending)
      .Because("the doorbell woke the worker, which claimed the request on its request tick");
    await stop.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(60_000)]
  public async Task ARequestTickThatFails_IsLogged_AndTheLoopGoesOnAsync(CancellationToken cancellationToken) {
    var reachedWait = new TaskCompletionSource();
    await using var host = new RunRequestHost(s => s.AddScoped<IWorkCoordinator>(_ => throw new InvalidOperationException("no coordinator")));
    var worker = new MaintenanceWorker(host.Provider.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 10, FirstPassJitter = 0 }),
      host.WorkerLogger) {
      DelayAsync = (_, ct) => {
        reachedWait.TrySetResult();
        return new TaskCompletionSource().Task.WaitAsync(ct);
      },
    };
    using var ticked = new SemaphoreSlim(0);
    worker.RequestTickCompleted += () => ticked.Release();
    using var stop = new CancellationTokenSource();
    await worker.StartAsync(stop.Token);
    await reachedWait.Task.WaitAsync(cancellationToken);
    await host.Store.SubmitAsync(RunRequestHost.Maintenance(_request) with { SkipIdleGate = true }, RunRequestHost.Start, CancellationToken.None);
    await host.Store.SubmitAsync(RunRequestHost.Maintenance(_other) with { WaitsForIdleGate = true }, RunRequestHost.Start, CancellationToken.None);

    worker.RequestImmediateTick();
    await ticked.WaitAsync(cancellationToken);
    worker.RequestImmediateTick();
    await ticked.WaitAsync(cancellationToken);

    await Assert.That(host.WorkerLogger.Saw("A run-request tick failed")).IsTrue()
      .Because("the waiting request's pass could not be built; the tick fails, is logged, and the loop takes the next one");
    var failed = host.Store.Row(_request);
    await Assert.That(failed.Status).IsEqualTo(RunRequestStatus.Failed)
      .Because("a request whose pass cannot start fails as a whole instead of being reclaimed forever");
    await Assert.That(failed.Results.Single().Name).IsEqualTo(RunRequestKinds.MAINTENANCE);
    await stop.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  private sealed class ThrowingBacklogCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public ValueTask<ServiceBacklog?> CountServiceBacklogAsync(CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException("the backlog probe failed");
  }

  private sealed class ThrowingMaintenanceCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException("the maintenance call failed");
  }
}
