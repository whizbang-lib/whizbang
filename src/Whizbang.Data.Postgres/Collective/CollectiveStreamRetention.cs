// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The collective-stream retention gate's reads and writes (#3028 D8, #3031), shared by the operator stream purge and both
/// archive stores: the applies that still need a collective's stream (<c>wh_collective_stream_dependents</c>), the loss
/// report a forced purge records, and the stamps a purged record takes with it.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs</tests>
internal static class CollectiveStreamRetention {
  /// <summary>The applies of the collectives stored on <paramref name="streams"/> that still need their payload.</summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="prefix">The schema prefix (<c>"schema".</c>), or empty for the search path.</param>
  /// <param name="streams">The streams.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The dependents, by stream and apply.</returns>
  internal static async Task<IReadOnlyList<CollectiveStreamDependent>> DependentsAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string prefix, IReadOnlyCollection<Guid> streams,
      CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT stream_id, apply_id, event_id, entry_key, tenant, holds_stamps, awaited, unfinished FROM {prefix}wh_collective_stream_dependents($1)",
      connection, transaction);
    command.Parameters.Add(new NpgsqlParameter { Value = streams.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    var dependents = new List<CollectiveStreamDependent>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      dependents.Add(new CollectiveStreamDependent(
        reader.GetGuid(0), reader.GetInt64(1), reader.GetGuid(2), reader.GetString(3),
        await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4),
        reader.GetBoolean(5), reader.GetBoolean(6), reader.GetBoolean(7)));
    }
    return dependents;
  }

  /// <summary>
  /// Records the loss report of a forced purge of <paramref name="streams"/> (or, in a dry run, counts it): one row per
  /// dependent apply, and <c>payload_lost_at</c> on its record.
  /// </summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The batch's transaction.</param>
  /// <param name="prefix">The schema prefix, or empty.</param>
  /// <param name="streams">The batch's streams.</param>
  /// <param name="request">The purge: who, why, its id and whether it is a dry run.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The losses recorded (or counted).</returns>
  internal static async Task<long> RecordLossesAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, string prefix, IReadOnlyList<Guid> streams,
      StreamPurgeRequest request, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {prefix}wh_record_collective_retention_losses($1, 'stream_purge', $2, $3, $4, $5)", connection, transaction);
    command.Parameters.Add(new NpgsqlParameter { Value = streams.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    command.Parameters.AddWithValue(request.PurgeId);
    command.Parameters.AddWithValue(request.RequestedBy);
    command.Parameters.AddWithValue(request.Reason);
    command.Parameters.AddWithValue(request.DryRun);
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>Deletes (or, in a dry run, counts) the stamps of the records of purged streams.</summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The batch's transaction.</param>
  /// <param name="prefix">The schema prefix, or empty.</param>
  /// <param name="streams">The batch's streams.</param>
  /// <param name="dryRun">Count and delete nothing.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The stamps deleted (or counted).</returns>
  internal static async Task<long> DeleteStampsAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, string prefix, IReadOnlyList<Guid> streams, bool dryRun,
      CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {prefix}wh_delete_collective_stamps_of_streams($1, $2)", connection, transaction);
    command.Parameters.Add(new NpgsqlParameter { Value = streams.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    command.Parameters.AddWithValue(dryRun);
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>The dependents, named one after another for a log line.</summary>
  /// <param name="dependents">The dependents.</param>
  /// <returns>The text.</returns>
  internal static string Describe(IEnumerable<CollectiveStreamDependent> dependents) => string.Join("; ", dependents);
}
