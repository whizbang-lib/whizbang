// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The statement the PostgreSQL stores run their own SQL through, cancellably, without Dapper (#3136). It must bind and
/// read exactly as Dapper did for them: a value only when the statement names it, a NULL that still has a type, and a
/// row by column name ignoring case, a missing column or a NULL leaving the member as it was.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/PostgresStatement.cs</code-under-test>
[Category("Integration")]
public class PostgresStatementTests : PostgresTestBase {
  [Test]
  [Arguments("SELECT @Id", "Id", true)]
  [Arguments("SELECT @id::uuid", "Id", true)]
  [Arguments("WHERE x = @Id AND y = 1", "Id", true)]
  [Arguments("WHERE x = ANY(@Ids)", "Id", false)]
  [Arguments("WHERE x = @Id_2", "Id", false)]
  [Arguments("WHERE x = @Ids OR y = @Id", "Id", true)]
  [Arguments("SELECT 1", "Id", false)]
  public async Task Names_AParameter_OnlyWhereNoLongerNameContinuesItAsync(string sql, string name, bool named) {
    await Assert.That(PostgresStatement.Names(sql, name)).IsEqualTo(named);
  }

  [Test]
  public async Task Bind_ANullUuid_KeepsItsTypeAsync() {
    // Untyped, a NULL compared with IS NULL is "could not determine data type of parameter"; Dapper typed it.
    using var connection = await ConnectionFactory.CreateConnectionAsync();
    await using var statement = PostgresStatement.On(connection, "SELECT @Maybe IS NULL").Bind("Maybe", (Guid?)null);

    await Assert.That((bool?)await statement.ScalarAsync(CancellationToken.None)).IsTrue();
  }

  [Test]
  public async Task Bind_EachType_RoundTripsAsync() {
    var id = Guid.CreateVersion7();
    var at = new DateTimeOffset(2026, 12, 16, 1, 2, 3, TimeSpan.Zero);
    using var connection = await ConnectionFactory.CreateConnectionAsync();
    await using var statement = PostgresStatement.On(connection,
        "SELECT @G AS g, @N AS n, @L AS l, @I AS i, @S AS s, @NullText AS nt, @At AS at")
      .Bind("G", id).Bind("N", (Guid?)id).Bind("L", long.MaxValue).Bind("I", 42).Bind("S", "text").Bind("NullText", (string?)null).Bind("At", at);

    var rows = await statement.QueryAsync(static row => (
      G: row.Guid("G"), N: row.Guid("n"), L: row.Int64("L"), I: row.Int64("I"), S: row.String("S"), NullText: row.String("nt", "kept"),
      At: row.DateTimeOffset("At")), CancellationToken.None);

    await Assert.That(rows.Count).IsEqualTo(1);
    await Assert.That(rows[0].G).IsEqualTo(id);
    await Assert.That(rows[0].N).IsEqualTo(id);
    await Assert.That(rows[0].L).IsEqualTo(long.MaxValue);
    await Assert.That(rows[0].I).IsEqualTo(42L).Because("an integer column of any width reads as a bigint, as Dapper converted it");
    await Assert.That(rows[0].S).IsEqualTo("text");
    await Assert.That(rows[0].NullText).IsEqualTo("kept").Because("a NULL leaves the member as it was");
    await Assert.That(rows[0].At).IsEqualTo(at);
  }

  [Test]
  public async Task Row_AColumnTheStatementDoesNotSelect_LeavesTheMemberAsItWasAsync() {
    using var connection = await ConnectionFactory.CreateConnectionAsync();
    await using var statement = PostgresStatement.On(connection, "SELECT 1 AS present");

    var rows = await statement.QueryAsync(static row => (
      Guid: row.Guid("Absent"), Text: row.String("Absent", "kept"), Number: row.Int64("Absent", -1), Flag: row.Boolean("Absent", true),
      At: row.DateTimeOffset("Absent"), Present: row.Int64("PRESENT")), CancellationToken.None);

    await Assert.That(rows[0].Guid).IsNull();
    await Assert.That(rows[0].Text).IsEqualTo("kept");
    await Assert.That(rows[0].Number).IsEqualTo(-1L);
    await Assert.That(rows[0].Flag).IsTrue();
    await Assert.That(rows[0].At).IsEqualTo(default);
    await Assert.That(rows[0].Present).IsEqualTo(1L).Because("a column is found by name ignoring case");
  }

  [Test]
  public async Task Row_ABooleanAndTheFirstColumn_AreReadAsync() {
    using var connection = await ConnectionFactory.CreateConnectionAsync();
    await using var statement = PostgresStatement.On(connection,
      "SELECT x.t, x.b FROM (VALUES ('first', true), (NULL, false)) AS x(t, b)");

    var rows = await statement.QueryAsync(static row => (First: row.First(), Flag: row.Boolean("b", true)), CancellationToken.None);

    await Assert.That(rows.Count).IsEqualTo(2);
    await Assert.That(rows[0]).IsEqualTo(("first", true));
    await Assert.That(rows[1]).IsEqualTo(((string?)null, false));
  }

  [Test]
  public async Task Scalar_NoRowAndNull_AreNullAsync() {
    using var connection = await ConnectionFactory.CreateConnectionAsync();
    await using var none = PostgresStatement.On(connection, "SELECT 1 WHERE false");
    await using var nullValue = PostgresStatement.On(connection, "SELECT NULL::bigint");

    await Assert.That(await none.ScalarAsync(CancellationToken.None)).IsNull();
    await Assert.That(await nullValue.ScalarInt64Async(CancellationToken.None)).IsNull();
  }

  [Test]
  public async Task Execute_InATransaction_ReturnsTheRowsItAffected_AndRollsBackWithItAsync() {
    using var connection = await ConnectionFactory.CreateConnectionAsync();
    await using (var create = PostgresStatement.On(connection, "CREATE TABLE statement_probe (id int)")) {
      await create.ExecuteAsync(CancellationToken.None);
    }
    using (var transaction = connection.BeginTransaction()) {
      await using var insert = PostgresStatement.On(connection, "INSERT INTO statement_probe VALUES (1), (2)", transaction);
      await Assert.That(await insert.ExecuteAsync(CancellationToken.None)).IsEqualTo(2);
      transaction.Rollback();
    }
    await using var count = PostgresStatement.On(connection, "SELECT count(*) FROM statement_probe");

    await Assert.That(await count.ScalarInt64Async(CancellationToken.None)).IsEqualTo(0L)
      .Because("the statement ran in the transaction it was given");
  }

  [Test]
  public async Task ACanceledToken_CancelsTheStatementAsync() {
    using var connection = await ConnectionFactory.CreateConnectionAsync();
    await using var statement = PostgresStatement.On(connection, "SELECT pg_sleep(30)");
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();

    await Assert.That(async () => await statement.ScalarAsync(canceled.Token)).Throws<OperationCanceledException>()
      .Because("the stores' statements stay cancellable, as they were through IDbExecutor");
  }
}
