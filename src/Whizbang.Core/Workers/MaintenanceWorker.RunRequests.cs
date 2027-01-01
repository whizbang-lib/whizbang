// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Async;
using Whizbang.Core.Messaging;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Signals;

namespace Whizbang.Core.Workers;

/// <summary>
/// #3290: the maintenance worker's part in on-demand runs. A recorded run request wakes the worker for a request tick
/// without waiting for the interval; the request tick runs the requests the duty holder runs at once, and the maintenance
/// requests that wait for the idle gate once the gate admits them. The interval's own ticks are not moved.
/// </summary>
public sealed partial class MaintenanceWorker {
  /// <summary>The cycle's task that runs the registered steps; not a name a request names (it names the steps).</summary>
  internal const string MAINTENANCE_STEPS_TASK = "maintenance_steps";

  /// <summary>The name a failure to claim and run the requests on the interval's tick is logged and counted under (#3344).</summary>
  internal const string RUN_REQUESTS_TASK = "run-requests";

  /// <summary>What a step a request named reports when its own heavy-work admission put it off.</summary>
  internal const string HEAVY_STEP_PUT_OFF = "a heavy step put off by its own admission (the server is busy, or the pass is too soon after a start)";

  /// <summary>
  /// The names of the cycle's built-in tasks, in the order a pass runs them (#3290): what a maintenance run request may
  /// name, beside each registered <see cref="IMaintenanceStep.Name"/>.
  /// </summary>
  /// <docs>operations/infrastructure/run-on-demand#maintenance-task-names</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/MaintenanceRunRequestTests.cs:TaskNames_AreTheCyclesTasks_InTheOrderAPassRunsThemAsync</tests>
  public static IReadOnlyList<string> TaskNames { get; } = [
    "retention_settings_sync",
    "reap_driven_snapshots",
    "ephemeral_destruction_hooks",
    "digest_epoch_closure",
    "integrity_traffic_sweep",
    "perform_maintenance",
    "lifecycle_completion_cleanup",
    "operational_retention",
    "handled_ledger_sweep",
    "ephemeral_pointer_prune",
    "offload_claim_sweep",
    "perspective_row_sweeps",
    "table_rewrite_detection",
    "stuck_row_sentinel",
    "exhausted_inbox_conclusion",
  ];

  private readonly WakeSignal _runRequested = new();

  /// <summary>
  /// Wakes the worker for a request tick now, instead of at the end of the interval (#3290). The run-request doorbell
  /// calls it on every instance, and the instance that records a request calls it for itself; only the duty holder claims.
  /// </summary>
  /// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/RunRequests/MaintenanceRunRequestLoopTests.cs:ARequestedTick_WakesTheWait_AndTheIntervalsTickStillComesOnTimeAsync</tests>
  public void RequestImmediateTick() => _runRequested.Set();

  /// <summary>Whether a request tick has been asked for and not yet run.</summary>
  internal bool RequestTickPending => _runRequested.HasPendingSignal;

  /// <summary>
  /// Raised after each request tick (#3290): the signal a caller or a test waits on, rather than on time.
  /// </summary>
  /// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/RunRequests/MaintenanceRunRequestLoopTests.cs:ARequestedTick_WakesTheWait_AndTheIntervalsTickStillComesOnTimeAsync</tests>
  public event Action? RequestTickCompleted;

  private ISignalSubscription? _subscribeToRunRequests() {
    using var scope = _scopeFactory.CreateScope();
    return scope.ServiceProvider.GetService<ISignalBus>()?.Subscribe<RunRequestSubmittedSignal>(_ => {
      RequestImmediateTick();
      return ValueTask.CompletedTask;
    });
  }

  /// <summary>
  /// Waits out the interval, running a request tick each time a run request wakes the wait (#3290). The interval's delay
  /// is started once, so request ticks never push the scheduled tick back.
  /// </summary>
  private async Task _waitForNextTickAsync(TimeSpan interval, CancellationToken ct) {
    var delay = DelayAsync(interval, ct);
    using var wakes = new WakeSet(TimeProvider.System, ct);
    var intervalPassed = wakes.Add(delay);
    wakes.Add(_runRequested);
    while (true) {
      var wake = await wakes.WaitAsync().ConfigureAwait(false);
      ct.ThrowIfCancellationRequested();
      if (wake.Woke(intervalPassed)) {
        // The interval's tick claims what is waiting too, so a request that rang as the interval ended is not lost.
        await delay.ConfigureAwait(false);
        return;
      }
      try {
        await RunRequestedTickAsync(ct).ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
        LogRunRequestTickFailed(_logger, ex);
      }
    }
  }

  /// <summary>
  /// The requests that run at once, on the interval's own tick (#3290, #3344): claimed and run by the duty holder from a
  /// plain scope, before the tick borrows its maintenance lane slot, so what a request runs can borrow the slot it needs.
  /// </summary>
  /// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestLaneTests.cs:ARequestIsClaimed_WithNoSlotHeldAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestLaneTests.cs:TheIntervalsTick_RunsARequest_AheadOfTheGateThatDefersItsPassAsync</tests>
  private async Task _runPendingRequestsAsync(CancellationToken ct) {
    await using var scope = _scopeFactory.CreateAsyncScope();
    if (scope.ServiceProvider.GetService<RunRequestExecutor>() is { } executor) {
      await executor.RunPendingAsync(scope.ServiceProvider, ct).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// One request tick (#3290): on the duty holder, the requests that run at once, then the maintenance requests that wait
  /// for the idle gate when the gate admits a pass. Nothing else of the cycle runs.
  /// </summary>
  /// <remarks>
  /// #3344: the requests that run at once are claimed and run with no maintenance lane slot held. An integrity check or
  /// worker pass borrows the slot its worker takes; run inside a heavy slot of the tick's own, it waited for the slot its
  /// request was holding. Only a request that waits for the gate has the tick borrow one, for the pass that serves it.
  /// </remarks>
  /// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestLaneTests.cs:ARequestForAnActionThatBorrowsASlot_RunsToItsEndAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestLaneTests.cs:ARequestTick_WithNoRequestWaitingForTheGate_BorrowsNoSlotAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestLaneIntegrationTests.cs:ADeepAuditRequest_RunsToItsEnd_OnTheRealLaneAtItsDefaultSizeAsync</tests>
  internal async Task RunRequestedTickAsync(CancellationToken ct) {
    try {
      await using var scope = _scopeFactory.CreateAsyncScope();
      var sp = scope.ServiceProvider;
      if (!Startup.MaintainerDuty.IsThisInstancesTurn(sp)) {
        LogSkippedNotMaintainer(_logger);
        return;
      }
      if (sp.GetService<RunRequestExecutor>() is not { } executor) {
        return;
      }
      await executor.RunPendingAsync(sp, ct).ConfigureAwait(false);
      if (await executor.AnyWaitingForIdleGateAsync(sp, ct).ConfigureAwait(false)) {
        await _runWaitingRequestsIfAdmittedAsync(executor, ct).ConfigureAwait(false);
      }
    } finally {
      RequestTickCompleted?.Invoke();
    }
  }

  /// <summary>
  /// The maintenance requests that wait for the idle gate, on a request tick: borrows the heavy slot, asks the gate, and
  /// when it admits a pass runs what they name on that slot.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestLaneTests.cs:ARequestThatWaitsForTheGate_RunsOnTheAdmittedPassesOwnSlotAsync</tests>
  private async Task _runWaitingRequestsIfAdmittedAsync(RunRequestExecutor executor, CancellationToken ct) {
    await using var scope = await MaintenanceLaneScope.CreateAsync(_scopeFactory, MaintenanceLaneSlot.Heavy, nameof(MaintenanceWorker), ct).ConfigureAwait(false);
    var sp = scope.ServiceProvider;
    var coordinator = sp.GetRequiredService<IWorkCoordinator>();
    if (_housekeeping is null) {
      await _runWaitingRequestsAloneAsync(coordinator, sp, executor, MaintenanceRunAdmission.Ungated, ct).ConfigureAwait(false);
      return;
    }
    ServiceBacklog? backlog;
    try {
      backlog = await coordinator.CountServiceBacklogAsync(ct).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogSettlednessProbeFailed(_logger, ex);
      backlog = null;
    }
    var decision = _housekeeping.TryBegin(HousekeepingCoordinator.Activity.Maintenance, backlog);
    await HousekeepingDeferralStore.RecordAsync(coordinator, decision, _logger, ct).ConfigureAwait(false);
    if (!decision.Granted) {
      // The gate exists for contention with live work: the request waits for a pass it admits.
      LogRunRequestWaitsForIdleGate(_logger, decision.Reason);
      return;
    }
    try {
      await _runWaitingRequestsAloneAsync(coordinator, sp, executor, _admissionOf(decision.Reason), ct).ConfigureAwait(false);
    } finally {
      _housekeeping.End(HousekeepingCoordinator.Activity.Maintenance);
      await HousekeepingDeferralStore.ClearAsync(coordinator, decision, _logger).ConfigureAwait(false);
    }
  }

  /// <summary>A request tick's admitted pass: only what the waiting requests name, then each request's outcome.</summary>
  private async Task _runWaitingRequestsAloneAsync(
      IWorkCoordinator coordinator, IServiceProvider sp, RunRequestExecutor executor, MaintenanceRunAdmission admission,
      CancellationToken ct) {
    var claimed = await executor.ClaimWaitingForIdleGateAsync(sp, ct).ConfigureAwait(false);
    if (claimed.Count == 0) {
      return;
    }
    var recorder = new MaintenancePassRecorder(_unionOfTargets(claimed), onDemand: true, _clockOf(sp));
    await _runMaintenanceCycleAsync(coordinator, sp, admission, ct, recorder).ConfigureAwait(false);
    await executor.CompleteMaintenanceAsync(sp, claimed, recorder.Results, ct).ConfigureAwait(false);
  }

  /// <summary>
  /// A scheduled pass the gate admitted: the whole cycle, as always; the maintenance requests waiting for the gate are
  /// claimed first and take their named tasks' outcomes from it (#3290).
  /// </summary>
  private async Task _runPassWithWaitingRequestsAsync(
      IWorkCoordinator coordinator, IServiceProvider sp, MaintenanceRunAdmission admission, CancellationToken ct) {
    var executor = sp.GetService<RunRequestExecutor>();
    IReadOnlyList<RunRequest> claimed = executor is null
      ? []
      : await executor.ClaimWaitingForIdleGateAsync(sp, ct).ConfigureAwait(false);
    if (claimed.Count == 0) {
      await _runMaintenanceCycleAsync(coordinator, sp, admission, ct).ConfigureAwait(false);
      return;
    }
    var recorder = new MaintenancePassRecorder(only: null, onDemand: false, _clockOf(sp));
    await _runMaintenanceCycleAsync(coordinator, sp, admission, ct, recorder).ConfigureAwait(false);
    await executor!.CompleteMaintenanceAsync(sp, claimed, recorder.Results, ct).ConfigureAwait(false);
  }

  /// <summary>
  /// Runs the named tasks and steps now, passing over the idle gate (#3290): what a maintenance request that skips the
  /// gate runs on the tick it is claimed. A step's own preconditions (a heavy step's admission) still hold.
  /// </summary>
  /// <remarks>
  /// #3344: the request is claimed with no maintenance lane slot held, so its tasks borrow a heavy one here, as a pass
  /// does. The slot goes back, and its connection is recycled, before the request's outcome is recorded.
  /// </remarks>
  /// <param name="targets">The task and step names; empty for all.</param>
  /// <param name="ct">Shutdown.</param>
  /// <returns>Each task's and step's outcome, in the order they ran.</returns>
  /// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestLaneTests.cs:AMaintenanceRequestThatPassesOverTheGate_RunsItsTasksOnAHeavySlotOfItsOwnAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestLaneTests.cs:AMaintenanceRequestThatGetsNoSlot_FailsByItsKind_AndTheTickGoesOnAsync</tests>
  internal async Task<IReadOnlyList<RunTaskResult>> RunRequestedTasksAsync(IReadOnlyList<string> targets, CancellationToken ct) {
    await using var scope = await MaintenanceLaneScope.CreateAsync(_scopeFactory, MaintenanceLaneSlot.Heavy, nameof(MaintenanceWorker), ct).ConfigureAwait(false);
    var sp = scope.ServiceProvider;
    var coordinator = sp.GetRequiredService<IWorkCoordinator>();
    var recorder = new MaintenancePassRecorder(targets.Count == 0 ? null : targets, onDemand: true, _clockOf(sp));
    await _runMaintenanceCycleAsync(coordinator, sp, MaintenanceRunAdmission.PassedOver, ct, recorder).ConfigureAwait(false);
    return recorder.Results;
  }

  // Every name any claimed request names, or null (everything) when one of them names nothing.
  private static List<string>? _unionOfTargets(IReadOnlyList<RunRequest> requests) =>
    requests.Any(r => r.Targets.Count == 0)
      ? null
      : [.. requests.SelectMany(r => r.Targets).Distinct(StringComparer.Ordinal)];

  private static TimeProvider _clockOf(IServiceProvider sp) => sp.GetService<TimeProvider>() ?? TimeProvider.System;
}

/// <summary>
/// What one pass ran, for the run requests it serves (#3290): which names it runs, and each one's outcome and duration.
/// </summary>
internal sealed class MaintenancePassRecorder(IReadOnlyCollection<string>? only, bool onDemand, TimeProvider clock) {
  private readonly HashSet<string>? _only = only is null ? null : new(only, StringComparer.Ordinal);

  /// <summary>Whether the pass was asked for by a request rather than scheduled.</summary>
  public bool OnDemand { get; } = onDemand;

  /// <summary>Each task's and step's outcome, in the order they ran.</summary>
  public List<RunTaskResult> Results { get; } = [];

  /// <summary>Whether the pass runs <paramref name="name"/>.</summary>
  public bool Runs(string name) => _only?.Contains(name) != false;

  /// <summary>A start timestamp.</summary>
  public long Start() => clock.GetTimestamp();

  /// <summary>Records one task's outcome.</summary>
  public void Record(string name, long started, RunTaskOutcome outcome, string? detail = null) =>
    Results.Add(new RunTaskResult(name, outcome, (long)clock.GetElapsedTime(started).TotalMilliseconds, detail));
}
