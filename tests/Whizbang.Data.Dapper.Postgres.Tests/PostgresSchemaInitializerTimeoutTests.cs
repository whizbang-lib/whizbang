// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Data;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Issue #3199: every schema initialization command in <see cref="PostgresSchemaInitializer"/> uses the schema
/// budget (<see cref="SchemaCommandTimeout"/>: ten minutes by default, or the initialization connection string's
/// <c>Command Timeout</c>), never hard-coded 30-second or 10-second timeouts.
/// </summary>
/// <docs>operations/configuration/configuration-reference#command-timeouts</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/PostgresSchemaInitializer.cs</code-under-test>
[Category("Integration")]
public class PostgresSchemaInitializerTimeoutTests : PostgresTestBase {
  private sealed class CustomMigrationProvider(string version, MigrationScript[] migrations) : IMigrationProvider {
    public string Version => version;
    public string? ReleaseNotes => null;
    public IReadOnlyList<MigrationScript> GetMigrations() => migrations;
  }

  private static MigrationScript _bootstrapMigration() =>
    new PostgresMigrationProvider().GetMigrations()
      .First(m => m.Name.StartsWith("000", StringComparison.Ordinal));

  [Test]
  public async Task InitializeSchemaAsync_MigrationOutlastingThirtySeconds_SucceedsUnderDefaultSchemaBudgetAsync() {
    var slow = new MigrationScript("990_slow_migration",
      "SELECT pg_sleep(31); CREATE TABLE IF NOT EXISTS wh_timeout_probe (id INT PRIMARY KEY);");
    var provider = new CustomMigrationProvider("9.9.99-timeout", [_bootstrapMigration(), slow]);

    // Default connection string has no Command Timeout, so SchemaCommandTimeout resolves to 600s.
    var initializer = new PostgresSchemaInitializer(ConnectionString, perspectiveSchemaSql: null, migrationProvider: provider);
    await initializer.InitializeSchemaAsync();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var exists = await conn.ExecuteScalarAsync<bool>(
      "SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'wh_timeout_probe')");
    await Assert.That(exists).IsTrue()
      .Because("a migration running past 30s must complete under the 600s schema budget");
  }

  [Test]
  public async Task InitializeSchemaAsync_MigrationExceedingConfiguredTimeoutBudget_FailsAndSucceedsUnderBudgetAsync() {
    var slow = new MigrationScript("991_budget_probe",
      "SELECT pg_sleep(3); CREATE TABLE IF NOT EXISTS wh_budget_probe (id INT PRIMARY KEY);");
    var provider = new CustomMigrationProvider("9.9.99-budget", [_bootstrapMigration(), slow]);

    var shortConn = new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 1 }.ConnectionString;
    var shortInit = new PostgresSchemaInitializer(shortConn, perspectiveSchemaSql: null, migrationProvider: provider);

    Exception? failure = null;
    try {
      await shortInit.InitializeSchemaAsync();
    } catch (Exception ex) {
      failure = ex;
    }
    await Assert.That(failure).IsNotNull()
      .Because("with Command Timeout=1, a 3s migration exceeds the schema budget rather than ignoring it via a hard-coded 30s");

    var ampleConn = new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 10 }.ConnectionString;
    var ampleInit = new PostgresSchemaInitializer(ampleConn, perspectiveSchemaSql: null, migrationProvider: provider);
    await ampleInit.InitializeSchemaAsync();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var exists = await conn.ExecuteScalarAsync<bool>(
      "SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'wh_budget_probe')");
    await Assert.That(exists).IsTrue();
  }

  [Test]
  public async Task InitializeSchemaAsync_PerspectiveDdl_RespectsConfiguredTimeoutBudgetAsync() {
    var entries = new[] {
      new KeyValuePair<string, string>(
        "SlowPerspective",
        "SELECT pg_sleep(3); CREATE TABLE IF NOT EXISTS wh_per_slow_probe (id UUID PRIMARY KEY);"),
    };
    var provider = new CustomMigrationProvider("9.9.99-persp", [_bootstrapMigration()]);

    var shortConn = new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 1 }.ConnectionString;
    var shortInit = new PostgresSchemaInitializer(shortConn, entries, provider);

    Exception? failure = null;
    try {
      await shortInit.InitializeSchemaAsync();
    } catch (Exception ex) {
      failure = ex;
    }
    await Assert.That(failure).IsNotNull()
      .Because("perspective DDL must honor the configured schema timeout budget rather than hard-coding 30s");

    var ampleConn = new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 10 }.ConnectionString;
    var ampleInit = new PostgresSchemaInitializer(ampleConn, entries, provider);
    await ampleInit.InitializeSchemaAsync();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var exists = await conn.ExecuteScalarAsync<bool>(
      "SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'wh_per_slow_probe')");
    await Assert.That(exists).IsTrue();
  }

  [Test]
  public async Task InitializeSchemaAsync_ExplicitCommandTimeoutOverride_SupersedesConnectionStringBudgetAsync() {
    var slow = new MigrationScript("992_override_probe",
      "SELECT pg_sleep(3); CREATE TABLE IF NOT EXISTS wh_override_probe (id INT PRIMARY KEY);");
    var provider = new CustomMigrationProvider("9.9.99-override", [_bootstrapMigration(), slow]);

    var initializer = new PostgresSchemaInitializer(ConnectionString, perspectiveSchemaSql: null, migrationProvider: provider) {
      CommandTimeoutSeconds = 1,
    };

    Exception? failure = null;
    try {
      await initializer.InitializeSchemaAsync();
    } catch (Exception ex) {
      failure = ex;
    }
    await Assert.That(failure).IsNotNull()
      .Because("explicit CommandTimeoutSeconds must override the 600s default resolved from the connection string");
  }
}
