// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// An application adds a maintenance step with one call (#2752), and can run a step directly, outside the cycle.
/// </summary>
/// <remarks>
/// The registration is idempotent and needs nothing besides <c>AddWhizbang()</c>: the cycle that runs the step is
/// already registered there. A step is registered scoped, so it may take scoped services such as a database context
/// from the cycle's scope. A step run directly gets a context that says so.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceStepServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceStepExtensions.cs</code-under-test>
/// <docs>fundamentals/workers/maintenance-steps#registering-a-step</docs>
[Category("Core")]
[Category("Workers")]
public class MaintenanceStepRegistrationTests {
  /// <summary>An application's step, as the docs page shows it.</summary>
  public sealed class NightlyReportStep : IMaintenanceStep {
    public List<MaintenanceRunContext> Runs { get; } = [];
    public string Name => "nightly-report";
    public Task RunAsync(MaintenanceRunContext context) {
      ArgumentNullException.ThrowIfNull(context);
      if (context.Admission == MaintenanceRunAdmission.ForcedAfterDeferrals) {
        return Task.CompletedTask;   // heavy work waits for a settled pass
      }
      Runs.Add(context);
      return Task.CompletedTask;
    }
  }

  [Test]
  public async Task AddMaintenanceStep_RegistersTheStepScoped_AndOnceHoweverOftenItIsCalledAsync() {
    var services = new ServiceCollection();

    services.AddMaintenanceStep<NightlyReportStep>();
    services.AddMaintenanceStep<NightlyReportStep>();

    var registered = services.Where(d => d.ServiceType == typeof(IMaintenanceStep)).ToList();
    await Assert.That(registered).Count().IsEqualTo(1)
      .Because("a library and the application may both add the same step; it must run once per pass");
    await Assert.That(registered[0].ImplementationType).IsEqualTo(typeof(NightlyReportStep));
    await Assert.That(registered[0].Lifetime).IsEqualTo(ServiceLifetime.Scoped)
      .Because("a step runs in the cycle's scope and may take scoped services");
  }

  [Test]
  public async Task AddMaintenanceStep_ReturnsTheCollection_ForChainingAsync() {
    var services = new ServiceCollection();

    var returned = services.AddMaintenanceStep<NightlyReportStep>();

    await Assert.That(returned).IsSameReferenceAs(services);
  }

  [Test]
  public async Task AddMaintenanceStep_RefusesANullCollectionAsync() {
    await Assert.That(() => MaintenanceStepServiceCollectionExtensions.AddMaintenanceStep<NightlyReportStep>(null!))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AfterAddWhizbang_AnAddedStep_IsRunByTheRegisteredCycle_WithNoOtherWiringAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbang();
    services.AddMaintenanceStep<NightlyReportStep>();
    await using var sp = services.BuildServiceProvider();

    await Assert.That(sp.GetService<MaintenanceWorker>()).IsNotNull()
      .Because("AddWhizbang registers the cycle that runs every step");
    await using var scope = sp.CreateAsyncScope();
    await Assert.That(scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<NightlyReportStep>()).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ADirectRun_GetsADirectUngatedContext_OnTheHostsClockAsync() {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero));
    await using var sp = new ServiceCollection().AddSingleton<TimeProvider>(clock).BuildServiceProvider();
    var step = new NightlyReportStep();
    using var cts = new CancellationTokenSource();

    await step.RunAsync(sp, cts.Token);

    var run = step.Runs.Single();
    await Assert.That(run.Trigger).IsEqualTo(MaintenanceRunTrigger.Direct)
      .Because("a step run outside the cycle, from a test or a tool, must not pass for a cycle's pass");
    await Assert.That(run.Admission).IsEqualTo(MaintenanceRunAdmission.Ungated);
    await Assert.That(run.Pass).IsEqualTo(0L);
    await Assert.That(run.StepCount).IsEqualTo(1);
    await Assert.That(run.Interval).IsEqualTo(TimeSpan.Zero);
    await Assert.That(run.StartedAt).IsEqualTo(clock.GetUtcNow());
    await Assert.That(run.Services).IsSameReferenceAs(sp);
    await Assert.That(run.CancellationToken).IsEqualTo(cts.Token);
    await Assert.That(run.Role).IsEqualTo(MaintenanceRunRole.EveryInstance);
  }

  [Test]
  public async Task ADirectRun_WithoutARegisteredClock_UsesTheSystemClockAsync() {
    await using var sp = new ServiceCollection().BuildServiceProvider();
    var step = new NightlyReportStep();

    await step.RunAsync(sp, CancellationToken.None);

    var startedAt = step.Runs.Single().StartedAt;
    await Assert.That(startedAt).IsNotEqualTo(DateTimeOffset.MinValue)
      .Because("with no registered clock the start time still comes from a real clock, never left unset");
    await Assert.That(startedAt.Offset).IsEqualTo(TimeSpan.Zero)
      .Because("the start time is read as UTC, like every pass's");
  }

  [Test]
  [Arguments(true, MaintenanceRunRole.MaintainerDutyHolder)]
  [Arguments(false, MaintenanceRunRole.EveryInstance)]
  public async Task ADirectRun_ReportsTheMaintainerDutyAsHeldOnlyWhenItIsAsync(bool holds, MaintenanceRunRole expected) {
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: holds);
    await using var sp = new ServiceCollection().AddSingleton(holder).BuildServiceProvider();
    var step = new NightlyReportStep();

    await step.RunAsync(sp, CancellationToken.None);

    await Assert.That(step.Runs.Single().Role).IsEqualTo(expected);
  }

  [Test]
  public async Task ADirectRun_WithADutyLoopThatDoesNotManageTheMaintainerDuty_IsEveryInstanceAsync() {
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true, role: StartupDuties.MIGRATOR);
    await using var sp = new ServiceCollection().AddSingleton(holder).BuildServiceProvider();
    var step = new NightlyReportStep();

    await step.RunAsync(sp, CancellationToken.None);

    await Assert.That(step.Runs.Single().Role).IsEqualTo(MaintenanceRunRole.EveryInstance);
  }

  [Test]
  public async Task ADirectRun_RefusesNullsAsync() {
    await using var sp = new ServiceCollection().BuildServiceProvider();
    await Assert.That(() => MaintenanceStepExtensions.RunAsync(null!, sp, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => new NightlyReportStep().RunAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }
}
