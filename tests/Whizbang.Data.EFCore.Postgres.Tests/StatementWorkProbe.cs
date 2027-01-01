// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using Npgsql;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3087: the work a statement does, metered by its own plan. A metered session explains every statement it runs
/// (auto_explain with ANALYZE and BUFFERS, set on that session alone), and the meter adds up the shared buffers each plan
/// node over a table or an index touched itself, its children's subtracted, across the statement and the statements it
/// runs. A test seeds a lane large enough that one batch is a small part of it and asserts a call's reads stay below the
/// production-volume cell's bound, one pass over the event table (<see cref="EventTablePagesAsync"/>).
/// </summary>
/// <remarks>
/// Not <c>pg_stat_statements</c>: its buffers also count what a session spends reloading the catalog entries and plans
/// an invalidation dropped, which a shared server's other databases (a suite creates and drops one per test) cause on
/// every idle session, and its view is reset and its entries evicted by other tests on the same server. Planning and
/// catalog reads are in no plan node, so the plan's reads are the statement's reads whatever the server does around it.
/// </remarks>
internal static class StatementWorkProbe {
  private const string EXPLAIN_EVERY_STATEMENT = """
    LOAD 'auto_explain';
    SET auto_explain.log_min_duration = 0;
    SET auto_explain.log_analyze = on;
    SET auto_explain.log_buffers = on;
    SET auto_explain.log_timing = off;
    SET auto_explain.log_nested_statements = on;
    SET auto_explain.log_format = 'json';
    SET auto_explain.log_level = 'notice';
    """;

  /// <summary>The cell's bound: one pass over the database's event table, in buffers.</summary>
  public static async Task<long> EventTablePagesAsync(NpgsqlConnection connection) {
    await using var command = new NpgsqlCommand(
      "SELECT pg_relation_size('wh_event_store') / current_setting('block_size')::bigint", connection);
    return (long)(await command.ExecuteScalarAsync())!;
  }

  /// <summary>
  /// Meters <paramref name="connection"/>, a test's own, for the rest of its life: every statement the session runs is
  /// explained, and <see cref="Meter.Take"/> answers what the statements since the last take read.
  /// </summary>
  public static async Task<Meter> AttachAsync(NpgsqlConnection connection) {
    var meter = new Meter();
    await _explainEveryStatementAsync(connection, CancellationToken.None);
    connection.Notice += meter.OnNotice;
    return meter;
  }

  /// <summary>
  /// Sessions from <paramref name="sessions"/>, a data source of the test's own, each explaining the statements it runs
  /// (a pooled session's settings are reset when it goes back to the pool): a session on which a statement containing
  /// <paramref name="marker"/> ran adds what all its statements read to <paramref name="reads"/> when it is closed.
  /// </summary>
  public static PostgresArchiveConnection MeteredSessions(NpgsqlDataSource sessions, string marker, ConcurrentQueue<long> reads) =>
    new(async ct => {
      var connection = await sessions.OpenConnectionAsync(ct);
      var meter = new Meter(marker);
      connection.Notice += meter.OnNotice;
      connection.StateChange += (_, e) => {
        if (e.CurrentState == System.Data.ConnectionState.Closed && meter.SawMarker) {
          reads.Enqueue(meter.Take());
        }
      };
      await _explainEveryStatementAsync(connection, ct);
      return connection;
    }, "public");

  /// <summary>The shared buffers the nodes over a table or an index in <paramref name="node"/>'s plan touched themselves.</summary>
  internal static long RelationBuffers(JsonElement node) {
    long children = 0;
    long total = 0;
    if (node.TryGetProperty("Plans", out var plans)) {
      foreach (var child in plans.EnumerateArray()) {
        children += _buffers(child);
        total += RelationBuffers(child);
      }
    }
    var overARelation = node.TryGetProperty("Relation Name", out _) || node.TryGetProperty("Index Name", out _);
    return overARelation ? total + Math.Max(0, _buffers(node) - children) : total;
  }

  private static long _buffers(JsonElement node) =>
    (node.TryGetProperty("Shared Hit Blocks", out var hit) ? hit.GetInt64() : 0)
    + (node.TryGetProperty("Shared Read Blocks", out var read) ? read.GetInt64() : 0);

  private static async Task _explainEveryStatementAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    await using var explain = new NpgsqlCommand(EXPLAIN_EVERY_STATEMENT, connection);
    _ = await explain.ExecuteNonQueryAsync(cancellationToken);
  }

  /// <summary>What a metered session's statements read since the last take.</summary>
  internal sealed class Meter(string? marker = null) {
    private long _read;

    /// <summary>Whether a statement containing the meter's marker ran on the session.</summary>
    public bool SawMarker { get; private set; }

    /// <summary>The buffers read since the last take, and starts counting again.</summary>
    public long Take() => Interlocked.Exchange(ref _read, 0);

    internal void OnNotice(object? sender, NpgsqlNoticeEventArgs e) {
      var text = e.Notice.MessageText;
      var at = text.IndexOf('{', StringComparison.Ordinal);
      if (at < 0) {
        return;
      }
      using var explained = JsonDocument.Parse(text[at..]);
      if (!explained.RootElement.TryGetProperty("Plan", out var plan)) {
        return;
      }
      _ = Interlocked.Add(ref _read, RelationBuffers(plan));
      if (marker is not null && explained.RootElement.GetProperty("Query Text").GetString()!.Contains(marker, StringComparison.Ordinal)) {
        SawMarker = true;
      }
    }
  }
}
