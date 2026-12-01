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

  [Test]
  // Every engine tags the Whizbang span that becomes current, in the order engines were built, so the newest engine's
  // tag is the one a span keeps. Run alone, this test's engine is the newest while it runs.
  [NotInParallel]
  public async Task EffectiveMode_IsOnTheResourceAndEveryLogScope_AndUpdatesOnTransitionAsync() {
    using var source = new System.Diagnostics.ActivitySource("Whizbang.OperatingModeTest");
    using var recorder = new System.Diagnostics.ActivityListener {
      ShouldListenTo = s => s.Name is "Whizbang.OperatingModeTest" or "Other.OperatingModeTest",
      Sample = static (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
        System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
    };
    System.Diagnostics.ActivitySource.AddActivityListener(recorder);
    var options = TestOptionsMonitor.Of(OperatingModes.ISOLATED, "env-a");
    using var engine = Engines.Build(options);

    using (var span = source.StartActivity("isolated-work")) {
      await Assert.That(span!.GetTagItem(OperatingModeTelemetry.MODE_ATTRIBUTE)).IsEqualTo("Isolated");
    }
    using var other = new System.Diagnostics.ActivitySource("Other.OperatingModeTest");
    using (var span = other.StartActivity("not-whizbang")) {
      await Assert.That(span!.GetTagItem(OperatingModeTelemetry.MODE_ATTRIBUTE)).IsNull().Because("only Whizbang's spans are tagged");
    }
    await Assert.That(OperatingModeTelemetry.ResourceAttributes(engine)).IsEquivalentTo(new[] {
      new KeyValuePair<string, object>("whizbang.operating_mode", "Isolated"),
      new KeyValuePair<string, object>("whizbang.environment_id", "env-a"),
    });
    await Assert.That(OperatingModeTelemetry.LogScope(engine)[0]).IsEqualTo(new KeyValuePair<string, object?>("OperatingMode", "Isolated"));

    options.Set(new OperatingModeOptions());

    // Watching Activity.Current registers no activity listener: a source nobody records stays without listeners.
    using var unrecorded = new System.Diagnostics.ActivitySource("Whizbang.OperatingModeUnrecorded");
    await Assert.That(unrecorded.HasListeners()).IsFalse();
    using (var span = source.StartActivity("normal-work")) {
      await Assert.That(span!.GetTagItem(OperatingModeTelemetry.MODE_ATTRIBUTE)).IsEqualTo("Normal");
    }
    await Assert.That(OperatingModeTelemetry.ResourceAttributes(engine)).Count().IsEqualTo(1);
    await Assert.That(OperatingModeTelemetry.LogScope(engine)[1].Key).IsEqualTo("OperatingModeReason");
    await Assert.That(() => OperatingModeTelemetry.ResourceAttributes(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => OperatingModeTelemetry.LogScope(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task HeldAndDenied_AreCountedPerCapabilityAsync() {
    await using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var meterFactory = services.GetRequiredService<IMeterFactory>();
    using var held = new MetricCollector<int>(meterFactory, OperatingStateEngine.METER_NAME, "whizbang.operating_mode.held");
    using var denied = new MetricCollector<long>(meterFactory, OperatingStateEngine.METER_NAME, "whizbang.operating_mode.denied");
    using var engine = new OperatingStateEngine(TestOptionsMonitor.Of(OperatingModes.READ_ONLY), [], null, null, [], null, null, null, null, null, meterFactory);
    var hook = new OperatingModeCommandAcceptanceHook(engine);
    var situation = new Whizbang.Core.Dispatch.Policy.DispatchSituation(typeof(object), Whizbang.Core.Dispatch.Policy.MessageTraits.Command,
      Whizbang.Core.Dispatch.Policy.LocalHandlers.Generated, null, null, false, true);
    var proposed = new Whizbang.Core.Dispatch.Policy.DispatchDecision(Whizbang.Core.Dispatch.Policy.LocalRun.Now, false, false, null,
      Whizbang.Core.Dispatch.Policy.DispatchRejection.None, Whizbang.Core.Dispatch.Policy.DispatchReason.Default);

    _ = hook.Decide(Whizbang.Core.Dispatch.Policy.DispatchPolicies.Send, in situation, in proposed);
    held.RecordObservableInstruments();

    await Assert.That(denied.GetMeasurementSnapshot().Single().Tags["capability"]).IsEqualTo(OperatingCapabilities.COMMANDS_ACCEPT);
    var schedules = held.GetMeasurementSnapshot().Single(m => (string?)m.Tags["capability"] == OperatingCapabilities.SCHEDULES);
    var commands = held.GetMeasurementSnapshot().Single(m => (string?)m.Tags["capability"] == OperatingCapabilities.COMMANDS_ACCEPT);
    await Assert.That(schedules.Value).IsEqualTo(1);
    await Assert.That(commands.Value).IsEqualTo(0).Because("commands are denied in ReadOnly, not held");
  }

  [Test]
  public async Task Report_StatesModeReasonSinceSourcesAndCapabilitiesAsync() {
    var bindings = new FakeBindingStore();
    var engine = Engines.Build(TestOptionsMonitor.Of(OperatingModes.READ_ONLY), fence: Engines.Fence(bindings, null));
    var state = await engine.EnsureResolvedAsync();

    var report = OperatingStateReport.Of(state);

    await Assert.That(report.Mode).IsEqualTo("ReadOnly");
    await Assert.That(report.Reason).Contains("configured");
    await Assert.That(report.Since).IsEqualTo(state.Since);
    await Assert.That(report.Resolved).IsTrue();
    await Assert.That(report.Sources.Single()).IsEqualTo(
      new OperatingStateSourceReport("Configuration", "ReadOnly", state.Reason, "configuration", state.Impositions[0].Since));
    await Assert.That(report.Capabilities[OperatingCapabilities.COMMANDS_ACCEPT]).IsEqualTo("Deny");
    await Assert.That(report.Fence).IsEqualTo("Bound");
    await Assert.That(OperatingStateReport.Of(Engines.Build().Current).Fence).IsNull();
    await Assert.That(() => OperatingStateReport.Of(null!)).Throws<ArgumentNullException>();
  }
}
