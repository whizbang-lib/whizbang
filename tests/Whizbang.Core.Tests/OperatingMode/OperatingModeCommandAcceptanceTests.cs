// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch.Policy;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2712: the command-acceptance hook. In ReadOnly a new command is refused; a cascade (a command a receptor returns
/// while handling a message already received), a system command and an event go ahead.
/// </summary>
[Category("OperatingMode")]
public class OperatingModeCommandAcceptanceTests {
  private static readonly DispatchDecision _sendOut =
    new(LocalRun.None, WriteOutbox: true, WriteEventStoreOnly: false, DeferUntil: null, DispatchRejection.None, DispatchReason.Default);

  private static DispatchSituation _situation(MessageTraits traits) =>
    new(typeof(OperatingModeCommandAcceptanceTests), traits, LocalHandlers.Generated, Route: null, ScheduledFor: null,
      IsScheduledInFuture: false, OutboxAvailable: true);

  [Test]
  [Arguments(OperatingModes.READ_ONLY, MessageTraits.Command, true)]
  [Arguments(OperatingModes.STANDBY, MessageTraits.Command, true)]
  [Arguments(OperatingModes.NORMAL, MessageTraits.Command, false)]
  [Arguments(OperatingModes.ISOLATED, MessageTraits.Command, false)]
  [Arguments(OperatingModes.READ_ONLY, MessageTraits.Event, false)]
  [Arguments(OperatingModes.READ_ONLY, MessageTraits.Command | MessageTraits.SystemCommand, false)]
  public async Task ANewCommand_IsRefusedOnlyWhenCommandsAreNotAcceptedAsync(string mode, MessageTraits traits, bool refused) {
    // Standby cannot be selected yet; a custom mode that holds commands stands in for it.
    var engine = mode == OperatingModes.STANDBY ? _standbyEngine() : Engines.Build(TestOptionsMonitor.Of(mode));
    var hook = new OperatingModeCommandAcceptanceHook(engine);
    var situation = _situation(traits);

    var decision = hook.Decide(DispatchPolicies.Send, in situation, in _sendOut);

    await Assert.That(decision.Reject == DispatchRejection.CommandsNotAccepted).IsEqualTo(refused);
    await Assert.That(hook.Order).IsEqualTo(int.MaxValue);
  }

  [Test]
  public async Task AnApplicationsOwnOperatingState_IsObeyedTooAsync() {
    // The hook reads the capability through IOperatingState, so a state that is not Whizbang's engine (one an
    // application or a test supplies) refuses the same commands; only the engine counts the refusal on its meter.
    var readOnly = Engines.Build(TestOptionsMonitor.Of(OperatingModes.READ_ONLY)).Current;
    var hook = new OperatingModeCommandAcceptanceHook(new SnapshotOnlyState(readOnly));
    var situation = _situation(MessageTraits.Command);

    var decision = hook.Decide(DispatchPolicies.Send, in situation, in _sendOut);

    await Assert.That(decision.Reject).IsEqualTo(DispatchRejection.CommandsNotAccepted);
  }

  [Test]
  public async Task ACascade_IsNotANewCommand_HeldWorkIsProcessedAsync() {
    var hook = new OperatingModeCommandAcceptanceHook(Engines.Build(TestOptionsMonitor.Of(OperatingModes.READ_ONLY)));
    var situation = _situation(MessageTraits.Command);

    var decision = hook.Decide(DispatchPolicies.Cascade, in situation, in _sendOut);

    await Assert.That(decision).IsEqualTo(_sendOut);
  }

  [Test]
  public async Task AnAlreadyRejectedDecision_IsLeftAsItIsAsync() {
    var hook = new OperatingModeCommandAcceptanceHook(Engines.Build(TestOptionsMonitor.Of(OperatingModes.READ_ONLY)));
    var rejected = DispatchDecision.Rejected(DispatchRejection.NoHandler, DispatchReason.Default);
    var situation = _situation(MessageTraits.Command);

    await Assert.That(hook.Decide(DispatchPolicies.Send, in situation, in rejected)).IsEqualTo(rejected);
    await Assert.That(() => hook.Decide(null!, in situation, in rejected)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeCommandAcceptanceHook(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task CapabilityDeniedException_HasTheStandardConstructorsAsync() {
    await Assert.That(new CapabilityDeniedException().Message).Contains("refused");
    await Assert.That(new CapabilityDeniedException("m").Capability).IsNull();
    await Assert.That(new CapabilityDeniedException("m", new InvalidOperationException()).InnerException).IsNotNull();
    await Assert.That(new CapabilityDeniedException(OperatingCapabilities.COMMANDS_ACCEPT, "m").Capability)
      .IsEqualTo(OperatingCapabilities.COMMANDS_ACCEPT);
  }

  private static OperatingStateEngine _standbyEngine() {
    var options = TestOptionsMonitor.Of();
    options.CurrentValue.Modes["Warm"] = new OperatingModeDefinition { BasedOn = OperatingModes.READ_ONLY };
    options.CurrentValue.Modes["Warm"].Capabilities[OperatingCapabilities.COMMANDS_ACCEPT] = CapabilityOutcome.Hold;
    options.CurrentValue.Mode = "Warm";
    return Engines.Build(options);
  }
}
