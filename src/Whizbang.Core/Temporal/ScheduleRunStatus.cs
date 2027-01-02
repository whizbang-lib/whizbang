// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Temporal;

/// <summary>
/// What a row of the schedule run history (<c>wh_schedule_runs.status</c>) says became of an occurrence. One row per
/// occurrence: the row written when the schedule fires says <see cref="Fired"/> (or <see cref="TriggeredEarly"/>), and
/// the same row is given the outcome once there is one.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Temporal/ScheduleRunStatusTests.cs</tests>
public enum ScheduleRunStatus : short {
  /// <summary>The schedule fired and the occurrence is queued in the outbox. Nothing has handled it yet.</summary>
  Fired = 0,

  /// <summary>Delivery of the occurrence failed. The row carries the error; an at-least-once occurrence is retried.</summary>
  Failed = 1,

  /// <summary>The occurrence did not run: a misfire the schedule's policy skips, or a pre-fire hook's Skip.</summary>
  Skipped = 2,

  /// <summary>A manual trigger fired the occurrence ahead of its cadence and it is queued in the outbox.</summary>
  TriggeredEarly = 3,

  /// <summary>The occurrence was delivered (#3406): its outbox row completed after a successful publish.</summary>
  Succeeded = 4,

  /// <summary>The occurrence was moved to the dead letters after its attempts ran out (#3406).</summary>
  DeadLettered = 5,

  /// <summary>
  /// The occurrence did not run because its schedule was canceled before it was delivered (#3410), or a pre-fire hook
  /// canceled the schedule on it.
  /// </summary>
  Canceled = 6,
}
