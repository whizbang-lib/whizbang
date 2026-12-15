// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// Stamps are archived with their data (#3028 D4 option a): when a stream's prefix, or the whole stream, is archived, the
/// stamps anchored in the archived history move beside the archive (<c>wh_collective_stamps_archive</c>), in the archive's
/// transaction, so the hot table holds only the stamps of hot history. Both archive stores call this right after
/// <c>wh_archive_stream</c> archived the stream; every read of a row's stamps reads both tables.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampArchiveTests.cs</tests>
internal static class CollectiveStampArchive {
  /// <summary>Moves <paramref name="streamId"/>'s stamps anchored in its archived history beside the archive.</summary>
  /// <param name="connection">The archive's connection.</param>
  /// <param name="transaction">The archive's transaction.</param>
  /// <param name="prefix">The schema prefix (<c>"schema".</c>), or empty for the search path.</param>
  /// <param name="streamId">The stream just archived.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many stamps moved.</returns>
  internal static async Task<long> MoveAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, string prefix, Guid streamId, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand($"SELECT {prefix}_wh_archive_collective_stamps($1)", connection, transaction);
    command.Parameters.AddWithValue(streamId);
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }
}
