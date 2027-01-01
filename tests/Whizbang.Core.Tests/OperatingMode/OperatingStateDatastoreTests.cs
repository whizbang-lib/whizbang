// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2988: what a lost datastore does to the operating state. It is this instance's own restriction: composed with every
/// other source, never persisted, entered and left by the instance alone.
/// </summary>
/// <code-under-test>src/Whizbang.Core/OperatingMode/OperatingStateEngine.cs</code-under-test>
/// <docs>operations/operating-mode/disconnected</docs>
[Category("OperatingMode")]
public class OperatingStateDatastoreTests {
  private static readonly DateTimeOffset _lostAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
  private static readonly DatastoreCondition _lost = new(false, false, DatastoreFailureReasons.CONNECTION_REFUSED, _lostAt);
  private static readonly DatastoreCondition _disconnected = _lost with { Disconnected = true };

  [Test]
  public async Task ALostDatastore_HoldsConsumingInEveryMode_AndNoConfigurationLoosensItAsync() {
    var options = new OperatingModeOptions();
    options.Modes[OperatingModes.DISCONNECTED] = new OperatingModeDefinition();
    options.Modes[OperatingModes.DISCONNECTED].Capabilities[OperatingCapabilities.MESSAGING_CONSUME] = CapabilityOutcome.Allow;
    using var engine = Engines.Build(new TestOptionsMonitor(options));

    var lost = await engine.ApplyDatastoreAsync(_lost, CancellationToken.None);
    var disconnected = await engine.ApplyDatastoreAsync(_disconnected, CancellationToken.None);

    await Assert.That(lost.Mode).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(lost.DatastoreReachable).IsFalse();
    await Assert.That(lost.Outcome(OperatingCapabilities.MESSAGING_CONSUME)).IsEqualTo(CapabilityOutcome.Hold);
    await Assert.That(lost.Can(OperatingCapabilities.MESSAGING_RELAY)).IsTrue();
    await Assert.That(lost.Can(OperatingCapabilities.COMMANDS_ACCEPT)).IsTrue();
    await Assert.That(disconnected.Outcome(OperatingCapabilities.MESSAGING_CONSUME)).IsEqualTo(CapabilityOutcome.Hold);
  }

  [Test]
  public async Task Disconnected_NamesItselfItsSourceAndItsReason_AndRefusesCommandsAsync() {
    using var engine = Engines.Build();

    var state = await engine.ApplyDatastoreAsync(_disconnected, CancellationToken.None);

    await Assert.That(state.Mode).IsEqualTo(OperatingModes.DISCONNECTED);
    await Assert.That(state.ImposedBy).IsEqualTo(OperatingStateSource.Datastore);
    await Assert.That(state.Reason).IsEqualTo("WHIZ714: Datastore unreachable: the instance is disconnected (connection_refused)");
    await Assert.That(state.Impositions.Single(i => i.Source == OperatingStateSource.Datastore).Since).IsEqualTo(_lostAt);
    await Assert.That(state.Outcome(OperatingCapabilities.COMMANDS_ACCEPT)).IsEqualTo(CapabilityOutcome.Deny);
    await Assert.That(state.Outcome(OperatingCapabilities.MESSAGING_RELAY)).IsEqualTo(CapabilityOutcome.Hold);
    await Assert.That(state.Outcome(OperatingCapabilities.SCHEDULES)).IsEqualTo(CapabilityOutcome.Hold);
    await Assert.That(state.Outcome(OperatingCapabilities.EXTERNAL)).IsEqualTo(CapabilityOutcome.Allow)
      .Because("a hold or a suppression would have to be recorded in the datastore that cannot be reached");
  }

  [Test]
  public async Task Nothing_IsPersistedOrAnnouncedToOtherInstancesAsync() {
    var store = new FakeOperatingStateStore();
    using var engine = Engines.Build(store: store);
    _ = await engine.EnsureResolvedAsync();

    _ = await engine.ApplyDatastoreAsync(_disconnected, CancellationToken.None);
    _ = await engine.ApplyDatastoreAsync(DatastoreCondition.Connected, CancellationToken.None);

    await Assert.That(store.Row).IsNull();
    await Assert.That(store.History).IsEmpty();
  }

  [Test]
  public async Task AnOperatorsMode_AndALostDatastore_Compose_AndEachIsLiftedOnItsOwnAsync() {
    using var engine = Engines.Build();
    var request = await engine.RequestAsync(OperatingModes.READ_ONLY, "maintenance", "operator-1");

    _ = await engine.ApplyDatastoreAsync(_disconnected, CancellationToken.None);
    await Assert.That(engine.Mode).IsEqualTo(OperatingModes.DISCONNECTED);
    await Assert.That(engine.Outcome(OperatingCapabilities.PROVISIONING)).IsEqualTo(CapabilityOutcome.Deny)
      .Because("the stricter outcome of the two holds, capability by capability");
    _ = await engine.ApplyDatastoreAsync(DatastoreCondition.Connected, CancellationToken.None);
    await Assert.That(engine.Mode).IsEqualTo(OperatingModes.READ_ONLY).Because("the datastore's return lifts only its own restriction");

    _ = await engine.ApplyDatastoreAsync(_disconnected, CancellationToken.None);
    _ = await engine.ReleaseAsync(request.RequestId, "done", "operator-1");
    await Assert.That(engine.Mode).IsEqualTo(OperatingModes.DISCONNECTED).Because("no release lifts what the datastore imposes");
  }

  [Test]
  [Arguments(OperatingModes.DISCONNECTED)]
  [Arguments("disconnected")]
  public async Task NobodyCanSelectDisconnectedAsync(string mode) {
    using var engine = Engines.Build();

    await Assert.That(async () => await engine.RequestAsync(mode, "r", "a")).Throws<ArgumentException>()
      .WithMessageContaining("cannot reach its datastore");
    await Assert.That(() => Engines.Build(TestOptionsMonitor.Of(mode))).Throws<InvalidOperationException>();
    var modes = new Dictionary<string, OperatingModeDefinition>(StringComparer.OrdinalIgnoreCase) { ["Mine"] = new() { BasedOn = mode } };
    await Assert.That(new OperatingModeMatrix([], modes).RefusalOf("Mine")).Contains("is based on 'Disconnected'");
    await Assert.That(OperatingModeMatrix.Default.GetSelectableModes()).DoesNotContain(OperatingModes.DISCONNECTED);
    await Assert.That(OperatingModes.RankOf(mode)).IsGreaterThan(OperatingModes.RankOf(OperatingModes.ISOLATED));
  }

  [Test]
  public async Task AParticipant_IsToldOfTheReturn_AndCannotVetoItAsync() {
    var log = new List<string>();
    OperatingStateEngine engine = null!;
    var participant = new LoggingParticipant("app", log, () => engine, OperatingModeVote.Veto("not yet"));
    engine = Engines.Build(participants: [participant]);
    _ = await engine.ApplyDatastoreAsync(_disconnected, CancellationToken.None);

    _ = await engine.ApplyDatastoreAsync(DatastoreCondition.Connected, CancellationToken.None);

    await Assert.That(engine.Mode).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(participant.Transitioned).Count().IsEqualTo(2);
    await Assert.That(participant.Transitioned[1].IsLoosening).IsTrue();
    await Assert.That(log).Contains("app.transitioning(visible=Disconnected)");
    engine.Dispose();
  }

  [Test]
  public async Task TheFleetHearsOfADisconnection_AndNotOfAShortLossAsync() {
    var sink = new CollectingSink();
    using var engine = Engines.Build(time: new FakeTimeProvider(), sink: sink);

    _ = await engine.ApplyDatastoreAsync(_lost, CancellationToken.None);
    _ = await engine.ApplyDatastoreAsync(DatastoreCondition.Connected, CancellationToken.None);
    await Assert.That(sink.Of<OperatingModeChanged>()).IsEmpty();
    _ = await engine.ApplyDatastoreAsync(_disconnected, CancellationToken.None);
    _ = await engine.ApplyDatastoreAsync(DatastoreCondition.Connected, CancellationToken.None);

    var changes = sink.Of<OperatingModeChanged>();
    await Assert.That(changes.Select(c => c.From + " to " + c.To)).IsEquivalentTo(["Normal to Disconnected", "Disconnected to Normal"]);
    await Assert.That(changes.All(c => c.Source == OperatingStateSource.Datastore)).IsTrue();
    await Assert.That(changes[0].Reason).Contains("connection_refused");
    await Assert.That(changes[1].Reason).IsEqualTo("the datastore answers again");
  }

  /// <summary>A sink that records the event in the lost datastore takes its whole timeout to fail; the recovery does not wait for it.</summary>
  [Test]
  public async Task ASinkStuckOnTheLostDatastore_DoesNotHoldTheRecoveryAsync() {
    var sink = new StuckSink();
    using var engine = Engines.Build(sink: sink);

    _ = await engine.ApplyDatastoreAsync(_disconnected, CancellationToken.None);
    sink.Stuck = false;
    var back = await engine.ApplyDatastoreAsync(DatastoreCondition.Connected, CancellationToken.None);

    await Assert.That(back.Mode).IsEqualTo(OperatingModes.NORMAL);
    sink.Release.SetResult();
  }

  [Test]
  public async Task Health_IsDegradedWhileLost_AndOutOfTrafficButAliveWhileDisconnectedAsync() {
    using var engine = Engines.Build();
    var source = new OperatingModeHealthSource(engine);

    _ = await engine.ApplyDatastoreAsync(_lost, CancellationToken.None);
    var lost = await source.ReportAsync(CancellationToken.None);
    _ = await engine.ApplyDatastoreAsync(_disconnected, CancellationToken.None);
    var disconnected = await source.ReportAsync(CancellationToken.None);
    _ = await engine.ApplyDatastoreAsync(DatastoreCondition.Connected, CancellationToken.None);
    var back = await source.ReportAsync(CancellationToken.None);

    await Assert.That(lost.State).IsEqualTo(ComponentState.Degraded);
    await Assert.That(lost.Detail).Contains("no message is pulled");
    await Assert.That(disconnected.State).IsEqualTo(ComponentState.Faulted);
    await Assert.That(disconnected.Detail).Contains("connection_refused");
    await Assert.That(HealthPolicy.Lenient.Map(disconnected.State, HealthProbe.Readiness)).IsEqualTo(HealthStatus.Unhealthy);
    await Assert.That(HealthPolicy.Lenient.Map(disconnected.State, HealthProbe.Liveness)).IsEqualTo(HealthStatus.Healthy)
      .Because("the host must not be restarted over a datastore it cannot reach");
    await Assert.That(back.State).IsEqualTo(ComponentState.Operational);
  }

  private sealed class StuckSink : IOperatingModeEventSink {
    public bool Stuck { get; set; } = true;
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask OnEventAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) =>
      Stuck ? new ValueTask(Release.Task) : ValueTask.CompletedTask;
  }
}
