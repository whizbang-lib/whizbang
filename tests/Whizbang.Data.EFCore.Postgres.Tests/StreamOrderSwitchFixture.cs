// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Whizbang.Core.Startup;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Versioning;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2994, question 2c: the stream order switch seen by a release that predates it. A test database holds every migration
/// applied by this build; the fixture makes the release before #2994 out of it by attributing every ledger change except
/// #2994's own (1200 to 1207) and the switch's ledger row to an older library version, so that release's startup gate
/// sees exactly what a fleet that upgraded and then rolled its image back would show it.
/// </summary>
internal static class StreamOrderSwitchFixture {
  /// <summary>The library version of the release before #2994; any readable version below this build's.</summary>
  public const string OLDER_LIBRARY = "0.0.1";

  /// <summary>How the switch's ledger row is named: its prefix, which every name 1207 writes starts with.</summary>
  public const string SWITCH_ROW_PREFIX = "0000_stream order switched to rule 2";

  private const int TIMEOUT_SECONDS = 60;

  /// <summary>
  /// Registers a live instance of this build (its heartbeat metadata names stream order level 1) and asks the gate to
  /// open, as the stream-order-gate maintenance step does. Returns what the gate answered.
  /// </summary>
  public static async Task<string> OpenTheSwitchAsync(NpgsqlConnection conn) {
    await ExecuteAsync(conn, "SELECT record_heartbeat(@i, 'svc', 'this-build', 1, '{\"stream_order_level\": 1}'::jsonb)",
      ("i", (Guid)TrackedGuid.New()));
    return await ScalarAsync<string>(conn, "SELECT wh_open_stream_order_gate()");
  }

  /// <summary>
  /// Makes the store one the release before #2994 left and this build upgraded: every change but 1200 to 1207 and the
  /// switch's row, and every recorded form conversion, is attributed to <see cref="OLDER_LIBRARY"/> with this build's
  /// application version. Returns that release's versions.
  /// </summary>
  public static async Task<VersionSighting> MakeTheReleaseBeforeTheSwitchAsync(NpgsqlConnection conn) {
    var application = await ScalarAsync<string?>(conn, """
      SELECT v.application_version FROM wh_schema_migrations m JOIN wh_schema_versions v ON v.id = m.applied_version_id
      WHERE m.file_name LIKE '1200\_%' LIMIT 1
      """);
    var older = await ScalarAsync<int>(conn, """
      INSERT INTO wh_schema_versions (library_version, application_version) VALUES (@l, @a)
      ON CONFLICT (library_version, application_version) DO UPDATE SET notes = wh_schema_versions.notes
      RETURNING id
      """, ("l", OLDER_LIBRARY), ("a", (object?)application ?? DBNull.Value));
    // The trigger that keeps who applied a change (359) is what a real ledger has; this rewrite of history bypasses it.
    await ExecuteAsync(conn, $"""
      ALTER TABLE wh_schema_migrations DISABLE TRIGGER wh_schema_migrations_applied_by;
      UPDATE wh_schema_migrations SET applied_version_id = @v, version_id = @v
      WHERE file_name !~ '^120[0-7]_' AND file_name NOT LIKE '{SWITCH_ROW_PREFIX}%';
      ALTER TABLE wh_schema_migrations ENABLE TRIGGER wh_schema_migrations_applied_by;
      UPDATE wh_stored_form_migrations SET applied_library_version = @l WHERE applied_library_version IS NOT NULL;
      UPDATE wh_perspective_forms SET applied_library_version = @l WHERE applied_library_version IS NOT NULL;
      """, ("v", older), ("l", OLDER_LIBRARY));
    return new VersionSighting(OLDER_LIBRARY, application);
  }

  /// <summary>The startup verdict the release before #2994 reaches on this store, with the operator's overrides.</summary>
  public static Task<StartupAssessment> AssessAsync(NpgsqlConnection conn, VersionSighting older, SchemaGateOverrides overrides) =>
    PostgresStartupAssessment.AssessAsync(conn, "public",
      new StartupGateInput(older, () => new Dictionary<string, string>(StringComparer.Ordinal), overrides),
      _ => Task.FromResult(true), CancellationToken.None);

  /// <summary>Runs the rollback <paramref name="verdict"/> owes, as the release before #2994's elected migrator does.</summary>
  public static Task<int> RollBackAsync(string connectionString, VersionSighting older, StartupAssessment verdict) =>
    SchemaRollback.ApplyAsync(
      new SchemaRollbackRequest(() => new NpgsqlConnection(connectionString), "public", SchemaInitializationLockKey.Compute("public"),
        older, verdict.Rollback!, TIMEOUT_SECONDS, new Dictionary<string, string>(StringComparer.Ordinal)),
      new FakeTimeProvider(), null, CancellationToken.None);

  /// <summary>Lets the release before #2994 roll back what discards data, as the configuration key does.</summary>
  public static SchemaGateOverrides AllowLossyPlatformRollback { get; } = new(false, false, AllowLossyPlatform: true, AllowLossyApplication: false);

  public static async Task<T> ScalarAsync<T>(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    var result = await cmd.ExecuteScalarAsync();
    return result is DBNull or null ? default! : (T)result;
  }

  public static async Task ExecuteAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
