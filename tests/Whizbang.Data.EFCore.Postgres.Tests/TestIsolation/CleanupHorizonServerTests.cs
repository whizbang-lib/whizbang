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
/// A test that waits for the cleanup horizon runs on a server whose horizon only such tests move (#3257).
/// </summary>
/// <remarks>
/// <para>
/// Rows a test deletes stay in a rewritten table until no transaction anywhere on the server could still see them.
/// The horizon is the server's, not the database's: on the shared container, any test in any database holding a
/// transaction open keeps it behind, and a test that waits for it gave up after a minute during a full run. These
/// tests show that cause by construction (a transaction is held open, nothing waits on time) and show that the
/// dedicated server is out of its reach.
/// </para>
/// </remarks>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/TestSupport/CleanupHorizonServer.cs</code-under-test>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloat.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class CleanupHorizonServerTests {
  [Before(Test)]
  public async Task SetupAsync() => await SharedPostgresContainer.InitializeAsync();

  /// <summary>
  /// The cause: a transaction held open in one database of the shared server keeps every other database's cleanup
  /// horizon below what that database just deleted, for as long as it stays open.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task ATransactionInAnotherDatabaseOfTheSharedServer_HoldsThisDatabasesHorizonBelowItsDeleteAsync(
      CancellationToken cancellationToken) {
    var holding = await PerTestDatabaseFactory.CreateAsync("hzhold", cancellationToken: cancellationToken);
    var working = await PerTestDatabaseFactory.CreateAsync("hzwork", cancellationToken: cancellationToken);
    try {
      await using var holder = await _holdATransactionAsync(holding.ConnectionString, cancellationToken);

      await using var conn = new NpgsqlConnection(working.ConnectionString);
      await conn.OpenAsync(cancellationToken);
      var deletedThrough = await _deleteRowsAsync(conn, cancellationToken);
      var horizon = await _scalarAsync(conn, "SELECT pg_snapshot_xmin(pg_current_snapshot())::TEXT::BIGINT", cancellationToken);

      await Assert.That(horizon).IsLessThanOrEqualTo(holder.Xid)
        .Because("the oldest transaction running anywhere on the server bounds every database's horizon");
      await Assert.That(horizon).IsLessThan(deletedThrough)
        .Because("so the deleted rows are not removable, and a wait for them lasts as long as the other transaction");
    } finally {
      await PerTestDatabaseFactory.DropAsync(working.Name, cancellationToken: CancellationToken.None);
      await PerTestDatabaseFactory.DropAsync(holding.Name, cancellationToken: CancellationToken.None);
    }
  }

  /// <summary>
  /// The fix: on the cleanup-horizon server the same wait completes while a transaction is still held open on the
  /// shared server, because that transaction is on another server.
  /// </summary>
  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task TheHorizonWait_CompletesOnTheCleanupHorizonServer_WhileTheSharedServerIsHeldAsync(
      CancellationToken cancellationToken) {
    var holding = await PerTestDatabaseFactory.CreateAsync("hzhold", cancellationToken: cancellationToken);
    var working = await CleanupHorizonServer.CreateDatabaseAsync("hzwork", cancellationToken);
    try {
      await using var holder = await _holdATransactionAsync(holding.ConnectionString, cancellationToken);

      await using var conn = new NpgsqlConnection(working.ConnectionString);
      await conn.OpenAsync(cancellationToken);
      var deletedThrough = await _deleteRowsAsync(conn, cancellationToken);
      await TableBloat.WaitUntilTheDeletedRowsAreRemovableAsync(conn, cancellationToken);

      await Assert.That(await _scalarAsync(conn, "SELECT pg_snapshot_xmin(pg_current_snapshot())::TEXT::BIGINT", cancellationToken))
        .IsGreaterThanOrEqualTo(deletedThrough);
      await Assert.That(await holder.StatusAsync(cancellationToken)).IsEqualTo("in progress")
        .Because("the wait completed while the shared server's transaction was still open, so it never depended on it");
    } finally {
      await CleanupHorizonServer.DropDatabaseAsync(working.Name, CancellationToken.None);
      await PerTestDatabaseFactory.DropAsync(holding.Name, cancellationToken: CancellationToken.None);
    }
  }

  /// <summary>A database the server made is dropped from that server, not from the shared container.</summary>
  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task ADatabaseDroppedThroughTheServer_IsGoneFromItAsync(CancellationToken cancellationToken) {
    var database = await CleanupHorizonServer.CreateDatabaseAsync("hzdrop", cancellationToken);
    var server = await CleanupHorizonServer.ConnectionStringAsync(cancellationToken);

    await Assert.That(await _databaseExistsAsync(server, database.Name, cancellationToken)).IsTrue();
    await Assert.That(await _databaseExistsAsync(SharedPostgresContainer.ConnectionString, database.Name, cancellationToken)).IsFalse()
      .Because("the database is on the cleanup-horizon server only");

    await CleanupHorizonServer.DropDatabaseAsync(database.Name, cancellationToken);

    await Assert.That(await _databaseExistsAsync(server, database.Name, cancellationToken)).IsFalse();
  }

  private static async Task<bool> _databaseExistsAsync(string server, string name, CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(server);
    await conn.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name)", conn);
    _ = command.Parameters.AddWithValue(nameof(name), name);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  /// <summary>Fills a table, deletes it, and returns the mark the deleted rows become removable at.</summary>
  private static async Task<long> _deleteRowsAsync(NpgsqlConnection conn, CancellationToken cancellationToken) {
    await using (var churn = new NpgsqlCommand("""
        CREATE TABLE horizon_probe (id INT);
        INSERT INTO horizon_probe SELECT generate_series(1, 1000);
        DELETE FROM horizon_probe;
        """, conn)) {
      await churn.ExecuteNonQueryAsync(cancellationToken);
    }
    return await _scalarAsync(conn, "SELECT pg_snapshot_xmax(pg_current_snapshot())::TEXT::BIGINT", cancellationToken);
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(sql, conn);
    return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  private static async Task<HeldTransaction> _holdATransactionAsync(string connectionString, CancellationToken cancellationToken) {
    var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(cancellationToken);
    var transaction = await conn.BeginTransactionAsync(cancellationToken);
    // A transaction id is what the horizon waits on; a transaction that has written nothing has none until asked.
    await using var assign = new NpgsqlCommand("SELECT pg_current_xact_id()::TEXT::BIGINT", conn, transaction);
    var xid = (long)(await assign.ExecuteScalarAsync(cancellationToken))!;
    return new HeldTransaction(conn, transaction, xid, connectionString);
  }

  /// <summary>A transaction kept open on its own connection until disposed, then rolled back.</summary>
  private sealed class HeldTransaction(
      NpgsqlConnection connection, NpgsqlTransaction transaction, long xid, string connectionString) : IAsyncDisposable {
    public long Xid { get; } = xid;

    /// <summary>The transaction's status as another session on its server sees it.</summary>
    public async Task<string> StatusAsync(CancellationToken cancellationToken) {
      await using var observer = new NpgsqlConnection(connectionString);
      await observer.OpenAsync(cancellationToken);
      await using var status = new NpgsqlCommand($"SELECT pg_xact_status('{Xid}'::xid8)", observer);
      return (string)(await status.ExecuteScalarAsync(cancellationToken))!;
    }

    public async ValueTask DisposeAsync() {
      await transaction.RollbackAsync();
      await transaction.DisposeAsync();
      await connection.DisposeAsync();
    }
  }
}

/// <summary>
/// The guard: a test on the shared container that waits for the cleanup horizon is refused at once, with what to do
/// instead, so no new test can bring the dependency back (#3257).
/// </summary>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloat.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class CleanupHorizonSharedServerRefusalTests : EFCoreTestBase {
  [Test]
  [Timeout(120000)]
  public async Task TheHorizonWait_RefusesADatabaseOnTheSharedServerAsync(CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);

    var refused = await Assert.That(async () => await TableBloat.WaitUntilTheDeletedRowsAreRemovableAsync(conn, cancellationToken))
      .Throws<InvalidOperationException>();

    await Assert.That(refused!.Message).Contains(nameof(EFCoreTestBase.UsesTheCleanupHorizonServer))
      .Because("the refusal names the switch that moves the test to the server whose horizon only such tests move");
  }

  [Test]
  [Timeout(120000)]
  public async Task ManufacturingBloat_RefusesADatabaseOnTheSharedServerAsync(CancellationToken cancellationToken) {
    await Assert.That(async () => await TableBloat.ManufactureAsync(ConnectionString, cancellationToken))
      .Throws<InvalidOperationException>()
      .Because("manufacturing bloat waits for the horizon, so it is refused on the shared server too");
  }
}

/// <summary>
/// The switch: a base-class test that asks for the cleanup-horizon server gets its database there, copied from the
/// run's current template, and can manufacture real bloat on it (#3257).
/// </summary>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreTestBase.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class CleanupHorizonBaseClassTests : EFCoreTestBase {
  protected internal override bool UsesTheCleanupHorizonServer => true;

  [Test]
  [Timeout(300000)]
  public async Task ATestThatAsksForTheServer_GetsACopyOfTheTemplateThereAsync(CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using var setting = new NpgsqlCommand($"SELECT current_setting('{CleanupHorizonServer.SETTING}', true)", conn);
    await using var marker = new NpgsqlCommand("SELECT obj_description('public'::regnamespace, 'pg_namespace')", conn);

    await Assert.That((string?)await setting.ExecuteScalarAsync(cancellationToken)).IsEqualTo(CleanupHorizonServer.DEDICATED);
    await Assert.That((string?)await marker.ExecuteScalarAsync(cancellationToken))
      .IsEqualTo(EFCoreSchemaTemplate.MarkerFor(EFCoreSchemaTemplate.Fingerprint));
  }

  [Test]
  [Timeout(300000)]
  public async Task ATestThatAsksForTheServer_CanManufactureBloatAsync(CancellationToken cancellationToken) {
    await TableBloat.ManufactureAsync(ConnectionString, cancellationToken);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using var kept = new NpgsqlCommand("SELECT count(*) FROM wh_settings WHERE setting_key LIKE 'bloat\\_%'", conn);
    await Assert.That((long)(await kept.ExecuteScalarAsync(cancellationToken))!).IsEqualTo(1500L);
  }
}
