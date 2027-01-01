// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Text.Json;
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
      + "deleted_id, deleted_at, data::text, metadata->>'LifeId', metadata->>'EventsSinceSnapshot' FROM " + table
      + " WHERE id = @id AND deleted_id <> " + PerspectiveLifeKeys.LiveKeyLiteral
      + " ORDER BY deleted_at DESC, deleted_id DESC LIMIT 1", connection, transaction);
    command.Parameters.AddWithValue("id", streamId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return null;
    }
    var read = await PerspectiveRowVersionCommands.ApplyReadAtAsync(reader, 0, lifeOrdinal: 8, cancellationToken).ConfigureAwait(false);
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
  /// <param name="store">The live store as the statements name it, whose archive also holds deleted records (#3063).</param>
  /// <param name="streamIds">The streams.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The streams with a deleted record, in the table or archived apart from it.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs:DeletedAmong_NamesTheStreamsWithADeletedRecord_InOneQueryAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperSoftDeleteStoreTests.cs:DeletedAmong_NamesTheStreamsWithADeletedRecord_InOneQueryAsync</tests>
  public static async Task<IReadOnlySet<Guid>> DeletedAmongAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, string store, IReadOnlyCollection<Guid> streamIds,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(streamIds);
    var deleted = new HashSet<Guid>();
    if (streamIds.Count == 0
        || await PerspectiveLifeKeys.ShapeAsync(connection, transaction, table, cancellationToken).ConfigureAwait(false)
          == PerspectiveLifeKeyShape.NoLives) {
      return deleted;
    }
    // #3063: a stream whose deleted records were all archived apart from it is still a deleted stream.
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT id FROM " + table + " WHERE id = ANY(@ids) AND deleted_id <> " + PerspectiveLifeKeys.LiveKeyLiteral
      + " UNION SELECT a.stream_id FROM " + ArchiveTableBeside(store) + " a WHERE a.table_name = @t AND a.stream_id = ANY(@ids)",
      connection, transaction);
    command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = streamIds.ToArray() });
    command.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Text) { Value = ArchiveKeyOf(store) });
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
  /// <summary>The archive of deleted records moved out of their tables under ArchiveSeparately (#3063).</summary>
  internal const string ARCHIVE_TABLE = "wh_perspective_archived_lives";

  /// <summary>The archive beside a perspective table named <paramref name="table"/>: in its schema when it is qualified.</summary>
  /// <param name="table">The perspective table as the statements name it.</param>
  /// <returns>The archive, named the same way.</returns>
  internal static string ArchiveTableBeside(string table) {
    var dot = table.LastIndexOf('.');
    return dot < 0 ? ARCHIVE_TABLE : table[..(dot + 1)] + ARCHIVE_TABLE;
  }

  /// <summary>
  /// The name a table's archived records are keyed by (<c>wh_perspective_archived_lives.table_name</c>): its bare name,
  /// unquoted, as <c>wh_perspective_registry</c> names it.
  /// </summary>
  /// <param name="table">The live store as the statements name it, bare or qualified, either part quoted.</param>
  /// <returns>The bare name.</returns>
  internal static string ArchiveKeyOf(string table) {
    var bare = table[(table.LastIndexOf('.') + 1)..];
    return bare.StartsWith('"') ? bare[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : bare;
  }

  /// <summary>
  /// Reads the stream's archived deleted records (#3063), newest deletion first, or only the newest. Each is put back over
  /// the store's current shape (<c>jsonb_populate_record</c>), so a Split model's promoted fields are read from their
  /// columns as a table read reads them. An archived record has no row version: its read is unchecked.
  /// </summary>
  /// <typeparam name="TModel">The read model.</typeparam>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="store">The live store as the statements name it.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="options">The options the store's documents are read with.</param>
  /// <param name="selectColumn">How the driver selects a promoted column (a vector as its components), as its own reads do.</param>
  /// <param name="latestOnly">Whether to read only the most recently deleted one.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Each archived record with its read.</returns>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The read both drivers share: where it runs (connection, transaction), what it reads (store, stream, latest only), and how each driver reads its own documents and columns (options, column select). A request type would exist only to be unpacked on the first line.")]
  internal static async Task<List<(PerspectiveArchivedLife<TModel> Life, PerspectiveApplyRead Read)>> ReadArchivedAsync<TModel>(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string store, Guid streamId, JsonSerializerOptions options,
      Func<SplitPhysicalColumn, string> selectColumn, bool latestOnly, CancellationToken cancellationToken) where TModel : class {
    var archived = new List<(PerspectiveArchivedLife<TModel>, PerspectiveApplyRead)>();
    if (await PerspectiveLifeKeys.ShapeAsync(connection, transaction, store, cancellationToken).ConfigureAwait(false)
        == PerspectiveLifeKeyShape.NoLives) {
      // A table with no life columns keeps no deleted records, and has none archived.
      return archived;
    }
    SplitPhysicalFieldRegistry.TryGet<TModel>(out var split);
    var columns = split?.Columns ?? [];
    var physical = string.Concat(columns.Select(c => ", " + selectColumn(c)));
    var first = 1 + columns.Count;
    // The document first and the promoted columns after it, where the physical column reader expects them.
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT s.data::text" + physical + ", s.deleted_id, s.deleted_at, s.wh_archived_at, "
      + "'0'::xid, s.metadata->>'EventId', s.metadata->>'EventType', s.metadata->>'CommitSequence', s.scope::text, "
      + "s.metadata->>'LifeId', s.metadata->>'EventsSinceSnapshot' "
      + "FROM (SELECT (jsonb_populate_record(NULL::" + store + ", a.row_data)).*, a.archived_at AS wh_archived_at FROM "
      + ArchiveTableBeside(store) + " a WHERE a.stream_id = @id AND a.table_name = @t) s "
      + "ORDER BY s.deleted_at DESC, s.deleted_id DESC" + (latestOnly ? " LIMIT 1" : ""), connection, transaction);
    command.Parameters.AddWithValue("id", streamId);
    command.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Text) { Value = ArchiveKeyOf(store) });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var data = reader.GetString(0);
      // #2918: the keys a protected model's sealed members name are cached before the synchronous converter reads them.
      await Whizbang.Core.DataProtection.ProtectedDocuments.PrefetchStoredKeysAsync(typeof(TModel), data, cancellationToken).ConfigureAwait(false);
      var model = (TModel)JsonSerializer.Deserialize(data, options.GetTypeInfo(typeof(TModel)))!;
      if (split is not null) {
        model = split.Hydrate(model, new NpgsqlPhysicalColumnReader(reader, columns, options));
      }
      var read = await PerspectiveRowVersionCommands.ApplyReadAtAsync(reader, first + 3, lifeOrdinal: first + 8, cancellationToken)
        .ConfigureAwait(false);
      archived.Add((
        new PerspectiveArchivedLife<TModel>(
          reader.GetGuid(first), reader.GetFieldValue<DateTimeOffset>(first + 1), reader.GetFieldValue<DateTimeOffset>(first + 2), model),
        read with { Version = PerspectiveRowVersion.Unchecked }));
    }
    return archived;
  }

  /// <summary>Which of <paramref name="deletedIds"/> name an archived deleted record of the stream (#3063).</summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="store">The live store as the statements name it.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="deletedIds">The deleting events to ask about.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The deleting events whose records are archived.</returns>
  internal static async Task<IReadOnlySet<Guid>> ArchivedAmongAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string store, Guid streamId, IReadOnlyCollection<Guid> deletedIds,
      CancellationToken cancellationToken) {
    var archived = new HashSet<Guid>();
    if (deletedIds.Count == 0) {
      return archived;
    }
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT a.deleted_id FROM " + ArchiveTableBeside(store) + " a WHERE a.stream_id = @id AND a.table_name = @t AND a.deleted_id = ANY(@ids)",
      connection, transaction);
    command.Parameters.AddWithValue("id", streamId);
    command.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Text) { Value = ArchiveKeyOf(store) });
    command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = deletedIds.ToArray() });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      archived.Add(reader.GetGuid(0));
    }
    return archived;
  }

  /// <summary>Removes every archived deleted record of the stream (#3063).</summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="store">The live store as the statements name it.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The records removed.</returns>
  internal static async Task<int> RemoveArchivedAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string store, Guid streamId, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(PurgeArchivedSql(store, "@id", "@t", hold: null), connection, transaction);
    command.Parameters.AddWithValue("id", streamId);
    command.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Text) { Value = ArchiveKeyOf(store) });
    return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The delete of a stream's archived deleted records a purge runs with its delete of the stream's records (#3063),
  /// under the same hold when the purge carries one.
  /// </summary>
  /// <param name="store">The live store as the statements name it.</param>
  /// <param name="id">The stream's parameter.</param>
  /// <param name="key">The parameter bound to <see cref="ArchiveKeyOf"/> of the store.</param>
  /// <param name="hold">The purge's hold predicate, or null.</param>
  /// <returns>The statement.</returns>
  internal static string PurgeArchivedSql(string store, string id, string key, string? hold) =>
    "DELETE FROM " + ArchiveTableBeside(store) + " WHERE stream_id = " + id + " AND table_name = " + key
      + (hold is null ? "" : " AND " + hold);

  /// <summary>
  /// Puts the archived deleted record a write moves from back in the table first (#3063): an undelete of a record that was
  /// archived apart from its stream. Nothing for a write that inserts, moves the live record, or moves a record that is
  /// in the table.
  /// </summary>
  /// <remarks>
  /// Both drivers' life writes call this before they move the record. An undelete continues the record it undeletes,
  /// wherever that record is kept: the record archived apart is put back from the archive rather than started anew,
  /// because a rebuild replays the same Undelete onto the same record, so the live result and the rebuild's agree.
  /// </remarks>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="table">The table the write lands in, as the statements name it.</param>
  /// <param name="store">The live store as the statements name it.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="life">The life the write lands on, or null.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The records put back.</returns>
  internal static async Task<int> RestoreArchivedAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, string store, Guid streamId,
      PerspectiveLifeWrite? life, CancellationToken cancellationToken) {
    if (life is not { FromKey: { } from } || from == PerspectiveLives.LiveKey) {
      return 0;
    }
    await using var command = new WhizbangNpgsqlCommand(
      "WITH restored AS (DELETE FROM " + ArchiveTableBeside(store) + " a "
      + "WHERE a.stream_id = @id AND a.table_name = @t AND a.deleted_id = @d RETURNING a.row_data) "
      + "INSERT INTO " + table + " SELECT (jsonb_populate_record(NULL::" + table + ", r.row_data)).* FROM restored r "
      + "ON CONFLICT DO NOTHING", connection, transaction);
    command.Parameters.AddWithValue("id", streamId);
    command.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Text) { Value = ArchiveKeyOf(store) });
    command.Parameters.AddWithValue("d", from);
    return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }
}
