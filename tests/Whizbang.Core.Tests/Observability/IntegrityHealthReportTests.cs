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
/// #3164: the integrity health report is built from the readings the integrity gauges report and nothing else. Each pair
/// states where its seal stands against the origin's last checkpoint, why it stops, and what waits on it; the guard below
/// fails when the report states a number no gauge reports for the same pair, so a second computation cannot creep in.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Observability/IntegrityHealthReport.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Observability/StreamIntegrityMetrics.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Observability/IntegrityCompletion.cs</code-under-test>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
public class IntegrityHealthReportTests {
  internal static readonly Guid Pinned = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
  internal static readonly Guid Epoch = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
  internal static readonly Guid Healthy = Guid.Parse("00000000-0000-0000-0000-0000000000a3");
  internal static readonly Guid Awaiting = Guid.Parse("00000000-0000-0000-0000-0000000000a4");
  internal static readonly Guid WithFact = Guid.Parse("00000000-0000-0000-0000-0000000000a5");
  internal static readonly Guid Unannounced = Guid.Parse("00000000-0000-0000-0000-0000000000a6");
  internal const string LEGACY_FACT = "legacy_composite_children";
  internal static readonly DateTimeOffset RecordedAt = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

  private static WhizbangMetrics _whizbang() =>
    new(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());

  /// <summary>Metrics holding one reading of each kind the report reads: five pairs, each unhealthy for its own reason
  /// but one, and a coverage-gap fact for the service.</summary>
  internal static (StreamIntegrityMetrics Integrity, MaintenanceMetrics Maintenance) Readings() {
    var whizbang = _whizbang();
    var integrity = new StreamIntegrityMetrics(whizbang);
    var maintenance = new MaintenanceMetrics(whizbang);
    var seals = new List<OriginSeal> {
      new(Pinned, 51, 100), new(Epoch, 1001, 1500), new(Healthy, 201, 200), new(Awaiting, 11, 20), new(WithFact, 6, 10),
      new(Unannounced, 3),   // audited by nobody here yet: no checkpoint announced its latest
    };
    integrity.UpdateLedgerGauges(new LedgerGaugeSnapshot { Seals = seals });
    integrity.UpdateVerifiedPercent(IntegrityCompletion.Verified(seals));
    integrity.UpdateRepairRates(new RepairRatesReading { Reported = true, CloseRatioPercent = 120.0, EtaSeconds = 3600.0 });
    integrity.UpdateUnfilledOriginPositions([(Pinned, 7L), (Awaiting, 9L)]);
    integrity.UpdateOriginPositionsAwaitingOperator([(Awaiting, 4L)]);
    maintenance.UpdateCutsAwaitingSeal(new CutsAwaitingSeal {
      Reported = true,
      Origins = new Dictionary<Guid, PendingRows> { [Pinned] = new(12, false), [Epoch] = new(100_000, true) },
    });
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [
        new IntegrityPairHealth(Pinned, "orders") { UnhealableBuckets = 2, ExhaustedBuckets = 3, PinnedSince = RecordedAt, PinAgeSeconds = 3600.0 },
        new IntegrityPairHealth(Epoch, "billing") { StopReason = IntegritySealStops.SEALED_EPOCH },
        new IntegrityPairHealth(Healthy, "catalog"),
        new IntegrityPairHealth(Awaiting, "shipping"),
        new IntegrityPairHealth(WithFact, "inventory") { Facts = [new IntegrityHealthFact(LEGACY_FACT, 6, RecordedAt)] },
      ],
      ServiceFacts = [new IntegrityHealthFact(IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 3, RecordedAt)],
    });
    return (integrity, maintenance);
  }

  [Test]
  public async Task WithoutAHealthReading_ThereIsNoReport_AndTheHealthGaugesReportNoSeriesAsync() {
    var integrity = new StreamIntegrityMetrics(_whizbang());

    await Assert.That(integrity.HealthReport().Reported).IsFalse()
      .Because("an instance that does not hold the maintainer duty reports nothing, never a healthy service");
    foreach (var name in new[] { "whizbang.stream_integrity.seal_pinning_buckets", "whizbang.stream_integrity.seal_stopped",
                                 "whizbang.stream_integrity.health_facts" }) {
      await Assert.That(ProbeMeterReader.ReadSeries(integrity.RepairsUnhealable.Meter, name)).IsEmpty()
        .Because($"{name} has nothing to say before a health reading");
    }
  }

  [Test]
  public async Task Verified_StatesEachOriginsUnverifiedLag_FromTheSameFormulaAsThePercentAsync() {
    var reading = IntegrityCompletion.Verified([new OriginSeal(Pinned, 51, 100), new OriginSeal(Healthy, 201, 200),
                                                new OriginSeal(Epoch, 0, 10)]);

    await Assert.That(reading.Origins.Select(o => o.UnverifiedSequences).ToList()).IsEquivalentTo([50L, 0L, 10L])
      .Because("a seal of 51 verified sequences up to 50 of 100; a seal past the latest leaves nothing; a seal of 0 none");
  }

  [Test]
  public async Task EachPair_StatesTheGaugesReadingsForItsOriginAsync() {
    var (integrity, maintenance) = Readings();

    var report = integrity.HealthReport(maintenance);

    await Assert.That(report.Reported).IsTrue();
    var pinned = report.Pairs.Single(p => p.OriginServiceId == Pinned);
    await Assert.That(pinned.OriginServiceName).IsEqualTo("orders");
    await Assert.That((pinned.SealedThrough, pinned.LatestCommitSequence, pinned.UnverifiedSequences, pinned.VerifiedPercent))
      .IsEqualTo(((long?)51L, (long?)100L, (long?)50L, (double?)50.0));
    await Assert.That((pinned.UnhealableBuckets, pinned.ExhaustedBuckets, pinned.UnplacedHeldEvents, pinned.AwaitingOperator))
      .IsEqualTo((2L, 3L, (long?)7L, (long?)0L));
    await Assert.That((pinned.StreamsHeld, pinned.StreamsHeldCapped)).IsEqualTo(((long?)12L, false));
    var epoch = report.Pairs.Single(p => p.OriginServiceId == Epoch);
    await Assert.That((epoch.StopReason, epoch.StreamsHeld, epoch.StreamsHeldCapped))
      .IsEqualTo((IntegritySealStops.SEALED_EPOCH, (long?)100_000L, true));
    await Assert.That(report.Pairs.Single(p => p.OriginServiceId == WithFact).Facts.Single().Value).IsEqualTo(6L);
    await Assert.That((report.VerifiedPercentAllOrigins.HasValue, report.RepairCloseRatioPercent, report.BacklogEtaSeconds))
      .IsEqualTo((true, (double?)120.0, (double?)3600.0));
    await Assert.That(report.CoverageGapStreams).IsEqualTo(3L);
  }

  /// <summary>
  /// #3245: an instance that has just taken the maintainer duty has read no held count until its first position fill or a
  /// reading that read them; it states them as not read, never as 0, which would read as nothing held.
  /// </summary>
  [Test]
  public async Task AnInstanceThatHasReadNoHeldCount_StatesThemAsNotRead_NeverAsZeroAsync() {
    var integrity = new StreamIntegrityMetrics(_whizbang());
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading { Reported = true, Pairs = [new IntegrityPairHealth(Awaiting, "shipping")] });

    var pair = integrity.HealthReport().Pairs.Single();

    await Assert.That((pair.UnplacedHeldEvents, pair.AwaitingOperator)).IsEqualTo(((long?)null, (long?)null))
      .Because("a count this instance did not read is not 0");
  }

  /// <summary>
  /// #3245: a health reading that read the held counts states them on an instance whose position fill has not run, and
  /// publishes them to their gauges, so every number the report states is still a gauge's value.
  /// </summary>
  [Test]
  public async Task AReadingThatReadTheHeldCounts_StatesThemBeforeAnyFill_AndPublishesThemToTheirGaugesAsync() {
    var integrity = new StreamIntegrityMetrics(_whizbang());
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(Awaiting, "shipping"), new IntegrityPairHealth(Healthy, "catalog")],
      UnfilledOriginPositions = [(Awaiting, 1606L)],
      OriginPositionsAwaitingOperator = [(Awaiting, 560L)],
    });

    var report = integrity.HealthReport();

    var held = report.Pairs.Single(p => p.OriginServiceId == Awaiting);
    await Assert.That((held.UnplacedHeldEvents, held.AwaitingOperator)).IsEqualTo(((long?)1606L, (long?)560L));
    await Assert.That(held.Reason).IsEqualTo(IntegrityPairReport.AWAITING_OPERATOR)
      .Because("held events awaiting an operator make the pair unhealthy from the first report");
    var clean = report.Pairs.Single(p => p.OriginServiceId == Healthy);
    await Assert.That((clean.UnplacedHeldEvents, clean.AwaitingOperator)).IsEqualTo(((long?)0L, (long?)0L))
      .Because("read, an origin the counts leave out holds none");
    var gauges = GaugeValues.Read(integrity, new MaintenanceMetrics(_whizbang()));
    await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.origin_positions_unfilled", Awaiting.ToString(), 1606L);
    await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.origin_positions_awaiting_operator", Awaiting.ToString(), 560L);
  }

  [Test]
  public async Task AReadingNotTaken_PublishesNoHeldCountAsync() {
    var integrity = new StreamIntegrityMetrics(_whizbang());
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = false,
      UnfilledOriginPositions = [(Awaiting, 5L)],
      OriginPositionsAwaitingOperator = [(Awaiting, 2L)],
    });
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading { Reported = true, Pairs = [new IntegrityPairHealth(Awaiting, "shipping")] });

    var pair = integrity.HealthReport().Pairs.Single();

    await Assert.That((pair.UnplacedHeldEvents, pair.AwaitingOperator)).IsEqualTo(((long?)null, (long?)null))
      .Because("a reading that was not taken read nothing");

    integrity.UpdateIntegrityHealth(null);
    await Assert.That(integrity.HealthReport().Reported).IsFalse().Because("a withdrawn reading reports nothing and publishes nothing");
  }

  [Test]
  public async Task WithoutTheMaintenanceGauges_TheStreamsHeldAreUnknown_NotZeroAsync() {
    var (integrity, _) = Readings();

    var report = integrity.HealthReport();

    await Assert.That(report.Pairs.All(p => p.StreamsHeld is null)).IsTrue()
      .Because("a count nobody read is unknown, and a zero would claim the seal holds nothing back");
  }

  [Test]
  public async Task MaintenanceGaugesWithNoReading_LeaveTheStreamsHeldUnknownAsync() {
    var (integrity, _) = Readings();
    var maintenance = new MaintenanceMetrics(_whizbang());

    var report = integrity.HealthReport(maintenance);

    await Assert.That(report.Pairs.All(p => p.StreamsHeld is null && !p.StreamsHeldCapped)).IsTrue()
      .Because("an instance that has not read the held streams states them as unknown, never as none");
  }

  [Test]
  public async Task AnOriginWhoseLatestIsUnknown_HasNoLatestSequenceSeriesAsync() {
    var (integrity, _) = Readings();

    var latest = ProbeMeterReader.ReadSeries(integrity.RepairsUnhealable.Meter, "whizbang.stream_integrity.origin_latest_sequence");

    await Assert.That(latest.Count).IsEqualTo(5);
    await Assert.That(latest.Any(s => Equals(s.Tags["origin_service_id"], Unannounced.ToString()))).IsFalse()
      .Because("a latest no checkpoint announced is unknown, and a zero would read as nothing committed");
  }

  [Test]
  public async Task AnOriginWithNoSealReadingYet_StatesNoPositionsAsync() {
    var integrity = new StreamIntegrityMetrics(_whizbang());
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading { Reported = true, Pairs = [new IntegrityPairHealth(Pinned, "orders")] });

    var pair = integrity.HealthReport().Pairs.Single();

    await Assert.That((pair.SealedThrough, pair.LatestCommitSequence, pair.UnverifiedSequences, pair.VerifiedPercent))
      .IsEqualTo(((long?)null, (long?)null, (long?)null, (double?)null));
    await Assert.That(pair.Healthy).IsTrue().Because("nothing is known to stop it");
  }

  [Test]
  public async Task EachPair_IsUnhealthyForItsFirstReason_InTheDocumentedOrderAsync() {
    var (integrity, maintenance) = Readings();

    var reasons = integrity.HealthReport(maintenance).Pairs.ToDictionary(p => p.OriginServiceId, p => p.Reason);

    await Assert.That(reasons[Pinned]).IsEqualTo(IntegrityPairReport.PINNED);
    await Assert.That(reasons[Epoch]).IsEqualTo(IntegritySealStops.SEALED_EPOCH);
    await Assert.That(reasons[Healthy]).IsNull();
    await Assert.That(reasons[Awaiting]).IsEqualTo(IntegrityPairReport.AWAITING_OPERATOR);
    await Assert.That(reasons[WithFact]).IsEqualTo(LEGACY_FACT)
      .Because("a fact recorded for the origin above zero needs attention, whoever recorded it");
  }

  [Test]
  public async Task APinOutranksAStop_WhichOutranksHeldEventsAwaitingAnOperator_WhichOutrankAFactAsync() {
    var pair = new IntegrityPairReport(Pinned, "orders") {
      ExhaustedBuckets = 1,
      StopReason = IntegritySealStops.HELD_EVENTS,
      AwaitingOperator = 1,
      Facts = [new IntegrityHealthFact(LEGACY_FACT, 1, RecordedAt)],
    };

    await Assert.That(pair.Reason).IsEqualTo(IntegrityPairReport.PINNED);
    await Assert.That((pair with { ExhaustedBuckets = 0 }).Reason).IsEqualTo(IntegritySealStops.HELD_EVENTS);
    await Assert.That((pair with { ExhaustedBuckets = 0, StopReason = null }).Reason).IsEqualTo(IntegrityPairReport.AWAITING_OPERATOR);
    await Assert.That((pair with { ExhaustedBuckets = 0, StopReason = null, AwaitingOperator = 0 }).Reason).IsEqualTo(LEGACY_FACT);
    await Assert.That((pair with { ExhaustedBuckets = 0, StopReason = null, AwaitingOperator = 0, Facts = [new IntegrityHealthFact(LEGACY_FACT, 0, RecordedAt)] }).Healthy)
      .IsTrue().Because("a fact recorded at zero is evidence of health");
  }

  [Test]
  public async Task TheService_IsHealthyOnlyWhenEveryPairIsAndNoServiceFactIsAboveZeroAsync() {
    var integrity = new StreamIntegrityMetrics(_whizbang());
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(Healthy, "catalog")],
      ServiceFacts = [new IntegrityHealthFact(IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 0, RecordedAt)],
    });
    await Assert.That(integrity.HealthReport().Healthy).IsTrue();

    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(Healthy, "catalog")],
      ServiceFacts = [new IntegrityHealthFact(IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 2, RecordedAt)],
    });
    var report = integrity.HealthReport();
    await Assert.That((report.Healthy, report.ServiceHealthy)).IsEqualTo((false, false));

    integrity.UpdateIntegrityHealth(new IntegrityHealthReading { Reported = true, Pairs = [new IntegrityPairHealth(Pinned, "orders") { UnhealableBuckets = 1 }] });
    report = integrity.HealthReport();
    await Assert.That((report.Healthy, report.ServiceHealthy, report.CoverageGapStreams)).IsEqualTo((false, true, 0L));
  }

  /// <summary>
  /// THE GUARD (#3164): every number the report states for a pair is the value a gauge reports for that pair's origin
  /// (and every service number a service gauge's). A report field computed anywhere but in the gauges' readings fails
  /// here, because no gauge reports it.
  /// </summary>
  [Test]
  public async Task EveryNumberTheReportStates_IsAGaugesValue_ForTheSameOriginAsync() {
    var (integrity, maintenance) = Readings();
    var gauges = GaugeValues.Read(integrity, maintenance);

    var report = integrity.HealthReport(maintenance);

    foreach (var pair in report.Pairs) {
      var origin = pair.OriginServiceId.ToString();
      await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.sealed_through", origin, pair.SealedThrough);
      await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.origin_latest_sequence", origin, pair.LatestCommitSequence);
      await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.unverified_sequences", origin, pair.UnverifiedSequences);
      await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.verified_percent", origin, pair.VerifiedPercent);
      await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.seal_pinning_buckets", origin, pair.UnhealableBuckets, ("state", "unhealable"));
      await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.seal_pinning_buckets", origin, pair.ExhaustedBuckets, ("state", "exhausted"));
      await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.seal_pin_age_seconds", origin, pair.PinAgeSeconds);
      await GaugeValues.AssertGaugedOrAbsentAsZeroAsync(gauges, "whizbang.stream_integrity.origin_positions_unfilled", origin, pair.UnplacedHeldEvents!.Value);
      await GaugeValues.AssertGaugedOrAbsentAsZeroAsync(gauges, "whizbang.stream_integrity.origin_positions_awaiting_operator", origin, pair.AwaitingOperator!.Value);
      await GaugeValues.AssertGaugedOrAbsentAsZeroAsync(gauges, "whizbang.maintenance.eligible_not_yet_deleted_by_origin", origin, pair.StreamsHeld!.Value);
      if (pair.StopReason is { } stop) {
        await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.seal_stopped", origin, 1L, ("reason", stop));
      }
      foreach (var fact in pair.Facts) {
        await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.health_facts", origin, fact.Value, ("fact", fact.Name));
      }
    }
    foreach (var fact in report.ServiceFacts) {
      await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.health_facts", Guid.Empty.ToString(), fact.Value, ("fact", fact.Name));
    }
    await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.verified_percent_all_origins", null, report.VerifiedPercentAllOrigins);
    await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.repair_close_ratio_percent", null, report.RepairCloseRatioPercent);
    await GaugeValues.AssertGaugedAsync(gauges, "whizbang.stream_integrity.backlog_eta_seconds", null, report.BacklogEtaSeconds);
  }
}

/// <summary>Every value every gauge of the integrity and maintenance meters reports, read in one pass, for the guards.</summary>
internal static class GaugeValues {
  internal sealed record Series(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);

  internal static List<Series> Read(StreamIntegrityMetrics integrity, MaintenanceMetrics maintenance) {
    var meters = new[] { integrity.RepairsUnhealable.Meter, maintenance.RetentionAdopted.Meter };
    var seen = new List<Series>();
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (meters.Contains(instrument.Meter)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => _add(seen, instrument, value, tags));
    listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => _add(seen, instrument, value, tags));
    listener.Start();
    listener.RecordObservableInstruments();
    lock (seen) { return [.. seen]; }
  }

  private static void _add(List<Series> seen, Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) {
    var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
    foreach (var tag in tags) {
      dict[tag.Key] = tag.Value is bool b ? _text(b) : tag.Value;
    }
    lock (seen) { seen.Add(new Series(instrument.Name, value, dict)); }
  }

  private static string _text(bool value) => value ? "true" : "false";

  /// <summary>The values the gauges report for <paramref name="origin"/> (null: untagged) on every instrument.</summary>
  internal static IEnumerable<double> ValuesFor(List<Series> gauges, string? origin) =>
    gauges.Where(s => origin is null
        ? !s.Tags.ContainsKey(StreamIntegrityMetrics.ORIGIN_SERVICE_ID_TAG)
        : Equals(s.Tags.GetValueOrDefault(StreamIntegrityMetrics.ORIGIN_SERVICE_ID_TAG), origin))
      .Select(s => s.Value);

  internal static async Task AssertGaugedAsync(List<Series> gauges, string instrument, string? origin, double? value,
      params (string Key, string Value)[] tags) {
    if (value is null) {
      return;
    }
    var match = gauges.Any(s => s.Instrument == instrument
      && (origin is null || Equals(s.Tags.GetValueOrDefault(StreamIntegrityMetrics.ORIGIN_SERVICE_ID_TAG), origin))
      && tags.All(t => Equals(s.Tags.GetValueOrDefault(t.Key), t.Value))
      && s.Value == value.Value);
    await Assert.That(match).IsTrue()
      .Because($"the report states {value} for {origin ?? "the service"}, and {instrument} must report it ({string.Join(",", tags)})");
  }

  internal static async Task AssertGaugedOrAbsentAsZeroAsync(List<Series> gauges, string instrument, string origin, long value) {
    if (value == 0 && !gauges.Any(s => s.Instrument == instrument && Equals(s.Tags.GetValueOrDefault(StreamIntegrityMetrics.ORIGIN_SERVICE_ID_TAG), origin))) {
      return;   // the gauge leaves an origin with none out; the report states it as 0
    }
    await AssertGaugedAsync(gauges, instrument, origin, value);
  }
}
