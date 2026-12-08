// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// The registration both data drivers call: the provider they supply, the meter, the collector, and the
/// <c>Whizbang:TableStatistics</c> settings.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Observability/TableStatisticsServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Observability/TableStatisticsOptions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Observability/TableStatisticsOptionsValidator.cs</code-under-test>
/// <docs>operations/observability/metrics#table-statistics</docs>
[Category("Core")]
[Category("Observability")]
public class TableStatisticsRegistrationTests {
  [Test]
  public async Task MaxTrackedTables_BindsFromTheTableStatisticsSectionAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:TableStatistics:MaxTrackedTables"] = "42",
    }).Build();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(configuration);
    TableStatisticsOptions? seen = null;
    services.AddWhizbangTableStatistics((_, options) => {
      seen = options;
      return new EmptyProvider();
    });
    await using var provider = services.BuildServiceProvider();

    _ = provider.GetRequiredService<ITableStatisticsProvider>();

    await Assert.That(provider.GetRequiredService<IOptions<TableStatisticsOptions>>().Value.MaxTrackedTables).IsEqualTo(42)
      .Because("a documented key that binds to nothing is a setting that silently does nothing (#646)");
    await Assert.That(seen?.MaxTrackedTables).IsEqualTo(42)
      .Because("the cap is applied by the driver's provider, so the provider has to be built with the bound value");
  }

  [Test]
  public async Task WithoutConfiguration_TheCapIsFiveHundredAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangTableStatistics((_, _) => new EmptyProvider());
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IOptions<TableStatisticsOptions>>().Value.MaxTrackedTables)
      .IsEqualTo(500)
      .Because("the documented default bounds the series at a size every metrics backend handles");
  }

  [Test]
  public async Task RegisteringTwice_RunsOneCollectorAsync() {
    // Two registrations (a host that names both drivers, or a driver registered twice) must not run two
    // collectors: each would query the catalog every cycle and write the same caches.
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangTableStatistics((_, _) => new EmptyProvider());
    services.AddWhizbangTableStatistics((_, _) => new EmptyProvider());
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetServices<IHostedService>().OfType<Whizbang.Core.Startup.GatedHostedService>().Select(g => g.Service).OfType<TableStatisticsCollector>().Count()).IsEqualTo(1);
    await Assert.That(provider.GetServices<IConfigureOptions<TableStatisticsOptions>>().Count()).IsEqualTo(1);
    await Assert.That(provider.GetService<TableStatisticsMetrics>()).IsNotNull()
      .Because("the collector writes to the meter, so registering the collector registers the meter");
  }

  [Test]
  public async Task AProviderTheHostRegistered_IsKeptAsync() {
    var mine = new EmptyProvider();
    var services = new ServiceCollection();
    services.AddSingleton<ITableStatisticsProvider>(mine);
    services.AddWhizbangTableStatistics((_, _) => throw new InvalidOperationException("the host's provider wins"));
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<ITableStatisticsProvider>()).IsSameReferenceAs(mine);
  }

  // ==== #1590: bytes per event type, sampled ====

  [Test]
  public async Task TheEventTypeSample_BindsFromTheTableStatisticsSectionAsync() {
    var options = _bound(new Dictionary<string, string?> {
      ["Whizbang:TableStatistics:EventTypeSampleInterval"] = "00:05:00",
      ["Whizbang:TableStatistics:EventTypeSamplePercent"] = "2.5",
      ["Whizbang:TableStatistics:MaxEventTypes"] = "7",
      ["Whizbang:TableStatistics:EventTypeSampleMaxRows"] = "900",
    });

    await Assert.That(options.EventTypeSampleInterval).IsEqualTo(TimeSpan.FromMinutes(5));
    await Assert.That(options.EventTypeSamplePercent).IsEqualTo(2.5);
    await Assert.That(options.EventTypeSampleMaxRows).IsEqualTo(900);
    await Assert.That(options.MaxEventTypes).IsEqualTo(7)
      .Because("a documented key that binds to nothing is a setting that silently does nothing (#646)");
  }

  [Test]
  public async Task WithoutConfiguration_OnePercentEveryHour_FiftyTypes_FiveThousandRowsAsync() {
    var options = _bound([]);

    await Assert.That(options.EventTypeSampleInterval).IsEqualTo(TimeSpan.FromHours(1))
      .Because("#2912: a census every fifteen minutes in every database of a shared server was a steady load for a gauge");
    await Assert.That(options.EventTypeSampleMaxRows).IsEqualTo(5_000);
    await Assert.That(options.EventTypeSamplePercent).IsEqualTo(1d);
    await Assert.That(options.MaxEventTypes).IsEqualTo(50);
  }

  [Test]
  [Arguments("EventTypeSampleInterval", "-00:00:01")]
  [Arguments("EventTypeSamplePercent", "0")]
  [Arguments("EventTypeSamplePercent", "100.5")]
  [Arguments("MaxEventTypes", "0")]
  [Arguments("MaxTrackedTables", "0")]
  [Arguments("CollectionInterval", "00:00:00")]
  [Arguments("CollectionInterval", "-00:00:01")]
  [Arguments("PendingReclamationSampleInterval", "-00:00:01")]
  [Arguments("PendingReclamationCountCap", "0")]
  [Arguments("EventTypeSampleMaxRows", "0")]
  [Arguments("SampleJitter", "-0.1")]
  [Arguments("SampleJitter", "0.51")]
  [Arguments("SampleJitter", "NaN")]
  public async Task AValueNoReadingCouldHonor_IsRefusedNamingItsKeyAsync(string setting, string value) {
    var exception = Assert.Throws<OptionsValidationException>(() => _bound(new Dictionary<string, string?> {
      ["Whizbang:TableStatistics:" + setting] = value,
    }));

    await Assert.That(exception.Message).Contains("Whizbang:TableStatistics:" + setting)
      .Because("the operator has to be told which key to fix, at start rather than on the first sample");
  }

  [Test]
  [Arguments("MaxTrackedTables")]
  [Arguments("EventTypeSampleMaxRows")]
  [Arguments("MaxEventTypes")]
  [Arguments("PendingReclamationCountCap")]
  public async Task ACountBelowOne_IsRefusedWithTheSameRuleAndItsValueAsync(string setting) {
    var exception = Assert.Throws<OptionsValidationException>(() => _bound(new Dictionary<string, string?> {
      ["Whizbang:TableStatistics:" + setting] = "0",
    }));

    await Assert.That(exception.Message).Contains($"Whizbang:TableStatistics:{setting} must be at least 1; it is 0.")
      .Because("every count setting states the one rule and the value it was given");
  }

  [Test]
  public async Task AZeroInterval_IsAcceptedAsTheWayToTurnTheSampleOffAsync() {
    var options = _bound(new Dictionary<string, string?> {
      ["Whizbang:TableStatistics:EventTypeSampleInterval"] = "00:00:00",
      ["Whizbang:TableStatistics:EventTypeSamplePercent"] = "100",
    });

    await Assert.That(options.EventTypeSampleInterval).IsEqualTo(TimeSpan.Zero);
    await Assert.That(options.EventTypeSamplePercent).IsEqualTo(100d)
      .Because("a full sample is the largest share there is, and still a share");
  }

  [Test]
  public async Task RegisteringTwice_RunsOneSamplerAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangTableStatistics((_, _) => new EmptyProvider());
    services.AddWhizbangTableStatistics((_, _) => new EmptyProvider());
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetServices<IHostedService>().OfType<Whizbang.Core.Startup.GatedHostedService>().Select(g => g.Service).OfType<EventTypeBytesSampler>().Count()).IsEqualTo(1)
      .Because("two samplers would each try to claim the same window, and one is all a fleet needs");
    await Assert.That(provider.GetServices<IValidateOptions<TableStatisticsOptions>>().Count()).IsEqualTo(1);
  }

  // ==== #2289: how much cleanup has left to do ====

  [Test]
  public async Task ThePendingReclamationReading_BindsFromTheTableStatisticsSectionAsync() {
    var options = _bound(new Dictionary<string, string?> {
      ["Whizbang:TableStatistics:PendingReclamationSampleInterval"] = "00:01:00",
      ["Whizbang:TableStatistics:PendingReclamationCountCap"] = "250",
    });

    await Assert.That(options.PendingReclamationSampleInterval).IsEqualTo(TimeSpan.FromMinutes(1));
    await Assert.That(options.PendingReclamationCountCap).IsEqualTo(250)
      .Because("a documented key that binds to nothing is a setting that silently does nothing (#646)");
  }

  [Test]
  public async Task WithoutConfiguration_PendingReclamationIsReadEveryThirtyMinutes_CountingUpToTenThousandAsync() {
    var options = _bound([]);

    await Assert.That(options.PendingReclamationSampleInterval).IsEqualTo(TimeSpan.FromMinutes(30))
      .Because("#2912: a reading every five minutes in every database of a shared server was a steady load for a gauge");
    await Assert.That(options.PendingReclamationCountCap).IsEqualTo(10_000)
      .Because("the cap bounds what one task's count reads, so a reading costs the same however large the backlog is");
  }

  [Test]
  public async Task RegisteringTwice_RunsOnePendingReclamationSampler_OnTheMaintenanceMeterAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangTableStatistics((_, _) => new EmptyProvider());
    services.AddWhizbangTableStatistics((_, _) => new EmptyProvider());
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetServices<IHostedService>().OfType<Whizbang.Core.Startup.GatedHostedService>().Select(g => g.Service).OfType<PendingReclamationSampler>().Count()).IsEqualTo(1)
      .Because("one instance of the fleet reads each window, and one sampler per host is all that takes");
    await Assert.That(provider.GetService<MaintenanceMetrics>()).IsNotNull()
      .Because("the readings are on the maintenance meter, which a host that registers no maintenance worker still needs");
  }

  // ==== #1668: the collection interval is a setting ====

  [Test]
  public async Task TheCollectionInterval_BindsFromTheTableStatisticsSectionAsync() {
    var options = _bound(new Dictionary<string, string?> {
      ["Whizbang:TableStatistics:CollectionInterval"] = "00:02:00",
    });

    await Assert.That(options.CollectionInterval).IsEqualTo(TimeSpan.FromMinutes(2))
      .Because("a documented key that binds to nothing is a setting that silently does nothing (#646)");
  }

  /// <summary>#2349: sizes and bloat move over minutes, so the tables are read every five minutes, spread by a fifth.</summary>
  /// <docs>operations/observability/metrics#table-statistics-refresh</docs>
  [Test]
  public async Task WithoutConfiguration_TheTablesAreReadEveryFiveMinutes_SpreadByAFifthAsync() {
    var options = _bound([]);

    await Assert.That(options.CollectionInterval).IsEqualTo(TimeSpan.FromMinutes(5))
      .Because("a reading every 30 seconds on every instance was about 5% of statement time for figures that move over minutes");
    await Assert.That(options.CollectionJitter).IsEqualTo(0.2);
  }

  [Test]
  public async Task TheCollectionJitter_BindsFromTheTableStatisticsSectionAsync() {
    var options = _bound(new Dictionary<string, string?> { ["Whizbang:TableStatistics:CollectionJitter"] = "0.5" });

    await Assert.That(options.CollectionJitter).IsEqualTo(0.5);
  }

  [Test]
  public async Task TheSampleJitter_BindsFromTheTableStatisticsSection_AndIsAQuarterByDefaultAsync() {
    var options = _bound(new Dictionary<string, string?> { ["Whizbang:TableStatistics:SampleJitter"] = "0.5" });

    await Assert.That(options.SampleJitter).IsEqualTo(0.5);
    await Assert.That(_bound([]).SampleJitter).IsEqualTo(0.25);
  }

  private static TableStatisticsOptions _bound(Dictionary<string, string?> settings) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    services.AddWhizbangTableStatistics((_, _) => new EmptyProvider());
    using var provider = services.BuildServiceProvider();
    return provider.GetRequiredService<IOptions<TableStatisticsOptions>>().Value;
  }

  private sealed class EmptyProvider : ITableStatisticsProvider {
    public Task<IReadOnlyDictionary<string, long>> GetEstimatedTableSizesAsync(CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());

    public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
  }
}
