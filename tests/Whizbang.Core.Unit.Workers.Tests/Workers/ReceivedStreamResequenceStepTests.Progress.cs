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
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3256: the rewinds a re-sequence pass causes are visible per perspective: the declared counter is tagged with the
/// perspective whose cursor each rewind flagged, and the pass logs them by perspective, so an operator sees which read
/// models a sweep is replaying, and how many, while it runs.
/// </summary>
public partial class ReceivedStreamResequenceStepTests {
  [Test]
  public async Task ADeclaringPass_CountsItsRewindsPerPerspective_AndLogsThemByPerspectiveAsync() {
    var resequencer = new ScriptedResequencer(request => new ReceivedStreamResequenceReport(
      request.RunId, request.DryRun, 5,
      [
        _resequenced(rewinds: 2) with { RewoundPerspectives = ["Orders.Summary", "Orders.Lines"] },
        _resequenced(rewinds: 1) with { RewoundPerspectives = ["Orders.Summary"] },
        // A re-sequence that does not name its perspectives is still counted, untagged.
        _resequenced(rewinds: 1),
      ], [], null));
    var logger = new CapturingLogger();
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var declared = new List<(long Value, string? Perspective)>();
    using var listener = _listenDeclared(meters, declared);
    var services = new ServiceCollection()
      .AddSingleton<IReceivedStreamResequencer>(resequencer)
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_t0))
      .AddSingleton(new Whizbang.Core.Observability.PerspectiveMetrics(
        new Whizbang.Core.Observability.WhizbangMetrics(meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>())))
      .AddSingleton<IOptions<ReceivedStreamResequenceOptions>>(Options.Create(new ReceivedStreamResequenceOptions()))
      .BuildServiceProvider();

    _ = await new ReceivedStreamResequenceStep(logger).ResequenceAsync(services, CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That(declared.GroupBy(d => d.Perspective ?? "(untagged)").Select(g => $"{g.Key}={g.Sum(d => d.Value)}").Order(StringComparer.Ordinal).ToList())
      .IsEquivalentTo(["(untagged)=1", "Orders.Lines=1", "Orders.Summary=2"]);
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
      && e.Message == "Received stream re-sequence declared 4 perspective rewind(s) this pass, by perspective: Orders.Lines 1, "
        + "Orders.Summary 2, unnamed 1 (#3256)")).IsEqualTo(1);
  }

  [Test]
  public async Task ADryRun_CountsNoDeclaredRewind_AndLogsNoPerPerspectiveLineAsync() {
    var resequencer = new ScriptedResequencer(request => new ReceivedStreamResequenceReport(
      request.RunId, request.DryRun, 5, [_resequenced(rewinds: 1) with { RewoundPerspectives = ["Orders.Summary"] }], [], null));
    var logger = new CapturingLogger();
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var declared = new List<(long Value, string? Perspective)>();
    using var listener = _listenDeclared(meters, declared);
    var services = new ServiceCollection()
      .AddSingleton<IReceivedStreamResequencer>(resequencer)
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_t0))
      .AddSingleton(new Whizbang.Core.Observability.PerspectiveMetrics(
        new Whizbang.Core.Observability.WhizbangMetrics(meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>())))
      .AddSingleton<IOptions<ReceivedStreamResequenceOptions>>(Options.Create(new ReceivedStreamResequenceOptions {
        Mode = ReceivedStreamResequenceMode.DryRun,
      }))
      .BuildServiceProvider();

    _ = await new ReceivedStreamResequenceStep(logger).ResequenceAsync(services, CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That(declared.Sum(d => d.Value)).IsEqualTo(0L).Because("a dry run declares no rewind");
    await Assert.That(logger.Entries.Any(e => e.Message.Contains("by perspective", StringComparison.Ordinal))).IsFalse();
  }

  [Test]
  public async Task ALoggerBelowInformation_WritesNoPerPerspectiveLine_AndTheCounterStillCountsAsync() {
    var resequencer = new ScriptedResequencer(request => new ReceivedStreamResequenceReport(
      request.RunId, request.DryRun, 5, [_resequenced(rewinds: 1) with { RewoundPerspectives = ["Orders.Summary"] }], [], null));
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var declared = new List<(long Value, string? Perspective)>();
    using var listener = _listenDeclared(meters, declared);
    var services = new ServiceCollection()
      .AddSingleton<IReceivedStreamResequencer>(resequencer)
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_t0))
      .AddSingleton(new Whizbang.Core.Observability.PerspectiveMetrics(
        new Whizbang.Core.Observability.WhizbangMetrics(meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>())))
      .AddSingleton<IOptions<ReceivedStreamResequenceOptions>>(Options.Create(new ReceivedStreamResequenceOptions()))
      .BuildServiceProvider();

    _ = await new ReceivedStreamResequenceStep(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
      .ResequenceAsync(services, CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That(declared.Where(d => d.Value > 0).Select(d => $"{d.Perspective}={d.Value}").ToList()).IsEquivalentTo(["Orders.Summary=1"]);
  }

  private static System.Diagnostics.Metrics.MeterListener _listenDeclared(ServiceProvider meters, List<(long Value, string? Perspective)> declared) {
    var factory = meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
    var listener = new System.Diagnostics.Metrics.MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Scope == factory && instrument.Name == "whizbang.perspective.received_stream_resequence.declared") {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      string? perspective = null;
      foreach (var tag in tags) {
        perspective = tag.Key == "perspective_name" ? tag.Value as string : perspective;
      }
      declared.Add((value, perspective));
    });
    listener.Start();
    return listener;
  }
}
