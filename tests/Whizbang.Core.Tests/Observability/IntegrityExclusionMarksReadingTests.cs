// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// #3289: the integrity exclusion marks are visible per origin and state (held at the origin, pending its answer, unknown
/// to it), as a gauge and in the integrity health report, so their growth shows up as a signal: many exclusions point at an
/// upstream defect, not a storage problem. The reading is information, never a reason a pair is unhealthy.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Observability/StreamIntegrityMetrics.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Observability/IntegrityHealthReport.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Observability/IntegrityHealthLog.cs</code-under-test>
/// <docs>resilience/integrity-exclusions#metrics</docs>
public class IntegrityExclusionMarksReadingTests {
  private static readonly Guid _origin = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
  private static readonly Guid _other = Guid.Parse("00000000-0000-0000-0000-0000000000c2");

  private static StreamIntegrityMetrics _metrics() => new(new WhizbangMetrics(
    meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));

  [Test]
  public async Task TheMarks_AreAGauge_PerOriginAndState_EveryStateOfEveryOriginReadAsync() {
    var integrity = _metrics();

    integrity.UpdateExclusionMarks([(_origin, 5L, 2L, 1L), (_other, 0L, 0L, 3L)]);

    var series = ProbeMeterReader.ReadSeries(integrity.ExclusionsMarked.Meter, "whizbang.stream_integrity.exclusion_marks")
      .ConvertAll(s => $"{s.Tags["origin_service_id"]}|{s.Tags["state"]}={s.Value}");
    await Assert.That(series).IsEquivalentTo([
      $"{_origin}|held=5", $"{_origin}|pending=2", $"{_origin}|unknown=1",
      $"{_other}|held=0", $"{_other}|pending=0", $"{_other}|unknown=3",
    ]).Because("each state is a series, zero included, so a state that empties falls to zero rather than vanishing");
  }

  [Test]
  public async Task UntilTheMarksAreRead_TheGaugeReportsNothing_AndAResetForgetsThemAsync() {
    var integrity = _metrics();

    await Assert.That(ProbeMeterReader.ReadSeries(integrity.ExclusionsMarked.Meter, "whizbang.stream_integrity.exclusion_marks")).IsEmpty();
    integrity.UpdateExclusionMarks([(_origin, 1L, 0L, 0L)]);
    integrity.UpdateExclusionMarks(null);
    await Assert.That(ProbeMeterReader.ReadSeries(integrity.ExclusionsMarked.Meter, "whizbang.stream_integrity.exclusion_marks")).IsEmpty();
  }

  [Test]
  public async Task TheHealthReport_StatesEachPairsMarks_ZeroForAnOriginWithNone_AndNotReadBeforeTheyAreReadAsync() {
    var integrity = _metrics();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(_origin, "orders"), new IntegrityPairHealth(_other, "billing")],
    });

    var unread = integrity.HealthReport();
    integrity.UpdateExclusionMarks([(_origin, 5L, 2L, 1L)]);
    var read = integrity.HealthReport();

    await Assert.That(unread.Pairs.All(p => p.ExclusionMarks is null)).IsTrue().Because("a count not read is never stated as 0");
    await Assert.That(read.Pairs.Single(p => p.OriginServiceId == _origin).ExclusionMarks).IsEqualTo(new IntegrityExclusionMarks(5, 2, 1));
    await Assert.That(read.Pairs.Single(p => p.OriginServiceId == _other).ExclusionMarks).IsEqualTo(new IntegrityExclusionMarks(0, 0, 0));
    await Assert.That(read.Pairs.All(p => p.Healthy)).IsTrue().Because("the marks are information, never a reason a pair is unhealthy");
    await Assert.That(new IntegrityExclusionMarks(5, 2, 1).Total).IsEqualTo(8L);
  }

  [Test]
  public async Task TheHealthLog_StatesAnUnhealthyPairsMarks_OrThatTheyWereNotReadAsync() {
    var integrity = _metrics();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(_origin, "orders") { StopReason = IntegritySealStops.SEALED_EPOCH }],
    });
    var unreadLogger = new IntegrityHealthLogTests.CapturingLogger();
    new IntegrityHealthLog(Options.Create(new StreamIntegrityOptions()), unreadLogger).Observe(integrity.HealthReport(), DateTimeOffset.UnixEpoch);
    integrity.UpdateExclusionMarks([(_origin, 5L, 2L, 1L)]);
    var readLogger = new IntegrityHealthLogTests.CapturingLogger();

    new IntegrityHealthLog(Options.Create(new StreamIntegrityOptions()), readLogger).Observe(integrity.HealthReport(), DateTimeOffset.UnixEpoch);

    await Assert.That(readLogger.Entries.Single(e => e.EventId == 31640).Message)
      .Contains("8 exclusion marks (5 held at the origin, 2 pending its answer, 1 unknown to it)");
    await Assert.That(unreadLogger.Entries.Single(e => e.EventId == 31640).Message)
      .Contains("exclusion marks not read yet");
  }
}
