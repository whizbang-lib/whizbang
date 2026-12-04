// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2811: the maintenance step that carries rewind flags no queued work carries. A cursor flagged RewindRequired while
/// nothing is queued for its stream (an operator's or a maintenance declaration) is rewound only once its trigger is
/// queued; the step asks the coordinator to do that each maintenance pass, within the configured bound and retry
/// interval, and reports what it carried and what it cleared.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/FlaggedRewindCarryStep.cs</code-under-test>
[Category("Unit")]
// The meter listener sees every instrument of these names, so the tests that count them do not run side by side.
[NotInParallel(nameof(FlaggedRewindCarryStepTests))]
public class FlaggedRewindCarryStepTests {
  private const string CARRIED_METRIC = "whizbang.perspective.flagged_rewinds_carried";
  private const string CLEARED_METRIC = "whizbang.perspective.flagged_rewinds_cleared";

  [Test]
  public async Task Carry_AsksTheCoordinatorWithTheConfiguredBoundAndRetry_AndCountsAndLogsWhatItCarriedAsync() {
    var coordinator = new CarryingCoordinator(new FlaggedRewindCarry(4, 0));
    var logger = new ListLogger();
    var measured = new List<(string Name, long Value)>();
    await using var meterServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
    using var listener = _listen(measured, meterServices.GetRequiredService<IMeterFactory>());
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meterServices.GetRequiredService<IMeterFactory>()));
    await using var services = _services(coordinator, new PerspectiveRewindOptions {
      MaxFlaggedRewindsCarriedPerPass = 25,
      FlaggedRewindCarryRetryInterval = TimeSpan.FromMinutes(7),
    }, metrics);

    var carry = await new FlaggedRewindCarryStep(logger).CarryAsync(services, CancellationToken.None);

    await Assert.That(carry).IsEqualTo(new FlaggedRewindCarry(4, 0));
    await Assert.That(coordinator.Calls).IsEquivalentTo([(25, TimeSpan.FromMinutes(7))]);
    listener.RecordObservableInstruments();
    await Assert.That(measured.Where(m => m.Value != 0)).IsEquivalentTo([(CARRIED_METRIC, 4L)])
      .Because("what was carried is counted; nothing was cleared, so nothing is counted for it");
    await Assert.That(logger.Entries.Select(e => e.Level)).IsEquivalentTo([LogLevel.Information]);
    await Assert.That(logger.Entries[0].Message).Contains("4");
  }

  [Test]
  public async Task Carry_AFlagItCleared_IsLoggedAtWarning_AndCountedAsync() {
    var coordinator = new CarryingCoordinator(new FlaggedRewindCarry(1, 2));
    var logger = new ListLogger();
    var measured = new List<(string Name, long Value)>();
    await using var meterServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
    using var listener = _listen(measured, meterServices.GetRequiredService<IMeterFactory>());
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meterServices.GetRequiredService<IMeterFactory>()));
    await using var services = _services(coordinator, new PerspectiveRewindOptions(), metrics);

    await new FlaggedRewindCarryStep(logger).RunAsync(services, CancellationToken.None);

    await Assert.That(coordinator.Calls).IsEquivalentTo(
      [(PerspectiveRewindOptions.DEFAULT_MAX_FLAGGED_REWINDS_CARRIED_PER_PASS, TimeSpan.FromHours(1))]);
    listener.RecordObservableInstruments();
    await Assert.That(measured.Where(m => m.Value != 0)).IsEquivalentTo([(CARRIED_METRIC, 1L), (CLEARED_METRIC, 2L)]);
    await Assert.That(logger.Entries.Select(e => e.Level)).IsEquivalentTo([LogLevel.Information, LogLevel.Warning])
      .Because("what was carried is said at Information; a cleared flag is a rewind that will never happen, said at Warning");
  }

  [Test]
  public async Task Carry_ThatFindsNothing_LogsNothing_AndAHostWithoutMetricsStillCarriesAsync() {
    var coordinator = new CarryingCoordinator(default);
    var logger = new ListLogger();
    await using var services = _services(coordinator, new PerspectiveRewindOptions(), metrics: null);

    var carry = await new FlaggedRewindCarryStep(logger).CarryAsync(services, CancellationToken.None);

    await Assert.That(carry).IsEqualTo(default(FlaggedRewindCarry));
    await Assert.That(coordinator.Calls.Count).IsEqualTo(1);
    await Assert.That(logger.Entries).IsEmpty();
  }

  [Test]
  public async Task Carry_IsSkipped_WhenRewindsAreOff_TheBoundIsZero_OrThereIsNoCoordinatorAsync() {
    var off = new CarryingCoordinator(new FlaggedRewindCarry(1, 0));
    var zero = new CarryingCoordinator(new FlaggedRewindCarry(1, 0));
    await using var offServices = _services(off, new PerspectiveRewindOptions { Enabled = false }, metrics: null);
    await using var zeroServices = _services(zero, new PerspectiveRewindOptions { MaxFlaggedRewindsCarriedPerPass = 0 }, metrics: null);
    await using var noCoordinator = new ServiceCollection().BuildServiceProvider();
    var step = new FlaggedRewindCarryStep(NullLogger<FlaggedRewindCarryStep>.Instance);

    var skippedOff = await step.CarryAsync(offServices, CancellationToken.None);
    var skippedZero = await step.CarryAsync(zeroServices, CancellationToken.None);
    var skippedNone = await step.CarryAsync(noCoordinator, CancellationToken.None);

    await Assert.That((skippedOff, skippedZero, skippedNone)).IsEqualTo((default(FlaggedRewindCarry), default(FlaggedRewindCarry), default(FlaggedRewindCarry)));
    await Assert.That(off.Calls.Count + zero.Calls.Count).IsEqualTo(0)
      .Because("rewinds turned off carry no flag, and neither does a bound of zero");
  }

  [Test]
  public async Task Step_IsNamed_AndChecksItsArgumentsAsync() {
    var step = new FlaggedRewindCarryStep(NullLogger<FlaggedRewindCarryStep>.Instance);

    await Assert.That(step.Name).IsEqualTo("flagged-rewind-carry");
    await using var withLogging = new ServiceCollection().AddLogging().BuildServiceProvider();
    await using var withoutLogging = new ServiceCollection().BuildServiceProvider();
    await Assert.That(FlaggedRewindCarryStep.FromServices(withLogging)).IsNotNull();
    await Assert.That(FlaggedRewindCarryStep.FromServices(withoutLogging)).IsNotNull()
      .Because("a host with no logging still gets the step, logging nowhere");
    await Assert.That(() => FlaggedRewindCarryStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new FlaggedRewindCarryStep(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await step.RunAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await step.CarryAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  // ===== Helpers =====

  private static ServiceProvider _services(IWorkCoordinator coordinator, PerspectiveRewindOptions options, PerspectiveMetrics? metrics) {
    var services = new ServiceCollection()
      .AddSingleton(coordinator)
      .AddSingleton(Options.Create(options));
    if (metrics is not null) {
      services.AddSingleton(metrics);
    }
    return services.BuildServiceProvider();
  }

  private static MeterListener _listen(List<(string Name, long Value)> measured, IMeterFactory factory) {
    var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        // Only this test's meters: a meter a factory creates is scoped to it.
        if (ReferenceEquals(instrument.Meter.Scope, factory) && instrument.Name is CARRIED_METRIC or CLEARED_METRIC) {
          l.EnableMeasurementEvents(instrument);
        }
      }
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => {
      lock (measured) {
        measured.Add((instrument.Name, value));
      }
    });
    listener.Start();
    return listener;
  }

  private sealed class CarryingCoordinator(FlaggedRewindCarry answer) : NoOpWorkCoordinator, IWorkCoordinator {
    public List<(int Max, TimeSpan RetryAfter)> Calls { get; } = [];

    public Task<FlaggedRewindCarry> CarryFlaggedRewindsAsync(int maxCursors, TimeSpan retryAfter, CancellationToken cancellationToken = default) {
      Calls.Add((maxCursors, retryAfter));
      return Task.FromResult(answer);
    }
  }

  private sealed class ListLogger : ILogger<FlaggedRewindCarryStep> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }
}
