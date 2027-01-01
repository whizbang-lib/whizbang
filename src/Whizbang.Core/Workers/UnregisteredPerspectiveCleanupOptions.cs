// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// #2601: the maintenance step that removes what is left of a perspective no service runs any more: its cursors, its
/// queued rows and its snapshots. A perspective counts as no longer run when the running service does not register it
/// and no service's association rows name it (each service writes its perspectives' rows at its startup and deletes the
/// rest), so a perspective another service, or a newer instance of this one, runs is never touched. The same step removes
/// the queued rows of an event type a perspective no longer reads, once no live instance reads it (#3478). Bound from
/// <c>Whizbang:Workers:Perspective:UnregisteredPerspectiveCleanup</c>.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#perspectives-no-longer-registered</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnregisteredPerspectiveCleanupStepTests.cs</tests>
public sealed class UnregisteredPerspectiveCleanupOptions {
  /// <summary>The default <see cref="BatchCursors"/>.</summary>
  public const int DEFAULT_BATCH_CURSORS = 1000;

  /// <summary>The default <see cref="BatchRows"/>.</summary>
  public const int DEFAULT_BATCH_ROWS = 1000;

  /// <summary>The default <see cref="MaxBatchesPerCycle"/>.</summary>
  public const int DEFAULT_MAX_BATCHES_PER_CYCLE = 10;

  /// <summary>Whether the step runs. Default <c>true</c>; <c>false</c> keeps every leftover cursor and row.</summary>
  public bool Enabled { get; set; } = true;

  /// <summary>The most cursors one batch removes, with their queued rows and snapshots. One batch is one statement.</summary>
  public int BatchCursors { get; set; } = DEFAULT_BATCH_CURSORS;

  /// <summary>The most batches one maintenance cycle runs, of each kind.</summary>
  public int MaxBatchesPerCycle { get; set; } = DEFAULT_MAX_BATCHES_PER_CYCLE;

  /// <summary>
  /// How old a queued row of an event type its perspective no longer reads must be before it is removed (#3478). Default
  /// one day. The removal already waits until every live instance reads the same; the age covers a release whose pods are
  /// all down for a while, which no heartbeat can say.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#event-types-no-longer-read</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnregisteredPerspectiveCleanupStepTests.UnreadRows.cs</tests>
  public TimeSpan UnreadRowMinAge { get; set; } = TimeSpan.FromDays(1);

  /// <summary>The most queued rows one batch removes of event types no longer read.</summary>
  public int BatchRows { get; set; } = DEFAULT_BATCH_ROWS;
}
