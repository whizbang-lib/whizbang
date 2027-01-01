// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Whizbang.Core.Startup;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Versioning;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #3063: perspective record lives seen by a release that predates them. A test database holds every migration applied by
/// this build; the fixture makes the release before #3063 out of it by attributing every ledger change except 1350 and
/// the lives row to an older library version, so that release's startup gate sees what a fleet that upgraded and then
/// rolled its image back would show it.
/// </summary>
internal static class PerspectiveLivesStandDownFixture {
  /// <summary>The library version of the release before #3063; any readable version below this build's.</summary>
  public const string OLDER_LIBRARY = "0.0.1";

  /// <summary>How the lives row is named: its prefix, which every name 1350 writes starts with.</summary>
  public const string LIVES_ROW_PREFIX = "0000_perspective records keep lives";

  private const int TIMEOUT_SECONDS = 60;

  /// <summary>
  /// Registers a live instance of this build (its heartbeat names perspective lives level 1) and asks the lives gate,
  /// as the perspective-lives-gate maintenance step does. Returns what the gate answered.
  /// </summary>
  public static async Task<string> OpenTheGateAsync(NpgsqlConnection conn) {
    await ExecuteAsync(conn, "SELECT record_heartbeat(@i, 'svc', 'this-build', 1, '{\"perspective_lives_level\": 1}'::jsonb)",
      ("i", (Guid)TrackedGuid.New()));
    return await ScalarAsync<string>(conn, "SELECT wh_open_perspective_lives_gate()");
  }

  /// <summary>
  /// Makes the store one the release before #3063 left and this build upgraded: every change but 1350 and the lives row
  /// is attributed to <see cref="OLDER_LIBRARY"/> with this build's application version. Returns that release's versions.
  /// </summary>
  public static Task<VersionSighting> MakeTheReleaseBeforeLivesAsync(NpgsqlConnection conn) =>
    MakeTheReleaseBeforeAsync(conn, "1350", LIVES_ROW_PREFIX);

  /// <summary>
  /// Makes the store one the release before a fleet-wide change left and this build upgraded: every change but migration
  /// <paramref name="migration"/> and the ledger row named <paramref name="rowPrefix"/> is attributed to
  /// <see cref="OLDER_LIBRARY"/> with this build's application version. Returns that release's versions.
  /// </summary>
  public static async Task<VersionSighting> MakeTheReleaseBeforeAsync(NpgsqlConnection conn, string migration, string rowPrefix) {
    var application = await ScalarAsync<string?>(conn, """
      SELECT v.application_version FROM wh_schema_migrations m JOIN wh_schema_versions v ON v.id = m.applied_version_id
      WHERE m.file_name LIKE @m LIMIT 1
      """, ("m", migration + "\\_%"));
    var older = await ScalarAsync<int>(conn, """
      INSERT INTO wh_schema_versions (library_version, application_version) VALUES (@l, @a)
      ON CONFLICT (library_version, application_version) DO UPDATE SET notes = wh_schema_versions.notes
      RETURNING id
      """, ("l", OLDER_LIBRARY), ("a", (object?)application ?? DBNull.Value));
    await ExecuteAsync(conn, """
      ALTER TABLE wh_schema_migrations DISABLE TRIGGER wh_schema_migrations_applied_by;
      UPDATE wh_schema_migrations SET applied_version_id = @v, version_id = @v
      WHERE file_name !~ ('^' || @m || '_') AND file_name NOT LIKE (@p || '%');
      ALTER TABLE wh_schema_migrations ENABLE TRIGGER wh_schema_migrations_applied_by;
      UPDATE wh_stored_form_migrations SET applied_library_version = @l WHERE applied_library_version IS NOT NULL;
      UPDATE wh_perspective_forms SET applied_library_version = @l WHERE applied_library_version IS NOT NULL;
      """, ("v", older), ("l", OLDER_LIBRARY), ("m", migration), ("p", rowPrefix));
    return new VersionSighting(OLDER_LIBRARY, application);
  }

  /// <summary>The startup verdict the release before #3063 reaches on this store, with the operator's overrides.</summary>
  public static Task<StartupAssessment> AssessAsync(NpgsqlConnection conn, VersionSighting older, SchemaGateOverrides overrides) =>
    PostgresStartupAssessment.AssessAsync(conn, "public",
      new StartupGateInput(older, () => new Dictionary<string, string>(StringComparer.Ordinal), overrides),
      _ => Task.FromResult(true), CancellationToken.None);

  /// <summary>Runs the rollback <paramref name="verdict"/> owes, as the release before #3063's elected migrator does.</summary>
  public static Task<int> RollBackAsync(string connectionString, VersionSighting older, StartupAssessment verdict) =>
    SchemaRollback.ApplyAsync(
      new SchemaRollbackRequest(() => new NpgsqlConnection(connectionString), "public", SchemaInitializationLockKey.Compute("public"),
        older, verdict.Rollback!, TIMEOUT_SECONDS, new Dictionary<string, string>(StringComparer.Ordinal)),
      new FakeTimeProvider(), null, CancellationToken.None);

  /// <summary>Lets the release before #3063 roll back what discards data, as the configuration key does.</summary>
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
