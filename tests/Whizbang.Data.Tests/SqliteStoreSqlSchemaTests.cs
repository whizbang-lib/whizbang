// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Microsoft.Data.Sqlite;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Policies;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Dapper.Sqlite;
using Whizbang.Data.Postgres;
using Whizbang.Testing.Contracts;

namespace Whizbang.Data.Tests;

/// <summary>
/// The SQLite stores read and write only the tables the SQLite schema creates, under the names every driver uses
/// (#3247). The tables are the ones <see cref="SqliteSchemaInitializer"/> leaves in a new database, read back from
/// <c>sqlite_master</c>; each store statement is compiled by SQLite itself against that database, so a statement
/// naming a table (or column) the schema does not create fails to compile and is reported with the store and the
/// statement it came from.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/whizbang-schema.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteEventStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteRequestResponseStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteSequenceProvider.cs</code-under-test>
public sealed class SqliteStoreSqlSchemaTests : IAsyncDisposable {
  private readonly SqliteConnection _connection = new("Data Source=:memory:");

  [Test]
  public async Task EveryStoreStatement_CompilesAgainstTheSchemaAsync() {
    var factory = await _initializedAsync();

    var failures = new List<string>();
    foreach (var (name, sql) in await _storeStatementsAsync(factory)) {
      var error = _compileError(sql);
      if (error is not null) {
        failures.Add($"{name}: {error}");
      }
    }

    await Assert.That(failures).IsEmpty();
  }

  [Test]
  public async Task StoreStatements_IncludeEveryStoreAndTheEventStoresStreamReadAsync() {
    // The statements checked above are every statement the three stores declare, and the event store's whole-stream
    // read, which no override exposes; a store dropped from the list would leave its SQL unchecked.
    var factory = await _initializedAsync();

    var names = (await _storeStatementsAsync(factory)).ConvertAll(s => s.Name);

    await Assert.That(names).IsEquivalentTo([
      "EventStore.Append", "EventStore.Read", "EventStore.LastSequence", "EventStore.ReadStream",
      "RequestResponse.SaveRequest", "RequestResponse.WaitForResponse", "RequestResponse.SaveResponse",
      "RequestResponse.CleanupExpired",
      "Sequences.Update", "Sequences.InsertOrUpdate", "Sequences.Current", "Sequences.Reset",
    ]);
  }

  [Test]
  public async Task CompileCheck_ReportsAStatementNamingATableTheSchemaDoesNotCreateAsync() {
    // The check above can fail: a statement naming a table the schema does not create does not compile.
    await _initializedAsync();

    await Assert.That(_compileError("SELECT 1 FROM wh_no_such_table")).Contains("no such table");
  }

  [Test]
  public async Task EverySchemaTable_IsAPostgresTableOfTheSameNameAsync() {
    // The SQLite tables carry the names the PostgreSQL schema gives the same concepts (#3247). The PostgreSQL side is
    // OperationalTableRegistry, which its guard test holds to the migrated PostgreSQL schema.
    await _initializedAsync();

    var tables = await _schemaTablesAsync();

    await Assert.That(tables).IsNotEmpty();
    await Assert.That(tables.FindAll(t => OperationalTableRegistry.Find(t) is null)).IsEmpty();
  }

  private async Task<SharedSqliteConnectionFactory> _initializedAsync() {
    await _connection.OpenAsync();
    var factory = new SharedSqliteConnectionFactory(_connection);
    await new SqliteSchemaInitializer(factory).InitializeSchemaAsync();
    return factory;
  }

  private async Task<List<string>> _schemaTablesAsync() {
    await using var command = _connection.CreateCommand();
    command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
    var tables = new List<string>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      tables.Add(reader.GetString(0));
    }
    return tables;
  }

  // SQLite compiles the statement without running it or binding its parameters; an unknown table or column fails here.
  private string? _compileError(string sql) {
    using var command = _connection.CreateCommand();
    command.CommandText = sql;
    try {
      command.Prepare();
      return null;
    } catch (SqliteException ex) {
      return ex.Message;
    }
  }

  private static async Task<List<(string Name, string Sql)>> _storeStatementsAsync(IDbConnectionFactory factory) {
    var events = new EventStoreSql(factory);
    var requests = new RequestResponseSql(factory);
    var sequences = new SequenceSql(factory);
    return [
      ("EventStore.Append", events.Append),
      ("EventStore.Read", events.Read),
      ("EventStore.LastSequence", events.LastSequence),
      ("EventStore.ReadStream", await events.CaptureReadStreamAsync()),
      ("RequestResponse.SaveRequest", requests.SaveRequest),
      ("RequestResponse.WaitForResponse", requests.WaitForResponse),
      ("RequestResponse.SaveResponse", requests.SaveResponse),
      ("RequestResponse.CleanupExpired", requests.CleanupExpired),
      ("Sequences.Update", sequences.Update),
      ("Sequences.InsertOrUpdate", sequences.InsertOrUpdate),
      ("Sequences.Current", sequences.Current),
      ("Sequences.Reset", sequences.Reset),
    ];
  }

  public ValueTask DisposeAsync() => _connection.DisposeAsync();

  /// <summary>The event store's statements: its overrides, and the whole-stream read it runs from a private method.</summary>
  private sealed class EventStoreSql(IDbConnectionFactory factory)
      : DapperSqliteEventStore(factory, JsonOptionsHelper.CreateOptions(), new PolicyEngine()) {
    public string Append => GetAppendSql();
    public string Read => GetReadSql();
    public string LastSequence => GetLastSequenceSql();

    private readonly List<string> _ran = [];

    // The read of an empty stream by event id runs one statement, the whole-stream read, and returns nothing.
    public async Task<string> CaptureReadStreamAsync() {
      var read = 0;
      await foreach (var _ in ReadAsync<TestEvent>(Guid.CreateVersion7(), fromEventId: null)) {
        read++;
      }
      return read == 0 && _ran.Count == 1 ? _ran[0] : throw new InvalidOperationException($"Expected one statement and no rows; ran {_ran.Count}, read {read}.");
    }

    protected override DbStatement CreateStatement(IDbConnection connection, string sql, IDbTransaction? transaction = null) {
      _ran.Add(sql);
      return base.CreateStatement(connection, sql, transaction);
    }
  }

  private sealed class RequestResponseSql(IDbConnectionFactory factory)
      : DapperSqliteRequestResponseStore(factory, JsonOptionsHelper.CreateOptions()) {
    public string SaveRequest => GetSaveRequestSql();
    public string WaitForResponse => GetWaitForResponseSql();
    public string SaveResponse => GetSaveResponseSql();
    public string CleanupExpired => GetCleanupExpiredSql();
  }

  private sealed class SequenceSql(IDbConnectionFactory factory) : DapperSqliteSequenceProvider(factory) {
    public string Update => GetUpdateSequenceSql();
    public string InsertOrUpdate => GetInsertOrUpdateSequenceSql();
    public string Current => GetCurrentSequenceSql();
    public string Reset => GetResetSequenceSql();
  }
}
