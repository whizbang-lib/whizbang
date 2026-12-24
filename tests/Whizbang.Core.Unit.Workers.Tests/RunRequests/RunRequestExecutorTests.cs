// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.RunRequests;

/// <summary>
/// #3290: the duty holder runs each claimed request: exactly the names it names, each isolated (a failing task is
/// recorded by name and the rest still run), its outcome on the row, the lease renewed after each task, and the
/// completion event published only when the request asked for it, carrying every task's outcome.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
/// <code-under-test>src/Whizbang.Core/RunRequests/RunRequestExecutor.cs</code-under-test>
[Category("Workers")]
public sealed class RunRequestExecutorTests {
  private static readonly Guid _request = Guid.Parse("02000000-0000-0000-0000-000000000001");
  private static readonly Guid _other = Guid.Parse("02000000-0000-0000-0000-000000000002");

  private static Action<IServiceCollection> _actions(List<string> ran) => services => {
    services.AddRunNowAction(RunRequestKinds.INTEGRITY, "first", c => {
      ran.Add("first");
      return Task.FromResult(RunNowActionResult.Ran("did the first"));
    });
    services.AddRunNowAction(RunRequestKinds.INTEGRITY, "second", c => {
      ran.Add("second");
      throw new InvalidOperationException("the second broke");
    });
    services.AddRunNowAction(RunRequestKinds.INTEGRITY, "third", c => {
      ran.Add("third");
      return Task.FromResult(RunNowActionResult.Skipped("third is off"));
    });
    services.AddRunNowAction(RunRequestKinds.INTEGRITY, "never", c => {
      ran.Add("never");
      return Task.FromResult(RunNowActionResult.Ran());
    });
  };

  [Test]
  public async Task ARequest_RunsExactlyWhatItNames_AndRecordsEachTasksOutcomeAsync() {
    var ran = new List<string>();
    await using var host = new RunRequestHost(_actions(ran));
    await host.SubmitAsync(RunRequestHost.Integrity(_request, "third", "first"));

    var count = await host.RunPendingAsync();

    await Assert.That(count).IsEqualTo(1);
    await Assert.That(ran).IsEquivalentTo(["first", "third"]).Because("it runs what it names, and nothing it does not");
    var row = host.Store.Row(_request);
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Done).Because("a task skipped by its own precondition is not a failure");
    await Assert.That(row.Results.Select(r => (r.Name, r.Outcome, r.Detail)))
      .IsEquivalentTo([("first", RunTaskOutcome.Ran, (string?)"did the first"), ("third", RunTaskOutcome.Skipped, "third is off")]);
    await Assert.That(row.ClaimedBy).IsEqualTo(host.InstanceId);
    await Assert.That(row.CompletedAt).IsEqualTo(RunRequestHost.Start);
    await Assert.That(host.Store.Renewals).IsEqualTo(2).Because("the lease is renewed after each task");
  }

  [Test]
  public async Task AFailingTask_IsReportedByName_AndTheRestStillRunAsync() {
    var ran = new List<string>();
    await using var host = new RunRequestHost(_actions(ran));
    await host.SubmitAsync(RunRequestHost.Integrity(_request, "first", "second", "third"));

    await host.RunPendingAsync();

    await Assert.That(ran).IsEquivalentTo(["first", "second", "third"]);
    var row = host.Store.Row(_request);
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Failed);
    await Assert.That(row.Error).IsEqualTo("failed: second");
    var second = row.Results.Single(r => r.Name == "second");
    await Assert.That(second.Outcome).IsEqualTo(RunTaskOutcome.Failed);
    await Assert.That(second.Detail).IsEqualTo("the second broke");
    await Assert.That(host.ExecutorLogger.Saw("task 'second' failed")).IsTrue();
  }

  [Test]
  public async Task ARequestThatAsksForIt_PublishesItsCompletion_WithEveryTasksOutcomeAsync() {
    await using var host = new RunRequestHost(_actions([]));
    await host.SubmitAsync(RunRequestHost.Integrity(_request, "first", "second") with { ReportBack = true });
    await host.SubmitAsync(RunRequestHost.Integrity(_other, "third"));

    await host.RunPendingAsync();

    var completed = host.Completions.Single();
    await Assert.That(completed.RequestId).IsEqualTo(_request).Because("only the request that asked for it reports back");
    await Assert.That(completed.Kind).IsEqualTo(RunRequestKinds.INTEGRITY);
    await Assert.That(completed.Status).IsEqualTo(RunRequestStatus.Failed);
    await Assert.That(completed.Results.Select(r => r.Name)).IsEquivalentTo(["first", "second"]);
    await Assert.That(completed.ServiceName).IsEqualTo("run-request-service");
    await Assert.That(completed.CompletedAt).IsEqualTo(RunRequestHost.Start);
  }

  [Test]
  public async Task CoalescedRequests_EndWithTheOneTheyJoined_AndEachReportsBackUnderItsOwnIdAsync() {
    var ran = new List<string>();
    await using var host = new RunRequestHost(_actions(ran));
    await host.SubmitAsync(RunRequestHost.Integrity(_request, "first") with { ReportBack = true });
    await host.SubmitAsync(RunRequestHost.Integrity(_other, "first") with { ReportBack = true });

    await host.RunPendingAsync();

    await Assert.That(ran).IsEquivalentTo(["first"]).Because("duplicate requests coalesce instead of running twice");
    await Assert.That(host.Store.Row(_other).Status).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(host.Store.Row(_other).Results.Single().Name).IsEqualTo("first");
    await Assert.That(host.Completions.Select(c => c.RequestId)).IsEquivalentTo([_request, _other]);
    await Assert.That(host.ExecutorLogger.Saw("1 coalesced request(s) ended with it")).IsTrue();
  }

  [Test]
  public async Task AHolderThatDiesMidRun_HasItsRequestReclaimedOnceTheLeaseLapses_AndItsLateOutcomeIsDroppedAsync() {
    var ran = new List<string>();
    var store = new InMemoryRunRequestStore();
    await using var dead = new RunRequestHost(_actions(ran), store: store, instanceId: Guid.Parse("0d000000-0000-0000-0000-0000000000dd"));
    await using var live = new RunRequestHost(_actions(ran), store: store);
    await live.SubmitAsync(RunRequestHost.Integrity(_request, "first"));
    var claimed = await store.ClaimAsync(new RunRequestClaim(dead.InstanceId, Whizbang.Core.Startup.StartupDuties.MAINTAINER, false,
      RunRequestHost.Start, TimeSpan.FromMinutes(15), 10), CancellationToken.None);
    await Assert.That(claimed).Count().IsEqualTo(1);

    await Assert.That(await live.RunPendingAsync()).IsEqualTo(0).Because("inside the lease the claim still holds");
    live.Clock.Advance(TimeSpan.FromMinutes(16));
    await Assert.That(await live.RunPendingAsync()).IsEqualTo(1).Because("past the lease the request is reclaimed");

    var row = store.Row(_request);
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(row.ClaimedBy).IsEqualTo(live.InstanceId);
    var late = await store.CompleteAsync(new RunRequestCompletion(_request, dead.InstanceId, RunRequestStatus.Failed, [], "late",
      RunRequestHost.Start), CancellationToken.None);
    await Assert.That(late).IsEmpty().Because("the dead holder's outcome is not the one recorded");
  }

  [Test]
  public async Task ALeaseLostMidRun_IsLogged_AndTheOutcomeIsNotRecordedAsync() {
    var store = new InMemoryRunRequestStore();
    var stealer = Guid.Parse("0e000000-0000-0000-0000-0000000000ee");
    RunRequestHost? hostRef = null;
    await using var host = new RunRequestHost(s => s.AddRunNowAction(RunRequestKinds.INTEGRITY, "slow", async c => {
      // While this task runs, the lease lapses and another instance reclaims the request.
      hostRef!.Clock.Advance(TimeSpan.FromMinutes(20));
      await store.ClaimAsync(new RunRequestClaim(stealer, Whizbang.Core.Startup.StartupDuties.MAINTAINER, false, hostRef.Clock.GetUtcNow(),
        TimeSpan.FromMinutes(15), 10), CancellationToken.None);
      return RunNowActionResult.Ran();
    }), store: store);
    hostRef = host;
    await host.SubmitAsync(RunRequestHost.Integrity(_request, "slow"));

    await host.RunPendingAsync();

    await Assert.That(store.Row(_request).ClaimedBy).IsEqualTo(stealer);
    await Assert.That(store.Row(_request).Status).IsEqualTo(RunRequestStatus.Running);
    await Assert.That(host.ExecutorLogger.Saw("no longer holds its claim")).IsTrue();
  }

  [Test]
  public async Task AnActionThisHostDoesNotRegister_IsRecordedRefused_AndANameEveryTaskRefusesRefusesTheRequestAsync() {
    await using var host = new RunRequestHost(_actions([]));
    // Recorded by an instance that registers a check this one does not (a mixed-version fleet).
    await host.Store.SubmitAsync(RunRequestHost.Integrity(_request, "elsewhere-only"), RunRequestHost.Start, CancellationToken.None);

    await host.RunPendingAsync();

    var row = host.Store.Row(_request);
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(row.Results.Single().Detail!).Contains("no integrity named 'elsewhere-only' is registered in this host");
  }

  [Test]
  public async Task AMaintenanceRequest_WithNoMaintenanceWorker_IsRefusedAsync() {
    var services = new ServiceCollection();
    var store = new InMemoryRunRequestStore();
    services.AddSingleton<IRunRequestStore>(store);
    services.AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(new FixedInstance(Guid.Parse("0f000000-0000-0000-0000-0000000000ff")));
    services.AddWhizbangRunRequests();
    await using var provider = services.BuildServiceProvider();
    await store.SubmitAsync(RunRequestHost.Maintenance(_request) with { SkipIdleGate = true }, RunRequestHost.Start, CancellationToken.None);

    await using var scope = provider.CreateAsyncScope();
    await provider.GetRequiredService<RunRequestExecutor>().RunPendingAsync(scope.ServiceProvider, CancellationToken.None);

    await Assert.That(store.Row(_request).Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(store.Row(_request).Results.Single().Detail!).Contains("no maintenance worker is registered");
  }

  [Test]
  public async Task StoreFailures_AreLogged_AndNeverFailTheTickAsync() {
    var store = new InMemoryRunRequestStore();
    await using var host = new RunRequestHost(_actions([]), store: store);
    await host.SubmitAsync(RunRequestHost.Integrity(_request, "first"));

    store.FailClaims = true;
    await Assert.That(await host.RunPendingAsync()).IsEqualTo(0);
    store.FailClaims = false;
    store.FailRenewals = true;
    store.FailCompletions = true;
    await host.RunPendingAsync();
    store.FailReads = true;
    await using var scope = host.Provider.CreateAsyncScope();
    var waiting = await host.Executor.AnyWaitingForIdleGateAsync(scope.ServiceProvider, CancellationToken.None);

    await Assert.That(waiting).IsFalse();
    await Assert.That(host.ExecutorLogger.Saw("failed during claim")).IsTrue();
    await Assert.That(host.ExecutorLogger.Saw("failed during lease renewal")).IsTrue();
    await Assert.That(host.ExecutorLogger.Saw("failed during completion")).IsTrue();
    await Assert.That(host.ExecutorLogger.Saw("failed during read")).IsTrue();
    await Assert.That(store.Row(_request).Status).IsEqualTo(RunRequestStatus.Running)
      .Because("an outcome that could not be recorded leaves the request to be reclaimed after its lease");
  }

  [Test]
  public async Task ACompletionThatCannotBePublished_IsLogged_AndTheOutcomeStaysOnTheRowAsync() {
    await using var host = new RunRequestHost(_actions([]), publishFails: true);
    await host.SubmitAsync(RunRequestHost.Integrity(_request, "first") with { ReportBack = true });

    await host.RunPendingAsync();

    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(host.ExecutorLogger.Saw("the completion event could not be published")).IsTrue();
  }

  [Test]
  public async Task WithNoDispatcher_TheCompletionIsLoggedAsNotPublishedAsync() {
    var services = new ServiceCollection();
    var logger = new EntryLogger<RunRequestExecutor>();
    await using var provider = services.BuildServiceProvider();

    await RunRequestExecutor.ReportAsync(provider,
      new RunRequest { RequestId = _request, Kind = RunRequestKinds.WORKER, TargetRole = "maintainer", Status = RunRequestStatus.Done }, logger);

    await Assert.That(logger.Saw("could not be published")).IsTrue();
  }

  [Test]
  public async Task ACompletionWithNoEndTimeOrInstance_IsStampedNow_WithNoServiceNameAsync() {
    var dispatcher = new Whizbang.Core.Tests.Perspectives.RebuildEventDispatcherDouble();
    var services = new ServiceCollection();
    services.AddSingleton<IDispatcher>(dispatcher);
    await using var provider = services.BuildServiceProvider();
    var before = DateTimeOffset.UtcNow; // review-checks:allow the test covers the fallback to the system clock when no TimeProvider is registered; it asserts only that the stamp is not earlier than the call

    await RunRequestExecutor.ReportAsync(provider,
      new RunRequest { RequestId = _request, Kind = RunRequestKinds.WORKER, TargetRole = "maintainer", Status = RunRequestStatus.Done },
      new EntryLogger<RunRequestExecutor>());

    var completed = dispatcher.Published.OfType<RunRequestCompleted>().Single();
    await Assert.That(completed.ServiceName).IsNull();
    await Assert.That(completed.CompletedAt).IsGreaterThanOrEqualTo(before);
  }

  [Test]
  public async Task OnAHostWithNoClock_ARequestRunsOnTheSystemClockAsync() {
    var ran = new List<string>();
    await using var host = new RunRequestHost(_actions(ran), withClock: false);
    await host.SubmitAsync(RunRequestHost.Integrity(_request, "first"));

    await host.RunPendingAsync();

    await Assert.That(ran).IsEquivalentTo(["first"]);
    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Done);
  }

  [Test]
  public async Task WhileTheRunPermitIsClosed_TheExecutorClaimsNothing_EvenCalledDirectlyAsync() {
    var permit = new Whizbang.Core.RunControl.WhizbangRunPermit();
    var ran = new List<string>();
    await using var host = new RunRequestHost(s => {
      _actions(ran)(s);
      s.AddSingleton(permit);
    });
    await host.SubmitAsync(RunRequestHost.Integrity(_request, "first"));
    await permit.ChangeAsync(Whizbang.Core.RunControl.RunState.Paused, CancellationToken.None);

    await Assert.That(await host.RunPendingAsync()).IsEqualTo(0);
    await using var scope = host.Provider.CreateAsyncScope();
    await Assert.That(await host.Executor.ClaimWaitingForIdleGateAsync(scope.ServiceProvider, CancellationToken.None)).IsEmpty();

    await Assert.That(ran).IsEmpty().Because("a paused, stood-down or stopping instance takes no work, whoever calls the claim");
    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Pending);
  }

  [Test]
  public async Task WithNoStoreOrNoInstance_NothingIsClaimedAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangRunRequests();
    await using var provider = services.BuildServiceProvider();
    var executor = provider.GetRequiredService<RunRequestExecutor>();

    await Assert.That(await executor.RunPendingAsync(provider, CancellationToken.None)).IsEqualTo(0);
    await Assert.That(await executor.AnyWaitingForIdleGateAsync(provider, CancellationToken.None)).IsFalse();
    await Assert.That(await executor.ClaimWaitingForIdleGateAsync(provider, CancellationToken.None)).IsEmpty();
  }

  [Test]
  public async Task ResultsFor_KeepsTheNamedOutcomes_AndRecordsANameThePassDidNotRunAsSkippedAsync() {
    IReadOnlyList<RunTaskResult> pass = [new("a", RunTaskOutcome.Ran, 1), new("b", RunTaskOutcome.Ran, 2)];
    var all = new RunRequest { RequestId = _request, Kind = "maintenance", TargetRole = "maintainer" };
    var named = all with { Targets = ["b", "gone"] };

    await Assert.That(RunRequestExecutor.ResultsFor(all, pass)).IsSameReferenceAs(pass);
    var results = RunRequestExecutor.ResultsFor(named, pass);
    await Assert.That(results.Select(r => (r.Name, r.Outcome))).IsEquivalentTo([("b", RunTaskOutcome.Ran), ("gone", RunTaskOutcome.Skipped)]);
  }

  [Test]
  public async Task StatusOf_IsFailedForAnyFailure_RefusedWhenEveryTaskRefused_AndDoneOtherwiseAsync() {
    await Assert.That(RunRequestExecutor.StatusOf([])).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(RunRequestExecutor.StatusOf([new("a", RunTaskOutcome.Refused, 0)])).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(RunRequestExecutor.StatusOf([new("a", RunTaskOutcome.Refused, 0), new("b", RunTaskOutcome.Ran, 0)]))
      .IsEqualTo(RunRequestStatus.Done);
    await Assert.That(RunRequestExecutor.StatusOf([new("a", RunTaskOutcome.Ran, 0), new("b", RunTaskOutcome.Failed, 0)]))
      .IsEqualTo(RunRequestStatus.Failed);
  }

  [Test]
  public async Task TheTickStep_RunsThePendingRequests_UnderItsNameAsync() {
    var ran = new List<string>();
    await using var host = new RunRequestHost(_actions(ran));
    await host.SubmitAsync(RunRequestHost.Integrity(_request, "first"));
    await using var scope = host.Provider.CreateAsyncScope();
    var step = scope.ServiceProvider.GetServices<IMaintenanceTickStep>().OfType<RunRequestTickStep>().Single();

    await step.RunTickAsync(new MaintenanceTickContext { Services = scope.ServiceProvider, StartedAt = RunRequestHost.Start });

    await Assert.That(step.Name).IsEqualTo("run-requests");
    await Assert.That(ran).IsEquivalentTo(["first"]);
    await Assert.That(() => step.RunTickAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ATaskThatTimesOutOnItsOwn_IsAFailure_ButShutdownStopsTheRequestAsync() {
    using var shutdown = new CancellationTokenSource();
    await using var host = new RunRequestHost(s => {
      s.AddRunNowAction(RunRequestKinds.INTEGRITY, "own-timeout", _ => throw new OperationCanceledException("its own timeout"));
      s.AddRunNowAction(RunRequestKinds.INTEGRITY, "at-shutdown", _ => {
        shutdown.Cancel();
        throw new OperationCanceledException(shutdown.Token);
      });
    });
    await host.SubmitAsync(RunRequestHost.Integrity(_request, "own-timeout"));
    await host.RunPendingAsync();
    await host.SubmitAsync(RunRequestHost.Integrity(_other, "at-shutdown"));

    await using var scope = host.Provider.CreateAsyncScope();
    await Assert.That(() => host.Executor.RunPendingAsync(scope.ServiceProvider, shutdown.Token)).Throws<OperationCanceledException>();
    await Assert.That(host.Store.Row(_request).Results.Single().Outcome).IsEqualTo(RunTaskOutcome.Failed);
    await Assert.That(host.Store.Row(_other).Status).IsEqualTo(RunRequestStatus.Running)
      .Because("shutdown leaves the request claimed, and another instance reclaims it after the lease");
  }

  [Test]
  public async Task TheExecutor_RefusesNullsAsync() {
    await using var host = new RunRequestHost();

    await Assert.That(() => new RunRequestExecutor(null!, host.ExecutorLogger)).Throws<ArgumentNullException>();
    await Assert.That(() => new RunRequestExecutor(Microsoft.Extensions.Options.Options.Create(new RunRequestOptions()), null!))
      .Throws<ArgumentNullException>();
    await Assert.That(() => host.Executor.RunPendingAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => host.Executor.AnyWaitingForIdleGateAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => (Task)host.Executor.ClaimWaitingForIdleGateAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => host.Executor.CompleteMaintenanceAsync(null!, [], [], CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => host.Executor.CompleteMaintenanceAsync(host.Provider, null!, [], CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => host.Executor.CompleteMaintenanceAsync(host.Provider, [], null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }
}
