// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Data.Postgres.OperatingMode;

/// <summary>
/// Whether the service's PostgreSQL database answers (#2988): takes a connection from the pool the service's own work uses
/// and runs <c>SELECT 1</c>. The work's own pool on purpose: a pool that can give this instance no connection keeps it
/// from storing anything, whatever the server would answer on another one. It reads no table, so a migration cannot hold
/// it up.
/// </summary>
/// <param name="open">Opens a connection of that pool.</param>
/// <docs>operations/operating-mode/disconnected#probing</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresDatastoreProbeTests.cs</tests>
internal sealed class PostgresDatastoreProbe(Func<CancellationToken, ValueTask<NpgsqlConnection>> open) : IDatastoreProbe {
  /// <summary>The probe over connections opened from a connection string (Npgsql pools them by that string).</summary>
  /// <param name="connectionString">The driver's connection string.</param>
  /// <returns>The probe.</returns>
  public static PostgresDatastoreProbe Over(string connectionString) => new(async cancellationToken => {
    var connection = new NpgsqlConnection(connectionString);
    try {
      await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
      return connection;
    } catch {
      await connection.DisposeAsync().ConfigureAwait(false);
      throw;
    }
  });

  /// <inheritdoc />
  public async Task ProbeAsync(CancellationToken cancellationToken) {
    await using var connection = await open(cancellationToken).ConfigureAwait(false);
    await using var command = connection.CreateWhizbangCommand();
    command.CommandText = "SELECT 1";
    _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
  }
}
