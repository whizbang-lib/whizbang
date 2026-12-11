// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;

namespace Whizbang.Data.Postgres;

/// <summary>
/// #3044: a stream start neither the upgrade nor the origin could settle: the stream is held from above version 1, no cut
/// recorded why, and its origin no longer holds its first versions either (or cannot say). Listed for an operator by
/// <see cref="PostgresStreamStartSettler.ListUnsettledAsync"/>.
/// </summary>
/// <param name="StreamId">The stream.</param>
/// <param name="OriginServiceId">The origin asked about it.</param>
/// <param name="LowestVersion">The lowest version held when the question was opened.</param>
/// <param name="MarkedAt">When the question was opened.</param>
/// <param name="AskedAt">When the origin was last asked; null when never.</param>
/// <param name="UnsettledReason"><c>origin_lacks_it_too</c> or <c>origin_cannot_answer</c>; null before an answer.</param>
/// <param name="ReportedAt">When it was reported; null before an answer.</param>
/// <docs>operations/infrastructure/settling-stream-starts</docs>
public sealed record UnsettledStreamStart(
  Guid StreamId, Guid? OriginServiceId, long? LowestVersion, DateTimeOffset MarkedAt, DateTimeOffset? AskedAt,
  string? UnsettledReason, DateTimeOffset? ReportedAt);

/// <summary>
/// #3044: the operator's side of a stream start (<c>whizbang streams settle-start</c> and
/// <c>whizbang streams unsettled-starts</c>): lists the starts still open, and records an operator's decision through the
/// same function the upgrade and the origin's answers record theirs (<c>wh_settle_stream_start</c>, migration 1263).
/// </summary>
/// <docs>operations/infrastructure/settling-stream-starts</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamStartSettlerTests.cs</tests>
public static class PostgresStreamStartSettler {
  /// <summary>
  /// Records an operator's decision about a stream's start: truncated through <paramref name="truncatedThrough"/>, or not
  /// truncated (0), in which case repair is asked again for what the stream lost. The floor is set exactly.
  /// </summary>
  /// <param name="connection">An open connection to the service's database.</param>
  /// <param name="schema">The schema, unquoted; null uses the connection's search path.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="truncatedThrough">The last version a cut removed; 0 when the stream was not truncated.</param>
  /// <param name="reason">Why, with who decided, recorded on the stream's start.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the function answered: <c>settled</c>.</returns>
  /// <docs>operations/infrastructure/settling-stream-starts</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamStartSettlerTests.cs:Settle_RecordsTheOperatorsFloor_AndTheListNoLongerNamesTheStreamAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamStartSettlerTests.cs:Settle_ANegativeFloorOrNoReason_IsRefusedBeforeTheDatabaseAsync</tests>
  public static async Task<string> SettleAsync(
      NpgsqlConnection connection, string? schema, Guid streamId, long truncatedThrough, string reason,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    ArgumentOutOfRangeException.ThrowIfNegative(truncatedThrough);
    await using var settle = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix(schema)}wh_settle_stream_start($1, $2, 'operator', $3, NOW())", connection);
    settle.Parameters.Add(new NpgsqlParameter { Value = streamId, NpgsqlDbType = NpgsqlDbType.Uuid });
    settle.Parameters.Add(new NpgsqlParameter { Value = truncatedThrough, NpgsqlDbType = NpgsqlDbType.Bigint });
    settle.Parameters.Add(new NpgsqlParameter { Value = reason, NpgsqlDbType = NpgsqlDbType.Text });
    return (string)(await settle.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>The stream starts still open, oldest first.</summary>
  /// <param name="connection">An open connection to the service's database.</param>
  /// <param name="schema">The schema, unquoted; null uses the connection's search path.</param>
  /// <param name="limit">The most to list.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The open starts.</returns>
  /// <docs>operations/infrastructure/settling-stream-starts</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamStartSettlerTests.cs:Settle_RecordsTheOperatorsFloor_AndTheListNoLongerNamesTheStreamAsync</tests>
  public static async Task<IReadOnlyList<UnsettledStreamStart>> ListUnsettledAsync(
      NpgsqlConnection connection, string? schema, int limit, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(connection);
    await using var list = new WhizbangNpgsqlCommand(
      $"SELECT stream_id, origin_service_id, lowest_version, marked_at, asked_at, unsettled_reason, reported_at FROM {_prefix(schema)}wh_unsettled_stream_starts($1)",
      connection);
    list.Parameters.Add(new NpgsqlParameter { Value = limit, NpgsqlDbType = NpgsqlDbType.Integer });
    var starts = new List<UnsettledStreamStart>();
    await using var reader = await list.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      starts.Add(new UnsettledStreamStart(
        reader.GetGuid(0),
        reader.IsDBNull(1) ? null : reader.GetGuid(1),
        reader.IsDBNull(2) ? null : reader.GetInt64(2),
        reader.GetFieldValue<DateTimeOffset>(3),
        reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6)));
    }
    return starts;
  }

  private static string _prefix(string? schema) => schema is null ? string.Empty : SqlText.Identifier(schema) + ".";
}
