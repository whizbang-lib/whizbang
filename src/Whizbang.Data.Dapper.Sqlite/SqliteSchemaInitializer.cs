// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Whizbang.Core.Data;
using Whizbang.Data.Dapper.Custom;

namespace Whizbang.Data.Dapper.Sqlite;

/// <summary>
/// Applies the SQLite driver's schema: the embedded <c>whizbang-schema.sql</c>, the tables the SQLite stores read and
/// write (#3181). Every statement in it is idempotent, so a host runs it on every start, before the stores are used.
/// </summary>
/// <docs>data/drivers</docs>
/// <tests>tests/Whizbang.Data.Tests/SqliteSchemaInitializerTests.cs</tests>
public sealed class SqliteSchemaInitializer {
  /// <summary>The embedded schema's manifest resource name.</summary>
  internal const string SCHEMA_RESOURCE = "Whizbang.Data.Dapper.Sqlite.whizbang-schema.sql";

  private readonly IDbConnectionFactory _connectionFactory;

  /// <summary>An initializer for the database <paramref name="connectionFactory"/> connects to.</summary>
  /// <param name="connectionFactory">The factory the stores are given.</param>
  public SqliteSchemaInitializer(IDbConnectionFactory connectionFactory) {
    ArgumentNullException.ThrowIfNull(connectionFactory);
    _connectionFactory = connectionFactory;
  }

  /// <summary>The schema the initializer applies.</summary>
  public static string SchemaSql { get; } = _readSchema();

  /// <summary>Creates the tables and indexes the SQLite stores use, where they do not exist yet.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the schema is in place.</returns>
  public async Task InitializeSchemaAsync(CancellationToken cancellationToken = default) {
    using var connection = await _connectionFactory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
    if (connection.State != ConnectionState.Open) {
      connection.Open();
    }
    await using var statement = DbStatement.On(connection, SchemaSql);
    await statement.ExecuteAsync(cancellationToken).ConfigureAwait(false);
  }

  private static string _readSchema() {
    using var stream = typeof(SqliteSchemaInitializer).Assembly.GetManifestResourceStream(SCHEMA_RESOURCE)!;
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd();
  }
}
