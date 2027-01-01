// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Messaging;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.RunRequests;

/// <summary>
/// #3290: the framework registers an action for every integrity check and timed worker an operator can run now, next to
/// the worker it runs, so each name resolves and runs that worker's pass on the duty holder. A check that is off is
/// skipped by its own switch, and a table rewrite runs only inside the maintenance window.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#kinds-and-names</docs>
/// <code-under-test>src/Whizbang.Core/RunRequests/RunRequestServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OrphanInboxJanitor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/SubscriptionBackfillWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/DeadLetterRecoveryWorker.cs</code-under-test>
[Category("Workers")]
[NotInParallel("WhizbangBackgroundServiceTests")]
public sealed class RunNowActionsTests {
  private static readonly string[] _workerNames = [
    RunNowActionNames.DEAD_LETTER_RECOVERY, RunNowActionNames.TRANSPORT_DEAD_LETTER_DRAIN, RunNowActionNames.SUBSCRIPTION_BACKFILL,
    RunNowActionNames.BACKLOG_AGE_READING, RunNowActionNames.SEQUENCE_HOLD_READING, RunNowActionNames.TABLE_REWRITE,
  ];

  private static ServiceProvider _pipeline(Dictionary<string, string?>? configuration = null, Action<IServiceCollection>? register = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(configuration ?? []).Build());
    services.AddLogging();
    services.AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(RunRequestHost.Start));
    services.AddWhizbangWorkers();
    register?.Invoke(services);
    return services.BuildServiceProvider();
  }

  private static async Task<RunNowActionResult> _runAsync(IServiceProvider provider, string kind, string name, Guid? origin = null) {
    await using var scope = provider.CreateAsyncScope();
    var action = scope.ServiceProvider.GetServices<IRunNowAction>().Single(a => a.Kind == kind && a.Name == name);
    return await action.RunAsync(new RunNowActionContext(scope.ServiceProvider,
      new RunRequest { RequestId = Guid.Empty, Kind = kind, TargetRole = StartupDuties.MAINTAINER, Targets = [name], OriginServiceId = origin },
      RunRequestHost.Start, CancellationToken.None));
  }

  [Test]
  public async Task TheWorkerPipeline_RegistersEveryIntegrityCheck_AndEveryTimedWorkerAsync() {
    await using var provider = _pipeline();

    var actions = provider.GetServices<IRunNowAction>().ToList();

    await Assert.That(actions.Where(a => a.Kind == RunRequestKinds.INTEGRITY).Select(a => a.Name))
      .IsEquivalentTo(RunIntegrityNowCommand.Checks);
    await Assert.That(actions.Where(a => a.Kind == RunRequestKinds.WORKER).Select(a => a.Name)).IsEquivalentTo(_workerNames)
      .Because("the orphan janitor, subject retention and durable-signal retention are registered where their workers are");
    await Assert.That(actions.Where(a => a.AcceptsOrigin).Select(a => a.Name))
      .IsEquivalentTo([RunNowActionNames.DEEP_AUDIT, RunNowActionNames.FULL_HISTORY_COMPARE]);
  }

  [Test]
  public async Task EachIntegrityCheck_RunsItsWorkersPass_OnTheDutyHolderAsync() {
    await using var provider = _pipeline(new() {
      ["Whizbang:StreamIntegrity:FullHistoryCompare:Enabled"] = "true",
      ["Whizbang:StreamIntegrity:SealRecheck:Enabled"] = "true",
      ["Whizbang:StreamIntegrity:RepairMode"] = "AutoRepairCapped",
    });

    foreach (var check in RunIntegrityNowCommand.Checks) {
      var result = await _runAsync(provider, RunRequestKinds.INTEGRITY, check);
      await Assert.That(result.Outcome).IsEqualTo(RunTaskOutcome.Ran).Because($"{check} resolves its worker and runs one pass");
    }
    await Assert.That((await _runAsync(provider, RunRequestKinds.INTEGRITY, RunNowActionNames.INTEGRITY_DELIVERY)).Detail)
      .IsEqualTo("0 deliveries ended");
    await Assert.That((await _runAsync(provider, RunRequestKinds.INTEGRITY, RunNowActionNames.ORIGIN_REATTRIBUTION)).Detail)
      .IsEqualTo("0 batches applied");
  }

  [Test]
  public async Task AChecksThatIsOff_IsSkippedBySwitchName_NotRunAsync() {
    await using var provider = _pipeline(new() {
      ["Whizbang:StreamIntegrity:LedgerRecheckEnabled"] = "false",
    });

    var compare = await _runAsync(provider, RunRequestKinds.INTEGRITY, RunNowActionNames.FULL_HISTORY_COMPARE);
    var recheck = await _runAsync(provider, RunRequestKinds.INTEGRITY, RunNowActionNames.SEAL_RECHECK);
    var ledger = await _runAsync(provider, RunRequestKinds.INTEGRITY, RunNowActionNames.LEDGER_RECHECK);
    var drain = await _runAsync(provider, RunRequestKinds.INTEGRITY, RunNowActionNames.REPAIR_DRAIN);

    await Assert.That(compare.Outcome).IsEqualTo(RunTaskOutcome.Skipped);
    await Assert.That(compare.Detail!).Contains("FullHistoryCompare:Enabled");
    await Assert.That(recheck.Detail!).Contains("SealRecheck:Enabled");
    await Assert.That(ledger.Detail!).Contains("LedgerRecheckEnabled");
    await Assert.That(drain.Detail!).Contains("AutoRepairCapped");
  }

  [Test]
  public async Task AuditOffTurnsTheLedgerRecheckOffTooAsync() {
    await using var provider = _pipeline(new() { ["Whizbang:StreamIntegrity:AuditEnabled"] = "false" });

    var ledger = await _runAsync(provider, RunRequestKinds.INTEGRITY, RunNowActionNames.LEDGER_RECHECK);

    await Assert.That(ledger.Outcome).IsEqualTo(RunTaskOutcome.Skipped);
  }

  [Test]
  public async Task EachWorkerName_RunsItsWorkersPass_OnTheDutyHolderAsync() {
    await using var provider = _pipeline();

    foreach (var name in _workerNames.Where(n => n != RunNowActionNames.TABLE_REWRITE)) {
      var result = await _runAsync(provider, RunRequestKinds.WORKER, name);
      await Assert.That(result.Outcome).IsNotEqualTo(RunTaskOutcome.Failed).Because($"{name} resolves its worker and runs one pass");
    }
    await Assert.That((await _runAsync(provider, RunRequestKinds.WORKER, RunNowActionNames.SUBSCRIPTION_BACKFILL)).Detail)
      .IsEqualTo("a backfill is running: False");
  }

  [Test]
  public async Task ATableRewrite_RunsOnlyInsideTheMaintenanceWindowAsync() {
    await using var none = _pipeline();
    await using var outside = _pipeline(new() { ["Whizbang:RunRequests:MaintenanceWindowStart"] = "02:00:00" });
    await using var inside = _pipeline(new() { ["Whizbang:RunRequests:MaintenanceWindowStart"] = "08:30:00" });

    var unconfigured = await _runAsync(none, RunRequestKinds.WORKER, RunNowActionNames.TABLE_REWRITE);
    var closed = await _runAsync(outside, RunRequestKinds.WORKER, RunNowActionNames.TABLE_REWRITE);
    var open = await _runAsync(inside, RunRequestKinds.WORKER, RunNowActionNames.TABLE_REWRITE);

    await Assert.That(unconfigured.Outcome).IsEqualTo(RunTaskOutcome.Refused);
    await Assert.That(unconfigured.Detail!).Contains("none is configured (Whizbang:RunRequests:MaintenanceWindowStart)");
    await Assert.That(closed.Outcome).IsEqualTo(RunTaskOutcome.Refused);
    await Assert.That(closed.Detail!).Contains("opens daily at 02:00 UTC");
    await Assert.That(open.Outcome).IsEqualTo(RunTaskOutcome.Skipped)
      .Because("inside the window the recorded rewrite step runs; with no coordinator it has nothing to rewrite");
  }

  [Test]
  [Arguments(StartupStepOutcome.Completed, RunTaskOutcome.Ran)]
  [Arguments(StartupStepOutcome.Skipped, RunTaskOutcome.Skipped)]
  public async Task ATableRewriteInsideTheWindow_ReportsTheRewriteStepsOutcomeAsync(StartupStepOutcome step, RunTaskOutcome expected) {
    await using var provider = _windowWithStep(new StartupStepReport(step, step == StartupStepOutcome.Skipped ? null : "rewrote wh_inbox"));

    var result = await _runAsync(provider, RunRequestKinds.WORKER, RunNowActionNames.TABLE_REWRITE);

    await Assert.That(result.Outcome).IsEqualTo(expected);
    await Assert.That(result.Detail).IsEqualTo(step == StartupStepOutcome.Skipped ? "the table rewrite step skipped" : "rewrote wh_inbox");
  }

  [Test]
  public async Task ATableRewriteThatFails_FailsItsTaskAsync() {
    await using var provider = _windowWithStep(new StartupStepReport(StartupStepOutcome.Failed, "lock timeout"));

    await Assert.That(() => _runAsync(provider, RunRequestKinds.WORKER, RunNowActionNames.TABLE_REWRITE))
      .Throws<InvalidOperationException>().WithMessageContaining("lock timeout");
  }

  [Test]
  public async Task WithNoRewriteStep_ATableRewriteIsSkippedAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:RunRequests:MaintenanceWindowStart"] = "08:30:00",
    }).Build());
    services.AddWhizbangRunRequests();
    await using var provider = services.BuildServiceProvider();

    var result = await _runAsync(provider, RunRequestKinds.WORKER, RunNowActionNames.TABLE_REWRITE);

    await Assert.That(result.Outcome).IsEqualTo(RunTaskOutcome.Skipped);
    await Assert.That(result.Detail).IsEqualTo("no table rewrite step is registered in this host");
  }

  [Test]
  public async Task TheOrphanInboxJanitor_IsANameOnlyWhereTheJanitorIsRegisteredAsync() {
    await using var provider = _pipeline(register: s => s.AddOrphanInboxJanitor());

    var result = await _runAsync(provider, RunRequestKinds.WORKER, RunNowActionNames.ORPHAN_INBOX_JANITOR);

    await Assert.That(result.Outcome).IsEqualTo(RunTaskOutcome.Ran);
    await Assert.That(result.Detail).IsEqualTo("0 orphan inbox rows purged").Because("with no coordinator the purge removes nothing");
  }

  [Test]
  public async Task TheOrphanInboxJanitor_WithACoordinator_PurgesTheRowsOfTypesNothingHandlesAsync() {
    var coordinator = new PurgingCoordinator();
    await using var provider = _pipeline(register: s => {
      s.AddSingleton<IWorkCoordinator>(coordinator);
      s.AddOrphanInboxJanitor();
    });

    var result = await _runAsync(provider, RunRequestKinds.WORKER, RunNowActionNames.ORPHAN_INBOX_JANITOR);

    await Assert.That(result.Detail).IsEqualTo("0 orphan inbox rows purged")
      .Because("a service that handles nothing refuses to purge, so a cold start never empties its inbox");
  }

  [Test]
  [Arguments(false, RunTaskOutcome.Ran)]
  [Arguments(true, RunTaskOutcome.Skipped)]
  public async Task SubjectRetention_IsANameWhereDataProtectionIsRegistered_AndSaysWhenAnotherInstanceSweptAsync(
      bool heldElsewhere, RunTaskOutcome expected) {
    var sweeper = new CountingSweeper(heldElsewhere);
    await using var provider = _pipeline(register: s => {
      s.AddSingleton<ISubjectRetentionSweeper>(sweeper);
      s.AddWhizbangSubjectKeyStore(_ => throw new InvalidOperationException("the key store is not needed by the sweep's action"));
    });

    var result = await _runAsync(provider, RunRequestKinds.WORKER, RunNowActionNames.SUBJECT_RETENTION);

    await Assert.That(result.Outcome).IsEqualTo(expected);
    await Assert.That(sweeper.Sweeps).IsEqualTo(1);
  }

  private static ServiceProvider _windowWithStep(StartupStepReport report) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:RunRequests:MaintenanceWindowStart"] = "08:30:00",
    }).Build());
    services.AddWhizbangRunRequests();
    services.AddSingleton<IStartupStep>(new FakeRewriteStep(report));
    return services.BuildServiceProvider();
  }

  private sealed class FakeRewriteStep(StartupStepReport report) : IStartupStep {
    public StartupStepDescriptor Descriptor { get; } = new() { Name = FrameworkStartupSteps.REWRITE };
    public ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) => ValueTask.FromResult(report);
  }

  private sealed class PurgingCoordinator : NoOpWorkCoordinator, IWorkCoordinator;

  private sealed class CountingSweeper(bool heldElsewhere) : ISubjectRetentionSweeper {
    public int Sweeps { get; private set; }
    public ValueTask<SubjectRetentionSweepResult> SweepAsync(bool dryRun = false, CancellationToken cancellationToken = default) {
      Sweeps++;
      return ValueTask.FromResult(new SubjectRetentionSweepResult(dryRun, []) { HeldElsewhere = heldElsewhere });
    }
  }
}
