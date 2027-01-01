// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Squeeze;

/// <summary>
/// What the real pg_squeeze does with a column whose default PostgreSQL never wrote into the older rows (#3442): the
/// facts the guard in <c>TableMaintenanceSql.SqueezeAndAnalyzeAsync</c> stands on. Adding and dropping an empty column
/// once protects the table across every later squeeze, because the dropped column's catalog row never goes away.
/// </summary>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
[Category("Integration")]
[Category("Docker")]
[Category("Shard4")]
public class PgSqueezeUnwrittenDefaultTests {
  private static DedicatedPostgresServer? _server;

  /// <summary>Starts the class's server with pg_squeeze and amcheck.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the server is ready.</returns>
  [Before(Class)]
  public static async Task ProvisionAsync(CancellationToken cancellationToken) {
    _server = await PgSqueezeServer.StartAsync(cancellationToken);
  }

  /// <summary>Removes the class's server.</summary>
  /// <returns>A task that completes when the container is gone.</returns>
  [After(Class)]
  public static async Task RemoveAsync() {
    if (_server is not null) {
      await _server.DisposeAsync();
    }
  }

  // A database for each test: pg_squeeze runs one squeeze at a time in a database, and one asked for meanwhile returns
  // having done nothing but warn.
  private string _database = "";

  /// <summary>Creates the test's database with both extensions.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the database is ready.</returns>
  [Before(Test)]
  public async Task CreateDatabaseAsync(CancellationToken cancellationToken) {
    var name = $"squeeze_{Guid.NewGuid():N}";
    _database = _server!.ConnectionString;
    await _execAsync($"CREATE DATABASE {name}", cancellationToken);
    _database = new NpgsqlConnectionStringBuilder(_server.ConnectionString) { Database = name }.ConnectionString;
    await _execAsync("CREATE EXTENSION pg_squeeze; CREATE EXTENSION amcheck", cancellationToken);
  }

  private async Task _execAsync(string sql, CancellationToken ct) {
    await using var db = new NpgsqlConnection(_database);
    await db.OpenAsync(ct);
    await using var command = new NpgsqlCommand(sql, db) { CommandTimeout = 0 };
    _ = await command.ExecuteNonQueryAsync(ct);
  }

  private async Task<T> _scalarAsync<T>(string sql, CancellationToken ct) {
    await using var db = new NpgsqlConnection(_database);
    await db.OpenAsync(ct);
    await using var command = new NpgsqlCommand(sql, db);
    return (T)(await command.ExecuteScalarAsync(ct))!;
  }

  // A thousand rows older than a column added by a constant default, which a key, an expression index and a partial
  // index's predicate then read.
  private Task _createAsync(string table, CancellationToken ct) => _execAsync($"""
    CREATE TABLE {table} (id int PRIMARY KEY, v int);
    INSERT INTO {table} SELECT g, g FROM generate_series(1, 1000) g;
    ALTER TABLE {table} ADD COLUMN k int NOT NULL DEFAULT 7;
    CREATE UNIQUE INDEX {table}_key ON {table} (id, k);
    CREATE INDEX {table}_expression ON {table} ((k + 1));
    CREATE INDEX {table}_partial ON {table} (id) WHERE k = 7;
    """, ct);

  private async Task _squeezeAsync(string table, CancellationToken ct) {
    var file = $"SELECT relfilenode FROM pg_class WHERE oid = '{table}'::regclass";
    var before = await _scalarAsync<uint>(file, ct);
    await _execAsync($"SELECT squeeze.squeeze_table('public', '{table}', NULL, NULL, NULL)", ct);
    await Assert.That(await _scalarAsync<uint>(file, ct)).IsNotEqualTo(before).Because("the squeeze rewrote the table");
  }

  // amcheck reads each index against the heap and raises on an entry the heap does not have.
  private Task _requireIntactAsync(string table, CancellationToken ct) => _execAsync(
    $"SELECT bt_index_check(i, true) FROM unnest(ARRAY['{table}_key', '{table}_expression', '{table}_partial']::regclass[]) i", ct);

  [Test]
  [Timeout(300_000)]
  public async Task AddingAndDroppingAnEmptyColumnOnce_ProtectsTheTable_AcrossEveryLaterSqueezeAsync(CancellationToken cancellationToken) {
    const string TABLE = "guarded";
    await _createAsync(TABLE, cancellationToken);
    await _execAsync($"ALTER TABLE {TABLE} ADD COLUMN spare int; ALTER TABLE {TABLE} DROP COLUMN spare", cancellationToken);

    for (var squeeze = 1; squeeze <= 3; squeeze++) {
      await _squeezeAsync(TABLE, cancellationToken);
      await _requireIntactAsync(TABLE, cancellationToken);
      await Assert.That(await _scalarAsync<bool>($"""
          SELECT bool_or(atthasmissing) AND bool_or(attisdropped) FROM pg_attribute WHERE attrelid = '{TABLE}'::regclass AND attnum > 0
          """, cancellationToken)).IsTrue().Because("the rewrite clears neither the unwritten default nor the dropped column");
      await _execAsync($"UPDATE {TABLE} SET v = v + 1 WHERE id % 2 = 0; DELETE FROM {TABLE} WHERE id = {squeeze}", cancellationToken);
    }

    await _execAsync($"INSERT INTO {TABLE} (id, v) VALUES (500, -1) ON CONFLICT (id, k) DO UPDATE SET v = EXCLUDED.v", cancellationToken);
    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {TABLE} WHERE id = 500", cancellationToken)).IsEqualTo(1L)
      .Because("an upsert still finds the older row by its key");
  }

  [Test]
  [Timeout(300_000)]
  public async Task AColumnAddedByDefaultAfterTheGuard_IsProtectedToo_EvenAfterAVacuumFullAsync(CancellationToken cancellationToken) {
    const string TABLE = "guarded_later";
    await _createAsync(TABLE, cancellationToken);
    await _execAsync($"ALTER TABLE {TABLE} ADD COLUMN spare int; ALTER TABLE {TABLE} DROP COLUMN spare", cancellationToken);
    await _squeezeAsync(TABLE, cancellationToken);
    await _execAsync($"VACUUM FULL {TABLE}", cancellationToken);
    await _execAsync($"ALTER TABLE {TABLE} ADD COLUMN later int NOT NULL DEFAULT 9; CREATE UNIQUE INDEX {TABLE}_later ON {TABLE} (id, later)",
      cancellationToken);

    await _squeezeAsync(TABLE, cancellationToken);

    await _requireIntactAsync(TABLE, cancellationToken);
    await _execAsync($"SELECT bt_index_check('{TABLE}_later', true)", cancellationToken);
  }

  /// <summary>
  /// The server's list of output plugins is not shown to every role: one that may not read it is told nothing, and the
  /// reading does not fail.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  /// <code-under-test>src/Whizbang.Data.Postgres/PgSqueezePrerequisites.cs</code-under-test>
  [Test]
  [Timeout(300_000)]
  public async Task ARoleThatMayNotReadTheServersPlugins_ReadsTheOtherPrerequisitesAsync(CancellationToken cancellationToken) {
    await _createAsync("wh_plain", cancellationToken);
    var role = $"plain_{Guid.NewGuid():N}";
    var secret = Guid.NewGuid().ToString("N");
    await _execAsync($"CREATE ROLE {role} LOGIN PASSWORD '{secret}'", cancellationToken);
    await using var db = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_database) { Username = role, Password = secret }.ConnectionString);
    await db.OpenAsync(cancellationToken);

    var facts = await PgSqueezePrerequisites.ReadAsync(db, "wh_plain", cancellationToken);

    await Assert.That(facts.OutputPluginLibraries).IsNull();
    await Assert.That(facts.Role).IsEqualTo(role);
    await Assert.That(facts.WalLevel).IsEqualTo("logical");
  }

  /// <summary>
  /// The path every squeeze takes, with the real prerequisites and the real pg_squeeze: the table is made safe, squeezed,
  /// and its indexes are read and recorded as sound.
  /// </summary>
  /// <code-under-test>src/Whizbang.Data.Postgres/TableMaintenanceSql.cs</code-under-test>
  [Test]
  [Timeout(300_000)]
  public async Task TheFrameworksSqueeze_LeavesATableWithAnUnwrittenDefaultSoundAsync(CancellationToken cancellationToken) {
    const string TABLE = "wh_guarded";
    await _execAsync("""
      CREATE TABLE wh_settings (setting_key text PRIMARY KEY);
      CREATE TABLE wh_index_checks (index_name text PRIMARY KEY, table_name text, filenode bigint, checked_at timestamptz);
      CREATE TABLE wh_squeeze_stops (table_name text PRIMARY KEY, index_name text, blank_entries bigint, stopped_at timestamptz);
      """, cancellationToken);
    await _createAsync(TABLE, cancellationToken);
    await using var db = new NpgsqlConnection(_database);
    await db.OpenAsync(cancellationToken);

    var columns = await _scalarAsync<short>($"SELECT relnatts FROM pg_class WHERE oid = '{TABLE}'::regclass", cancellationToken);

    for (var squeeze = 0; squeeze < 3; squeeze++) {
      await Assert.That(await TableMaintenanceSql.SqueezeAndAnalyzeAsync(
        db, "", TABLE, SqueezeLockTimeouts.Default, PgSqueezePrerequisites.Unmet, cancellationToken)).IsNull();
      await _requireIntactAsync(TABLE, cancellationToken);
      await Assert.That((int)await _scalarAsync<short>($"SELECT relnatts FROM pg_class WHERE oid = '{TABLE}'::regclass", cancellationToken))
        .IsEqualTo(columns + 1).Because("the table is made safe once, and a dropped column never goes away");
    }

    await Assert.That(await _scalarAsync<string>("SELECT string_agg(index_name, ',' ORDER BY index_name) FROM wh_index_checks", cancellationToken))
      .IsEqualTo("wh_guarded_expression,wh_guarded_key,wh_guarded_partial");
  }
}
