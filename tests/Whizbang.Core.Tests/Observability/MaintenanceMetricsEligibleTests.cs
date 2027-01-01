// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// #2365, owner decision: <c>whizbang.maintenance.eligible_not_yet_deleted</c>, the streams due for a cut that the seal
/// gate holds, per task, from a bounded count. No reading reports no series.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Observability/MaintenanceMetrics.cs</code-under-test>
/// <docs>resilience/stream-integrity#integrity-instruments</docs>
public class MaintenanceMetricsEligibleTests {
  private const string ELIGIBLE = "whizbang.maintenance.eligible_not_yet_deleted";

  private static MaintenanceMetrics _metrics() =>
    new(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

  [Test]
  public async Task AReading_IsOneSeriesPerTask_WithItsCap_AndAWithdrawnOneIsNoneAsync() {
    var metrics = _metrics();
    var meter = metrics.RowsAffected.Meter;
    await Assert.That(ProbeMeterReader.ReadSeries(meter, ELIGIBLE)).IsEmpty().Because("no reading is not zero");

    metrics.UpdateCutsAwaitingSeal(new CutsAwaitingSeal {
      Reported = true,
      Tasks = new Dictionary<string, PendingRows>(StringComparer.Ordinal) {
        ["truncate"] = new(4, false),
        ["archive"] = new(1000, true),
      },
    });

    var series = ProbeMeterReader.ReadSeries(meter, ELIGIBLE)
      .ToDictionary(s => (string)s.Tags["task"]!, s => (s.Value, (bool)s.Tags["capped"]!));
    await Assert.That(series["truncate"]).IsEqualTo((4L, false));
    await Assert.That(series["archive"]).IsEqualTo((1000L, true));

    metrics.UpdateCutsAwaitingSeal(null);
    await Assert.That(ProbeMeterReader.ReadSeries(meter, ELIGIBLE)).IsEmpty()
      .Because("an instance without the maintainer duty withdraws the reading");
  }

  /// <summary>
  /// #2667: the streams held by each origin's seal, one series per origin with its cap, so an origin whose seal is pinned
  /// shows how much archiving it holds back. Read beside <c>whizbang.stream_integrity.sealed_through</c> (the seal's
  /// position) and <c>verified_percent</c> (its lag), which carry the same <c>origin_service_id</c>.
  /// </summary>
  [Test]
  public async Task AReading_IsOneSeriesPerOriginHoldingStreams_WithItsCap_AndAWithdrawnOneIsNoneAsync() {
    var metrics = _metrics();
    var meter = metrics.RowsAffected.Meter;
    var pinned = new Guid("0192f1a0-0000-7000-8000-000000002667");
    var other = new Guid("0192f1a0-0000-7000-8000-000000002668");
    await Assert.That(ProbeMeterReader.ReadSeries(meter, BY_ORIGIN)).IsEmpty().Because("no reading is not zero");

    metrics.UpdateCutsAwaitingSeal(new CutsAwaitingSeal {
      Reported = true,
      Tasks = new Dictionary<string, PendingRows>(StringComparer.Ordinal) { ["archive"] = new(2001, false) },
      Origins = new Dictionary<Guid, PendingRows> { [pinned] = new(2000, false), [other] = new(100_000, true) },
    });

    var series = ProbeMeterReader.ReadSeries(meter, BY_ORIGIN)
      .ToDictionary(s => (string)s.Tags["origin_service_id"]!, s => (s.Value, (bool)s.Tags["capped"]!));
    await Assert.That(series[pinned.ToString()]).IsEqualTo((2000L, false));
    await Assert.That(series[other.ToString()]).IsEqualTo((100_000L, true));
    await Assert.That(series.Count).IsEqualTo(2).Because("a stream held only by a lane or a consumer names no origin");

    metrics.UpdateCutsAwaitingSeal(null);
    await Assert.That(ProbeMeterReader.ReadSeries(meter, BY_ORIGIN)).IsEmpty()
      .Because("an instance without the maintainer duty withdraws the reading");
  }

  private const string BY_ORIGIN = "whizbang.maintenance.eligible_not_yet_deleted_by_origin";
}
