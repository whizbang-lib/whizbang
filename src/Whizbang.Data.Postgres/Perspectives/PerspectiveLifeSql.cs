// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>A stream's most recent deleted record as read, before its document is deserialized.</summary>
/// <param name="DeletedId">The deleting event's id.</param>
/// <param name="DeletedAt">When it was deleted.</param>
/// <param name="Data">The document.</param>
/// <param name="Read">Its version, metadata and scope.</param>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs:ReadLatestDeletedLife_ReadsTheMostRecentlyDeletedRecordAsync</tests>
public sealed record PerspectiveDeletedLifeRead(Guid DeletedId, DateTimeOffset DeletedAt, string Data, PerspectiveApplyRead Read);

/// <summary>
/// The statements of framework-owned soft delete (#3063) both drivers run: the read of a stream's most recent deleted
/// record, the removal of deleted records, and the checks a write that moves a record between lives makes first.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperSoftDeleteStoreTests.cs</tests>
public static class PerspectiveLifeSql {
  /// <summary>Reads the stream's most recent deleted record, or null when it has none or the table keeps no lives.</summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="table">The table as the statements name it.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The record as read, or null.</returns>
  public static async Task<PerspectiveDeletedLifeRead?> ReadLatestDeletedAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, Guid streamId, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    if (await PerspectiveLifeKeys.ShapeAsync(connection, transaction, table, cancellationToken).ConfigureAwait(false)
        == PerspectiveLifeKeyShape.NoLives) {
      return null;
    }
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT xmin, metadata->>'EventId', metadata->>'EventType', metadata->>'CommitSequence', scope::text, "
      + "deleted_id, deleted_at, data::text FROM " + table
      + " WHERE id = @id AND deleted_id <> " + PerspectiveLifeKeys.LiveKeyLiteral
      + " ORDER BY deleted_at DESC, deleted_id DESC LIMIT 1", connection, transaction);
    command.Parameters.AddWithValue("id", streamId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return null;
    }
    var read = await PerspectiveRowVersionCommands.ApplyReadAtAsync(reader, 0, cancellationToken).ConfigureAwait(false);
    return new PerspectiveDeletedLifeRead(
      reader.GetGuid(5), reader.GetFieldValue<DateTimeOffset>(6), reader.GetString(7), read);
  }

  /// <summary>
  /// The streams among <paramref name="streamIds"/> that hold a deleted record, with one query: a set-based batch asks it
  /// of every row its read found missing. A table with no life columns holds none.
  /// </summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="table">The table as the statements name it.</param>
  /// <param name="streamIds">The streams.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The streams with a deleted record.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs:DeletedAmong_NamesTheStreamsWithADeletedRecord_InOneQueryAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperSoftDeleteStoreTests.cs:DeletedAmong_NamesTheStreamsWithADeletedRecord_InOneQueryAsync</tests>
  public static async Task<IReadOnlySet<Guid>> DeletedAmongAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, IReadOnlyCollection<Guid> streamIds,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(streamIds);
    var deleted = new HashSet<Guid>();
    if (streamIds.Count == 0
        || await PerspectiveLifeKeys.ShapeAsync(connection, transaction, table, cancellationToken).ConfigureAwait(false)
          == PerspectiveLifeKeyShape.NoLives) {
      return deleted;
    }
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT DISTINCT id FROM " + table + " WHERE id = ANY(@ids) AND deleted_id <> " + PerspectiveLifeKeys.LiveKeyLiteral,
      connection, transaction);
    command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = streamIds.ToArray() });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      deleted.Add(reader.GetGuid(0));
    }
    return deleted;
  }

  /// <summary>Removes the stream's deleted records named, or every one; never its live record.</summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="table">The table as the statements name it.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="deletedIds">The deleting events whose records go, or null for every deleted record.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The records removed.</returns>
  public static async Task<int> RemoveDeletedAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, Guid streamId,
      IReadOnlyCollection<Guid>? deletedIds, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    if (deletedIds is { Count: 0 }
        || await PerspectiveLifeKeys.ShapeAsync(connection, transaction, table, cancellationToken).ConfigureAwait(false)
          == PerspectiveLifeKeyShape.NoLives) {
      return 0;
    }
    await using var command = new WhizbangNpgsqlCommand(
      "DELETE FROM " + table + " WHERE id = @id AND deleted_id <> " + PerspectiveLifeKeys.LiveKeyLiteral
      + (deletedIds is null ? "" : " AND deleted_id = ANY(@ids)"), connection, transaction);
    command.Parameters.AddWithValue("id", streamId);
    if (deletedIds is not null) {
      command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = deletedIds.ToArray() });
    }
    return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Checks that a write may move a record between lives before it is made, and throws
  /// <see cref="PerspectiveLivesKeyPendingException"/> otherwise: every live instance must keep lives (an earlier release
  /// would update a deleted record as if it were live). A table with no life columns keeps none, and is answered with
  /// <see cref="PerspectiveLifeKeyShape.NoLives"/>: the caller writes the live record as before.
  /// </summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="table">The table as the statements name it.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The table's shape.</returns>
  public static async Task<PerspectiveLifeKeyShape> RequireLivesAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, Guid streamId, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    var shape = await PerspectiveLifeKeys.ShapeAsync(connection, transaction, table, cancellationToken).ConfigureAwait(false);
    if (shape == PerspectiveLifeKeyShape.NoLives) {
      // A table with no life columns keeps no lives: the write is the live record's, as before lives (a store that keeps
      // no deleted records). Holding it would wedge the stream on a table no step gives the columns to.
      return shape;
    }
    if (!await PerspectiveLifeKeys.GateOpenAsync(
          connection, transaction, PerspectiveLifeKeys.SettingsTableBeside(table), cancellationToken).ConfigureAwait(false)) {
      throw new PerspectiveLivesKeyPendingException(table, streamId);
    }
    return shape;
  }

  /// <summary>
  /// What a unique violation of a write that inserted a record says: the table still has the single-record key, so the
  /// write waits for the key migration (pending); or the record appeared since the batch read the stream (a conflict).
  /// </summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="table">The table as the statements name it.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="modelType">The perspective model.</param>
  /// <param name="violation">The unique violation.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The exception to throw.</returns>
  public static async Task<Exception> ExplainInsertViolationAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, Guid streamId, Type modelType,
      PostgresException violation, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(violation);
    PerspectiveLifeKeys.Forget(connection, table);
    var shape = await PerspectiveLifeKeys.ShapeAsync(connection, transaction, table, cancellationToken).ConfigureAwait(false);
    return shape == PerspectiveLifeKeyShape.LivesKey
      ? new PerspectiveRowConflictException(modelType, streamId, PerspectiveRowVersion.Absent, PerspectiveRowVersion.Unchecked)
      : new PerspectiveLivesKeyPendingException(table, streamId);
  }

  /// <summary>The parameters a life write binds: the key it lands on, the key it moves from, and the deletion time.</summary>
  /// <param name="command">The command.</param>
  /// <param name="life">The life write, or null for the live record staying live, which binds nothing.</param>
  /// <param name="prefix">The parameter names' prefix.</param>
  public static void BindLife(DbCommand command, PerspectiveLifeWrite? life, string prefix) {
    ArgumentNullException.ThrowIfNull(command);
    if (life is not { } bound) {
      return;
    }
    command.Parameters.Add(new NpgsqlParameter(prefix + "to", NpgsqlDbType.Uuid) { Value = bound.ToKey });
    command.Parameters.Add(new NpgsqlParameter(prefix + "from", NpgsqlDbType.Uuid) { Value = (object?)bound.FromKey ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter(prefix + "at", NpgsqlDbType.TimestampTz) {
      Value = bound.DeletedAt is { } at ? at.ToUniversalTime() : DBNull.Value,
    });
  }
}
