// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Helpers;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Tests.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A maintenance step learns which pass it is running in (#2752): what triggered the pass, how the idle gate admitted
/// it, when it started, this instance's role, and how many steps run in it.
/// </summary>
/// <remarks>
/// Every trigger the cycle has reaches the step with its own context: the first pass after the host started, every
/// later pass on the interval, and a step run directly outside the cycle. Every admission does too: settled, not
/// measured, forced through after repeated deferrals, and ungated when no housekeeping coordinator is registered. A
/// deferred tick is not a pass: it runs no step and does not count, so the first pass after a start stays the first
/// even when the gate held the first ticks back.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceRunContext.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
/// <docs>fundamentals/workers/maintenance-steps#the-run-context</docs>
[Category("Core")]
[Category("Workers")]
public class MaintenanceRunContextTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);

  /// <summary>A step that keeps the context of every run it was given.</summary>
  public sealed class ContextRecordingStep : IMaintenanceStep {
    public List<MaintenanceRunContext> Runs { get; } = [];
    public List<bool> ResolvedAScopedService { get; } = [];
    public string Name => "context-recording";
    public Task RunAsync(MaintenanceRunContext context) {
      Runs.Add(context);
      ResolvedAScopedService.Add(context.Services.GetService<ScopeMarker>() is not null);
      return Task.CompletedTask;
    }
  }

  private sealed class ThrowingStep : IMaintenanceStep {
    public string Name => "throwing";
    public Task RunAsync(MaintenanceRunContext context) => throw new InvalidOperationException("boom");
  }

  public sealed class ScopeMarker;

  /// <summary>A coordinator whose settledness reading the test sets; null reads as not measured.</summary>
  private sealed class GatedCoordinator : IWorkCoordinator {
    public Func<ServiceBacklog?> Backlog { get; set; } = () => null;
    public ValueTask<ServiceBacklog?> CountServiceBacklogAsync(CancellationToken cancellationToken = default)
      => ValueTask.FromResult(Backlog());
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

  private static readonly ServiceBacklog _settled = new();
  private static readonly ServiceBacklog _busy = new() { UnprocessedInboxRows = 25 };

  private sealed record Rig(
    MaintenanceWorker Worker, ContextRecordingStep Step, GatedCoordinator Coordinator,
    CapturingLogger<MaintenanceWorker> Logger, FakeTimeProvider Clock);

  private static Rig _build(
      HousekeepingCoordinator? housekeeping = null, MaintenanceMetrics? metrics = null,
      DutyHolderWorker? holder = null, IMaintenanceStep[]? extraSteps = null) {
    var clock = new FakeTimeProvider(_start);
    var coordinator = new GatedCoordinator();
    var step = new ContextRecordingStep();
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<TimeProvider>(clock);
    services.AddScoped<ScopeMarker>();
    foreach (var extra in extraSteps ?? []) {
      services.AddSingleton(extra);
    }
    services.AddSingleton<IMaintenanceStep>(step);
    if (holder is not null) {
      services.AddSingleton(holder);
    }
    var sp = services.BuildServiceProvider();
    var logger = new CapturingLogger<MaintenanceWorker>();
    var worker = new MaintenanceWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 7 }),
      logger, metrics, housekeeping);
    return new Rig(worker, step, coordinator, logger, clock);
  }

  private static HousekeepingCoordinator _gate(int? maxConsecutiveDeferrals = null) {
    var settings = new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero };
    if (maxConsecutiveDeferrals is { } max) {
      settings.MaxConsecutiveDeferrals = max;
    }
    return new HousekeepingCoordinator(settings);
  }

  [Test]
  public async Task TheFirstPass_IsFirstAfterStart_AndEveryLaterPassIsOnTheIntervalAsync() {
    var rig = _build();

    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);
    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);
    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(rig.Step.Runs.Select(r => r.Trigger).ToArray()).IsEquivalentTo(
      [MaintenanceRunTrigger.FirstAfterStart, MaintenanceRunTrigger.Interval, MaintenanceRunTrigger.Interval])
      .Because("a step that should run once after a deploy needs to know which pass is the first");
    await Assert.That(rig.Step.Runs.Select(r => r.Pass).ToArray()).IsEquivalentTo(new long[] { 1, 2, 3 });
  }

  [Test]
  public async Task WithoutAHousekeepingCoordinator_ThePassIsUngatedAsync() {
    var rig = _build();

    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(rig.Step.Runs.Single().Admission).IsEqualTo(MaintenanceRunAdmission.Ungated)
      .Because("no idle gate was asked, so the pass is neither settled nor forced");
  }

  [Test]
  public async Task ASettledService_AdmitsThePassAsSettledAsync() {
    var rig = _build(_gate());
    rig.Coordinator.Backlog = () => _settled;

    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(rig.Step.Runs.Single().Admission).IsEqualTo(MaintenanceRunAdmission.Settled);
  }

  [Test]
  public async Task AnUnmeasuredService_AdmitsThePassAsUnmeasuredAsync() {
    var rig = _build(_gate());

    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(rig.Step.Runs.Single().Admission).IsEqualTo(MaintenanceRunAdmission.Unmeasured)
      .Because("a backend that cannot report settledness runs the pass ungauged, and a step may want to know");
  }

  [Test]
  public async Task AServiceThatNeverSettles_ForcesThePassThrough_AndTheDeferredTickIsNotAPassAsync() {
    var rig = _build(_gate(maxConsecutiveDeferrals: 1));
    rig.Coordinator.Backlog = () => _busy;

    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);
    await Assert.That(rig.Step.Runs).IsEmpty().Because("a deferred tick runs no step");

    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    var run = rig.Step.Runs.Single();
    await Assert.That(run.Admission).IsEqualTo(MaintenanceRunAdmission.ForcedAfterDeferrals)
      .Because("a step that does heavy work only on a settled pass must be able to tell a forced one");
    await Assert.That(run.Trigger).IsEqualTo(MaintenanceRunTrigger.FirstAfterStart)
      .Because("the deferred tick ran nothing, so this is still the first pass after the start");
    await Assert.That(run.Pass).IsEqualTo(1L);
  }

  [Test]
  public async Task TheContext_CarriesTheCyclesFacts_ScopeClockTokenIntervalAndStepCountAsync() {
    var rig = _build(extraSteps: [new ThrowingStep()]);
    using var cts = new CancellationTokenSource();

    await rig.Worker.RunMaintenanceOnceAsync(cts.Token);

    var run = rig.Step.Runs.Single();
    await Assert.That(run.StartedAt).IsEqualTo(_start).Because("the pass starts on the host's clock");
    await Assert.That(rig.Step.ResolvedAScopedService.Single()).IsTrue()
      .Because("a step resolves scoped services from the cycle's scope");
    await Assert.That(run.CancellationToken).IsEqualTo(cts.Token);
    await Assert.That(run.Interval).IsEqualTo(TimeSpan.FromMinutes(7));
    await Assert.That(run.StepCount).IsEqualTo(2);
    await Assert.That(run.Role).IsEqualTo(MaintenanceRunRole.EveryInstance)
      .Because("with no duty loop every instance runs the cycle");
  }

  [Test]
  public async Task OnTheMaintainerDutysHolder_TheRoleIsTheHolderAsync() {
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    var rig = _build(holder: holder);

    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(rig.Step.Runs.Single().Role).IsEqualTo(MaintenanceRunRole.MaintainerDutyHolder)
      .Because("with the duty assigned, this pass is the fleet's only one");
  }

  [Test]
  public async Task AThrowingStep_DoesNotStopTheStepsAfterItAsync() {
    var rig = _build(extraSteps: [new ThrowingStep()]);

    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(rig.Step.Runs).Count().IsEqualTo(1)
      .Because("the step registered after the throwing one still runs, with its context");
    await Assert.That(rig.Logger.Snapshot().Any(e => e.Level == LogLevel.Warning && e.Message.Contains("throwing", StringComparison.Ordinal)))
      .IsTrue();
  }

  [Test]
  public async Task EachPass_LogsItsTriggerAndAdmissionAsync() {
    var rig = _build(_gate(maxConsecutiveDeferrals: 1));
    rig.Coordinator.Backlog = () => _busy;

    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);
    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    var passes = rig.Logger.Snapshot().Where(e => e.Message.StartsWith("Maintenance pass", StringComparison.Ordinal)).ToList();
    await Assert.That(passes).Count().IsEqualTo(1).Because("a deferred tick is not a pass and logs none");
    await Assert.That(passes[0].Level).IsEqualTo(LogLevel.Information);
    await Assert.That(passes[0].Message).Contains("FirstAfterStart");
    await Assert.That(passes[0].Message).Contains("ForcedAfterDeferrals");
    await Assert.That(passes[0].Message).Contains("EveryInstance");
  }

  [Test]
  [NotInParallel("Metrics")]
  public async Task EachPass_IsCounted_TaggedByTriggerAndAdmissionAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new MaintenanceMetrics(new WhizbangMetrics(factory));
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    var rig = _build(_gate(), metrics);
    rig.Coordinator.Backlog = () => _settled;

    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);
    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    double Count(string trigger, string admission) => helper.GetByName("whizbang.maintenance.passes")
      .Where(m => Equals(m.Tags.GetValueOrDefault("trigger"), trigger) && Equals(m.Tags.GetValueOrDefault("admission"), admission))
      .Sum(m => m.Value);
    await Assert.That(Count("FirstAfterStart", "Settled")).IsEqualTo(1d);
    await Assert.That(Count("Interval", "Settled")).IsEqualTo(1d);
    await Assert.That(Count("Interval", "ForcedAfterDeferrals")).IsEqualTo(0d)
      .Because("every trigger and admission series exists at zero, so a forced pass shows as a rise from zero");
    await Assert.That(helper.GetByName("whizbang.maintenance.passes").Any(m =>
      Equals(m.Tags.GetValueOrDefault("trigger"), "Interval") && Equals(m.Tags.GetValueOrDefault("admission"), "ForcedAfterDeferrals")))
      .IsTrue();
  }

  [Test]
  public async Task AnInstanceWithoutTheTurn_RunsNoPass_AndCountsNoneAsync() {
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: false);
    var rig = _build(holder: holder);

    await rig.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(rig.Step.Runs).IsEmpty();
    await Assert.That(rig.Logger.Snapshot().Any(e => e.Message.StartsWith("Maintenance pass", StringComparison.Ordinal))).IsFalse();
  }
}
