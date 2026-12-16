// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Npgsql;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>How a perspective table holds a stream's records (#3063), as its catalog says.</summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs</tests>
public enum PerspectiveLifeKeyShape {
  /// <summary>No <c>deleted_id</c> column: a table that predates lives (a hand-made one, or one the schema pass has not
  /// reached). Every record is live and is written and read as before.</summary>
  NoLives,

  /// <summary>The life columns, a primary key on <c>id</c> alone, and no unique index on <c>(id, deleted_id)</c> yet.</summary>
  SingleKey,

  /// <summary>The life columns and a valid unique index on <c>(id, deleted_id)</c>, the primary key still on <c>id</c>.</summary>
  LivesIndexed,

  /// <summary>The primary key is <c>(id, deleted_id)</c>: a stream can hold a live record beside deleted ones.</summary>
  LivesKey,
}

/// <summary>
/// The key shape of each perspective table a process writes (#3063), read from the catalog once and kept, and the SQL
/// each shape takes: the conflict target an upsert of the live record names, and the predicate that reads the live
/// record. <see cref="PerspectiveLifeKeyShape.LivesKey"/> is final and kept for good; an earlier shape is read again
/// when a statement says it no longer holds (<see cref="Forget"/>).
/// </summary>
/// <remarks>
/// An upsert names <c>(id)</c> while the table has no unique index on <c>(id, deleted_id)</c>, and <c>(id, deleted_id)</c>
/// once it has one. Both are valid while the primary key is still on <c>id</c>, so the only stale shape that fails is
/// one read before the key swap, which raises 42P10; the store forgets the shape and writes again.
/// </remarks>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperSoftDeleteStoreTests.cs</tests>
public static class PerspectiveLifeKeys {
  private static readonly ConcurrentDictionary<string, PerspectiveLifeKeyShape> _shapes = new(StringComparer.Ordinal);
  private static readonly ConcurrentDictionary<string, bool> _gates = new(StringComparer.Ordinal);

  /// <summary>The live record's key as a SQL literal.</summary>
  public static readonly string LiveKeyLiteral = "'" + PerspectiveLives.LiveKey.ToString("D") + "'::uuid";

  /// <summary>The shape of <paramref name="table"/> as named in the statements that write it, read once per database.</summary>
  /// <param name="connection">An open connection to the table's database.</param>
  /// <param name="transaction">The transaction the caller's statements run in, or null.</param>
  /// <param name="table">The table as the statements name it (quoted and qualified, or bare).</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The table's shape.</returns>
  public static async ValueTask<PerspectiveLifeKeyShape> ShapeAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    var key = _key(connection, table);
    if (_shapes.TryGetValue(key, out var known)) {
      return known;
    }
    var shape = await ReadShapeAsync(connection, transaction, table, cancellationToken).ConfigureAwait(false);
    _shapes[key] = shape;
    return shape;
  }

  /// <summary>Reads <paramref name="table"/>'s shape from the catalog, bypassing what is kept.</summary>
  /// <param name="connection">An open connection to the table's database.</param>
  /// <param name="transaction">The transaction the caller's statements run in, or null.</param>
  /// <param name="table">The table as the statements name it.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The table's shape; <see cref="PerspectiveLifeKeyShape.NoLives"/> for a table that does not exist.</returns>
  public static async Task<PerspectiveLifeKeyShape> ReadShapeAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    await using var command = new WhizbangNpgsqlCommand("""
      WITH t AS (SELECT to_regclass($1) AS rel)
      SELECT
        EXISTS (SELECT 1 FROM pg_attribute a, t WHERE a.attrelid = t.rel AND a.attname = 'deleted_id' AND NOT a.attisdropped),
        EXISTS (SELECT 1 FROM pg_index i, t
                WHERE i.indrelid = t.rel AND i.indisprimary AND i.indnkeyatts = 2
                  AND (SELECT array_agg(a.attname::text ORDER BY k.ord) FROM unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
                       JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum) = ARRAY['id', 'deleted_id']),
        EXISTS (SELECT 1 FROM pg_index i, t
                WHERE i.indrelid = t.rel AND i.indisunique AND i.indisvalid AND i.indnkeyatts = 2 AND i.indpred IS NULL
                  AND (SELECT array_agg(a.attname::text ORDER BY k.ord) FROM unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
                       JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum) = ARRAY['id', 'deleted_id'])
      """, connection, transaction);
    command.Parameters.AddWithValue(table);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    var hasColumn = reader.GetBoolean(0);
    var keyed = reader.GetBoolean(1);
    var indexed = reader.GetBoolean(2);
    if (!hasColumn) {
      return PerspectiveLifeKeyShape.NoLives;
    }
    if (keyed) {
      return PerspectiveLifeKeyShape.LivesKey;
    }
    return indexed ? PerspectiveLifeKeyShape.LivesIndexed : PerspectiveLifeKeyShape.SingleKey;
  }

  /// <summary>Forgets <paramref name="table"/>'s kept shape, so the next statement reads it again.</summary>
  /// <param name="connection">A connection to the table's database.</param>
  /// <param name="table">The table as the statements name it.</param>
  public static void Forget(NpgsqlConnection connection, string table) {
    ArgumentNullException.ThrowIfNull(connection);
    _shapes.TryRemove(_key(connection, table), out _);
  }

  /// <summary>The conflict target an upsert of the live record names for a table of <paramref name="shape"/>.</summary>
  /// <param name="shape">The table's shape.</param>
  /// <returns>The parenthesized column list.</returns>
  public static string ConflictTarget(PerspectiveLifeKeyShape shape) =>
    shape is PerspectiveLifeKeyShape.LivesIndexed or PerspectiveLifeKeyShape.LivesKey ? "(id, deleted_id)" : "(id)";

  /// <summary>
  /// The predicate, with a leading <c>AND</c>, that narrows a read or write of a stream's records to its live one: empty
  /// for a table that predates lives.
  /// </summary>
  /// <param name="shape">The table's shape.</param>
  /// <param name="qualifier">The table or alias the column is read through, with its dot, or empty.</param>
  /// <returns>The predicate.</returns>
  public static string LivePredicate(PerspectiveLifeKeyShape shape, string qualifier = "") =>
    shape == PerspectiveLifeKeyShape.NoLives ? "" : $" AND {qualifier}deleted_id = {LiveKeyLiteral}";

  /// <summary>Whether a 42P10 says the conflict target the statement named no longer matches a unique key.</summary>
  /// <param name="exception">The failure.</param>
  /// <returns>True for a stale conflict target.</returns>
  public static bool IsStaleConflictTarget(PostgresException exception) {
    ArgumentNullException.ThrowIfNull(exception);
    return exception.SqlState == PostgresErrorCodes.InvalidColumnReference;
  }

  /// <summary>
  /// Whether every live instance keeps perspective lives (#3063): <c>wh_settings</c> <c>perspective_lives</c>, latched
  /// by <see cref="PerspectiveLivesGateStep"/>. Kept once true; until then read on each life write, which is rare.
  /// </summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="settingsTable">The settings table as the statements name it.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Whether the gate is open.</returns>
  public static async ValueTask<bool> GateOpenAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string settingsTable, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    var key = _key(connection, settingsTable);
    if (_gates.TryGetValue(key, out var open) && open) {
      return true;
    }
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT EXISTS (SELECT 1 FROM {settingsTable} WHERE setting_key = 'perspective_lives' AND setting_value = '1')",
      connection, transaction);
    open = (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    if (open) {
      _gates[key] = true;
    }
    return open;
  }

  /// <summary>The settings table beside a perspective table named <paramref name="table"/>: in its schema when it is qualified.</summary>
  /// <param name="table">The perspective table as the statements name it.</param>
  /// <returns>The settings table, named the same way.</returns>
  public static string SettingsTableBeside(string table) {
    ArgumentNullException.ThrowIfNull(table);
    var dot = table.LastIndexOf('.');
    return dot < 0 ? "wh_settings" : table[..(dot + 1)] + "wh_settings";
  }

  private static string _key(NpgsqlConnection connection, string table) =>
    connection.Host + ":" + connection.Port + "/" + connection.Database + "|" + table;
}
