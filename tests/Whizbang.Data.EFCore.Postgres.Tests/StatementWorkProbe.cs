// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3087: the work each statement does per call while a test's body runs, read from <c>pg_stat_statements</c> the way the
/// production-volume cell's meter reads it (<c>Convergence/StatementWorkMeter.cs</c>): the shared buffers a call touched
/// (hit or read), a count the database keeps for every completed statement whatever the machine's load, nested statements
/// included. A test seeds a lane large enough that one batch is a small part of it and asserts a call's buffers stay below
/// the cell's bound, one pass over the event table (<see cref="EventTablePagesAsync"/>).
/// </summary>
internal static class StatementWorkProbe {
  private const string SNAPSHOT = """
    SELECT s.queryid, s.calls, s.shared_blks_hit + s.shared_blks_read, s.query
    FROM pg_stat_statements s
    WHERE s.dbid = (SELECT d.oid FROM pg_database d WHERE d.datname = current_database())
      AND s.toplevel AND s.query NOT LIKE '%pg_stat_statements%'
    """;

  /// <summary>One statement's calls during the measured body and the mean buffers each call touched.</summary>
  /// <param name="Query">The statement, as the view normalized it.</param>
  /// <param name="Calls">Its calls during the body.</param>
  /// <param name="BuffersPerCall">The mean shared buffers (hit or read) per call.</param>
  internal sealed record Statement(string Query, long Calls, long BuffersPerCall);

  /// <summary>The cell's bound: one pass over the database's event table, in buffers.</summary>
  public static async Task<long> EventTablePagesAsync(NpgsqlConnection connection) {
    await using var command = new NpgsqlCommand(
      "SELECT pg_relation_size('wh_event_store') / current_setting('block_size')::bigint", connection);
    return (long)(await command.ExecuteScalarAsync())!;
  }

  /// <summary>Runs <paramref name="body"/> and returns every statement the connection's database completed meanwhile.</summary>
  public static async Task<IReadOnlyList<Statement>> MeasureAsync(NpgsqlConnection connection, Func<Task> body) {
    await using (var extension = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS pg_stat_statements", connection)) {
      _ = await extension.ExecuteNonQueryAsync();
    }
    var before = await _snapshotAsync(connection);
    await body();
    var after = await _snapshotAsync(connection);
    var statements = new List<Statement>();
    foreach (var (query, (calls, buffers, text)) in after) {
      var (callsBefore, buffersBefore, _) = before.GetValueOrDefault(query);
      if (calls < callsBefore) {
        // The view was reset meanwhile (another suite on the shared server called pg_stat_statements_reset()): what it
        // counts now was counted since the reset, inside the body.
        (callsBefore, buffersBefore) = (0, 0);
      }
      if (calls > callsBefore) {
        statements.Add(new Statement(text, calls - callsBefore, (buffers - buffersBefore) / (calls - callsBefore)));
      }
    }
    return statements;
  }

  private static async Task<Dictionary<long, (long Calls, long Buffers, string Text)>> _snapshotAsync(NpgsqlConnection connection) {
    await using var read = new NpgsqlCommand(SNAPSHOT, connection);
    var snapshot = new Dictionary<long, (long Calls, long Buffers, string Text)>();
    await using var reader = await read.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      snapshot[reader.GetInt64(0)] = (reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3));
    }
    return snapshot;
  }
}
