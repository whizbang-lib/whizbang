// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The inbox drain dispatches a stream only as a prefix: its fetch returns a stream's commands, and its events, only up to
/// the first pending one of that kind this instance does not hold under a live lease (#3346).
/// </summary>
/// <remarks>
/// <para>
/// Since migration 1711 a claim leases a stream only from its first pending row. When one claim leased several rows and the
/// first then failed, the failure flush released that row alone, deferred; the rows behind it stayed leased, and the next
/// fetch returned them ahead of its retry. The outbox's fetch has had this gate since 1691
/// (<see cref="OutboxDrainPrefixSqlTests"/>).
/// </para>
/// <para>
/// What ends a stream is the claim's rule (<see cref="InboxStreamPrefixClaimSqlTests"/>): commands and events apart; a row
/// parked for good, and one merely scheduled for later, hold back nothing.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1800_TheInboxDrainDispatchesAStreamOnlyAsAPrefix.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class InboxDrainPrefixSqlTests : EFCoreTestBase {
  private const int FAILED = 32768;
  private const string RETRY_LATER = "instance_id = NULL, lease_expiry = NULL, status = status | 32768, scheduled_for = NOW() + INTERVAL '1 minute'";
  private const string PARKED = "instance_id = NULL, lease_expiry = NULL, status = status | 32768, scheduled_for = 'infinity'::TIMESTAMPTZ";

  /// <summary>#3346, the exact sequence, through what a deployed instance calls: claim, fetch, failure flush, fetch.</summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Fetch_TheHeadOfALeasedRunFails_ReturnsNothingAheadOfItsRetryAsync(bool isEvent) {
    var instance = _id();
    await using var dbContext = CreateDbContext();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = await _rowsAsync(conn, _id(), 3, isEvent);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(dbContext, JsonContextRegistry.CreateCombinedOptions());

    await _claimWorkAsync(conn, instance);
    var handed = await _fetchAsync(conn, instance, rows);
    await coordinator.ReportFailuresAsync(WorkCategory.Inbox,
      [new MessageFailure { MessageId = rows[0], CompletedStatus = MessageProcessingStatus.Stored, Error = "boom" }]);
    var stillLeased = await _countAsync(conn, rows.Skip(1), $"instance_id = '{instance}' AND lease_expiry > NOW()");
    var fetched = await _fetchAsync(conn, instance, rows);

    await Assert.That(handed).IsEquivalentTo(rows, CollectionOrdering.Matching).Because("precondition: one claim leased the whole run");
    await Assert.That(stillLeased).IsEqualTo(2).Because("precondition: the failure releases the failed row alone");
    await Assert.That(fetched).IsEmpty()
      .Because("the first row waits for its retry: handing out the rows behind it now would dispatch them ahead of it");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Fetch_OnceTheRetryIsClaimed_TheStreamIsOfferedAndDispatchedInOrder_UnchargedForTheWaitAsync(bool isEvent) {
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = await _rowsAsync(conn, _id(), 3, isEvent);
    await _claimWorkAsync(conn, instance);
    await _failAsync(conn, rows[0]);
    await _setAsync(conn, rows[0], "scheduled_for = NOW() - INTERVAL '1 second'");

    var offered = await _claimWorkAsync(conn, instance);
    var fetched = await _fetchAsync(conn, instance, rows);

    await Assert.That(offered).Contains(await _streamOfAsync(conn, rows[0])).Because("the claim that takes the retry offers the stream to the drain");
    await Assert.That(fetched).IsEquivalentTo(rows, CollectionOrdering.Matching)
      .Because("the head is back in this instance's hands, so the whole stream goes out, in order");
    await Assert.That(await _countAsync(conn, rows.Skip(1), "attempts = 1")).IsEqualTo(2)
      .Because("the rows that waited kept the lease of their one claim, and waiting is not an attempt");
  }

  /// <summary>
  /// The head is gone for good (dead-lettered, or completed) while the leases behind it are live: the next claim offers the
  /// stream and the drain dispatches it, with no lease having to lapse.
  /// </summary>
  [Test]
  [Arguments(false, false)]
  [Arguments(true, false)]
  [Arguments(false, true)]
  [Arguments(true, true)]
  public async Task Fetch_OnceTheHeadIsGone_TheRowsBehindItAreOfferedAndDispatched_UnderTheLeaseTheyHaveAsync(bool isEvent, bool completed) {
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = await _rowsAsync(conn, _id(), 3, isEvent);
    await _claimWorkAsync(conn, instance);
    await _failAsync(conn, rows[0]);
    var leases = await _scalarAsync<DateTime>(conn, $"SELECT min(lease_expiry) FROM wh_inbox_state WHERE instance_id = '{instance}'");
    var whileItWaits = await _fetchAsync(conn, instance, rows);

    await _execAsync(conn, completed
      ? $$"""SELECT process_inbox_completions('[{"MessageId":"{{rows[0]}}","Status":{{(int)MessageProcessingStatus.EventStored}}}]'::jsonb, NOW())"""
      : $"SELECT move_to_dead_letters('{_id()}', 'wh_inbox', '{rows[0]}', 99, 'boom', '{instance}', 'test-gen')");
    var offered = await _claimWorkAsync(conn, instance);
    var fetched = await _fetchAsync(conn, instance, rows);

    await Assert.That(whileItWaits).IsEmpty().Because("precondition: the rows wait behind the failed head");
    await Assert.That(offered).Contains(await _streamOfAsync(conn, rows[1]))
      .Because("a claim offers every stream whose rows the instance holds, so the drain looks again at the next poll");
    await Assert.That(fetched).IsEquivalentTo(rows.Skip(1), CollectionOrdering.Matching).Because("nothing stands before them any more");
    await Assert.That(await _scalarAsync<DateTime>(conn, $"SELECT min(lease_expiry) FROM wh_inbox_state WHERE instance_id = '{instance}'")).IsEqualTo(leases)
      .Because("they went out under the lease they had");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Fetch_ARowInTheMiddleFails_WhatStandsBeforeItStillGoesOutAsync(bool isEvent) {
    var instance = _id();
    await using var conn = await _openAsync();
    var rows = await _rowsAsync(conn, _id(), 4, isEvent);
    await _leaseAsync(conn, rows, instance);
    await _failAsync(conn, rows[2]);

    var fetched = await _fetchAsync(conn, instance, rows);

    await Assert.That(fetched).IsEquivalentTo(rows.Take(2), CollectionOrdering.Matching)
      .Because("only what stands behind the failed row waits for it");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Fetch_AFailedRow_HoldsBackOnlyItsOwnKindAsync(bool failedIsEvent) {
    // A command never waits for an event of its stream (#721), nor an event for a command (#1607).
    var instance = _id();
    var stream = _id();
    await using var conn = await _openAsync();
    var failedKind = await _rowsAsync(conn, stream, 2, failedIsEvent);
    var otherKind = await _rowsAsync(conn, stream, 2, !failedIsEvent);
    await _leaseAsync(conn, [.. failedKind, .. otherKind], instance);
    await _failAsync(conn, failedKind[0]);

    var fetched = await _fetchAsync(conn, instance, failedKind);

    await Assert.That(fetched).IsEquivalentTo(otherKind, CollectionOrdering.Matching)
      .Because("commands and events are ordered apart: the other kind moves, the failed row's own kind waits");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Fetch_ARowParkedForGood_AndARowMerelyScheduledForLater_HoldBackNothingAsync(bool isEvent) {
    var instance = _id();
    await using var conn = await _openAsync();
    var parked = await _rowsAsync(conn, _id(), 3, isEvent);
    var scheduled = await _rowsAsync(conn, _id(), 3, isEvent);
    await _leaseAsync(conn, [.. parked.Skip(1), .. scheduled.Skip(1)], instance);
    await _setAsync(conn, parked[0], PARKED);
    await _setAsync(conn, scheduled[0], "scheduled_for = NOW() + INTERVAL '1 hour'");

    await Assert.That(await _fetchAsync(conn, instance, parked)).IsEquivalentTo(parked.Skip(1), CollectionOrdering.Matching)
      .Because("a row that is never coming back is not waited for");
    await Assert.That(await _fetchAsync(conn, instance, scheduled)).IsEquivalentTo(scheduled.Skip(1), CollectionOrdering.Matching)
      .Because("a row that never failed takes its place in the stream when it comes due");
  }

  [Test]
  [Arguments("instance_id = '00000000-0000-0000-0000-0000000000c1', lease_expiry = NOW() + INTERVAL '5 minutes'")]
  [Arguments("instance_id = NULL, lease_expiry = NULL")]
  [Arguments("lease_expiry = NOW() - INTERVAL '1 second'")]
  public async Task Fetch_AFirstRowThisInstanceDoesNotHold_HoldsBackTheRowsBehindItAsync(string firstRow) {
    // Leased elsewhere, leased by nobody, and leased here until a moment ago: any instance may take or be handling it.
    var instance = _id();
    await using var conn = await _openAsync();
    var rows = await _rowsAsync(conn, _id(), 3, isEvent: false);
    await _leaseAsync(conn, rows, instance);
    await _setAsync(conn, rows[0], firstRow);

    await Assert.That(await _fetchAsync(conn, instance, rows)).IsEmpty();
  }

  [Test]
  public async Task Fetch_OtherStreams_AndRowsWithNoStream_AreUnaffected_AndAStreamNamedTwiceIsReturnedOnceAsync() {
    var instance = _id();
    await using var conn = await _openAsync();
    var held = await _rowsAsync(conn, _id(), 2, isEvent: false);
    var free = await _rowsAsync(conn, _id(), 2, isEvent: false);
    var single = await _insertAsync(conn, null, isEvent: false);
    var emptyStream = await _rowsAsync(conn, Guid.Empty, 2, isEvent: false);
    await _leaseAsync(conn, [held[1], .. free, single, emptyStream[1]], instance);
    await _setAsync(conn, held[0], RETRY_LATER);
    await _setAsync(conn, emptyStream[0], RETRY_LATER);
    var freeStream = await _streamOfAsync(conn, free[0]);

    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id FROM fetch_inbox_batch_stored(@streams, @inst, 100)";
    cmd.Parameters.AddWithValue("streams", new[] { await _streamOfAsync(conn, held[0]), freeStream, freeStream, single, emptyStream[1] });
    cmd.Parameters.AddWithValue("inst", instance);
    var fetched = await _readIdsAsync(cmd);

    await Assert.That(fetched.Order()).IsEquivalentTo(free.Concat([single, emptyStream[1]]).Order(), CollectionOrdering.Matching)
      .Because("only the stream whose first row failed waits; messages on no stream, or the empty one, are independent");
  }

  /// <summary>
  /// The gate looks no further than the last row the instance could dispatch: an event behind a deep backlog of commands
  /// on its stream, all of them later, costs no walk over them.
  /// </summary>
  [Test]
  public async Task Fetch_OnAHotStream_TheGateReadsTheRowsBeforeWhatItHolds_NotTheBacklogAsync() {
    var instance = _id();
    var stream = _id();
    await using var conn = await _openAsync();
    var rows = await _rowsAsync(conn, stream, 3, isEvent: true);
    await _leaseAsync(conn, rows, instance);
    await _backlogAsync(conn, stream, 20_000);

    var plans = await ExecutedPlans.CaptureAsync(conn, async () =>
      await Assert.That(await _fetchAsync(conn, instance, rows)).IsEquivalentTo(rows, CollectionOrdering.Matching));

    var scans = plans
      .SelectMany(p => ExecutedPlans.Nodes(p.GetProperty("Plan")))
      .Where(n => n.TryGetProperty("Relation Name", out var r) && r.GetString() == "wh_inbox_state")
      .ToList();
    await Assert.That(scans).IsNotEmpty().Because("the fetch and its gate read the lease table");
    await Assert.That(scans.Select(n => n.GetProperty("Node Type").GetString()!)).DoesNotContain("Seq Scan");
    foreach (var scan in scans.Where(n => n.GetProperty("Node Type").GetString() != "Bitmap Index Scan")) {
      var read = (scan.GetProperty("Actual Rows").GetDouble()
        + (scan.TryGetProperty("Rows Removed by Filter", out var removed) ? removed.GetDouble() : 0)) * scan.GetProperty("Actual Loops").GetDouble();
      await Assert.That(read).IsLessThanOrEqualTo(20).Because($"a read of the lease table must not grow with the backlog: {scan.GetRawText()}");
    }
  }

  /// <summary>A pooled session settles on a generic plan: the gates are then still read once, not once for every row.</summary>
  [Test]
  public async Task Fetch_OnAGenericPlan_ReadsItsGatesOnceAsync() {
    const int streamCount = 300;
    var instance = _id();
    await using var conn = await _openAsync();
    var held = new List<Guid>();
    for (var s = 0; s < streamCount; s++) {
      var rows = await _rowsAsync(conn, _id(), 2, isEvent: false);
      held.Add(rows[1]);
      await _setAsync(conn, rows[0], RETRY_LATER);
    }
    await _leaseAsync(conn, held, instance);
    await _backlogAsync(conn, null, 5_000);
    await _execAsync(conn, "SET plan_cache_mode = force_generic_plan");

    var plans = await ExecutedPlans.CaptureAsync(conn, async () => await Assert.That(await _fetchAsync(conn, instance, held)).IsEmpty());

    var loops = plans
      .SelectMany(p => ExecutedPlans.Nodes(p.GetProperty("Plan")))
      .Where(n => n.TryGetProperty("CTE Name", out var cte) && cte.GetString() == "prefix_gates")
      .Select(n => n.GetProperty("Actual Loops").GetDouble())
      .ToList();
    await Assert.That(loops).IsNotEmpty().Because("the premise: the fetch tests its rows against the gates");
    await Assert.That(loops.Max()).IsEqualTo(1d).Because("a generic plan expects one row, and must not compare every row with every gate");
  }

  // --- helpers ---------------------------------------------------------------------------------------

  private int _arrival;

  private static Guid _id() => TrackedGuid.New().Value;

  private Task<NpgsqlConnection> _openAsync() => HolderReleaseFixture.OpenAsync(ConnectionString);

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

  private static Task _registerAsync(NpgsqlConnection conn, Guid instance) => HolderReleaseFixture.HeartbeatAsync(conn, instance);

  /// <summary>One stream's rows in arrival order, unowned; an event is stored already, so the store pass leaves it alone.</summary>
  private async Task<List<Guid>> _rowsAsync(NpgsqlConnection conn, Guid stream, int count, bool isEvent) {
    var rows = new List<Guid>();
    for (var i = 0; i < count; i++) {
      rows.Add(await _insertAsync(conn, stream, isEvent));
    }
    return rows;
  }

  private async Task<Guid> _insertAsync(NpgsqlConnection conn, Guid? stream, bool isEvent) {
    var id = _id();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (@id, 'TestHandler', 'TestMessage', '{}', '{}', NOW() - INTERVAL '1 minute' + @ord * INTERVAL '1 millisecond', @stream, @event, 150)
        RETURNING message_id, stream_id, received_at, priority, is_event)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, chain_emitted_at)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, 0, 0, CASE WHEN is_event THEN NOW() END FROM m
      """;
    cmd.Parameters.AddWithValue("id", id);
    cmd.Parameters.AddWithValue("ord", _arrival++);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(stream), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)stream ?? DBNull.Value });
    cmd.Parameters.AddWithValue("event", isEvent);
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  /// <summary>Unowned commands behind everything inserted so far, on one stream or each on its own.</summary>
  private static async Task _backlogAsync(NpgsqlConnection conn, Guid? stream, int count) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT gen_random_uuid(), 'TestHandler', 'TestMessage', '{}', '{}', NOW() + r * INTERVAL '1 millisecond', COALESCE(@stream, gen_random_uuid()), FALSE, 150
        FROM generate_series(1, @count) r
        RETURNING message_id, stream_id, received_at, priority, is_event)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, 0, 0 FROM m;
      """;
    cmd.Parameters.Add(new NpgsqlParameter(nameof(stream), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)stream ?? DBNull.Value });
    cmd.Parameters.AddWithValue(nameof(count), count);
    await cmd.ExecuteNonQueryAsync();
    await _execAsync(conn, "ANALYZE wh_inbox; ANALYZE wh_inbox_state;");
  }

  private static async Task _setAsync(NpgsqlConnection conn, Guid messageId, string assignments) =>
    await _execAsync(conn, $"UPDATE wh_inbox_state SET {assignments} WHERE message_id = '{messageId}'");

  private static async Task _leaseAsync(NpgsqlConnection conn, IEnumerable<Guid> ids, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes', attempts = 1 WHERE message_id = ANY(@ids)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>The failure flush, as the coordinators call it: the row is released, marked failed and deferred.</summary>
  private static async Task _failAsync(NpgsqlConnection conn, Guid messageId) {
    await _execAsync(conn, $$"""SELECT process_inbox_failures('[{"MessageId":"{{messageId}}","CompletedStatus":1,"Error":"boom"}]'::jsonb, NOW())""");
    await Assert.That(await _countAsync(conn, [messageId], $"instance_id IS NULL AND (status & {FAILED}) <> 0 AND scheduled_for > NOW()")).IsEqualTo(1)
      .Because("precondition: the failed row is released and waits for its retry");
  }

  /// <summary>The claim a drain-storing instance runs; the streams it offers the drain.</summary>
  private static async Task<List<Guid>> _claimWorkAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT work_stream_id FROM claim_work(
        p_instance_id => @inst, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
        p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_drain_stores => TRUE)
      WHERE work_stream_id IS NOT NULL
      """;
    cmd.Parameters.AddWithValue("inst", instance);
    return await _readIdsAsync(cmd);
  }

  /// <summary>What the drain's fetch returns of the rows' streams for the instance, in the order it returns it.</summary>
  private static async Task<List<Guid>> _fetchAsync(NpgsqlConnection conn, Guid instance, List<Guid> rows) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id FROM fetch_inbox_batch_stored(ARRAY(SELECT DISTINCT s.stream_id FROM wh_inbox_state s WHERE s.message_id = ANY(@ids)), @inst, 100)";
    cmd.Parameters.AddWithValue("ids", rows.ToArray());
    cmd.Parameters.AddWithValue("inst", instance);
    return await _readIdsAsync(cmd);
  }

  private static Task<Guid> _streamOfAsync(NpgsqlConnection conn, Guid messageId) =>
    _scalarAsync<Guid>(conn, $"SELECT stream_id FROM wh_inbox_state WHERE message_id = '{messageId}'");

  private static async Task<List<Guid>> _readIdsAsync(NpgsqlCommand cmd) {
    var ids = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, IEnumerable<Guid> ids, string predicate) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT count(*) FROM wh_inbox_state WHERE message_id = ANY(@ids) AND {predicate}";
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }
}
