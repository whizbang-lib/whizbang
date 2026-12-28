// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Workers;

/// <summary>
/// The maintenance step that gives the table a blue-green rebuild replaced a time limit (#3358): each cycle drops the ones
/// kept for longer than <see cref="MaintenanceWorkerOptions.KeptPerspectiveTableRetention"/> through the driver's
/// <see cref="IPerspectiveTableSwapper"/>, and says what it did.
/// </summary>
/// <remarks>
/// It runs in the maintenance cycle, so where the cycle runs. A drop that does not get its lock within
/// <see cref="MaintenanceWorkerOptions.KeptPerspectiveTableDropLockTimeout"/> gives up and is tried again on a later cycle. A
/// table with a kept table's name that nothing proves the swap made is reported once and never dropped. A driver with no
/// swapper keeps no table, so there is nothing to do.
/// </remarks>
/// <param name="options">The maintenance options: the retention and the lock timeout.</param>
/// <param name="logger">Logs each table dropped, found, refused or not proven.</param>
/// <docs>fundamentals/perspectives/rebuild#the-kept-table-has-a-time-limit</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/KeptPerspectiveTableStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/KeptPerspectiveTableRetentionTests.cs</tests>
public sealed partial class KeptPerspectiveTableStep(
    IOptions<MaintenanceWorkerOptions> options, ILogger<KeptPerspectiveTableStep> logger) : IMaintenanceStep {
  private const string RETENTION_KEY = "Whizbang:Workers:Maintenance:" + nameof(MaintenanceWorkerOptions.KeptPerspectiveTableRetention);
  private const string LOCK_TIMEOUT_KEY = "Whizbang:Workers:Maintenance:" + nameof(MaintenanceWorkerOptions.KeptPerspectiveTableDropLockTimeout);

  private readonly MaintenanceWorkerOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
  private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

  /// <inheritdoc />
  public string Name => "kept-perspective-tables";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    if (context.Services.GetService<IPerspectiveTableSwapper>() is not { } swapper) {
      return;
    }
    var tables = await swapper.DropExpiredPreviousTablesAsync(
      _options.KeptPerspectiveTableRetention, _options.KeptPerspectiveTableDropLockTimeout, context.CancellationToken).ConfigureAwait(false);
    foreach (var table in tables) {
      _report(table);
    }
  }

  /// <summary>Why the two settings cannot be used, each naming its key; empty when they can.</summary>
  internal static IEnumerable<string> Validate(MaintenanceWorkerOptions options) {
    if (options.KeptPerspectiveTableRetention <= TimeSpan.Zero) {
      yield return $"{RETENTION_KEY} must be above zero (was {options.KeptPerspectiveTableRetention:c}); to keep no table, set "
        + $"{nameof(BlueGreenRebuildOptions)}.{nameof(BlueGreenRebuildOptions.KeepPreviousTable)} to false.";
    }
    if (options.KeptPerspectiveTableDropLockTimeout < TimeSpan.FromMilliseconds(1) || options.KeptPerspectiveTableDropLockTimeout.TotalMilliseconds > int.MaxValue) {
      yield return $"{LOCK_TIMEOUT_KEY} must be from 1 to {int.MaxValue} milliseconds (was {options.KeptPerspectiveTableDropLockTimeout:c}); zero would let "
        + "a drop wait on an open transaction for as long as it stays open, with every later reader of the table behind it.";
    }
  }

  private void _report(KeptPerspectiveTable table) {
    switch (table.Outcome) {
      case KeptPerspectiveTableOutcome.Dropped:
        LogDropped(_logger, table.Table, table.Bytes, table.KeptSince);
        break;
      case KeptPerspectiveTableOutcome.LockTimedOut:
        LogLockTimedOut(_logger, table.Table, _options.KeptPerspectiveTableDropLockTimeout);
        break;
      case KeptPerspectiveTableOutcome.DropFailed:
        LogDropFailed(_logger, table.Table, table.Bytes, table.Note);
        break;
      case KeptPerspectiveTableOutcome.NotProven when table.FirstSeen:
        LogNotProven(_logger, table.Table, table.Bytes, table.Note);
        break;
      case KeptPerspectiveTableOutcome.Kept when table.FirstSeen:
        LogFound(_logger, table.Table, table.Bytes, table.DropAfter);
        break;
      default:
        LogKept(_logger, table.Table, table.Bytes, table.DropAfter);
        break;
    }
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Dropped {Table} ({Bytes} bytes): a blue-green rebuild replaced it, and it had been kept since {KeptSince}")]
  static partial void LogDropped(ILogger logger, string table, long bytes, DateTimeOffset keptSince);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "The kept table {Table} is past its retention, but its drop did not get its lock within {LockTimeout}; a later cycle tries again")]
  static partial void LogLockTimedOut(ILogger logger, string table, TimeSpan lockTimeout);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "The kept table {Table} ({Bytes} bytes) is past its retention, but the database refused to drop it: {Reason}; a later cycle tries again")]
  static partial void LogDropFailed(ILogger logger, string table, long bytes, string? reason);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Table {Table} ({Bytes} bytes) has the name of a table a blue-green rebuild kept, but {Reason}, so it is never dropped automatically; drop it by hand if nothing needs it")]
  static partial void LogNotProven(ILogger logger, string table, long bytes, string? reason);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Found {Table} ({Bytes} bytes), a table an earlier blue-green rebuild kept; it is dropped after {DropAfter}")]
  static partial void LogFound(ILogger logger, string table, long bytes, DateTimeOffset? dropAfter);

  [LoggerMessage(Level = LogLevel.Debug, Message = "Table {Table} ({Bytes} bytes) is kept; it is dropped after {DropAfter} (never when empty)")]
  static partial void LogKept(ILogger logger, string table, long bytes, DateTimeOffset? dropAfter);
}
