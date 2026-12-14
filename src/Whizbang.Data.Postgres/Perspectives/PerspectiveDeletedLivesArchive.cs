// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>What one cycle of the deleted-lives archive step did (#3063).</summary>
/// <param name="Moved">The deleted records moved out of their tables into the archive.</param>
/// <param name="Budget">The most the cycle could move.</param>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheStep_UnderArchiveSeparately_MovesWithinItsBudget_AndSaysWhenItIsDrainingAsync</tests>
public sealed record PerspectiveDeletedLivesArchiveCycle(int Moved, int Budget) {
  /// <summary>Whether the cycle spent its budget, so more may be waiting for the next one.</summary>
  public bool Draining => Moved >= Budget;

  /// <summary>The cycle as the maintenance report words a bounded step: <c>ok</c>, or <c>ok (draining: ...)</c>.</summary>
  public string Status => Draining
    ? string.Create(CultureInfo.InvariantCulture, $"ok (draining: the cycle's budget of {Budget} deleted record(s) was reached)")
    : "ok";
}

/// <summary>
/// The maintenance step that archives deleted perspective records apart from their stream (#3063): for each of this
/// service's perspective tables whose model resolves to <see cref="DeletedLivesRetention.ArchiveSeparately"/> (its
/// <see cref="DeletedLivesAttribute"/>, else the consumer's <see cref="PerspectiveSoftDeleteOptions"/>), the deleted
/// records older than its window move into <c>wh_perspective_archived_lives</c>, within one budget per cycle.
/// </summary>
/// <remarks>
/// <para>
/// Before it scans a table the step builds, concurrently (<see cref="ConcurrentIndexBuild"/>), the table's partial index
/// of its deleted records by when they were deleted (<c>&lt;table&gt;_deleted_at</c>), the index the mover's scan reads,
/// so a table of many live records is scanned through its few deleted ones only. A valid index costs one catalog read a
/// cycle. A table whose index is not valid (a build in progress elsewhere, or one that failed and is retried next cycle)
/// is not scanned that cycle, and a table with no life columns is neither indexed nor scanned. Only the tables the step
/// archives get the index: no other path reads it.
/// </para>
/// <para>
/// The tables are this service's rows of <c>wh_perspective_registry</c>: another service's model resolves to its own
/// declaration, which only that service has. Each table's model is found by the type name the registry stores, so no
/// type is loaded.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs</tests>
public sealed partial class PerspectiveDeletedLivesArchiveStep : IMaintenanceStep {
  /// <summary>The most deleted records one cycle moves, across every table.</summary>
  public const int BUDGET_PER_CYCLE = 5000;

  private static readonly KeyValuePair<string, object?> _drainingTag = new("outcome", "draining");
  private static readonly KeyValuePair<string, object?> _doneTag = new("outcome", "done");

  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs each cycle that moved something.</param>
  public PerspectiveDeletedLivesArchiveStep(ILogger<PerspectiveDeletedLivesArchiveStep> logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheStep_RunsForTheServicesThisHostRegisteredAsync</tests>
  public static PerspectiveDeletedLivesArchiveStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new PerspectiveDeletedLivesArchiveStep(
      services.GetService<ILogger<PerspectiveDeletedLivesArchiveStep>>() ?? NullLogger<PerspectiveDeletedLivesArchiveStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "perspective-deleted-lives-archive";

  /// <inheritdoc />
  /// <remarks>Archives the tables of every service this host registered perspectives under, within
  /// <see cref="BUDGET_PER_CYCLE"/>.</remarks>
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await ArchiveAsync(
      context.Services, [.. PerspectiveRegistryPayloads.Registered.Select(static p => p.ServiceName)], BUDGET_PER_CYCLE,
      context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs one cycle over the tables <paramref name="serviceNames"/> registered, and says what it did.</summary>
  /// <param name="services">The services: the database through <see cref="PostgresArchiveConnection"/>, and the
  /// consumer's <see cref="PerspectiveSoftDeleteOptions"/>.</param>
  /// <param name="serviceNames">The services whose tables are this host's.</param>
  /// <param name="budget">The most deleted records the cycle moves, across every table.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>What the cycle moved, and whether it spent its budget, which it also counts on
  /// <see cref="PerspectiveMetrics.DeletedLivesArchiveCycles"/>.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheStep_CountsEachCycle_ByWhetherItWasDrainingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheStep_UnderArchiveSeparately_MovesWithinItsBudget_AndSaysWhenItIsDrainingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheStep_UnderKeepUntilStreamArchived_MovesNothing_AndAnotherServicesTablesAreNotItsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheStep_APerspectivesDeclaration_OutranksTheConsumersDefaultAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheStep_BuildsThePartialIndexOfDeletedRecords_AndTheMoversScanReadsIt_NeverTheLiveRecordsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheStep_ATableWithNoLives_GetsNoIndex_AndOneWhoseIndexCannotBeBuilt_IsNotScannedAsync</tests>
  public async Task<PerspectiveDeletedLivesArchiveCycle> ArchiveAsync(
      IServiceProvider services, IReadOnlyCollection<string> serviceNames, int budget, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(serviceNames);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
    var options = services.GetService<IOptions<PerspectiveSoftDeleteOptions>>()?.Value ?? new PerspectiveSoftDeleteOptions();
    var moved = 0;
    if (serviceNames.Count > 0) {
      var database = PostgresArchiveConnection.For(services);
      var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
      await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
      var schema = database.Schema ?? await _currentSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
      foreach (var (table, archiveAfter) in await _archivedTablesAsync(connection, prefix, serviceNames, options, cancellationToken).ConfigureAwait(false)) {
        if (moved >= budget) {
          break;
        }
        if (await _scanIsBoundedAsync(connection, schema, prefix, table, cancellationToken).ConfigureAwait(false)) {
          moved += await _moveAsync(connection, prefix, table, archiveAfter, budget - moved, cancellationToken).ConfigureAwait(false);
        }
      }
    }
    var cycle = new PerspectiveDeletedLivesArchiveCycle(moved, budget);
    LogCycle(_logger, cycle.Moved, cycle.Status);
    services.GetService<PerspectiveMetrics>()?.DeletedLivesArchiveCycles.Add(1, cycle.Draining ? _drainingTag : _doneTag);
    return cycle;
  }

  /// <summary>
  /// The partial index of <paramref name="table"/>'s deleted records by when they were deleted (#3063): the predicate the
  /// mover's scan names (<c>_wh_archive_deleted_lives_statement</c>), so the scan reads the deleted records only.
  /// </summary>
  /// <param name="table">The perspective table, unqualified.</param>
  /// <returns>The index, named within PostgreSQL's identifier limit.</returns>
  internal static ConcurrentIndexDefinition DeletedIndex(string table) => new(
    table, PerspectiveLifeKeyMigration.WithinLimit(table + "_deleted_at"), "(deleted_at)",
    $"deleted_id <> {PerspectiveLifeKeys.LiveKeyLiteral}",
    "#3063: a table's deleted records by when they were deleted, which the deleted-lives archive step's scan reads. Built concurrently by that step.");

  // Whether the mover's scan of the table reads its index of deleted records: a table with life columns, whose index is
  // valid or has just been built. A table with none keeps no deleted records and is neither indexed nor scanned.
  private async Task<bool> _scanIsBoundedAsync(
      NpgsqlConnection connection, string schema, string prefix, string table, CancellationToken cancellationToken) {
    if (await PerspectiveLifeKeys.ReadShapeAsync(connection, null, prefix + SqlText.Identifier(table), cancellationToken).ConfigureAwait(false)
        == PerspectiveLifeKeyShape.NoLives) {
      return false;
    }
    var outcome = await ConcurrentIndexBuild.EnsureAsync(
      connection, schema, DeletedIndex(table), commandTimeoutSeconds: 0, _logger, cancellationToken).ConfigureAwait(false);
    return outcome is ConcurrentIndexOutcome.Built or ConcurrentIndexOutcome.AlreadyValid;
  }

  private static async Task<string> _currentSchemaAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand("SELECT current_schema()", connection);
    return (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // This service's tables whose model resolves to ArchiveSeparately, each with its window, in table order.
  private static async Task<List<(string Table, TimeSpan ArchiveAfter)>> _archivedTablesAsync(
      NpgsqlConnection connection, string prefix, IReadOnlyCollection<string> serviceNames, PerspectiveSoftDeleteOptions options,
      CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT clr_type_name, table_name FROM {prefix}wh_perspective_registry WHERE service_name = ANY($1) ORDER BY table_name",
      connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = serviceNames.ToArray() });
    var tables = new List<(string, TimeSpan)>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var (retention, archiveAfter) = PerspectiveSoftDeleteRetention.Resolve(reader.GetString(0), options);
      if (retention == DeletedLivesRetention.ArchiveSeparately) {
        tables.Add((PerspectiveStoreNames.Of(reader.GetString(1)), archiveAfter));
      }
    }
    return tables;
  }

  private static async Task<int> _moveAsync(
      NpgsqlConnection connection, string prefix, string table, TimeSpan archiveAfter, int limit, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand($"SELECT {prefix}wh_archive_deleted_lives($1, $2, $3)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = table });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Interval, Value = archiveAfter });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = limit });
    return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Deleted perspective records archived apart from their stream: {Moved}, {Status}")]
  static partial void LogCycle(ILogger logger, int moved, string status);
}
