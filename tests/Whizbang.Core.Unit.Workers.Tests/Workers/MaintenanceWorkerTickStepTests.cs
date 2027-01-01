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
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3217: a tick step runs on every maintenance tick, on the maintainer, ahead of the housekeeping idle gate. An ordinary
/// step runs only in a pass the gate admits, and on a service that is never idle a pass is forced only once the deferrals
/// have lasted MaxDeferral (an hour by default), so work that has to keep moving under load, such as the origin-position
/// walk's asks, had a pace of one pass an hour. A tick step keeps the tick's pace while the pass steps stay gated.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/IMaintenanceTickStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceStepServiceCollectionExtensions.cs</code-under-test>
/// <docs>fundamentals/workers/maintenance-steps#maintenance-steps</docs>
[Category("Core")]
[Category("Workers")]
[NotInParallel("WhizbangBackgroundServiceTests")]
public class MaintenanceWorkerTickStepTests {
  private static readonly ServiceBacklog _busy = new() { UnprocessedInboxRows = 90_000, ActiveLeasedRows = 40 };

  /// <summary>
  /// The service never settles: every tick the idle gate defers the pass, until the deferrals have lasted MaxDeferral and
  /// the pass is forced. The tick step runs on all seven ticks of that hour, each given the tick's time and interval; the
  /// pass step runs once, in the forced pass.
  /// </summary>
  [Test]
  public async Task ATickStep_RunsOnEveryTick_WhileTheIdleGateDefers_AndAPassStepOnlyInTheAdmittedPassAsync() {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.Zero));
    var housekeeping = new HousekeepingCoordinator(
      new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero, MaxDeferral = TimeSpan.FromHours(1) }, clock);
    var (worker, log) = _build(housekeeping, clock, services => {
      services.AddMaintenanceTickStep<RecordingTickStep>();
      services.AddMaintenanceStep<RecordingPassStep>();
    });

    var tickTimes = new List<DateTimeOffset>();
    for (var tick = 0; tick < 7; tick++) {
      tickTimes.Add(clock.GetUtcNow());
      await worker.RunMaintenanceOnceAsync(CancellationToken.None);
      clock.Advance(TimeSpan.FromMinutes(10));
    }

    await Assert.That(log.Ticks.Select(t => t.StartedAt).SequenceEqual(tickTimes)).IsTrue()
      .Because("a tick step runs on every tick, the six the idle gate deferred and the forced one");
    await Assert.That(log.Ticks.TrueForAll(t => t.Interval == TimeSpan.FromMinutes(10))).IsTrue()
      .Because("the tick carries the configured interval, so a step can size its work to it");
    await Assert.That(log.Passes).Count().IsEqualTo(1)
      .Because("the pass steps stay gated: only the pass forced after MaxDeferral runs them");
    await Assert.That(log.Passes[0]).IsEqualTo(MaintenanceRunAdmission.ForcedAfterDeferrals);
  }

  [Test]
  public async Task ATickStep_DoesNotRunOnAnInstanceThatDoesNotHoldTheMaintainerDutyAsync() {
    var holder = _holder(grants: false);
    await holder.RunOnceAsync(CancellationToken.None);
    var (worker, log) = _build(housekeeping: null, clock: null, services => {
      services.AddSingleton(holder);
      services.AddMaintenanceTickStep<RecordingTickStep>();
    });

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(log.Ticks).IsEmpty()
      .Because("a tick step is the maintainer's work, as the pass is: one instance does it once");
  }

  [Test]
  public async Task WithNoTickStepRegistered_TheTickRunsThePassAsBeforeAsync() {
    var (worker, log) = _build(housekeeping: null, clock: null, services => services.AddMaintenanceStep<RecordingPassStep>());

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(log.Passes).IsEquivalentTo([MaintenanceRunAdmission.Ungated]);
  }

  /// <summary>
  /// A tick step that throws is logged by its name and counted like a failed task; the next tick step and the gated pass
  /// still run.
  /// </summary>
  [Test]
  public async Task ATickStepThatThrows_IsLoggedByName_AndTheNextTickStepAndThePassStillRunAsync() {
    var logger = new ListLogger();
    var (worker, log) = _build(housekeeping: null, clock: null, services => {
      services.AddMaintenanceTickStep<ThrowingTickStep>();
      services.AddMaintenanceTickStep<RecordingTickStep>();
      services.AddMaintenanceStep<RecordingPassStep>();
    }, logger);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(log.Ticks).Count().IsEqualTo(1).Because("the tick step after the failed one still runs");
    await Assert.That(log.Passes).Count().IsEqualTo(1).Because("a failed tick step never costs the pass");
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("failing-tick-step", StringComparison.Ordinal)))
      .IsTrue().Because("the failure is logged by the step's name, as a failed task is");
  }

  [Test]
  public async Task ATickStepThatCannotBeConstructed_FailsTheTickStepsByName_AndThePassStillRunsAsync() {
    var logger = new ListLogger();
    var (worker, log) = _build(housekeeping: null, clock: null, services => {
      services.AddScoped<IMaintenanceTickStep>(_ => throw new InvalidOperationException("the step's dependency is missing"));
      services.AddMaintenanceStep<RecordingPassStep>();
    }, logger);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(log.Passes).Count().IsEqualTo(1);
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("maintenance_tick_steps", StringComparison.Ordinal)))
      .IsTrue().Because("a step that cannot be resolved fails the tick steps' task by name, not the tick");
  }

  [Test]
  public async Task ShutdownDuringATickStep_StopsTheTickAsync() {
    var (worker, log) = _build(housekeeping: null, clock: null, services => {
      services.AddMaintenanceTickStep<CanceledTickStep>();
      services.AddMaintenanceStep<RecordingPassStep>();
    });

    await Assert.That(() => worker.RunMaintenanceOnceAsync(CancellationToken.None)).Throws<OperationCanceledException>();
    await Assert.That(log.Passes).IsEmpty().Because("cancellation is shutdown: it ends the tick instead of being passed over");
  }

  [Test]
  public async Task AddMaintenanceTickStep_RegistersTheStepScoped_AndOnceHoweverOftenItIsCalledAsync() {
    var services = new ServiceCollection();

    var returned = services.AddMaintenanceTickStep<RecordingTickStep>();
    services.AddMaintenanceTickStep<RecordingTickStep>();

    var registered = services.Where(d => d.ServiceType == typeof(IMaintenanceTickStep)).ToList();
    await Assert.That(returned).IsSameReferenceAs(services);
    await Assert.That(registered).Count().IsEqualTo(1)
      .Because("a library and the application may both add the same tick step; it must run once per tick");
    await Assert.That(registered[0].ImplementationType).IsEqualTo(typeof(RecordingTickStep));
    await Assert.That(registered[0].Lifetime).IsEqualTo(ServiceLifetime.Scoped);
    await Assert.That(() => MaintenanceStepServiceCollectionExtensions.AddMaintenanceTickStep<RecordingTickStep>(null!))
      .Throws<ArgumentNullException>();
  }

  // ── helpers ──────────────────────────────────────────────────────────

  /// <summary>What the steps of a test saw: each tick step's tick, and each pass step's admission.</summary>
  public sealed class StepLog {
    public List<MaintenanceTickContext> Ticks { get; } = [];
    public List<MaintenanceRunAdmission> Passes { get; } = [];
  }

  public sealed class RecordingTickStep(StepLog log) : IMaintenanceTickStep {
    public string Name => "recording-tick-step";
    public Task RunTickAsync(MaintenanceTickContext context) {
      log.Ticks.Add(context);
      return Task.CompletedTask;
    }
  }

  public sealed class ThrowingTickStep : IMaintenanceTickStep {
    public string Name => "failing-tick-step";
    public Task RunTickAsync(MaintenanceTickContext context) => throw new InvalidOperationException("the tick step failed");
  }

  public sealed class CanceledTickStep : IMaintenanceTickStep {
    public string Name => "canceled-tick-step";
    public Task RunTickAsync(MaintenanceTickContext context) => throw new OperationCanceledException();
  }

  public sealed class RecordingPassStep(StepLog log) : IMaintenanceStep {
    public string Name => "recording-pass-step";
    public Task RunAsync(MaintenanceRunContext context) {
      log.Passes.Add(context.Admission);
      return Task.CompletedTask;
    }
  }

  private static (MaintenanceWorker Worker, StepLog Log) _build(HousekeepingCoordinator? housekeeping, FakeTimeProvider? clock,
      Action<IServiceCollection> register, ListLogger? logger = null) {
    var log = new StepLog();
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(new BusyCoordinator());
    services.AddSingleton(log);
    if (clock is not null) {
      services.AddSingleton<TimeProvider>(clock);
    }
    register(services);
    var provider = services.BuildServiceProvider();
    var worker = new MaintenanceWorker(
      provider.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 10, StuckRowSentinelEnabled = false }),
      logger ?? new ListLogger(),
      housekeeping: housekeeping);
    return (worker, log);
  }

  private sealed class BusyCoordinator : IWorkCoordinator {
    public ValueTask<ServiceBacklog?> CountServiceBacklogAsync(CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<ServiceBacklog?>(_busy);
    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class ListLogger : ILogger<MaintenanceWorker> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  private static DutyHolderWorker _holder(bool grants) =>
    new(new Elector(grants), new NoOwedWork(), [new Handler()], [],
      Options.Create(new RoleAssignmentOptions { Roles = { StartupDuties.MIGRATOR } }),
      Microsoft.Extensions.Logging.Abstractions.NullLogger<DutyHolderWorker>.Instance, signalBus: null);

  private sealed class Grant : IDutyGrant {
    public string Duty => StartupDuties.MAINTAINER;
    public DateTimeOffset AcquiredAt => DateTimeOffset.UnixEpoch;
    public Task<bool> VerifyStillHeldAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  private sealed class Elector(bool grants) : IDutyElector {
    public Task<DutyAttempt> TryAcquireAsync(string duty, CancellationToken cancellationToken) =>
      Task.FromResult(grants ? DutyAttempt.Granted(new Grant()) : DutyAttempt.Lost(DutyRefusal.Contended, "held elsewhere"));
  }

  private sealed class NoOwedWork : IPendingDutyWorkStore {
    public Task OweAsync(string role, string workKey, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<IReadOnlyList<PendingDutyWork>> ListOwedAsync(string role, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<PendingDutyWork>>([]);
    public Task<DutyWorkCompletion> CompleteAsync(PendingDutyWork work, IDutyGrant grant, CancellationToken cancellationToken) =>
      Task.FromResult(DutyWorkCompletion.Completed);
    public Task<bool> RecordFailureAsync(PendingDutyWork work, IDutyGrant grant, string failure, CancellationToken cancellationToken) =>
      Task.FromResult(true);
  }

  private sealed class Handler : IDutyWorkHandler {
    public string Role => StartupDuties.MAINTAINER;
    public string WorkKey => "MaintenanceWorkerTickStepTest";
    public ValueTask<DutyWorkResult> RunAsync(IDutyGrant grant, CancellationToken cancellationToken) =>
      ValueTask.FromResult(DutyWorkResult.Done());
  }
}
