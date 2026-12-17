// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The shapes a run of the whole engine is known not to converge on today (#3169). Each is a finding, filed as its own
/// issue: the shape stays in every list the matrix runs, and the runs that assert convergence skip it with a reason that
/// starts <c>RED:</c> and names that issue, so the gate stays green while the finding is open and the skip is removed by
/// the fix that turns it green. Every run of a known-red shape is skipped, a capability's included: a capability that
/// accepts a stop at a named blocker still rejects a liveness finding, and a known-red shape is listed because a whole run
/// of it is red.
/// </summary>
internal static class ConvergenceKnownRed {
  /// <summary>Every known-red shape (<c>era:&lt;era&gt;</c> or <c>scenario:&lt;name&gt;</c>), with its reason.</summary>
  public static IReadOnlyDictionary<string, string> Shapes { get; } = new Dictionary<string, string>(StringComparer.Ordinal) {
    ["era:" + nameof(IntegrityEra.ReceivedUnderASiblingId)] =
      "RED: the pair pins at the sibling until sibling ids are matched, and under stream order rule 2 (and with every "
      + "capability) the drill-down of its window is asked more than once in a cycle (DuplicateAskWithinACycle); the "
      + "earlier-consumer and rolling-deploy slices also report the rule 2 gate opening beside an earlier release (#3183); "
      + "tracked in #3182",

  };

  /// <summary>Skips the running test when <paramref name="shape"/> is known red.</summary>
  public static void SkipIfRed(string shape) {
    if (Shapes.TryGetValue(shape, out var reason)) {
      Skip.Test(reason);
    }
  }
}
