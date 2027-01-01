// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// How the housekeeping idle gate let a maintenance pass through (#2752).
/// </summary>
/// <docs>fundamentals/workers/maintenance-steps#admissions</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceRunContextTests.cs</tests>
public enum MaintenanceRunAdmission {
  /// <summary>The service was settled: no work queued, no peer holding leases, and settled for the cooldown.</summary>
  Settled,

  /// <summary>
  /// Settledness could not be measured (the backend does not report it, or the reading failed), so the pass ran as it
  /// would without the gate. A gate that cannot measure never disables what it gates.
  /// </summary>
  Unmeasured,

  /// <summary>
  /// The service did not settle once across the deferral window, so the pass was forced through
  /// (<c>Whizbang:Housekeeping:MaxDeferral</c>). The service is busy now: a step with heavy, optional work may leave it
  /// for a settled pass.
  /// </summary>
  ForcedAfterDeferrals,

  /// <summary>No idle gate was asked: the host registers no housekeeping coordinator, or the step was run directly.</summary>
  Ungated,

  /// <summary>
  /// A run request passed over the idle gate (#3290, <c>SkipIdleGate</c>): the pass runs whatever the backlog. The service
  /// may be busy: a step with heavy, optional work may leave it for a settled pass, as under
  /// <see cref="ForcedAfterDeferrals"/>.
  /// </summary>
  PassedOver,
}
