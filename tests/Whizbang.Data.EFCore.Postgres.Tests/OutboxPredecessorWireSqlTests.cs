// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The drain's fetch and continuation return an order-critical event's published predecessor (#1627): an event held
/// until stamped, written here, carries the commit sequence and type of its stream's previous published event, as the
/// stamper recorded them. Every other event (the normal flow, and a received event forwarded from here) carries none,
/// so nothing new goes on the wire for it.
/// </summary>
/// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
[Category("Shard2")]
public class OutboxPredecessorWireSqlTests : EFCoreTestBase {
  private const string UNTIL_STAMPED = "'infinity'::timestamptz";
  private const string FAR_FUTURE = "NOW() + INTERVAL '1 hour'";

  [Test]
  public async Task Fetch_AnEventHeldUntilStamped_CarriesItsRecordedPredecessorAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var instance = await _instanceAsync(conn);
    var stream = (Guid)TrackedGuid.New();
    var created = await _eventAsync(conn, instance, stream, "OrderCreated", hold: null);
    var shipped = await _eventAsync(conn, instance, stream, "OrderShipped", UNTIL_STAMPED);
    await _stampAsync(conn);

    var rows = await _coordinator(dbContext).FetchOutboxBatchAsync([stream], instance, 100, null);

    var first = rows.Single(r => r.MessageId == created);
    var second = rows.Single(r => r.MessageId == shipped);
    await Assert.That(second.PredecessorCommitSequence).IsEqualTo(first.CommitSequence)
      .Because("the receiver matches the predecessor by the position it went out with");
    await Assert.That(second.PredecessorEventType).IsEqualTo("OrderCreated")
      .Because("the receiver waits only for a predecessor of a type it consumes");
    await Assert.That(first.PredecessorCommitSequence).IsNull().Because("the first event of the normal flow carries nothing new");
    await Assert.That(first.PredecessorEventType).IsNull();
  }

  [Test]
  public async Task Fetch_AnEventOfTheNormalFlow_CarriesNoPredecessorAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var instance = await _instanceAsync(conn);
    var stream = (Guid)TrackedGuid.New();
    _ = await _eventAsync(conn, instance, stream, "OrderCreated", hold: null);
    var bounded = await _eventAsync(conn, instance, stream, "OrderShipped", FAR_FUTURE);
    var racing = await _eventAsync(conn, instance, stream, "OrderClosed", hold: null);
    await _stampAsync(conn);

    var rows = await _coordinator(dbContext).FetchOutboxBatchAsync([stream], instance, 100, null);

    foreach (var id in new[] { bounded, racing }) {
      var row = rows.Single(r => r.MessageId == id);
      await Assert.That(row.PredecessorCommitSequence).IsNull()
        .Because("only an order-critical event (held until stamped) puts its predecessor on the wire");
      await Assert.That(row.PredecessorEventType).IsNull();
    }
  }

  [Test]
  public async Task Fetch_AReceivedEventHeldUntilStamped_CarriesNoPredecessorAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var instance = await _instanceAsync(conn);
    var stream = (Guid)TrackedGuid.New();
    _ = await _eventAsync(conn, instance, stream, "OrderCreated", hold: null);
    var forwarded = await _eventAsync(conn, instance, stream, "OrderImported", UNTIL_STAMPED, origin: (Guid)TrackedGuid.New());
    await _stampAsync(conn);

    var row = (await _coordinator(dbContext).FetchOutboxBatchAsync([stream], instance, 100, null)).Single(r => r.MessageId == forwarded);

    await Assert.That(row.PredecessorCommitSequence).IsNull()
      .Because("a forwarded event goes out with its origin's position, which this service's sequences do not number");
    await Assert.That(row.PredecessorEventType).IsNull();
  }

  [Test]
  public async Task Continue_ReturnsTheRecordedPredecessor_AsTheFetchDoesAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var instance = await _instanceAsync(conn);
    var stream = (Guid)TrackedGuid.New();
    await _ownStreamAsync(conn, stream, instance);
    var created = await _eventAsync(conn, instance, stream, "OrderCreated", hold: null);
    var shipped = await _eventAsync(conn, instance, stream, "OrderShipped", UNTIL_STAMPED);
    await _stampAsync(conn);

    var rows = await _coordinator(dbContext).ContinueOutboxStreamsAsync(
      [new OutboxStreamCursor(stream, Guid.Empty)], instance, runLength: 10, maxBytes: null);

    var first = rows.Single(r => r.MessageId == created);
    var second = rows.Single(r => r.MessageId == shipped);
    await Assert.That(second.PredecessorCommitSequence).IsEqualTo(first.CommitSequence)
      .Because("the drain continues a stream through this function, so it must carry what the fetch carries");
    await Assert.That(second.PredecessorEventType).IsEqualTo("OrderCreated");
  }

  /// <summary>
  /// #2705: an event held until stamped, stored through the driver's own store, is not fetched before its stamp and is
  /// then fetched with the commit sequence the stamper gave it, the position the drain puts on the wire (sseq).
  /// </summary>
  [Test]
  public async Task AnUntilStampedEvent_IsFetchedOnlyOnceStamped_WithItsRealOriginPositionAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var instance = await _instanceAsync(conn);
    var stream = (Guid)TrackedGuid.New();
    var message = CreateTestOutboxMessage((Guid)TrackedGuid.New(), "orders", stream, isEvent: true) with {
      SequenceHoldMilliseconds = SequenceHold.UNTIL_STAMPED_MILLISECONDS,
    };
    var coordinator = _coordinator(dbContext);
    await coordinator.StoreOutboxMessagesAsync([message], partitionCount: 10000);
    await using (var lease = conn.CreateCommand()) {
      lease.CommandText = "UPDATE wh_outbox SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @id";
      lease.Parameters.AddWithValue("inst", instance);
      lease.Parameters.AddWithValue("id", message.MessageId);
      await lease.ExecuteNonQueryAsync();
    }

    await Assert.That(await coordinator.FetchOutboxBatchAsync([stream], instance, 100, null)).IsEmpty()
      .Because("an event held until stamped never goes out without its position");

    await _stampAsync(conn);
    long sequence;
    await using (var read = conn.CreateCommand()) {
      read.CommandText = "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id";
      read.Parameters.AddWithValue("id", message.MessageId);
      sequence = (long)(await read.ExecuteScalarAsync())!;
    }
    var row = (await coordinator.FetchOutboxBatchAsync([stream], instance, 100, null)).Single();

    await Assert.That(sequence).IsGreaterThan(0L);
    await Assert.That(row.CommitSequence).IsEqualTo(sequence)
      .Because("the drain stamps the wire's origin position from this");
  }

  // ============================================================================
  // helpers
  // ============================================================================

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext dbContext) =>
    new(dbContext, JsonContextRegistry.CreateCombinedOptions());

  private static async Task<Guid> _eventAsync(
      NpgsqlConnection conn, Guid instance, Guid stream, string type, string? hold, Guid? origin = null) {
    var id = (Guid)TrackedGuid.New();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $$"""
      INSERT INTO wh_outbox
        (message_id, destination, message_type, envelope_type, event_data, metadata, status, attempts,
         created_at, stream_id, partition_number, instance_id, lease_expiry, is_event, sequence_hold_until)
      VALUES (@id, 'orders', @type, 'TestEnvelope', '{"payload":1}', '{"hop":1}', 1, 1,
              NOW(), @stream, 0, @inst, NOW() + INTERVAL '5 minutes', true, {{hold ?? "NULL"}});
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at, origin_service_id,
         origin_commit_sequence)
      VALUES
        (@id, @stream, @stream, 'TestAggregate',
         (SELECT COALESCE(MAX(version), 0) + 1 FROM wh_event_store WHERE stream_id = @stream),
         @type, NULL, NOW(), @origin, CASE WHEN @origin IS NULL THEN NULL ELSE 5 END);
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue(nameof(type), type);
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(origin), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)origin ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task _stampAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stamp_pending_commit_sequences(100)";
    _ = await cmd.ExecuteScalarAsync();
  }

  private static async Task<Guid> _instanceAsync(NpgsqlConnection conn) {
    var id = (Guid)TrackedGuid.New();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@id, 'test-svc', 'test-host', 1, NOW(), NOW(), '{}'::jsonb)
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task _ownStreamAsync(NpgsqlConnection conn, Guid stream, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, lease_expiry, last_activity_at)
      VALUES (@stream, 0, @inst, NOW() + INTERVAL '5 minutes', NOW())
      """;
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("inst", instance);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext dbContext) {
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync();
    }
    return conn;
  }
}
