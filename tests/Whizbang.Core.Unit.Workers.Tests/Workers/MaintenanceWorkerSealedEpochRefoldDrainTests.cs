// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.RunControl;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Helpers;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3219: the sealed-epoch refold queue (#3205) fills wherever a sealed epoch exists, so it drains wherever it can fill.
/// Every running instance drains it on every maintenance tick, with the configured budget, whatever the integrity options
/// say, ahead of the maintainer check and the idle gate: a commit queues exactly when the service is busy, and the drain
/// used to ride the closure, which runs only with sealing on and only once the gate lets the cycle through. The drain's
/// reading reaches the gauges, never discarded.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
/// <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
public class MaintenanceWorkerSealedEpochRefoldDrainTests {
  private const string WAITING = "whizbang.stream_integrity.sealed_epoch_refolds_waiting";
  private const string DRAINED = "whizbang.stream_integrity.sealed_epoch_refolds_drained";

  private sealed class DrainCoordinator : IWorkCoordinator {
    public List<(int MaxEpochs, TimeSpan StaleAfter)> Drains { get; } = [];
    public SealedEpochRefoldDrain Reading { get; init; } = new() { Reported = true };
    public Exception? Throw { get; init; }
    public ServiceBacklog? Backlog { get; init; }

    public Task<SealedEpochRefoldDrain> DrainSealedEpochRefoldsAsync(
        int maxEpochs, TimeSpan staleAfter, CancellationToken cancellationToken = default) {
      Drains.Add((maxEpochs, staleAfter));
      return Throw is not null ? Task.FromException<SealedEpochRefoldDrain>(Throw) : Task.FromResult(Reading);
    }

    public ValueTask<ServiceBacklog?> CountServiceBacklogAsync(CancellationToken cancellationToken = default)
      => ValueTask.FromResult(Backlog);

    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default)
      => Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed record Built(MaintenanceWorker Worker, StreamIntegrityMetrics Metrics, CapturingLogger<MaintenanceWorker> Logger);

  private static StreamIntegrityMetrics _metrics() =>
    new(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

  private static Built _build(DrainCoordinator coord, StreamIntegrityOptions? integrity = null, int intervalMinutes = 10,
      int perTick = 64, DutyHolderWorker? duty = null, HousekeepingCoordinator? housekeeping = null,
      WhizbangRunPermit? permit = null, bool withMetrics = true) {
    var metrics = _metrics();
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coord);
    if (withMetrics) {
      services.AddSingleton(metrics);
    }
    if (integrity is not null) {
      services.AddSingleton(Options.Create(integrity));
    }
    if (duty is not null) {
      services.AddSingleton(duty);
    }
    if (permit is not null) {
      services.AddSingleton(permit);
    }
    var sp = services.BuildServiceProvider();
    var logger = new CapturingLogger<MaintenanceWorker>();
    var worker = new MaintenanceWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions {
        IntervalMinutes = intervalMinutes,
        StuckRowSentinelEnabled = false,
        SealedEpochRefoldsPerTick = perTick,
      }),
      logger,
      housekeeping: housekeeping);
    return new Built(worker, metrics, logger);
  }

  [Test]
  public async Task ATick_DrainsTheRefoldQueue_OnAHostWithNoIntegrityOptionsAsync() {
    var coord = new DrainCoordinator();
    var built = _build(coord, integrity: null);

    await built.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Drains.Count).IsEqualTo(1)
      .Because("a commit queues a refold wherever a sealed epoch exists, so the queue drains whatever is configured");
  }

  [Test]
  public async Task ATick_DrainsTheRefoldQueue_WithSealingOffAsync() {
    var coord = new DrainCoordinator();
    var built = _build(coord, integrity: new StreamIntegrityOptions { Sealing = { Enabled = false } });

    await built.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Drains.Count).IsEqualTo(1)
      .Because("turning sealing off stops new seals, not the commits that write into the epochs already sealed");
  }

  [Test]
  public async Task ATickTheIdleGateDefers_StillDrainsTheRefoldQueueAsync() {
    var busy = new ServiceBacklog { UnprocessedInboxRows = 90_000, ActiveLeasedRows = 40 };
    var housekeeping = new HousekeepingCoordinator(new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero });
    var coord = new DrainCoordinator { Backlog = busy };
    var built = _build(coord, integrity: new StreamIntegrityOptions(), housekeeping: housekeeping);

    await built.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(housekeeping.TryBegin(HousekeepingCoordinator.Activity.Maintenance, busy).Granted).IsFalse()
      .Because("setup: the service is busy, so the sweep itself is deferred");
    await Assert.That(coord.Drains.Count).IsEqualTo(1)
      .Because("contention fills the queue while the service is busy, exactly when the gated sweep waits");
  }

  [Test]
  public async Task AnInstanceThatIsNotTheMaintainer_StillDrainsTheRefoldQueueAsync() {
    var duty = await Whizbang.Core.Tests.Startup.MaintainerDutyHolders.ElectedAsync(grants: false);
    var coord = new DrainCoordinator();
    var built = _build(coord, integrity: new StreamIntegrityOptions(), duty: duty);

    await built.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Drains.Count).IsEqualTo(1)
      .Because("every running instance drains, so an older release holding the duty during a rolling deploy leaves no queue behind");
  }

  [Test]
  public async Task APausedInstance_DrainsNothingAsync() {
    var paused = new WhizbangRunPermit();
    await paused.ChangeAsync(RunState.Paused, CancellationToken.None);
    var coord = new DrainCoordinator();
    var built = _build(coord, permit: paused);

    await built.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Drains).IsEmpty().Because("a paused instance writes nothing; a running one drains on its next tick");
  }

  [Test]
  public async Task TheDrain_TakesTheConfiguredBudget_AndTwoIntervalsAsItsStaleBoundAsync() {
    var coord = new DrainCoordinator();
    var built = _build(coord, intervalMinutes: 7, perTick: 5);

    await built.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Drains.Single()).IsEqualTo((5, TimeSpan.FromMinutes(14)))
      .Because("an epoch still queued after two intervals outlived at least one whole tick of every instance");
  }

  [Test]
  public async Task TheDrainsReading_ReachesTheGaugesAndCountersAsync() {
    var coord = new DrainCoordinator {
      Reading = new SealedEpochRefoldDrain { Reported = true, Drained = 3, Refolded = 2, Waiting = 4, OldestAgeSeconds = 90 },
    };
    var built = _build(coord);

    await built.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    var meter = built.Metrics.RepairsUnhealable.Meter;
    await Assert.That(ProbeMeterReader.ReadSeries(meter, WAITING).Single().Value).IsEqualTo(4L)
      .Because("the drain's reading is published, not discarded");
    await Assert.That(ProbeMeterReader.ReadSeries(meter, DRAINED).Sum(s => s.Value)).IsEqualTo(3L);
  }

  [Test]
  public async Task WithoutTheIntegrityMetrics_TheDrainStillRunsAsync() {
    var coord = new DrainCoordinator();
    var built = _build(coord, withMetrics: false);

    await built.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Drains.Count).IsEqualTo(1).Because("the drain is correctness work; the gauges are its report");
  }

  [Test]
  public async Task AFailedDrain_IsLoggedByWhatFailed_WithdrawsTheReading_AndTheTickGoesOnAsync() {
    var coord = new DrainCoordinator { Throw = new InvalidOperationException("queue unreadable") };
    var built = _build(coord);
    built.Metrics.UpdateSealedEpochRefoldDrain(new SealedEpochRefoldDrain { Reported = true, Waiting = 9 });

    await built.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    var logged = built.Logger.Snapshot().Single(l => l.Exception is InvalidOperationException);
    await Assert.That(logged.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(logged.Message).Contains("refold queue");
    await Assert.That(ProbeMeterReader.ReadSeries(built.Metrics.RepairsUnhealable.Meter, WAITING)).IsEmpty()
      .Because("a frozen reading would read as a queue that is fine; no series says the drain did not report");
  }

  [Test]
  public async Task ACanceledDrain_StopsTheTickAsync() {
    var coord = new DrainCoordinator { Throw = new OperationCanceledException() };
    var built = _build(coord);

    await Assert.That(async () => await built.Worker.RunMaintenanceOnceAsync(CancellationToken.None))
      .Throws<OperationCanceledException>()
      .Because("a canceled drain is a stopping host");
  }

  [Test]
  public async Task TheBudget_DefaultsTo64_BindsFromConfiguration_AndIsAtLeastOneAsync() {
    var defaults = new MaintenanceWorkerOptions();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Workers:Maintenance:SealedEpochRefoldsPerTick"] = "17",
    }).Build());
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();
    var bound = provider.GetRequiredService<IOptions<MaintenanceWorkerOptions>>().Value;
    var refused = new MaintenanceWorkerOptionsValidator().Validate(null, new MaintenanceWorkerOptions { SealedEpochRefoldsPerTick = 0 });

    await Assert.That(defaults.SealedEpochRefoldsPerTick).IsEqualTo(64);
    await Assert.That(bound.SealedEpochRefoldsPerTick).IsEqualTo(17);
    await Assert.That(refused.Failed).IsTrue().Because("a budget of zero would leave every queued refold waiting forever");
    await Assert.That(refused.FailureMessage).Contains("Whizbang:Workers:Maintenance:SealedEpochRefoldsPerTick");
  }
}
