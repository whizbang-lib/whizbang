// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;

namespace Whizbang.Core.Workers;

/// <summary>
/// Rejects a negative retention window in <see cref="MaintenanceWorkerOptions.Retention"/>, and a partition
/// <see cref="MaintenancePartitioningOptions.CreateAhead"/> below one, and a
/// <see cref="MaintenanceWorkerOptions.ReindexBloatThreshold"/> that is neither 0 nor a finite value above 1, where the
/// options are read, and a table-rewrite threshold or regrowth factor that is not above 1, or a negative row floor
/// (#2319), naming the configuration key, instead of letting it reach the sweep.
/// </summary>
/// <remarks>
/// The sweep turns each window into <c>NOW() - n * INTERVAL</c>. A negative value puts the cutoff in the future,
/// so every row of that table becomes eligible at once. Registered by <c>AddWhizbangWorkers</c> and checked at
/// host start.
/// </remarks>
/// <docs>operations/configuration/configuration-reference#database-side-settings</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsValidationTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PartitioningOptionsTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/QueueIndexReindexStepTests.cs:TheThreshold_IsValidatedAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TableRewriteSettingsTests.cs:TheValidator_RejectsTheTableRewriteSettingsByNameAsync</tests>
public sealed class MaintenanceWorkerOptionsValidator : IValidateOptions<MaintenanceWorkerOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, MaintenanceWorkerOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var failures = RetentionSettingsBridge.Validate(options.Retention);
    failures.AddRange(MaintenancePartitioningOptions.Validate(options.Partitioning));
    failures.AddRange(QueueIndexReindexStep.ValidateThreshold(options.ReindexBloatThreshold));
    failures.AddRange(QueueIndexReindexStep.ValidateLockTimeout(options.ReindexLockTimeout));
    failures.AddRange(TableRewriteSettings.Validate(options));
    // #2911: a share of the interval; NaN fails both comparisons and is refused with them.
    if (!(options.FirstPassJitter >= 0 && options.FirstPassJitter <= 1)) {
      failures.Add($"Whizbang:Workers:Maintenance:FirstPassJitter must be from 0 to 1 (a share of IntervalMinutes); it is {options.FirstPassJitter}.");
    }
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }
}
