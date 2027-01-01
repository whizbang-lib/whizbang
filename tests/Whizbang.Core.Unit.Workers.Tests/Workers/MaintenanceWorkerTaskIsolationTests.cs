// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Helpers;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// One failed maintenance task does not skip the tasks after it (#2174).
/// </summary>
/// <remarks>
/// <para>
/// The maintenance call, the stuck-row sentinel, the exhausted-inbox conclusion, the reap-driven snapshots and the
/// destruction read each used to propagate a failure out of the cycle, so every sweep after them was skipped: when the
/// maintenance call timed out on a large backlog, a service ran none of the perspective row sweeps, the
/// lifecycle-completion cleanup, the offload sweep, bloat detection, the sentinel or the registered steps for days.
/// None of them depended on it.
/// </para>
/// <para>
/// Every task of the cycle now runs through one isolation, which logs the failed task by name with its exception and
/// goes on. The one dependency is kept: when the destruction read fails, the reap is given an empty set, so nothing a
/// destruction hook did not see is deleted.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
/// <docs>operations/infrastructure/maintenance#a-failed-task-does-not-stop-the-cycle</docs>
[Category("Core")]
[Category("Workers")]
public class MaintenanceWorkerTaskIsolationTests {
  private const string MAINTENANCE_FAILED = "maintenance call timed out";

  private sealed class Step(List<string> log) : IMaintenanceStep {
    public string Name => "registered-step";
    public Task RunAsync(MaintenanceRunContext context) {
      log.Add("step");
      return Task.CompletedTask;
    }
  }

  private sealed class Hook : IDestructionHook {
    public ValueTask<DestructionResult> OnBeforeDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default)
      => ValueTask.FromResult(DestructionResult.Proceed());
    public ValueTask OnAfterDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default)
      => ValueTask.CompletedTask;
  }

  /// <summary>A coordinator whose chosen calls throw, recording every call it receives.</summary>
  private sealed class FailingCoordinator(List<string> log) : IWorkCoordinator {
    public HashSet<string> Throws { get; } = new(StringComparer.Ordinal);
    public CancellationTokenSource? CancelOnSnapshotRead { get; init; }
    public IReadOnlyList<MaintenanceResult> Results { get; init; } = [];
    public IReadOnlyCollection<Guid>? ReapOnly { get; private set; }
    public bool ReapScoped { get; private set; }

    private Task<T> _call<T>(string name, T result) {
      log.Add(name);
      if (name == "snapshot_pairs" && CancelOnSnapshotRead is { } cts) {
        cts.Cancel();
        return Task.FromException<T>(new OperationCanceledException(cts.Token));
      }
      return Throws.Contains(name) ? Task.FromException<T>(new InvalidOperationException(name + " failed")) : Task.FromResult(result);
    }

    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default)
      => Throws.Contains("perform_maintenance")
        ? _log(Task.FromException<IReadOnlyList<MaintenanceResult>>(new TimeoutException(MAINTENANCE_FAILED)))
        : _log(Task.FromResult(Results));

    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(
        IReadOnlyCollection<Guid>? ephemeralReapEventIds, CancellationToken cancellationToken = default) {
      ReapScoped = true;
      ReapOnly = ephemeralReapEventIds;
      return PerformMaintenanceAsync(cancellationToken);
    }

    private Task<IReadOnlyList<MaintenanceResult>> _log(Task<IReadOnlyList<MaintenanceResult>> task) {
      log.Add("perform_maintenance");
      return task;
    }

    public Task<IReadOnlyList<EphemeralSnapshotTarget>> GetEphemeralPairsNeedingSnapshotAsync(CancellationToken cancellationToken = default)
      => _call<IReadOnlyList<EphemeralSnapshotTarget>>("snapshot_pairs", []);
    public Task<IReadOnlyList<EphemeralDestructionTarget>> GetEphemeralBodiesAboutToReapAsync(CancellationToken cancellationToken = default)
      => _call<IReadOnlyList<EphemeralDestructionTarget>>("destruction_read", []);
    public Task<int> CleanupLifecycleCompletionsAsync(TimeSpan retentionPeriod, CancellationToken cancellationToken = default)
      => _call("lifecycle_cleanup", 0);
    public Task<IReadOnlyList<TableRewriteCandidate>> GetTablesNeedingRewriteAsync(CancellationToken cancellationToken = default)
      => _call<IReadOnlyList<TableRewriteCandidate>>("bloat_scan", []);
    public Task<IReadOnlyList<StuckRow>> FindStuckOutboxRowsAsync(int maxAttempts, int limit, CancellationToken cancellationToken = default)
      => _call<IReadOnlyList<StuckRow>>("sentinel_outbox", []);
    public Task<IReadOnlyList<StuckRow>> FindStuckInboxRowsAsync(int maxAttempts, int limit, CancellationToken cancellationToken = default)
      => _call<IReadOnlyList<StuckRow>>("stuck_inbox", []);

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default)
      => Task.FromResult(new WorkCoordinatorStatistics());
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(
        Guid streamId, string perspectiveName, CancellationToken cancellationToken = default)
      => Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
  }

  private static (MaintenanceWorker Worker, CapturingLogger<MaintenanceWorker> Logger) _build(
      FailingCoordinator coordinator, List<string> log, bool withHook = false, int lifecycleRetentionDays = 7,
      IMaintenanceStep? step = null, MaintenanceMetrics? metrics = null, IReadOnlyDictionary<string, string?>? configuration = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton(step ?? new Step(log));
    services.AddSingleton(Options.Create(new InboxDispatchWorkerOptions { MaxInboxAttempts = 5 }));
    services.AddSingleton<Whizbang.Core.Perspectives.IPerspectiveRunnerRegistry>(new EmptyRunnerRegistry());
    if (withHook) {
      services.AddSingleton<IDestructionHook>(new Hook());
    }
    var sp = services.BuildServiceProvider();
    var logger = new CapturingLogger<MaintenanceWorker>();
    var options = new MaintenanceWorkerOptions {
      IntervalMinutes = 1,
      ConcludeExhaustedInboxRows = true,
      LifecycleCompletionRetentionDays = lifecycleRetentionDays,
    };
    // Bound as the host binds Whizbang:Workers:Maintenance, so a test sets a key the way an operator does.
    new ConfigurationBuilder().AddInMemoryCollection(configuration).Build().Bind(options);
    var worker = new MaintenanceWorker(sp.GetRequiredService<IServiceScopeFactory>(), Options.Create(options), logger, metrics);
    return (worker, logger);
  }

  private sealed class EmptyRunnerRegistry : Whizbang.Core.Perspectives.IPerspectiveRunnerRegistry {
    public Whizbang.Core.Perspectives.IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;
    public IReadOnlyList<Whizbang.Core.Perspectives.PerspectiveRegistrationInfo> GetRegisteredPerspectives() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors => new HashSet<LifecycleStage>();
    public IReadOnlyList<Type> GetEventTypes() => [];
  }

  /// <summary>For each task that fails, the tasks after it in the cycle that must still have run.</summary>
  private static readonly Dictionary<string, string[]> _laterTasks = new(StringComparer.Ordinal) {
    ["snapshot_pairs"] = ["perform_maintenance", "lifecycle_cleanup", "bloat_scan", "sentinel_outbox", "step"],
    ["perform_maintenance"] = ["lifecycle_cleanup", "bloat_scan", "sentinel_outbox", "stuck_inbox", "step"],
    ["sentinel_outbox"] = ["stuck_inbox", "step"],
    ["stuck_inbox"] = ["step"],
  };

  [Test]
  [Arguments("snapshot_pairs")]
  [Arguments("perform_maintenance")]
  [Arguments("sentinel_outbox")]
  [Arguments("stuck_inbox")]
  public async Task AFailedTask_IsLoggedByName_AndEveryLaterTaskStillRunsAsync(string failed) {
    var log = new List<string>();
    var coordinator = new FailingCoordinator(log);
    coordinator.Throws.Add(failed);
    var (worker, logger) = _build(coordinator, log);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(log).Contains(failed);
    foreach (var later in _laterTasks[failed]) {
      await Assert.That(log).Contains(later).Because($"{later} does not depend on {failed}, so its failure must not skip it");
    }
    var warnings = logger.Snapshot().Where(e => e.Level == LogLevel.Warning && e.Exception is not null).ToList();
    await Assert.That(warnings).IsNotEmpty().Because("what failed is logged with its exception, never swallowed silently");
    await Assert.That(warnings.All(w => w.Exception!.Message.StartsWith(failed, StringComparison.Ordinal)
                                     || w.Exception.Message == MAINTENANCE_FAILED)).IsTrue();
  }

  [Test]
  public async Task TheMaintenanceCallFailing_NamesItInTheWarningAsync() {
    var log = new List<string>();
    var coordinator = new FailingCoordinator(log);
    coordinator.Throws.Add("perform_maintenance");
    var (worker, logger) = _build(coordinator, log);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    var warning = logger.Snapshot().Single(e => e.Level == LogLevel.Warning && e.Exception is not null);
    await Assert.That(warning.Message).Contains("perform_maintenance");
    await Assert.That(warning.Exception!.Message).IsEqualTo(MAINTENANCE_FAILED);
  }

  [Test]
  public async Task TheDestructionReadFailing_GivesTheReapNothing_AndTheCycleGoesOnAsync() {
    var log = new List<string>();
    var coordinator = new FailingCoordinator(log);
    coordinator.Throws.Add("destruction_read");
    var (worker, logger) = _build(coordinator, log, withHook: true);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.ReapScoped).IsTrue().Because("the reap is told which bodies it may delete");
    await Assert.That(coordinator.ReapOnly!.Count).IsEqualTo(0)
      .Because("a body the destruction hook did not see is never reaped: the hook runs before the delete");
    await Assert.That(log).Contains("lifecycle_cleanup");
    await Assert.That(log).Contains("step");
    await Assert.That(logger.Snapshot().Single(e => e.Level == LogLevel.Warning && e.Exception is not null).Message)
      .Contains("ephemeral_destruction_hooks");
  }

  [Test]
  public async Task ATaskTheDatabaseReportsFailed_IsLoggedAsAWarningByNameAsync() {
    var log = new List<string>();
    var coordinator = new FailingCoordinator(log) {
      Results = [
        new MaintenanceResult("purge_completed_outbox", 3, 1.5, "ok"),
        new MaintenanceResult("purge_old_deduplication", 0, 2.5, "failed: canceling statement due to lock timeout"),
      ],
    };
    var (worker, logger) = _build(coordinator, log);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    var warnings = logger.Snapshot().Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();
    await Assert.That(warnings.Count).IsEqualTo(1).Because("only the failed task is a warning; the ok one is information");
    await Assert.That(warnings[0]).Contains("purge_old_deduplication");
    await Assert.That(warnings[0]).Contains("canceling statement due to lock timeout");
  }

  /// <summary>
  /// A lifecycle-completion retention of zero or less turns that task off: it calls nothing and logs nothing, and the
  /// tasks after it still run.
  /// </summary>
  [Test]
  [Arguments(0)]
  [Arguments(-1)]
  public async Task TheLifecycleCleanup_WithNoRetention_CallsNothing_AndTheCycleGoesOnAsync(int retentionDays) {
    var log = new List<string>();
    var coordinator = new FailingCoordinator(log);
    var (worker, logger) = _build(coordinator, log, lifecycleRetentionDays: retentionDays);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(log).DoesNotContain("lifecycle_cleanup")
      .Because("a retention of zero or less is the off switch, not a window that removes every marker at once");
    await Assert.That(log).Contains("perform_maintenance");
    await Assert.That(log).Contains("step").Because("a task that is off is not a task that failed");
    await Assert.That(logger.Snapshot().Where(e => e.Level >= LogLevel.Warning)).IsEmpty();
  }

  [Test]
  public async Task Cancellation_StillStopsTheCycleAsync() {
    var log = new List<string>();
    using var cts = new CancellationTokenSource();
    var coordinator = new FailingCoordinator(log) { CancelOnSnapshotRead = cts };
    var (worker, _) = _build(coordinator, log);

    await Assert.That(async () => await worker.RunMaintenanceOnceAsync(cts.Token)).Throws<OperationCanceledException>()
      .Because("shutdown is not a task failure: it propagates instead of being logged and skipped past");
    await Assert.That(log).DoesNotContain("perform_maintenance");
  }

  // ── round 11: a task or step that fails cycle after cycle is counted and reported ─────────────────────────────

  private const string FLAKY = "flaky-step";

  /// <summary>A registered step that throws on the passes <see cref="Fails"/> names (1-based) and runs on the others.</summary>
  private sealed class FlakyStep : IMaintenanceStep {
    private int _pass;
    public HashSet<int> Fails { get; } = [];
    public string Name => FLAKY;
    public Task RunAsync(MaintenanceRunContext context) =>
      Fails.Contains(++_pass) ? Task.FromException(new TimeoutException("the step's statement ran past its command timeout")) : Task.CompletedTask;
  }

  private static double _failuresOf(MetricAssertionHelper helper, string task) =>
    helper.GetByName("whizbang.maintenance.task_failures").Where(m => Equals(m.Tags.GetValueOrDefault("task"), task)).Sum(m => m.Value);

  private static List<string> _repeatedly(CapturingLogger<MaintenanceWorker> logger, string task) =>
    [.. logger.Snapshot().Where(e => e.Level == LogLevel.Error && e.Message.Contains(task, StringComparison.Ordinal)
                                     && e.Message.Contains("cycles in a row", StringComparison.Ordinal)).Select(e => e.Message)];

  /// <summary>
  /// A step that fails every cycle was a warning per cycle and nothing more: the placed-child re-ask timed out cycle after
  /// cycle and only a log search showed it. Each failure is now counted by name, and the failure that makes the configured
  /// number in a row (Whizbang:Workers:Maintenance:FailedCyclesBeforeError, 3 by default) is reported once, as an error.
  /// </summary>
  [Test]
  public async Task AStepFailingCycleAfterCycle_IsCountedEachCycle_AndReportedOnceAtTheConfiguredRunAsync() {
    var log = new List<string>();
    var step = new FlakyStep();
    step.Fails.UnionWith([1, 2, 3, 4]);
    using var factory = new TestMeterFactory();
    var metrics = new MaintenanceMetrics(new WhizbangMetrics(factory));
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    var (worker, logger) = _build(new FailingCoordinator(log), log, step: step, metrics: metrics);

    var reported = new List<int>();
    for (var pass = 0; pass < 4; pass++) {
      await worker.RunMaintenanceOnceAsync(CancellationToken.None);
      reported.Add(_repeatedly(logger, FLAKY).Count);
    }

    await Assert.That(_failuresOf(helper, FLAKY)).IsEqualTo(4d).Because("each failed cycle is counted by the step's name");
    await Assert.That(reported).IsEquivalentTo([0, 0, 1, 1], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the third failure in a row is reported as an error, once; the warnings per cycle go on");
    await Assert.That(_repeatedly(logger, FLAKY)[0]).Contains("3");
  }

  [Test]
  public async Task AStepThatRecovers_ReportsItsRecovery_AndAFreshRunCountsFromOneAsync() {
    var log = new List<string>();
    var step = new FlakyStep();
    // A reported run (1, 2), a recovery (3), a run too short to report (4) ended by a pass (5), and a fresh reported run.
    step.Fails.UnionWith([1, 2, 4, 6, 7]);
    using var factory = new TestMeterFactory();
    var metrics = new MaintenanceMetrics(new WhizbangMetrics(factory));
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    var (worker, logger) = _build(new FailingCoordinator(log), log, step: step, metrics: metrics,
      configuration: new Dictionary<string, string?> { ["FailedCyclesBeforeError"] = "2" });

    var inARow = new List<double>();
    for (var pass = 0; pass < 7; pass++) {
      await worker.RunMaintenanceOnceAsync(CancellationToken.None);
      inARow.Add(helper.GetByName("whizbang.maintenance.consecutive_failures")
        .Where(m => Equals(m.Tags.GetValueOrDefault("task"), FLAKY)).Sum(m => m.Value));
    }

    await Assert.That(_repeatedly(logger, FLAKY).Count).IsEqualTo(2)
      .Because("at the configured two: once for the run of passes 1 and 2, once for the fresh run of passes 6 and 7");
    await Assert.That(logger.Snapshot().Count(e => e.Level == LogLevel.Information && e.Message.Contains(FLAKY, StringComparison.Ordinal)
                                                   && e.Message.Contains("recovered", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("only the run that was reported says it recovered; the single failure of pass 4 was never reported");
    await Assert.That(inARow).IsEquivalentTo([1d, 2, 0, 1, 0, 1, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the gauge carries the run each pass ends in, and reads zero once the step ran again");
  }

  /// <summary>
  /// A worker with no maintenance metrics (a host that registers none) still reports a run of failures and the recovery
  /// that ends it, in its log; nothing is counted, and the recovery does not depend on a meter being there.
  /// </summary>
  [Test]
  public async Task AStepThatRecovers_WithNoMetrics_StillReportsItsRecoveryAsync() {
    var log = new List<string>();
    var step = new FlakyStep();
    step.Fails.UnionWith([1, 2]);
    var (worker, logger) = _build(new FailingCoordinator(log), log, step: step,
      configuration: new Dictionary<string, string?> { ["FailedCyclesBeforeError"] = "2" });

    for (var pass = 0; pass < 3; pass++) {
      await worker.RunMaintenanceOnceAsync(CancellationToken.None);
    }

    await Assert.That(_repeatedly(logger, FLAKY).Count).IsEqualTo(1).Because("the run of passes 1 and 2 is reported at the configured two");
    await Assert.That(logger.Snapshot().Count(e => e.Level == LogLevel.Information && e.Message.Contains(FLAKY, StringComparison.Ordinal)
                                                   && e.Message.Contains("recovered", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("the pass that ran again says the reported run recovered, with or without a meter");
  }

  [Test]
  public async Task ABuiltInTaskFailingCycleAfterCycle_IsReportedByItsNameAsync() {
    var log = new List<string>();
    var coordinator = new FailingCoordinator(log);
    coordinator.Throws.Add("perform_maintenance");
    using var factory = new TestMeterFactory();
    var metrics = new MaintenanceMetrics(new WhizbangMetrics(factory));
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    var (worker, logger) = _build(coordinator, log, metrics: metrics);

    for (var pass = 0; pass < 3; pass++) {
      await worker.RunMaintenanceOnceAsync(CancellationToken.None);
    }

    await Assert.That(_repeatedly(logger, "perform_maintenance").Count).IsEqualTo(1);
    await Assert.That(_failuresOf(helper, "perform_maintenance")).IsEqualTo(3d);
    await Assert.That(_failuresOf(helper, "registered-step")).IsEqualTo(0d).Because("a task that ran is not counted");
  }
}
