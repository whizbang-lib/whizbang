// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The Dapper coordinator reads what the drain puts on the wire (#1627): an event's commit sequence and origin, and an
/// order-critical event's published predecessor. Its row mapping named neither the event-store columns nor the
/// predecessor, so every event it drained went out with no origin position and a receiver could not order it.
/// </summary>
/// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
public class DapperOutboxPredecessorWireTests : PostgresTestBase {
  private DapperWorkCoordinator _build() => new(
    ConnectionString,
    Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(),
    NullLogger<DapperWorkCoordinator>.Instance);

  [Test]
  public async Task FetchAndContinue_CarryTheCommitSequence_AndAnOrderCriticalEventsPredecessorAsync() {
    var instance = Guid.CreateVersion7();
    var stream = Guid.CreateVersion7();
    var created = Guid.CreateVersion7();
    var shipped = Guid.CreateVersion7();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync("""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at)
      VALUES (@inst, 'test', 'test-host', 1, NOW(), NOW());
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, last_activity_at, lease_expiry)
      VALUES (@stream, 0, @inst, NOW(), NOW() + INTERVAL '5 minutes');
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number,
         instance_id, lease_expiry, is_event, sequence_hold_until)
      VALUES
        (@created, 'orders', 'OrderCreated', '{}', '{}', 1, 1, NOW(), @stream, 0, @inst, NOW() + INTERVAL '5 minutes', true, NULL),
        (@shipped, 'orders', 'OrderShipped', '{}', '{}', 1, 1, NOW(), @stream, 0, @inst, NOW() + INTERVAL '5 minutes', true,
         'infinity'::timestamptz);
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at)
      VALUES (@created, @stream, @stream, 'Order', 1, 'OrderCreated', NULL, NOW()),
             (@shipped, @stream, @stream, 'Order', 2, 'OrderShipped', NULL, NOW());
      """, new { inst = instance, stream, created, shipped });
    _ = await conn.ExecuteScalarAsync<int>("SELECT stamp_pending_commit_sequences(100)");
    var createdSequence = await conn.ExecuteScalarAsync<long>("SELECT commit_sequence FROM wh_event_store WHERE event_id = @created", new { created });

    var coordinator = _build();
    var fetched = await coordinator.FetchOutboxBatchAsync([stream], instance, 100, null);
    var continued = await coordinator.ContinueOutboxStreamsAsync([new OutboxStreamCursor(stream, Guid.Empty)], instance, 10, null);

    foreach (var rows in new[] { fetched, continued }) {
      var first = rows.Single(r => r.MessageId == created);
      var second = rows.Single(r => r.MessageId == shipped);
      await Assert.That(first.CommitSequence).IsEqualTo(createdSequence)
        .Because("the drain stamps the envelope's origin position from the row; without it every event goes out unpositioned");
      await Assert.That(first.OriginServiceId).IsNull();
      await Assert.That(first.OriginCommitSequence).IsNull();
      await Assert.That(first.PredecessorCommitSequence).IsNull();
      await Assert.That(second.PredecessorCommitSequence).IsEqualTo(createdSequence);
      await Assert.That(second.PredecessorEventType).IsEqualTo("OrderCreated");
    }
  }
}
