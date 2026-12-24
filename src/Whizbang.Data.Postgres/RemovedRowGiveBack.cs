// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres;

/// <summary>
/// What one cycle of <see cref="RemovedRowGiveBack"/> did, and what is left.
/// </summary>
/// <param name="Checked">The groups the walk checked this cycle; 0 once it is done, -1 when another instance held its cursor.</param>
/// <param name="Found">The groups the walk found with a removed count no event stands behind.</param>
/// <param name="GivenBack">The groups whose recorded events were given back.</param>
/// <param name="Rebuilt">The groups whose removed rows were rebuilt from the archive.</param>
/// <param name="HeldLive">The groups left counting as removed events the store holds.</param>
/// <param name="Unbalanced">The groups left whose removed rows are not the sum of their carried parts.</param>
/// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowStep.cs:TheStep_ChecksEveryGroupOnce_GivesBackRebuildsAndReportsAsync</tests>
public readonly record struct RemovedRowGiveBackCycle(int Checked, int Found, int GivenBack, int Rebuilt, long HeldLive, long Unbalanced) {
  /// <summary>#3237: the removed rows and recorded events of the groups the walk checked this cycle.</summary>
  /// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkDriver.cs:AWalkAnotherInstanceHolds_ChecksNothing_AndLeavesTheGaugeUnknownAsync</tests>
  public long RowsChecked { get; init; }

  /// <summary>
  /// #3237: the groups the walk has still to check (those a removed row or a recorded event names, past its cursor); 0 once
  /// it is done; null while another instance holds it.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkDriver.cs:AWalkAnotherInstanceHolds_ChecksNothing_AndLeavesTheGaugeUnknownAsync</tests>
  public long? GroupsLeft { get; init; }
}

/// <summary>
/// Drives the removed-row work that follows the doubled-bucket repair (#3074, migrations 1319 and 1320): one slice of the
/// walk that checks every (lane, tenant, type) group once for a removed count with no event behind it
/// (<c>wh_check_removed_row_groups</c>), the give-back of the events the bucket repair recorded, decided by digest and
/// verified (<c>wh_give_back_unreturned_removed</c>), and the rebuild from the archive of a group the give-back cannot decide
/// (<c>wh_rebuild_removed_rows</c>), each bounded by a number of groups and committing on its own.
/// </summary>
/// <remarks>
/// <para>
/// Every group given back or rebuilt is reported at Information; every rebuild refused, and every new finding (its shape,
/// count, streams, candidate epochs and the removed count no record explains in each), at Warning, once. Each outcome is
/// counted on <see cref="StreamIntegrityMetrics.RemovedRowGiveBacks"/>, and the findings left on the
/// <c>removed_row_findings</c> gauge. Nothing is written that is not verified first.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowStep.cs</tests>
public static partial class RemovedRowGiveBack {
  private const string GIVEN_BACK = "given-back";
  private const string UNDECIDED = "undecided";
  private const string REBUILT = "rebuilt";
  private const string REFUSED = "refused";

  /// <summary>Runs one cycle: a slice of the walk, a bounded give-back and rebuild, the report and the reading of what is left.
  /// The walk's budget is the default of <see cref="DoubledDigestBucketRepairOptions.RemovedRowCheckRowsPerCycle"/>.</summary>
  /// <param name="connection">An open connection, not in a transaction: each call commits on its own.</param>
  /// <param name="quotedSchema">The schema the digests live in, quoted as an identifier.</param>
  /// <param name="groups">The most groups the give-back and the rebuild each take this cycle.</param>
  /// <param name="logger">Optional logger.</param>
  /// <param name="metrics">Optional metrics.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the cycle did and what is left.</returns>
  public static Task<RemovedRowGiveBackCycle> RunAsync(
      NpgsqlConnection connection, string quotedSchema, int groups, ILogger? logger, StreamIntegrityMetrics? metrics,
      CancellationToken cancellationToken) =>
    RunAsync(connection, quotedSchema, groups, new DoubledDigestBucketRepairOptions().RemovedRowCheckRowsPerCycle, logger, metrics,
      cancellationToken);

  /// <summary>Runs one cycle: a slice of the walk bounded by <paramref name="checkRows"/>, a bounded give-back and rebuild, the
  /// report and the reading of what is left. Each slice of the walk logs its progress and gauges the groups left (#3237).</summary>
  /// <param name="connection">An open connection, not in a transaction: each call commits on its own.</param>
  /// <param name="quotedSchema">The schema the digests live in, quoted as an identifier.</param>
  /// <param name="groups">The most groups the give-back and the rebuild each take this cycle.</param>
  /// <param name="checkRows">The walk's budget: it checks groups until their removed rows and recorded events reach it, at
  /// least one group.</param>
  /// <param name="logger">Optional logger.</param>
  /// <param name="metrics">Optional metrics.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the cycle did and what is left.</returns>
  /// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:ALargeStore_IsWalkedInPassesSetByTheRowsItChecks_AndEachPassReportsWhatIsLeftAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkDriver.cs:AWalkAnotherInstanceHolds_ChecksNothing_AndLeavesTheGaugeUnknownAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkDriver.cs:TheRemovedRowDriver_RefusesABudgetBelowOneAsync</tests>
  public static async Task<RemovedRowGiveBackCycle> RunAsync(
      NpgsqlConnection connection, string quotedSchema, int groups, int checkRows, ILogger? logger, StreamIntegrityMetrics? metrics,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(quotedSchema);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(groups);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(checkRows);
    var log = logger ?? NullLogger.Instance;

    int visited;
    int found;
    long rowsChecked;
    long? groupsLeft;
    await using (var walk = new WhizbangNpgsqlCommand(
      $"SELECT visited, found, rows_checked, groups_left FROM {quotedSchema}.wh_check_removed_row_groups($1, NOW())", connection)) {
      walk.Parameters.AddWithValue(checkRows);
      await using var reader = await walk.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      visited = reader.GetInt32(0);
      found = reader.GetInt32(1);
      rowsChecked = reader.GetInt64(2);
      groupsLeft = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(3);
    }
    // Unknown only while another instance holds the walk, when this pass checked nothing and logs nothing.
    var left = groupsLeft ?? 0;
    if (visited > 0) {
      LogWalkProgress(log, visited, rowsChecked, found, left);
    }
    metrics?.UpdateRemovedRowCheckGroupsLeft(groupsLeft);

    var givenBack = 0;
    foreach (var group in await _groupsAsync(connection,
        $"SELECT outcome, origin_service_id, scope_tenant, event_type, events FROM {quotedSchema}.wh_give_back_unreturned_removed($1, NOW())",
        groups, cancellationToken).ConfigureAwait(false)) {
      metrics?.RemovedRowGiveBacks.Add(1, new KeyValuePair<string, object?>("outcome", group.Outcome));
      if (group.Outcome == GIVEN_BACK) {
        givenBack++;
        LogGivenBack(log, group.Events, group.Origin, group.Tenant, group.Type);
      } else if (group.Outcome == UNDECIDED) {
        LogUndecided(log, group.Events, group.Origin, group.Tenant, group.Type);
      }
    }

    var rebuilt = 0;
    foreach (var group in await _groupsAsync(connection,
        $"SELECT outcome, origin_service_id, scope_tenant, event_type, events FROM {quotedSchema}.wh_rebuild_removed_rows($1, NOW())",
        groups, cancellationToken).ConfigureAwait(false)) {
      metrics?.RemovedRowGiveBacks.Add(1, new KeyValuePair<string, object?>("outcome", group.Outcome));
      if (group.Outcome == REBUILT) {
        rebuilt++;
        LogRebuilt(log, group.Events, group.Origin, group.Tenant, group.Type);
      } else if (group.Outcome == REFUSED) {
        LogRebuildRefused(log, group.Origin, group.Tenant, group.Type);
      }
    }

    // Each finding is reported once: the row is marked reported as it is read.
    await using (var report = new WhizbangNpgsqlCommand(
      $"UPDATE {quotedSchema}.wh_removed_row_findings SET reported = true WHERE NOT reported " +
      "RETURNING shape, origin_service_id, scope_tenant, event_type, events, streams, candidate_epochs::text, unrecorded::text",
      connection)) {
      await using var reader = await report.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        LogFinding(log, reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4),
          reader.GetInt32(5), reader.GetString(6), reader.GetString(7));
      }
    }

    long heldLive;
    long unbalanced;
    await using (var counts = new WhizbangNpgsqlCommand(
      "SELECT COUNT(*) FILTER (WHERE shape = 'held-live'), COUNT(*) FILTER (WHERE shape = 'unbalanced') " +
      $"FROM {quotedSchema}.wh_removed_row_findings", connection)) {
      await using var reader = await counts.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      heldLive = reader.GetInt64(0);
      unbalanced = reader.GetInt64(1);
    }
    metrics?.UpdateRemovedRowFindings(heldLive, unbalanced);
    return new RemovedRowGiveBackCycle(visited, found, givenBack, rebuilt, heldLive, unbalanced) {
      RowsChecked = rowsChecked,
      GroupsLeft = groupsLeft,
    };
  }

  private static async Task<List<TakenGroup>> _groupsAsync(
      NpgsqlConnection connection, string sql, int groups, CancellationToken cancellationToken) {
    var taken = new List<TakenGroup>();
    await using var command = new WhizbangNpgsqlCommand(sql, connection);
    command.Parameters.AddWithValue(groups);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      taken.Add(new TakenGroup(reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4)));
    }
    return taken;
  }

  /// <summary>One group a part of the work took, as its row reads.</summary>
  private readonly record struct TakenGroup(string Outcome, Guid Origin, string Tenant, string Type, int Events);

  [LoggerMessage(EventId = 6, Level = LogLevel.Information,
    Message = "Removed-row audit: {Visited} group(s) checked this pass over {Rows} removed row(s) and recorded event(s), " +
              "{Found} with a removed count no event stands behind; {Left} group(s) left to check.")]
  private static partial void LogWalkProgress(ILogger logger, int visited, long rows, int found, long left);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Removed rows given back: origin {OriginServiceId}, tenant '{TenantScope}', type {EventType}. {Events} event(s) a " +
              "restore before migration 1255 left counted as removed while the store held them are no longer counted, each " +
              "taken out where its cut put it, decided by digest and verified.")]
  private static partial void LogGivenBack(ILogger logger, int events, Guid originServiceId, string tenantScope, string eventType);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Removed rows not decidable from the database: origin {OriginServiceId}, tenant '{TenantScope}', type {EventType}, " +
              "{Events} event(s) counted as removed while held. Queued for the rebuild of the group's removed rows from its archive.")]
  private static partial void LogUndecided(ILogger logger, int events, Guid originServiceId, string tenantScope, string eventType);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Removed rows rebuilt from the archive: origin {OriginServiceId}, tenant '{TenantScope}', type {EventType}. The " +
              "rows are what the archive holds, verified against the carried parts; {Events} event(s) held live are no longer " +
              "counted as removed.")]
  private static partial void LogRebuilt(ILogger logger, int events, Guid originServiceId, string tenantScope, string eventType);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "Removed rows not rebuilt: origin {OriginServiceId}, tenant '{TenantScope}', type {EventType}. What the archive " +
              "holds did not verify against the group's carried parts, so nothing was written; the reason is kept in " +
              "wh_removed_rebuilds.")]
  private static partial void LogRebuildRefused(ILogger logger, Guid originServiceId, string tenantScope, string eventType);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property (shape, group, counts, epochs).")]
  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "A removed count with no event behind it ({Shape}): origin {OriginServiceId}, tenant '{TenantScope}', type " +
              "{EventType}, {Events} event(s) over {Streams} stream(s). Candidate epochs {CandidateEpochs}; removed count no " +
              "placement record explains, per candidate epoch: {Unrecorded}. The seal cannot pass these epochs until the group " +
              "balances.")]
  private static partial void LogFinding(ILogger logger, string shape, Guid originServiceId, string tenantScope, string eventType,
    int events, int streams, string candidateEpochs, string unrecorded);
}
