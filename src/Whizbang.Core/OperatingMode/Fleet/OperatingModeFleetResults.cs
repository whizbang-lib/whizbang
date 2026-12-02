// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode.Fleet;

/// <summary>What became of a fleet request a service received (#2713).</summary>
/// <docs>operations/operating-mode/system-commands-and-events#ordering</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs</tests>
public enum OperatingModeFleetDisposition {
  /// <summary>It was applied (the effective mode may still be held by configuration or the fence).</summary>
  Applied = 0,

  /// <summary>The service is not in its scope; nothing was done or reported.</summary>
  NotInScope = 1,

  /// <summary>It is the request applied last, delivered again; nothing was done.</summary>
  Duplicate = 2,

  /// <summary>It was refused (<see cref="OperatingModeFleetOutcome.Rejection"/> says why) and reported.</summary>
  Rejected = 3,
}

/// <summary>What a service did with a fleet request.</summary>
/// <param name="Disposition">What became of it.</param>
/// <param name="Rejection">Why it was refused; null unless it was.</param>
/// <param name="Reason">The refusal in words; null unless it was refused.</param>
/// <param name="Effective">The effective state afterward.</param>
/// <docs>operations/operating-mode/system-commands-and-events#ordering</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs</tests>
public sealed record OperatingModeFleetOutcome(
    OperatingModeFleetDisposition Disposition, OperatingModeRejectionKind? Rejection, string? Reason, OperatingStateSnapshot Effective);

/// <summary>The answer to <see cref="IOperatingModeController.RequestFleetAsync(string, OperatingModeScope, string, string, DateTimeOffset?, CancellationToken)"/>.</summary>
/// <param name="RequestId">The request's id: the one <see cref="IOperatingFleetState.StragglersAsync"/> takes.</param>
/// <param name="FleetSequence">The fencing token it carries.</param>
/// <param name="TargetMode">The mode requested (canonical).</param>
/// <param name="Published">Whether it was published on the control topic; false when no transport is registered.</param>
/// <param name="Local">What this service did with it, when it was applied here alone; null when published.</param>
/// <docs>operations/operating-mode/system-commands-and-events#request-operating-mode-change</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs</tests>
public sealed record OperatingModeFleetRequestResult(
    Guid RequestId, long FleetSequence, string TargetMode, bool Published, OperatingModeFleetOutcome? Local);
