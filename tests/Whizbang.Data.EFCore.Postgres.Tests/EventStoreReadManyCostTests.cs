// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3414: the buffers a batched read touches follow the events it returns, whatever the planner believes about the store.
/// PostgreSQL estimates a stream's length from the distinct stream ids it finds in a sample, and a store whose events are
/// mostly in long streams makes it guess short streams many times too long. With that guess it answered "does this
/// stream hold a version 0" by reading the whole event store into a hash table, once per call, and joined the bodies by
/// reading the whole body table. Counted from the executed plan's buffers, never timed.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#batched-reads</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreEventStore.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class EventStoreReadManyCostTests : EFCoreTestBase {
  private const int STREAMS = 40_000;
  private const int STREAMS_READ = 100;
  private const int EVENTS_PER_STREAM = 3;

  // An event costs its row's page, its share of the stream's index descent, its body's (three index pages and the row's
  // page) and, for a stream's first event, the probe for a version 0: seven at most. Anything that reads a table or an
  // index whole costs hundreds of pages more on this store.
  private const int BUFFERS_PER_EVENT = 8;

  private static readonly Type[] _types = [typeof(ReadProbeContracts.ProbeAlphaEvent)];

  [Test]
  [Arguments("force_custom_plan")]
  [Arguments("force_generic_plan")]
  public async Task ReadPolymorphicManyAsync_OfWholeStreams_TouchesBuffersInProportionToTheEventsReturnedAsync(string planCacheMode) {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var connection = await _seedAsync(context, store);
    var streams = await _streamsAsync(connection);
    var meter = await _meterAsync(connection, planCacheMode);

    var read = await store.ReadPolymorphicManyAsync([.. streams.Select(s => (s.StreamId, (Guid?)null))], _types);

    await _assertProportionalAsync(meter.Take(), read, returnedPerStream: EVENTS_PER_STREAM, planCacheMode);
    await Assert.That(read!.Values.All(events => events[0].IsFirstInLocalStream && !events[1].IsFirstInLocalStream)).IsTrue()
      .Because("a stream numbered from 1 starts at its version 1");
  }

  [Test]
  [Arguments("force_custom_plan")]
  [Arguments("force_generic_plan")]
  public async Task ReadPolymorphicManyAsync_AfterEachStreamsFirstEvent_TouchesBuffersInProportionToTheEventsReturnedAsync(string planCacheMode) {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var connection = await _seedAsync(context, store);
    var streams = await _streamsAsync(connection);
    var meter = await _meterAsync(connection, planCacheMode);

    var read = await store.ReadPolymorphicManyAsync([.. streams.Select(s => (s.StreamId, (Guid?)s.FirstEventId))], _types);

    await _assertProportionalAsync(meter.Take(), read, returnedPerStream: EVENTS_PER_STREAM - 1, planCacheMode);
  }

  private static async Task _assertProportionalAsync(
      long buffers, IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<Whizbang.Core.IEvent>>>? read, int returnedPerStream, string planCacheMode) {
    await Assert.That(read).IsNotNull();
    await Assert.That(read!.Count).IsEqualTo(STREAMS_READ);
    await Assert.That(read.Values.All(events => events.Count == returnedPerStream)).IsTrue();
    // Zero would mean no plan was captured, which proves nothing.
    await Assert.That(buffers).IsGreaterThan(0);
    // The rows visited: an anchored read also visits each stream's anchor.
    var visited = STREAMS_READ * EVENTS_PER_STREAM;
    await Assert.That(buffers).IsLessThanOrEqualTo((long)visited * BUFFERS_PER_EVENT)
      .Because($"a batched read under {planCacheMode} visits its own {visited} events, never the store");
  }

  /// <summary>Every statement the session runs from here is metered, planned as the mode says.</summary>
  private static async Task<StatementWorkProbe.Meter> _meterAsync(NpgsqlConnection connection, string planCacheMode) {
    await _executeAsync(connection, $"SET plan_cache_mode = {planCacheMode}");
    return await StatementWorkProbe.AttachAsync(connection);
  }

  /// <summary>
  /// A store of short streams, each a copy of the three events one stream was appended with, so every row and body is one
  /// the store wrote.
  /// </summary>
  private static async Task<NpgsqlConnection> _seedAsync(
      WorkCoordinationDbContext context, EFCoreEventStore<WorkCoordinationDbContext> store) {
    await context.Database.OpenConnectionAsync();
    var connection = (NpgsqlConnection)context.Database.GetDbConnection();
    var template = Guid.CreateVersion7();
    for (var ordinal = 0; ordinal < EVENTS_PER_STREAM; ordinal++) {
      await store.AppendAsync(template, new MessageEnvelope<ReadProbeContracts.ProbeAlphaEvent> {
        MessageId = MessageId.New(),
        Payload = new ReadProbeContracts.ProbeAlphaEvent { StreamId = template, Ordinal = ordinal },
        Hops = [new MessageHop { Type = HopType.Current, Timestamp = DateTimeOffset.UnixEpoch, ServiceInstance = ServiceInstanceInfo.Unknown }],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      });
    }
    // Autovacuum is off so the statistics are the ones set here, and the visibility map stays as a store under writes
    // has it. stream_id's distinct count is what ANALYZE records, 16 times too low, when most of a store's events are in
    // long streams (a store of 200,000 streams with 1 in 50 of them 200 events long recorded 27,687 of them).
    await _executeAsync(connection, $"""
      ALTER TABLE wh_event_store SET (autovacuum_enabled = false);
      ALTER TABLE wh_event_body SET (autovacuum_enabled = false);
      SET session_replication_role = replica;
      CREATE TEMP TABLE copied AS
        SELECT gen_random_uuid() AS event_id, s.stream_id, e.event_id AS source_id
        FROM (SELECT gen_random_uuid() AS stream_id FROM generate_series(1, {STREAMS})) s
        CROSS JOIN wh_event_store e
        WHERE e.stream_id = '{template}';
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags, created_at)
      SELECT c.event_id, c.stream_id, c.stream_id, e.aggregate_type, e.event_type, e.scope, e.version,
             nextval('wh_commit_seq'), e.flags, e.created_at
      FROM copied c JOIN wh_event_store e ON e.event_id = c.source_id
      ORDER BY e.version, c.stream_id;
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      SELECT c.event_id, b.event_data, b.metadata
      FROM copied c JOIN wh_event_body b ON b.event_id = c.source_id
      ORDER BY c.event_id;
      SET session_replication_role = origin;
      ALTER TABLE wh_event_store ALTER COLUMN stream_id SET (n_distinct = {STREAMS / 16});
      ANALYZE wh_event_store;
      ANALYZE wh_event_body;
      """);
    return connection;
  }

  /// <summary>The streams to read, spread over the store, each with its first event.</summary>
  private static async Task<List<(Guid StreamId, Guid FirstEventId)>> _streamsAsync(NpgsqlConnection connection) {
    await using var command = new NpgsqlCommand(
      $"SELECT stream_id, event_id FROM wh_event_store WHERE version = 1 ORDER BY stream_id LIMIT {STREAMS_READ}", connection);
    await using var reader = await command.ExecuteReaderAsync();
    var streams = new List<(Guid, Guid)>();
    while (await reader.ReadAsync()) {
      streams.Add((reader.GetGuid(0), reader.GetGuid(1)));
    }
    return streams;
  }

  private static async Task _executeAsync(NpgsqlConnection connection, string sql) {
    await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
    await command.ExecuteNonQueryAsync();
  }
}
