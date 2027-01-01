// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Dispatch.Policy;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The effect was refused: its capability's outcome is <see cref="CapabilityOutcome.Deny"/> (or anything but Allow,
/// for a framework seam that has no other way to answer) in the current operating state (#2712).
/// </summary>
/// <docs>operations/operating-mode/framework-behavior#commands</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Dispatcher/OperatingModeCommandAcceptanceComponentTests.cs:ReadOnly_RefusesNewCommands_ReadsServe_HeldWorkIsKeptAsync</tests>
public sealed class CapabilityDeniedException : InvalidOperationException {
  /// <summary>Creates the exception.</summary>
  public CapabilityDeniedException() : base("The operating state refused this effect.") { }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">The message.</param>
  public CapabilityDeniedException(string message) : base(message) { }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">The message.</param>
  /// <param name="innerException">The cause.</param>
  public CapabilityDeniedException(string message, Exception innerException) : base(message, innerException) { }

  /// <summary>Creates the exception for <paramref name="capability"/>.</summary>
  /// <param name="capability">The capability that was refused.</param>
  /// <param name="message">The message.</param>
  public CapabilityDeniedException(string capability, string message) : base(message) {
    Capability = capability;
  }

  /// <summary>The capability that was refused.</summary>
  public string? Capability { get; }
}

/// <summary>
/// Refuses a new command while the operating state does not allow <see cref="OperatingCapabilities.COMMANDS_ACCEPT"/>
/// (ReadOnly, #2712), as a dispatch policy hook, so every dispatch path is covered by the one registration. A cascade
/// (a command a receptor returns while handling a message already received) and a system command are not new
/// commands and go ahead, so held work is processed and the control plane keeps working.
/// </summary>
/// <param name="state">The operating state.</param>
/// <docs>operations/operating-mode/framework-behavior#commands</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeCommandAcceptanceTests.cs</tests>
public sealed class OperatingModeCommandAcceptanceHook(IOperatingState state) : IDispatchPolicyHook {
  private readonly IOperatingState _state = state ?? throw new ArgumentNullException(nameof(state));

  /// <summary>Last, so its refusal is what the caller sees.</summary>
  public int Order => int.MaxValue;

  /// <inheritdoc />
  public DispatchDecision Decide(DispatchPolicy policy, in DispatchSituation situation, in DispatchDecision proposed) {
    ArgumentNullException.ThrowIfNull(policy);
    var isNewCommand = (situation.Traits & MessageTraits.Command) != 0
      && (situation.Traits & MessageTraits.SystemCommand) == 0
      && !ReferenceEquals(policy, DispatchPolicies.Cascade);
    if (!isNewCommand || proposed.IsRejected || _state.Can(OperatingCapabilities.COMMANDS_ACCEPT)) {
      return proposed;
    }
    (_state as OperatingStateEngine)?.RecordDenied(OperatingCapabilities.COMMANDS_ACCEPT);
    return DispatchDecision.Rejected(DispatchRejection.CommandsNotAccepted, proposed.Reason);
  }
}
