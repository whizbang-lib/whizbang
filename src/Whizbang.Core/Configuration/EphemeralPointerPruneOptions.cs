// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Configuration;

/// <summary>
/// The opt-in prune of ancient ephemeral pointers, settable from configuration under
/// <c>Whizbang:Ephemeral:PointerPrune</c>.
/// </summary>
/// <remarks>
/// Each property but <see cref="CycleBudget"/> publishes one <c>wh_settings</c> row, written by the maintenance cycle, and
/// defaults to unset (<see langword="null"/>), which leaves the stored value alone; a value that is set is written every
/// cycle. <see cref="CycleBudget"/> is the host's own.
/// </remarks>
/// <docs>operations/configuration/configuration-reference#database-side-settings</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs</tests>
public sealed class EphemeralPointerPruneOptions {
  /// <summary>
  /// Whether the prune runs at all. Publishes <c>ephemeral_deep_maintenance_enabled</c>; the database default is
  /// <see langword="false"/>.
  /// </summary>
  public bool? Enabled { get; set; }

  /// <summary>
  /// Days a reaped ephemeral pointer is kept before it may be pruned. Publishes
  /// <c>ephemeral_pointer_retention_days</c>; the database default is 90. The prune never uses a horizon shorter
  /// than the deduplication window.
  /// </summary>
  public int? RetentionDays { get; set; }

  /// <summary>
  /// Days between prunes, however often maintenance runs. Publishes <c>ephemeral_pointer_prune_interval_days</c>;
  /// the database default is 30.
  /// </summary>
  public int? IntervalDays { get; set; }

  /// <summary>
  /// The pointers one call of the prune reads at most, 1 or greater. Publishes
  /// <c>ephemeral_pointer_prune_batch_size</c>; the database default is 1000. A call is one transaction on one connection,
  /// so this sets how long the prune holds either; <see cref="CycleBudget"/> sets how many calls a cycle makes.
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events#a-drain-is-many-short-calls</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsValidationTests.cs:APointerPruneBatchBelowOne_IsRejectedByNameAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralLastPointerPruneSqlTests.cs:OneCall_ReadsNoMoreThanItsBatchAllows_WhateverWaits_OrStays_OrHowLongAStreamIsAsync</tests>
  public int? BatchSize { get; set; }

  /// <summary>
  /// How long one maintenance cycle goes on calling the prune while a drain has more to read. Default one minute; greater
  /// than zero and at most one day. A cycle always makes one call when the prune is enabled, a call under way is never cut
  /// short, and the next cycle goes on from where the last call stopped.
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events#a-drain-is-many-short-calls</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/EphemeralPointerPruneDrainTests.cs:ACycle_StopsAtItsBudget_AndTheNextGoesOnAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsValidationTests.cs:APointerPruneBudgetOutOfRange_IsRejectedByNameAsync</tests>
  public TimeSpan CycleBudget { get; set; } = TimeSpan.FromMinutes(1);
}
