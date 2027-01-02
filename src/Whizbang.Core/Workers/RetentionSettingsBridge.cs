// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Whizbang.Core.Configuration;

namespace Whizbang.Core.Workers;

/// <summary>
/// One database-side setting the host publishes to <c>wh_settings</c>.
/// </summary>
/// <param name="Key">The <c>wh_settings.setting_key</c> the SQL reads, such as <c>dedup_retention_days</c>.</param>
/// <param name="Value">The literal stored in <c>setting_value</c>, in the exact form the SQL casts.</param>
/// <param name="ValueType">The <c>value_type</c> recorded with it: <c>integer</c> or <c>boolean</c>.</param>
/// <param name="Source">The configuration key the value came from, recorded as the row's description when it is first written.</param>
/// <docs>operations/configuration/configuration-reference#database-side-settings</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs</tests>
public readonly record struct RetentionSetting(string Key, string Value, string ValueType, string Source);

/// <summary>
/// Carries the host's retention options to the <c>wh_settings</c> rows the maintenance sweep reads.
/// </summary>
/// <remarks>
/// <para>
/// Each retention window the sweep applies is a row in <c>wh_settings</c>. Only <c>debug_mode</c> was ever
/// written from an option (<see cref="DebugRetentionBridge"/>); every other window could be changed only with a
/// hand-written <c>UPDATE</c> in every service database. This is the one table that maps each option to the key
/// the SQL reads and the literal it casts, and the maintenance cycle publishes what it returns in one write.
/// </para>
/// <para>
/// A property left unset (<see langword="null"/>) is not returned, so it is never written: a value an operator
/// already stored in SQL stands until the option is set. A property that is set is published every cycle, so a
/// value changed in SQL behind a configured option is put back on the next cycle. <c>debug_mode</c> is the
/// exception: it is always returned, in both directions, because a stale <see langword="true"/> would disable the
/// purge for good.
/// </para>
/// </remarks>
/// <docs>operations/configuration/configuration-reference#database-side-settings</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs</tests>
public static class RetentionSettingsBridge {
  private const string INTEGER = "integer";
  private const string BOOLEAN = "boolean";
  private const string MAINTENANCE = "Whizbang:Workers:Maintenance:Retention:";
  private const string EPHEMERAL = "Whizbang:Ephemeral:";
  private const string POINTER_PRUNE = "Whizbang:Ephemeral:PointerPrune:";
  private const string POINTER_PRUNE_ENABLED_KEY = "ephemeral_deep_maintenance_enabled";
  private const string PARTITIONING_ENABLED_KEY = "partition_maintenance_enabled";
  private const string TTL_STARTS_WHEN_STORED_KEY = "ephemeral_ttl_starts_when_stored";

  // Minimum is the smallest value accepted at startup; BelowMinimum is what a smaller value would do, for the message.
  private sealed record IntegerSetting<TSource>(
    string Key, string Source, Func<TSource, int?> Read, int Minimum = 0, string? BelowMinimum = null);

  private static readonly IntegerSetting<MaintenanceRetentionOptions>[] _maintenance = [
    new("dedup_retention_days", MAINTENANCE + nameof(MaintenanceRetentionOptions.DeduplicationDays), o => o.DeduplicationDays),
    new("stuck_inbox_retention_days", MAINTENANCE + nameof(MaintenanceRetentionOptions.StuckInboxDays), o => o.StuckInboxDays),
    new("dead_letter_retention_days", MAINTENANCE + nameof(MaintenanceRetentionOptions.RecoveredDeadLetterDays), o => o.RecoveredDeadLetterDays),
    new("abandoned_stream_hours", MAINTENANCE + nameof(MaintenanceRetentionOptions.AbandonedStreamHours), o => o.AbandonedStreamHours),
    new("instance_eviction_retention_hours", MAINTENANCE + nameof(MaintenanceRetentionOptions.InstanceEvictionTombstoneHours), o => o.InstanceEvictionTombstoneHours),
    new("orphan_perspective_grace_hours", MAINTENANCE + nameof(MaintenanceRetentionOptions.OrphanPerspectiveEventGraceHours), o => o.OrphanPerspectiveEventGraceHours),
    new("collective_ordering_head_retention_days", MAINTENANCE + nameof(MaintenanceRetentionOptions.CollectiveOrderingHeadDays), o => o.CollectiveOrderingHeadDays),
    new("log_retention_days", MAINTENANCE + nameof(MaintenanceRetentionOptions.LogDays), o => o.LogDays),
    new("schedule_run_retention_days", MAINTENANCE + nameof(MaintenanceRetentionOptions.ScheduleRunDays), o => o.ScheduleRunDays),
    // #3406: how much run history is kept, as the number the SQL reads (ScheduleRunHistory).
    new("schedule_run_history", MAINTENANCE + nameof(MaintenanceRetentionOptions.ScheduleRunHistory), o => (int?)o.ScheduleRunHistory),
    new("stream_purge_audit_retention_days", MAINTENANCE + nameof(MaintenanceRetentionOptions.StreamPurgeAuditDays), o => o.StreamPurgeAuditDays),
    new("integrity_ledger_max_entries", MAINTENANCE + nameof(MaintenanceRetentionOptions.IntegrityLedgerMaxEntries), o => o.IntegrityLedgerMaxEntries),
    new("collective_apply_progress_retention_days", MAINTENANCE + nameof(MaintenanceRetentionOptions.CollectiveApplyProgressDays), o => o.CollectiveApplyProgressDays),
    new("trace_retention_days", MAINTENANCE + nameof(MaintenanceRetentionOptions.TraceDays), o => o.TraceDays),
    new("route_idle_days", MAINTENANCE + nameof(MaintenanceRetentionOptions.RouteIdleDays), o => o.RouteIdleDays),
    new("instance_exit_retention_days", MAINTENANCE + nameof(MaintenanceRetentionOptions.InstanceExitDays), o => o.InstanceExitDays),
    new("completed_inbox_purge_batch_size", MAINTENANCE + nameof(MaintenanceRetentionOptions.CompletedInboxPurgeBatchSize),
      o => o.CompletedInboxPurgeBatchSize, Minimum: 1, BelowMinimum: "a batch below one never purges completed inbox rows"),
    new("completed_outbox_purge_batch_size", MAINTENANCE + nameof(MaintenanceRetentionOptions.CompletedOutboxPurgeBatchSize),
      o => o.CompletedOutboxPurgeBatchSize, Minimum: 1, BelowMinimum: "a batch below one never purges completed outbox rows"),
    new("completed_perspective_event_purge_batch_size",
      MAINTENANCE + nameof(MaintenanceRetentionOptions.CompletedPerspectiveEventPurgeBatchSize),
      o => o.CompletedPerspectiveEventPurgeBatchSize, Minimum: 1,
      BelowMinimum: "a batch below one never purges completed perspective events"),
    new("deduplication_purge_batch_size", MAINTENANCE + nameof(MaintenanceRetentionOptions.DeduplicationPurgeBatchSize),
      o => o.DeduplicationPurgeBatchSize, Minimum: 1, BelowMinimum: "a batch below one never purges deduplication rows"),
    new("stuck_inbox_purge_batch_size", MAINTENANCE + nameof(MaintenanceRetentionOptions.StuckInboxPurgeBatchSize),
      o => o.StuckInboxPurgeBatchSize, Minimum: 1, BelowMinimum: "a batch below one never purges stuck inbox rows"),
  ];

  private static readonly IntegerSetting<EphemeralOptions>[] _ephemeral = [
    new("ephemeral_rewind_grace_seconds", EPHEMERAL + nameof(EphemeralOptions.RewindGraceSeconds), o => o.RewindGraceSeconds),
    new("ephemeral_pointer_retention_days", POINTER_PRUNE + nameof(EphemeralPointerPruneOptions.RetentionDays), o => o.PointerPrune.RetentionDays),
    new("ephemeral_pointer_prune_interval_days", POINTER_PRUNE + nameof(EphemeralPointerPruneOptions.IntervalDays), o => o.PointerPrune.IntervalDays),
    // #3354: the pointers one call of the prune reads at most, and so how long it holds its connection.
    new("ephemeral_pointer_prune_batch_size", POINTER_PRUNE + nameof(EphemeralPointerPruneOptions.BatchSize), o => o.PointerPrune.BatchSize,
      Minimum: 1, BelowMinimum: "a batch below one never prunes ephemeral pointers (Enabled is the switch)"),
    // #2916: the pointers each reap scan reads in one call.
    new("ephemeral_reap_scan_batch_size", EPHEMERAL + nameof(EphemeralOptions.ReapScanBatchSize), o => o.ReapScanBatchSize,
      Minimum: 1, BelowMinimum: "a batch below one reads no pointer, so the reap scans never offer a body"),
  ];

  /// <summary>Every <c>wh_settings</c> key this bridge can publish, <c>debug_mode</c> included.</summary>
  /// <docs>operations/configuration/configuration-reference#database-side-settings</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs:EveryKeyInScope_IsMappedExactlyOnceAsync</tests>
  public static IReadOnlyList<string> SettingKeys { get; } = [
    DebugRetentionBridge.SettingKey,
    .. _maintenance.Select(s => s.Key),
    .. _ephemeral.Select(s => s.Key),
    POINTER_PRUNE_ENABLED_KEY,
    TTL_STARTS_WHEN_STORED_KEY,
    PARTITIONING_ENABLED_KEY,
  ];

  /// <summary>
  /// The settings one maintenance cycle publishes: <c>debug_mode</c> always, and each retention option that is set.
  /// </summary>
  /// <param name="debugMode">The host's <c>WorkCoordinatorOptions.DebugMode</c>.</param>
  /// <param name="retention">The bound <c>Whizbang:Workers:Maintenance:Retention</c> options.</param>
  /// <param name="ephemeral">The bound <c>Whizbang:Ephemeral</c> options.</param>
  /// <returns>One entry per key to write, each key at most once.</returns>
  /// <exception cref="ArgumentNullException">An options object, or <see cref="EphemeralOptions.PointerPrune"/>, is null.</exception>
  /// <docs>operations/configuration/configuration-reference#database-side-settings</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs:UnsetOptions_AreNotWritten_SoAValueSetInSqlStandsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs:EachIntegerOption_PublishesItsKeyAsAnIntegerLiteralAsync</tests>
  public static IReadOnlyList<RetentionSetting> SettingsFor(
      bool debugMode, MaintenanceRetentionOptions retention, EphemeralOptions ephemeral) {
    ArgumentNullException.ThrowIfNull(retention);
    ArgumentNullException.ThrowIfNull(ephemeral);
    ArgumentNullException.ThrowIfNull(ephemeral.PointerPrune);

    var settings = new List<RetentionSetting>(SettingKeys.Count) { DebugModeSetting(debugMode) };
    _addSet(settings, _maintenance, retention);
    _addSet(settings, _ephemeral, ephemeral);
    if (ephemeral.PointerPrune.Enabled is bool enabled) {
      settings.Add(new RetentionSetting(POINTER_PRUNE_ENABLED_KEY, DebugRetentionBridge.SettingValueFor(enabled), BOOLEAN,
        POINTER_PRUNE + nameof(EphemeralPointerPruneOptions.Enabled)));
    }
    // #3407: where a scheduled ephemeral event's time to live starts, which the outbox emit chain reads as a boolean.
    if (ephemeral.ScheduledTimeToLiveStart is { } start) {
      settings.Add(new RetentionSetting(
        TTL_STARTS_WHEN_STORED_KEY, DebugRetentionBridge.SettingValueFor(start == ScheduledTimeToLiveStart.WhenStored), BOOLEAN,
        EPHEMERAL + nameof(EphemeralOptions.ScheduledTimeToLiveStart)));
    }
    return settings;
  }

  /// <summary>
  /// The settings one maintenance cycle publishes, with <c>partition_maintenance_enabled</c>, which is always
  /// published, in both directions: the row sweep leaves a partitioned table to the partition drop only while it is
  /// <see langword="true"/>, so a stale value would leave a table nothing bounds.
  /// </summary>
  /// <param name="debugMode">The host's <c>WorkCoordinatorOptions.DebugMode</c>.</param>
  /// <param name="retention">The bound <c>Whizbang:Workers:Maintenance:Retention</c> options.</param>
  /// <param name="ephemeral">The bound <c>Whizbang:Ephemeral</c> options.</param>
  /// <param name="partitioning">The bound <c>Whizbang:Workers:Maintenance:Partitioning</c> options.</param>
  /// <returns>One entry per key to write, each key at most once.</returns>
  /// <exception cref="ArgumentNullException">An options object, or <see cref="EphemeralOptions.PointerPrune"/>, is null.</exception>
  /// <docs>operations/infrastructure/partitioned-ledgers#enabling-it</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs:PartitionMaintenance_IsAlwaysPublishedInBothDirectionsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs:EveryKeyInScope_IsMappedExactlyOnceAsync</tests>
  public static IReadOnlyList<RetentionSetting> SettingsFor(
      bool debugMode, MaintenanceRetentionOptions retention, EphemeralOptions ephemeral, MaintenancePartitioningOptions partitioning) {
    ArgumentNullException.ThrowIfNull(partitioning);
    List<RetentionSetting> settings = [
      .. SettingsFor(debugMode, retention, ephemeral),
      new(PARTITIONING_ENABLED_KEY, DebugRetentionBridge.SettingValueFor(partitioning.Enabled), BOOLEAN,
        "Whizbang:Workers:Maintenance:Partitioning:" + nameof(MaintenancePartitioningOptions.Enabled)),
    ];
    return settings;
  }

  /// <summary>The <c>debug_mode</c> setting for a debug-retention option, in both directions.</summary>
  /// <param name="debugMode">Whether completed rows are retained.</param>
  /// <returns>The setting to publish.</returns>
  /// <docs>fundamentals/workers/maintenance-steps</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs:DebugModeSetting_MatchesTheDebugBridgeAsync</tests>
  public static RetentionSetting DebugModeSetting(bool debugMode) =>
    new(DebugRetentionBridge.SettingKey, DebugRetentionBridge.SettingValueFor(debugMode), BOOLEAN, "Whizbang:WorkCoordinator:DebugMode");

  /// <summary>Reads the <c>debug_mode</c> entry back from a set of settings.</summary>
  /// <param name="settings">The settings a cycle publishes.</param>
  /// <returns>The debug-retention value, or <see langword="null"/> when the set carries no <c>debug_mode</c> entry.</returns>
  /// <remarks>
  /// Lets an engine that implements only <see cref="Messaging.IWorkCoordinator.SyncDebugRetentionSettingAsync"/> keep
  /// receiving debug retention through the default <see cref="Messaging.IWorkCoordinator.SyncRetentionSettingsAsync"/>.
  /// Absent is not <see langword="false"/>: reading it as false would switch debug retention off unasked.
  /// </remarks>
  /// <docs>fundamentals/workers/maintenance-steps</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs:DebugModeIn_WithNoDebugEntry_IsNullAsync</tests>
  public static bool? DebugModeIn(IReadOnlyList<RetentionSetting> settings) {
    ArgumentNullException.ThrowIfNull(settings);
    foreach (var setting in settings) {
      if (setting.Key == DebugRetentionBridge.SettingKey) {
        return setting.Value == DebugRetentionBridge.SettingValueFor(true);
      }
    }
    return null;
  }

  /// <summary>Configuration errors in the maintenance retention options: each value below its minimum, by its key.</summary>
  /// <param name="retention">The bound options.</param>
  /// <returns>One message per invalid value; empty when the options are valid.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsValidationTests.cs:ANegativeMaintenanceRetention_IsRejectedByNameAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsValidationTests.cs:ACompletedInboxPurgeBatchBelowOne_IsRejectedByNameAsync</tests>
  internal static List<string> Validate(MaintenanceRetentionOptions? retention) =>
    retention is null
      ? [$"{MAINTENANCE.TrimEnd(':')} must not be null."]
      : _belowMinimum(_maintenance, retention);

  /// <summary>Configuration errors in the ephemeral options: each negative value, by its key.</summary>
  /// <param name="ephemeral">The bound options.</param>
  /// <returns>One message per invalid value; empty when the options are valid.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsValidationTests.cs:ANegativeEphemeralSetting_IsRejectedByNameAsync</tests>
  internal static List<string> Validate(EphemeralOptions ephemeral) =>
    ephemeral.PointerPrune is null
      ? [$"{POINTER_PRUNE.TrimEnd(':')} must not be null."]
      : _belowMinimum(_ephemeral, ephemeral);

  private static void _addSet<TSource>(List<RetentionSetting> settings, IntegerSetting<TSource>[] table, TSource source) {
    foreach (var entry in table) {
      if (entry.Read(source) is int value) {
        settings.Add(new RetentionSetting(entry.Key, value.ToString(CultureInfo.InvariantCulture), INTEGER, entry.Source));
      }
    }
  }

  // A negative window puts the sweep's cutoff (NOW() - n * INTERVAL) in the future, so every row of the table
  // would become eligible at once. Zero is allowed for a window: it deliberately keeps nothing past the current cycle.
  // A batch size declares its own minimum of one, since a batch of zero does nothing at all.
  private static List<string> _belowMinimum<TSource>(IntegerSetting<TSource>[] table, TSource source) {
    var failures = new List<string>();
    foreach (var entry in table) {
      if (entry.Read(source) is int value && value < entry.Minimum) {
        var floor = entry.Minimum == 0 ? "zero" : entry.Minimum.ToString(CultureInfo.InvariantCulture);
        failures.Add($"{entry.Source} must be {floor} or greater (was {value.ToString(CultureInfo.InvariantCulture)}); "
                   + $"it sets wh_settings.{entry.Key}, and "
                   + $"{entry.BelowMinimum ?? "a negative window makes every row of that table eligible at once"}.");
      }
    }
    return failures;
  }
}
