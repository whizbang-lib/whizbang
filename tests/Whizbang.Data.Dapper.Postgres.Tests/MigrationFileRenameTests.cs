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

  /// <summary>Every rename names a file the build ships under its new name, and none under its old one.</summary>
  [Test]
  public async Task EveryRename_NamesAFileShippedUnderItsNewName_AndNoneUnderItsOldOneAsync() {
    var shipped = new PostgresMigrationProvider().GetMigrations().Select(m => m.Name).ToHashSet(StringComparer.Ordinal);

    await Assert.That(MigrationFileRenames.Renamed).IsNotEmpty();
    foreach (var (old, renamed) in MigrationFileRenames.Renamed) {
      // The Dapper provider names a file without its extension.
      await Assert.That(shipped).Contains(renamed[..^".sql".Length]);
      await Assert.That(shipped).DoesNotContain(old[..^".sql".Length]);
    }
    await Assert.That(MigrationFileRenames.Renamed[OLD_NAME]).IsEqualTo(NEW_NAME);
  }

  /// <summary>A rename with nothing to rename, or whose new name is already recorded, writes nothing.</summary>
  [Test]
  public async Task ARename_WithNothingToRename_OrItsNewNameAlreadyRecorded_WritesNothingAsync() {
    await _initAsync(new Provider("2.0.0-rename", _bootstrap(), new("100_table", TABLE_SQL), new(NEW_NAME, PROBE_SQL)));
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();
    await connection.ExecuteAsync(
      "INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status) SELECT @o, content_hash, version_id, status FROM wh_schema_migrations WHERE file_name = @n",
      new { o = OLD_NAME, n = NEW_NAME });

    var none = await MigrationFileRenames.ApplyAsync(connection, "public", new Dictionary<string, string>(), null);
    var taken = await MigrationFileRenames.ApplyAsync(connection, "public");

    await Assert.That(none).IsEqualTo(0);
    await Assert.That(taken).IsEqualTo(0).Because("the new name is recorded already; the old row is left for an operator to remove");
  }

  /// <summary>The rename on its own: it moves the row, says how many it moved, and refuses a missing argument.</summary>
  [Test]
  public async Task ARename_MovesTheRow_AndRefusesAMissingArgumentAsync() {
    await _initAsync(new Provider("1.0.0-rename", _bootstrap(), new("100_table", TABLE_SQL), new(OLD_NAME, PROBE_SQL)));
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();

    var moved = await MigrationFileRenames.ApplyAsync(connection, "public", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    await Assert.That(moved).IsEqualTo(1);
    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_schema_migrations WHERE file_name = @n", new { n = NEW_NAME }))
      .IsEqualTo(1L);
    await Assert.That(async () => await MigrationFileRenames.ApplyAsync(null!, "public")).Throws<ArgumentNullException>();
    await Assert.That(async () => await MigrationFileRenames.ApplyAsync(connection, "public", null!, null)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// A rename given without the extension is carried over as given: no name is shortened, so a row whose name only
  /// looks like the given one cut short is left alone.
  /// </summary>
  [Test]
  public async Task ARename_GivenWithoutTheExtension_MovesThatRowAlone_AsGivenAsync() {
    const string OLD_BARE = "100_old_probe_name";
    const string NEW_BARE = "100_new_probe_name";
    await _initAsync(new Provider("1.0.0-rename", _bootstrap(), new("100_table", TABLE_SQL)));
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();
    foreach (var name in new[] { OLD_BARE, OLD_BARE[..^".sql".Length] }) {
      await connection.ExecuteAsync(
        "INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status) SELECT @o, content_hash, version_id, status FROM wh_schema_migrations WHERE file_name = '100_table'",
        new { o = name });
    }

    var moved = await MigrationFileRenames.ApplyAsync(connection, "public",
      new Dictionary<string, string>(StringComparer.Ordinal) { [OLD_BARE] = NEW_BARE }, null);

    await Assert.That(moved).IsEqualTo(1).Because("the one pair, given without the extension, is renamed once");
    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_schema_migrations WHERE file_name = @n", new { n = NEW_BARE }))
      .IsEqualTo(1L);
    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_schema_migrations WHERE file_name = @n", new { n = OLD_BARE[..^".sql".Length] }))
      .IsEqualTo(1L).Because("the given name does not end in \".sql\", so nothing is cut from it and this row is not the rename's");
  }

  /// <summary>The Dapper initializer records a shipped file without its extension; that form is carried over too.</summary>
  [Test]
  public async Task AMigrationAppliedUnderItsOldBareName_IsCarriedOverToItsNewBareNameAsync() {
    var (oldBare, newBare) = (OLD_NAME[..^".sql".Length], NEW_NAME[..^".sql".Length]);
    await _initAsync(new Provider("1.0.0-rename", _bootstrap(), new("100_table", TABLE_SQL), new(oldBare, PROBE_SQL)));

    await _initAsync(new Provider("2.0.0-rename", _bootstrap(), new("100_table", TABLE_SQL), new(newBare, PROBE_SQL)));

    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_rename_probe")).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_schema_migrations WHERE file_name = @n", new { n = newBare }))
      .IsEqualTo(1L);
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
