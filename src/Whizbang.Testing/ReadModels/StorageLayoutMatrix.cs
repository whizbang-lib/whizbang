// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Npgsql;

namespace Whizbang.Testing.ReadModels;

/// <summary>
/// Runs one test body under every storage layout a read model can be in (#2774), on one database, in the order a
/// deployment meets them: rows written before a storage option existed, the option turned on and part way through
/// converting them, every row converted, and the option turned off and every row converted back.
/// </summary>
/// <remarks>
/// <para>
/// The layouts are reached through the framework's own conversion functions, never by hand: the schema is created and
/// seeded, every storage option is turned off and its rows converted back (so they hold their values as a build without
/// the option writes them), the schema is applied again (which turns each option on over those rows), and the
/// conversions are walked a batch at a time.
/// A model with no storage option has one layout, and the body runs against it under every name.
/// </para>
/// <para>
/// The body only reads: it runs four times over the same rows. Every layout runs, and a body that fails in any of them
/// fails the matrix with a <see cref="StorageLayoutMatrixException"/> naming each failing layout.
/// </para>
/// <para>
/// A mid-conversion layout needs at least two rows holding a value to convert, so that half of them can be.
/// </para>
/// </remarks>
/// <docs>operations/testing/read-model-sql#the-storage-layout-matrix</docs>
/// <tests>tests/Whizbang.Testing.Integration.Tests/ReadModels/StorageLayoutMatrixTests.cs</tests>
[SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
  Justification = "Only the quoted schema name is interpolated; table and column names are bound parameters.")]
[SuppressMessage("csharpsquid", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only the quoted schema name is interpolated; table and column names are bound parameters.")]
public static class StorageLayoutMatrix {
  /// <summary>Every layout, in the order the matrix runs them.</summary>
  public static IReadOnlyList<StorageLayout> All { get; } =
    [StorageLayout.Unconverted, StorageLayout.MidConversion, StorageLayout.Converted, StorageLayout.ConvertedBack];

  // A walk's batch when it converts every remaining row: large, but each call is still one bounded batch.
  private const int WHOLE_BATCH = 10_000;

  /// <summary>Creates and seeds the schema, then runs <paramref name="bodyAsync"/> under every layout.</summary>
  /// <param name="dataSource">The test database.</param>
  /// <param name="createSchemaAsync">Creates the read models' schema, the generated way
  /// (<c>CreateWhizbangReadModelSchemaAsync</c>); called twice, the second time turning each storage option on over
  /// the seeded rows.</param>
  /// <param name="seedAsync">Writes the rows (<c>ReadModelSeeder</c>); called once.</param>
  /// <param name="bodyAsync">The test body, which reads the rows under the layout it is given.</param>
  /// <param name="schema">The schema the framework's tables live in.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <exception cref="StorageLayoutMatrixException">The body failed under one or more layouts.</exception>
  public static async Task RunAsync(
      NpgsqlDataSource dataSource,
      Func<CancellationToken, Task> createSchemaAsync,
      Func<CancellationToken, Task> seedAsync,
      Func<StorageLayout, CancellationToken, Task> bodyAsync,
      string schema = "public",
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(dataSource);
    ArgumentNullException.ThrowIfNull(createSchemaAsync);
    ArgumentNullException.ThrowIfNull(seedAsync);
    ArgumentNullException.ThrowIfNull(bodyAsync);
    ArgumentException.ThrowIfNullOrWhiteSpace(schema);
    var qualified = "\"" + schema.Replace("\"", "\"\"", StringComparison.Ordinal) + "\".";

    await createSchemaAsync(cancellationToken).ConfigureAwait(false);
    await seedAsync(cancellationToken).ConfigureAwait(false);
    // Rows written before an option was turned on hold every value where a build without it puts it: each option is
    // turned off and its rows converted back, then applying the schema again turns it on over them, unconverted.
    await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false)) {
      foreach (var (table, column) in await _fieldsAsync(connection, qualified, cancellationToken).ConfigureAwait(false)) {
        await _unshareAsync(connection, qualified, table, column, cancellationToken).ConfigureAwait(false);
      }
    }
    await createSchemaAsync(cancellationToken).ConfigureAwait(false);

    var failures = new List<KeyValuePair<StorageLayout, Exception>>();
    await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false)) {
      var fields = await _fieldsAsync(connection, qualified, cancellationToken).ConfigureAwait(false);
      foreach (var layout in All) {
        await _enterAsync(connection, qualified, fields, layout, cancellationToken).ConfigureAwait(false);
        try {
          await bodyAsync(layout, cancellationToken).ConfigureAwait(false);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
          failures.Add(new(layout, ex));
        }
      }
    }
    if (failures.Count > 0) {
      throw new StorageLayoutMatrixException(failures);
    }
  }

  private static async Task _enterAsync(
      NpgsqlConnection connection, string qualified, IReadOnlyList<(string Table, string Column)> fields, StorageLayout layout,
      CancellationToken cancellationToken) {
    foreach (var (table, column) in fields) {
      switch (layout) {
        case StorageLayout.MidConversion:
          var inline = await _scalarAsync<long>(connection,
            $"SELECT count(*) FROM {qualified}\"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\" WHERE \"{column.Replace("\"", "\"\"", StringComparison.Ordinal)}\" IS NOT NULL",
            cancellationToken).ConfigureAwait(false);
          if (inline < 2) {
            throw new InvalidOperationException(
              $"{table}.{column} holds {inline} value(s) to convert; a mid-conversion layout needs at least two. Seed more rows with a value.");
          }
          await _convertAsync(connection, qualified, table, column, (int)(inline / 2), cancellationToken).ConfigureAwait(false);
          break;
        case StorageLayout.Converted:
          await _convertAllAsync(connection, qualified, table, column, cancellationToken).ConfigureAwait(false);
          break;
        case StorageLayout.ConvertedBack:
          await _unshareAsync(connection, qualified, table, column, cancellationToken).ConfigureAwait(false);
          break;
        default:
          // Unconverted: the schema pass left the rows as they were written.
          break;
      }
    }
  }

  private static async Task _unshareAsync(
      NpgsqlConnection connection, string qualified, string table, string column, CancellationToken cancellationToken) {
    await using (var unshare = new NpgsqlCommand($"SELECT {qualified}wh_unshare_vector_field(@t, @c)", connection)) {
      unshare.Parameters.AddWithValue("t", table);
      unshare.Parameters.AddWithValue("c", column);
      await unshare.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    await _convertAllAsync(connection, qualified, table, column, cancellationToken).ConfigureAwait(false);
  }

  private static async Task _convertAllAsync(
      NpgsqlConnection connection, string qualified, string table, string column, CancellationToken cancellationToken) {
    while (!await _convertAsync(connection, qualified, table, column, WHOLE_BATCH, cancellationToken).ConfigureAwait(false)) {
      // Each call is one batch in its own transaction, resuming from the field's cursor.
    }
  }

  private static async Task<bool> _convertAsync(
      NpgsqlConnection connection, string qualified, string table, string column, int batch, CancellationToken cancellationToken) {
    await using var convert = new NpgsqlCommand($"SELECT finished FROM {qualified}wh_convert_shared_vectors(@t, @c, @b)", connection);
    convert.Parameters.AddWithValue("t", table);
    convert.Parameters.AddWithValue("c", column);
    convert.Parameters.AddWithValue("b", batch);
    return (bool)(await convert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  private static async Task<IReadOnlyList<(string Table, string Column)>> _fieldsAsync(
      NpgsqlConnection connection, string qualified, CancellationToken cancellationToken) {
    var fields = new List<(string, string)>();
    await using var command = new NpgsqlCommand(
      $"SELECT table_name, column_name FROM {qualified}wh_shared_vector_fields ORDER BY table_name, column_name", connection);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      fields.Add((reader.GetString(0), reader.GetString(1)));
    }
    return fields;
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(sql, connection);
    return (T)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }
}
