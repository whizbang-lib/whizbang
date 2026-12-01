// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using static Whizbang.Core.OperatingMode.OperatingModes;

// Expected values are written inline, next to the assertion they belong to.
#pragma warning disable CA1861

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2712: the public contracts around the engine. An <see cref="IOperatingState"/> an application or a test writes
/// supplies only its snapshot and gets every reader member from the interface; a snapshot with no source is Normal;
/// sources imposing the same mode are reported in a fixed order; the change signal carries the row's sequence.
/// </summary>
[Category("OperatingMode")]
public class OperatingStateContractTests {
  private static OperatingStateImposition _imposition(OperatingStateSource source, string mode = ISOLATED) =>
    new(source, mode, source + " says " + mode, source.ToString(), DateTimeOffset.UnixEpoch);

  private static OperatingStateSnapshot _snapshot(params OperatingStateImposition[] impositions) =>
    new(OperatingModeMatrix.Default, impositions, isResolved: true, needsResolution: false, fence: null, brokerProtected: false,
      sequence: 0, since: DateTimeOffset.UnixEpoch.AddMinutes(5));

  [Test]
  public async Task AStateThatSuppliesOnlyItsSnapshot_ReadsEverythingFromItAsync() {
    var snapshot = Engines.Build(TestOptionsMonitor.Of(ISOLATED)).Current;
    IOperatingState state = new SnapshotOnlyState(snapshot);

    await Assert.That(state.Mode).IsEqualTo(ISOLATED);
    await Assert.That(state.Reason).IsEqualTo(snapshot.Reason);
    await Assert.That(state.Since).IsEqualTo(snapshot.Since);
    await Assert.That(state.Sources).IsSameReferenceAs(snapshot.Impositions);
    // Isolated suppresses external effects and still accepts commands.
    await Assert.That(state.Can(OperatingCapabilities.EXTERNAL)).IsFalse();
    await Assert.That(state.Can(OperatingCapabilities.COMMANDS_ACCEPT)).IsTrue();
    await Assert.That(state.Outcome(OperatingCapabilities.EXTERNAL)).IsEqualTo(CapabilityOutcome.Suppress);
    await Assert.That(state.Allows(OperatingCapabilities.EXTERNAL, "mail.example")).IsFalse();
    await Assert.That(state.Allows(OperatingCapabilities.COMMANDS_ACCEPT, "orders")).IsTrue();
  }

  [Test]
  public async Task ASnapshotWithNoSource_IsNormal_ImposedByConfigurationAsync() {
    var snapshot = _snapshot();

    await Assert.That(snapshot.Mode).IsEqualTo(NORMAL);
    await Assert.That(snapshot.Reason).IsEqualTo("nothing is configured");
    await Assert.That(snapshot.ImposedBy).IsEqualTo(OperatingStateSource.Configuration);
  }

  [Test]
  // Sources imposing the same mode: the fence, then configuration, then the fleet, then a runtime request.
  [Arguments(new[] { OperatingStateSource.Runtime, OperatingStateSource.Fleet }, OperatingStateSource.Fleet)]
  [Arguments(new[] { OperatingStateSource.Fleet, OperatingStateSource.Runtime }, OperatingStateSource.Fleet)]
  [Arguments(new[] { OperatingStateSource.Runtime, OperatingStateSource.Fleet, OperatingStateSource.Configuration }, OperatingStateSource.Configuration)]
  [Arguments(new[] { OperatingStateSource.Fleet, OperatingStateSource.Configuration, OperatingStateSource.Fence, OperatingStateSource.Runtime }, OperatingStateSource.Fence)]
  public async Task SourcesImposingTheSameMode_AreReportedFenceConfigurationFleetRuntimeAsync(
      OperatingStateSource[] sources, OperatingStateSource imposedBy) {
    var snapshot = _snapshot([.. sources.Select(s => _imposition(s))]);

    await Assert.That(snapshot.Mode).IsEqualTo(ISOLATED);
    await Assert.That(snapshot.ImposedBy).IsEqualTo(imposedBy);
    await Assert.That(snapshot.Reason).IsEqualTo(imposedBy + " says " + ISOLATED);
  }

  [Test]
  public async Task ASourceThisVersionDoesNotKnow_RanksWithARuntimeRequest_BelowTheFleetAsync() {
    // A source added by a later version (a mixed fleet during a rolling deploy) never outranks a known higher one.
    var unknown = (OperatingStateSource)99;

    await Assert.That(_snapshot(_imposition(unknown), _imposition(OperatingStateSource.Fleet)).ImposedBy).IsEqualTo(OperatingStateSource.Fleet);
    await Assert.That(_snapshot(_imposition(unknown), _imposition(OperatingStateSource.Configuration)).ImposedBy)
      .IsEqualTo(OperatingStateSource.Configuration);
  }

  [Test]
  public async Task AMoreRestrictiveMode_WinsWhicheverSourceImposesItAsync() {
    var snapshot = _snapshot(_imposition(OperatingStateSource.Configuration, READ_ONLY), _imposition(OperatingStateSource.Fleet));

    await Assert.That(snapshot.Mode).IsEqualTo(ISOLATED);
    await Assert.That(snapshot.ImposedBy).IsEqualTo(OperatingStateSource.Fleet);
  }

  [Test]
  public async Task ChangedSignal_CarriesTheSequenceAsItsPayloadAsync() {
    var signal = new OperatingStateChangedSignal("42");

    await Assert.That(signal.Payload).IsEqualTo("42");
    await Assert.That(OperatingStateChangedSignal.FromPayload(signal.Payload)).IsEqualTo(signal);
  }
}
