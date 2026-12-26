// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Npgsql;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestSupport;

/// <summary>
/// Npgsql's process-wide pools (#3253). <c>new NpgsqlConnection(connectionString)</c> makes a data source per connection
/// string and keeps it until the process exits, with the database's whole type catalog; <c>ClearPool</c> closes its idle
/// connections and keeps the rest (npgsql/npgsql#3387). An application has a handful of connection strings. This project
/// has two or more per test, each naming a database that is gone when the test ends.
/// </summary>
/// <remarks>
/// Npgsql offers no public way to let go of one, so this reads its pool table through an unsafe accessor (no reflection).
/// <c>TestIsolation/DroppedDatabasePoolTests</c> fails if an Npgsql upgrade moves it.
/// </remarks>
internal static class NpgsqlPools {
  /// <summary>How many connection strings naming <paramref name="database"/> the process still holds a pool for.</summary>
  public static int CountFor(string database) => _pools(null).Keys.Count(key => _names(key, database));

  /// <summary>Every database <see cref="PerTestDatabaseFactory"/> is done with takes its pools with it.</summary>
  [ModuleInitializer]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
    Justification = "A test executable: registered before any test, so no fixture has to remember it.")]
  internal static void ForgetDroppedDatabases() => PerTestDatabaseFactory.DatabaseReleased = Forget;

  /// <summary>
  /// Disposes every pool whose connection string names <paramref name="database"/> and takes it out of Npgsql's table. A
  /// connection still open on one is closed when it is returned, as after <c>ClearPool</c>.
  /// </summary>
  public static void Forget(string database) {
    var pools = _pools(null);
    foreach (var connectionString in pools.Keys.Where(key => _names(key, database))) {
      if (pools.TryRemove(connectionString, out var pool)) {
        pool.Dispose();
      }
    }
  }

  private static bool _names(string connectionString, string database) =>
    connectionString.Contains(database, StringComparison.Ordinal);

  [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "get_Pools")]
  private static extern ConcurrentDictionary<string, NpgsqlDataSource> _pools(
    [UnsafeAccessorType("Npgsql.PoolManager, Npgsql")] object? poolManager);
}
