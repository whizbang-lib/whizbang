// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Npgsql;

namespace Whizbang.Data.Postgres.OperatingMode;

/// <summary>
/// How many statements one server has answered this process (#2988): the evidence that a server whose probe went
/// unanswered is busy rather than gone. Static, because it is counted where a statement is executed, which is below
/// anything injected, and kept per host and port, so one database's answers never vouch for another's.
/// </summary>
/// <docs>operations/operating-mode/disconnected#busy-is-not-disconnected</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresDatastoreProbeTests.cs</tests>
internal sealed class PostgresAnswers {
  private static readonly ConcurrentDictionary<(string Host, int Port), PostgresAnswers> _servers = new();
  private long _seen;

  /// <summary>How many statements the server has answered.</summary>
  public long Seen => Interlocked.Read(ref _seen);

  /// <summary>The count for the server <paramref name="connection"/> is open on; null for one that is not open.</summary>
  /// <param name="connection">The connection.</param>
  /// <returns>The count, or null.</returns>
  public static PostgresAnswers? Of(NpgsqlConnection connection) =>
    connection.Host is { } host ? _servers.GetOrAdd((host, connection.Port), static _ => new PostgresAnswers()) : null;

  /// <summary>Counts one statement the server answered.</summary>
  /// <param name="connection">The connection it ran on.</param>
  public static void Count(NpgsqlConnection connection) {
    if (Of(connection) is { } server) {
      Interlocked.Increment(ref server._seen);
    }
  }
}
