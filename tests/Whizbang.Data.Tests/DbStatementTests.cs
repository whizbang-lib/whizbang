// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Data.Sqlite;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Dapper.Custom;

namespace Whizbang.Data.Tests;

/// <summary>
/// The statement the Dapper base stores run their SQL through, as a plain ADO.NET command, so they run under native AOT
/// (#3150). It must bind and read exactly as Dapper did for them: a value only when the statement names it, a NULL that
/// still has a type, identifiers and instants in the form the provider always stored them in, and a row by column name ignoring
/// case, a missing column or a NULL leaving the member as it was. Run on SQLite, in memory.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Custom/DbStatement.cs</code-under-test>
public sealed class DbStatementTests : IAsyncDisposable {
  private SqliteConnection _connection = null!;

  [Before(Test)]
  public async Task OpenAsync() {
    _connection = new SqliteConnection("Data Source=:memory:");
    await _connection.OpenAsync();
  }

  public ValueTask DisposeAsync() => _connection.DisposeAsync();

  [Test]
  [Arguments("SELECT @Id", "Id", true)]
  [Arguments("SELECT @id", "Id", true)]
  [Arguments("WHERE x = @Id AND y = 1", "Id", true)]
  [Arguments("WHERE x IN (@Ids)", "Id", false)]
  [Arguments("WHERE x = @Id_2", "Id", false)]
  [Arguments("WHERE x = @Ids OR y = @Id", "Id", true)]
  [Arguments("SELECT 1", "Id", false)]
  public async Task Names_AParameter_OnlyWhereNoLongerNameContinuesItAsync(string sql, string name, bool named) {
    await Assert.That(DbStatement.Names(sql, name)).IsEqualTo(named);
  }

  [Test]
  public async Task Bind_AValueTheStatementDoesNotName_IsNotBoundAsync() {
    // Dapper bound only the members a statement names; some providers refuse a parameter the statement does not use.
    var command = _connection.CreateCommand();
    await using var statement = DbStatement.On(command, "SELECT @Present").Bind("Absent", 1).Bind("Present", 2);

    await Assert.That(command.Parameters.Count).IsEqualTo(1);
    await Assert.That(command.Parameters[0].ParameterName).IsEqualTo("Present");
    await Assert.That(await statement.ScalarInt64Async(CancellationToken.None)).IsEqualTo(2L);
  }

  [Test]
  public async Task Bind_IdentifiersAndInstants_InTheProvidersOwnTextForms_AsDapperBoundThemAsync() {
    // Dapper bound a Guid as DbType.Guid and an instant as DbType.DateTimeOffset, never through the SQLite type handlers;
    // Microsoft.Data.Sqlite writes those as its own text forms, which every stored row has.
    var id = Guid.CreateVersion7();
    var at = new DateTimeOffset(2026, 12, 16, 1, 2, 3, TimeSpan.FromHours(-5)).AddTicks(1234567);
    await using var statement = DbStatement.On(_connection, "SELECT @G AS g, typeof(@G) AS gt, @N AS n, @At AS at")
      .Bind("G", id).Bind("N", (Guid?)null).Bind("At", at);

    var rows = await statement.QueryAsync(
      static row => (G: row.GetString("g"), GType: row.GetString("gt"), N: row.GetString("n", "kept"), At: row.GetString("at")), CancellationToken.None);

    await Assert.That(rows[0].G).IsEqualTo(id.ToString().ToUpperInvariant());
    await Assert.That(rows[0].GType).IsEqualTo("text");
    await Assert.That(rows[0].N).IsEqualTo("kept").Because("a null identifier is a NULL");
    await Assert.That(rows[0].At).IsEqualTo(at.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture));
  }

  [Test]
  public async Task Bind_EachType_RoundTripsAsync() {
    var id = Guid.CreateVersion7();
    var at = new DateTimeOffset(2026, 12, 16, 1, 2, 3, TimeSpan.Zero);
    await using var statement = DbStatement.On(_connection,
        "SELECT @G AS g, @N AS n, @L AS l, @I AS i, @S AS s, @NullText AS nt, @At AS at, 1 AS flag")
      .Bind("G", id).Bind("N", (Guid?)id).Bind("L", long.MaxValue).Bind("I", 42).Bind("S", "text").Bind("NullText", (string?)null).Bind("At", at);

    var rows = await statement.QueryAsync(static row => (
      G: row.GetGuid("G"), N: row.GetGuid("n"), L: row.GetInt64("L"), I: row.GetInt64("I"), S: row.GetString("S"), NullText: row.GetString("nt", "kept"),
      At: row.GetDateTimeOffset("At"), Flag: row.GetBoolean("FLAG")), CancellationToken.None);

    await Assert.That(rows.Count).IsEqualTo(1);
    await Assert.That(rows[0].G).IsEqualTo(id).Because("an identifier reads back from the text it was stored as");
    await Assert.That(rows[0].N).IsEqualTo(id);
    await Assert.That(rows[0].L).IsEqualTo(long.MaxValue);
    await Assert.That(rows[0].I).IsEqualTo(42L).Because("an integer column of any width reads as a 64-bit integer, as Dapper converted it");
    await Assert.That(rows[0].S).IsEqualTo("text");
    await Assert.That(rows[0].NullText).IsEqualTo("kept").Because("a NULL leaves the member as it was");
    await Assert.That(rows[0].At).IsEqualTo(at);
    await Assert.That(rows[0].Flag).IsTrue();
  }

  [Test]
  public async Task Row_AColumnTheStatementDoesNotSelect_LeavesTheMemberAsItWasAsync() {
    await using var statement = DbStatement.On(_connection, "SELECT 1 AS present");

    var rows = await statement.QueryAsync(static row => (
      Guid: row.GetGuid("Absent"), Text: row.GetString("Absent", "kept"), Number: row.GetInt64("Absent", -1), Flag: row.GetBoolean("Absent", true),
      At: row.GetDateTimeOffset("Absent"), Present: row.GetInt64("PRESENT")), CancellationToken.None);

    await Assert.That(rows[0].Guid).IsNull();
    await Assert.That(rows[0].Text).IsEqualTo("kept");
    await Assert.That(rows[0].Number).IsEqualTo(-1L);
    await Assert.That(rows[0].Flag).IsTrue();
    await Assert.That(rows[0].At).IsEqualTo(default(DateTimeOffset));
    await Assert.That(rows[0].Present).IsEqualTo(1L).Because("a column is found by name ignoring case");
  }

  [Test]
  public async Task Row_TheFirstColumn_IsReadAsTextOrNullAsync() {
    await using var statement = DbStatement.On(_connection, "SELECT 'first' UNION ALL SELECT NULL");

    var rows = await statement.QueryAsync(static row => row.GetFirst(), CancellationToken.None);

    await Assert.That(rows).IsEquivalentTo(new string?[] { "first", null });
  }

  [Test]
  public async Task Scalar_NoRowAndNull_AreNullAsync() {
    await using var none = DbStatement.On(_connection, "SELECT 1 WHERE 0");
    await using var nullValue = DbStatement.On(_connection, "SELECT NULL");

    await Assert.That(await none.ScalarAsync(CancellationToken.None)).IsNull();
    await Assert.That(await nullValue.ScalarInt64Async(CancellationToken.None)).IsNull();
  }

  [Test]
  public async Task Execute_InATransaction_ReturnsTheRowsItAffected_AndRollsBackWithItAsync() {
    await using (var create = DbStatement.On(_connection, "CREATE TABLE statement_probe (id int)")) {
      await create.ExecuteAsync(CancellationToken.None);
    }
    await using (var transaction = await _connection.BeginTransactionAsync()) {
      await using var insert = DbStatement.On(_connection, "INSERT INTO statement_probe VALUES (1), (2)", transaction);
      await Assert.That(await insert.ExecuteAsync(CancellationToken.None)).IsEqualTo(2);
      await transaction.RollbackAsync();
    }
    await using var count = DbStatement.On(_connection, "SELECT count(*) FROM statement_probe");

    await Assert.That(await count.ScalarInt64Async(CancellationToken.None)).IsEqualTo(0L)
      .Because("the statement ran in the transaction it was given");
  }

  [Test]
  public async Task OnACommand_RunsThatCommandAsync() {
    // A driver hands in its own command (the PostgreSQL driver's attributed one); the statement runs it, with its SQL.
    var command = _connection.CreateCommand();
    await using var statement = DbStatement.On(command, "SELECT 7");

    await Assert.That(await statement.ScalarInt64Async(CancellationToken.None)).IsEqualTo(7L);
    await Assert.That(command.CommandText).IsEqualTo("SELECT 7");
  }

  [Test]
  public async Task ACanceledToken_CancelsTheStatementAsync() {
    await using var statement = DbStatement.On(_connection, "SELECT 1");
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();

    await Assert.That(async () => await statement.ExecuteAsync(canceled.Token)).Throws<OperationCanceledException>()
      .Because("the stores' statements stay cancellable, as they were through IDbExecutor");
  }

  [Test]
  public async Task Arguments_AreRequiredAsync() {
    await Assert.That(() => DbStatement.On((System.Data.IDbConnection)null!, "SELECT 1")).Throws<ArgumentNullException>();
    await Assert.That(() => DbStatement.On((System.Data.Common.DbCommand)null!, "SELECT 1")).Throws<ArgumentNullException>();
    await Assert.That(() => DbStatement.On(_connection, null!)).Throws<ArgumentNullException>();
    await using var statement = DbStatement.On(_connection, "SELECT 1");
    await Assert.That(async () => await statement.QueryAsync<int>(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }
}
