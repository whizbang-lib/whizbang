// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The plans the server actually executed, nested statements included, reported to the session by auto_explain. For a
/// property no row state can show, such as the order in which a <c>SKIP LOCKED</c> pass takes its locks.
/// </summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
internal static class ExecutedPlans {
  /// <summary>Runs <paramref name="action"/> and returns the JSON plan of every statement it executed.</summary>
  public static async Task<List<JsonElement>> CaptureAsync(NpgsqlConnection conn, Func<Task> action) {
    await _execAsync(conn, @"LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
      SET auto_explain.log_analyze = on;
      SET auto_explain.log_timing = off;
      SET auto_explain.log_nested_statements = on;
      SET auto_explain.log_format = 'json';
      SET auto_explain.log_level = 'notice';
      SET client_min_messages = 'notice';");
    var plans = new List<JsonElement>();
    void OnNotice(object? sender, NpgsqlNoticeEventArgs e) {
      var text = e.Notice.MessageText;
      var at = text.IndexOf("plan:", StringComparison.Ordinal);
      if (text.StartsWith("duration:", StringComparison.Ordinal) && at >= 0) {
        using var doc = JsonDocument.Parse(text[(at + "plan:".Length)..]);
        plans.Add(doc.RootElement.Clone());
      }
    }
    conn.Notice += OnNotice;
    try {
      await action();
    } finally {
      conn.Notice -= OnNotice;
      await _execAsync(conn, "SET auto_explain.log_min_duration = -1; SET client_min_messages = 'warning';");
    }
    return plans;
  }

  /// <summary>A plan node and every node beneath it, subplans and CTEs included.</summary>
  public static IEnumerable<JsonElement> Nodes(JsonElement node) {
    yield return node;
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var child in children.EnumerateArray()) {
        foreach (var n in Nodes(child)) {
          yield return n;
        }
      }
    }
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }
}
