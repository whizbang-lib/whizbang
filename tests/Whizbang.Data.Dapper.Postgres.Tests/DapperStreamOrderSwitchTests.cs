// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2994, question 2c, on the Dapper driver, whose migration ledger has no owner column: the pass records each library
/// migration's reversal, and opening the stream order switch records the switch in that ledger as a lossy change of the
/// release that applied 1200, whose reverse script clears it.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1207_AReleaseBeforeTheStreamOrderSwitchStandsDownOnceItOpens.sql</code-under-test>
/// <docs>fundamentals/event-store/origin-version-order#rolling-the-image-back-after-the-switch</docs>
public class DapperStreamOrderSwitchTests {
  private PerTestDatabase _database;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _database = await PerTestDatabaseFactory.CreateAsync("dapper_oswitch");
  }

  [After(Test)]
  public async Task TeardownAsync() {
    NpgsqlConnection.ClearAllPools();
    await PerTestDatabaseFactory.DropAsync(_database.Name);
  }

  [Test]
  public async Task OpeningTheSwitch_RecordsItInALedgerWithNoOwnerColumn_AsALossyChangeOfTheReleaseThatApplied1200Async() {
    await new PostgresSchemaInitializer(_database.ConnectionString).InitializeSchemaAsync();
    await using var db = new NpgsqlConnection(_database.ConnectionString);
    await db.ExecuteAsync("SELECT record_heartbeat(@i, 'svc', 'this-build', 1, '{\"stream_order_level\": 1}'::jsonb)",
      new { i = (Guid)TrackedGuid.New() });

    var opened = await db.ExecuteScalarAsync<string>("SELECT wh_open_stream_order_gate()");
    var (name, reversal, appliedBy, downSql) = await db.QuerySingleAsync<(string Name, string Reversal, int AppliedBy, string DownSql)>("""
      SELECT file_name, reversal, applied_version_id, down_sql FROM wh_schema_migrations
      WHERE file_name LIKE '0000_stream order switched to rule 2%'
      """);
    var applierOf1200 = await db.ExecuteScalarAsync<int>(
      "SELECT applied_version_id FROM wh_schema_migrations WHERE file_name LIKE '1200\\_%'");

    await Assert.That(opened).IsEqualTo("opened");
    await Assert.That(await db.ExecuteScalarAsync<string>("SELECT reversal FROM wh_schema_migrations WHERE file_name LIKE '1204\\_%'"))
      .IsEqualTo("lossy").Because("the pass records each library migration's reversal");
    await Assert.That(reversal).IsEqualTo("lossy");
    await Assert.That(appliedBy).IsEqualTo(applierOf1200);
    await Assert.That(name).Contains("Whizbang:Startup:Platform:AllowLossyRollback=true");

    await db.ExecuteAsync(downSql);

    await Assert.That(await db.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_settings WHERE setting_key = 'stream_order_rule'"))
      .IsEqualTo(0L).Because("the switch's reverse script clears the switch");
  }
}
