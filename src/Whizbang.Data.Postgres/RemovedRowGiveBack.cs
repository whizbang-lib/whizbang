// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Runtime.ExceptionServices;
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
/// Drives the removed-row work that follows the doubled-bucket repair (#3074, migrations 1319, 1320 and 1660): one pass of the
/// walk that checks every (lane, tenant, type) group once for a removed count with no event behind it
/// (<c>wh_check_next_removed_row_group</c>, a group per statement), the give-back of the events the bucket repair recorded, decided by digest and
/// verified (<c>wh_give_back_unreturned_removed</c>), and the rebuild from the archive of a group the give-back cannot decide
/// (<c>wh_rebuild_removed_rows</c>), each bounded and committing on its own.
/// </summary>
/// <remarks>
/// <para>
/// #3312: each group the walk checks is saved with the walk's cursor in a statement of its own, so a pass keeps what it did
/// whatever a group costs. A pass starts no further group once its budget of rows or of time is spent. A walk that fails is
/// logged at Warning and does not skip the give-back, the rebuild or the report: they run, and then the failure is thrown, so
/// the maintenance worker counts the step as failed. A group whose check runs out of time (the connection's command timeout,
/// or the server's) as the first of a pass had the whole of it to itself, so the walk sets it aside
/// (<c>wh_set_aside_removed_row_group</c>), reports it by name as not checked, and goes on behind it next pass. One that runs
/// out later in a pass is tried first in the next.
/// </para>
/// <para>
/// The walk visits every group once and is then done, so a pass that finds it done laps over the groups still recorded as not
/// checked instead (<c>wh_next_unchecked_removed_row_group</c>), within the same time bound: each lap tries each of them once.
/// A try that runs out of time again is logged at Information, does not fail the step and does not hold back the next group;
/// one that finishes replaces the finding, which is reported as any other.
/// </para>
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
  private const string UNCHECKED = "unchecked";

  /// <summary>Runs one cycle: a pass of the walk, a bounded give-back and rebuild, the report and the reading of what is left.
  /// The walk's budgets are the defaults of <see cref="DoubledDigestBucketRepairOptions"/>.</summary>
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
    RunAsync(connection, quotedSchema, new DoubledDigestBucketRepairOptions { GroupsPerCycle = groups }, TimeProvider.System, logger,
      metrics, cancellationToken);

  /// <summary>Runs one cycle: a pass of the walk bounded by <paramref name="checkRows"/> and the default of
  /// <see cref="DoubledDigestBucketRepairOptions.RemovedRowCheckMaxDuration"/>, a bounded give-back and rebuild, the report and
  /// the reading of what is left.</summary>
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
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkDriver.cs:AWalkAnotherInstanceHolds_ChecksNothing_AndLeavesTheGaugeUnknownAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkDriver.cs:TheRemovedRowDriver_RefusesABudgetBelowOneAsync</tests>
  public static Task<RemovedRowGiveBackCycle> RunAsync(
      NpgsqlConnection connection, string quotedSchema, int groups, int checkRows, ILogger? logger, StreamIntegrityMetrics? metrics,
      CancellationToken cancellationToken) =>
    RunAsync(connection, quotedSchema,
      new DoubledDigestBucketRepairOptions { GroupsPerCycle = groups, RemovedRowCheckRowsPerCycle = checkRows }, TimeProvider.System,
      logger, metrics, cancellationToken);

  /// <summary>
  /// Runs one cycle: a pass of the walk bounded by <see cref="DoubledDigestBucketRepairOptions.RemovedRowCheckRowsPerCycle"/>
  /// and <see cref="DoubledDigestBucketRepairOptions.RemovedRowCheckMaxDuration"/> (at least one group), a give-back and a
  /// rebuild of at most <see cref="DoubledDigestBucketRepairOptions.GroupsPerCycle"/> groups each, the report and the reading of
  /// what is left. Each pass of the walk logs its progress and gauges the groups left (#3237). A walk that fails is thrown
  /// after the rest of the cycle ran (#3312).
  /// </summary>
  /// <param name="connection">An open connection, not in a transaction: each call commits on its own. Opened again when the
  /// walk lost it.</param>
  /// <param name="quotedSchema">The schema the digests live in, quoted as an identifier.</param>
  /// <param name="options">The cycle's bounds.</param>
  /// <param name="clock">The clock the walk's time bound is measured on.</param>
  /// <param name="logger">Optional logger.</param>
  /// <param name="metrics">Optional metrics.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the cycle did and what is left.</returns>
  /// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:ALargeStore_IsWalkedInPassesSetByTheRowsItChecks_AndEachPassReportsWhatIsLeftAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:AGroupThatRunsOutOfTime_LosesNoProgress_AndCannotHoldTheWalkInPlaceAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:AGroupThatOutrunsTheCommandTimeout_IsSetAsideAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:APass_StartsNoFurtherGroup_OnceItHasRunForItsTimeBound_AndTheNextGoesOnFromThereAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:AWalkThatFails_StillGivesBackAndRebuilds_AndThenFailsTheStepAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:AWalkThatLosesItsConnection_StillGivesBackAndRebuildsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkRetry.cs:AGroupSetAside_IsCheckedOnTheNextLap_OnceItsCheckFinishesInTimeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkRetry.cs:AGroupThatStaysTooSlow_IsTriedOncePerLap_WithoutAnotherWarning_OrAFailedStepAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:AWalkCanceledInAGroup_StopsTheCycleAsync</tests>
  public static async Task<RemovedRowGiveBackCycle> RunAsync(
      NpgsqlConnection connection, string quotedSchema, DoubledDigestBucketRepairOptions options, TimeProvider clock, ILogger? logger,
      StreamIntegrityMetrics? metrics, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(quotedSchema);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(clock);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.GroupsPerCycle);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.RemovedRowCheckRowsPerCycle);
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.RemovedRowCheckMaxDuration, TimeSpan.Zero);
    var log = logger ?? NullLogger.Instance;

    var walk = new WalkPass();
    var failure = await _walkAsync(connection, quotedSchema, options, clock, walk, log, cancellationToken).ConfigureAwait(false);
    // Unknown only while another instance holds the walk, when this pass checked nothing and logs nothing.
    var visited = walk is { Held: true, Checked: 0 } ? -1 : walk.Checked;
    long? groupsLeft = null;
    if (visited >= 0) {
      var left = (long)(await _scalarAsync(connection, $"SELECT {quotedSchema}.wh_removed_row_groups_left()", cancellationToken).ConfigureAwait(false))!;
      groupsLeft = left;
      if (visited > 0) {
        LogWalkProgress(log, visited, walk.Rows, walk.Found, left);
      }
    }
    metrics?.UpdateRemovedRowCheckGroupsLeft(groupsLeft);

    var givenBack = await _giveBackAsync(connection, quotedSchema, options.GroupsPerCycle, log, metrics, cancellationToken).ConfigureAwait(false);
    var rebuilt = await _rebuildAsync(connection, quotedSchema, options.GroupsPerCycle, log, metrics, cancellationToken).ConfigureAwait(false);
    var (heldLive, unbalanced) = await _reportAsync(connection, quotedSchema, log, cancellationToken).ConfigureAwait(false);
    metrics?.UpdateRemovedRowFindings(heldLive, unbalanced);
    // #3312: the rest of the cycle ran; the step still fails, so the walk's failure is logged and counted by its worker.
    failure?.Throw();
    return new RemovedRowGiveBackCycle(visited, walk.Found, givenBack, rebuilt, heldLive, unbalanced) {
      RowsChecked = walk.Rows,
      GroupsLeft = groupsLeft,
    };
  }

  /// <summary>
  /// #3312: one pass of the walk. Answers the walk's failure instead of throwing it, with the connection open for the work
  /// that follows and, when the first group of the pass ran out of time, that group set aside.
  /// </summary>
  private static async Task<ExceptionDispatchInfo?> _walkAsync(
      NpgsqlConnection connection, string quotedSchema, DoubledDigestBucketRepairOptions options, TimeProvider clock, WalkPass pass,
      ILogger log, CancellationToken cancellationToken) {
    var cursor = await _scalarAsync(connection,
      $"SELECT COALESCE((SELECT setting_value FROM {quotedSchema}.wh_settings WHERE setting_key = 'removed_row_check_cursor'), '[]')",
      cancellationToken).ConfigureAwait(false);
    try {
      var started = clock.GetTimestamp();
      bool withinTime() => clock.GetElapsedTime(started) < options.RemovedRowCheckMaxDuration;
      await _checkGroupsAsync(connection, quotedSchema, options.RemovedRowCheckRowsPerCycle, withinTime, pass, cancellationToken).ConfigureAwait(false);
      if (pass is { Held: false, Checked: 0 }) {
        await _retryUncheckedAsync(connection, quotedSchema, withinTime, log, cancellationToken).ConfigureAwait(false);
      }
      return null;
    } catch (Exception failure) when (failure is not OperationCanceledException) {
      LogWalkFailed(log, failure, pass.Checked);
      await _reopenAsync(connection, cancellationToken).ConfigureAwait(false);
      if (pass.Checked == 0 && _ranOutOfTime(failure)) {
        await using var setAside = new WhizbangNpgsqlCommand($"SELECT 1 FROM {quotedSchema}.wh_set_aside_removed_row_group($1, NOW())", connection);
        setAside.Parameters.AddWithValue(cursor!);
        _ = await setAside.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
      }
      return ExceptionDispatchInfo.Capture(failure);
    }
  }

  // A group per statement, each saving the cursor with it, until the walk is done, another instance holds it, or the pass's
  // rows or time are spent.
  private static async Task _checkGroupsAsync(
      NpgsqlConnection connection, string quotedSchema, int rows, Func<bool> withinTime, WalkPass pass, CancellationToken cancellationToken) {
    do {
      await using var check = new WhizbangNpgsqlCommand(
        $"SELECT visited, shape, rows_checked FROM {quotedSchema}.wh_check_next_removed_row_group(NOW())", connection);
      await using var reader = await check.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      var visited = reader.GetInt32(0);
      if (visited <= 0) {
        pass.Held = visited < 0;
        return;
      }
      pass.Checked++;
      pass.Found += reader.GetString(1) == "none" ? 0 : 1;
      pass.Rows += reader.GetInt64(2);
    } while (pass.Rows < rows && withinTime());
  }

  /// <summary>
  /// #3312: the lap over the groups recorded as not checked, once the walk is done: each taken from the lap's cursor, which
  /// moves past it first, then checked, until the lap ends or the pass's time is spent. A try that runs out of time
  /// leaves the group for the next lap.
  /// </summary>
  private static async Task _retryUncheckedAsync(
      NpgsqlConnection connection, string quotedSchema, Func<bool> withinTime, ILogger log, CancellationToken cancellationToken) {
    do {
      if (await _nextUncheckedAsync(connection, quotedSchema, cancellationToken).ConfigureAwait(false) is not { } group) {
        return;
      }
      try {
        await using var check = new WhizbangNpgsqlCommand(
          $"SELECT shape FROM {quotedSchema}.wh_check_removed_row_group($1, $2, $3, NOW())", connection);
        check.Parameters.AddWithValue(group.Origin);
        check.Parameters.AddWithValue(group.Tenant);
        check.Parameters.AddWithValue(group.Type);
        var shape = (string)(await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        LogRetried(log, group.Origin, group.Tenant, group.Type, shape);
      } catch (NpgsqlException failure) when (_ranOutOfTime(failure)) {
        LogStillUnchecked(log, failure, group.Origin, group.Tenant, group.Type);
        await _reopenAsync(connection, cancellationToken).ConfigureAwait(false);
      }
    } while (withinTime());
  }

  private static async Task<(Guid Origin, string Tenant, string Type)?> _nextUncheckedAsync(
      NpgsqlConnection connection, string quotedSchema, CancellationToken cancellationToken) {
    await using var next = new WhizbangNpgsqlCommand(
      $"SELECT origin_service_id, scope_tenant, event_type FROM {quotedSchema}.wh_next_unchecked_removed_row_group()", connection);
    await using var reader = await next.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
      ? (reader.GetGuid(0), reader.GetString(1), reader.GetString(2))
      : null;
  }

  // A statement that failed may have taken its connection with it; what follows needs it open.
  private static async Task _reopenAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    if (connection.State != ConnectionState.Open) {
      await connection.CloseAsync().ConfigureAwait(false);
      await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
    }
  }

  // The connection's command timeout, or a statement the server canceled at its own.
  private static bool _ranOutOfTime(Exception failure) =>
    failure is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } || failure.InnerException is TimeoutException;

  private static async Task<object?> _scalarAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(sql, connection);
    return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
  }

  private static async Task<int> _giveBackAsync(
      NpgsqlConnection connection, string quotedSchema, int groups, ILogger log, StreamIntegrityMetrics? metrics,
      CancellationToken cancellationToken) {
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
    return givenBack;
  }

  private static async Task<int> _rebuildAsync(
      NpgsqlConnection connection, string quotedSchema, int groups, ILogger log, StreamIntegrityMetrics? metrics,
      CancellationToken cancellationToken) {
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
    return rebuilt;
  }

  // The findings not reported yet, each logged once, and the findings left by shape.
  private static async Task<(long HeldLive, long Unbalanced)> _reportAsync(
      NpgsqlConnection connection, string quotedSchema, ILogger log, CancellationToken cancellationToken) {
    // Each finding is reported once: the row is marked reported as it is read.
    await using (var report = new WhizbangNpgsqlCommand(
      $"UPDATE {quotedSchema}.wh_removed_row_findings SET reported = true WHERE NOT reported " +
      "RETURNING shape, origin_service_id, scope_tenant, event_type, events, streams, candidate_epochs::text, unrecorded::text",
      connection)) {
      await using var reader = await report.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        if (reader.GetString(0) == UNCHECKED) {
          LogUnchecked(log, reader.GetGuid(1), reader.GetString(2), reader.GetString(3));
          continue;
        }
        LogFinding(log, reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4),
          reader.GetInt32(5), reader.GetString(6), reader.GetString(7));
      }
    }

    await using var counts = new WhizbangNpgsqlCommand(
      "SELECT COUNT(*) FILTER (WHERE shape = 'held-live'), COUNT(*) FILTER (WHERE shape = 'unbalanced') " +
      $"FROM {quotedSchema}.wh_removed_row_findings", connection);
    await using var left = await counts.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    _ = await left.ReadAsync(cancellationToken).ConfigureAwait(false);
    return (left.GetInt64(0), left.GetInt64(1));
  }

  /// <summary>What one pass of the walk did so far; kept when a group of it fails.</summary>
  private sealed class WalkPass {
    /// <summary>The groups checked.</summary>
    public int Checked { get; set; }

    /// <summary>Of them, those with a removed count no event stands behind.</summary>
    public int Found { get; set; }

    /// <summary>Their removed rows and recorded events.</summary>
    public long Rows { get; set; }

    /// <summary>Whether another instance held the walk's cursor.</summary>
    public bool Held { get; set; }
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

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "Removed-row audit: the walk failed after {Visited} group(s) this pass, whose progress is kept. The give-back and " +
              "the rebuild still run; the next pass goes on from the group it failed on, or behind it when that group ran out of " +
              "time with the pass to itself.")]
  private static partial void LogWalkFailed(ILogger logger, Exception exception, int visited);

  [LoggerMessage(EventId = 8, Level = LogLevel.Warning,
    Message = "Removed rows not checked: origin {OriginServiceId}, tenant '{TenantScope}', type {EventType}. The check of the " +
              "group did not finish within the command timeout, so the walk went on without it. Whether its removed counts have " +
              "events behind them is not known; it is kept in wh_removed_row_findings with the shape unchecked, and once the walk " +
              "is done each lap over the unchecked groups tries it again.")]
  private static partial void LogUnchecked(ILogger logger, Guid originServiceId, string tenantScope, string eventType);

  [LoggerMessage(EventId = 9, Level = LogLevel.Information,
    Message = "Removed rows still not checked: origin {OriginServiceId}, tenant '{TenantScope}', type {EventType}. The check ran " +
              "out of time again; the group stays unchecked and is tried once more on the next lap.")]
  private static partial void LogStillUnchecked(ILogger logger, Exception exception, Guid originServiceId, string tenantScope, string eventType);

  [LoggerMessage(EventId = 10, Level = LogLevel.Information,
    Message = "Removed rows checked on a later try: origin {OriginServiceId}, tenant '{TenantScope}', type {EventType}, found {Shape}.")]
  private static partial void LogRetried(ILogger logger, Guid originServiceId, string tenantScope, string eventType, string shape);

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
