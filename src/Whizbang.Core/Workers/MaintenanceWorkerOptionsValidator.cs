// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;

namespace Whizbang.Core.Workers;

/// <summary>
/// Rejects a negative retention window in <see cref="MaintenanceWorkerOptions.Retention"/>, and a partition
/// <see cref="MaintenancePartitioningOptions.CreateAhead"/> below one, and a
/// <see cref="MaintenanceWorkerOptions.ReindexBloatThreshold"/> that is neither 0 nor a finite value above 1, where the
/// options are read, and a table-rewrite threshold or regrowth factor that is not above 1, or a negative row floor
/// (#2319), and a kept perspective table's retention or drop lock timeout that is not above zero (#3358), or a <see cref="MaintenanceWorkerOptions.SqueezeLockTimeout"/> that is not above zero or a negative <see cref="MaintenanceWorkerOptions.DamagedIndexStreamsPerCycle"/> (#3442), naming the configuration key, instead of letting it reach the sweep.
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
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PgSqueezeTableRewriterTests.cs:TheLockTimeout_IsValidatedAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TableRewriteSettingsTests.cs:TheValidator_RejectsTheTableRewriteSettingsByNameAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerSealedEpochRefoldDrainTests.cs:TheBudget_DefaultsTo64_BindsFromConfiguration_AndIsAtLeastOneAsync</tests>
public sealed class MaintenanceWorkerOptionsValidator : IValidateOptions<MaintenanceWorkerOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, MaintenanceWorkerOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var failures = RetentionSettingsBridge.Validate(options.Retention);
    failures.AddRange(MaintenancePartitioningOptions.Validate(options.Partitioning));
    failures.AddRange(QueueIndexReindexStep.ValidateThreshold(options.ReindexBloatThreshold));
    failures.AddRange(QueueIndexReindexStep.ValidateLockTimeout(options.ReindexLockTimeout));
    failures.AddRange(PgSqueezeTableRewriter.ValidateLockTimeout(options.SqueezeLockTimeout));
    failures.AddRange(DamagedIndexRepairStep.ValidateStreams(options.DamagedIndexStreamsPerCycle));
    failures.AddRange(TableRewriteSettings.Validate(options));
    failures.AddRange(KeptPerspectiveTableStep.Validate(options));
    // #2911: a share of the interval; NaN fails both comparisons and is refused with them.
    if (!(options.FirstPassJitter >= 0 && options.FirstPassJitter <= 1)) {
      failures.Add($"Whizbang:Workers:Maintenance:FirstPassJitter must be from 0 to 1 (a share of IntervalMinutes); it is {options.FirstPassJitter}.");
    }
    // Round 11 (#3068): a run of failures is reported at this many in a row; fewer than one would report nothing ever.
    if (options.FailedCyclesBeforeError < 1) {
      failures.Add($"Whizbang:Workers:Maintenance:FailedCyclesBeforeError must be at least 1 (the cycles in a row a task may fail before it is reported as an error); it is {options.FailedCyclesBeforeError}.");
    }
    // #3219: a drain of zero epochs would leave every deferred refold of a sealed epoch waiting forever.
    if (options.SealedEpochRefoldsPerTick < 1) {
      failures.Add($"Whizbang:Workers:Maintenance:SealedEpochRefoldsPerTick must be at least 1 (the sealed epochs one maintenance tick drains from the refold queue); it is {options.SealedEpochRefoldsPerTick}.");
    }
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }
}
