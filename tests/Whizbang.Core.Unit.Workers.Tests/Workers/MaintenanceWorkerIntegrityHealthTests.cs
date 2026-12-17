// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.RunControl;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3164: the integrity health report rides the maintenance tick of the instance holding the maintainer duty, ahead of the
/// idle gate, so a service too busy for the sweep still states its health, and only one instance does. The holder reads
/// the findings, publishes them to the gauges, and hands the report built from the gauges' readings to the log; an
/// instance without the turn withdraws the reading and forgets what it logged, so it states the whole picture when it
/// holds the duty again. A failed read withdraws the reading and is logged; nothing else in the tick changes.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
public class MaintenanceWorkerIntegrityHealthTests {
  private static readonly Guid _origin = new("0192f1a0-0000-7000-8000-000000003164");
  private static readonly DateTimeOffset _at = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

  private static readonly IntegrityHealthReading _unhealthy = new() {
    Reported = true,
    Pairs = [new IntegrityPairHealth(_origin, "orders") { ExhaustedBuckets = 4 }],
  };

  private sealed class HealthCoordinator : IWorkCoordinator {
    public IntegrityHealthReading Health { get; set; } = _unhealthy;
    public Exception? Throw { get; set; }
    public int HealthReads { get; private set; }
    public int MaxAttemptsSeen { get; private set; } = -1;

    public Task<IntegrityHealthReading> GetIntegrityHealthAsync(int maxRepairAttempts, CancellationToken cancellationToken = default) {
      HealthReads++;
      MaxAttemptsSeen = maxRepairAttempts;
      return Throw is null ? Task.FromResult(Health) : Task.FromException<IntegrityHealthReading>(Throw);
    }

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

  private sealed class Harness {
    public required MaintenanceWorker Worker { get; init; }
    public required StreamIntegrityMetrics Metrics { get; init; }
    public required ListLogger<IntegrityHealthLog> HealthLines { get; init; }
    public required ListLogger<MaintenanceWorker> WorkerLines { get; init; }
    public required IntegrityHealthLog Log { get; init; }
  }

  private static Harness _build(HealthCoordinator coordinator, WhizbangRunPermit? permit = null, bool withIntegrity = true,
      bool withMetrics = true, bool withLog = true, bool withClock = true) {
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    var options = Options.Create(new StreamIntegrityOptions { MaxRepairAttemptsPerBucket = 6 });
    var healthLines = new ListLogger<IntegrityHealthLog>();
    var log = new IntegrityHealthLog(options, healthLines);
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    if (withClock) {
      services.AddSingleton<TimeProvider>(new FakeTimeProvider(_at));
    }
    if (withMetrics) {
      services.AddSingleton(metrics);
    }
    if (withIntegrity) {
      services.AddSingleton(options);
    }
    if (withLog) {
      services.AddSingleton(log);
    }
    if (permit is not null) {
      services.AddSingleton(permit);
    }
    var sp = services.BuildServiceProvider();
    var workerLines = new ListLogger<MaintenanceWorker>();
    var worker = new MaintenanceWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 1, StuckRowSentinelEnabled = false }),
      workerLines);
    return new Harness { Worker = worker, Metrics = metrics, HealthLines = healthLines, WorkerLines = workerLines, Log = log };
  }

  [Test]
  public async Task TheMaintainer_ReadsTheHealth_PublishesIt_AndLogsTheReportAsync() {
    var coordinator = new HealthCoordinator();
    var harness = _build(coordinator);

    await harness.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(harness.Metrics.CurrentIntegrityHealthForTest).IsEqualTo(_unhealthy)
      .Because("the gauges and the report read the one reading the tick took");
    await Assert.That(coordinator.MaxAttemptsSeen).IsEqualTo(6).Because("exhausted is measured against the configured budget");
    var line = harness.HealthLines.Entries.Single();
    await Assert.That((line.EventId, line.Level)).IsEqualTo((31640, LogLevel.Warning));
    await Assert.That(line.Message).Contains("4 exhausted");
  }

  [Test]
  public async Task AnInstanceWithoutTheTurn_WithdrawsTheReading_AndForgetsWhatItLoggedAsync() {
    var coordinator = new HealthCoordinator();
    var permit = new WhizbangRunPermit();
    var harness = _build(coordinator, permit: permit);
    await harness.Worker.RunMaintenanceOnceAsync(CancellationToken.None);
    var report = harness.Metrics.HealthReport();

    await permit.ChangeAsync(RunState.Paused, CancellationToken.None);
    await harness.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(harness.Metrics.CurrentIntegrityHealthForTest.Reported).IsFalse()
      .Because("one instance reports health, and a reading left behind by one that lost the turn goes stale");
    await Assert.That(coordinator.HealthReads).IsEqualTo(1);
    harness.Log.Observe(report, _at + TimeSpan.FromMinutes(1));
    await Assert.That(harness.HealthLines.Entries.Count).IsEqualTo(2)
      .Because("an instance that holds the duty again states the whole picture at once, not only what changed");
  }

  [Test]
  public async Task AFailedRead_WithdrawsTheReading_LogsWhatFailed_AndTheTickCarriesOnAsync() {
    var coordinator = new HealthCoordinator();
    var harness = _build(coordinator);
    await harness.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    coordinator.Throw = new InvalidOperationException("ledger unavailable");
    await harness.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(harness.Metrics.CurrentIntegrityHealthForTest.Reported).IsFalse()
      .Because("a reading that can no longer be refreshed is stale; no series beats a frozen one");
    await Assert.That(harness.WorkerLines.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("integrity health", StringComparison.OrdinalIgnoreCase)))
      .IsTrue().Because("a failure is never swallowed silently: it says what failed");
    await Assert.That(harness.HealthLines.Entries.Count).IsEqualTo(1).Because("a tick that read nothing reports nothing");
  }

  [Test]
  public async Task WithNoClockRegistered_TheReportIsLoggedOnTheSystemClockAsync() {
    var harness = _build(new HealthCoordinator(), withClock: false);

    await harness.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    // The test reads no clock of its own: the first report is logged whole, whatever the time.
    await Assert.That(harness.HealthLines.Entries.Count).IsEqualTo(1)
      .Because("with no clock registered the tick falls back to the system clock rather than skipping the report");
  }

  [Test]
  public async Task ACanceledRead_StopsTheTickAsync() {
    var harness = _build(new HealthCoordinator { Throw = new OperationCanceledException() });

    await Assert.That(async () => await harness.Worker.RunMaintenanceOnceAsync(CancellationToken.None))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task WithoutTheLog_TheReadingIsStillPublishedForTheGaugesAsync() {
    var harness = _build(new HealthCoordinator(), withLog: false);

    await harness.Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(harness.Metrics.CurrentIntegrityHealthForTest).IsEqualTo(_unhealthy);
  }

  [Test]
  public async Task WithoutStreamIntegrity_OrItsMetrics_TheHealthIsNotReadAsync() {
    var coordinator = new HealthCoordinator();
    await _build(coordinator, withIntegrity: false).Worker.RunMaintenanceOnceAsync(CancellationToken.None);
    await _build(coordinator, withMetrics: false).Worker.RunMaintenanceOnceAsync(CancellationToken.None);
    var paused = new WhizbangRunPermit();
    await paused.ChangeAsync(RunState.Paused, CancellationToken.None);
    await _build(coordinator, permit: paused, withMetrics: false, withLog: false).Worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.HealthReads).IsEqualTo(0);
  }

  private sealed class ListLogger<T> : ILogger<T> {
    public List<(LogLevel Level, int EventId, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, eventId.Id, formatter(state, exception)));
  }
}
