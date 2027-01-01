// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// #3045: the events this side holds from an origin without its commit sequence that the continuity checkpoint counts and
/// no digest folds (ephemeral events: the checkpoint counts what was received, a digest leaves out what can be reaped). The
/// checkpoint's recount adds back the held events through the held fold, a digest, so without these it counted an
/// ephemeral event the origin's count includes short, and confirmed a complete window as a gap. Read only for a bucket
/// still short after the held fold, and never more than its deficit.
/// </summary>
/// <docs>resilience/stream-integrity#events-held-without-an-origin-sequence</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedCountedOutsideDigestsSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityCheckpointReceptorHeldOutsideDigestsTests.cs</tests>
internal static class UnsequencedCountedOutsideDigests {
  /// <summary>
  /// The held events of one (tenant, type) the checkpoint counts and no digest folds, reading at most
  /// <paramref name="limit"/> of them (<c>wh_unsequenced_received_counted_outside_digests</c>). Zero without a store
  /// connection or a positive limit. Finding one wakes the origin's parked position walk (migration 1301, #3029): the held
  /// set the walk parks on is the digests', which such an event never changes.
  /// </summary>
  /// <param name="services">The checkpoint's services.</param>
  /// <param name="originServiceId">The origin the events were received from.</param>
  /// <param name="tenantScope">The bucket's tenant (null when unscoped).</param>
  /// <param name="eventType">The bucket's stored event type.</param>
  /// <param name="limit">The most events to read: the deficit the count can still close.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The count, at most <paramref name="limit"/>.</returns>
  internal static async Task<int> CountAsync(
      IServiceProvider services, Guid originServiceId, string? tenantScope, string eventType, int limit,
      CancellationToken cancellationToken) {
    var database = services.GetService<PostgresArchiveConnection>();
    if (database is null || limit <= 0) {
      return 0;
    }
    var prefix = database.Schema is null ? string.Empty : "\"" + database.Schema.Replace("\"", "\"\"", StringComparison.Ordinal) + "\".";
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
#pragma warning disable S2077 // only the schema prefix is formatted in, quoted as an identifier; every value is bound
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {prefix}wh_unsequenced_received_counted_outside_digests($1, $2, $3, $4)", connection);
#pragma warning restore S2077
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)tenantScope ?? DBNull.Value });
    command.Parameters.AddWithValue(eventType);
    command.Parameters.AddWithValue(limit);
    return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }
}
