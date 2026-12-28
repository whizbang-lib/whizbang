// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.RunRequests;

/// <summary>
/// #3290: on-demand runs are turn-key: <c>AddWhizbang</c>'s worker pipeline registers the intake, executor,
/// default authorizer, options and the framework's actions once, every option binds from configuration with a working
/// default, and the commands are control-plane system commands.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#configuration</docs>
/// <code-under-test>src/Whizbang.Core/RunRequests/RunRequestServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/RunRequests/RunRequestOptions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/RunRequests/RunNowAction.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Commands/System/RunNowCommands.cs</code-under-test>
[Category("Workers")]
public sealed class RunRequestRegistrationTests {
  [Test]
  public async Task AddWhizbangRunRequests_RegistersEverythingOnce_AndBindsItsOptionsAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:RunRequests:Enabled"] = "false",
      ["Whizbang:RunRequests:Lease"] = "00:05:00",
      ["Whizbang:RunRequests:MaxRequestsPerTick"] = "3",
      ["Whizbang:RunRequests:MaxTargets"] = "8",
      ["Whizbang:RunRequests:MaintenanceWindowStart"] = "02:30:00",
      ["Whizbang:RunRequests:MaintenanceWindowDuration"] = "01:00:00",
    }).Build());

    services.AddWhizbangRunRequests();
    var actions = services.Count(d => d.ServiceType == typeof(IRunNowAction));
    services.AddWhizbangRunRequests();

    await Assert.That(services.Count(d => d.ServiceType == typeof(IRunNowAction))).IsEqualTo(actions)
      .Because("a second registration adds nothing");
    await Assert.That(services.Count(d => d.ServiceType == typeof(IMaintenanceTickStep))).IsEqualTo(0)
      .Because("#3344: a tick step runs on the tick's lane slot, which what a request runs may ask for; the worker runs requests itself");
    await using var provider = services.BuildServiceProvider();
    var options = provider.GetRequiredService<IOptions<RunRequestOptions>>().Value;
    await Assert.That(options.Enabled).IsFalse();
    await Assert.That(options.Lease).IsEqualTo(TimeSpan.FromMinutes(5));
    await Assert.That(options.MaxRequestsPerTick).IsEqualTo(3);
    await Assert.That(options.MaxTargets).IsEqualTo(8);
    await Assert.That(options.MaintenanceWindowStart).IsEqualTo(new TimeSpan(2, 30, 0));
    await Assert.That(options.MaintenanceWindowDuration).IsEqualTo(TimeSpan.FromHours(1));
    await Assert.That(provider.GetRequiredService<IRunRequestAuthorizer>()).IsTypeOf<DefaultRunRequestAuthorizer>();
    await Assert.That(() => RunRequestServiceCollectionExtensions.AddWhizbangRunRequests(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task WithNothingConfigured_TheOptionsHaveWorkingDefaultsAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangRunRequests();
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<IOptions<RunRequestOptions>>().Value;

    await Assert.That(options.Enabled).IsTrue();
    await Assert.That(options.Lease).IsEqualTo(TimeSpan.FromMinutes(15));
    await Assert.That(options.MaxRequestsPerTick).IsEqualTo(10);
    await Assert.That(options.MaxTargets).IsEqualTo(64);
    await Assert.That(options.MaintenanceWindowStart).IsNull().Because("no window means a table rewrite is refused");
    await Assert.That(options.MaintenanceWindowDuration).IsEqualTo(TimeSpan.FromHours(2));
  }

  [Test]
  public async Task TheWorkerPipeline_RegistersRunRequests_SoAHostRegistersNothingAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());

    services.AddWhizbangWorkers();

    await Assert.That(services.Any(d => d.ServiceType == typeof(RunRequestExecutor))).IsTrue();
    await Assert.That(services.Any(d => d.ServiceType == typeof(RunRequestIntake))).IsTrue();
  }

  [Test]
  public async Task AddRunRequestAuthorizer_ReplacesTheDefaultAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangRunRequests();

    services.AddRunRequestAuthorizer<OnlyMaintenance>();

    await using var provider = services.BuildServiceProvider();
    await Assert.That(provider.GetServices<IRunRequestAuthorizer>().Single()).IsTypeOf<OnlyMaintenance>();
    await Assert.That(() => RunRequestServiceCollectionExtensions.AddRunRequestAuthorizer<OnlyMaintenance>(null!))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheCommands_AreControlPlaneSystemCommands_ThatRecordTheirRequestAsync() {
    var id = Guid.Parse("04000000-0000-0000-0000-000000000001");
    var origin = Guid.Parse("0a000000-0000-0000-0000-00000000000a");

    var maintenance = new RunMaintenanceNowCommand(["perform_maintenance"]) {
      SkipIdleGate = true,
      ReportBack = true,
      Reason = "why",
      RequestedBy = "who",
    }.ToSubmission(id);
    var all = new RunMaintenanceNowCommand().ToSubmission(id);
    var integrity = new RunIntegrityNowCommand(RunNowActionNames.DEEP_AUDIT, origin) { ReportBack = true, Reason = "r", RequestedBy = "b" }
      .ToSubmission(id);
    var noCheck = new RunIntegrityNowCommand(" ").ToSubmission(id);
    var worker = new RunWorkerNowCommand([RunNowActionNames.SUBJECT_RETENTION]) { ReportBack = true, Reason = "r", RequestedBy = "b" }
      .ToSubmission(id);
    var noWorkers = new RunWorkerNowCommand(null!).ToSubmission(id);

    await Assert.That(maintenance).IsEqualTo(new RunRequestSubmission {
      RequestId = id,
      Kind = RunRequestKinds.MAINTENANCE,
      Targets = maintenance.Targets,
      SkipIdleGate = true,
      ReportBack = true,
      Reason = "why",
      RequestedBy = "who",
    });
    await Assert.That(maintenance.Targets).IsEquivalentTo(["perform_maintenance"]);
    await Assert.That(all.Targets).IsEmpty();
    await Assert.That(integrity.Kind).IsEqualTo(RunRequestKinds.INTEGRITY);
    await Assert.That(integrity.Targets).IsEquivalentTo([RunNowActionNames.DEEP_AUDIT]);
    await Assert.That(integrity.OriginServiceId).IsEqualTo(origin);
    await Assert.That(integrity.ReportBack).IsTrue();
    await Assert.That(integrity.Reason).IsEqualTo("r");
    await Assert.That(integrity.RequestedBy).IsEqualTo("b");
    await Assert.That(noCheck.Targets).IsEmpty();
    await Assert.That(worker.Kind).IsEqualTo(RunRequestKinds.WORKER);
    await Assert.That(worker.Targets).IsEquivalentTo([RunNowActionNames.SUBJECT_RETENTION]);
    await Assert.That(worker.ReportBack).IsTrue();
    await Assert.That(worker.Reason).IsEqualTo("r");
    await Assert.That(worker.RequestedBy).IsEqualTo("b");
    await Assert.That(noWorkers.Targets).IsEmpty();
    await Assert.That(maintenance.TargetRole).IsEqualTo(Whizbang.Core.Startup.StartupDuties.MAINTAINER);
    foreach (var type in new[] { typeof(RunMaintenanceNowCommand), typeof(RunIntegrityNowCommand), typeof(RunWorkerNowCommand) }) {
      await Assert.That(ControlPlaneTypeRegistry.IsControlPlane(TypeNameFormatter.Format(type))).IsTrue()
        .Because("operator intent with no user behind it is control-plane traffic, as every system command is");
    }
    await Assert.That(RunIntegrityNowCommand.Checks).IsEquivalentTo([
      "checkpoint", "deep-audit", "full-history-compare", "seal-recheck", "ledger-recheck", "repair-drain",
      "integrity-delivery", "origin-reattribution",
    ]);
  }

  [Test]
  public async Task TheCompletionEvent_RoundTripsThroughJsonAsync() {
    var completed = new RunRequestCompleted(Guid.Parse("04000000-0000-0000-0000-000000000002"), RunRequestKinds.WORKER,
      RunRequestStatus.Failed, [new RunTaskResult("a", RunTaskOutcome.Failed, 12, "boom")], "failed: a", "svc", RunRequestHost.Start);

    var json = JsonSerializer.Serialize(completed, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    var back = JsonSerializer.Deserialize<RunRequestCompleted>(json, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions())!;

    await Assert.That(back.RequestId).IsEqualTo(completed.RequestId);
    await Assert.That(back.Status).IsEqualTo(RunRequestStatus.Failed);
    await Assert.That(back.Results.Single()).IsEqualTo(completed.Results[0]);
  }

  [Test]
  [Arguments(1, 59, true)]
  [Arguments(2, 30, true)]
  [Arguments(0, 59, false)]
  [Arguments(3, 0, false)]
  public async Task TheMaintenanceWindow_HoldsFromItsStartForItsDuration_AcrossMidnightAsync(int hour, int minute, bool inside) {
    var options = new RunRequestOptions { MaintenanceWindowStart = new TimeSpan(1, 0, 0), MaintenanceWindowDuration = TimeSpan.FromHours(2) };
    var acrossMidnight = new RunRequestOptions { MaintenanceWindowStart = new TimeSpan(23, 0, 0), MaintenanceWindowDuration = TimeSpan.FromHours(2) };

    await Assert.That(options.IsInsideMaintenanceWindow(new DateTimeOffset(2026, 12, 23, hour, minute, 0, TimeSpan.Zero))).IsEqualTo(inside);
    await Assert.That(acrossMidnight.IsInsideMaintenanceWindow(new DateTimeOffset(2026, 12, 23, 0, 30, 0, TimeSpan.Zero))).IsTrue();
    await Assert.That(acrossMidnight.IsInsideMaintenanceWindow(new DateTimeOffset(2026, 12, 23, 22, 59, 0, TimeSpan.Zero))).IsFalse();
    await Assert.That(new RunRequestOptions().IsInsideMaintenanceWindow(RunRequestHost.Start)).IsFalse();
    await Assert.That(new RunRequestOptions { MaintenanceWindowStart = TimeSpan.Zero, MaintenanceWindowDuration = TimeSpan.Zero }
      .IsInsideMaintenanceWindow(RunRequestHost.Start)).IsFalse();
  }

  [Test]
  public async Task AddRunNowAction_RegistersEachKindAndNameOnce_AndTheActionRunsItsDelegateAsync() {
    var services = new ServiceCollection();
    var calls = 0;

    services.AddRunNowAction("worker", "custom", _ => {
      calls++;
      return Task.FromResult(RunNowActionResult.Refused("not now"));
    }, acceptsOrigin: true);
    services.AddRunNowAction("worker", "custom", _ => Task.FromResult(RunNowActionResult.Ran()));
    services.AddRunNowAction("integrity", "custom", _ => Task.FromResult(RunNowActionResult.Ran()));

    await using var provider = services.BuildServiceProvider();
    var actions = provider.GetServices<IRunNowAction>().ToList();
    await Assert.That(actions).Count().IsEqualTo(2).Because("the same kind and name registered twice is one action");
    var custom = actions.Single(a => a.Kind == "worker");
    await Assert.That(custom.AcceptsOrigin).IsTrue();
    var result = await custom.RunAsync(new RunNowActionContext(provider,
      new RunRequest { RequestId = Guid.Empty, Kind = "worker", TargetRole = "maintainer" }, RunRequestHost.Start, CancellationToken.None));
    await Assert.That(result).IsEqualTo(new RunNowActionResult(RunTaskOutcome.Refused, "not now"));
    await Assert.That(calls).IsEqualTo(1);
    await Assert.That(() => custom.RunAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => RunRequestServiceCollectionExtensions.AddRunNowAction(null!, "k", "n", _ => Task.FromResult(RunNowActionResult.Ran())))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new RunNowAction(" ", "n", _ => Task.FromResult(RunNowActionResult.Ran()))).Throws<ArgumentException>();
    await Assert.That(() => new RunNowAction("k", " ", _ => Task.FromResult(RunNowActionResult.Ran()))).Throws<ArgumentException>();
    await Assert.That(() => new RunNowAction("k", "n", null!)).Throws<ArgumentNullException>();
  }

  private sealed class OnlyMaintenance : IRunRequestAuthorizer {
    public ValueTask<RunRequestAuthorization> AuthorizeAsync(RunRequestSubmission submission, CancellationToken cancellationToken) =>
      ValueTask.FromResult(submission.Kind == RunRequestKinds.MAINTENANCE
        ? RunRequestAuthorization.Allow()
        : RunRequestAuthorization.Reject("maintenance only"));
  }
}
