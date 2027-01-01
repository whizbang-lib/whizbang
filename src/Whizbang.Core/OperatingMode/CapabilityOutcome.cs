// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// What a mode does with a capability (#2712). The values are in order of restriction, least first, and the effective
/// outcome of a capability is the most restrictive one any source imposes.
/// </summary>
/// <remarks>
/// Hold ranks below Suppress because a held effect still happens once the capability returns, while a suppressed one
/// never does; Deny ranks highest because the caller is refused. Whizbang's own seams act on Allow, Hold and Deny in
/// this release; Suppress, Substitute and Allowlist are application-facing outcomes the effect gate acts on, and a
/// framework seam treats any outcome other than Allow as not allowed.
/// </remarks>
/// <docs>operations/operating-mode/modes-and-capabilities</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeMatrixTests.cs:Outcomes_AreOrderedLeastRestrictiveFirstAsync</tests>
public enum CapabilityOutcome {
  /// <summary>The effect happens.</summary>
  Allow = 0,

  /// <summary>The effect happens only for targets an application predicate or configured list accepts.</summary>
  Allowlist = 1,

  /// <summary>An application-registered substitute runs instead of the real effect (a load test with realistic latency).</summary>
  Substitute = 2,

  /// <summary>The effect is deferred and happens once the capability returns; messaging rows stay pending.</summary>
  Hold = 3,

  /// <summary>The effect is skipped and recorded (capability, target, tenant, time; no personal data).</summary>
  Suppress = 4,

  /// <summary>The caller is refused.</summary>
  Deny = 5,
}

/// <summary>Combining outcomes.</summary>
/// <docs>operations/operating-mode/modes-and-capabilities</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeMatrixTests.cs:MostRestrictive_PicksTheHigherOutcomeAsync</tests>
public static class CapabilityOutcomes {
  /// <summary>The more restrictive of two outcomes.</summary>
  /// <param name="first">One outcome.</param>
  /// <param name="second">The other.</param>
  /// <returns>The one that restricts more.</returns>
  public static CapabilityOutcome MostRestrictive(CapabilityOutcome first, CapabilityOutcome second) =>
    first >= second ? first : second;

  /// <summary>
  /// Parses a configured outcome without regard to case; null when the text names no outcome.
  /// </summary>
  /// <param name="text">The configured text.</param>
  /// <returns>The outcome, or null.</returns>
  public static CapabilityOutcome? Parse(string? text) {
    if (string.IsNullOrWhiteSpace(text)) {
      return null;
    }
    foreach (var outcome in _all) {
      if (string.Equals(outcome.ToString(), text.Trim(), StringComparison.OrdinalIgnoreCase)) {
        return outcome;
      }
    }
    return null;
  }

  private static readonly CapabilityOutcome[] _all = [
    CapabilityOutcome.Allow, CapabilityOutcome.Allowlist, CapabilityOutcome.Substitute,
    CapabilityOutcome.Hold, CapabilityOutcome.Suppress, CapabilityOutcome.Deny,
  ];
}
