// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Through the Dapper coordinator, as through the EF Core one: when the first message of a leased run fails, the drain's
/// fetch gives out nothing behind it until its retry is claimed (#3346).
/// </summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1800_TheInboxDrainDispatchesAStreamOnlyAsAPrefix.sql</code-under-test>
public class DapperInboxDrainPrefixTests : PostgresTestBase {
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task TheHeadOfALeasedRunFails_TheRowsBehindItWaitForItsRetry_ThenGoOutInOrderAsync(bool isEvent) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync("SELECT record_heartbeat(@a, 'test', 'test-host', 1, '{}'::jsonb, NULL, NULL, NULL, 'pooled')", new { a = _a });
    IWorkCoordinator coordinator = new DapperWorkCoordinator(ConnectionString, JsonContextRegistry.CreateCombinedOptions());
    var stream = (Guid)TrackedGuid.New();
    var ids = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      var message = _received(stream, isEvent);
      ids.Add(message.MessageId);
      await coordinator.StoreInboxMessagesAsync([message], partitionCount: 10000);
    }

    await _claimAsync(conn);
    var handed = await _fetchAsync(coordinator, stream);
    await coordinator.ReportFailuresAsync(WorkCategory.Inbox,
      [new MessageFailure { MessageId = ids[0], CompletedStatus = MessageProcessingStatus.Stored, Error = "boom" }]);
    var whileItWaits = await _fetchAsync(coordinator, stream);
    await conn.ExecuteAsync("UPDATE wh_inbox_state SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = @id", new { id = ids[0] });
    await _claimAsync(conn);
    var onceRetried = await _fetchAsync(coordinator, stream);

    await Assert.That(handed).IsEquivalentTo(ids, CollectionOrdering.Matching).Because("precondition: one claim leased the whole run");
    await Assert.That(whileItWaits).IsEmpty().Because("the rows behind the failed one must not be dispatched ahead of its retry");
    await Assert.That(onceRetried).IsEquivalentTo(ids, CollectionOrdering.Matching);
  }

  /// <summary>
  /// A claim narrowed to one stream offers the one the drain can dispatch, not the urgent one that waits for its retry.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AWaitingUrgentStream_DoesNotKeepOtherWorkFromTheDrainAsync(bool isEvent) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync("SELECT record_heartbeat(@a, 'test', 'test-host', 1, '{}'::jsonb, NULL, NULL, NULL, 'pooled')", new { a = _a });
    IWorkCoordinator coordinator = new DapperWorkCoordinator(ConnectionString, JsonContextRegistry.CreateCombinedOptions());
    var waiting = (Guid)TrackedGuid.New();
    var head = _received(waiting, isEvent);
    var behind = _received(waiting, isEvent);
    var other = _received((Guid)TrackedGuid.New(), isEvent);
    foreach (var message in new[] { head, behind, other }) {
      await coordinator.StoreInboxMessagesAsync([message], partitionCount: 10000);
    }
    await _claimAsync(conn);
    _ = await _fetchAsync(coordinator, waiting);
    await conn.ExecuteAsync("UPDATE wh_inbox_state SET priority = 250 WHERE message_id = @id", new { id = other.MessageId });
    await conn.ExecuteAsync("UPDATE wh_inbox_state SET priority = 50 WHERE stream_id = @waiting", new { waiting });
    await coordinator.ReportFailuresAsync(WorkCategory.Inbox,
      [new MessageFailure { MessageId = head.MessageId, CompletedStatus = MessageProcessingStatus.Stored, Error = "boom" }]);

    var dispatched = new List<Guid>();
    for (var poll = 0; poll < 5; poll++) {
      // In SQL: this coordinator's own claim takes perspective streams only.
      var offered = await conn.QueryAsync<Guid>("""
        SELECT work_stream_id FROM claim_work(
          p_instance_id => @a, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
          p_max_streams => 1, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 1, p_drain_stores => TRUE)
        WHERE source = 'inbox'
        """, new { a = _a });
      foreach (var stream in offered) {
        dispatched.AddRange(await _fetchAsync(coordinator, stream));
      }
    }

    await Assert.That(dispatched).Contains(other.MessageId);
    await Assert.That(dispatched).DoesNotContain(behind.MessageId);
  }

  private static async Task<List<Guid>> _fetchAsync(IWorkCoordinator coordinator, Guid stream) =>
    [.. (await coordinator.FetchInboxBatchStoredAsync([stream], _a, 100, null, 10000)).Select(r => r.MessageId)];

  private static Task<int> _claimAsync(NpgsqlConnection conn) =>
    conn.ExecuteAsync("""
      SELECT count(*) FROM claim_work(
        p_instance_id => @a, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
        p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_drain_stores => TRUE)
      """, new { a = _a });

  private static InboxMessage _received(Guid stream, bool isEvent) {
    var id = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(id),
      Payload = JsonSerializer.SerializeToElement(new { probe = true }),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    return new InboxMessage {
      MessageId = id,
      HandlerName = "ProbeHandler",
      Envelope = envelope,
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
      MessageType = "Probe.DrainPrefix.Deposited, Probe.DrainPrefix",
      StreamId = stream,
      IsEvent = isEvent,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
    };
  }
}
