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
/// #3378: what the end-of-life step did with streams and what still waits, on the <c>Whizbang.Maintenance</c> meter: no
/// series names a stream or a tenant, and no reading is not zero.
/// </summary>
/// <docs>operations/observability/metrics#stream-end-of-life</docs>
/// <code-under-test>src/Whizbang.Core/Observability/MaintenanceMetrics.cs</code-under-test>
public class MaintenanceMetricsDispositionTests {
  private const string PREFIX = "whizbang.maintenance.stream_disposition.";
  private static readonly DateTimeOffset _now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

  private static MaintenanceMetrics _metrics() =>
    new(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

  [Test]
  public async Task ADisposedStream_CountsItselfAndItsEvents_AndOnePutOffIsCountedByReasonAsync() {
    var metrics = _metrics();
    var meter = metrics.RowsAffected.Meter;

    metrics.RecordStreamDisposed(StreamDispositionOutcome.ARCHIVED, "IdleTtl", 7);
    metrics.RecordStreamDisposed(StreamDispositionOutcome.ARCHIVED, "IdleTtl", 3);
    metrics.RecordStreamDisposed(StreamDispositionOutcome.PURGED, "MaxAge", 0);
    metrics.RecordStreamPutOff(StreamPutOffReason.HOOK_CANCELED, "MaxAge");

    await Assert.That(_series(meter, "streams", "outcome")).IsEquivalentTo([("archived", "IdleTtl", 2L), ("purged", "MaxAge", 1L)]);
    await Assert.That(_series(meter, "events", "outcome")).IsEquivalentTo([("archived", "IdleTtl", 10L), ("purged", "MaxAge", 0L)]);
    await Assert.That(_series(meter, "put_off", "reason")).IsEquivalentTo([("hook_canceled", "MaxAge", 1L)]);
    await Assert.That(ProbeMeterReader.ReadSeries(meter, PREFIX + "streams").SelectMany(s => s.Tags.Keys).Distinct()).IsEquivalentTo(["outcome", "trigger"])
      .Because("a tag that names a stream or a tenant would be a series each");
  }

  [Test]
  public async Task TheBacklog_IsOneSeriesWithItsCap_AndItsOldestAge_AndAWithdrawnOneIsNoneAsync() {
    var metrics = _metrics();
    var meter = metrics.RowsAffected.Meter;
    await Assert.That(ProbeMeterReader.ReadSeries(meter, PREFIX + "waiting")).IsEmpty().Because("no reading is not zero");
    await Assert.That(ProbeMeterReader.ReadDoubleSeries(meter, PREFIX + "oldest_waiting_age_seconds")).IsEmpty();

    metrics.UpdateStreamDispositionBacklog(new StreamDispositionBacklog(new PendingRows(100_000, true), _now.AddDays(-2)), _now);
    var capped = ProbeMeterReader.ReadSeries(meter, PREFIX + "waiting").Single();
    var age = ProbeMeterReader.ReadDoubleSeries(meter, PREFIX + "oldest_waiting_age_seconds").Single();
    metrics.UpdateStreamDispositionBacklog(new StreamDispositionBacklog(new PendingRows(0, false), null), _now);
    var empty = ProbeMeterReader.ReadSeries(meter, PREFIX + "waiting").Single();
    var noAge = ProbeMeterReader.ReadDoubleSeries(meter, PREFIX + "oldest_waiting_age_seconds");
    metrics.UpdateStreamDispositionBacklog(null, _now);

    await Assert.That((capped.Value, (bool)capped.Tags["capped"]!)).IsEqualTo((100_000L, true));
    await Assert.That((age.Value, (bool)age.Tags["capped"]!)).IsEqualTo((TimeSpan.FromDays(2).TotalSeconds, true));
    await Assert.That((empty.Value, (bool)empty.Tags["capped"]!)).IsEqualTo((0L, false)).Because("a backlog that is clear says so");
    await Assert.That(noAge).IsEmpty();
    await Assert.That(ProbeMeterReader.ReadSeries(meter, PREFIX + "waiting")).IsEmpty()
      .Because("an instance without the maintainer duty withdraws the reading");
  }

  private static List<(string Tag, string Trigger, long Value)> _series(Meter meter, string name, string tag) =>
    [.. ProbeMeterReader.ReadSeries(meter, PREFIX + name).Where(s => s.Tags.ContainsKey(tag)).Select(s => ((string)s.Tags[tag]!, (string)s.Tags["trigger"]!, s.Value))];
}
