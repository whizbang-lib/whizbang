// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Deep-path companion to <see cref="DapperWorkCoordinatorBroadTests"/> and
/// <see cref="DapperWorkCoordinatorWithDataTests"/>. Covers the paths those suites
/// leave unwalked:
/// <list type="bullet">
///   <item><description><c>ClaimWorkAsync</c> row-classification arms — the
///     <c>perspective_stream</c> accumulation branch and the outbox/inbox
///     <see cref="NotImplementedException"/> guard (Phase C placeholder).</description></item>
///   <item><description><c>GetStreamEventsAsync</c> ownership-gate variants from migration 059 —
///     live-owner, dead-owner, unexpired foreign lease, and expired-lease reclaim.</description></item>
///   <item><description><c>CompletePerspectiveEventsAsync</c> with non-empty work ids in both
///     production (delete) and debug (retain + stamp) modes.</description></item>
///   <item><description><c>CompletePerspectiveAsync</c> with event work ids only (empty-cursors
///     "[]" serialization branch).</description></item>
/// </list>
/// </summary>
public class DapperWorkCoordinatorDeepPathTests : PostgresTestBase {

  private readonly JsonSerializerOptions _jsonOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

  private DapperWorkCoordinator _build() {
    return new DapperWorkCoordinator(
      ConnectionString,
      _jsonOptions,
      NullLogger<DapperWorkCoordinator>.Instance);
  }

  private static OutboxMessage _makeOutbox(Guid msgId, Guid streamId) {
    var envelope = new MessageEnvelope<JsonElement>(
      MessageId.From(msgId),
      JsonElement.Parse("{\"k\":1}"),
      []);
    return new OutboxMessage {
      MessageId = msgId,
      Destination = "deep-topic",
      Envelope = envelope,
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.X, Test]], Whizbang.Core",
      MessageType = "Test.X, Test",
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(msgId), Hops = [] },
      StreamId = streamId,
      IsEvent = false,
    };
  }

  private static InboxMessage _makeInbox(Guid msgId, Guid streamId, bool isEvent) {
    var envelope = new MessageEnvelope<JsonElement>(
      MessageId.From(msgId),
      JsonElement.Parse("{\"p\":1}"),
      []);
    return new InboxMessage {
      MessageId = msgId,
      HandlerName = "DeepHandler",
      Envelope = envelope,
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.X, Test]], Whizbang.Core",
      MessageType = "Test.X, Test",
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(msgId), Hops = [] },
      StreamId = streamId,
      IsEvent = isEvent,
    };
  }

  private static async Task _seedEventStoreRowAsync(
      NpgsqlConnection conn, Guid eventId, Guid streamId, int version, long? commitSequence) {
    await conn.ExecuteAsync("""

      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, version, event_type,
         scope, created_at, commit_sequence)
      VALUES (@id, @stream, @stream, 'TestAgg', @version, 'Test.OrderCreated, Test',
              '{"t": "tenant-7"}'::jsonb, NOW(), @cs);
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      VALUES (@id, '{"amount": 42}'::jsonb, '{"Hops": []}'::jsonb)
""",
      new { id = eventId, stream = streamId, version, cs = commitSequence });
  }

  private static async Task _seedPerspectiveEventAsync(
      NpgsqlConnection conn, Guid workId, Guid streamId, string perspectiveName, Guid eventId,
      Guid? instanceId, DateTimeOffset? leaseExpiry, int attempts) {
    await conn.ExecuteAsync(@"
      INSERT INTO wh_perspective_events
        (event_work_id, stream_id, perspective_name, event_id, instance_id, lease_expiry,
         partition_number, status, attempts, created_at, claimed_at, processed_at)
      VALUES (@work, @stream, @persp, @event, @inst, @lease, 0, 0, @attempts, NOW(), NULL, NULL)",
      new { work = workId, stream = streamId, persp = perspectiveName, @event = eventId, inst = instanceId, lease = leaseExpiry, attempts });
  }

  private static async Task _registerLiveInstanceAsync(NpgsqlConnection conn, Guid instanceId) {
    await conn.ExecuteAsync(@"
      INSERT INTO wh_service_instances
        (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@id, 'other-svc', 'other-host', 2, NOW(), NOW(), '{}'::jsonb)",
      new { id = instanceId });
  }

  private static async Task _assignStreamOwnerAsync(NpgsqlConnection conn, Guid streamId, Guid ownerInstanceId) {
    await conn.ExecuteAsync(@"
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, lease_expiry)
      VALUES (@s, 0, @owner, NOW() + INTERVAL '5 minutes')",
      new { s = streamId, owner = ownerInstanceId });
  }

  // ----- ClaimWorkAsync row-classification arms -----

  [Test]
  public async Task ClaimWorkAsync_OwnedPerspectiveEvents_ReturnsPerspectiveStreamIdsAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    var workId = (Guid)TrackedGuid.New();

    // claim_work requires a registered live caller (calculate_instance_rank raises otherwise).
    await c.RecordHeartbeatAsync(new HeartbeatRequest(instanceId, "svc-claim", "host-claim", 1));

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedEventStoreRowAsync(conn, eventId, streamId, version: 1, commitSequence: 10L);
    // Row already leased to the caller so claim_work's perspective projection returns
    // the stream without going through the orphan-claim path.
    await _seedPerspectiveEventAsync(
      conn, workId, streamId, "ClaimPerspective", eventId,
      instanceId, DateTimeOffset.UtcNow.AddMinutes(5), attempts: 0);

    var batch = await c.ClaimWorkAsync(new ClaimWorkRequest(
      instanceId, "svc-claim", "host-claim", 1,
      MaxStreams: 50, PartitionCount: 100, LeaseSeconds: 300));

    await Assert.That(batch.PerspectiveStreamIds.Count).IsEqualTo(1);
    await Assert.That(batch.PerspectiveStreamIds[0]).IsEqualTo(streamId);
    await Assert.That(batch.OutboxStreamIds.Count).IsEqualTo(0);
    await Assert.That(batch.InboxStreamIds.Count).IsEqualTo(0);
    await Assert.That(batch.InstanceRegistrationStale).IsFalse()
      .Because("the caller registered just before the claim, so the claim has nothing to ask for");
  }

  [Test]
  public async Task ClaimWorkAsync_UnregisteredCaller_ReportsTheRegistrationStaleAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    var workId = (Guid)TrackedGuid.New();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedEventStoreRowAsync(conn, eventId, streamId, version: 1, commitSequence: 10L);
    await _seedPerspectiveEventAsync(
      conn, workId, streamId, "ClaimPerspective", eventId,
      instanceId, DateTimeOffset.UtcNow.AddMinutes(5), attempts: 0);

    var batch = await c.ClaimWorkAsync(new ClaimWorkRequest(
      instanceId, "svc-claim", "host-claim", 1,
      MaxStreams: 50, PartitionCount: 100, LeaseSeconds: 300));

    await Assert.That(batch.InstanceRegistrationStale).IsTrue()
      .Because("the claim no longer writes the caller's row (#1226); it reports the row missing so the caller can "
        + "register after the claim, outside its transaction");
    await Assert.That(await conn.ExecuteScalarAsync<long>(
        "SELECT count(*) FROM wh_service_instances WHERE instance_id = @i", new { i = instanceId })).IsEqualTo(0L);
  }

  [Test]
  public async Task ClaimWorkAsync_OwnedOutboxWork_ThrowsNotImplementedAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    await c.RecordHeartbeatAsync(new HeartbeatRequest(instanceId, "svc-claim-o", "host-claim-o", 1));
    await c.StoreOutboxMessagesAsync([_makeOutbox(msgId, streamId)], partitionCount: 100);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync(
      "UPDATE wh_outbox SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @m",
      new { i = instanceId, m = msgId });

    var threw = false;
    try {
      await c.ClaimWorkAsync(new ClaimWorkRequest(
        instanceId, "svc-claim-o", "host-claim-o", 1,
        MaxStreams: 50, PartitionCount: 100, LeaseSeconds: 300));
    } catch (NotImplementedException) { threw = true; }
    await Assert.That(threw).IsTrue()
      .Because("Dapper ClaimWorkAsync must refuse outbox rows until the Phase C envelope path lands.");
  }

  [Test]
  public async Task ClaimWorkAsync_OwnedInboxWork_ThrowsNotImplementedAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();

    await c.RecordHeartbeatAsync(new HeartbeatRequest(instanceId, "svc-claim-i", "host-claim-i", 1));
    // isEvent: false keeps claim_work's inbox emit-chain guard out of the picture —
    // the test targets only the C# 'inbox' source classification arm.
    await c.StoreInboxMessagesAsync([_makeInbox(msgId, streamId, isEvent: false)], partitionCount: 100);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync(
      "UPDATE wh_inbox_state SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @m",
      new { i = instanceId, m = msgId });

    var threw = false;
    try {
      await c.ClaimWorkAsync(new ClaimWorkRequest(
        instanceId, "svc-claim-i", "host-claim-i", 1,
        MaxStreams: 50, PartitionCount: 100, LeaseSeconds: 300));
    } catch (NotImplementedException) { threw = true; }
    await Assert.That(threw).IsTrue()
      .Because("Dapper ClaimWorkAsync must refuse inbox rows until the Phase C envelope path lands.");
  }

  // ----- GetStreamEventsAsync ownership-gate variants (migration 059) -----

  [Test]
  public async Task GetStreamEventsAsync_StreamOwnedByLiveInstance_LeavesRowUnclaimedAsync() {
    var c = _build();
    var callerId = (Guid)TrackedGuid.New();
    var ownerId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    var workId = (Guid)TrackedGuid.New();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedEventStoreRowAsync(conn, eventId, streamId, version: 1, commitSequence: 100L);
    await _seedPerspectiveEventAsync(
      conn, workId, streamId, "OwnedPerspective", eventId,
      instanceId: null, leaseExpiry: null, attempts: 0);
    // Stream assigned to a DIFFERENT instance that is alive (wh_service_instances row exists):
    // the mig-059 single-writer gate must refuse the claim.
    await _registerLiveInstanceAsync(conn, ownerId);
    await _assignStreamOwnerAsync(conn, streamId, ownerId);

    var events = await c.GetStreamEventsAsync(callerId, [streamId]);

    await Assert.That(events.Count).IsEqualTo(0)
      .Because("A stream owned by a different live instance must not be claimable (single-writer gate).");
    var claimedBy = await conn.ExecuteScalarAsync<Guid?>(
      "SELECT instance_id FROM wh_perspective_events WHERE event_work_id = @w", new { w = workId });
    await Assert.That(claimedBy).IsNull();
  }

  [Test]
  public async Task GetStreamEventsAsync_StreamOwnedByDeadInstance_ClaimsAndReturnsRowAsync() {
    var c = _build();
    var callerId = (Guid)TrackedGuid.New();
    var deadOwnerId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    var workId = (Guid)TrackedGuid.New();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedEventStoreRowAsync(conn, eventId, streamId, version: 1, commitSequence: 101L);
    await _seedPerspectiveEventAsync(
      conn, workId, streamId, "DeadOwnerPerspective", eventId,
      instanceId: null, leaseExpiry: null, attempts: 0);
    // Stream assigned to an instance with NO wh_service_instances row and no live LISTEN
    // connection — a dead owner. Failover must remain possible.
    await _assignStreamOwnerAsync(conn, streamId, deadOwnerId);

    var events = await c.GetStreamEventsAsync(callerId, [streamId]);

    await Assert.That(events.Count).IsEqualTo(1)
      .Because("Streams whose assigned owner is dead stay claimable for clean failover.");
    await Assert.That(events[0].EventWorkId).IsEqualTo(workId);
    var claimedBy = await conn.ExecuteScalarAsync<Guid?>(
      "SELECT instance_id FROM wh_perspective_events WHERE event_work_id = @w", new { w = workId });
    await Assert.That(claimedBy).IsEqualTo(callerId);
  }

  [Test]
  public async Task GetStreamEventsAsync_RowLeasedToOtherInstanceUnexpired_ReturnsEmptyAsync() {
    var c = _build();
    var callerId = (Guid)TrackedGuid.New();
    var holderId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    var workId = (Guid)TrackedGuid.New();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedEventStoreRowAsync(conn, eventId, streamId, version: 1, commitSequence: 102L);
    // Row-level lease held by another instance and NOT yet expired: neither claimable nor returned.
    await _seedPerspectiveEventAsync(
      conn, workId, streamId, "HeldPerspective", eventId,
      holderId, DateTimeOffset.UtcNow.AddMinutes(5), attempts: 1);

    var events = await c.GetStreamEventsAsync(callerId, [streamId]);

    await Assert.That(events.Count).IsEqualTo(0);
    var claimedBy = await conn.ExecuteScalarAsync<Guid?>(
      "SELECT instance_id FROM wh_perspective_events WHERE event_work_id = @w", new { w = workId });
    await Assert.That(claimedBy).IsEqualTo(holderId)
      .Because("An unexpired foreign lease must survive another instance's fetch attempt.");
  }

  [Test]
  public async Task GetStreamEventsAsync_ExpiredLeaseOnUnownedStream_ReclaimsAndBumpsAttemptsAsync() {
    var c = _build();
    var callerId = (Guid)TrackedGuid.New();
    var previousHolderId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    var workId = (Guid)TrackedGuid.New();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedEventStoreRowAsync(conn, eventId, streamId, version: 1, commitSequence: 103L);
    // Lease expired a minute ago and no wh_active_streams owner: the caller may reclaim.
    await _seedPerspectiveEventAsync(
      conn, workId, streamId, "ExpiredPerspective", eventId,
      previousHolderId, DateTimeOffset.UtcNow.AddMinutes(-1), attempts: 1);

    var events = await c.GetStreamEventsAsync(callerId, [streamId]);

    await Assert.That(events.Count).IsEqualTo(1);
    await Assert.That(events[0].EventWorkId).IsEqualTo(workId);
    await Assert.That(events[0].Attempts).IsEqualTo(2)
      .Because("Reclaiming an expired-lease row bumps attempts 1 -> 2.");
    var claimedBy = await conn.ExecuteScalarAsync<Guid?>(
      "SELECT instance_id FROM wh_perspective_events WHERE event_work_id = @w", new { w = workId });
    await Assert.That(claimedBy).IsEqualTo(callerId);
  }

  // ----- CompletePerspectiveEventsAsync with non-empty work ids -----

  [Test]
  public async Task CompletePerspectiveEventsAsync_ProductionMode_DeletesRowsAsync() {
    var c = _build();
    var streamId = (Guid)TrackedGuid.New();
    var eventA = (Guid)TrackedGuid.New();
    var eventB = (Guid)TrackedGuid.New();
    var workA = (Guid)TrackedGuid.New();
    var workB = (Guid)TrackedGuid.New();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedEventStoreRowAsync(conn, eventA, streamId, version: 1, commitSequence: 1L);
    await _seedEventStoreRowAsync(conn, eventB, streamId, version: 2, commitSequence: 2L);
    await _seedPerspectiveEventAsync(conn, workA, streamId, "DonePerspective", eventA, instanceId: null, leaseExpiry: null, attempts: 0);
    await _seedPerspectiveEventAsync(conn, workB, streamId, "DonePerspective", eventB, instanceId: null, leaseExpiry: null, attempts: 0);

    var affected = await c.CompletePerspectiveEventsAsync([workA, workB], debugMode: false);

    await Assert.That(affected).IsEqualTo(2);
    var remaining = await conn.ExecuteScalarAsync<long>(
      "SELECT COUNT(*) FROM wh_perspective_events WHERE event_work_id = ANY(@ids)",
      new { ids = new[] { workA, workB } });
    await Assert.That(remaining).IsEqualTo(0L)
      .Because("Production-mode completion deletes the work rows outright.");
  }

  [Test]
  public async Task CompletePerspectiveEventsAsync_DebugMode_RetainsRowsStampedProcessedAsync() {
    var c = _build();
    var streamId = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    var workId = (Guid)TrackedGuid.New();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedEventStoreRowAsync(conn, eventId, streamId, version: 1, commitSequence: 3L);
    await _seedPerspectiveEventAsync(
      conn, workId, streamId, "DebugPerspective", eventId,
      (Guid)TrackedGuid.New(), DateTimeOffset.UtcNow.AddMinutes(5), attempts: 1);

    var affected = await c.CompletePerspectiveEventsAsync([workId], debugMode: true);

    await Assert.That(affected).IsEqualTo(1);
    var processedAt = await conn.ExecuteScalarAsync<DateTime?>(
      "SELECT processed_at FROM wh_perspective_events WHERE event_work_id = @w", new { w = workId });
    await Assert.That(processedAt.HasValue).IsTrue()
      .Because("Debug mode keeps the forensic row with a kept-marker timestamp.");
    var instanceAfter = await conn.ExecuteScalarAsync<Guid?>(
      "SELECT instance_id FROM wh_perspective_events WHERE event_work_id = @w", new { w = workId });
    await Assert.That(instanceAfter).IsNull()
      .Because("Debug-mode completion releases the lease on the retained row.");
  }

  // ----- CompletePerspectiveAsync: event work ids only (empty-cursors branch) -----

  [Test]
  public async Task CompletePerspectiveAsync_EventWorkIdsOnly_DeletesWorkRowsAsync() {
    var c = _build();
    var streamId = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    var workId = (Guid)TrackedGuid.New();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedEventStoreRowAsync(conn, eventId, streamId, version: 1, commitSequence: 4L);
    await _seedPerspectiveEventAsync(conn, workId, streamId, "IdsOnlyPerspective", eventId, instanceId: null, leaseExpiry: null, attempts: 0);

    // cursors empty + ids non-empty exercises the '[]' cursorsJson short-circuit branch.
    await c.CompletePerspectiveAsync([], eventWorkIds: [workId], debugMode: false);

    var remaining = await conn.ExecuteScalarAsync<long>(
      "SELECT COUNT(*) FROM wh_perspective_events WHERE event_work_id = @w", new { w = workId });
    await Assert.That(remaining).IsEqualTo(0L);
  }

  // ----- CompletePerspectiveAsync: a dropped straggler's work (#1862) -----

  [Test]
  public async Task CompletePerspectiveAsync_DroppedStragglersWork_RetiresItClearsTheRewindFlagAndLeavesTheCursorAsync() {
    // What the worker sends once an ephemeral perspective drops a late event it cannot rewind for: the event's work id
    // and a completion for the pair that names no event. On the state an older build left behind (the cursor flagged
    // for a rewind, the straggler's work still pending) the work goes, the cursor stays, and the flag clears.
    var c = _build();
    const string perspective = "DroppedStragglerPerspective";
    var streamId = (Guid)TrackedGuid.New();
    var straggler = (Guid)TrackedGuid.New();
    var frontier = (Guid)TrackedGuid.New();
    var stragglerWork = (Guid)TrackedGuid.New();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedEventStoreRowAsync(conn, straggler, streamId, version: 1, commitSequence: 72L);
    await _seedEventStoreRowAsync(conn, frontier, streamId, version: 2, commitSequence: 100L);
    await conn.ExecuteAsync(@"
      INSERT INTO wh_perspective_cursors
        (stream_id, perspective_name, last_event_id, status, rewind_trigger_event_id, rewind_flagged_at, rewind_first_flagged_at)
      VALUES (@s, @p, @f, 34, @e, NOW(), NOW())",
      new { s = streamId, p = perspective, f = frontier, e = straggler });
    await _seedPerspectiveEventAsync(conn, stragglerWork, streamId, perspective, straggler, instanceId: null, leaseExpiry: null, attempts: 0);

    await c.CompletePerspectiveAsync(
      [new PerspectiveCursorCompletion {
        StreamId = streamId,
        PerspectiveName = perspective,
        LastEventId = Guid.Empty,
        Status = PerspectiveProcessingStatus.None,
        DroppedStragglers = [straggler]
      }],
      eventWorkIds: [stragglerWork],
      debugMode: false);

    var remaining = await conn.ExecuteScalarAsync<long>(
      "SELECT COUNT(*) FROM wh_perspective_events WHERE event_work_id = @w", new { w = stragglerWork });
    await Assert.That(remaining).IsEqualTo(0L)
      .Because("the dropped straggler's work is retired, so no claim finds it again");
    var (LastEventId, Status) = await conn.QuerySingleAsync<(Guid LastEventId, short Status)>(
      "SELECT last_event_id, status FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p",
      new { s = streamId, p = perspective });
    await Assert.That(LastEventId).IsEqualTo(frontier)
      .Because("the cursor is never moved backward to the dropped event");
    await Assert.That(Status & 32).IsEqualTo(0)
      .Because("with nothing left pending the rewind flag clears");
  }

  // ----- A report that names no event (#3478) -----

  /// <summary>
  /// A run that applied nothing (a refused rewind, an empty batch) reports no position. The EF Core store skips such a
  /// report; this one wrote it, which took Completed and the rewind flag off the cursor.
  /// </summary>
  [Test]
  [Arguments(false, true)]
  [Arguments(true, true)]
  [Arguments(true, false)]
  public async Task AReportThatNamesNoEvent_LeavesTheCursorAsItIsAsync(bool failed, bool logged) {
    var logger = new NoEventReportLogger();
    var c = new DapperWorkCoordinator(ConnectionString, _jsonOptions, logged ? logger : null);
    const string perspective = "NoEventReportedPerspective";
    var streamId = (Guid)TrackedGuid.New();
    var late = (Guid)TrackedGuid.New();
    var frontier = (Guid)TrackedGuid.New();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedEventStoreRowAsync(conn, late, streamId, version: 1, commitSequence: 72L);
    await _seedEventStoreRowAsync(conn, frontier, streamId, version: 2, commitSequence: 100L);
    await conn.ExecuteAsync(@"
      INSERT INTO wh_perspective_cursors
        (stream_id, perspective_name, last_event_id, status, rewind_trigger_event_id, rewind_flagged_at, rewind_first_flagged_at)
      VALUES (@s, @p, @f, 34, @e, NOW(), NOW())",
      new { s = streamId, p = perspective, f = frontier, e = late });
    const string cursor = "SELECT to_jsonb(c)::text FROM wh_perspective_cursors c WHERE stream_id = @s AND perspective_name = @p";
    var before = await conn.ExecuteScalarAsync<string>(cursor, new { s = streamId, p = perspective });

    await (failed
      ? c.ReportPerspectiveFailureAsync(new PerspectiveCursorFailure {
        StreamId = streamId,
        PerspectiveName = perspective,
        LastEventId = Guid.Empty,
        Status = PerspectiveProcessingStatus.Failed,
        Error = "nothing was read"
      })
      : c.ReportPerspectiveCompletionAsync(new PerspectiveCursorCompletion {
        StreamId = streamId,
        PerspectiveName = perspective,
        LastEventId = Guid.Empty,
        Status = PerspectiveProcessingStatus.None,
        DroppedStragglers = [late]
      }));

    await Assert.That(await conn.ExecuteScalarAsync<string>(cursor, new { s = streamId, p = perspective })).IsEqualTo(before)
      .Because("nothing was applied, so there is no position to record, and the rewind is still asked for");
    await Assert.That(logger.Messages.Count(m => m.Contains(perspective, StringComparison.Ordinal)
        && m.Contains("names no event", StringComparison.Ordinal))).IsEqualTo(logged ? 1 : 0)
      .Because("what is skipped is said, when there is a logger to say it to");
  }

  private sealed class NoEventReportLogger : ILogger<DapperWorkCoordinator> {
    public List<string> Messages { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Messages.Add(formatter(state, exception));
  }
}
