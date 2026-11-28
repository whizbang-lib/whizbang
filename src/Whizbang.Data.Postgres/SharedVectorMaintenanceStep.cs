// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>What one cycle of <see cref="SharedVectorMaintenanceStep"/> did.</summary>
/// <param name="Fields">The shared vector fields it visited.</param>
/// <param name="Batches">The reclaim batches it ran.</param>
/// <param name="VectorsScanned">The vector keys the batches read.</param>
/// <param name="VectorsReclaimed">The unreferenced vectors it deleted.</param>
/// <param name="RowsConverted">The rows of fields turned shared over inline rows it moved into their vector tables.</param>
/// <docs>fundamentals/perspectives/vector-fields#reclaiming-shared-vectors</docs>
/// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
public readonly record struct SharedVectorMaintenanceResult(
  int Fields, int Batches, long VectorsScanned, long VectorsReclaimed, long RowsConverted = 0);

/// <summary>
/// The maintenance work of <c>[VectorField(Shared = true)]</c> fields: each cycle first moves the inline rows of every
/// field turned shared over rows into its vector table (#2631, migration 772's <c>wh_convert_shared_vectors</c>), then
/// walks every shared field's vector table in batches and deletes the vectors no row references any more (#2630,
/// migration 771's <c>wh_reclaim_shared_vectors</c>). Both resume where the last cycle stopped, under one batch limit, and
/// a vector a writer holds is kept.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#reclaiming-shared-vectors</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorReclaimSqlTests.cs:TheMaintenanceStep_SweepsEverySharedField_UntilEachWalkFinishesAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed partial class SharedVectorMaintenanceStep : IMaintenanceStep {
  /// <summary>The vector keys one reclaim batch reads.</summary>
  public const int BATCH_SIZE = 1000;

  /// <summary>The reclaim batches one cycle runs at most, across every field.</summary>
  public const int MAX_BATCHES_PER_CYCLE = 20;

  private readonly ILogger _logger;
  private readonly int _batchSize;
  private readonly int _maxBatches;

  /// <summary>The step with its default batch size and limit.</summary>
  /// <param name="logger">Where a cycle that reclaimed something is reported.</param>
  public SharedVectorMaintenanceStep(ILogger<SharedVectorMaintenanceStep> logger) : this(logger, BATCH_SIZE, MAX_BATCHES_PER_CYCLE) { }

  internal SharedVectorMaintenanceStep(ILogger logger, int batchSize, int maxBatches) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
    _batchSize = batchSize;
    _maxBatches = maxBatches;
  }

  /// <summary>The step, as both drivers register it.</summary>
  /// <param name="services">Where the logger is resolved from.</param>
  public static SharedVectorMaintenanceStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new SharedVectorMaintenanceStep(
      services.GetService<ILogger<SharedVectorMaintenanceStep>>() ?? NullLogger<SharedVectorMaintenanceStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "shared-vectors";

  /// <inheritdoc />
  public async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) =>
    await RunOnceAsync(services, cancellationToken).ConfigureAwait(false);

  /// <summary>One cycle: each shared field's reclaim walk, batch by batch, until it finishes or the cycle's limit.</summary>
  /// <param name="services">Where the database connection is resolved from.</param>
  /// <param name="cancellationToken">Cancels the cycle between batches.</param>
  public async Task<SharedVectorMaintenanceResult> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var database = services.GetRequiredService<PostgresArchiveConnection>();
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    var fields = await _fieldsAsync(database, prefix, cancellationToken).ConfigureAwait(false);
    var batches = 0;
    long scanned = 0;
    long reclaimed = 0;
    long converted = 0;
    foreach (var (table, column, _) in fields.Where(f => f.State == CONVERTING_IN)) {
      var done = false;
      while (!done && batches < _maxBatches) {
        await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
        var (rows, finished) = await SharedVectorConversion.BatchAsync(
          connection, database.Schema, table, column, _batchSize, connection.CommandTimeout, cancellationToken).ConfigureAwait(false);
        converted += rows;
        done = finished;
        batches++;
      }
    }
    foreach (var (table, column, _) in fields) {
      var finished = false;
      while (!finished && batches < _maxBatches) {
        await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
          $"SELECT vectors_scanned, vectors_deleted, finished FROM {prefix}wh_reclaim_shared_vectors($1, $2, $3)", connection);
        command.Parameters.AddWithValue(table);
        command.Parameters.AddWithValue(column);
        command.Parameters.AddWithValue(_batchSize);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        scanned += reader.GetInt64(0);
        reclaimed += reader.GetInt64(1);
        finished = reader.GetBoolean(2);
        batches++;
      }
    }
    if (reclaimed > 0 || converted > 0) {
      LogMaintained(_logger, converted, reclaimed, scanned, fields.Count);
    }
    return new SharedVectorMaintenanceResult(fields.Count, batches, scanned, reclaimed, converted);
  }

  private const string CONVERTING_IN = "converting_in";

  private static async Task<List<(string Table, string Column, string State)>> _fieldsAsync(
      PostgresArchiveConnection database, string prefix, CancellationToken cancellationToken) {
    var fields = new List<(string, string, string)>();
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand(
      $"SELECT table_name, column_name, state FROM {prefix}wh_shared_vector_fields ORDER BY table_name, column_name", connection);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      fields.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
    }
    return fields;
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Moved {Converted} inline rows into vector tables and reclaimed {Reclaimed} unreferenced shared vectors ({Scanned} read) across {Fields} shared vector fields")]
  private static partial void LogMaintained(ILogger logger, long converted, long reclaimed, long scanned, int fields);
}
