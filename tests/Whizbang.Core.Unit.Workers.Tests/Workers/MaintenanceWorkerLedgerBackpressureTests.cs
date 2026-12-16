// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3083: while an origin's open ledger rows are at the cap its audit opens no new stream row (backpressure), so the backlog
/// waits instead of being forgotten. The maintenance cycle makes that visible: the open rows of each origin under
/// backpressure on a gauge, and one Warning per activation naming the origin, the lane and how long it has been active.
/// </summary>
/// <docs>resilience/stream-integrity#the-ledger-is-a-bounded-work-queue</docs>
public class MaintenanceWorkerLedgerBackpressureTests {
  private static readonly Guid _origin = Guid.Parse("0199a1b2-0000-7000-8000-0000000000aa");
  private static readonly DateTimeOffset _since = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task Backpressure_IsGauged_AndWarnedOncePerActivation_NamingTheOriginTheLaneAndHowLongAsync() {
    var coordinator = new SummaryCoordinator();
    var logger = new ListLogger();
    var (worker, meters) = _build(coordinator, logger, new DateTimeOffset(2026, 12, 12, 12, 30, 0, TimeSpan.Zero));
    var gauge = new List<(long Value, string? Origin)>();
    using var listener = _listen(meters, gauge);

    coordinator.Snapshot = new LedgerGaugeSnapshot { Backpressure = [new LedgerBackpressure(_origin, _since, 100_000)] };
    await worker.RunMaintenanceOnceAsync(CancellationToken.None);
    await worker.RunMaintenanceOnceAsync(CancellationToken.None);
    listener.RecordObservableInstruments();

    var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("at its cap", StringComparison.Ordinal)).ToList();
    await Assert.That(warnings.Count).IsEqualTo(1).Because("one alert while backpressure is active, not one per cycle");
    await Assert.That(warnings[0].Message).Contains(_origin.ToString()).And.Contains("stream").And.Contains("150 minute")
      .And.Contains("100000");
    await Assert.That(gauge).Contains((100_000L, _origin.ToString()));

    // Begun again between two readings, then lifted, then active again: each activation is alerted once.
    coordinator.Snapshot = new LedgerGaugeSnapshot { Backpressure = [new LedgerBackpressure(_origin, _since.AddHours(1), 100_000)] };
    await worker.RunMaintenanceOnceAsync(CancellationToken.None);
    coordinator.Snapshot = LedgerGaugeSnapshot.Empty;
    await worker.RunMaintenanceOnceAsync(CancellationToken.None);
    coordinator.Snapshot = new LedgerGaugeSnapshot { Backpressure = [new LedgerBackpressure(_origin, _since.AddHours(2), 100_000)] };
    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("at its cap", StringComparison.Ordinal)))
      .IsEqualTo(3);
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information && e.Message.Contains("lifted", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("the end of an activation is said once too");
  }

  private static (MaintenanceWorker Worker, IMeterFactory Meters) _build(SummaryCoordinator coordinator, ILogger<MaintenanceWorker> logger,
      DateTimeOffset now) {
    var meters = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters));
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton(metrics);
    services.AddSingleton(Options.Create(new StreamIntegrityOptions()));
    services.AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(now));
    var sp = services.BuildServiceProvider();
    var worker = new MaintenanceWorker(sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 1, StuckRowSentinelEnabled = false }), logger);
    return (worker, meters);
  }

  private static MeterListener _listen(IMeterFactory meters, List<(long, string?)> gauge) {
    var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Scope == meters && instrument.Name == "whizbang.stream_integrity.ledger_backpressure_open_rows") {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      string? origin = null;
      foreach (var t in tags) {
        if (t.Key == "origin_service_id") {
          origin = t.Value?.ToString();
        }
      }
      gauge.Add((value, origin));
    });
    listener.Start();
    return listener;
  }

  private sealed class SummaryCoordinator : IWorkCoordinator {
    public LedgerGaugeSnapshot Snapshot { get; set; } = LedgerGaugeSnapshot.Empty;

    public Task<LedgerGaugeSnapshot> GetIntegrityLedgerSummaryAsync(int maxRepairAttempts, CancellationToken cancellationToken = default) =>
      Task.FromResult(Snapshot);

    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default)
      => Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);

    public ValueTask<ServiceBacklog?> CountServiceBacklogAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<ServiceBacklog?>(null);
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

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
  }
}
