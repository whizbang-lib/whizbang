// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Temporal;

/// <summary>
/// How much of the schedule run history (<c>wh_schedule_runs</c>) a service keeps (#3406). Every fire writes its row;
/// this decides what is left of the row once the occurrence has an outcome.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#how-much-history-is-kept</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs:ScheduleRunHistory_PublishesItsNumberAsync</tests>
public enum ScheduleRunHistory {
  /// <summary>The default: every occurrence keeps its row, with its outcome.</summary>
  All = 0,

  /// <summary>Only an occurrence that failed or was dead-lettered keeps its row; any other outcome removes it.</summary>
  FailuresOnly = 1,

  /// <summary>No occurrence keeps its row once it has an outcome.</summary>
  None = 2,
}
