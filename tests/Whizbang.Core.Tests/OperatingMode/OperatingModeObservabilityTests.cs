// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>#2712: the operating state on health, metrics and the startup lines.</summary>
[Category("OperatingMode")]
public class OperatingModeObservabilityTests {
  [Test]
  public async Task Isolated_ReportsPausedByDesign_WithTheModeAndReasonAsync() {
    var options = TestOptionsMonitor.Of(OperatingModes.ISOLATED);
    var source = new OperatingModeHealthSource(Engines.Build(options));

    var isolated = await source.ReportAsync(CancellationToken.None);
    options.Set(new OperatingModeOptions());
    var normal = await source.ReportAsync(CancellationToken.None);

    await Assert.That(source.Component).IsEqualTo("operating-mode");
    await Assert.That(isolated.State).IsEqualTo(ComponentState.PausedByDesign);
    await Assert.That(isolated.Detail).Contains("Isolated").And.Contains("Configuration").And.Contains("configured");
    await Assert.That(normal.State).IsEqualTo(ComponentState.Operational);
    await Assert.That(() => new OperatingModeHealthSource(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Transition_IncrementsTheTransitionsCounter_WithFromToAndSourceAsync() {
    await using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var meterFactory = services.GetRequiredService<IMeterFactory>();
    using var transitions = new MetricCollector<long>(meterFactory, OperatingStateEngine.METER_NAME, "whizbang.operating_mode.transitions");
    using var restricted = new MetricCollector<int>(meterFactory, OperatingStateEngine.METER_NAME, "whizbang.operating_mode.restricted");
    var engine = new OperatingStateEngine(TestOptionsMonitor.Of(), [], null, null, [], null, null, null, null, null, meterFactory);
    var seen = new List<OperatingStateTransition>();
    engine.Transitioned += seen.Add;
    engine.Transitioned += _ => throw new InvalidOperationException("handler");

    _ = await engine.RequestAsync(OperatingModes.ISOLATED, "drill", "operator-1");

    var measured = transitions.GetMeasurementSnapshot().Single();
    await Assert.That(measured.Value).IsEqualTo(1);
    await Assert.That(measured.Tags["from"]).IsEqualTo("Normal");
    await Assert.That(measured.Tags["to"]).IsEqualTo("Isolated");
    await Assert.That(measured.Tags["source"]).IsEqualTo("Runtime");
    restricted.RecordObservableInstruments();
    await Assert.That(restricted.LastMeasurement!.Value).IsEqualTo(1);
    await Assert.That(seen.Single().To.Mode).IsEqualTo("Isolated");
  }

  [Test]
  public async Task Preflight_LogsOneLinePerSource_ThenTheEffectiveStateAsync() {
    var bindings = new FakeBindingStore();
    var store = new FakeOperatingStateStore { Row = Engines.Row(OperatingModes.READ_ONLY, 1, null) };
    var logger = new FakeLogger<OperatingStateEngine>();
    var engine = Engines.Build(TestOptionsMonitor.Of(environmentId: "env-a"), store, Engines.Fence(bindings, null), logger: logger);

    _ = await engine.EnsureResolvedAsync();

    var lines = logger.Collector.GetSnapshot().Select(r => r.Message).ToList();
    var configuration = lines.FindIndex(l => l == "Operating mode from configuration: Normal");
    var fence = lines.FindIndex(l => l.StartsWith("Operating mode from environment fence: nothing (Bound)", StringComparison.Ordinal));
    var runtime = lines.FindIndex(l => l == "Operating mode from runtime request: ReadOnly");
    var effective = lines.FindIndex(l => l.StartsWith("Operating state resolved: mode ReadOnly", StringComparison.Ordinal));
    await Assert.That(configuration).IsGreaterThanOrEqualTo(0);
    await Assert.That(fence).IsGreaterThan(configuration);
    await Assert.That(runtime).IsGreaterThan(fence);
    await Assert.That(effective).IsGreaterThan(runtime);
  }
}
