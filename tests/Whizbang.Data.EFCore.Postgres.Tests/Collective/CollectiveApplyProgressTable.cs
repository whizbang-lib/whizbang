// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// Creates the collective apply progress table (#1969) in a test database that runs no migrations, from the migration
/// that defines it, so a fixture's table can never drift from the one a migrated database holds; and the stamp tables,
/// columns and functions migration 1352 adds (#3028), with the stamping gate open, as a new database has it.
/// </summary>
internal static class CollectiveApplyProgressTable {
  private const string CREATE = "CREATE TABLE IF NOT EXISTS";

  /// <summary>Creates the table in <paramref name="schema"/> over <paramref name="connection"/>.</summary>
  public static async Task CreateAsync(NpgsqlConnection connection, string schema = "public") {
    var migration = new PostgresMigrationProvider(typeof(PostgresMigrationProvider).Assembly, schema)
      .GetMigration("279_CollectiveApplyProgress")!.Sql;
    var start = migration.IndexOf(CREATE + " " + schema + ".wh_collective_apply_progress", StringComparison.Ordinal);
    var end = migration.IndexOf(");", start, StringComparison.Ordinal) + 2;
    await using (var command = new NpgsqlCommand(migration[start..end], connection)) {
      await command.ExecuteNonQueryAsync();
    }
    var stamping = new PostgresMigrationProvider(typeof(PostgresMigrationProvider).Assembly, schema)
      .GetMigration("1352_ACollectiveApplyStampsTheRecordsItReaches")!.Sql;
    var statements = new List<string> {
      $"CREATE TABLE IF NOT EXISTS {schema}.wh_settings (setting_key TEXT PRIMARY KEY, setting_value TEXT, value_type TEXT, "
        + "description TEXT, updated_at TIMESTAMPTZ, updated_by TEXT)",
      $"INSERT INTO {schema}.wh_settings (setting_key, setting_value) VALUES ('collective_stamping', '1') ON CONFLICT DO NOTHING",
      _span(stamping, "CREATE SEQUENCE IF NOT EXISTS", ";"),
      _span(stamping, $"CREATE TABLE IF NOT EXISTS {schema}.wh_collective_models", ");"),
      _span(stamping, $"CREATE TABLE IF NOT EXISTS {schema}.wh_collective_stamps", ");"),
      _span(stamping, $"ALTER TABLE {schema}.wh_collective_apply_progress", ";"),
      _span(stamping, "CREATE UNIQUE INDEX IF NOT EXISTS ux_collective_apply_progress_apply_id", ";"),
      _span(stamping, $"CREATE OR REPLACE FUNCTION {schema}._wh_collective_stamping_in_force", "$$ LANGUAGE sql STABLE;"),
      _span(stamping, $"CREATE OR REPLACE FUNCTION {schema}.wh_collective_model_key", "$$ LANGUAGE plpgsql;"),
    };
    foreach (var statement in statements) {
      await using var command = new NpgsqlCommand(statement, connection);
      await command.ExecuteNonQueryAsync();
    }
  }

  // The statement of the migration that starts at <paramref name="from"/> and ends with <paramref name="through"/>.
  private static string _span(string migration, string from, string through) {
    var start = migration.IndexOf(from, StringComparison.Ordinal);
    if (start < 0) {
      throw new InvalidOperationException($"Migration 1352 has no statement starting '{from}'.");
    }
    var end = migration.IndexOf(through, start, StringComparison.Ordinal) + through.Length;
    return migration[start..end];
  }
}
