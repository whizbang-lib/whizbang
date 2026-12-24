// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// What started a maintenance pass (#2752).
/// </summary>
/// <docs>fundamentals/workers/maintenance-steps#triggers</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceRunContextTests.cs:TheFirstPass_IsFirstAfterStart_AndEveryLaterPassIsOnTheIntervalAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceStepRegistrationTests.cs:ADirectRun_GetsADirectUngatedContext_OnTheHostsClockAsync</tests>
public enum MaintenanceRunTrigger {
  /// <summary>
  /// The first pass this process ran since the host started. A tick the idle gate deferred, or skipped because another
  /// instance holds the maintainer duty, is not a pass, so the first pass is the first one that ran its steps.
  /// </summary>
  FirstAfterStart,

  /// <summary>Every later pass, on the configured interval.</summary>
  Interval,

  /// <summary>
  /// A step run directly, outside the cycle, through
  /// <see cref="MaintenanceStepExtensions.RunAsync(IMaintenanceStep, IServiceProvider, CancellationToken)"/>: from a
  /// test, a tool or an operator's command. No gate was asked.
  /// </summary>
  Direct,

  /// <summary>
  /// A pass a run request asked for (#3290): it runs only the tasks and steps the requests name, and is not one of the
  /// interval's passes, so <see cref="MaintenanceRunContext.Pass"/> is the count of those so far.
  /// </summary>
  OnDemand,
}
