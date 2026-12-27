// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Recomputes the stored partition numbers in bounded batches (<c>wh_recompute_partition_batch</c>, migration 1713,
/// #3004), each a transaction of its own, so a change of the partition count never holds every pending row at once. Shared
/// by both coordinators.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:Recompute_ThroughTheCoordinator_RenumbersEveryTableInBatches_AndCountsEachRowOnceAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperHolderReleaseTests.cs:Recompute_ThroughTheCoordinator_RenumbersEveryTableInBatchesAsync</tests>
internal static class PartitionRecompute {
  /// <summary>The function that recomputes one batch.</summary>
  public const string FUNCTION_NAME = "wh_recompute_partition_batch";

  /// <summary>Recomputes every table, in the work tables' canonical order.</summary>
  /// <param name="connection">An open connection to the service's database, outside any caller transaction.</param>
  /// <param name="functionName">The function, qualified with the service's schema when it has one.</param>
  /// <param name="partitionCount">The partition count the service runs under.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>How many rows of each table were renumbered.</returns>
  public static async Task<PartitionRecomputeResult> RunAsync(
      NpgsqlConnection connection, string functionName, int partitionCount, CancellationToken cancellationToken) {
    var outbox = await _tableAsync(connection, functionName, partitionCount, "wh_outbox", cancellationToken).ConfigureAwait(false);
    var inbox = await _tableAsync(connection, functionName, partitionCount, "wh_inbox_state", cancellationToken).ConfigureAwait(false);
    var streams = await _tableAsync(connection, functionName, partitionCount, "wh_active_streams", cancellationToken).ConfigureAwait(false);
    return new PartitionRecomputeResult {
      OutboxRowsRecomputed = outbox,
      InboxRowsRecomputed = inbox,
      ActiveStreamsRowsRecomputed = streams
    };
  }

  // One table, batch after batch, each going on from the stream the last one stopped at.
  private static async Task<long> _tableAsync(
      NpgsqlConnection connection, string functionName, int partitionCount, string table, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand($"SELECT rows_recomputed, next_stream FROM {functionName}($1, $2, $3)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = partitionCount });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = table });
    var from = new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = DBNull.Value };
    command.Parameters.Add(from);
    var total = 0L;
    do {
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      total += reader.GetInt64(0);
      from.Value = reader.GetValue(1);
    } while (from.Value is not DBNull);
    return total;
  }
}
