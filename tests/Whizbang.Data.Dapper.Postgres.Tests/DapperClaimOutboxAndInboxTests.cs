// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Priority;
using Whizbang.Core.Serialization;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3399: the Dapper coordinator's claim returns outbox and inbox work as the EF Core coordinator's does. A claim
/// returns identity only (the streams it leased or re-offers, never a body), the outbox bound and run reach the store,
/// a full outbox acquisition and the inbox rows acquired are read from the claim's notices, the inbox rows are folded
/// per stream for the batch hooks, and the outstanding counts ride the claim's round trip when asked for. The drain
/// workers then fetch each stream's rows through the fetch calls.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ClaimWorkCall.cs</code-under-test>
public class DapperClaimOutboxAndInboxTests : PostgresTestBase {
  private DapperWorkCoordinator _coordinator() => new(ConnectionString, JsonContextRegistry.CreateCombinedOptions());

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>Seeds one stream's outbox rows in arrival order with ascending message ids.</summary>
  private static async Task<List<Guid>> _seedOutboxStreamAsync(NpgsqlConnection conn, Guid stream, int rows) {
    var ids = Enumerable.Range(0, rows).Select(_ => Guid.CreateVersion7()).Order().ToArray();
    await conn.ExecuteAsync("""
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number)
      SELECT m.id, 'test-topic', 'TestEvent', '{}', '{}', 0, 0,
             TIMESTAMPTZ '2026-01-01 00:00:00+00' + (m.ord * INTERVAL '1 millisecond'), @stream, 0
      FROM unnest(@ids) WITH ORDINALITY AS m(id, ord)
      """, new { ids, stream });
    return [.. ids];
  }

  /// <summary>Seeds unclaimed inbox commands on one stream, each with its priority.</summary>
  private static async Task _seedInboxStreamAsync(NpgsqlConnection conn, Guid stream, params int[] priorities) =>
    _ = await conn.ExecuteAsync("""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT md5(@stream::text || p.ord)::uuid, 'Handler', 'Fresh.Command', '{}', '{}',
               TIMESTAMPTZ '2026-01-01 00:00:00+00' + (p.ord * INTERVAL '1 millisecond'), @stream, FALSE, p.priority
        FROM unnest(@priorities) WITH ORDINALITY AS p(priority, ord)
        RETURNING message_id, stream_id, received_at, priority)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT m.message_id, m.stream_id, m.received_at, m.priority, FALSE, 0, 0, compute_partition(m.stream_id, 10000) FROM m
      """, new { stream, priorities });

  private static async Task _registerAsync(NpgsqlConnection conn, Guid instance) =>
    _ = await conn.ExecuteAsync("""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@instance, 'test-svc', 'test-host', 1, NOW(), NOW(), '{}'::jsonb)
      """, new { instance });

  private static ClaimWorkRequest _request(Guid instance, int maxStreams = 100, int? outboxRows = null, int? run = null) => new(
    InstanceId: instance,
    ServiceName: "test-svc",
    HostName: "test-host",
    ProcessId: 1,
    MaxStreams: maxStreams,
    MaxOutboxAcquireRows: outboxRows,
    OutboxRunLength: run);

  private static Task<int> _heldOutboxAsync(NpgsqlConnection conn, Guid instance) =>
    conn.ExecuteScalarAsync<int>(
      "SELECT count(*)::int FROM wh_outbox WHERE instance_id = @instance AND processed_at IS NULL", new { instance });

  [Test]
  public async Task AClaim_ReturnsTheOutboxStreamItLeased_AndTheFetchReturnsItsRowsAsync() {
    await using var conn = await _openAsync();
    var coordinator = _coordinator();
    var instance = Guid.CreateVersion7();
    var stream = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    var ids = await _seedOutboxStreamAsync(conn, stream, 1);

    var batch = await coordinator.ClaimWorkAsync(_request(instance));

    await Assert.That(batch.OutboxStreamIds).IsEquivalentTo([stream])
      .Because("the claim names the outbox stream it leased instead of refusing it");
    await Assert.That(batch.OutboxWork).IsEmpty().Because("a claim returns identity only; the drain fetches the rows");
    await Assert.That(batch.InboxStreamIds).IsEmpty();
    await Assert.That(batch.InboxRowsAcquired).IsNull().Because("no inbox row was leased, so the claim says nothing about one");
    await Assert.That(batch.Outstanding).IsNull().Because("the outstanding counts were not asked for");
    var fetched = await coordinator.FetchOutboxBatchAsync([stream], instance);
    await Assert.That(fetched.Select(r => r.MessageId)).IsEquivalentTo(ids)
      .Because("the row the claim leased is the row the drain's fetch returns");
  }

  [Test]
  public async Task AClaim_PassesTheOutboxBoundAndRun_AndReportsAFullAcquisitionAsync() {
    await using var conn = await _openAsync();
    var coordinator = _coordinator();
    var instance = Guid.CreateVersion7();
    var stream = Guid.CreateVersion7();
    _ = await _seedOutboxStreamAsync(conn, stream, 30);

    // One stream in the window, a run of 20, a bound of 20: the run fills the bound.
    var batch = await coordinator.ClaimWorkAsync(_request(instance, maxStreams: 1, outboxRows: 20, run: 20));

    await Assert.That(await _heldOutboxAsync(conn, instance)).IsEqualTo(20)
      .Because("the coordinator carries the outbox bound and run to the claim; without them one stream moves a row per claim");
    await Assert.That(batch.OutboxStreamIds).IsEquivalentTo([stream]);
    await Assert.That(batch.OutboxAcquisitionFull).IsTrue()
      .Because("the claim's in-band notice that acquisition filled its bound reaches the batch");
  }

  [Test]
  public async Task AnOutboxAcquisitionBelowItsBound_IsNotReportedFullAsync() {
    await using var conn = await _openAsync();
    var coordinator = _coordinator();
    var instance = Guid.CreateVersion7();
    _ = await _seedOutboxStreamAsync(conn, Guid.CreateVersion7(), 5);

    var batch = await coordinator.ClaimWorkAsync(_request(instance, maxStreams: 1, outboxRows: 20, run: 20));

    await Assert.That(await _heldOutboxAsync(conn, instance)).IsEqualTo(5);
    await Assert.That(batch.OutboxAcquisitionFull).IsFalse();
  }

  [Test]
  public async Task AClaimWithoutAnOutboxBound_KeepsTheStoresOwnAsync() {
    await using var conn = await _openAsync();
    var coordinator = _coordinator();
    var instance = Guid.CreateVersion7();
    _ = await _seedOutboxStreamAsync(conn, Guid.CreateVersion7(), 5);

    _ = await coordinator.ClaimWorkAsync(_request(instance, maxStreams: 1));

    await Assert.That(await _heldOutboxAsync(conn, instance)).IsEqualTo(1)
      .Because("a null bound and run pass NULL, and the store's own bound (the stream window, one row here) applies");
  }

  [Test]
  public async Task AHeldOutboxRowWithNoStream_IsItsOwnStreamAsync() {
    // A message with no stream id and no partition is its own stream, keyed by its id; the claim reads both as missing.
    await using var conn = await _openAsync();
    var coordinator = _coordinator();
    var instance = Guid.CreateVersion7();
    var messageId = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await conn.ExecuteAsync("""
      INSERT INTO wh_outbox
        (message_id, destination, message_type, envelope_type, event_data, metadata, status, attempts,
         created_at, stream_id, partition_number, instance_id, lease_expiry)
      VALUES (@messageId, 'topic', 'TestEvent', 'TestEnvelope', '{}', '{}', 1, 0,
              NOW(), NULL, NULL, @instance, NOW() + INTERVAL '5 minutes')
      """, new { messageId, instance });

    var batch = await coordinator.ClaimWorkAsync(_request(instance));

    await Assert.That(batch.OutboxStreamIds).Contains(messageId);
  }

  [Test]
  public async Task AClaim_ReturnsTheInboxStreamItLeased_FoldedForTheBatchHooks_AndSaysHowManyRowsAsync() {
    await using var conn = await _openAsync();
    var coordinator = _coordinator();
    var instance = Guid.CreateVersion7();
    var stream = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _seedInboxStreamAsync(conn, stream, WorkPriority.BACKGROUND, WorkPriority.INTERACTIVE);

    var batch = await coordinator.ClaimWorkAsync(_request(instance) with { MaxAcquireRows = 100 });

    await Assert.That(batch.InboxStreamIds).IsEquivalentTo([stream])
      .Because("the claim names the inbox stream it leased instead of refusing it");
    await Assert.That(batch.InboxWork).IsEmpty().Because("a claim returns identity only; the drain fetches the rows");
    await Assert.That(batch.InboxRowsAcquired).IsEqualTo(2)
      .Because("the claim's notice of how many inbox rows it leased reaches the batch");
    var fold = batch.InboxStreams.Single();
    await Assert.That(fold.StreamId).IsEqualTo(stream);
    await Assert.That(fold.FoldedPriority).IsEqualTo(WorkPriority.INTERACTIVE)
      .Because("a stream folds to its most urgent row");
    await Assert.That(fold.PendingRows).IsEqualTo(2);
    await Assert.That(fold.OldestReceivedAt).IsEqualTo(new DateTimeOffset(2026, 1, 1, 0, 0, 0, 1, TimeSpan.Zero))
      .Because("a stream folds to its oldest arrival");
    var fetched = await coordinator.FetchInboxBatchAsync([stream], instance);
    await Assert.That(fetched.Count).IsEqualTo(2).Because("the rows the claim leased are the rows the drain's fetch returns");
  }

  [Test]
  public async Task AClaimAskedForTheOutstandingCounts_ReturnsThemInTheSameRoundTripAsync() {
    await using var conn = await _openAsync();
    var coordinator = _coordinator();
    var instance = Guid.CreateVersion7();
    var inboxStream = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    _ = await _seedOutboxStreamAsync(conn, Guid.CreateVersion7(), 3);
    await _seedInboxStreamAsync(conn, inboxStream, WorkPriority.STANDARD, WorkPriority.STANDARD);

    var batch = await coordinator.ClaimWorkAsync(
      _request(instance, maxStreams: 100, outboxRows: 100, run: 100) with { IncludeOutstanding = true, MaxAcquireRows = 100 });

    await Assert.That(batch.Outstanding).IsNotNull()
      .Because("the counts ride the claim's round trip as its second result set");
    await Assert.That((batch.Outstanding!.OutboxRows, batch.Outstanding.InboxRows, batch.Outstanding.PerspectiveRows))
      .IsEqualTo((3L, 2L, 0L)).Because("each count is read from its own column: what this instance holds after the claim");
    await Assert.That(batch.Outstanding).IsEqualTo(await coordinator.CountOutstandingWorkAsync(instance))
      .Because("the counts are the ones the separate call returns");
  }
}
