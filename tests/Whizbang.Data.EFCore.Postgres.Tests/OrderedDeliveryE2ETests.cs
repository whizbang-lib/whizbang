// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Ordered delivery of order-critical events end to end (#1627), over two real stores and a transport that reorders
/// separate deliveries. The PRODUCER stores its events through the outbox with their sequence integrity, the commit-order
/// stamper stamps them and records each event's published predecessor, and the drain's fetch returns them; each wire
/// envelope is written and read in the transport's JSON. The CONSUMER decides on receive whether an event waits (the
/// predecessor's type is one it consumes), stores it in its inbox, and copies it into its event store at a clock each
/// test sets. Nothing waits on a real clock: every instant is a parameter.
/// </summary>
/// <remarks>
/// The wire envelope is rebuilt from the fetched row as the drain rebuilds it (the drain's own rebuild is covered by
/// OutboxDrainWorkerGapTests), and the inbox row is built with the same policy the consumer workers use
/// (ReceivedInboxMessageBuilderGapWaitTests covers the builder).
/// </remarks>
/// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
[Category("Shard4")]
public class OrderedDeliveryE2ETests : EFCoreTestBase {
  private const string TOPIC = "orders";
  private const string CREATED = "Orders.OrderCreated, Orders";
  private const string NOTED = "Orders.OrderNoted, Orders";
  private const string SHIPPED = "Orders.OrderShipped, Orders";
  private const string CLOSED = "Orders.OrderClosed, Orders";
  private const string PERSPECTIVE = "order_summary";
  private static readonly DateTimeOffset _t0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
  private static readonly JsonSerializerOptions _json = JsonContextRegistry.CreateCombinedOptions();

  private sealed record Emit(string Type, SequenceIntegrity Mode);

  private sealed record Wire(Guid Id, string Type, Guid Stream, string Json);

  private sealed class Consumes(params string[] types) : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) => types.Contains(messageType, StringComparer.Ordinal);
  }

  [Test]
  public async Task InOrder_ThenReordered_TheConsumerStoresEachStreamInTheProducersOrderAsync() {
    await using var producer = await Producer.CreateAsync();
    var inOrder = (Guid)TrackedGuid.New();
    var reordered = (Guid)TrackedGuid.New();
    var first = await producer.PublishAsync(inOrder, new Emit(CREATED, SequenceIntegrity.None), new Emit(SHIPPED, SequenceIntegrity.UntilStamped));
    var second = await producer.PublishAsync(reordered, new Emit(CREATED, SequenceIntegrity.None), new Emit(SHIPPED, SequenceIntegrity.UntilStamped));
    var consumer = await _consumerAsync(new Consumes(CREATED, SHIPPED));

    await consumer.DeliverAsync(_t0, first[0]);
    await consumer.DeliverAsync(_t0.AddSeconds(1), first[1]);
    await Assert.That(await _versionsAsync(first)).IsEquivalentTo(new long?[] { 1, 2 })
      .Because("delivered in order, nothing waits");

    await consumer.DeliverAsync(_t0.AddSeconds(2), second[1]);
    await Assert.That(await _versionAsync(second[1].Id)).IsNull()
      .Because("the transport delivered the order-critical event before its predecessor, which this service consumes");

    await consumer.DeliverAsync(_t0.AddSeconds(3), second[0]);
    await Assert.That(await _versionsAsync(second)).IsEquivalentTo(new long?[] { 1, 2 })
      .Because("once the predecessor arrives, both are stored in the producer's order");
  }

  [Test]
  public async Task APredecessorOfATypeTheConsumerDoesNotConsume_HoldsNothingAsync() {
    await using var producer = await Producer.CreateAsync();
    var stream = (Guid)TrackedGuid.New();
    var wire = await producer.PublishAsync(stream, new Emit(CREATED, SequenceIntegrity.None), new Emit(SHIPPED, SequenceIntegrity.UntilStamped));
    var consumer = await _consumerAsync(new Consumes(SHIPPED));

    await consumer.DeliverAsync(_t0, wire[1]);

    await Assert.That(await _versionAsync(wire[1].Id)).IsEqualTo(1L)
      .Because("a predecessor this service does not consume never arrives here, so the event does not wait for it");
  }

  [Test]
  public async Task APredecessorThatNeverArrives_ProceedsAtTheBound_AndTheRewindCorrectsTheReadModelAsync() {
    await using var producer = await Producer.CreateAsync();
    var stream = (Guid)TrackedGuid.New();
    var wire = await producer.PublishAsync(stream, new Emit(CREATED, SequenceIntegrity.None), new Emit(SHIPPED, SequenceIntegrity.UntilStamped));
    var consumer = await _consumerAsync(new Consumes(CREATED, SHIPPED), TimeSpan.FromSeconds(10));
    await _registerPerspectiveAsync(SHIPPED, CREATED);

    await consumer.DeliverAsync(_t0, wire[1]);
    await consumer.ClaimAsync(_t0.AddMilliseconds(9_999));
    await Assert.That(await _versionAsync(wire[1].Id)).IsNull().Because("the gap wait has not run out");

    await consumer.ClaimAsync(_t0.AddSeconds(10));
    await Assert.That(await _versionAsync(wire[1].Id)).IsEqualTo(1L)
      .Because("at the bound the event proceeds: a lost or filtered predecessor never stalls the stream");
    await _seedCursorAsync(stream, wire[1].Id);

    await consumer.DeliverAsync(_t0.AddMinutes(5), wire[0]);

    await Assert.That(await _versionAsync(wire[0].Id)).IsEqualTo(2L);
    var (status, trigger) = await _cursorAsync(stream);
    await Assert.That(status & 32).IsEqualTo(32)
      .Because("the late predecessor comes first in the producer's order, so the read model is rewound to fold it first");
    await Assert.That(trigger).IsEqualTo(wire[0].Id);
  }

  [Test]
  public async Task MixedModesOnOneStream_OnlyTheOrderCriticalEventWaits_ForThePublishedEventBeforeItAsync() {
    await using var producer = await Producer.CreateAsync();
    var stream = (Guid)TrackedGuid.New();
    var wire = await producer.PublishAsync(stream,
      new Emit(CREATED, SequenceIntegrity.None), new Emit(NOTED, SequenceIntegrity.Bounded),
      new Emit(SHIPPED, SequenceIntegrity.UntilStamped), new Emit(CLOSED, SequenceIntegrity.None));
    var consumer = await _consumerAsync(new Consumes(CREATED, NOTED, SHIPPED, CLOSED));

    await Assert.That(JsonNode.Parse(wire[1].Json)!.AsObject().ContainsKey("pseq")).IsFalse()
      .Because("the normal flow puts nothing new on the wire");
    await Assert.That(JsonNode.Parse(wire[2].Json)!["ptyp"]!.GetValue<string>()).IsEqualTo(NOTED)
      .Because("the order-critical event names the published event just before it, whatever that event's own mode");

    await consumer.DeliverAsync(_t0, wire[0]);
    await consumer.DeliverAsync(_t0.AddSeconds(1), wire[2]);
    await Assert.That(await _versionAsync(wire[2].Id)).IsNull().Because("its predecessor, the bounded event, has not arrived");

    await consumer.DeliverAsync(_t0.AddSeconds(2), wire[1]);
    await consumer.DeliverAsync(_t0.AddSeconds(3), wire[3]);

    await Assert.That(await _versionsAsync(wire)).IsEquivalentTo(new long?[] { 1, 2, 3, 4 })
      .Because("the order-critical event is stored after its predecessor, and the events behind it after it");
  }

  [Test]
  public async Task ARollingDeploy_WhereTheProducerSendsNoPredecessor_IsTheNormalFlowAsync() {
    await using var producer = await Producer.CreateAsync();
    var stream = (Guid)TrackedGuid.New();
    var wire = await producer.PublishAsync(stream, new Emit(CREATED, SequenceIntegrity.None), new Emit(SHIPPED, SequenceIntegrity.UntilStamped));
    var older = JsonNode.Parse(wire[1].Json)!.AsObject();
    older.Remove("pseq");
    older.Remove("ptyp");
    var consumer = await _consumerAsync(new Consumes(CREATED, SHIPPED));

    await consumer.DeliverAsync(_t0, wire[1] with { Json = older.ToJsonString() });

    await Assert.That(await _versionAsync(wire[1].Id)).IsEqualTo(1L)
      .Because("a producer that predates the field sends none, and the receiver treats a missing field as the normal flow");
  }

  // ============================================================================
  // the producer
  // ============================================================================

  /// <summary>The producer's own store, beside the test's (the consumer's).</summary>
  private sealed class Producer : IAsyncDisposable {
    private string _name = "";
    private NpgsqlDataSource _dataSource = null!;
    private DbContextOptions<WorkCoordinationDbContext> _options = null!;
    private string _connectionString = "";

    public Guid ServiceId { get; private set; }

    public static async Task<Producer> CreateAsync() {
      var database = await EFCoreSchemaTemplate.CreateDatabaseAsync("producer");
      var producer = new Producer {
        _name = database.Name,
        _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
          Database = database.Name,
          Timezone = "UTC",
          IncludeErrorDetail = true,
        }.ConnectionString,
      };
      (producer._dataSource, producer._options) = CreateContextOptions(producer._connectionString);
      await using var ctx = new WorkCoordinationDbContext(producer._options);
      producer.ServiceId = await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, _json).GetLocalServiceIdAsync();
      return producer;
    }

    /// <summary>Stores the events on one stream, in order, with their modes; stamps them; and returns each as the drain
    /// fetches and puts it on the wire.</summary>
    public async Task<Wire[]> PublishAsync(Guid stream, params Emit[] events) {
      var messages = events.Select(e => CreateTestOutboxMessage((Guid)TrackedGuid.New(), TOPIC, stream, isEvent: true) with {
        MessageType = e.Type,
        SequenceHoldMilliseconds = new SequenceHold(e.Mode, TimeSpan.FromMinutes(1)).HoldMilliseconds,
      }).ToArray();
      await using var conn = new NpgsqlConnection(_connectionString);
      await conn.OpenAsync();
      await using (var store = conn.CreateCommand()) {
        store.CommandText = "SELECT count(*) FROM store_outbox_messages(@messages::jsonb, NULL::uuid, NULL::timestamptz, NOW(), 10000)";
        store.Parameters.AddWithValue(nameof(messages), JsonSerializer.Serialize(messages, _json.GetTypeInfo(typeof(OutboxMessage[]))));
        _ = await store.ExecuteScalarAsync();
      }
      await using (var stamp = conn.CreateCommand()) {
        stamp.CommandText = "SELECT stamp_pending_commit_sequences(1000)";
        _ = await stamp.ExecuteScalarAsync();
      }
      var instance = (Guid)TrackedGuid.New();
      await using (var lease = conn.CreateCommand()) {
        lease.CommandText = "UPDATE wh_outbox SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE stream_id = @stream";
        lease.Parameters.AddWithValue("inst", instance);
        lease.Parameters.AddWithValue(nameof(stream), stream);
        _ = await lease.ExecuteNonQueryAsync();
      }
      await using var ctx = new WorkCoordinationDbContext(_options);
      var rows = await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, _json).FetchOutboxBatchAsync([stream], instance, 100, null);
      if (rows.Count != events.Length) {
        throw new InvalidOperationException($"the drain fetched {rows.Count} of {events.Length} events; the probe proves nothing");
      }
      return [.. messages.Select(m => _wire(rows.Single(r => r.MessageId == m.MessageId), stream))];
    }

    /// <summary>The wire envelope, as the drain rebuilds it from the fetched row, in the transport's JSON.</summary>
    private Wire _wire(OutboxBatchRow row, Guid stream) {
      var typeInfo = _json.GetTypeInfo(typeof(MessageEnvelope<JsonElement>));
      var stored = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(row.EventData, typeInfo)!;
      var wire = new MessageEnvelope<JsonElement> {
        MessageId = stored.MessageId,
        Payload = stored.Payload,
        Hops = stored.Hops,
        DispatchContext = stored.DispatchContext,
        SourceServiceId = row.OriginServiceId ?? ServiceId,
        SourceCommitSequence = row.OriginCommitSequence ?? row.CommitSequence ?? 0L,
        PredecessorCommitSequence = row.PredecessorCommitSequence,
        PredecessorType = row.PredecessorEventType,
      };
      return new Wire(row.MessageId, row.MessageType, stream, JsonSerializer.Serialize(wire, typeInfo));
    }

    public async ValueTask DisposeAsync() {
      await _dataSource.DisposeAsync();
      NpgsqlConnection.ClearPool(new NpgsqlConnection(_connectionString));
      await PerTestDatabaseFactory.DropAsync(_name);
    }
  }

  // ============================================================================
  // the consumer
  // ============================================================================

  private sealed class Consumer(OrderedDeliveryE2ETests test, SequenceGapWaitPolicy policy) {
    private readonly Guid _instance = (Guid)TrackedGuid.New();

    /// <summary>One delivery: read from the wire, decided, stored in the inbox at <paramref name="now"/>, then claimed.</summary>
    public async Task DeliverAsync(DateTimeOffset now, Wire wire) {
      var envelope = ReceivedEnvelopeReader.TryRead(wire.Json, _json)
        ?? throw new InvalidOperationException("the wire is not an envelope; the probe proves nothing");
      var wait = policy.WaitMilliseconds(wire.Type, envelope.PredecessorCommitSequence, envelope.PredecessorType);
      var row = new InboxMessage {
        MessageId = wire.Id,
        HandlerName = "OrderHandler",
        Envelope = envelope,
        EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
        MessageType = wire.Type,
        StreamId = wire.Stream,
        IsEvent = true,
        Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
        SourceServiceId = envelope.SourceServiceId,
        SourceCommitSequence = envelope.SourceCommitSequence,
        PredecessorCommitSequence = wait is null ? null : envelope.PredecessorCommitSequence,
        PredecessorWaitMilliseconds = wait,
      };
      var conn = await test._openAsync();
      await using (var store = conn.CreateCommand()) {
        store.CommandText = "SELECT * FROM store_inbox_messages(@p::jsonb, NULL::uuid, NULL::timestamptz, @now, 4)";
        store.Parameters.AddWithValue("p", JsonSerializer.Serialize(new[] { row }, _json.GetTypeInfo(typeof(InboxMessage[]))));
        store.Parameters.Add(new NpgsqlParameter(nameof(now), NpgsqlDbType.TimestampTz) { Value = now });
        await using var reader = await store.ExecuteReaderAsync();
        while (await reader.ReadAsync()) { /* drain */ }
      }
      await ClaimAsync(now);
    }

    /// <summary>The claim's copy into the event store, at <paramref name="now"/>, over every unprocessed row this
    /// instance holds.</summary>
    public async Task ClaimAsync(DateTimeOffset now) {
      var conn = await test._openAsync();
      await using (var lease = conn.CreateCommand()) {
        lease.CommandText = "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = @now + INTERVAL '1 hour' WHERE processed_at IS NULL";
        lease.Parameters.AddWithValue("inst", _instance);
        lease.Parameters.Add(new NpgsqlParameter(nameof(now), NpgsqlDbType.TimestampTz) { Value = now });
        _ = await lease.ExecuteNonQueryAsync();
      }
      await using var emit = conn.CreateCommand();
      emit.CommandText = "SELECT _emit_event_store_chain_for_inbox(@inst, @now + INTERVAL '1 hour', @now, 4)";
      emit.Parameters.AddWithValue("inst", _instance);
      emit.Parameters.Add(new NpgsqlParameter(nameof(now), NpgsqlDbType.TimestampTz) { Value = now });
      _ = await emit.ExecuteScalarAsync();
    }
  }

  private sealed class EmptyCatalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [];
  }

  private async Task<Consumer> _consumerAsync(IConsumerRegistry consumes, TimeSpan? gapWait = null) {
    _ = await _openAsync();
    var options = new WhizbangCoreOptions();
    if (gapWait is { } wait) {
      options.SequenceGapWait = wait;
    }
    return new Consumer(this, new SequenceGapWaitPolicy(options, new EmptyCatalog(), consumes));
  }

  private WorkCoordinationDbContext? _context;

  private async Task<NpgsqlConnection> _openAsync() {
    _context ??= CreateDbContext();
    var conn = (NpgsqlConnection)_context.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync();
    }
    return conn;
  }

  [After(Test)]
  public async Task DisposeContextAsync() {
    if (_context is not null) {
      await _context.DisposeAsync();
      _context = null;
    }
  }

  private async Task<long?> _versionAsync(Guid eventId) {
    await using var cmd = (await _openAsync()).CreateCommand();
    cmd.CommandText = "SELECT version FROM wh_event_store WHERE event_id = @id";
    cmd.Parameters.AddWithValue("id", eventId);
    return await cmd.ExecuteScalarAsync() is { } version and not DBNull ? Convert.ToInt64(version, CultureInfo.InvariantCulture) : null;
  }

  private async Task<long?[]> _versionsAsync(IEnumerable<Wire> wire) {
    var versions = new List<long?>();
    foreach (var w in wire) {
      versions.Add(await _versionAsync(w.Id));
    }
    return [.. versions];
  }

  private async Task _registerPerspectiveAsync(params string[] types) {
    foreach (var type in types) {
      await using var cmd = (await _openAsync()).CreateCommand();
      cmd.CommandText = """
        INSERT INTO wh_message_associations
          (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
        VALUES (gen_random_uuid(), @type, 'perspective', @target, 'consumer-svc', @type, NOW(), NOW())
        ON CONFLICT DO NOTHING
        """;
      cmd.Parameters.AddWithValue(nameof(type), type);
      cmd.Parameters.AddWithValue("target", PERSPECTIVE);
      await cmd.ExecuteNonQueryAsync();
    }
  }

  private async Task _seedCursorAsync(Guid stream, Guid lastEventId) {
    await using var cmd = (await _openAsync()).CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      VALUES (@stream, @name, @last, 2, NOW())
      ON CONFLICT (stream_id, perspective_name) DO UPDATE SET last_event_id = @last, status = 2
      """;
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("name", PERSPECTIVE);
    cmd.Parameters.AddWithValue("last", lastEventId);
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task<(int Status, Guid? Trigger)> _cursorAsync(Guid stream) {
    await using var cmd = (await _openAsync()).CreateCommand();
    cmd.CommandText = "SELECT status, rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @n";
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("n", PERSPECTIVE);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      return (0, null);
    }
    return (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
  }
}
