// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestIsolation;

/// <summary>
/// #3253: a dropped test database leaves nothing in the test process. Npgsql keeps a data source, with the database's type
/// catalog, for every connection string a connection was ever made from; over a full run of this project that was
/// gigabytes, the process was killed for memory, and the statements running beside it stalled past their timeout first.
/// </summary>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/TestSupport/NpgsqlPools.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class DroppedDatabasePoolTests {
  [Test]
  public async Task ADroppedDatabase_LeavesNoPoolBehindAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await EFCoreSchemaTemplate.CreateDatabaseAsync("pools");
    var other = await EFCoreSchemaTemplate.CreateDatabaseAsync("poolsother");
    try {
      foreach (var connectionString in new[] {
        database.ConnectionString,
        new NpgsqlConnectionStringBuilder(database.ConnectionString) { ApplicationName = "second" }.ConnectionString,
        other.ConnectionString,
      }) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
      }
      await Assert.That(NpgsqlPools.CountFor(database.Name)).IsGreaterThanOrEqualTo(2)
        .Because("precondition: Npgsql holds a pool for each connection string used");

      await PerTestDatabaseFactory.DropAsync(database.Name);

      await Assert.That(NpgsqlPools.CountFor(database.Name)).IsEqualTo(0)
        .Because("the database is gone, so nothing will ever connect to it again");
      await Assert.That(NpgsqlPools.CountFor(other.Name)).IsGreaterThanOrEqualTo(1)
        .Because("another test's database keeps its pools");
    } finally {
      await PerTestDatabaseFactory.DropAsync(other.Name);
    }
  }
}
