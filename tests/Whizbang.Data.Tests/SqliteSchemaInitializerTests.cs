// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Data.Sqlite;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Dapper.Sqlite;

namespace Whizbang.Data.Tests;

/// <summary>
/// The SQLite driver applies its own schema (#3181): the embedded <c>whizbang-schema.sql</c>, which creates exactly the
/// tables its stores read and write. Every SQLite store test runs against a database it initialized
/// (<see cref="DapperTestBase"/>), so a table or column the stores use that the schema lacks fails them.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/SqliteSchemaInitializer.cs</code-under-test>
public sealed class SqliteSchemaInitializerTests : IAsyncDisposable {
  private readonly SqliteConnection _connection = new("Data Source=:memory:");

  [Test]
  public async Task InitializeSchema_CreatesTheTablesTheStoresUse_AndOnlyThoseAsync() {
    await _connection.OpenAsync();

    await new SqliteSchemaInitializer(new SharedSqliteConnectionFactory(_connection)).InitializeSchemaAsync();

    await Assert.That(await _tablesAsync()).IsEqualTo("whizbang_event_store,whizbang_request_response,whizbang_sequences");
  }

  [Test]
  public async Task InitializeSchema_RunTwice_LeavesTheSchemaAsItWasAsync() {
    await _connection.OpenAsync();
    var initializer = new SqliteSchemaInitializer(new SharedSqliteConnectionFactory(_connection));

    await initializer.InitializeSchemaAsync();
    await initializer.InitializeSchemaAsync();

    await Assert.That(await _tablesAsync()).IsEqualTo("whizbang_event_store,whizbang_request_response,whizbang_sequences");
  }

  [Test]
  public async Task InitializeSchema_OpensAClosedConnectionAsync() {
    // A named shared in-memory database: the factory opens its own (closed) connection to it, and this test's
    // connection keeps the database alive and reads it back, with no file on disk.
    var connectionString = new SqliteConnectionStringBuilder {
      DataSource = "schema_" + Guid.CreateVersion7().ToString("N"),
      Mode = SqliteOpenMode.Memory,
      Cache = SqliteCacheMode.Shared,
    }.ConnectionString;
    _connection.ConnectionString = connectionString;
    await _connection.OpenAsync();

    await new SqliteSchemaInitializer(new SqliteConnectionFactory(connectionString)).InitializeSchemaAsync();

    await Assert.That(await _tablesAsync()).IsEqualTo("whizbang_event_store,whizbang_request_response,whizbang_sequences");
  }

  [Test]
  public async Task Constructor_RequiresAConnectionFactoryAsync() {
    await Assert.That(() => new SqliteSchemaInitializer(null!)).Throws<ArgumentNullException>();
  }

  private async Task<string> _tablesAsync() {
    await using var command = _connection.CreateCommand();
    command.CommandText = "SELECT group_concat(name, ',') FROM (SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name)";
    return (string)(await command.ExecuteScalarAsync())!;
  }

  public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
