// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Workers;

/// <summary>
/// The maintenance step that finds and repairs the indexes a pg_squeeze run left with blank entries (#3442). An index with
/// no key held by two rows is rebuilt with <c>REINDEX CONCURRENTLY</c>. Where two rows of a perspective table hold one key,
/// the stream is rebuilt from its events, one row is left, and then the index is rebuilt. Any other table with two rows
/// under one key is reported and left as it is, because nothing says which row is right.
/// </summary>
/// <remarks>
/// <para>
/// It runs ahead of the online rewrite, so a damaged table is repaired before it is squeezed again. A healthy database
/// costs one catalog read per cycle: an index is read only once after each rewrite, and only when it reads a column whose
/// default PostgreSQL never wrote into the older rows.
/// </para>
/// <para>
/// No row is removed unless the stream's events have just been replayed in full: a stream whose events are archived,
/// ephemeral or otherwise not replayable keeps both rows and stays reported. After the older row is gone the stream is
/// rebuilt once more, so the row left is the one the events give whichever of the two the first replay read.
/// </para>
/// <para>
/// Damage still there at the end of a run is a warning, two gauges, and a Degraded <c>index-integrity</c> component
/// (<see cref="Health.DamagedIndexHealthSource"/>) until it is repaired.
/// </para>
/// </remarks>
/// <param name="options">The maintenance options: the lock timeout and the streams to rebuild per cycle.</param>
/// <param name="logger">The step's logger.</param>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DamagedIndexRepairStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/BlueGreenRebuildIntegrationTests.IndexRepair.cs:ADamagedPerspectiveTable_IsRepairedFromItsEvents_AndAStreamWithoutEventsKeepsBothRowsAsync</tests>
public sealed partial class DamagedIndexRepairStep(
    IOptions<MaintenanceWorkerOptions> options, ILogger<DamagedIndexRepairStep> logger) : IMaintenanceStep {
  /// <summary>The configuration key of the streams rebuilt per cycle, as logs and validation name it.</summary>
  internal const string STREAMS_KEY = "Whizbang:Workers:Maintenance:DamagedIndexStreamsPerCycle";

  private readonly IOptions<MaintenanceWorkerOptions> _options = ArgumentGuard.NotNull(options);
  private readonly ILogger<DamagedIndexRepairStep> _logger = ArgumentGuard.NotNull(logger);

  // Where the last run stopped in each index's duplicated streams, so streams that cannot be rebuilt never hold back the rest.
  private readonly Dictionary<string, Guid> _after = new(StringComparer.Ordinal);

  /// <inheritdoc />
  public string Name => "damaged-index-repair";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    var services = context.Services;
    var cancellationToken = context.CancellationToken;
    if (services.GetService<IWorkCoordinator>() is not { } coordinator) {
      return;
    }
    var found = await coordinator.GetDamagedIndexesAsync(cancellationToken).ConfigureAwait(false);
    var metrics = services.GetService<MaintenanceMetrics>();
    var left = _options.Value.DamagedIndexStreamsPerCycle;
    var remaining = new List<DamagedIndex>();
    foreach (var index in found) {
      cancellationToken.ThrowIfCancellationRequested();
      if (index.DuplicateKeys > 0) {
        left -= await _leaveOneRowPerKeyAsync(services, coordinator, index, left, cancellationToken).ConfigureAwait(false);
      }
      if (await _rebuildAsync(coordinator, index, cancellationToken).ConfigureAwait(false)) {
        metrics?.DamagedIndexesRepaired.Add(1,
          new KeyValuePair<string, object?>(MaintenanceMetrics.INDEX_TAG, index.IndexName),
          new KeyValuePair<string, object?>(MaintenanceMetrics.TABLE_TAG, index.TableName));
      } else {
        remaining.Add(index);
      }
    }
    metrics?.UpdateDamagedIndexes(remaining);
  }

  /// <summary>
  /// Why <paramref name="streams"/> is not a usable <see cref="MaintenanceWorkerOptions.DamagedIndexStreamsPerCycle"/>, or
  /// nothing: it must not be negative.
  /// </summary>
  internal static List<string> ValidateStreams(int streams) =>
    streams >= 0 ? [] : [$"{STREAMS_KEY} must be 0 (rebuild none) or more; it is {streams}."];

  /// <summary>Rebuilds the index and says how it went; false when it is still damaged.</summary>
  private async Task<bool> _rebuildAsync(IWorkCoordinator coordinator, DamagedIndex index, CancellationToken cancellationToken) {
    QueueIndexRebuild outcome;
    try {
      outcome = await coordinator.RebuildDamagedIndexAsync(index, _options.Value.ReindexLockTimeout, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogFailed(_logger, index.IndexName, index.TableName, ex);
      return false;
    }
    if (outcome.SizeAfterBytes is not null) {
      if (index.Proven) {
        LogRepaired(_logger, index.IndexName, index.TableName, index.BlankEntries, index.DuplicateKeys);
      } else {
        LogRebuiltAsAPrecaution(_logger, index.IndexName, index.TableName);
      }
      return true;
    }
    if (outcome.GaveUp) {
      LogGaveUp(_logger, index.IndexName, index.TableName, QueueIndexReindexStep.LOCK_TIMEOUT_KEY, _options.Value.ReindexLockTimeout,
        QueueIndexReindexStep.DescribeBlockers(outcome));
    } else {
      LogStillDamaged(_logger, index.IndexName, index.TableName, index.BlankEntries, index.DuplicateKeys);
    }
    return false;
  }

  /// <summary>
  /// Rebuilds the streams that hold two rows under one key from their events and leaves one row of each, at most
  /// <paramref name="limit"/> streams.
  /// </summary>
  /// <returns>The streams taken from the cycle's budget.</returns>
  private async Task<int> _leaveOneRowPerKeyAsync(
      IServiceProvider services, IWorkCoordinator coordinator, DamagedIndex index, int limit, CancellationToken cancellationToken) {
    if (!index.KeyedByStream || limit <= 0
        || services.GetService<IPerspectiveRebuilder>() is not { } rebuilder
        || services.GetService<IPerspectiveTableSwapper>() is not { } tables
        || await _perspectiveOfAsync(tables, index.TableName, cancellationToken).ConfigureAwait(false) is not { } perspective) {
      return 0;
    }
    var streams = await coordinator.GetDuplicatedStreamsAsync(
      index, _after.GetValueOrDefault(index.IndexName), limit, cancellationToken).ConfigureAwait(false);
    foreach (var stream in streams) {
      cancellationToken.ThrowIfCancellationRequested();
      if (!await _rebuiltAsync(rebuilder, perspective, stream, cancellationToken).ConfigureAwait(false)) {
        LogStreamNotRebuilt(_logger, stream, perspective, index.TableName);
        continue;
      }
      var removed = await coordinator.RemoveDuplicateRowsAsync(index, stream, cancellationToken).ConfigureAwait(false);
      LogStreamRebuilt(_logger, stream, perspective, index.TableName, removed);
      // The first replay may have read either row; now there is one, and this one leaves it as the events give it.
      if (!await _rebuiltAsync(rebuilder, perspective, stream, cancellationToken).ConfigureAwait(false)) {
        LogRowNotConfirmed(_logger, stream, perspective, index.TableName);
      }
    }
    // Fewer than asked for: the end was reached, so the next run starts over with those that could not be rebuilt.
    _after[index.IndexName] = streams.Count < limit ? Guid.Empty : streams[^1];
    return streams.Count;
  }

  // The registry may name the read model (a view) or the store behind it, which is the table an index is on.
  private static async Task<string?> _perspectiveOfAsync(IPerspectiveTableSwapper tables, string table, CancellationToken cancellationToken) =>
    await tables.FindPerspectiveAsync(table, cancellationToken).ConfigureAwait(false)
      ?? await tables.FindPerspectiveAsync(PerspectiveStoreNames.ContractOf(table), cancellationToken).ConfigureAwait(false);

  /// <summary>Whether the stream's events were replayed in full into its row.</summary>
  private async Task<bool> _rebuiltAsync(
      IPerspectiveRebuilder rebuilder, string perspective, Guid stream, CancellationToken cancellationToken) {
    try {
      var result = await rebuilder.RebuildStreamsAsync(
        perspective, [stream], new RebuildOrigin(Trigger: RebuildTrigger.IndexRepair), cancellationToken).ConfigureAwait(false);
      return result is { Success: true, StreamsProcessed: 1, StreamsWithoutModel: 0 };
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogRebuildFailed(_logger, stream, perspective, ex);
      return false;
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Index repair: {Index} on {Table} was damaged by a table rewrite ({BlankEntries} blank entries, {DuplicateKeys} keys held by two or more rows) and has been rebuilt (#3442)")]
  static partial void LogRepaired(ILogger logger, string index, string table, long? blankEntries, long duplicateKeys);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Index repair: {Index} on {Table} was rebuilt as a precaution: a table rewrite may have left blank entries in it, and reading it cannot tell (#3442)")]
  static partial void LogRebuiltAsAPrecaution(ILogger logger, string index, string table);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Index repair: {Index} on {Table} is damaged ({BlankEntries} blank entries, {DuplicateKeys} keys held by two or more rows) and was not rebuilt: lookups by its full key can miss rows. "
            + "Rows of one key are resolved only in a perspective table one perspective writes, from its events; anywhere else decide which row is right and remove the other (#3442)")]
  static partial void LogStillDamaged(ILogger logger, string index, string table, long? blankEntries, long duplicateKeys);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "Index repair: the rebuild of {Index} on {Table} gave up: a lock wait passed {Key} ({LockTimeout}). {Blockers} It is tried again on a later cycle (#3442)")]
  static partial void LogGaveUp(ILogger logger, string index, string table, string key, TimeSpan lockTimeout, string blockers);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "Index repair: the rebuild of {Index} on {Table} failed; it is tried again on a later cycle (#3442)")]
  static partial void LogFailed(ILogger logger, string index, string table, Exception exception);

  [LoggerMessage(EventId = 6, Level = LogLevel.Information,
    Message = "Index repair: stream {Stream} of {Perspective} was rebuilt from its events and {Removed} older copies of its row in {Table} were removed (#3442)")]
  static partial void LogStreamRebuilt(ILogger logger, Guid stream, string perspective, string table, int removed);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "Index repair: stream {Stream} of {Perspective} holds two rows under one key in {Table} and could not be rebuilt from its events, so both rows are kept (#3442)")]
  static partial void LogStreamNotRebuilt(ILogger logger, Guid stream, string perspective, string table);

  [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
    Message = "Index repair: rebuilding stream {Stream} of {Perspective} from its events failed (#3442)")]
  static partial void LogRebuildFailed(ILogger logger, Guid stream, string perspective, Exception exception);

  [LoggerMessage(EventId = 8, Level = LogLevel.Warning,
    Message = "Index repair: stream {Stream} of {Perspective} has one row in {Table} again, but the rebuild that confirms its content did not succeed; rebuild the stream (#3442)")]
  static partial void LogRowNotConfirmed(ILogger logger, Guid stream, string perspective, string table);
}
