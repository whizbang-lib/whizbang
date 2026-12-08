// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The Dapper coordinator's storing fetch (#2958, round 6 D5) calls <c>fetch_inbox_batch_stored</c>, as the EF Core one
/// does: a held event the claim left unstored is stored and returned, and a stream whose pass stepped aside is logged.
/// </summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain#the-drain-stores-what-it-fetches</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
public class DapperDrainStoreTests : PostgresTestBase {
  private const string EVENT_TYPE = "Probe.DrainStore.Deposited, Probe.DrainStore";
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");

  private sealed class ListLogger : ILogger<DapperWorkCoordinator> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  [Test]
  public async Task FetchInboxBatchStored_StoresAHeldEventTheClaimLeftUnstored_AndReturnsItAsync() {
    await using var conn = await _openAsync();
    var (stream, id) = await _heldUnstoredEventAsync(conn);
    IWorkCoordinator coordinator = _build(null);

    var rows = await coordinator.FetchInboxBatchStoredAsync([stream], _a, 100, null, 10000);

    await Assert.That(rows.Select(r => r.MessageId)).IsEquivalentTo([id]);
    await Assert.That(await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_store WHERE event_id = @id", new { id }))
      .IsEqualTo(1L);
  }

  [Test]
  public async Task FetchInboxBatchStored_AStreamWhosePassStepsAside_IsLoggedByNameAsync() {
    await using var conn = await _openAsync();
    var (stream, _) = await _heldUnstoredEventAsync(conn);
    await using var claim = await _openAsync();
    await using var holding = await claim.BeginTransactionAsync();
    _ = await claim.ExecuteScalarAsync("SELECT pg_advisory_xact_lock(hashtext('wh_event_store:' || @s::text))", new { s = stream }, holding);
    var logger = new ListLogger();
    IWorkCoordinator coordinator = _build(logger);

    var rows = await coordinator.FetchInboxBatchStoredAsync([stream], _a, 100, null, 10000);

    await Assert.That(rows).IsEmpty();
    await Assert.That(logger.Entries.Any(e => e.Message.Contains(stream.ToString(), StringComparison.Ordinal)
      && e.Message.Contains("stepped aside", StringComparison.Ordinal))).IsTrue();
  }

  private DapperWorkCoordinator _build(ILogger<DapperWorkCoordinator>? logger) =>
    new(ConnectionString, new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default }, logger);

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>
  /// One received event stored through the store function, leased to A with its stream's ledger row as a claim leaves
  /// them, and not yet in the event store.
  /// </summary>
  private async Task<(Guid Stream, Guid Id)> _heldUnstoredEventAsync(NpgsqlConnection conn) {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await conn.ExecuteAsync("SELECT record_heartbeat(@a, 'test', 'test-host', 1, '{}'::jsonb, NULL, NULL, NULL, 'pooled')", new { a = _a });
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(id),
      Payload = JsonSerializer.SerializeToElement(new { probe = true }),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    await new DapperWorkCoordinator(ConnectionString, JsonContextRegistry.CreateCombinedOptions()).StoreInboxMessagesAsync([
      new InboxMessage {
        MessageId = id,
        HandlerName = "ProbeHandler",
        Envelope = envelope,
        EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
        MessageType = EVENT_TYPE,
        StreamId = stream,
        IsEvent = true,
        Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
      }], partitionCount: 10000);
    await conn.ExecuteAsync("""
      UPDATE wh_inbox_state SET instance_id = @a, lease_expiry = NOW() + INTERVAL '5 minutes', attempts = 1 WHERE message_id = @id;
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, lease_expiry, last_activity_at)
      SELECT s.stream_id, s.partition_number, @a, NOW() + INTERVAL '5 minutes', NOW() FROM wh_inbox_state s WHERE s.message_id = @id
      ON CONFLICT (stream_id) DO UPDATE SET assigned_instance_id = EXCLUDED.assigned_instance_id, lease_expiry = EXCLUDED.lease_expiry;
      """, new { a = _a, id });
    return (stream, id);
  }
}
