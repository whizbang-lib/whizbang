// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The test database's clock: the instant a test passes to SQL that also stamps rows with <c>NOW()</c>, so the two are
/// read from one clock and the test never depends on the host's.
/// </summary>
internal static class DatabaseClock {
  /// <summary>The database's <c>now()</c> on an open connection.</summary>
  public static async Task<DateTimeOffset> NowAsync(NpgsqlConnection connection) {
    await using var command = new NpgsqlCommand("SELECT now()", connection);
    var now = (DateTime)(await command.ExecuteScalarAsync())!;
    return new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc));
  }
}
