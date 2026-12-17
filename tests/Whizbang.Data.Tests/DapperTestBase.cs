// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Microsoft.Data.Sqlite;
using TUnit.Core;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Dapper.Sqlite;

namespace Whizbang.Data.Tests;

/// <summary>
/// Base class for Dapper integration tests.
/// Sets up an in-memory SQLite database with the Whizbang schema.
/// </summary>
public abstract class DapperTestBase {
  private static int _typeHandlersRegistered;

  public SqliteConnection Connection { get; private set; } = null!;
  public SharedSqliteConnectionFactory ConnectionFactory { get; private set; } = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    // Register Dapper type handlers once per assembly (atomic check via Interlocked)
    if (Interlocked.CompareExchange(ref _typeHandlersRegistered, 1, 0) == 0) {
      SqliteDateTimeOffsetHandler.Register();
      SqliteGuidHandler.Register();
    }
    // Create a new in-memory SQLite connection
    Connection = new SqliteConnection("Data Source=:memory:");
    await Connection.OpenAsync();

    // IMPORTANT: For in-memory SQLite, we must reuse the same connection
    // because each new connection creates a fresh database without tables
    ConnectionFactory = new SharedSqliteConnectionFactory(Connection);

    await _initializeDatabaseAsync();
  }

  [After(Test)]
  public void Cleanup() {
    try {
      if (Connection != null && Connection.State != ConnectionState.Closed) {
        Connection.Close();
      }
      Connection?.Dispose();
    } catch {
      // Swallow exceptions during cleanup to prevent masking test failures
    }
  }

  // The driver's own schema (#3181): the stores run against what SqliteSchemaInitializer applies, never a copy of it.
  private Task _initializeDatabaseAsync() => new SqliteSchemaInitializer(ConnectionFactory).InitializeSchemaAsync();
}
