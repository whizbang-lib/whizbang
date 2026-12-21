// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// #3219: the sealed-epoch refold queue is observable. Each drain counts the epochs it drained and refolded, and gauges the
/// epochs still waiting and how long the oldest has waited. Before a drain reports, and after one fails, the gauges report
/// no series: an empty queue and a drain that stopped must not read alike.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Observability/StreamIntegrityMetrics.cs</code-under-test>
/// <docs>resilience/stream-integrity#integrity-instruments</docs>
public class SealedEpochRefoldDrainMetricsTests {
  private const string WAITING = "whizbang.stream_integrity.sealed_epoch_refolds_waiting";
  private const string OLDEST = "whizbang.stream_integrity.sealed_epoch_refold_oldest_age_seconds";
  private const string DRAINED = "whizbang.stream_integrity.sealed_epoch_refolds_drained";
  private const string REFOLDED = "whizbang.stream_integrity.sealed_epoch_refolds_rewritten";

  private static StreamIntegrityMetrics _metrics() =>
    new(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

  private static Meter _meterOf(StreamIntegrityMetrics metrics) => metrics.RepairsUnhealable.Meter;

  [Test]
  public async Task BeforeAnyDrain_NoQueueSeriesIsReported_NeverAZeroAsync() {
    var metrics = _metrics();

    await Assert.That(ProbeMeterReader.ReadSeries(_meterOf(metrics), WAITING)).IsEmpty();
    await Assert.That(ProbeMeterReader.ReadDoubleSeries(_meterOf(metrics), OLDEST)).IsEmpty();
  }

  [Test]
  public async Task EachDrain_IsCounted_AndTheQueueLeftIsGaugedAsync() {
    var metrics = _metrics();

    metrics.UpdateSealedEpochRefoldDrain(new SealedEpochRefoldDrain { Reported = true, Drained = 3, Refolded = 2, Waiting = 5, OldestAgeSeconds = 120 });
    metrics.UpdateSealedEpochRefoldDrain(new SealedEpochRefoldDrain { Reported = true, Drained = 4, Refolded = 1, Waiting = 1, OldestAgeSeconds = 30 });

    await Assert.That(ProbeMeterReader.ReadSeries(_meterOf(metrics), DRAINED).Sum(s => s.Value)).IsEqualTo(7L)
      .Because("the drained count adds every drain, so its rate is the entries drained per tick");
    await Assert.That(ProbeMeterReader.ReadSeries(_meterOf(metrics), REFOLDED).Sum(s => s.Value)).IsEqualTo(3L);
    await Assert.That(ProbeMeterReader.ReadSeries(_meterOf(metrics), WAITING).Single().Value).IsEqualTo(1L)
      .Because("the gauge is what the latest drain left");
    await Assert.That(ProbeMeterReader.ReadDoubleSeries(_meterOf(metrics), OLDEST).Single().Value).IsEqualTo(30d);
  }

  [Test]
  public async Task AnEmptyQueue_GaugesZeroWaiting_AndNoOldestAgeAsync() {
    var metrics = _metrics();

    metrics.UpdateSealedEpochRefoldDrain(new SealedEpochRefoldDrain { Reported = true });

    await Assert.That(ProbeMeterReader.ReadSeries(_meterOf(metrics), WAITING).Single().Value).IsEqualTo(0L);
    await Assert.That(ProbeMeterReader.ReadDoubleSeries(_meterOf(metrics), OLDEST)).IsEmpty()
      .Because("nothing waits, so there is no age to report");
  }

  [Test]
  public async Task ADrainThatDidNotReport_CountsNothing_AndWithdrawsTheGaugesAsync() {
    var metrics = _metrics();
    metrics.UpdateSealedEpochRefoldDrain(new SealedEpochRefoldDrain { Reported = true, Drained = 2, Waiting = 3, OldestAgeSeconds = 10 });

    metrics.UpdateSealedEpochRefoldDrain(SealedEpochRefoldDrain.NotReported);
    metrics.UpdateSealedEpochRefoldDrain(null);

    await Assert.That(ProbeMeterReader.ReadSeries(_meterOf(metrics), WAITING)).IsEmpty();
    await Assert.That(ProbeMeterReader.ReadDoubleSeries(_meterOf(metrics), OLDEST)).IsEmpty();
    await Assert.That(ProbeMeterReader.ReadSeries(_meterOf(metrics), DRAINED).Sum(s => s.Value)).IsEqualTo(2L);
  }
}
