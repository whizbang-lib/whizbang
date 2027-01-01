// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// This instance's part in a maintenance pass (#2752).
/// </summary>
/// <docs>fundamentals/workers/maintenance-steps#the-run-context</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceRunContextTests.cs:OnTheMaintainerDutysHolder_TheRoleIsTheHolderAsync</tests>
public enum MaintenanceRunRole {
  /// <summary>
  /// Role assignment does not manage the maintainer duty, so every instance runs the cycle: a step's work on shared
  /// tables runs once per instance.
  /// </summary>
  EveryInstance,

  /// <summary>This instance holds the maintainer duty, so this pass is the only one in the fleet.</summary>
  MaintainerDutyHolder,
}
