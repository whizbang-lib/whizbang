// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #80-D: the full sweep moves off the every-Nth-audit counter onto the temporal engine's clock —
/// a configured IDLE hour, splayed per service so a fleet sharing one database server does not
/// run its heaviest verification in unison. The counter remains only as the fallback for hosts
/// without the engine (the scheduler leaves <see cref="IntegritySweepScheduleState.CronActive"/>
/// false, and the audit worker keeps counting).
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegritySweepScheduler.cs</code-under-test>
/// <docs>resilience/stream-integrity</docs>
[Category("Shard2")]
public class IntegritySweepSchedulingTests {

  private sealed class CaptureScheduleManager : IScheduleManager {
    public ScheduleDefinition? Created;
    public List<ScheduleDefinition> All { get; } = [];
    public bool Fail { get; set; }
    public Task<ScheduleHandle> CreateAsync(ScheduleDefinition definition, CancellationToken cancellationToken = default) {
      if (Fail) {
        return Task.FromException<ScheduleHandle>(new InvalidOperationException("schedule store unavailable"));
      }
      Created = definition;
      All.Add(definition);
      return Task.FromResult(new ScheduleHandle(TrackedGuid.New().Value, DateTimeOffset.UtcNow, WasCreated: true));
    }
    public Task<bool> PauseAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> ResumeAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> CancelAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<ScheduleSummary>> FindByEventTypeAsync(Guid pinnedId, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<bool> CancelByKeyAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(false);
    public Task<Guid?> TriggerNowAsync(Guid scheduleId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<ScheduleUpdateResult?> UpdateAsync(Guid scheduleId, ScheduleUpdate update, long? expectedVersion = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }

  /// <summary>Captures the receptor's log lines so "the guard returned" is observable — the firing
  /// line is emitted only once a runner has been resolved.</summary>
  private sealed class RecordingLogger : ILogger<ScheduledIntegritySweepReceptor> {
    public List<string> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(
        LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add(formatter(state, exception));
  }

  private sealed class Runner : IIntegritySweepRunner {
    public int Runs;
    public List<IntegrityCheck> Checks { get; } = [];
    public Task RunSweepOnceAsync(CancellationToken cancellationToken) {
      Runs++;
      return Task.CompletedTask;
    }
    public Task RunCheckOnceAsync(IntegrityCheck check, CancellationToken cancellationToken) {
      Runs++;
      Checks.Add(check);
      return Task.CompletedTask;
    }
  }

  private sealed class InstanceProvider(string name) : IServiceInstanceProvider {
    public Guid InstanceId { get; } = TrackedGuid.New().Value;
    public string ServiceName => name;
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      ServiceName = name,
      InstanceId = InstanceId,
      HostName = HostName,
      ProcessId = ProcessId,
    };
  }

  /// <summary>Records what <see cref="ScheduledIntegritySweepReceptorRegistrar"/> registered and
  /// where — the whole contract of a runtime-registered receptor is which stages it reaches.</summary>
  private sealed class RecordingRegistry : IReceptorRegistry {
    public List<(Type Msg, LifecycleStage Stage)> Registered { get; } = [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      Registered.Add((typeof(TMessage), stage));
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  private static (IntegritySweepScheduler Scheduler, IntegritySweepScheduleState State, CaptureScheduleManager Manager)
      _build(string? cron, bool withManager = true, string serviceName = "auditor-svc",
        StreamIntegrityOptions? options = null, bool withState = true) {
    var services = new ServiceCollection();
    var manager = new CaptureScheduleManager();
    if (withManager) {
      services.AddSingleton<IScheduleManager>(manager);
    }
    services.AddSingleton<IServiceInstanceProvider>(new InstanceProvider(serviceName));
    var state = new IntegritySweepScheduleState();
    if (withState) {
      services.AddSingleton(state);
    }
    var sp = services.BuildServiceProvider();
    var scheduler = new IntegritySweepScheduler(
      sp, Options.Create(options ?? new StreamIntegrityOptions { FullHistoryCompare = { Enabled = true, Schedule = cron } }),
      NullLogger<IntegritySweepScheduler>.Instance);
    return (scheduler, state, manager);
  }

  [Test]
  public async Task Start_RegistersTheSweepSchedule_AndActivatesTheCronAsync() {
    var (scheduler, state, manager) = _build("0 3 * * *");

    await scheduler.StartAsync(CancellationToken.None);

    await Assert.That(manager.Created).IsNotNull()
      .Because("the sweep rides the temporal engine — idempotent create-or-update by key");
    await Assert.That(manager.Created!.Key).IsEqualTo("wh-integrity-sweep");
    await Assert.That(manager.Created.Kind).IsEqualTo(RecurrenceKind.Cron);
    await Assert.That(manager.Created.EventType)
      .IsEqualTo(TypeNameFormatter.Format(typeof(ScheduledIntegritySweep)));
    await Assert.That(state.CronActive).IsTrue()
      .Because("the audit worker's counter stands down only once the cron actually owns the sweep");
  }

  [Test]
  public async Task Start_WithTheSchemaAlreadyReady_RegistersAtOnceAsync() {
    var (scheduler, state, manager) = _build("0 3 * * *");

    await scheduler.StartAsync(CancellationToken.None);

    await Assert.That(manager.Created).IsNotNull();
    await Assert.That(state.CronActive).IsTrue();
  }

  [Test]
  public async Task DefaultMinute_IsSplayedPerService_DeterministicallyAsync() {
    // A fleet sharing one database server must not run its heaviest verification in unison.
    // The splay must be STABLE per service — a restart that moved the minute would re-randomize
    // the very collisions the splay exists to prevent.
    var (s1, _, m1) = _build("0 3 * * *", serviceName: "service-alpha");
    var (s2, _, m2) = _build("0 3 * * *", serviceName: "service-alpha");
    await s1.StartAsync(CancellationToken.None);
    await s2.StartAsync(CancellationToken.None);

    var parts1 = m1.Created!.Cron!.Split(' ');
    var parts2 = m2.Created!.Cron!.Split(' ');
    await Assert.That(parts1[0]).IsEqualTo(parts2[0])
      .Because("the splay minute is a stable function of the service name");
    await Assert.That(int.Parse(parts1[0], System.Globalization.CultureInfo.InvariantCulture))
      .IsGreaterThanOrEqualTo(0);
    await Assert.That(int.Parse(parts1[0], System.Globalization.CultureInfo.InvariantCulture))
      .IsLessThan(60);
    await Assert.That(parts1[1]).IsEqualTo("3")
      .Because("only the minute splays — the operator's chosen hour is the idle-time contract");
  }

  [Test]
  public async Task ExplicitMinute_IsHonoredVerbatimAsync() {
    var (scheduler, _, manager) = _build("17 2 * * *");

    await scheduler.StartAsync(CancellationToken.None);

    await Assert.That(manager.Created!.Cron).IsEqualTo("17 2 * * *")
      .Because("an operator who chose an exact minute meant it — splay only replaces the default 0");
  }

  [Test]
  public async Task NoTemporalEngine_LeavesTheCounterFallbackInChargeAsync() {
    var (scheduler, state, manager) = _build("0 3 * * *", withManager: false);

    await scheduler.StartAsync(CancellationToken.None);

    await Assert.That(manager.Created).IsNull();
    await Assert.That(state.CronActive).IsFalse()
      .Because("without the engine the every-Nth-audit counter must keep sweeping — no silent loss of the sweep");
  }

  [Test]
  public async Task CronDisabled_RegistersNothingAsync() {
    var (scheduler, state, manager) = _build(cron: null);

    await scheduler.StartAsync(CancellationToken.None);

    await Assert.That(manager.Created).IsNull();
    await Assert.That(state.CronActive).IsFalse();
  }

  [Test]
  public async Task SweepReceptor_RunsTheSweep_WhenTheOccurrenceFiresAsync() {
    var runner = new Runner();
    var services = new ServiceCollection();
    services.AddSingleton<IIntegritySweepRunner>(runner);
    var sp = services.BuildServiceProvider();
    var receptor = new ScheduledIntegritySweepReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScheduledIntegritySweepReceptor>.Instance);

    await receptor.HandleAsync(new ScheduledIntegritySweep());

    await Assert.That(runner.Runs).IsEqualTo(1)
      .Because("the occurrence at the idle hour IS the sweep trigger — an inert receptor would quietly end all sweeping");
  }

  // ── #2353: one schedule per enabled check ─────────────────────────────────────────────────

  private static ScheduledIntegritySweep _occurrence(ScheduleDefinition definition) {
    var options = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    return (ScheduledIntegritySweep)System.Text.Json.JsonSerializer.Deserialize(
      definition.EventDataJson!, options.GetTypeInfo(typeof(ScheduledIntegritySweep)))!;
  }

  [Test]
  public async Task Start_WithBothChecksOn_RegistersOneScheduleEach_OnItsOwnCronAsync() {
    var (scheduler, state, manager) = _build(cron: null, options: new StreamIntegrityOptions {
      FullHistoryCompare = { Enabled = true, Schedule = "17 2 * * *" },
      SealRecheck = { Enabled = true, Schedule = "33 4 * * 0" },
    });

    await scheduler.StartAsync(CancellationToken.None);

    var compare = manager.All.Single(d => d.Key == "wh-integrity-sweep");
    var recheck = manager.All.Single(d => d.Key == "wh-seal-recheck");
    await Assert.That(compare.Cron).IsEqualTo("17 2 * * *");
    await Assert.That(recheck.Cron).IsEqualTo("33 4 * * 0")
      .Because("each check is sized and timed on its own; one shared cron would tie the cheap check to the expensive one");
    await Assert.That(_occurrence(compare).Check).IsEqualTo(IntegrityCheck.FullHistoryCompare);
    await Assert.That(_occurrence(recheck).Check).IsEqualTo(IntegrityCheck.SealRecheck);
    await Assert.That(state.CronActive).IsTrue();
    await Assert.That(state.SealRecheckCronActive).IsTrue();
  }

  [Test]
  public async Task Start_WithTheDefaults_RegistersNothing_SoNeitherCheckRunsAsync() {
    var (scheduler, state, manager) = _build(cron: null, options: new StreamIntegrityOptions());

    await scheduler.StartAsync(CancellationToken.None);

    await Assert.That(manager.All).IsEmpty().Because("both checks are off by default");
    await Assert.That(state.CronActive).IsFalse();
    await Assert.That(state.SealRecheckCronActive).IsFalse();
  }

  [Test]
  public async Task Start_WithOnlyTheSealRecheckOn_RegistersOnlyItsScheduleAsync() {
    var (scheduler, state, manager) = _build(cron: null, options: new StreamIntegrityOptions {
      SealRecheck = { Enabled = true },
    });

    await scheduler.StartAsync(CancellationToken.None);

    await Assert.That(manager.All.Single().Key).IsEqualTo("wh-seal-recheck");
    await Assert.That(state.CronActive).IsFalse();
    await Assert.That(state.SealRecheckCronActive).IsTrue();
  }

  private static StreamIntegrityOptions _bothOn() => new() {
    FullHistoryCompare = { Enabled = true },
    SealRecheck = { Enabled = true },
  };

  [Test]
  public async Task Start_WhenRegistrationFails_LeavesEachCheckOnTheCounterAsync() {
    var (scheduler, state, manager) = _build(cron: null, options: _bothOn());
    manager.Fail = true;

    await scheduler.StartAsync(CancellationToken.None);

    await Assert.That(state.CronActive).IsFalse()
      .Because("a check whose schedule did not register must stay on the every-Nth-audit counter, never be lost");
    await Assert.That(state.SealRecheckCronActive).IsFalse();
  }

  [Test]
  public async Task Start_WithNoScheduleStateRegistered_StillRegistersBothSchedulesAsync() {
    var (scheduler, _, manager) = _build(cron: null, options: _bothOn(), withState: false);

    await scheduler.StartAsync(CancellationToken.None);

    await Assert.That(manager.All.Count).IsEqualTo(2);
  }

  [Test]
  public async Task Start_ACheckThatIsOnWithNoSchedule_RegistersNothingForItAsync() {
    var (scheduler, state, manager) = _build(cron: null, options: new StreamIntegrityOptions {
      FullHistoryCompare = { Enabled = true, Schedule = "" },
      SealRecheck = { Enabled = true, Schedule = null },
    });

    await scheduler.StartAsync(CancellationToken.None);

    await Assert.That(manager.All).IsEmpty().Because("an empty schedule leaves the check on the counter fallback");
    await Assert.That(state.CronActive || state.SealRecheckCronActive).IsFalse();
  }

  [Test]
  [Arguments(IntegrityCheck.SealRecheck)]
  [Arguments(IntegrityCheck.FullHistoryCompare)]
  public async Task SweepReceptor_RunsTheCheckTheOccurrenceNamesAsync(IntegrityCheck check) {
    var runner = new Runner();
    var services = new ServiceCollection();
    services.AddSingleton<IIntegritySweepRunner>(runner);
    var sp = services.BuildServiceProvider();
    var receptor = new ScheduledIntegritySweepReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScheduledIntegritySweepReceptor>.Instance);

    await receptor.HandleAsync(new ScheduledIntegritySweep { Check = check });

    await Assert.That(runner.Checks).IsEquivalentTo([check]);
  }

  [Test]
  public async Task SweepReceptor_AnOccurrenceNamingNoCheck_RunsTheFullHistoryCompareAsync() {
    // An occurrence scheduled before #2353 carries no check; the schedule it came from was the full sweep's.
    var runner = new Runner();
    var services = new ServiceCollection();
    services.AddSingleton<IIntegritySweepRunner>(runner);
    var sp = services.BuildServiceProvider();
    var receptor = new ScheduledIntegritySweepReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScheduledIntegritySweepReceptor>.Instance);

    await receptor.HandleAsync(new ScheduledIntegritySweep());

    await Assert.That(runner.Checks).IsEquivalentTo([IntegrityCheck.FullHistoryCompare]);
  }

  [Test]
  public async Task SweepReceptor_NoRunnerRegistered_IsANoOpAsync() {
    var sp = new ServiceCollection().BuildServiceProvider();
    var logger = new RecordingLogger();
    var receptor = new ScheduledIntegritySweepReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), logger);

    await receptor.HandleAsync(new ScheduledIntegritySweep());

    // "No-op" is stronger than "did not throw": the receptor has to stop at the missing-runner
    // guard, which it announces by NOT logging the sweep as firing. A host that reported a sweep
    // it never ran would make an unverified database look verified.
    await Assert.That(logger.Entries).IsEmpty()
      .Because("the firing log line sits after the runner guard — an empty log is what proves the "
             + "guard returned rather than the sweep having run against nothing");
  }

  [Test]
  public async Task Registrar_RegistersReceptorAtThreeDefaultStagesAsync() {
    var registry = new RecordingRegistry();
    var services = new ServiceCollection();
    services.AddSingleton<IReceptorRegistry>(registry);
    await using var sp = services.BuildServiceProvider();
    var registrar = new ScheduledIntegritySweepReceptorRegistrar(
      sp, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScheduledIntegritySweepReceptor>.Instance);

    await registrar.StartAsync(CancellationToken.None);

    await Assert.That(registry.Registered.Count).IsEqualTo(3);
    var stages = new HashSet<LifecycleStage>();
    foreach (var (msg, stage) in registry.Registered) {
      await Assert.That(msg).IsEqualTo(typeof(ScheduledIntegritySweep));
      stages.Add(stage);
    }
    await Assert.That(stages.Contains(LifecycleStage.LocalImmediateInline)).IsTrue();
    await Assert.That(stages.Contains(LifecycleStage.PreOutboxInline)).IsTrue();
    await Assert.That(stages.Contains(LifecycleStage.PostInboxInline)).IsTrue()
      .Because("a scheduled integrity sweep arriving down any of the three inline stages must be handled — "
             + "registering at only some of them would let sweeps dispatched through the others be silently dropped.");
  }

  [Test]
  public async Task Registrar_NoRegistry_IsInertAsync() {
    var services = new ServiceCollection();   // no IReceptorRegistry
    await using var sp = services.BuildServiceProvider();
    var registrar = new ScheduledIntegritySweepReceptorRegistrar(
      sp, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScheduledIntegritySweepReceptor>.Instance);

    await Assert.That(async () => await registrar.StartAsync(CancellationToken.None))
      .ThrowsNothing()
      .Because("the registrar is a hosted service — a host that never wired the messaging registry is a normal "
             + "configuration, not a startup failure, so throwing here would take down the whole process over it.");
  }

  [Test]
  public async Task Registrar_StopAsync_CompletesWithoutThrowingAsync() {
    var services = new ServiceCollection();
    await using var sp = services.BuildServiceProvider();
    var registrar = new ScheduledIntegritySweepReceptorRegistrar(
      sp, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScheduledIntegritySweepReceptor>.Instance);

    await Assert.That(async () => await registrar.StopAsync(CancellationToken.None))
      .ThrowsNothing()
      .Because("StopAsync is deliberately a no-op — the registration lives for the process lifetime, not the "
             + "registrar's, so there is nothing to unwind on shutdown.");
  }
}
