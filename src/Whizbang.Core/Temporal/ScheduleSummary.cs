// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Temporal;

/// <summary>What a schedule is found as (<see cref="IScheduleManager.FindByEventTypeAsync"/>): enough to act on it.</summary>
/// <param name="ScheduleId">The schedule's id, which pause, resume and cancel take.</param>
/// <param name="Key">The key it was registered under, or <c>null</c> when it has none.</param>
/// <param name="Status">Whether it fires.</param>
/// <docs>fundamentals/temporal/temporal-engine#finding-schedules-by-event-type</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleEventTypeIdentityTests.cs</tests>
public sealed record ScheduleSummary(Guid ScheduleId, string? Key, ScheduleStatus Status);

/// <summary>
/// Whether a schedule fires. Matches the <c>status</c> column on <c>wh_schedules</c> (SMALLINT).
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#finding-schedules-by-event-type</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleEventTypeIdentityTests.cs:TheSchedulesOfAnEventType_AreFoundByItsPinnedId_WithTheirIdKeyAndStatusAsync</tests>
public enum ScheduleStatus {
  /// <summary>It fires when it is due.</summary>
  Active = 0,

  /// <summary>It does not fire until it is resumed.</summary>
  Paused = 1,

  /// <summary>It fired for the last time: a one-shot that fired, or a recurring one that reached its bounds.</summary>
  Completed = 2,

  /// <summary>It was canceled. Registering it again arms it.</summary>
  Canceled = 3,
}
