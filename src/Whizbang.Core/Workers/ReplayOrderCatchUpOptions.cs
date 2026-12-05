// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

// Transitional (#2810): remove before 1.0, with ReplayOrderCatchUpStep, ReplayOrderCatchUp and migration 917's objects.

/// <summary>
/// #2810, TRANSITIONAL (removed before 1.0): the one-time catch-up pass that finds read models whose cursor applied its
/// stream in an order other than the replay order and declares a rewind for each. It repairs history written by releases
/// before the ordering fixes; data written since keeps the replay order at write time and never needs it. Bound from
/// <c>Whizbang:Workers:Perspective:ReplayOrderCatchUp</c>.
/// </summary>
/// <remarks>
/// The default is <see cref="ReplayOrderCatchUpMode.Declare"/>: the first deploy repairs every environment with no
/// configuration, declaring at most <see cref="MaxRewindsPerPass"/> rewinds a maintenance pass, so a large backlog drains
/// over several passes. Set <see cref="Mode"/> to <see cref="ReplayOrderCatchUpMode.DryRun"/> to only count and log, per
/// perspective, what it would rewind, writing nothing; setting it back to Declare walks the cursors again and repairs.
/// </remarks>
/// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs</tests>
public sealed class ReplayOrderCatchUpOptions {
  /// <summary>The default <see cref="BatchCursors"/>.</summary>
  public const int DEFAULT_BATCH_CURSORS = 200;

  /// <summary>The default <see cref="MaxBatchesPerPass"/>.</summary>
  public const int DEFAULT_MAX_BATCHES_PER_PASS = 10;

  /// <summary>The default <see cref="MaxRewindsPerPass"/>.</summary>
  public const int DEFAULT_MAX_REWINDS_PER_PASS = 100;

  /// <summary>What the pass does. Default <see cref="ReplayOrderCatchUpMode.Declare"/>: repair, capped per pass.</summary>
  public ReplayOrderCatchUpMode Mode { get; set; } = ReplayOrderCatchUpMode.Declare;

  /// <summary>The most cursors one batch reads, with their streams. One batch is one transaction.</summary>
  public int BatchCursors { get; set; } = DEFAULT_BATCH_CURSORS;

  /// <summary>The most batches one maintenance pass runs.</summary>
  public int MaxBatchesPerPass { get; set; } = DEFAULT_MAX_BATCHES_PER_PASS;

  /// <summary>
  /// The most rewinds one maintenance pass declares in <see cref="ReplayOrderCatchUpMode.Declare"/> mode, so a large backlog
  /// drains over several passes without flooding the workers. The walk stops at the cursor that would exceed it and resumes
  /// there. Zero or less declares none, and the walk waits.
  /// </summary>
  public int MaxRewindsPerPass { get; set; } = DEFAULT_MAX_REWINDS_PER_PASS;
}

/// <summary>What the replay-order catch-up pass does (#2810, transitional).</summary>
/// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
public enum ReplayOrderCatchUpMode {
  /// <summary>The pass does not run.</summary>
  Off = 0,

  /// <summary>The pass walks every cursor once and counts and logs, per perspective, what it would rewind. Writes nothing
  /// but its own progress.</summary>
  DryRun = 1,

  /// <summary>The pass walks every cursor once and declares a rewind for each cursor out of replay order.</summary>
  Declare = 2,
}
