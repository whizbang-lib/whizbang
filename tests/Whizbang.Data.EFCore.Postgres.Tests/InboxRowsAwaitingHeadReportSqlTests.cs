// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// <c>wh_report_inbox_rows_awaiting_head</c> (migration 1715, #3325, #1630): which unleased inbox rows wait behind the
/// first pending row of their stream, and what holds that row. It judges the head by the rule the claim leases by (1711),
/// for a stream's commands and events apart, writes nothing, and reads a bounded number of rows.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#a-row-waiting-for-its-stream-head</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1715_AnInboxRowBehindItsStreamsHeadIsReported.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class InboxRowsAwaitingHeadReportSqlTests : EFCoreTestBase {
  private const string FAILED_RETRY = "status = status | 32768, failure_reason = 1, error = 'boom', attempts = 3, scheduled_for = ";
  private int _arrival;

  private sealed record Waiting(Guid Message, bool IsEvent, Guid? Head, string HeadState, Guid? HeadInstance, int? HeadAttempts, int? HeadReason, string? HeadError);

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AHeadInDeferredRetry_IsNamedWithItsFailureAndWhenItIsTriedAgainAsync(bool isEvent) {
    // The wait that can last: the head fails, and holds its stream until it succeeds or is dead-lettered.
    await using var conn = await _openAsync();
    var rows = await _streamAsync(conn, 3, isEvent);
    await _setAsync(conn, rows[0], FAILED_RETRY + "NOW() + INTERVAL '5 minutes'");

    var waiting = await _reportAsync(conn);

    await Assert.That(waiting.Select(w => w.Message)).IsEquivalentTo(rows.Skip(1), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    foreach (var row in waiting) {
      await Assert.That(row).IsEqualTo(new Waiting(row.Message, isEvent, rows[0], "retry", null, 3, 1, "boom"));
    }
    await Assert.That(await _scalarAsync<bool>(conn, """
      SELECT bool_and(r.head_until = h.scheduled_for) FROM wh_report_inbox_rows_awaiting_head() r JOIN wh_inbox_state h ON h.message_id = r.head_message_id
      """)).IsTrue().Because("the report says when the head is tried again");
  }

  [Test]
  public async Task AHeadNobodyHolds_IsUnleased_AndSoIsOneWhoseLeaseLapsedAsync() {
    await using var conn = await _openAsync();
    var free = await _streamAsync(conn, 2, isEvent: false);
    var lapsed = await _streamAsync(conn, 2, isEvent: false);
    await _setAsync(conn, lapsed[0], $"instance_id = '{_id()}', lease_expiry = NOW() - INTERVAL '1 minute'");

    var waiting = await _reportAsync(conn);

    List<Waiting> expected = [
      new Waiting(free[1], false, free[0], "unleased", null, 0, 99, null),
      new Waiting(lapsed[1], false, lapsed[0], "unleased", null, 0, 99, null),
    ];
    await Assert.That(waiting).IsEquivalentTo(expected);
  }

  [Test]
  public async Task CommandsAndEvents_WaitForTheirOwnHeadsAsync() {
    await using var conn = await _openAsync();
    var stream = _id();
    var heldEvent = await _insertAsync(conn, stream, isEvent: true);
    _ = await _insertAsync(conn, stream, isEvent: false);
    var laterEvent = await _insertAsync(conn, stream, isEvent: true);
    var holder = _id();
    await _setAsync(conn, heldEvent, $"instance_id = '{holder}', lease_expiry = NOW() + INTERVAL '5 minutes'");

    var waiting = await _reportAsync(conn);

    await Assert.That(waiting.Single()).IsEqualTo(new Waiting(laterEvent, true, heldEvent, "leased", holder, 0, 99, null))
      .Because("the stream's one command waits for no event");
  }

  [Test]
  public async Task WhatHoldsNothingBack_IsNoHead_AndARowNotYetDue_AStreamlessRow_AndADoneRow_DoNotWaitAsync() {
    await using var conn = await _openAsync();
    var parked = await _streamAsync(conn, 2, isEvent: true);
    await _setAsync(conn, parked[0], FAILED_RETRY + "'infinity'");
    var timer = await _streamAsync(conn, 2, isEvent: true);
    await _setAsync(conn, timer[0], "scheduled_for = NOW() + INTERVAL '1 hour'");
    var done = await _streamAsync(conn, 2, isEvent: true);
    await _setAsync(conn, done[0], "processed_at = NOW()");
    var notDue = await _streamAsync(conn, 2, isEvent: true);
    await _setAsync(conn, notDue[0], $"instance_id = '{_id()}', lease_expiry = NOW() + INTERVAL '5 minutes'");
    await _setAsync(conn, notDue[1], "scheduled_for = NOW() + INTERVAL '1 hour'");
    _ = await _insertAsync(conn, Guid.Empty, isEvent: false);
    _ = await _insertAsync(conn, Guid.Empty, isEvent: false);
    _ = await _insertAsync(conn, null, isEvent: false);

    await Assert.That(await _reportAsync(conn)).IsEmpty();
  }

  /// <summary>
  /// #3346: a claim leased the run, the second row failed, and the rows behind it wait under the lease they have. The row
  /// before it, in flight at the same instance, is not what they wait for.
  /// </summary>
  [Test]
  [Arguments(false, false)]
  [Arguments(true, false)]
  [Arguments(false, true)]
  [Arguments(true, true)]
  public async Task ALeasedRowBehindAFailedOne_IsReported_WithTheFailedOneAsItsHeadAsync(bool isEvent, bool named) {
    await using var conn = await _openAsync();
    var rows = await _streamAsync(conn, 4, isEvent);
    foreach (var row in new[] { rows[0], rows[2], rows[3] }) {
      await _setAsync(conn, row, "instance_id = '00000000-0000-0000-0000-0000000000a1', lease_expiry = NOW() + INTERVAL '5 minutes', attempts = 1");
    }
    await _setAsync(conn, rows[1], FAILED_RETRY + "NOW() + INTERVAL '1 minute'");
    var stream = await _scalarAsync<Guid>(conn, $"SELECT stream_id FROM wh_inbox_state WHERE message_id = '{rows[0]}'");

    var waiting = await _reportAsync(conn, named ? $"ARRAY['{stream}']::uuid[]" : "");

    await Assert.That(waiting).IsEquivalentTo([
      new Waiting(rows[2], isEvent, rows[1], "retry", null, 3, 1, "boom"),
      new Waiting(rows[3], isEvent, rows[1], "retry", null, 3, 1, "boom")]);
  }

  [Test]
  public async Task RowsInFlightBehindOthersOfTheirOwnInstance_AreNotWaiting_AndBehindAnotherInstancesTheyAreAsync() {
    await using var conn = await _openAsync();
    const string mine = "instance_id = '00000000-0000-0000-0000-0000000000a1', lease_expiry = NOW() + INTERVAL '5 minutes'";
    var inFlight = await _streamAsync(conn, 3, isEvent: false);
    foreach (var row in inFlight) {
      await _setAsync(conn, row, mine);
    }
    var behindAPeer = await _streamAsync(conn, 2, isEvent: false);
    var peer = _id();
    await _setAsync(conn, behindAPeer[0], $"instance_id = '{peer}', lease_expiry = NOW() + INTERVAL '5 minutes'");
    await _setAsync(conn, behindAPeer[1], mine);

    var waiting = await _reportAsync(conn);

    await Assert.That(waiting.Select(w => (w.Message, w.Head, w.HeadState, w.HeadInstance))).IsEquivalentTo(
      [(behindAPeer[1], (Guid?)behindAPeer[0], "leased", (Guid?)peer)]);
  }

  [Test]
  public async Task NamedStreams_AreReadWhateverStandsBeforeThem_AndNoOthersAsync() {
    await using var conn = await _openAsync();
    var first = await _streamAsync(conn, 3, isEvent: false);
    var second = await _streamAsync(conn, 3, isEvent: false);
    var stream = await _scalarAsync<Guid>(conn, $"SELECT stream_id FROM wh_inbox_state WHERE message_id = '{second[0]}'");

    var oldest = await _reportAsync(conn, "NULL, 2");
    var named = await _reportAsync(conn, $"ARRAY['{stream}']::uuid[], 2");

    await Assert.That(oldest.Select(w => w.Message)).IsEquivalentTo([first[1]]).Because("a scan of two rows looks at the two oldest");
    await Assert.That(named.Select(w => w.Message)).IsEquivalentTo([second[1]]);
  }

  [Test]
  public async Task AnEventBehindMoreCommandsThanTheScanReads_SaysItsHeadWasNotFoundAsync() {
    // The search for a stream's head is bounded too: past the bound the report says it did not look further, and names
    // no head it did not see.
    await using var conn = await _openAsync();
    var stream = _id();
    for (var i = 0; i < 4; i++) {
      _ = await _insertAsync(conn, stream, isEvent: false, priority: 150);
    }
    var anEvent = await _insertAsync(conn, stream, isEvent: true, priority: 250);

    var waiting = await _reportAsync(conn, "NULL, 3");

    await Assert.That(waiting.Single(w => w.IsEvent)).IsEqualTo(new Waiting(anEvent, true, null, "beyond_scan", null, null, null, null));
  }

  [Test]
  public async Task TheReport_LocksAndWritesNothing_AndReadsByIndexNeverTheBacklogAsync() {
    await using var conn = await _openAsync();
    await _execAsync(conn, """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT gen_random_uuid(), 'H', 'T', '{}', '{}', NOW() - INTERVAL '1 hour' + r * INTERVAL '1 ms', md5('s' || (r % 5000))::uuid, r % 2 = 0, 100 + r % 3
        FROM generate_series(1, 20000) r RETURNING message_id, stream_id, received_at, is_event, priority)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, 0, 0 FROM m
      """);
    await _execAsync(conn, "VACUUM (ANALYZE) wh_inbox_state");

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, () => _execAsync(conn, "SELECT count(*) FROM wh_report_inbox_rows_awaiting_head(NULL, 100)"));

    var nodes = plans.SelectMany(p => WorkTableLockOrder.Nodes(p.GetProperty("Plan"))).ToList();
    var reads = nodes.Where(n => n.TryGetProperty("Relation Name", out var r) && r.GetString() == "wh_inbox_state").ToList();
    await Assert.That(reads).IsNotEmpty().Because("the premise: the report's statement was seen");
    await Assert.That(reads.Any(n => WorkTableLockOrder.NodeType(n) == "Seq Scan")).IsFalse()
      .Because($"each read is an index range under a bound: {string.Join(", ", reads.Select(_describe))}");
    await Assert.That(nodes.Any(n => WorkTableLockOrder.NodeType(n) is "LockRows" or "ModifyTable")).IsFalse();
  }

  // --- helpers ---------------------------------------------------------------------------------------------------

  private static string _describe(JsonElement node) =>
    $"{WorkTableLockOrder.NodeType(node)} {(node.TryGetProperty("Index Name", out var i) ? i.GetString() : "")}";

  private static Guid _id() => TrackedGuid.New().Value;

  private Task<NpgsqlConnection> _openAsync() => WorkTableLockOrder.OpenAsync(ConnectionString);

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private static Task _setAsync(NpgsqlConnection conn, Guid message, string assignments) =>
    _execAsync(conn, $"UPDATE wh_inbox_state SET {assignments} WHERE message_id = '{message}'");

  private async Task<List<Guid>> _streamAsync(NpgsqlConnection conn, int count, bool isEvent) {
    var stream = _id();
    var rows = new List<Guid>();
    for (var i = 0; i < count; i++) {
      rows.Add(await _insertAsync(conn, stream, isEvent));
    }
    return rows;
  }

  /// <summary>One pending, unowned row, received a millisecond after the one inserted before it.</summary>
  private async Task<Guid> _insertAsync(NpgsqlConnection conn, Guid? stream, bool isEvent, int priority = 150) {
    var id = _id();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (@id, 'TestHandler', 'TestMessage', '{}', '{}', NOW() - INTERVAL '1 minute' + @ord * INTERVAL '1 millisecond', @stream, @event, @priority)
        RETURNING message_id, stream_id, received_at, priority, is_event)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, 0, 0 FROM m
      """;
    cmd.Parameters.AddWithValue("id", id);
    cmd.Parameters.AddWithValue("ord", _arrival++);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(stream), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)stream ?? DBNull.Value });
    cmd.Parameters.AddWithValue("event", isEvent);
    cmd.Parameters.AddWithValue(nameof(priority), priority);
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task<List<Waiting>> _reportAsync(NpgsqlConnection conn, string arguments = "") {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id, is_event, head_message_id, head_state, head_instance_id, head_attempts, head_failure_reason, head_error "
      + $"FROM wh_report_inbox_rows_awaiting_head({arguments})";
    var rows = new List<Waiting>();
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync()) {
      rows.Add(new Waiting(r.GetGuid(0), r.GetBoolean(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetGuid(4),
        r.IsDBNull(5) ? null : r.GetInt32(5), r.IsDBNull(6) ? null : r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7)));
    }
    return rows;
  }
}
