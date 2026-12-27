// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Serialization;
using Whizbang.Core.Tests.Startup;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Core.Tests.RunRequests;

/// <summary>
/// #3344: a run request holds no maintenance lane slot of its own. The tick claims and runs it from a plain scope, and
/// what it runs borrows the slot it needs: an integrity check or worker pass through its worker, a maintenance request for
/// its tasks. Run inside the tick's heavy slot, a check that borrows a heavy slot waited for the slot its own request held,
/// for the lane's whole ten-minute bound, and always failed.
/// </summary>
/// <remarks>
/// The lane is the real one with the real slot rules, at its default size unless a test says otherwise. A borrow that
/// would have to wait fails at once (<see cref="WatchedMaintenanceLane"/>).
/// </remarks>
/// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.RunRequests.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/RunRequests/RunRequestExecutor.cs</code-under-test>
[Category("Workers")]
[NotInParallel("WhizbangBackgroundServiceTests")]
public sealed class RunRequestLaneTests {
  private const string MAINTENANCE_BORROW = "Heavy MaintenanceWorker";
  // Never opened: the slots hand out connections nothing opens.
  private const string UNOPENED = "Host=127.0.0.1;Port=1;Username=lane;Password=lane;Database=lane";
  private static readonly Guid _request = Guid.Parse("03440000-0000-0000-0000-000000000001");
  private static readonly Guid _origin = Guid.Parse("03440000-0000-0000-0000-0000000000a0");
  private static readonly ServiceBacklog _busy = new() { UnprocessedInboxRows = 50_000, ActiveLeasedRows = 12 };

  /// <summary>Which tick takes the request.</summary>
  public enum Tick {
    /// <summary>The tick a recorded request wakes the worker for.</summary>
    Request,
    /// <summary>The interval's own tick.</summary>
    Interval,
  }

  // Every framework action that borrows a slot, and its borrow. TheActionsThatBorrowASlot_AreTheOnesListedHereAsync
  // holds the list to the registered actions.
  private static readonly (string Kind, string Name, string Borrow)[] _borrowers = [
    (RunRequestKinds.INTEGRITY, RunNowActionNames.CHECKPOINT, "Light IntegrityCheckpointWorker"),
    (RunRequestKinds.INTEGRITY, RunNowActionNames.DEEP_AUDIT, "Heavy IntegrityAuditWorker.Audit"),
    (RunRequestKinds.INTEGRITY, RunNowActionNames.FULL_HISTORY_COMPARE, "Heavy IntegrityAuditWorker.Audit"),
    (RunRequestKinds.INTEGRITY, RunNowActionNames.SEAL_RECHECK, "Heavy IntegrityAuditWorker.SealRecheck"),
    (RunRequestKinds.INTEGRITY, RunNowActionNames.LEDGER_RECHECK, "Heavy IntegrityLedgerRecheckWorker"),
    (RunRequestKinds.INTEGRITY, RunNowActionNames.REPAIR_DRAIN, "Light RepairDrainWorker"),
    (RunRequestKinds.INTEGRITY, RunNowActionNames.INTEGRITY_DELIVERY, "Light IntegrityDeliveryWorker"),
    (RunRequestKinds.INTEGRITY, RunNowActionNames.ORIGIN_REATTRIBUTION, "Heavy OriginReattributionWorker"),
    (RunRequestKinds.WORKER, RunNowActionNames.SUBSCRIPTION_BACKFILL, "Heavy SubscriptionBackfillWorker"),
  ];

  /// <summary>Every borrowing action, on both kinds of tick, on the default lane and on a lane of one slot.</summary>
  public static IEnumerable<Func<(string Kind, string Name, string Borrow, Tick Tick, int Size)>> BorrowingActions() =>
    from action in _borrowers
    from tick in Enum.GetValues<Tick>()
    from size in new[] { new ConnectionLaneOptions().MaintenanceSize, 1 }
    select (Func<(string, string, string, Tick, int)>)(() => (action.Kind, action.Name, action.Borrow, tick, size));

  [Test]
  [MethodDataSource(nameof(BorrowingActions))]
  public async Task ARequestForAnActionThatBorrowsASlot_RunsToItsEndAsync(string kind, string name, string borrow, Tick tick, int size) {
    await using var lane = _lane(size);
    await using var host = _host(lane, _everyWorker);
    await host.SubmitAsync(new RunRequestSubmission { RequestId = _request, Kind = kind, Targets = [name] });

    await _tickAsync(host, tick);

    await Assert.That(lane.Waits).IsEmpty().Because("the request holds no slot, so the slot its action asks for is free");
    await Assert.That(lane.Borrows).Contains(borrow).Because("the action's worker ran on the slot it takes");
    var row = host.Store.Row(_request);
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(row.Results.Single().Outcome).IsEqualTo(RunTaskOutcome.Ran);
    await Assert.That(lane.Held).IsEmpty();
  }

  [Test]
  public async Task TheActionsThatBorrowASlot_AreTheOnesListedHereAsync() {
    await using var lane = _lane();
    await using var host = _host(lane, _everyWorker);
    var borrowing = new List<string>();
    await using var scope = host.Provider.CreateAsyncScope();
    foreach (var action in scope.ServiceProvider.GetServices<IRunNowAction>()) {
      var before = lane.Borrows.Count;
      await action.RunAsync(new RunNowActionContext(scope.ServiceProvider,
        new RunRequest { RequestId = _request, Kind = action.Kind, TargetRole = "maintainer", Targets = [action.Name] },
        RunRequestHost.Start, CancellationToken.None));
      if (lane.Borrows.Count > before) {
        borrowing.Add($"{action.Kind} {action.Name}: {string.Join(", ", lane.Borrows.Skip(before))}");
      }
    }

    await Assert.That(borrowing).IsEquivalentTo(_borrowers.Select(b => $"{b.Kind} {b.Name}: {b.Borrow}"))
      .Because("an action that starts to borrow a slot is added to the list, so both ticks are tested with it");
  }

  [Test]
  [Arguments(Tick.Request)]
  [Arguments(Tick.Interval)]
  public async Task ARequestIsClaimed_WithNoSlotHeldAsync(Tick tick) {
    await using var lane = _lane();
    await using var host = _host(lane);
    var heldAtClaims = new List<string>();
    host.Store.Claiming = claim => {
      if (!claim.WaitingForIdleGate) {
        heldAtClaims.Add(string.Join(", ", lane.Held));
      }
    };

    await _tickAsync(host, tick);

    await Assert.That(heldAtClaims).IsEquivalentTo([string.Empty])
      .Because("the requests that run at once are claimed once a tick, before the tick borrows its slot");
  }

  [Test]
  [Arguments(Tick.Request)]
  [Arguments(Tick.Interval)]
  public async Task AMaintenanceRequestThatPassesOverTheGate_RunsItsTasksOnAHeavySlotOfItsOwnAsync(Tick tick) {
    await using var lane = _lane();
    await using var host = _host(lane, withHousekeeping: true);
    host.Coordinator.Backlog = _busy;
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, LaneStep.NAME) with { SkipIdleGate = true });

    await _tickAsync(host, tick);

    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(host.Provider.GetRequiredService<LaneStepRuns>().Seen).IsEquivalentTo([(true, MAINTENANCE_BORROW)])
      .Because("the tasks' data access is bound to the heavy slot the request borrowed");
    await Assert.That(lane.Waits).IsEmpty();
    await Assert.That(lane.Borrows).IsEquivalentTo(tick == Tick.Request ? [MAINTENANCE_BORROW] : new[] { MAINTENANCE_BORROW, MAINTENANCE_BORROW })
      .Because("the request returns its slot before the interval's tick borrows one");
  }

  [Test]
  [Arguments(Tick.Request)]
  [Arguments(Tick.Interval)]
  public async Task ARequestThatWaitsForTheGate_RunsOnTheAdmittedPassesOwnSlotAsync(Tick tick) {
    await using var lane = _lane();
    await using var host = _host(lane, withHousekeeping: true);
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, LaneStep.NAME));

    await _tickAsync(host, tick);

    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(host.Provider.GetRequiredService<LaneStepRuns>().Seen).IsEquivalentTo([(true, MAINTENANCE_BORROW)]);
    await Assert.That(lane.Borrows).IsEquivalentTo([MAINTENANCE_BORROW]).Because("the pass serves the request on the one slot it holds");
  }

  [Test]
  public async Task ARequestTick_WithNoRequestWaitingForTheGate_BorrowsNoSlotAsync() {
    await using var lane = _lane();
    await using var host = _host(lane);

    await host.Worker.RunRequestedTickAsync(CancellationToken.None);

    await Assert.That(lane.Borrows).IsEmpty().Because("a slot nothing needs would only keep the integrity workers waiting");
  }

  [Test]
  public async Task AMaintenanceRequestThatGetsNoSlot_FailsByItsKind_AndTheTickGoesOnAsync() {
    await using var lane = _lane();
    await using var host = _host(lane);
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, LaneStep.NAME) with { SkipIdleGate = true });

    await using (await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, "another worker", CancellationToken.None)) {
      await host.Worker.RunRequestedTickAsync(CancellationToken.None);
    }

    var row = host.Store.Row(_request);
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Failed);
    await Assert.That(row.Results.Single().Name).IsEqualTo(RunRequestKinds.MAINTENANCE);
    await Assert.That(row.Results.Single().Detail!).Contains("held: Heavy another worker");
  }

  [Test]
  [Arguments(Tick.Request)]
  [Arguments(Tick.Interval)]
  public async Task AnInstanceWithoutTheDuty_ClaimsNothing_AndBorrowsNothingAsync(Tick tick) {
    await using var lane = _lane();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: false);
    await using var host = _host(lane, s => s.AddSingleton(holder));
    var claims = 0;
    host.Store.Claiming = _ => claims++;
    await host.SubmitAsync(RunRequestHost.Integrity(_request, RunNowActionNames.DEEP_AUDIT));

    await _tickAsync(host, tick);

    await Assert.That(claims).IsEqualTo(0).Because("only the duty holder claims");
    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Pending);
    await Assert.That(lane.Borrows).IsEmpty();
  }

  [Test]
  public async Task TheIntervalsTick_RunsARequest_AheadOfTheGateThatDefersItsPassAsync() {
    await using var lane = _lane();
    var ran = new List<string>();
    await using var host = _host(lane, s => s.AddRunNowAction(RunRequestKinds.WORKER, "at-once", _ => {
      ran.Add("at-once");
      return Task.FromResult(RunNowActionResult.Ran());
    }), withHousekeeping: true);
    host.Coordinator.Backlog = _busy;
    await host.SubmitAsync(new RunRequestSubmission { RequestId = _request, Kind = RunRequestKinds.WORKER, Targets = ["at-once"] });

    await host.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(ran).IsEquivalentTo(["at-once"]);
    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(host.Provider.GetRequiredService<LaneStepRuns>().Seen).IsEmpty().Because("the busy service's pass was deferred");
  }

  [Test]
  public async Task RequestsThatCannotBeRead_FailByNameOnTheIntervalsTick_AndThePassStillRunsAsync() {
    await using var lane = _lane();
    var unreadable = true;
    await using var host = _host(lane, s => s.AddScoped<IRunRequestStore>(sp =>
      unreadable ? throw new InvalidOperationException("the store cannot be built") : new InMemoryRunRequestStore()));

    // The first scope that asks for the store is the request part of the tick; the pass's own claim finds it readable.
    host.WorkerLogger.OnEntry = message => unreadable = unreadable && !message.Contains("run-requests", StringComparison.Ordinal);
    await host.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(host.WorkerLogger.Entries.Exists(e => e.Level == LogLevel.Warning
      && e.Message.Contains("run-requests", StringComparison.Ordinal))).IsTrue().Because("the failure is counted and logged by its name");
    await Assert.That(host.Provider.GetRequiredService<LaneStepRuns>().Seen).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ShutdownDuringARequest_EndsTheIntervalsTick_BeforeItBorrowsASlotAsync() {
    using var shutdown = new CancellationTokenSource();
    await using var lane = _lane();
    await using var host = _host(lane, s => s.AddRunNowAction(RunRequestKinds.WORKER, "at-shutdown", async c => {
      await shutdown.CancelAsync();
      c.CancellationToken.ThrowIfCancellationRequested();
      return RunNowActionResult.Ran();
    }));
    await host.SubmitAsync(new RunRequestSubmission { RequestId = _request, Kind = RunRequestKinds.WORKER, Targets = ["at-shutdown"] });

    await Assert.That(() => host.Worker.RunMaintenanceOnceAsync(shutdown.Token)).Throws<OperationCanceledException>();

    await Assert.That(lane.Borrows).IsEmpty();
  }

  // ===== Helpers =====

  private static Task _tickAsync(RunRequestHost host, Tick tick) =>
    tick == Tick.Request
      ? host.Worker.RunRequestedTickAsync(CancellationToken.None)
      : host.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

  private static WatchedMaintenanceLane _lane(int? size = null) {
    var options = new ConnectionLaneOptions();
    options.MaintenanceSize = size ?? options.MaintenanceSize;
    return new WatchedMaintenanceLane(
      MaintenanceLane.Create(UNOPENED, _origin, options, NullLogger.Instance, new FakeTimeProvider()), opens: false);
  }

  private static RunRequestHost _host(WatchedMaintenanceLane lane, Action<IServiceCollection>? register = null, bool withHousekeeping = false) =>
    new(services => {
      services.AddSingleton<IMaintenanceLane>(lane);
      services.AddScoped<MaintenanceLaneConnection>();
      services.AddSingleton<LaneStepRuns>();
      services.AddMaintenanceStep<LaneStep>();
      register?.Invoke(services);
    }, withHousekeeping, configuration: new() {
      ["Whizbang:Housekeeping:SettledCooldown"] = "00:00:00",
      ["Whizbang:StreamIntegrity:FullHistoryCompare:Enabled"] = "true",
      ["Whizbang:StreamIntegrity:SealRecheck:Enabled"] = "true",
      ["Whizbang:StreamIntegrity:RepairMode"] = "AutoRepairCapped",
      ["Whizbang:StreamIntegrity:RepairTopic"] = "replies",
    });

  // The framework's workers as AddWhizbang registers them, with what each asks for before it borrows a slot: an origin
  // whose request topic is known, a transport to ask it on, and a domain this service owns.
  private static void _everyWorker(IServiceCollection services) {
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(_origin, "origin-a", RunRequestHost.Start, "origin-a.requests");
    services.AddLogging();
    services.AddSingleton(tracker);
    services.AddSingleton<ITransport>(new TestTransport());
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions()));
    services.AddSingleton(Options.Create(new RoutingOptions().OwnDomains("Contracts.*")));
    services.AddWhizbangWorkers();
  }

  /// <summary>What each run of <see cref="LaneStep"/> saw.</summary>
  private sealed class LaneStepRuns {
    public List<(bool OnLane, string Held)> Seen { get; } = [];
  }

  private sealed class LaneStep(LaneStepRuns runs, IMaintenanceLane lane) : IMaintenanceStep {
    public const string NAME = "lane-step";
    public string Name => NAME;
    public Task RunAsync(MaintenanceRunContext context) {
      runs.Seen.Add((MaintenanceLaneConnection.IsOnLane(context.Services), string.Join(", ", ((WatchedMaintenanceLane)lane).Held)));
      return Task.CompletedTask;
    }
  }
}
