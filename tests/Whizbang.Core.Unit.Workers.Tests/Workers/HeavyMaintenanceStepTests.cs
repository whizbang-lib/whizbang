// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Tests.Helpers;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A heavy maintenance step runs only once the server-wide admission lets it (#2913): the pipeline asks, runs the step
/// inside the lease and releases it, and skips the step for the pass when the admission defers it. A step never calls
/// the admission itself; declaring itself heavy is all it does.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
/// <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
[Category("Core")]
[Category("Workers")]
public class HeavyMaintenanceStepTests {
  private sealed class Step(string name, List<string> log, string? heavyKind = null, Exception? throws = null) : IHeavyMaintenanceStep {
    public string Name => name;
    public string HeavyWorkKind => heavyKind ?? "unused";
    public Task RunAsync(MaintenanceRunContext context) {
      lock (log) { log.Add("run " + name); }
      return throws is null ? Task.CompletedTask : Task.FromException(throws);
    }
  }

  private sealed class LightStep(string name, List<string> log) : IMaintenanceStep {
    public string Name => name;
    public Task RunAsync(MaintenanceRunContext context) {
      lock (log) { log.Add("run " + name); }
      return Task.CompletedTask;
    }
  }

  private sealed class ScriptedAdmission(List<string> log, bool admits) : IHeavyWorkAdmission {
    public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) {
      lock (log) { log.Add("admit " + kind); }
      return Task.FromResult<IAsyncDisposable?>(admits ? new Lease(log, kind) : null);
    }
  }

  private sealed class Lease(List<string> log, string kind) : IAsyncDisposable {
    public ValueTask DisposeAsync() {
      lock (log) { log.Add("release " + kind); }
      return ValueTask.CompletedTask;
    }
  }

  private sealed class MinimalCoordinator : IWorkCoordinator {
    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default)
      => Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);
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
      IHeavyWorkAdmission? admission, params IMaintenanceStep[] steps) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(new MinimalCoordinator());
    if (admission is not null) {
      services.AddSingleton(admission);
    }
    // #2914: a heavy step is put off a drawn number of passes after a start; these cases are about admission alone.
    services.AddSingleton(Options.Create(new HeavyWorkOptions { StartupDeferralPasses = 0 }));
    foreach (var step in steps) {
      services.AddSingleton(step);
    }
    var sp = services.BuildServiceProvider();
    var logger = new CapturingLogger<MaintenanceWorker>();
    var worker = new MaintenanceWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 1 }),
      logger);
    return (worker, logger);
  }

  [Test]
  public async Task AnAdmittedHeavyStep_RunsInsideItsLease_ThenReleasesItAsync() {
    var log = new List<string>();
    var (worker, _) = _build(new ScriptedAdmission(log, admits: true), new Step("rewrite", log, "table-rewrite"));

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(log).IsEquivalentTo(["admit table-rewrite", "run rewrite", "release table-rewrite"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task ADeferredHeavyStep_IsSkippedForThePass_SaysSo_AndTheNextStepRunsAsync() {
    var log = new List<string>();
    var (worker, logger) = _build(new ScriptedAdmission(log, admits: false),
      new Step("rewrite", log, "table-rewrite"), new LightStep("light", log));

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(log).IsEquivalentTo(["admit table-rewrite", "run light"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a server too busy for heavy work defers the step to its next pass, and the rest of the pass goes on");
    await Assert.That(logger.Snapshot().Any(e => e.Level == LogLevel.Information
        && e.Message.Contains("rewrite", StringComparison.Ordinal) && e.Message.Contains("deferred", StringComparison.Ordinal)))
      .IsTrue().Because("an operator must see which step waited and why");
  }

  [Test]
  public async Task AHeavyStepThatThrows_StillReleasesItsLeaseAsync() {
    var log = new List<string>();
    var (worker, _) = _build(new ScriptedAdmission(log, admits: true),
      new Step("rewrite", log, "table-rewrite", new InvalidOperationException("boom")));

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(log[^1]).IsEqualTo("release table-rewrite")
      .Because("a slot held past a failed step would shrink the whole server's admission until the process ended");
  }

  [Test]
  public async Task WithNoAdmissionRegistered_AHeavyStepRunsAsBeforeAsync() {
    var log = new List<string>();
    var (worker, _) = _build(admission: null, new Step("rewrite", log, "table-rewrite"));

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(log).IsEquivalentTo(["run rewrite"]);
  }

  [Test]
  public async Task TheOnlineTableRewrite_IsAHeavyStepAsync() {
    IMaintenanceStep step = new OnlineTableRewriteStep([], Options.Create(new MaintenanceWorkerOptions()), capabilities: null,
      Microsoft.Extensions.Logging.Abstractions.NullLogger<OnlineTableRewriteStep>.Instance);

    await Assert.That(step is IHeavyMaintenanceStep { HeavyWorkKind: "table-rewrite" }).IsTrue()
      .Because("a table rewrite runs only under the server-wide admission");
  }

  [Test]
  public async Task AStepThatIsNotHeavy_IsNeverAdmittedAsync() {
    var log = new List<string>();
    var (worker, _) = _build(new ScriptedAdmission(log, admits: false), new LightStep("light", log));

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(log).IsEquivalentTo(["run light"]);
  }
}
