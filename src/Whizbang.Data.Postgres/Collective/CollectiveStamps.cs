// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// One stamp of a row, as a replay folds it (#3028 I1): the collective and handler of the apply that reached the row, the
/// stamp's order, the life it reached, and the row's last folded event when it did (its anchor). A stamp whose apply
/// record is gone names no collective (<see cref="CollectiveId"/> null) and keeps its apply's id.
/// </summary>
/// <param name="ApplyId">The apply's id.</param>
/// <param name="CollectiveId">The collective the apply ran, or null when its apply record is gone.</param>
/// <param name="EntryKey">The apply's handler, or null when its apply record is gone.</param>
/// <param name="Seq">The stamp's order.</param>
/// <param name="AnchorEventId">The row's last folded event when the apply reached it, or null when it had none.</param>
/// <param name="AnchorCommitSequence">That event's commit sequence, or null when the row's store records none.</param>
/// <param name="Tenant">The tenant the apply recorded, or null.</param>
internal sealed record CollectiveStampFold(
  long ApplyId, Guid? CollectiveId, string? EntryKey, long Seq, Guid? AnchorEventId, long? AnchorCommitSequence, string? Tenant);

/// <summary>
/// What a replay of one row reads about stamping, in one statement (#3028): the row's stamps of stamped applies, in
/// order; which applies of the collectives it merges by the rule before stamping are stamped; and whether stamping is in
/// force, so a collective still queued is known to stamp when the sink applies it.
/// </summary>
/// <param name="Stamps">The row's stamps, in stamp order.</param>
/// <param name="StampedApplies">The stamped applies among the collectives asked about, by collective and handler.</param>
/// <param name="StampingInForce">Whether an apply created now stamps.</param>
internal sealed record CollectiveStampRead(
  IReadOnlyList<CollectiveStampFold> Stamps, IReadOnlySet<(Guid CollectiveId, string EntryKey)> StampedApplies, bool StampingInForce) {
  /// <summary>Nothing stamped: no stamp, no stamped apply, stamping not in force.</summary>
  public static CollectiveStampRead None { get; } = new([], new HashSet<(Guid, string)>(), false);
}

/// <summary>
/// The reads a replay and a snapshot make of a row's collective stamps (#3028): the stamps to fold, with the stamped
/// state of the applies the replay merges, and the highest stamp a snapshot of the row holds.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema identifier is formatted in, quoted by PgIdentifier; every value is a bound parameter.")]
internal static class CollectiveStamps {
  /// <summary>
  /// The read of one row's stamps and of the stamped applies among <c>@ids</c>: one statement, three kinds of row. A
  /// stamp's apply record is joined by its id; a stamp of an apply that is no longer stamped (partial, #3028 E13) is the
  /// rule before stamping's, and a stamp whose record is gone comes back with no collective.
  /// </summary>
  internal static string ReadSql(string? schema) {
    var stamps = PgIdentifier.Qualify(schema, "wh_collective_stamps");
    var models = PgIdentifier.Qualify(schema, "wh_collective_models");
    var progress = PgIdentifier.Qualify(schema, "wh_collective_apply_progress");
    var inForce = PgIdentifier.Qualify(schema, "_wh_collective_stamping_in_force");
    return "SELECT 0 AS kind, s.apply_id, p.event_id, p.entry_key, s.seq, s.anchor_event_id, s.anchor_commit_sequence, p.tenant "
      + $"FROM {stamps} s JOIN {models} m ON m.model_key = s.model_key LEFT JOIN {progress} p ON p.apply_id = s.apply_id "
      + "WHERE m.model_name = @model AND s.row_id = @row AND (@after::bigint IS NULL OR s.seq > @after::bigint) "
      + "AND (p.apply_id IS NULL OR p.stamped) "
      + "UNION ALL SELECT 1, NULL, p.event_id, p.entry_key, NULL, NULL, NULL, NULL "
      + $"FROM {progress} p WHERE p.event_id = ANY(@ids) AND p.stamped "
      + $"UNION ALL SELECT 2, NULL, NULL, NULL, NULL, NULL, NULL, CASE WHEN {inForce}() THEN 'in force' END "
      + "ORDER BY 1, 5";
  }

  /// <summary>Reads what a replay of <paramref name="rowId"/> needs to know about stamping.</summary>
  /// <param name="database">The service's database.</param>
  /// <param name="modelName">The model's CLR name, as its stamps record it.</param>
  /// <param name="rowId">The row, or null to read no stamp.</param>
  /// <param name="afterSeq">The start's stamp mark: only the stamps above it are read; null reads every stamp of the row.</param>
  /// <param name="collectiveIds">The collectives the replay merges by the rule before stamping.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The read.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs</tests>
  internal static async Task<CollectiveStampRead> ReadAsync(
      PostgresArchiveConnection database, string modelName, Guid? rowId, long? afterSeq, IReadOnlyList<Guid> collectiveIds,
      CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(ReadSql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter("model", NpgsqlDbType.Text) { Value = modelName });
    command.Parameters.Add(new NpgsqlParameter("row", NpgsqlDbType.Uuid) { Value = (object?)rowId ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Bigint) { Value = (object?)afterSeq ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = collectiveIds.ToArray() });
    var stamps = new List<CollectiveStampFold>();
    var stamped = new HashSet<(Guid, string)>();
    var inForce = false;
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      switch (reader.GetInt32(0)) {
        case 0:
          stamps.Add(new CollectiveStampFold(
            reader.GetInt64(1),
            await _guidAsync(reader, 2, cancellationToken).ConfigureAwait(false),
            await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(3),
            reader.GetInt64(4),
            await _guidAsync(reader, 5, cancellationToken).ConfigureAwait(false),
            await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(6),
            await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(7)));
          break;
        case 1:
          stamped.Add((reader.GetGuid(2), reader.GetString(3)));
          break;
        default:
          inForce = !await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false);
          break;
      }
    }
    return new CollectiveStampRead(stamps, stamped, inForce);
  }

  /// <summary>
  /// The highest stamp of the row, leaving out those anchored at <c>@last</c> when it is given (#3028 I5); zero for a row
  /// with no stamp.
  /// </summary>
  internal static string MarkSql(string? schema) =>
    $"SELECT COALESCE(max(s.seq), 0) FROM {PgIdentifier.Qualify(schema, "wh_collective_stamps")} s "
    + $"JOIN {PgIdentifier.Qualify(schema, "wh_collective_models")} m ON m.model_key = s.model_key "
    + "WHERE m.model_name = @model AND s.row_id = @row AND (@last::uuid IS NULL OR s.anchor_event_id IS DISTINCT FROM @last::uuid)";

  /// <summary>Reads the stamp mark a snapshot of <paramref name="rowId"/> records.</summary>
  /// <param name="database">The service's database.</param>
  /// <param name="modelName">The model's CLR name, as its stamps record it.</param>
  /// <param name="rowId">The row.</param>
  /// <param name="lastEventId">The row's last event after the write the snapshot follows, or null to count every stamp.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The mark.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs</tests>
  internal static async Task<long> MarkAsync(
      PostgresArchiveConnection database, string modelName, Guid rowId, Guid? lastEventId, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(MarkSql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter("model", NpgsqlDbType.Text) { Value = modelName });
    command.Parameters.Add(new NpgsqlParameter("row", NpgsqlDbType.Uuid) { Value = rowId });
    command.Parameters.Add(new NpgsqlParameter("last", NpgsqlDbType.Uuid) { Value = (object?)lastEventId ?? DBNull.Value });
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>The stream of each of <c>@ids</c> the hot store holds.</summary>
  internal static string StreamsSql(string? schema) =>
    $"SELECT event_id, stream_id FROM {PgIdentifier.Qualify(schema, "wh_event_store")} WHERE event_id = ANY(@ids)";

  /// <summary>
  /// The streams the hot store holds the given collectives on (#3028 referenced-payload reads): a stamp names its
  /// collective, and the replay reads exactly that collective's stream.
  /// </summary>
  /// <param name="database">The service's database.</param>
  /// <param name="collectiveIds">The collectives.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each collective the hot store holds, with its stream.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs</tests>
  internal static async Task<IReadOnlyDictionary<Guid, Guid>> StreamsAsync(
      PostgresArchiveConnection database, IReadOnlyList<Guid> collectiveIds, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(StreamsSql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = collectiveIds.ToArray() });
    var streams = new Dictionary<Guid, Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      streams[reader.GetGuid(0)] = reader.GetGuid(1);
    }
    return streams;
  }

  private static async Task<Guid?> _guidAsync(System.Data.Common.DbDataReader reader, int ordinal, CancellationToken cancellationToken) =>
    await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(ordinal);
}
