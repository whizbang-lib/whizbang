// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Temporal;

/// <summary>
/// What became of a schedule occurrence whose outbox row is being completed (#3406), as the worker that delivered it
/// saw it. Passed with the completion so the store records it on the occurrence's run row in the same statement.
/// </summary>
/// <param name="OccurrenceId">The occurrence, which is its outbox message id.</param>
/// <param name="Status">The outcome: <see cref="ScheduleRunStatus.Succeeded"/>, or what a pre-fire hook decided.</param>
/// <param name="DurationMilliseconds">How long the attempt took; <see langword="null"/> when nothing ran.</param>
/// <param name="InstanceId">The instance that delivered it; <see langword="null"/> leaves the row's instance.</param>
/// <param name="Note">A note recorded on the row (a hook's reason); <see langword="null"/> leaves the row's.</param>
/// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:TheCoordinator_CompletesWithTheOutcomes_AndReportsAFailureWithItsStackTraceAsync</tests>
public readonly record struct OccurrenceOutcome(
  Guid OccurrenceId, ScheduleRunStatus Status, int? DurationMilliseconds, Guid? InstanceId, string? Note);
