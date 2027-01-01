// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Signals;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The persisted runtime operating state changed (#2712); the payload is the row's new sequence. Durable, so an
/// instance that missed the notification hears it from the signal log, and each instance re-reads the row and applies
/// it only when its sequence is newer than the one it holds.
/// </summary>
/// <param name="Sequence">The persisted row's sequence, as text.</param>
/// <docs>operations/operating-mode/changing-the-mode</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStateEngineTests.cs:ASignalFromAnotherInstance_AppliesTheNewerRowAsync</tests>
[WireName("operating-state-changed")]
public readonly record struct OperatingStateChangedSignal(string Sequence) : IPayloadSignal<OperatingStateChangedSignal> {
  /// <summary>A decision: recorded and replayed.</summary>
  public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.Durable;

  /// <summary>Every instance hears it.</summary>
  public static SignalTargeting Targeting => SignalTargeting.Broadcast;

  /// <inheritdoc />
  public string Payload => Sequence;

  /// <inheritdoc />
  public static OperatingStateChangedSignal FromPayload(string payload) => new(payload);
}
