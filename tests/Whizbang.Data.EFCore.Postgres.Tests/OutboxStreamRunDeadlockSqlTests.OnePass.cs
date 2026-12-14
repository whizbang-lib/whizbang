// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The claim and the continuations take their outbox rows in ONE pass, in <c>(stream_id, created_at, message_id)</c> order
/// (#2845, #3104, migration 1340).
/// </summary>
/// <remarks>
/// <para>
/// <c>SKIP LOCKED</c> does not promise never to wait. In PostgreSQL 17, when a row's updater commits between the lock's
/// visibility check and its conditional wait, <c>heap_lock_updated_tuple_rec</c> follows the update chain and waits on the
/// newer version's locker unconditionally. A statement that takes its rows in the one order can only wait on a row that
/// sorts after everything it holds, as any ordered waiting statement does, so the wait cannot close a cycle. The claim
/// took its heads in arrival order and then its run rows in plan order, two passes, so in that race it held a head while
/// it waited on an earlier row a completion held, and the completion, ordered, waited on the head: the deadlock seen once
/// in 600 rounds below.
/// </para>
/// <para>
/// The race is a few instructions wide and cannot be forced from SQL (it needs the server's
/// <c>heap_lock_updated_tuple</c> injection point), so these tests assert the order itself, from the plan the server
/// executed: auto_explain on the caller's session reports every nested statement's executed plan, and the one
/// <c>LockRows</c> that takes outbox rows must be fed by a sort on the one order. On the code before 1340 the claim shows
/// two (one sorted by arrival, one unsorted) and each continuation one unsorted.
/// </para>
/// </remarks>
public partial class OutboxStreamRunDeadlockSqlTests {
  private static readonly string[] _canonicalOrder = ["stream_id", "created_at", "message_id"];

  [Test]
  public async Task ClaimWork_TakesItsOutboxHeadsAndRunsInOnePass_InStreamOrderAsync() {
    // Three streams whose arrival order is the reverse of their stream order, three unowned rows each: every stream's
    // first row is a head, the two behind it its run. A pass that follows arrival reaches the last stream first.
    var instance = Guid.CreateVersion7();
    var streams = _ascending(3);
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var rows = new List<Guid>();
    foreach (var stream in streams.Reverse()) {
      rows.AddRange(await _rowsAsync(setup, stream, 3, leasedTo: null, leasedCount: 0));
    }

    await using var claimer = await _openAsync();
    var passes = await _outboxLockPassesAsync(claimer, async () => {
      await using var cmd = claimer.CreateCommand();
      cmd.CommandText = @"
        SELECT count(*) FROM claim_work(
          p_instance_id => @inst, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
          p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300,
          p_max_outbox_rows => 60, p_outbox_run_length => 3)";
      cmd.Parameters.AddWithValue("inst", instance);
      await cmd.ExecuteScalarAsync();
    });

    await Assert.That(await _countAsync(setup, rows, $"instance_id = '{instance}'")).IsEqualTo(9)
      .Because("the premise: the claim leased every head and the run behind it");
    await Assert.That(passes.Count).IsEqualTo(1)
      .Because($"the claim must lock its heads and its runs in one pass; it ran {_describe(passes)}");
    await Assert.That(passes[0].SortColumns).IsEquivalentTo(_canonicalOrder, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because($"the one pass takes its rows in (stream_id, created_at, message_id) order; it ran {_describe(passes)}");
  }

  [Test]
  public async Task ContinueOutboxStreamsInEmissionOrder_TakesItsRunsInOnePass_InStreamOrderAsync() {
    var (instance, streams, cursors, next) = await _streamsToContinueAsync();
    var positions = await _positionsAsync(cursors.Values);

    await using var drain = await _openAsync();
    var passes = await _outboxLockPassesAsync(drain, async () => {
      await using var cmd = drain.CreateCommand();
      cmd.CommandText = "SELECT count(*) FROM wh_continue_outbox_streams_in_emission_order(@inst, @streams, @after, 10)";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue(nameof(streams), streams);
      cmd.Parameters.AddWithValue("after", streams.Select(s => positions[cursors[s]]).ToArray());
      await cmd.ExecuteScalarAsync();
    });

    await _assertContinuedInOnePassAsync(instance, next, passes);
  }

  [Test]
  public async Task ContinueOutboxStreams_TakesItsRunsInOnePass_InStreamOrderAsync() {
    var (instance, streams, cursors, next) = await _streamsToContinueAsync();

    await using var drain = await _openAsync();
    var passes = await _outboxLockPassesAsync(drain, async () => {
      await using var cmd = drain.CreateCommand();
      cmd.CommandText = "SELECT count(*) FROM wh_continue_outbox_streams(@inst, @streams, @after, 10)";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue(nameof(streams), streams);
      cmd.Parameters.AddWithValue("after", streams.Select(s => cursors[s]).ToArray());
      await cmd.ExecuteScalarAsync();
    });

    await _assertContinuedInOnePassAsync(instance, next, passes);
  }

  [Test]
  public async Task ClaimOrphanedOutbox_AHeadAnotherTransactionHolds_IsNotReplacedWithinTheCall_AndTheNextCallTakesItAsync() {
    // The cost of one ordered pass (#2845, option A): the heads are chosen by a read, so a head another session holds is
    // dropped by the pass, with its stream, rather than replaced by the next row of the window. Stream A's one row arrives
    // first and is the only head a call of one head chooses; stream B's two rows arrive after it. Held elsewhere, A is
    // not replaced by B within the call, and B's rows stay free. Released, the next call takes A.
    var instance = Guid.CreateVersion7();
    var streams = _ascending(2);
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var a = (await _rowsAsync(setup, streams[0], 1, leasedTo: null, leasedCount: 0))[0];
    var b = await _rowsAsync(setup, streams[1], 2, leasedTo: null, leasedCount: 0);

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await using (var lockHead = holder.CreateCommand()) {
      lockHead.Transaction = hold;
      lockHead.CommandText = "SELECT message_id FROM wh_outbox WHERE message_id = @a FOR UPDATE";
      lockHead.Parameters.AddWithValue(nameof(a), a);
      await lockHead.ExecuteNonQueryAsync();
    }

    await using var claimer = await _openAsync();
    // A backstop only: the claim skips the held row and never waits on it, so this never fires.
    await using (var timeout = claimer.CreateCommand()) {
      timeout.CommandText = "SET lock_timeout = '10s'";
      await timeout.ExecuteNonQueryAsync();
    }
    var whileHeld = await _claimOneHeadAsync(claimer, instance);
    await hold.RollbackAsync();
    var afterwards = await _claimOneHeadAsync(claimer, instance);

    await Assert.That(whileHeld).IsEmpty()
      .Because("the head chosen by the read is held elsewhere, and the ordered pass does not replace it within the call");
    await Assert.That(await _countAsync(setup, b, "instance_id IS NULL")).IsEqualTo(2)
      .Because("the next stream's rows are left for a later call, not leased in the held head's place");
    await Assert.That(afterwards).IsEquivalentTo([a])
      .Because("released, the next call takes the head");
  }

  private static async Task<List<Guid>> _claimOneHeadAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"SELECT message_id FROM claim_orphaned_outbox(
      @inst, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', 10, 3, 1)";
    cmd.Parameters.AddWithValue("inst", instance);
    var ids = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

  /// <summary>
  /// Three streams this instance owns under a live stream lease, written in the reverse of their stream order, each with a
  /// published row the instance still holds (the cursor) and three unowned rows behind it (the run to continue).
  /// </summary>
  private async Task<(Guid Instance, Guid[] Streams, Dictionary<Guid, Guid> Cursors, List<Guid> Next)> _streamsToContinueAsync() {
    var instance = Guid.CreateVersion7();
    var streams = _ascending(3);
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var cursors = new Dictionary<Guid, Guid>();
    var next = new List<Guid>();
    foreach (var stream in streams.Reverse()) {
      await _ledgerAsync(setup, stream, instance);
      var ids = await _rowsAsync(setup, stream, 4, leasedTo: instance, leasedCount: 1);
      cursors[stream] = ids[0];
      next.AddRange(ids.Skip(1));
    }
    return (instance, streams, cursors, next);
  }

  private async Task _assertContinuedInOnePassAsync(Guid instance, List<Guid> next, List<OutboxLockPass> passes) {
    await using var setup = await _openAsync();
    await Assert.That(await _countAsync(setup, next, $"instance_id = '{instance}'")).IsEqualTo(9)
      .Because("the premise: every stream's run was continued");
    await Assert.That(passes.Count).IsEqualTo(1)
      .Because($"the continuation must lock its runs in one pass; it ran {_describe(passes)}");
    await Assert.That(passes[0].SortColumns).IsEquivalentTo(_canonicalOrder, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because($"the one pass takes its rows in (stream_id, created_at, message_id) order; it ran {_describe(passes)}");
  }

  private async Task<Dictionary<Guid, long>> _positionsAsync(IEnumerable<Guid> ids) {
    await using var conn = await _openAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id, emission_position FROM wh_outbox WHERE message_id = ANY(@ids)";
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    var positions = new Dictionary<Guid, long>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      positions[reader.GetGuid(0)] = reader.GetInt64(1);
    }
    return positions;
  }

  /// <summary>One executed lock of outbox rows: the columns its input was sorted on (empty when it was not sorted), and
  /// the node that fed it.</summary>
  private sealed record OutboxLockPass(string[] SortColumns, string Input, string Statement);

  private static string _describe(List<OutboxLockPass> passes) =>
    passes.Count == 0
      ? "no outbox lock"
      : string.Join("; ", passes.Select(p =>
        $"[{p.Input} on ({string.Join(", ", p.SortColumns)}) in: {p.Statement}]"));

  /// <summary>
  /// Runs <paramref name="call"/> on <paramref name="conn"/> with auto_explain reporting the executed plan of every
  /// statement, nested ones included, and returns every executed <c>LockRows</c> that takes <c>wh_outbox</c> rows.
  /// </summary>
  private static async Task<List<OutboxLockPass>> _outboxLockPassesAsync(NpgsqlConnection conn, Func<Task> call) {
    var notices = new List<string>();
    void Collect(object? _, NpgsqlNoticeEventArgs e) {
      lock (notices) {
        notices.Add(e.Notice.MessageText);
      }
    }
    await using (var setup = conn.CreateCommand()) {
      setup.CommandText = """
        LOAD 'auto_explain';
        SET auto_explain.log_min_duration = 0;
        SET auto_explain.log_analyze = on;
        SET auto_explain.log_timing = off;
        SET auto_explain.log_nested_statements = on;
        SET auto_explain.log_format = 'json';
        SET auto_explain.log_level = 'notice';
        """;
      await setup.ExecuteNonQueryAsync();
    }
    conn.Notice += Collect;
    try {
      await call();
    } finally {
      conn.Notice -= Collect;
      await using var off = conn.CreateCommand();
      off.CommandText = "SET auto_explain.log_min_duration = -1";
      await off.ExecuteNonQueryAsync();
    }

    var passes = new List<OutboxLockPass>();
    foreach (var notice in notices.Where(n => n.Contains("\"Plan\"", StringComparison.Ordinal))) {
      using var document = JsonDocument.Parse(notice[notice.IndexOf('{', StringComparison.Ordinal)..]);
      var text = document.RootElement.TryGetProperty("Query Text", out var q) ? q.GetString() ?? "" : "";
      var statement = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
      _collectLockPasses(document.RootElement.GetProperty("Plan"), passes, statement.Length > 120 ? statement[..120] : statement);
    }
    return passes;
  }

  private static void _collectLockPasses(JsonElement node, List<OutboxLockPass> passes, string statement) {
    if (node.GetProperty("Node Type").GetString() == "LockRows"
        && node.TryGetProperty("Actual Loops", out var loops) && loops.GetDouble() > 0
        && _scans(node, "wh_outbox")) {
      var input = node.GetProperty("Plans")[0];
      var inputType = input.GetProperty("Node Type").GetString() ?? "";
      var columns = input.TryGetProperty("Sort Key", out var keys)
        ? keys.EnumerateArray().Select(k => {
          var key = k.GetString() ?? "";
          return key[(key.LastIndexOf('.') + 1)..];
        }).ToArray()
        : [];
      passes.Add(new OutboxLockPass(columns, inputType, statement));
    }
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var child in children.EnumerateArray()) {
        _collectLockPasses(child, passes, statement);
      }
    }
  }

  private static bool _scans(JsonElement node, string relation) {
    if (node.TryGetProperty("Relation Name", out var name) && name.GetString() == relation) {
      return true;
    }
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var child in children.EnumerateArray()) {
        if (_scans(child, relation)) {
          return true;
        }
      }
    }
    return false;
  }
}
