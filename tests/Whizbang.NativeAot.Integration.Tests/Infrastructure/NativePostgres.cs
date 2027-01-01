// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;

namespace Whizbang.NativeAot.Integration.Tests.Infrastructure;

/// <summary>
/// The PostgreSQL server the native tests run against, and a scratch database per test on it.
/// </summary>
/// <remarks>
/// <para>
/// The native host cannot use the JIT suites' container fixtures: Testcontainers' Docker client serializes by
/// reflection and does not publish under native AOT. The server is provisioned outside the process instead (a CI
/// service container, or any local server) and named by <see cref="CONNECTION_VARIABLE"/>.
/// </para>
/// <para>
/// An unset variable fails the test rather than skipping it: this project runs only where a native run was asked for,
/// and a run that skipped every database test would report success having proven nothing.
/// </para>
/// </remarks>
internal static class NativePostgres {
  /// <summary>The connection string of a server the tests may create and drop databases on.</summary>
  internal const string CONNECTION_VARIABLE = "WHIZBANG_NATIVEAOT_POSTGRES";

  /// <summary>The server's connection string, from <see cref="CONNECTION_VARIABLE"/>.</summary>
  /// <exception cref="InvalidOperationException">The variable is not set.</exception>
  internal static string ServerConnectionString =>
    Environment.GetEnvironmentVariable(CONNECTION_VARIABLE) is { Length: > 0 } value
      ? value
      : throw new InvalidOperationException(
        $"{CONNECTION_VARIABLE} is not set. The native AOT tests need a PostgreSQL server they may create databases on; " +
        "set it to that server's connection string (the CI workflow sets it to its service container).");

  /// <summary>Creates an empty database for one test and returns a connection string to it.</summary>
  internal static async Task<ScratchDatabase> CreateDatabaseAsync(CancellationToken cancellationToken) {
    var server = new NpgsqlConnectionStringBuilder(ServerConnectionString);
    var name = "native_" + Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture);
    await using (var connection = new NpgsqlConnection(server.ConnectionString)) {
      await connection.OpenAsync(cancellationToken);
      await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
      await create.ExecuteNonQueryAsync(cancellationToken);
    }
    var database = new NpgsqlConnectionStringBuilder(server.ConnectionString) { Database = name };
    return new ScratchDatabase(name, database.ConnectionString, server.ConnectionString);
  }
}

/// <summary>A database one test owns; disposing it drops the database.</summary>
/// <param name="Name">The database name.</param>
/// <param name="ConnectionString">A connection string to the database.</param>
/// <param name="ServerConnectionString">The server's connection string, which the drop runs on.</param>
internal sealed record ScratchDatabase(string Name, string ConnectionString, string ServerConnectionString) : IAsyncDisposable {
  public async ValueTask DisposeAsync() {
    NpgsqlConnection.ClearAllPools();
    await using var connection = new NpgsqlConnection(ServerConnectionString);
    await connection.OpenAsync();
    await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)", connection);
    await drop.ExecuteNonQueryAsync();
  }
}
