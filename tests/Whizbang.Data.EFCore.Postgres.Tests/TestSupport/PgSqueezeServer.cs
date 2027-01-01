// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestSupport;

/// <summary>
/// A PostgreSQL server of its own with the real pg_squeeze installed and usable (#3442). The test image does not ship the
/// extension, but it is a Debian image with the PostgreSQL project's package repository configured, so the package is
/// installed into the running container and the server restarted with the settings pg_squeeze needs.
/// </summary>
/// <remarks>
/// <c>output_plugin_libraries</c> is set only where the server knows it: later PostgreSQL minors refuse a logical decoding
/// plugin that setting does not list, and earlier ones refuse the setting.
/// </remarks>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Squeeze/PgSqueezeUnwrittenDefaultTests.cs</tests>
internal static class PgSqueezeServer {
  /// <summary>Starts the server and returns once it accepts connections with pg_squeeze loaded.</summary>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>The running server, which the caller disposes.</returns>
  [WaitsOnContainerStart]
  public static async Task<DedicatedPostgresServer> StartAsync(CancellationToken ct) {
    var server = await DedicatedPostgresServer.StartAsync(ct, "wal_level=logical", "max_replication_slots=10");
    try {
      _ = await server.ExecuteAsync(ct, "bash", "-c",
        "apt-get update -qq && apt-get install -y -qq --no-install-recommends postgresql-17-squeeze");
      await using (var db = new NpgsqlConnection(server.ConnectionString)) {
        await db.OpenAsync(ct);
        await _executeAsync(db, "ALTER SYSTEM SET shared_preload_libraries = 'pg_squeeze'", ct);
        await using var known = new NpgsqlCommand(
          "SELECT EXISTS (SELECT 1 FROM pg_settings WHERE name = 'output_plugin_libraries')", db);
        if ((bool)(await known.ExecuteScalarAsync(ct))!) {
          await _executeAsync(db, "ALTER SYSTEM SET output_plugin_libraries = 'pgoutput', 'test_decoding', 'pg_squeeze'", ct);
        }
      }
      // The restart cuts every pooled connection, so none may be handed out again.
      NpgsqlConnection.ClearAllPools();
      await server.RestartAsync(ct);
      return server;
    } catch {
      await server.DisposeAsync();
      throw;
    }
  }

  private static async Task _executeAsync(NpgsqlConnection db, string sql, CancellationToken ct) {
    await using var command = new NpgsqlCommand(sql, db);
    _ = await command.ExecuteNonQueryAsync(ct);
  }
}
