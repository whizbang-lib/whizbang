// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The drain publishes a stream only as a prefix: its fetch returns a stream's rows only up to the stream's first pending
/// row this instance does not hold under a live lease (#3001).
/// </summary>
/// <remarks>
/// <para>
/// A claim walks a stream past the rows its instance already has in flight and leases the rows behind them. If one of the
/// in-flight rows then fails, the failure flush releases it (deferred) and the rest of the run it read, but not the rows
/// the claim leased after it read the run (930's header accepts that). The next fetch returned the instance's live
/// leases of the stream, the later rows without the failed one, and the drain published them ahead of the retry. The
/// fetch checked that a row was leased to the instance, never that what it returned was a prefix of the stream.
/// </para>
/// <para>
/// The continuation was already a prefix (its walk stops at the first row neither held here nor takeable); its test
/// below is a guard.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1691_TheDrainPublishesAStreamOnlyAsAPrefix.sql</code-under-test>
[Category("Shard5")]
public class OutboxDrainPrefixSqlTests : EFCoreTestBase {

  /// <summary>A continuation cursor before every row.</summary>
  private static readonly long[] _fromTheStart = [0L];

  /// <summary>How process_outbox_failures parks an at-most-once occurrence that failed: never to be retried.</summary>
  private const string PARKED =
    "instance_id = NULL, lease_expiry = NULL, status = status | 32768, scheduled_for = 'infinity'::TIMESTAMPTZ";

  [Test]
  public async Task Fetch_AFailureReleasedWhileAClaimLeasedPastTheRun_ReturnsNothingAheadOfTheRetryAsync() {
    // #3001, the exact sequence, through the functions a deployed instance calls.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    var rows = await _rowsAsync(conn, stream, 4);

    // 1. A claim leases r1, r2 (run length 2), and the drain is publishing them.
    var first = await _claimAsync(conn, instance, runLength: 2);
    await Assert.That(first.Order()).IsEquivalentTo(rows.Take(2).Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the premise: the first claim takes the stream's first two rows");

    // 2. Before r1's failure is flushed, the next claim walks past the instance's in-flight r1, r2 and leases r3, r4. It
    //    is still open when the flush reads the run, so the flush does not see r3, r4 as leased.
    await using var claimer = await _openAsync();
    await using var claimTx = await claimer.BeginTransactionAsync();
    var second = await _claimAsync(claimer, instance, runLength: 2, tx: claimTx);
    await Assert.That(second.Order()).IsEquivalentTo(rows.Skip(2).Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the premise: the claim walks past the instance's own in-flight rows");

    // 3. r1 failed to publish; the flush releases r1 (deferred) and the rest of the run it read (r2).
    await using (var fail = conn.CreateCommand()) {
      fail.CommandText = "SELECT process_outbox_failures(@f::jsonb, NOW())";
      fail.Parameters.AddWithValue("f", _failuresJson([rows[0]]));
      await fail.ExecuteNonQueryAsync();
    }
    await claimTx.CommitAsync();
    await Assert.That(await _countAsync(conn, rows.Skip(2).ToList(), $"instance_id = '{instance}'")).IsEqualTo(2)
      .Because("the premise: r3, r4 stay leased to the instance after the flush");

    // 4. The next fetch must not return r3, r4 ahead of r1's retry.
    var fetched = await _fetchAsync(conn, instance, stream);

    await Assert.That(fetched).IsEmpty()
      .Because("r1 is pending and no longer this instance's: publishing r3, r4 now would put them ahead of r1's retry");
  }

  [Test]
  public async Task Fetch_OnceTheRetryIsBackInTheInstancesHands_TheStreamDrainsInOrderAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    var rows = await _rowsAsync(conn, stream, 4);
    // r1 released after a failure and due again; r2..r4 leased here (r2 released by the same flush).
    await _setAsync(conn, rows[0], "instance_id = NULL, lease_expiry = NULL, status = status | 32768, scheduled_for = NOW() - INTERVAL '1 second'");
    await _setAsync(conn, rows[1], "instance_id = NULL, lease_expiry = NULL");
    await _leaseAsync(conn, rows.Skip(2), instance);

    var retried = await _claimAsync(conn, instance, runLength: 2);
    var fetched = await _fetchAsync(conn, instance, stream);

    await Assert.That(retried.Order()).IsEquivalentTo(rows.Take(2).Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the claim takes the retried row and the one after it, from the stream's first row");
    await Assert.That(fetched).IsEquivalentTo(rows, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("with every earlier row in this instance's hands, the fetch returns the whole stream, in order");
  }

  [Test]
  public async Task Fetch_AStreamWhoseEarlierRowAnotherInstanceStillLeases_ReturnsNothingOfItAsync() {
    var other = Guid.CreateVersion7();
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    var rows = await _rowsAsync(conn, stream, 3);
    await _leaseAsync(conn, rows.Take(1), other);
    await _leaseAsync(conn, rows.Skip(1), instance);

    var fetched = await _fetchAsync(conn, instance, stream);

    await Assert.That(fetched).IsEmpty()
      .Because("the stream's first row is in another instance's hands: what this instance holds behind it waits");
  }

  [Test]
  public async Task Fetch_ARowMerelyScheduledForLater_HoldsBackNothingAsync() {
    // 897: a row scheduled for later and never failed is not part of its stream's order until it comes due.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    var rows = await _rowsAsync(conn, stream, 3);
    await _setAsync(conn, rows[0], "scheduled_for = NOW() + INTERVAL '1 day'");
    await _leaseAsync(conn, rows.Skip(1), instance);

    var fetched = await _fetchAsync(conn, instance, stream);

    await Assert.That(fetched).IsEquivalentTo(rows.Skip(1), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a timer row that never failed does not hold the rows emitted after it");
  }

  [Test]
  public async Task Fetch_ARowParkedForever_HoldsBackNothingAsync() {
    // An at-most-once occurrence that failed is parked: Failed, scheduled for 'infinity' (process_outbox_failures). It
    // is no retry to wait for, so the rows behind it are the stream's next ones; held behind it they would never go out.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    var rows = await _rowsAsync(conn, stream, 3);
    await _setAsync(conn, rows[0], PARKED);
    await _leaseAsync(conn, rows.Skip(1), instance);

    var fetched = await _fetchAsync(conn, instance, stream);

    await Assert.That(fetched).IsEquivalentTo(rows.Skip(1), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("nothing will ever publish the parked row, so waiting for it is waiting forever");
  }

  [Test]
  public async Task Claim_ARowParkedForever_HoldsBackNothingAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    var rows = await _rowsAsync(conn, stream, 3);
    await _setAsync(conn, rows[0], PARKED);

    var claimed = await _claimAsync(conn, instance, runLength: 10);

    await Assert.That(claimed.Order()).IsEquivalentTo(rows.Skip(1).Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a parked row is no longer in its stream's order: the claim takes the rows behind it");
  }

  [Test]
  public async Task Continue_ARowParkedForever_HoldsBackNothingAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    await _ledgerAsync(conn, stream, instance);
    var rows = await _rowsAsync(conn, stream, 3);
    await _setAsync(conn, rows[0], PARKED);
    await _leaseAsync(conn, rows.Skip(1), instance);

    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id FROM wh_continue_outbox_streams_in_emission_order(@inst, @streams, @after, 10)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("streams", new[] { stream });
    cmd.Parameters.AddWithValue("after", _fromTheStart);
    var continued = await _readIdsAsync(cmd);

    await Assert.That(continued).IsEquivalentTo(rows.Skip(1), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the continuation moves past a parked row as the claim and the fetch do");
  }

  [Test]
  public async Task Fetch_TheStreamsOfOtherInstancesAndSingletons_AreUnaffectedAsync() {
    // Two streams, one held back and one not, and a singleton (no stream): the gate is per stream.
    var other = Guid.CreateVersion7();
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var held = Guid.NewGuid();
    var free = Guid.NewGuid();
    var heldRows = await _rowsAsync(conn, held, 2);
    var freeRows = await _rowsAsync(conn, free, 2);
    var single = Guid.CreateVersion7();
    await _insertAsync(conn, single, null);
    await _leaseAsync(conn, heldRows.Take(1), other);
    await _leaseAsync(conn, [heldRows[1], .. freeRows, single], instance);

    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id FROM fetch_outbox_batch_in_stream_order(@streams, @inst, 100)";
    cmd.Parameters.AddWithValue("streams", new[] { held, free, single });
    cmd.Parameters.AddWithValue("inst", instance);
    var fetched = await _readIdsAsync(cmd);

    await Assert.That(fetched.Order()).IsEquivalentTo(freeRows.Append(single).Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("only the stream whose first row is elsewhere is held back");
  }

  [Test]
  public async Task Continue_AfterAFailureReleasedTheStreamsFirstRow_ContinuesNothingAsync() {
    // The continuation was already a prefix: this is a guard that it stays one.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    await _ledgerAsync(conn, stream, instance);
    var rows = await _rowsAsync(conn, stream, 4);
    await _setAsync(conn, rows[0], "status = status | 32768, scheduled_for = NOW() + INTERVAL '1 minute'");
    await _leaseAsync(conn, rows.Skip(2), instance);

    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id FROM wh_continue_outbox_streams_in_emission_order(@inst, @streams, @after, 10)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("streams", new[] { stream });
    cmd.Parameters.AddWithValue("after", _fromTheStart);
    var continued = await _readIdsAsync(cmd);

    await Assert.That(continued).IsEmpty()
      .Because("the stream's first row is a deferred retry, not this instance's: nothing behind it is continued");
  }

  [Test]
  public async Task Fetch_OnAHotStream_TheGateReadsAnIndex_NotTheBacklogAsync() {
    // One probe per stream: the first pending row this instance does not hold, read in emission order through an index,
    // never a scan of the outbox.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    await using (var seed = conn.CreateCommand()) {
      seed.CommandText = @"
        INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
                               stream_id, partition_number, instance_id, lease_expiry)
        SELECT gen_random_uuid(), 'test-topic', 'TestEvent', '{}', '{}', 0, 0,
               TIMESTAMPTZ '2026-01-01' + r * INTERVAL '1 millisecond', @stream, 0,
               CASE WHEN r <= 100 THEN @inst END, CASE WHEN r <= 100 THEN NOW() + INTERVAL '5 minutes' END
        FROM generate_series(1, 20000) r;
        ANALYZE wh_outbox;";
      seed.Parameters.AddWithValue(nameof(stream), stream);
      seed.Parameters.AddWithValue("inst", instance);
      await seed.ExecuteNonQueryAsync();
    }

    var plans = await ExecutedPlans.CaptureAsync(conn, async () => _ = await _fetchAsync(conn, instance, stream));

    var scans = plans
      .SelectMany(p => ExecutedPlans.Nodes(p.GetProperty("Plan")))
      .Where(n => n.TryGetProperty("Relation Name", out var r) && r.GetString() == "wh_outbox")
      .Select(n => n.GetProperty("Node Type").GetString())
      .ToList();
    await Assert.That(scans).IsNotEmpty().Because("the fetch reads the outbox");
    await Assert.That(scans).DoesNotContain("Seq Scan")
      .Because($"the fetch and its gate read the outbox through indexes, never the backlog; it read: {string.Join(", ", scans)}");
  }

  [Test]
  public async Task Fetch_AStreamAskedForTwice_ReturnsItsRowsOnceAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    var rows = await _rowsAsync(conn, stream, 2);
    await _leaseAsync(conn, rows, instance);

    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id FROM fetch_outbox_batch_in_stream_order(@streams, @inst, 100)";
    cmd.Parameters.AddWithValue("streams", new[] { stream, stream });
    cmd.Parameters.AddWithValue("inst", instance);
    var fetched = await _readIdsAsync(cmd);

    await Assert.That(fetched).IsEquivalentTo(rows, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the gate is one per stream, however often the stream is asked for: a second would publish its rows twice");
  }

  [Test]
  public async Task Fetch_OnAGenericPlan_JoinsEachRowToItsStreamsGate_NotToEveryGateAsync() {
    // A drain calls the fetch many times on one session, and PL/pgSQL moves a statement to a generic plan after five
    // calls. That plan is made without the streams asked for; taken for ten (what an unnest of an unknown array is
    // estimated at), it compared every row with every stream's gate, 90,000 comparisons for the 300 streams here. The
    // backlog behind them is what makes the planner expect one leased row rather than many, as a real one does.
    const int streamCount = 300;
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    Guid[] streams = [.. Enumerable.Range(0, streamCount).Select(_ => Guid.NewGuid())];
    await using (var seed = conn.CreateCommand()) {
      seed.CommandText = @"
        INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
                               stream_id, partition_number, instance_id, lease_expiry)
        SELECT gen_random_uuid(), 'test-topic', 'TestEvent', '{}', '{}', 0, 0, NOW(), s, 0, @inst, NOW() + INTERVAL '5 minutes'
        FROM unnest(@streams) s;
        INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
                               stream_id, partition_number)
        SELECT gen_random_uuid(), 'test-topic', 'TestEvent', '{}', '{}', 0, 0, NOW(), gen_random_uuid(), 0
        FROM generate_series(1, 5000);
        ANALYZE wh_outbox;
        SET plan_cache_mode = force_generic_plan;";
      seed.Parameters.AddWithValue(nameof(streams), streams);
      seed.Parameters.AddWithValue("inst", instance);
      await seed.ExecuteNonQueryAsync();
    }

    var plans = await ExecutedPlans.CaptureAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT count(*) FROM fetch_outbox_batch_in_stream_order(@streams, @inst, 100)";
      cmd.Parameters.AddWithValue(nameof(streams), streams);
      cmd.Parameters.AddWithValue("inst", instance);
      await Assert.That(Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture)).IsEqualTo(streamCount);
    });

    var gateScans = plans
      .SelectMany(p => ExecutedPlans.Nodes(p.GetProperty("Plan")))
      .Where(n => n.TryGetProperty("CTE Name", out var cte) && cte.GetString() == "prefix_gates")
      .Select(n => n.GetProperty("Actual Loops").GetDouble())
      .ToList();
    await Assert.That(gateScans).IsNotEmpty().Because("the premise: the fetch joins its rows to the gates");
    await Assert.That(gateScans.Max()).IsEqualTo(1d)
      .Because("the gates are read once and looked up by stream, never read again for every row");
  }

  // --- helpers ---------------------------------------------------------------------------------------

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task _registerAsync(NpgsqlConnection conn, Guid instanceId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at)
      VALUES (@inst, 'test', 'test-host', 1, NOW(), NOW())
      ON CONFLICT (instance_id) DO UPDATE SET last_heartbeat_at = NOW()";
    cmd.Parameters.AddWithValue("inst", instanceId);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _ledgerAsync(NpgsqlConnection conn, Guid stream, Guid instanceId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, last_activity_at, lease_expiry)
      VALUES (@stream, 0, @inst, NOW() - INTERVAL '1 minute', NOW() + INTERVAL '5 minutes')";
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("inst", instanceId);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _insertAsync(NpgsqlConnection conn, Guid messageId, Guid? stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number)
      VALUES (@id, 'test-topic', 'TestEvent', '{}', '{}', 0, 0, clock_timestamp(), @stream, 0)";
    cmd.Parameters.AddWithValue("id", messageId);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(stream), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)stream ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>Unowned rows appended to a stream, in emission order.</summary>
  private static async Task<List<Guid>> _rowsAsync(NpgsqlConnection conn, Guid stream, int count) {
    var ids = new List<Guid>();
    for (var i = 0; i < count; i++) {
      var id = Guid.CreateVersion7();
      await _insertAsync(conn, id, stream);
      ids.Add(id);
    }
    return ids;
  }

  private static async Task _setAsync(NpgsqlConnection conn, Guid messageId, string assignments) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"UPDATE wh_outbox SET {assignments} WHERE message_id = @id";
    cmd.Parameters.AddWithValue("id", messageId);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _leaseAsync(NpgsqlConnection conn, IEnumerable<Guid> ids, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "UPDATE wh_outbox SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<List<Guid>> _claimAsync(NpgsqlConnection conn, Guid instance, int runLength, NpgsqlTransaction? tx = null) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = @"SELECT message_id FROM claim_orphaned_outbox(
      @inst, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', 100, @run, 1)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("run", runLength);
    return await _readIdsAsync(cmd);
  }

  private static async Task<List<Guid>> _fetchAsync(NpgsqlConnection conn, Guid instance, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id FROM fetch_outbox_batch_in_stream_order(@streams, @inst, 100)";
    cmd.Parameters.AddWithValue("streams", new[] { stream });
    cmd.Parameters.AddWithValue("inst", instance);
    return await _readIdsAsync(cmd);
  }

  private static async Task<List<Guid>> _readIdsAsync(NpgsqlCommand cmd) {
    var ids = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, List<Guid> ids, string predicate) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT count(*) FROM wh_outbox WHERE message_id = ANY(@ids) AND {predicate}";
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static string _failuresJson(IEnumerable<Guid> ids) =>
    JsonSerializer.Serialize(ids.Select(id => new Dictionary<string, object> {
      ["MessageId"] = id,
      ["CompletedStatus"] = 0,
      ["Error"] = "transport refused",
      ["Reason"] = 0,
    }).ToList());
}
