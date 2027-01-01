// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Health;

/// <summary>
/// #3190: <see cref="IntegrityPinAgeHealthSource"/> reads the same <see cref="StreamIntegrityMetrics"/> reading the
/// gauges and <see cref="IntegrityHealthReport"/> read, and reports <see cref="ComponentState.Degraded"/> (never
/// <see cref="ComponentState.Faulted"/>) when any audited integrity pair has stayed pinned longer than
/// <c>Whizbang:StreamIntegrity:HealthLog:DegradedAfter</c>, naming the pair and linking the docs section.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Health/IntegrityPinAgeHealthSource.cs</code-under-test>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
[Category("Health")]
public class IntegrityPinAgeHealthSourceTests {
  private static readonly Guid _ordersOrigin = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
  private static readonly Guid _billingOrigin = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
  private static readonly DateTimeOffset _testNow = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

  private static StreamIntegrityMetrics _metrics() =>
    new(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

  [Test]
  public async Task Metadata_HasStreamIntegrityComponent_AndDegradedCeilingAsync() {
    IWhizbangHealthSource source = new IntegrityPinAgeHealthSource(_metrics(), Options.Create(new StreamIntegrityOptions()));

    await Assert.That(source.Component).IsEqualTo("stream-integrity");
    await Assert.That(source.WorstState).IsEqualTo(ComponentState.Degraded)
      .Because("a pinned seal means verification stopped, not that the service stopped serving; never Faulted/Unhealthy");
  }

  [Test]
  public async Task Report_WithoutReading_IsOperationalAsync() {
    var source = new IntegrityPinAgeHealthSource(_metrics(), Options.Create(new StreamIntegrityOptions()));

    var health = await source.ReportAsync(CancellationToken.None);

    await Assert.That(health.State).IsEqualTo(ComponentState.Operational)
      .Because("an instance without the maintainer duty has no reading and must not report false degradation");
  }

  [Test]
  public async Task Report_PinnedBelowOrAtThreshold_IsOperationalAsync() {
    var metrics = _metrics();
    metrics.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [
        new IntegrityPairHealth(_ordersOrigin, "orders") {
          ExhaustedBuckets = 1,
          PinnedSince = _testNow - TimeSpan.FromHours(24),
          PinAgeSeconds = TimeSpan.FromHours(24).TotalSeconds,
        },
      ],
    });
    var source = new IntegrityPinAgeHealthSource(metrics, Options.Create(new StreamIntegrityOptions()));

    var health = await source.ReportAsync(CancellationToken.None);

    await Assert.That(health.State).IsEqualTo(ComponentState.Operational);
  }

  [Test]
  public async Task Report_PinnedLongerThanDegradedAfter_IsDegraded_NamingPairAndDocsLinkAsync() {
    var metrics = _metrics();
    metrics.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [
        new IntegrityPairHealth(_ordersOrigin, "orders") {
          UnhealableBuckets = 2,
          ExhaustedBuckets = 1,
          PinnedSince = _testNow - TimeSpan.FromHours(25),
          PinAgeSeconds = TimeSpan.FromHours(25).TotalSeconds,
        },
        new IntegrityPairHealth(_billingOrigin, "billing") {
          ExhaustedBuckets = 1,
          PinnedSince = _testNow - TimeSpan.FromHours(2),
          PinAgeSeconds = TimeSpan.FromHours(2).TotalSeconds,
        },
      ],
    });
    var source = new IntegrityPinAgeHealthSource(metrics, Options.Create(new StreamIntegrityOptions()));

    var health = await source.ReportAsync(CancellationToken.None);

    await Assert.That(health.State).IsEqualTo(ComponentState.Degraded);
    await Assert.That(health.Detail).Contains("orders");
    await Assert.That(health.Detail).Contains(_ordersOrigin.ToString());
    await Assert.That(health.Detail).DoesNotContain("billing");
    await Assert.That(health.Detail).Contains("resilience/stream-integrity#integrity-health-report");
  }

  [Test]
  public async Task Report_WhenDegradedAfterIsZero_IsOperationalEvenWhenPinnedForDaysAsync() {
    var metrics = _metrics();
    metrics.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [
        new IntegrityPairHealth(_ordersOrigin, "orders") {
          UnhealableBuckets = 1,
          PinnedSince = _testNow - TimeSpan.FromDays(10),
          PinAgeSeconds = TimeSpan.FromDays(10).TotalSeconds,
        },
      ],
    });
    var source = new IntegrityPinAgeHealthSource(metrics, Options.Create(new StreamIntegrityOptions {
      HealthLog = { DegradedAfter = TimeSpan.Zero },
    }));

    var health = await source.ReportAsync(CancellationToken.None);

    await Assert.That(health.State).IsEqualTo(ComponentState.Operational)
      .Because("DegradedAfter = 0 disables the degraded health check");
  }

  [Test]
  public async Task Report_WhenPinClears_ReturnsToOperationalAsync() {
    var metrics = _metrics();
    metrics.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [
        new IntegrityPairHealth(_ordersOrigin, "orders") {
          UnhealableBuckets = 1,
          PinnedSince = _testNow - TimeSpan.FromHours(26),
          PinAgeSeconds = TimeSpan.FromHours(26).TotalSeconds,
        },
      ],
    });
    var source = new IntegrityPinAgeHealthSource(metrics, Options.Create(new StreamIntegrityOptions()));
    await Assert.That((await source.ReportAsync(CancellationToken.None)).State).IsEqualTo(ComponentState.Degraded);

    metrics.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(_ordersOrigin, "orders")],
    });

    await Assert.That((await source.ReportAsync(CancellationToken.None)).State).IsEqualTo(ComponentState.Operational);
  }

  [Test]
  public async Task Aggregator_EvenUnderStrictPolicy_ReportsDegradedNeverUnhealthyAsync() {
    var metrics = _metrics();
    metrics.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [
        new IntegrityPairHealth(_ordersOrigin, "orders") {
          UnhealableBuckets = 1,
          PinnedSince = _testNow - TimeSpan.FromHours(30),
          PinAgeSeconds = TimeSpan.FromHours(30).TotalSeconds,
        },
      ],
    });
    var source = new IntegrityPinAgeHealthSource(metrics, Options.Create(new StreamIntegrityOptions()));
    var aggregator = new WhizbangHealthAggregator(
      [source],
      new WhizbangHealthOptions { Default = HealthPolicy.Strict },
      NullStartupStageReporter.Instance);

    var aggregated = await aggregator.EvaluateAsync(HealthProbe.Readiness, CancellationToken.None);

    await Assert.That(aggregated.Status).IsEqualTo(HealthStatus.Degraded);
  }

  [Test]
  public async Task AddWhizbangWorkers_RegistersIntegrityPinAgeHealthSourceTurnkeyOnceAsync() {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    var sources = provider.GetServices<IWhizbangHealthSource>().OfType<IntegrityPinAgeHealthSource>().ToList();

    await Assert.That(sources.Count).IsEqualTo(1);
  }

  [Test]
  public async Task Constructor_NullArguments_ThrowAsync() {
    var metrics = _metrics();
    var options = Options.Create(new StreamIntegrityOptions());
    await Assert.That(() => new IntegrityPinAgeHealthSource(null!, options)).Throws<ArgumentNullException>();
    await Assert.That(() => new IntegrityPinAgeHealthSource(metrics, null!)).Throws<ArgumentNullException>();
  }
}
