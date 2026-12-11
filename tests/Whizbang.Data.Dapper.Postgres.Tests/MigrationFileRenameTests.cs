// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Data;
using Whizbang.Data.Dapper.Postgres;
using Whizbang.Data.Postgres;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3010: a shipped migration renumbered (1176 was shipped twice; the second took 1177). A database that applied it under
/// its old name starts the release that renamed it: the Dapper initializer carries the ledger row over to the new name
/// before it reads the ledger, so the file does not run again.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/PostgresSchemaInitializer.cs</code-under-test>
/// <docs>operations/infrastructure/migrations#a-renumbered-migration</docs>
[Category("Integration")]
public class MigrationFileRenameTests {
  private const string OLD_NAME = "1176_AnEventPurgedBeforeItsPositionWasKeptIsPlacedByVerification.sql";
  private const string NEW_NAME = "1177_AnEventPurgedBeforeItsPositionWasKeptIsPlacedByVerification.sql";
  private const string TABLE_SQL = "CREATE TABLE IF NOT EXISTS wh_rename_probe (id int);";
  private const string PROBE_SQL = "-- counts how often this file runs\nINSERT INTO wh_rename_probe VALUES (1);";

  private string? _databaseName;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("dpmigrename")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) { Database = _databaseName }.ConnectionString;
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is null) {
      return;
    }
    try {
      await using var admin = new NpgsqlConnection(SharedPostgresContainer.ConnectionString);
      await admin.OpenAsync();
      await admin.ExecuteAsync($"DROP DATABASE IF EXISTS {_databaseName} WITH (FORCE)");
    } catch (NpgsqlException) {
      // The shared container drops leftovers when it stops.
    }
    _databaseName = null;
  }

  private sealed class Provider(string version, params MigrationScript[] migrations) : IMigrationProvider {
    public string Version => version;
    public string? ReleaseNotes => null;
    public IReadOnlyList<MigrationScript> GetMigrations() => migrations;
  }

  private static MigrationScript _bootstrap() =>
    new PostgresMigrationProvider().GetMigrations().First(m => m.Name.StartsWith("000", StringComparison.Ordinal));

  private Task _initAsync(Provider provider) =>
    new PostgresSchemaInitializer(_connectionString, perspectiveSchemaSql: null, migrationProvider: provider).InitializeSchemaAsync();

  private async Task<T> _scalarAsync<T>(string sql, object? args = null) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();
    return await connection.ExecuteScalarAsync<T>(sql, args) ?? default!;
  }

  [Test]
  public async Task AMigrationAppliedUnderItsOldName_IsCarriedOverToItsNewName_AndNotAppliedAgainAsync() {
    await _initAsync(new Provider("1.0.0-rename", _bootstrap(), new("100_table", TABLE_SQL), new(OLD_NAME, PROBE_SQL)));
    var hash = await _scalarAsync<string>("SELECT content_hash FROM wh_schema_migrations WHERE file_name = @n", new { n = OLD_NAME });

    await _initAsync(new Provider("2.0.0-rename", _bootstrap(), new("100_table", TABLE_SQL), new(NEW_NAME, PROBE_SQL)));

    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_rename_probe")).IsEqualTo(1L)
      .Because("the renamed file is the one the database applied: it is not applied again");
    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_schema_migrations WHERE file_name = @n", new { n = OLD_NAME }))
      .IsEqualTo(0L).Because("no row is left under a name no build defines");
    await Assert.That(await _scalarAsync<string>("SELECT content_hash FROM wh_schema_migrations WHERE file_name = @n", new { n = NEW_NAME }))
      .IsEqualTo(hash);
    await Assert.That(await _scalarAsync<short>("SELECT status FROM wh_schema_migrations WHERE file_name = @n", new { n = NEW_NAME }))
      .IsEqualTo((short)3).Because("the pass found it current under its new name and skipped it (the ledger trigger that keeps who "
        + "applied a change, 359, leaves the applier on a write that keeps the hash; the EF Core test reads it)");
  }

  [Test]
  public async Task AFreshDatabase_AppliesTheRenamedFileOnce_UnderItsNewNameAsync() {
    await _initAsync(new Provider("2.0.0-rename", _bootstrap(), new("100_table", TABLE_SQL), new(NEW_NAME, PROBE_SQL)));
    await _initAsync(new Provider("2.0.0-rename", _bootstrap(), new("100_table", TABLE_SQL), new(NEW_NAME, PROBE_SQL)));

    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_rename_probe")).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_schema_migrations WHERE file_name IN (@o, @n)", new { o = OLD_NAME, n = NEW_NAME }))
      .IsEqualTo(1L);
  }
}
