// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Data.Common;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3019, every way a <c>WhizbangNpgsqlCommand</c> runs: a reader, a scalar and a non-query, synchronously and not, with
/// positional parameters (one statement, retried as a batch) and with named ones (any number of statements, retried as
/// one command with the heal in front), each heals a session another client left read-only; inside a transaction each
/// fails once and leaves the session healed, or, on a deliberate default, left as set. A command a data source creates
/// opens its connection as it first runs, keeps it for the next, and closes it with itself.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/WhizbangNpgsqlCommand.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ReadOnlySessionHeal.cs</code-under-test>
/// <docs>fundamentals/workers/transient-database-failures#a-read-only-session</docs>
[Category("Integration")]
[NotInParallel("ReadOnlySessionHeal")]   // the heal's logger and counter are process-wide
public class ReadOnlySessionHealMatrixSqlTests : PostgresTestBase {
  public enum Run { NonQuery, Scalar, Reader }

  [Test]
  [Arguments(Run.NonQuery, false, false)]
  [Arguments(Run.NonQuery, false, true)]
  [Arguments(Run.NonQuery, true, false)]
  [Arguments(Run.NonQuery, true, true)]
  [Arguments(Run.Scalar, false, false)]
  [Arguments(Run.Scalar, false, true)]
  [Arguments(Run.Scalar, true, false)]
  [Arguments(Run.Scalar, true, true)]
  [Arguments(Run.Reader, false, false)]
  [Arguments(Run.Reader, false, true)]
  [Arguments(Run.Reader, true, false)]
  [Arguments(Run.Reader, true, true)]
  public async Task EveryWayACommandRuns_HealsAPoisonedSessionAsync(Run run, bool synchronous, bool positional) {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    await _poisonAsync(pooled);

    await using (var conn = await _openAsync(pooled)) {
      await using var insert = _insert(conn, 5, positional);
      await Assert.That(await _runAsync(insert, run, synchronous)).IsEqualTo(run == Run.NonQuery ? 1 : 5)
        .Because("the statement runs again in one transaction the heal set read-write, and its own result is the answer");
    }

    await Assert.That(await _scalarAsync<long>(ConnectionString, "SELECT count(*) FROM heal_probe")).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<string>(pooled, "SHOW default_transaction_read_only")).IsEqualTo("off");
    _clear(pooled);
  }

  [Test]
  [Arguments(false, false)]
  [Arguments(false, true)]
  [Arguments(true, false)]
  [Arguments(true, true)]
  public async Task InATransaction_AStatementFailsOnce_AndOnlyASessionsDefaultIsHealedAsync(bool synchronous, bool deliberate) {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    var database = new NpgsqlConnectionStringBuilder(ConnectionString).Database!;
    if (deliberate) {
      await _executeAsync(ConnectionString, $"ALTER DATABASE \"{database}\" SET default_transaction_read_only = on");
    } else {
      await _poisonAsync(pooled);
    }
    try {
      await using var conn = await _openAsync(pooled);
      await using (var transaction = await conn.BeginTransactionAsync()) {
        await using var insert = _insert(conn, 6, positional: false);
        insert.Transaction = transaction;
        var failure = await Assert.That(async () => await _runAsync(insert, Run.NonQuery, synchronous)).Throws<PostgresException>();
        await Assert.That(failure!.SqlState).IsEqualTo("25006").Because("a failed transaction cannot run its statement again");
        await transaction.RollbackAsync();
      }
      await using var source = conn.CreateWhizbangCommand();
      source.CommandText = "SELECT current_setting('default_transaction_read_only')";
      await Assert.That(await source.ExecuteScalarAsync()).IsEqualTo(deliberate ? "on" : "off")
        .Because(deliberate ? "a database's own default is deliberate" : "a session's default is healed, for the caller's retry");
    } finally {
      _clear(pooled);
      if (deliberate) {
        await _executeAsync(ConnectionString, $"ALTER DATABASE \"{database}\" RESET default_transaction_read_only");
      }
    }
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task OutsideATransaction_ADatabaseDefault_IsLeftAsSet_AndTheFailureSurfacesAsync(bool synchronous) {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    var database = new NpgsqlConnectionStringBuilder(ConnectionString).Database!;
    await _executeAsync(ConnectionString, $"ALTER DATABASE \"{database}\" SET default_transaction_read_only = on");
    try {
      await using var conn = await _openAsync(pooled);
      await using (var insert = _insert(conn, 7, positional: true)) {
        var failure = await Assert.That(async () => await _runAsync(insert, Run.Scalar, synchronous)).Throws<PostgresException>();
        await Assert.That(failure!.SqlState).IsEqualTo("25006");
        await Assert.That(failure.MessageText).Contains("INSERT").Because("the statement's own failure surfaces, not the heal's");
      }
      await using var idle = conn.CreateWhizbangCommand();
      idle.CommandText = "SELECT current_setting('default_transaction_read_only')";
      await Assert.That(await idle.ExecuteScalarAsync()).IsEqualTo("on")
        .Because("the retry's transaction was rolled back, and the database's default is left as set");
    } finally {
      _clear(pooled);
      await _executeAsync(ConnectionString, $"ALTER DATABASE \"{database}\" RESET default_transaction_read_only");
    }
  }

  [Test]
  public async Task ADataSourceCommand_OpensAsItFirstRuns_KeepsItsConnection_AndClosesItWithItselfAsync() {
    await using var dataSource = NpgsqlDataSource.Create(ConnectionString);

    await using (var unrun = dataSource.CreateWhizbangCommand("SELECT 1")) {
      await Assert.That(unrun.Connection).IsNull().Because("a command that never runs opens nothing");
    }
    NpgsqlConnection opened;
    await using (var command = dataSource.CreateWhizbangCommand("SELECT pg_backend_pid()")) {
      var first = await command.ExecuteScalarAsync();
      opened = command.Connection!;
#pragma warning disable S6966 // the synchronous path is what is under test
      await Assert.That(command.ExecuteScalar()).IsEqualTo(first).Because("the second run is on the connection the first opened");
#pragma warning restore S6966
    }
    await Assert.That(opened.State).IsEqualTo(ConnectionState.Closed).Because("the command closes the connection it opened");
    await using (var twice = dataSource.CreateWhizbangCommand("SELECT 3")) {
      await Assert.That(await twice.ExecuteScalarAsync()).IsEqualTo(3);
      await Assert.That(await twice.ExecuteScalarAsync()).IsEqualTo(3).Because("an asynchronous second run reuses the connection too");
    }

    await using var synchronous = dataSource.CreateWhizbangCommand("SELECT 2");
#pragma warning disable S6966 // the synchronous path is what is under test
    await Assert.That(synchronous.ExecuteScalar()).IsEqualTo(2);
#pragma warning restore S6966
  }

  // ===== Helpers =====

  private static WhizbangNpgsqlCommand _insert(NpgsqlConnection conn, int id, bool positional) {
    var insert = positional
      ? new WhizbangNpgsqlCommand("INSERT INTO heal_probe (id) VALUES ($1) RETURNING id", conn)
      : new WhizbangNpgsqlCommand("INSERT INTO heal_probe (id) VALUES (@id) RETURNING id", conn);
    if (positional) {
      insert.Parameters.Add(new NpgsqlParameter { Value = id });
    } else {
      insert.Parameters.AddWithValue(nameof(id), id);
    }
    return insert;
  }

#pragma warning disable S6966, RCS1261, CA1849 // the synchronous calls are half of what is under test
  private static async Task<int> _runAsync(WhizbangNpgsqlCommand command, Run run, bool synchronous) {
    switch (run) {
      case Run.NonQuery:
        return synchronous ? command.ExecuteNonQuery() : await command.ExecuteNonQueryAsync();
      case Run.Scalar:
        return (int)(synchronous ? command.ExecuteScalar() : await command.ExecuteScalarAsync())!;
      default:
        await using (DbDataReader reader = synchronous ? command.ExecuteReader() : await command.ExecuteReaderAsync()) {
          await reader.ReadAsync();
          return reader.GetInt32(0);
        }
    }
  }
#pragma warning restore S6966, RCS1261, CA1849

  private async Task<string> _pooledWithTableAsync() {
    await _executeAsync(ConnectionString, "CREATE TABLE heal_probe (id INTEGER PRIMARY KEY)");
    return new NpgsqlConnectionStringBuilder(ConnectionString) {
      NoResetOnClose = true,
      MaxPoolSize = 1,
      ApplicationName = "heal-" + Guid.NewGuid().ToString("N")[..12],
    }.ConnectionString;
  }

  private static Task _poisonAsync(string pooled) => _executeAsync(pooled, "SET default_transaction_read_only = on");

  private static async Task<NpgsqlConnection> _openAsync(string connectionString) {
    var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static void _clear(string pooled) {
    using var conn = new NpgsqlConnection(pooled);
    NpgsqlConnection.ClearPool(conn);
  }

  private static async Task _executeAsync(string connectionString, string sql) {
    await using var conn = await _openAsync(connectionString);
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(string connectionString, string sql) {
    await using var conn = await _openAsync(connectionString);
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = sql;
    return (T)(await cmd.ExecuteScalarAsync())!;
  }
}
