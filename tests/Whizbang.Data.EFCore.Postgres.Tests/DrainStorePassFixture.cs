// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Shared setup for the store pass's tests (#2958, round 6 D5): received events stored through the coordinator from real
/// envelopes, leased to one instance as a claim leases them, with a perspective that consumes their type.
/// </summary>
internal static class DrainStorePassFixture {
  public const string EVENT_TYPE = "Probe.DrainStore.Deposited, Probe.DrainStore";
  public const string PERSPECTIVE = "Probe.DrainStore.Balance+Projection";

  public static InboxMessage Received(Guid streamId) {
    var messageId = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonSerializer.SerializeToElement(new { probe = true }),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    return new InboxMessage {
      MessageId = messageId,
      HandlerName = "ProbeHandler",
      Envelope = envelope,
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
      MessageType = EVENT_TYPE,
      StreamId = streamId,
      IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
    };
  }

  /// <summary>Stores the events through the coordinator and registers the perspective that consumes their type.</summary>
  public static async Task StoreAsync(WorkCoordinationDbContext dbContext, NpgsqlConnection conn, params InboxMessage[] rows) {
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(dbContext, JsonContextRegistry.CreateCombinedOptions());
    await coordinator.StoreInboxMessagesAsync(rows, partitionCount: 10000);
    await HolderReleaseFixture.ExecAsync(conn, """
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
      VALUES (gen_random_uuid(), @type, 'perspective', @target, 'test-svc', @type, NOW(), NOW())
      ON CONFLICT DO NOTHING
      """, ("type", EVENT_TYPE), ("target", PERSPECTIVE));
  }

  /// <summary>
  /// Leases the rows to <paramref name="instance"/> and writes their streams' ledger rows, as a claim's acquisition and
  /// ledger pass do (202), without running the claim's store pass.
  /// </summary>
  public static Task LeaseAsync(NpgsqlConnection conn, Guid instance, params InboxMessage[] rows) =>
    HolderReleaseFixture.ExecAsync(conn, """
      UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes', attempts = 1
      WHERE message_id = ANY(@ids);
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, lease_expiry, last_activity_at)
      SELECT s.stream_id, s.partition_number, @inst, NOW() + INTERVAL '5 minutes', NOW()
      FROM wh_inbox_state s WHERE s.message_id = ANY(@ids)
      ON CONFLICT (stream_id) DO UPDATE SET assigned_instance_id = EXCLUDED.assigned_instance_id, lease_expiry = EXCLUDED.lease_expiry;
      """,
      ("inst", instance), ("ids", rows.Select(r => r.MessageId).ToArray()));

  /// <summary>The drain's fetch for <paramref name="streams"/>: the ids it returned.</summary>
  public static async Task<List<Guid>> FetchStoredAsync(NpgsqlConnection conn, Guid instance, params Guid[] streams) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id FROM fetch_inbox_batch_stored(@streams, @inst, 100, NULL, 10000)";
    cmd.Parameters.AddWithValue(nameof(streams), streams);
    cmd.Parameters.AddWithValue("inst", instance);
    var ids = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

  public static Task<long> StoredCountAsync(NpgsqlConnection conn, Guid eventId) =>
    HolderReleaseFixture.ScalarAsync<long>(conn, "SELECT count(*) FROM wh_event_store WHERE event_id = @e", ("e", eventId));

  /// <summary>The holder of the perspective work queued for the event, or null when it is queued unleased.</summary>
  public static async Task<Guid?> PerspectiveHolderAsync(NpgsqlConnection conn, Guid eventId) =>
    await HolderReleaseFixture.ScalarAsync<object>(conn,
      "SELECT instance_id FROM wh_perspective_events WHERE event_id = @e", ("e", eventId)) is Guid holder ? holder : null;
}
