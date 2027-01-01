// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Broad smoke-test suite for <see cref="DapperWorkCoordinator"/> covering the SQL paths
/// that previously had no Dapper-side coverage (the EFCore equivalent is exercised by
/// integration tests but Dapper sat at ~2% line coverage). Tests exercise the happy
/// paths and empty-result paths — they're not meant to assert behavior comprehensively
/// (the SQL functions themselves have dedicated tests in the EFCore project), just to
/// keep the Dapper coordinator's serialization and SQL-invocation code paths walked.
/// </summary>
public class DapperWorkCoordinatorBroadTests : PostgresTestBase {

  private DapperWorkCoordinator _build() {
    var jsonOptions = new JsonSerializerOptions {
      TypeInfoResolver = InfrastructureJsonContext.Default,
    };
    return new DapperWorkCoordinator(
      ConnectionString,
      jsonOptions,
      NullLogger<DapperWorkCoordinator>.Instance);
  }

  private static OutboxMessage _makeOutbox(Guid msgId, Guid streamId, string? destination = "test-dest") {
    var envelope = new MessageEnvelope<JsonElement>(
      MessageId.From(msgId),
      JsonElement.Parse("{\"k\":1}"),
      []);
    return new OutboxMessage {
      MessageId = msgId,
      Destination = destination,
      Envelope = envelope,
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.X, Test]], Whizbang.Core",
      MessageType = "Test.X, Test",
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(msgId), Hops = [] },
      StreamId = streamId,
      IsEvent = false,
    };
  }

  [Test]
  public async Task RecordHeartbeatAsync_NewInstance_InsertsRowAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    await c.RecordHeartbeatAsync(new HeartbeatRequest(instanceId, "svc-a", "host-a", 42));

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var svc = await conn.ExecuteScalarAsync<string>(
      "SELECT service_name FROM wh_service_instances WHERE instance_id = @id",
      new { id = instanceId });
    await Assert.That(svc).IsEqualTo("svc-a");
  }

  [Test]
  public async Task RecordHeartbeatAsync_NullRequest_ThrowsAsync() {
    var c = _build();
    var threw = false;
    try {
      await c.RecordHeartbeatAsync(null!);
    } catch (ArgumentNullException) { threw = true; }
    await Assert.That(threw).IsTrue();
  }

  [Test]
  public async Task DeregisterInstanceAsync_RemovesRowAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    await c.RecordHeartbeatAsync(new HeartbeatRequest(instanceId, "svc-b", "host-b", 1));
    await c.DeregisterInstanceAsync(instanceId);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var count = await conn.ExecuteScalarAsync<long>(
      "SELECT COUNT(*) FROM wh_service_instances WHERE instance_id = @id",
      new { id = instanceId });
    await Assert.That(count).IsEqualTo(0L);
  }

  [Test]
  public async Task ClaimWorkAsync_NoWork_ReturnsEmptyBatchAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    await c.RecordHeartbeatAsync(new HeartbeatRequest(instanceId, "svc-c", "host-c", 1));

    var batch = await c.ClaimWorkAsync(new ClaimWorkRequest(
      instanceId, "svc-c", "host-c", 1,
      MaxStreams: 50, PartitionCount: 100, LeaseSeconds: 300));

    await Assert.That(batch).IsNotNull();
    await Assert.That(batch.OutboxStreamIds.Count).IsEqualTo(0);
    await Assert.That(batch.InboxStreamIds.Count).IsEqualTo(0);
    await Assert.That(batch.PerspectiveStreamIds.Count).IsEqualTo(0);
  }

  [Test]
  public async Task ClaimWorkAsync_PresentingAVersionThatIsNotPublished_ReportsTheAssignmentStaleAsync() {
    // #1254: the claim's fence runs only when there is work, so one perspective event is pending; no assignment has
    // been published, so any version presented is stale and the claim ranks itself.
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    await c.RecordHeartbeatAsync(new HeartbeatRequest(
      instanceId, "svc-c", "host-c", 1, ConnectionMode: Whizbang.Core.Workers.InstanceConnectionMode.Direct));
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync();
      await conn.ExecuteAsync(@"
        INSERT INTO wh_perspective_events
          (event_work_id, stream_id, perspective_name, event_id, instance_id, lease_expiry, partition_number, status, attempts, created_at)
        VALUES (gen_random_uuid(), gen_random_uuid(), 'TestPerspective', gen_random_uuid(), NULL, NULL, 0, 0, 0, NOW())");
    }

    var batch = await c.ClaimWorkAsync(new ClaimWorkRequest(
      instanceId, "svc-c", "host-c", 1, MaxStreams: 50, PartitionCount: 100, LeaseSeconds: 300,
      PartitionAssignment: new Whizbang.Core.Workers.PartitionAssignmentVersion(1, 1)));

    await Assert.That(batch.PartitionAssignmentStale).IsTrue();
    await Assert.That(batch.InstanceRegistrationStale).IsFalse();
  }

  [Test]
  [Arguments(true, false)]
  [Arguments(false, true)]
  public async Task ClaimWorkAsync_ADirectInstanceBetweenSlowBeats_IsReportedStaleOnlyWithoutItsLockAsync(
      bool aliveLockHeld, bool expectedStale) {
    // #1286: a direct instance holding its alive-lock beats on the slow cadence, so its row is past the claim's
    // 30 second cutoff for half of every beat. The claim is told the lock is held and does not ask it to re-register.
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    await c.RecordHeartbeatAsync(new HeartbeatRequest(
      instanceId, "svc-c", "host-c", 1, ConnectionMode: Whizbang.Core.Workers.InstanceConnectionMode.Direct));
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync();
      await conn.ExecuteAsync(
        "UPDATE wh_service_instances SET last_heartbeat_at = NOW() - INTERVAL '45 seconds' WHERE instance_id = @id",
        new { id = instanceId });
      await conn.ExecuteAsync(@"
        INSERT INTO wh_perspective_events
          (event_work_id, stream_id, perspective_name, event_id, instance_id, lease_expiry, partition_number, status, attempts, created_at)
        VALUES (gen_random_uuid(), gen_random_uuid(), 'TestPerspective', gen_random_uuid(), NULL, NULL, 0, 0, 0, NOW())");
    }

    var batch = await c.ClaimWorkAsync(new ClaimWorkRequest(
      instanceId, "svc-c", "host-c", 1, MaxStreams: 50, PartitionCount: 100, LeaseSeconds: 300,
      AliveLockHeld: aliveLockHeld));

    await Assert.That(batch.InstanceRegistrationStale).IsEqualTo(expectedStale);
  }

  [Test]
  [Arguments("AcceptingCommands", true)]
  [Arguments("Migrating", false)]
  public async Task ClaimWorkAsync_ARowRecordingAnotherPhaseThanTheCallers_IsReportedStaleAsync(
      string callerPhase, bool expectedStale) {
    // #1638: a row whose recorded phase is not the caller's (a lost or overwritten transition) is reported stale, so
    // the claim loop's registration writes the phase and a ready instance cannot stay ineligible for work.
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    await c.RecordHeartbeatAsync(new HeartbeatRequest(instanceId, "svc-c", "host-c", 1, LifecyclePhase: "Migrating"));
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync();
      await conn.ExecuteAsync(@"
        INSERT INTO wh_perspective_events
          (event_work_id, stream_id, perspective_name, event_id, instance_id, lease_expiry, partition_number, status, attempts, created_at)
        VALUES (gen_random_uuid(), gen_random_uuid(), 'TestPerspective', gen_random_uuid(), NULL, NULL, 0, 0, 0, NOW())");
    }

    var batch = await c.ClaimWorkAsync(new ClaimWorkRequest(
      instanceId, "svc-c", "host-c", 1, MaxStreams: 50, PartitionCount: 100, LeaseSeconds: 300,
      LifecyclePhase: callerPhase));

    await Assert.That(batch.InstanceRegistrationStale).IsEqualTo(expectedStale);
  }

  [Test]
  public async Task FetchOutboxBatchAsync_NoRows_ReturnsEmptyAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    var rows = await c.FetchOutboxBatchAsync(
      [(Guid)TrackedGuid.New()], instanceId, maxPerStream: 10);
    await Assert.That(rows.Count).IsEqualTo(0);
  }

  [Test]
  public async Task FetchInboxBatchAsync_NoRows_ReturnsEmptyAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    var rows = await c.FetchInboxBatchAsync(
      [(Guid)TrackedGuid.New()], instanceId, maxPerStream: 10);
    await Assert.That(rows.Count).IsEqualTo(0);
  }

  [Test]
  public async Task FetchPendingPerspectiveEventsAsync_NoRows_ReturnsEmptyAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    var rows = await c.FetchPendingPerspectiveEventsAsync(
      (Guid)TrackedGuid.New(), "TestPerspective", instanceId);
    await Assert.That(rows.Count).IsEqualTo(0);
  }

  /// <summary>
  /// Production forensic G6: Dapper-side coverage for the <c>out_commit_sequence</c> projection. Without
  /// this test the Dapper reader's commit_sequence path was uncovered by CI (the EFCore
  /// tests don't exercise the Dapper coordinator).
  /// </summary>
  [Test]
  public async Task FetchPendingPerspectiveEventsAsync_StampedRow_SurfacesCommitSequenceAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    const string perspectiveName = "MyApp.Test+Projection";
    var workId = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    const long stampedCommitSequence = 234500L;

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    await using (var ins = conn.CreateCommand()) {
      ins.CommandText = @"
        INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
        VALUES (@id, 'test-svc', 'test-host', 1, NOW(), NOW(), '{}'::jsonb)
        ON CONFLICT (instance_id) DO UPDATE SET last_heartbeat_at = NOW()";
      ins.Parameters.AddWithValue("id", instanceId);
      await ins.ExecuteNonQueryAsync();
    }

    await using (var ins = conn.CreateCommand()) {
      ins.CommandText = @"
        INSERT INTO wh_event_store
          (event_id, stream_id, aggregate_id, aggregate_type, version, event_type,
           created_at, commit_sequence)
        VALUES (@id, @stream, @stream, 'TestAgg', 1, 'TestEvt',
                NOW(), @cs)";
      ins.Parameters.AddWithValue("id", eventId);
      ins.Parameters.AddWithValue("stream", streamId);
      ins.Parameters.AddWithValue("cs", stampedCommitSequence);
      await ins.ExecuteNonQueryAsync();
    }

    await using (var ins = conn.CreateCommand()) {
      ins.CommandText = @"
        INSERT INTO wh_perspective_events
          (event_work_id, stream_id, perspective_name, event_id, instance_id, lease_expiry,
           partition_number, status, attempts, created_at, claimed_at, processed_at)
        VALUES (@work, @stream, @persp, @event, @inst, NOW() + INTERVAL '5 minutes',
                0, 0, 0, NOW(), NOW(), NULL)";
      ins.Parameters.AddWithValue("work", workId);
      ins.Parameters.AddWithValue("stream", streamId);
      ins.Parameters.AddWithValue("persp", perspectiveName);
      ins.Parameters.AddWithValue("event", eventId);
      ins.Parameters.AddWithValue("inst", instanceId);
      await ins.ExecuteNonQueryAsync();
    }

    var rows = await c.FetchPendingPerspectiveEventsAsync(streamId, perspectiveName, instanceId);

    await Assert.That(rows.Count).IsEqualTo(1);
    await Assert.That(rows[0].CommitSequence).IsEqualTo(stampedCommitSequence);
  }

  [Test]
  public async Task FetchEventsByIdsAsync_NoIds_ReturnsEmptyAsync() {
    var c = _build();
    var rows = await c.FetchEventsByIdsAsync([]);
    await Assert.That(rows.Count).IsEqualTo(0);
  }

  [Test]
  public async Task FetchEventsByIdsAsync_UnknownIds_ReturnsEmptyAsync() {
    var c = _build();
    var rows = await c.FetchEventsByIdsAsync([
      (Guid)TrackedGuid.New(),
      (Guid)TrackedGuid.New(),
    ]);
    await Assert.That(rows.Count).IsEqualTo(0);
  }

  [Test]
  public async Task StoreOutboxMessagesAsync_EmptyArray_NoOpAsync() {
    var c = _build();
    await c.StoreOutboxMessagesAsync([], partitionCount: 100);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var count = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM wh_outbox");
    await Assert.That(count).IsEqualTo(0L);
  }

  [Test]
  public async Task StoreOutboxMessagesAsync_SingleMessage_PersistsRowAsync() {
    var c = _build();
    var msgId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();

    await c.StoreOutboxMessagesAsync([_makeOutbox(msgId, streamId)], partitionCount: 100);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var count = await conn.ExecuteScalarAsync<long>(
      "SELECT COUNT(*) FROM wh_outbox WHERE message_id = @m", new { m = msgId });
    await Assert.That(count).IsEqualTo(1L);
  }

  [Test]
  public async Task CompleteOutboxPublishedAsync_NoIds_NoOpAsync() {
    var c = _build();
    var affected = await c.CompleteOutboxPublishedAsync([], debugMode: false);
    await Assert.That(affected).IsEqualTo(0);
  }

  [Test]
  public async Task CompleteOutboxPublishedAsync_ProductionMode_DeletesRowAsync() {
    var c = _build();
    var msgId = (Guid)TrackedGuid.New();
    await c.StoreOutboxMessagesAsync([_makeOutbox(msgId, (Guid)TrackedGuid.New())], 100);

    var affected = await c.CompleteOutboxPublishedAsync([msgId], debugMode: false);
    await Assert.That(affected).IsGreaterThanOrEqualTo(1);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var count = await conn.ExecuteScalarAsync<long>(
      "SELECT COUNT(*) FROM wh_outbox WHERE message_id = @m", new { m = msgId });
    await Assert.That(count).IsEqualTo(0L);
  }

  /// <summary>
  /// #2825: the events the drain sent without their position reach the completion, which records it on an event the
  /// stamp marked "published with its sequence" while the row waited, and leaves an event sent with its position.
  /// </summary>
  [Test]
  public async Task CompleteOutboxPublishedAsync_RecordsTheEventsSentWithoutTheirPositionAsync() {
    IWorkCoordinator c = _build();
    var stream = (Guid)TrackedGuid.New();
    var raced = (Guid)TrackedGuid.New();
    var positioned = (Guid)TrackedGuid.New();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var version = 0;
    foreach (var id in new[] { raced, positioned }) {
      version++;
      await conn.ExecuteAsync("""
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at,
                                    commit_sequence, published_with_sequence)
        VALUES (@id, @stream, @stream, 'TestAggregate', @version, 'OrderCreated', NULL, NOW(), nextval('wh_commit_seq'), TRUE);
        INSERT INTO wh_outbox (message_id, destination, message_type, envelope_type, event_data, metadata, status, attempts,
                               created_at, stream_id, partition_number, is_event)
        VALUES (@id, 'orders', 'OrderCreated', 'TestEnvelope', '{}', '{}', 1, 0, NOW(), @stream, 0, TRUE);
        """, new { id, stream, version });
    }

    var affected = await c.CompleteOutboxPublishedAsync([raced, positioned], epochs: null, sentWithoutPosition: [raced], debugMode: false);

    await Assert.That(affected).IsEqualTo(2);
    await Assert.That(await conn.ExecuteScalarAsync<bool?>(
      "SELECT published_with_sequence FROM wh_event_store WHERE event_id = @raced", new { raced })).IsFalse();
    await Assert.That(await conn.ExecuteScalarAsync<bool?>(
      "SELECT published_with_sequence FROM wh_event_store WHERE event_id = @positioned", new { positioned })).IsTrue();
    await Assert.That(await c.CompleteOutboxPublishedAsync([], epochs: null, sentWithoutPosition: [raced], debugMode: false))
      .IsEqualTo(0);
  }

  [Test]
  public async Task CompleteOutboxPublishedAsync_DebugMode_RetainsRowAsync() {
    var c = _build();
    var msgId = (Guid)TrackedGuid.New();
    await c.StoreOutboxMessagesAsync([_makeOutbox(msgId, (Guid)TrackedGuid.New())], 100);

    await c.CompleteOutboxPublishedAsync([msgId], debugMode: true);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var publishedAt = await conn.ExecuteScalarAsync<DateTime?>(
      "SELECT published_at FROM wh_outbox WHERE message_id = @m", new { m = msgId });
    await Assert.That(publishedAt.HasValue).IsTrue();
  }

  [Test]
  public async Task RenewHeldLeasesAsync_NoMessages_NoOpAsync() {
    var c = _build();
    var notHeld = await c.RenewHeldLeasesAsync(WorkCategory.Outbox, (Guid)TrackedGuid.New(), [], leaseSeconds: 30);
    await Assert.That(notHeld).IsEmpty();
  }

  [Test]
  public async Task ReportFailuresAsync_EmptyList_NoOpAsync() {
    var c = _build();

    var noOp = c.ReportFailuresAsync(WorkCategory.Outbox, []);

    // The guard clause returns before the connection scope is acquired, so the call never
    // suspends. The failure flush worker fires this on every idle tick — a round trip per tick
    // is exactly the cost the guard exists to avoid.
    await Assert.That(noOp.IsCompleted).IsTrue()
      .Because("an empty failure batch must short-circuit before a connection is opened");
    await noOp;
  }

  [Test]
  public async Task CleanupCompletedStreamsAsync_NoStreams_ReturnsZeroAsync() {
    var c = _build();
    var n = await c.CleanupCompletedStreamsAsync([]);
    await Assert.That(n).IsEqualTo(0);
  }

  [Test]
  public async Task PerformMaintenanceAsync_EmptyDatabase_ReturnsResultsAsync() {
    var c = _build();
    var results = await c.PerformMaintenanceAsync();
    await Assert.That(results).IsNotNull();
  }

  [Test]
  public async Task GatherStatisticsAsync_EmptyDatabase_ReturnsZerosAsync() {
    var c = _build();
    var stats = await c.GatherStatisticsAsync();
    await Assert.That(stats).IsNotNull();
  }

  [Test]
  public async Task ResolveSyncInquiriesAsync_NoInquiries_ReturnsEmptyAsync() {
    var c = _build();
    var results = await c.ResolveSyncInquiriesAsync([]);
    await Assert.That(results.Count).IsEqualTo(0);
  }

  [Test]
  public async Task GetStreamEventsAsync_NoEvents_ReturnsEmptyAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    var events = await c.GetStreamEventsAsync(instanceId, [(Guid)TrackedGuid.New()]);
    await Assert.That(events.Count).IsEqualTo(0);
  }

  [Test]
  public async Task GetPerspectiveCursorAsync_NoRow_ReturnsNullAsync() {
    var c = _build();
    var info = await c.GetPerspectiveCursorAsync(
      (Guid)TrackedGuid.New(), "TestPerspective");
    await Assert.That(info).IsNull();
  }

  [Test]
  public async Task CompletePerspectiveEventsAsync_NoIds_ReturnsZeroAsync() {
    var c = _build();
    var n = await c.CompletePerspectiveEventsAsync([], debugMode: false);
    await Assert.That(n).IsEqualTo(0);
  }

  [Test]
  public async Task RecomputePartitionNumbersAsync_NoRows_ReturnsZeroResultAsync() {
    var c = _build();
    var result = await c.RecomputePartitionNumbersAsync(partitionCount: 100);
    await Assert.That(result).IsNotNull();
  }

  [Test]
  public async Task FlushCompletionsAsync_EmptyRequest_NoOpAsync() {
    // flush_completions guards every branch on a non-empty input, so an empty request must leave
    // staged work alone. A guard that read "empty" as "all" would complete — in production mode,
    // DELETE — outbox rows that were never published.
    var c = _build();
    var msgId = (Guid)TrackedGuid.New();
    await c.StoreOutboxMessagesAsync([_makeOutbox(msgId, (Guid)TrackedGuid.New())], partitionCount: 100);

    await c.FlushCompletionsAsync(new FlushCompletionsRequest());

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var stillPending = await conn.ExecuteScalarAsync<long>(
      "SELECT COUNT(*) FROM wh_outbox WHERE message_id = @m AND processed_at IS NULL",
      new { m = msgId });
    await Assert.That(stillPending).IsEqualTo(1L)
      .Because("an empty flush must not complete work nobody reported");
  }

  [Test]
  public async Task CommitHandlerBatchAsync_EmptyList_ReturnsEmptyAsync() {
    var c = _build();
    var results = await c.CommitHandlerBatchAsync([]);
    await Assert.That(results.Count).IsEqualTo(0);
  }

  // ----- second wave: deeper paths -----

  [Test]
  public async Task FetchOutboxBatchAsync_WithStoredRows_ReturnsRowsAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();
    await c.StoreOutboxMessagesAsync([_makeOutbox(msgId, streamId)], partitionCount: 100);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync(
      "UPDATE wh_outbox SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @m",
      new { i = instanceId, m = msgId });

    var rows = await c.FetchOutboxBatchAsync([streamId], instanceId, maxPerStream: 10);
    await Assert.That(rows.Count).IsEqualTo(1);
    await Assert.That(rows[0].MessageId).IsEqualTo(msgId);
  }

  [Test]
  public async Task ReportPerspectiveCompletionAsync_AdvancesTheCursorAndClearsTheErrorAsync() {
    // complete_perspective_cursor_work only ever UPDATEs — it never inserts — so the cursor row
    // is staged first. Without a row the call reports success while writing nothing, which is why
    // this test used to pass no matter what the parameter binding did.
    var c = _build();
    var streamId = (Guid)TrackedGuid.New();
    var lastEventId = (Guid)TrackedGuid.New();
    await _stageCursorAsync(streamId, "TestPerspective", error: "failure from the previous run");

    await c.ReportPerspectiveCompletionAsync(new PerspectiveCursorCompletion {
      StreamId = streamId,
      PerspectiveName = "TestPerspective",
      LastEventId = lastEventId,
      ProcessedEventIds = [lastEventId],
      Status = PerspectiveProcessingStatus.Completed,
    });

    var cursor = await _readCursorAsync(streamId, "TestPerspective");
    await Assert.That(cursor.LastEventId).IsEqualTo(lastEventId)
      .Because("the cursor is where the runner resumes — a completion that fails to move it replays the same events forever");
    await Assert.That(cursor.Status).IsEqualTo((short)PerspectiveProcessingStatus.Completed);
    await Assert.That(cursor.Error).IsNull()
      .Because("a successful run clears the stored error, or the row keeps reporting a failure that has since been fixed");
  }

  [Test]
  public async Task ReportPerspectiveCompletionAsync_AReplayFrontier_IsStoredAndReadBackWithTheCursorAsync() {
    // #2366: a replay's frontier is stored on the cursor, so a restarted worker knows which copies it already read.
    var c = _build();
    var streamId = (Guid)TrackedGuid.New();
    await _stageCursorAsync(streamId, "ReplayPerspective", error: null);

    await c.ReportPerspectiveCompletionAsync(new PerspectiveCursorCompletion {
      StreamId = streamId,
      PerspectiveName = "ReplayPerspective",
      LastEventId = (Guid)TrackedGuid.New(),
      ReplayedThroughCommitSequence = 4242,
      Status = PerspectiveProcessingStatus.Completed,
    });
    var cursor = await c.GetPerspectiveCursorAsync(streamId, "ReplayPerspective");

    await Assert.That(cursor!.ReplayedThroughCommitSequence).IsEqualTo(4242L)
      .Because("the cursor read back carries what the replay read through");
  }

  [Test]
  public async Task ReportPerspectiveFailureAsync_RecordsTheErrorOnTheCursorAsync() {
    // Same UPDATE-only function as the completion path: stage the cursor, then assert the failure
    // actually lands on it. The error text on the cursor row is the only place an operator sees
    // why a perspective stopped advancing.
    var c = _build();
    var streamId = (Guid)TrackedGuid.New();
    var lastEventId = (Guid)TrackedGuid.New();
    await _stageCursorAsync(streamId, "FailPerspective", error: null);

    await c.ReportPerspectiveFailureAsync(new PerspectiveCursorFailure {
      StreamId = streamId,
      PerspectiveName = "FailPerspective",
      LastEventId = lastEventId,
      ProcessedEventIds = [],
      Status = PerspectiveProcessingStatus.Failed,
      Error = "boom",
    });

    var cursor = await _readCursorAsync(streamId, "FailPerspective");
    await Assert.That(cursor.Status).IsEqualTo((short)PerspectiveProcessingStatus.Failed);
    await Assert.That(cursor.Error).IsEqualTo("boom")
      .Because("the reported error is what an operator reads to find out why the perspective stalled");
  }

  [Test]
  public async Task CleanupCompletedStreamsAsync_WithStream_RunsWithoutErrorAsync() {
    var c = _build();
    var streamId = (Guid)TrackedGuid.New();
    var n = await c.CleanupCompletedStreamsAsync([streamId]);
    await Assert.That(n).IsGreaterThanOrEqualTo(0);
  }

  [Test]
  public async Task RenewHeldLeasesAsync_TheHolder_BumpsLeaseAsync() {
    var c = _build();
    var instanceId = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();
    await c.StoreOutboxMessagesAsync([_makeOutbox(msgId, (Guid)TrackedGuid.New())], 100);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync(
      "UPDATE wh_outbox SET instance_id = @i, lease_expiry = NOW() + INTERVAL '1 second' WHERE message_id = @m",
      new { i = instanceId, m = msgId });

    var notHeld = await c.RenewHeldLeasesAsync(WorkCategory.Outbox, instanceId, [msgId], leaseSeconds: 600);

    await Assert.That(notHeld).IsEmpty();
    var remaining = await conn.ExecuteScalarAsync<double>(
      "SELECT EXTRACT(EPOCH FROM (lease_expiry - NOW())) FROM wh_outbox WHERE message_id = @m", new { m = msgId });
    await Assert.That(remaining).IsGreaterThan(500d)
      .Because("the holder's renewal to 600 seconds moves a one second lease well out");
  }

  [Test]
  public async Task RenewHeldLeasesAsync_ARowAnotherInstanceHolds_IsReportedAndLeftAloneAsync() {
    var c = _build();
    var formerHolder = (Guid)TrackedGuid.New();
    var holder = (Guid)TrackedGuid.New();
    var msgId = (Guid)TrackedGuid.New();
    await c.StoreOutboxMessagesAsync([_makeOutbox(msgId, (Guid)TrackedGuid.New())], 100);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync(
      "UPDATE wh_outbox SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @m",
      new { i = holder, m = msgId });
    var before = await conn.ExecuteScalarAsync<DateTime>("SELECT lease_expiry FROM wh_outbox WHERE message_id = @m", new { m = msgId });

    var notHeld = await c.RenewHeldLeasesAsync(WorkCategory.Outbox, formerHolder, [msgId], leaseSeconds: 1800);

    await Assert.That(notHeld).IsEquivalentTo([msgId])
      .Because("the row's lease belongs to another instance, so this instance's renewal reports it instead of renewing it (#1852)");
    var after = await conn.ExecuteScalarAsync<DateTime>("SELECT lease_expiry FROM wh_outbox WHERE message_id = @m", new { m = msgId });
    await Assert.That(after).IsEqualTo(before)
      .Because("a former holder's renewal must not extend the lease the current holder has");
  }

  [Test]
  public async Task CompletePerspectiveAsync_MarksTheDrainedCursorCompletedAsync() {
    // complete_perspective advances cursors by reading StreamId/PerspectiveName back out of the
    // JSONB the C# side serialized. With no unprocessed perspective_events left for the pair, the
    // stream is drained and the cursor's status becomes Completed — which only happens if those
    // JSON property names survive serialization.
    var c = _build();
    var streamId = (Guid)TrackedGuid.New();
    var lastEventId = (Guid)TrackedGuid.New();
    await _stageCursorAsync(streamId, "PerspectiveDone", error: null);

    await c.CompletePerspectiveAsync(
      [new PerspectiveCursorCompletion {
        StreamId = streamId,
        PerspectiveName = "PerspectiveDone",
        LastEventId = lastEventId,
        ProcessedEventIds = [lastEventId],
        Status = PerspectiveProcessingStatus.Completed,
      }],
      eventWorkIds: [],
      debugMode: false);

    var cursor = await _readCursorAsync(streamId, "PerspectiveDone");
    await Assert.That(cursor.Status).IsEqualTo((short)PerspectiveProcessingStatus.Completed)
      .Because("a drained stream's cursor must be marked Completed — a cursor stuck at its old status is re-claimed forever");
  }

  /// <summary>Stages a perspective cursor row so the UPDATE-only completion functions have
  /// something to write to.</summary>
  private async Task _stageCursorAsync(Guid streamId, string perspectiveName, string? error) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync(
      """
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, error)
      VALUES (@stream, @perspective, @last, 0, @error)
      """,
      new { stream = streamId, perspective = perspectiveName, last = (Guid)TrackedGuid.New(), error });
  }

  private async Task<CursorRow> _readCursorAsync(Guid streamId, string perspectiveName) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return await conn.QuerySingleAsync<CursorRow>(
      """
      SELECT last_event_id AS LastEventId, status AS Status, error AS Error
      FROM wh_perspective_cursors
      WHERE stream_id = @stream AND perspective_name = @perspective
      """,
      new { stream = streamId, perspective = perspectiveName });
  }

  /// <summary>The columns of wh_perspective_cursors this suite asserts on.</summary>
  private sealed class CursorRow {
    public Guid? LastEventId { get; }
    public short Status { get; }
    public string? Error { get; }
  }

  [Test]
  public async Task ResolveSyncInquiriesAsync_WithBasicInquiry_ReturnsResultsAsync() {
    var c = _build();
    var inquiry = new SyncInquiry {
      StreamId = (Guid)TrackedGuid.New(),
      PerspectiveName = "AnyPerspective",
    };
    var results = await c.ResolveSyncInquiriesAsync([inquiry]);
    await Assert.That(results).IsNotNull();
  }

  [Test]
  public async Task GatherStatisticsAsync_WithStoredRow_StillReturnsStatsAsync() {
    var c = _build();
    var msgId = (Guid)TrackedGuid.New();
    await c.StoreOutboxMessagesAsync([_makeOutbox(msgId, (Guid)TrackedGuid.New())], 100);

    var stats = await c.GatherStatisticsAsync();
    await Assert.That(stats).IsNotNull();
  }
}
