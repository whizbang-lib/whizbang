// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The two ways a test reads the order a statement locks a work table's rows in: from the plan the server executed, and
/// from which rows it holds at the moment it waits.
/// </summary>
/// <remarks>
/// <para>
/// A <c>SKIP LOCKED</c> pass does not wait outside one engine race (#2845), so the order it locks in leaves no trace in
/// the rows. It is read from the executed plan: auto_explain reports every nested statement, <c>LockRows</c> locks the
/// rows in the order they reach it, and the property is that each lock pass over the table is fed by a sort on the
/// table's canonical key (whose columns are never updated).
/// </para>
/// <para>
/// A waiting writer shows its order directly. With one of its rows held by another session it stops there, and the rows
/// it holds at that moment are the ones it took first: in canonical order they are exactly the rows that sort before
/// the held one. That needs no plan, so it also covers the writers that lock one row per statement in a loop.
/// </para>
/// </remarks>
internal static class WorkTableLockOrder {
  /// <summary>The key every waiting writer of <c>wh_inbox_state</c> locks in.</summary>
  public static readonly string[] InboxKey = ["message_id"];

  /// <summary>The key every waiting writer of <c>wh_perspective_events</c> locks in.</summary>
  public static readonly string[] PerspectiveKey = ["stream_id", "perspective_name", "event_id"];

  /// <summary>The key every writer of <c>wh_outbox</c> locks in.</summary>
  public static readonly string[] OutboxKey = ["stream_id", "created_at", "message_id"];

  private static readonly TimeSpan _signalDeadline = TimeSpan.FromSeconds(60);

  /// <summary>The plan of every statement the action ran on the connection, nested ones included, as executed.</summary>
  public static async Task<List<JsonElement>> ExecutedPlansAsync(NpgsqlConnection conn, Func<Task> action) {
    await _execAsync(conn, @"LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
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

  /// <summary>Every <c>LockRows</c> node of the plans that locks rows of the table (a scan of it under the node, not in a subplan).</summary>
  public static List<JsonElement> LockPasses(IEnumerable<JsonElement> plans, string table) =>
    [.. plans.SelectMany(p => Nodes(p.GetProperty("Plan"))).Where(n => NodeType(n) == "LockRows" && _scans(n, table))];

  /// <summary>
  /// The statements locked the table's rows in exactly <paramref name="passes"/> pass(es), each fed in the canonical
  /// order.
  /// </summary>
  /// <param name="plans">The executed plans.</param>
  /// <param name="table">The work table.</param>
  /// <param name="key">Its canonical key.</param>
  /// <param name="what">The writer, for the failure message.</param>
  /// <param name="passes">How many lock passes over the table the statements may make.</param>
  /// <param name="fixedLeading">
  /// How many leading key columns the writer fixes to one value (a writer that works on one stream and perspective):
  /// the planner leaves a column with one value out of a sort, so the pass may be fed by a sort on the rest of the key.
  /// </param>
  public static async Task AssertLockedInOrderAsync(
      List<JsonElement> plans, string table, string[] key, string what, int passes = 1, int fixedLeading = 0) {
    await Assert.That(plans).IsNotEmpty().Because("auto_explain must have reported the executed statements");
    var locks = LockPasses(plans, table);
    var described = string.Join(" | ", locks.Select(DescribeInput));
    await Assert.That(locks.Count).IsEqualTo(passes)
      .Because($"{what} must lock the {table} rows it writes in {passes} ordered pass(es) before it writes them, so it "
        + $"holds nothing out of order when it waits; found {locks.Count}: {described}");
    foreach (var pass in locks) {
      await Assert.That(Enumerable.Range(0, fixedLeading + 1).Any(skip => _fedInOrder(Input(pass), table, [.. key.Take(skip)], [.. key.Skip(skip)]))).IsTrue()
        .Because($"{what}'s lock pass over {table} must be fed in ({string.Join(", ", key)}) order, the order every "
          + $"waiting writer of the table locks in; it is fed by: {DescribeInput(pass)}");
    }
  }

  /// <summary>
  /// The indexes that hand a table's rows over in its canonical order when read forward, by their key columns: a key
  /// that is the canonical key, or one that is the canonical key once the columns a writer fixes to one value are taken
  /// out (<c>idx_perspective_stream_pending</c>, <c>(stream_id, event_id)</c> over pending rows, is in event_id order
  /// within one stream and perspective). The planner uses them for a lock pass over named keys, or over one stream and
  /// perspective, with no sort.
  /// </summary>
  private static readonly Dictionary<string, Dictionary<string, string[]>> _orderedIndexes = new(StringComparer.Ordinal) {
    ["wh_inbox_state"] = new(StringComparer.Ordinal) { ["wh_inbox_state_pkey"] = ["message_id"] },
    ["wh_outbox"] = new(StringComparer.Ordinal) { ["idx_outbox_stream_run"] = ["stream_id", "created_at", "message_id"] },
    ["wh_active_streams"] = new(StringComparer.Ordinal) { ["wh_active_streams_pkey"] = ["stream_id"] },
    ["wh_inbox"] = new(StringComparer.Ordinal) { ["wh_inbox_pkey"] = ["message_id"] },
    ["wh_perspective_events"] = new(StringComparer.Ordinal) {
      ["uq_perspective_event"] = ["stream_id", "perspective_name", "event_id"],
      ["idx_perspective_event_order"] = ["stream_id", "perspective_name", "event_id"],
      ["idx_perspective_stream_pending"] = ["stream_id", "event_id"],
    },
  };

  /// <summary>
  /// Whether the rows reach the lock pass in the table's canonical order, given the key columns the writer fixes
  /// (<paramref name="fixedColumns"/>) and the rest of the key (<paramref name="key"/>): through a sort on the rest, or a
  /// forward read of an index whose key, the fixed columns taken out, is the rest; seen through the nodes that keep
  /// their input's order (the outer side of a nested loop, a subquery scan, a result).
  /// </summary>
  private static bool _fedInOrder(JsonElement node, string table, string[] fixedColumns, string[] key) => NodeType(node) switch {
    "Sort" or "Incremental Sort" =>
      node.GetProperty("Sort Key").EnumerateArray().Select(k => k.GetString()!.Split('.')[^1]).SequenceEqual(key),
    "Index Scan" or "Index Only Scan" =>
      node.GetProperty("Relation Name").GetString() == table
        && node.GetProperty("Scan Direction").GetString() == "Forward"
        && _orderedIndexes[table].TryGetValue(node.GetProperty("Index Name").GetString()!, out var columns)
        && columns.Where(c => !fixedColumns.Contains(c)).SequenceEqual(key),
    "Nested Loop" or "Subquery Scan" or "Result" =>
      node.GetProperty("Plans").EnumerateArray()
        .Where(c => _relationship(c) is "Outer" or "Subquery")
        .Take(1)
        .Any(c => _fedInOrder(c, table, fixedColumns, key)),
    _ => false,
  };

  /// <summary>
  /// How the plan reads the table beneath each of its lock passes: the scan's node type and the indexes it reads through.
  /// </summary>
  public static List<string> ScansUnderLockPasses(IEnumerable<JsonElement> plans, string table) =>
    [.. LockPasses(plans, table).SelectMany(l => Nodes(Input(l)))
      .Where(n => n.TryGetProperty("Relation Name", out var r) && r.GetString() == table)
      .Select(n => {
        var indexes = Nodes(n)
          .Where(x => x.TryGetProperty("Index Name", out _))
          .Select(x => x.GetProperty("Index Name").GetString())
          .Distinct();
        return $"{NodeType(n)} using {string.Join("+", indexes)}";
      })];

  /// <summary>
  /// The CTEs a lock pass over the table joins to the rows it locks. FOR UPDATE keeps a copy of every joined relation's row
  /// beside each row it locks, so a CTE that holds the batch as an array is copied once per row, the batch squared: 1.4 GB
  /// of sort for 5,000 rows. The arrays must be read by subquery (an init plan) instead.
  /// </summary>
  public static List<string> CtesJoinedIntoLockPasses(IEnumerable<JsonElement> plans, string table) =>
    [.. LockPasses(plans, table).SelectMany(l => _joined(Input(l)))
      .Where(n => NodeType(n) == "CTE Scan")
      .Select(n => n.GetProperty("CTE Name").GetString()!)];

  // The nodes whose rows flow into this one: not its init plans or subplans.
  private static IEnumerable<JsonElement> _joined(JsonElement node) {
    yield return node;
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var n in children.EnumerateArray().Where(c => _relationship(c) is not ("InitPlan" or "SubPlan")).SelectMany(_joined)) {
        yield return n;
      }
    }
  }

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

  public static string NodeType(JsonElement node) => node.GetProperty("Node Type").GetString()!;

  public static JsonElement Input(JsonElement lockRows) =>
    lockRows.GetProperty("Plans").EnumerateArray().First(c => _relationship(c) == "Outer");

  public static string DescribeInput(JsonElement lockRows) {
    var input = Input(lockRows);
    var keys = input.TryGetProperty("Sort Key", out var k) ? $" [{string.Join(", ", k.EnumerateArray())}]" : "";
    var index = input.TryGetProperty("Index Name", out var i) ? $" using {i.GetString()}" : "";
    var outer = input.TryGetProperty("Plans", out var children)
      ? string.Concat(children.EnumerateArray().Where(c => _relationship(c) is "Outer" or "Subquery").Take(1)
          .Select(c => $" <- {NodeType(c)}{(c.TryGetProperty("Index Name", out var ci) ? $" using {ci.GetString()}" : "")}"))
      : "";
    return NodeType(input) + keys + index + outer;
  }

  /// <summary>
  /// Runs a waiting writer over <paramref name="ordered"/> (the rows in canonical order) while another session holds the
  /// row at <paramref name="held"/>, and returns the rows the writer holds once it waits there. In canonical order that
  /// is exactly the rows before the held one.
  /// </summary>
  /// <param name="connectionString">The test database.</param>
  /// <param name="table">The work table.</param>
  /// <param name="keyColumn">Its primary-key column.</param>
  /// <param name="ordered">The writer's rows, in canonical order.</param>
  /// <param name="held">The index in <paramref name="ordered"/> of the row another session holds.</param>
  /// <param name="write">Runs the writer on the given connection, inside the given transaction.</param>
  public static async Task<List<Guid>> HeldWhenItWaitsAsync(
      string connectionString, string table, string keyColumn, IReadOnlyList<Guid> ordered, int held,
      Func<NpgsqlConnection, NpgsqlTransaction, Task> write) {
    await using var holder = await OpenAsync(connectionString);
    await using var hold = await holder.BeginTransactionAsync();
    await _lockAsync(holder, hold, table, keyColumn, [ordered[held]], skipLocked: false);

    await using var writer = await OpenAsync(connectionString);
    await using var writing = await writer.BeginTransactionAsync();
    var running = write(writer, writing);
    await WaitUntilWaitingOnALockAsync(connectionString, writer.ProcessID, running);

    // What the writer holds: the rows a third session cannot lock, other than the one the holder has.
    List<Guid> free;
    await using (var probe = await OpenAsync(connectionString)) {
      await using var probing = await probe.BeginTransactionAsync();
      free = await _lockAsync(probe, probing, table, keyColumn, ordered, skipLocked: true);
      await probing.RollbackAsync();
    }
    await hold.RollbackAsync();
    await running;
    await writing.RollbackAsync();
    return [.. ordered.Where((id, i) => i != held && !free.Contains(id))];
  }

  /// <summary>
  /// The signal a waiting statement cannot give itself: the server's own report that its session waits on a lock.
  /// Bounded; a statement that finishes without ever waiting breaks the premise of the test that called this.
  /// </summary>
  public static async Task WaitUntilWaitingOnALockAsync(string connectionString, int pid, Task running) {
    if (!await WaitUntilWaitingOnALockOrDoneAsync(connectionString, pid, running)) {
      await running;
      throw new InvalidOperationException("The statement finished without waiting on the held row; the test's premise is broken.");
    }
  }

  /// <summary>True once the server reports the session waiting on a lock; false when the statement finished first. Bounded.</summary>
  public static async Task<bool> WaitUntilWaitingOnALockOrDoneAsync(string connectionString, int pid, Task running) {
    await using var watch = await OpenAsync(connectionString);
    await using var cmd = watch.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE pid = @pid AND wait_event_type = 'Lock'";
    cmd.Parameters.AddWithValue(nameof(pid), pid);
    // The signal is the server's own report; the deadline only bounds a wait that never comes.
    using var bound = new CancellationTokenSource(_signalDeadline);
    while (!bound.IsCancellationRequested) {
      if (running.IsCompleted) {
        return false;
      }
      if (Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0) {
        return true;
      }
    }
    throw new TimeoutException($"The statement neither finished nor waited on a lock within {_signalDeadline}.");
  }

  public static async Task<NpgsqlConnection> OpenAsync(string connectionString) {
    var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>Locks the named rows in a transaction; with <paramref name="skipLocked"/>, the ones it could take.</summary>
  private static async Task<List<Guid>> _lockAsync(
      NpgsqlConnection conn, NpgsqlTransaction tx, string table, string keyColumn, IReadOnlyList<Guid> ids, bool skipLocked) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = $"SELECT {keyColumn} FROM {table} WHERE {keyColumn} = ANY(@ids) FOR UPDATE{(skipLocked ? " SKIP LOCKED" : "")}";
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    var taken = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      taken.Add(reader.GetGuid(0));
    }
    return taken;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private static string? _relationship(JsonElement node) =>
    node.TryGetProperty("Parent Relationship", out var r) ? r.GetString() : null;

  /// <summary>Whether the rows this node produces come from a scan of the table, not counting subplans.</summary>
  private static bool _scans(JsonElement node, string table) {
    if (node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == table) {
      return true;
    }
    if (!node.TryGetProperty("Plans", out var children)) {
      return false;
    }
    return children.EnumerateArray()
      .Any(c => _relationship(c) is not ("SubPlan" or "InitPlan") && _scans(c, table));
  }
}
