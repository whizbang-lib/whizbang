// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.BackendMemory;

/// <summary>
/// The representative W! workloads a backend's memory is measured after: the hot path a worker loop runs continuously,
/// the maintenance pass, and the integrity sweep. Each runs through the work coordinator, the code path production
/// takes, so the functions and statements a backend caches are the ones a service's backend caches.
/// </summary>
/// <remarks>
/// A step that throws is recorded, not rethrown: a measurement wants to know what the backend holds after the rest
/// ran, and the step's name in <see cref="Failures"/> says which part of the workload did not run.
/// </remarks>
internal sealed class BackendMemoryWorkload(IWorkCoordinator coordinator, string seedConnectionString) {
  private const string SERVICE = "memory-svc";
  private const string HOST = "memory-host";
  private const string PERSPECTIVE = "Memory.Perspective";
  private const int PARTITIONS = 10_000;

  // The time the sweeps and the integrity reads are asked about: any fixed time is the same workload to the caches.
  private static readonly DateTimeOffset _now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

  private readonly Guid _instanceId = Guid.CreateVersion7();
  private readonly List<string> _failures = [];

  /// <summary>The steps that threw, with the error, in the order they ran.</summary>
  public IReadOnlyList<string> Failures => _failures;

  /// <summary>
  /// The hot path, <paramref name="iterations"/> times: heartbeat, inbox store, claim, inbox fetch, handler commit
  /// (batch and single, emitting outbox events), outbox fetch and publish completion, failure report, lease renewal,
  /// and the perspective claim, fetch and completion.
  /// </summary>
  public async Task HotPathAsync(int iterations, CancellationToken cancellationToken = default) {
    for (var i = 0; i < iterations; i++) {
      await _stepAsync("record_heartbeat", () => coordinator.RecordHeartbeatAsync(
        new HeartbeatRequest(_instanceId, SERVICE, HOST, 1), cancellationToken));

      var inbox = Enumerable.Range(0, 4).Select(_ => _inbox(Guid.CreateVersion7(), Guid.CreateVersion7())).ToArray();
      await _stepAsync("store_inbox_messages", () => coordinator.StoreInboxMessagesAsync(inbox, PARTITIONS, cancellationToken));

      WorkBatch? batch = null;
      await _stepAsync("claim_work", async () => batch = await coordinator.ClaimWorkAsync(
        new ClaimWorkRequest(_instanceId, SERVICE, HOST, 1, MaxStreams: 50, PartitionCount: PARTITIONS, LeaseSeconds: 300),
        cancellationToken));
      var inboxStreams = inbox.Select(m => m.StreamId!.Value).ToList();
      await _stepAsync("fetch_inbox_batch", () => coordinator.FetchInboxBatchAsync(inboxStreams, _instanceId, 10, cancellationToken));

      var emitted = _outbox(Guid.CreateVersion7(), Guid.CreateVersion7());
      await _stepAsync("commit_handler_batch", () => coordinator.CommitHandlerBatchAsync(
        [_commit(inbox[0].MessageId, [emitted]), _commit(inbox[1].MessageId, [])], cancellationToken));
      await _stepAsync("commit_handler_result", () => coordinator.CommitHandlerResultAsync(_commit(inbox[2].MessageId, []), cancellationToken));
      await _stepAsync("report_failures", () => coordinator.ReportFailuresAsync(WorkCategory.Inbox,
        [new MessageFailure { MessageId = inbox[3].MessageId, CompletedStatus = MessageProcessingStatus.Stored, Error = "measured failure" }],
        cancellationToken));

      var outbox = _outbox(Guid.CreateVersion7(), Guid.CreateVersion7());
      await _stepAsync("store_outbox_messages", () => coordinator.StoreOutboxMessagesAsync([outbox], PARTITIONS, cancellationToken));
      await _stepAsync("claim_work_outbox", async () => batch = await coordinator.ClaimWorkAsync(
        new ClaimWorkRequest(_instanceId, SERVICE, HOST, 1, MaxStreams: 50, PartitionCount: PARTITIONS, LeaseSeconds: 300),
        cancellationToken));
      await _stepAsync("fetch_outbox_batch", () => coordinator.FetchOutboxBatchAsync(
        [outbox.StreamId!.Value, emitted.StreamId!.Value], _instanceId, 10, cancellationToken));
      await _stepAsync("renew_held_leases", () => coordinator.RenewHeldLeasesAsync(
        WorkCategory.Outbox, _instanceId, [outbox.MessageId], 300, cancellationToken));
      await _stepAsync("complete_outbox_published", () => coordinator.CompleteOutboxPublishedAsync(
        [outbox.MessageId, emitted.MessageId], debugMode: false, cancellationToken));

      var (stream, workId, eventId) = await _seedPerspectiveWorkAsync(cancellationToken);
      await _stepAsync("claim_and_fetch_pending_perspective_events", () => coordinator.ClaimAndFetchPendingPerspectiveEventsAsync(
        stream, PERSPECTIVE, _instanceId, TimeSpan.FromMinutes(5), cancellationToken: cancellationToken));
      var completion = new PerspectiveCursorCompletion {
        StreamId = stream,
        PerspectiveName = PERSPECTIVE,
        LastEventId = eventId,
        ProcessedEventIds = [eventId],
        Status = PerspectiveProcessingStatus.Completed,
      };
      await _stepAsync("complete_perspective", () => coordinator.CompletePerspectiveAsync(
        [completion], [workId], debugMode: false, cancellationToken));
      await _stepAsync("report_perspective_completion", () => coordinator.ReportPerspectiveCompletionAsync(completion, cancellationToken));
      await _stepAsync("flush_completions", () => coordinator.FlushCompletionsAsync(
        new FlushCompletionsRequest(PerspectiveCursors: [completion]), cancellationToken));
    }
  }

  /// <summary>One maintenance pass: the maintenance function and the sweeps, probes and counts the maintenance worker runs.</summary>
  public async Task MaintenanceAsync(NpgsqlConnection connection, CancellationToken cancellationToken = default) {
    await _stepAsync("perform_maintenance", () => coordinator.PerformMaintenanceAsync(cancellationToken));
    await _stepAsync("count_service_backlog", async () => await coordinator.CountServiceBacklogAsync(cancellationToken));
    await _stepAsync("count_outstanding_work", async () => await coordinator.CountOutstandingWorkAsync(_instanceId, cancellationToken));
    await _stepAsync("gather_statistics", () => coordinator.GatherStatisticsAsync(cancellationToken));
    await _stepAsync("find_stuck_inbox_rows", () => coordinator.FindStuckInboxRowsAsync(5, 100, cancellationToken));
    await _stepAsync("find_stuck_outbox_rows", () => coordinator.FindStuckOutboxRowsAsync(5, 100, cancellationToken));
    await _stepAsync("purge_orphan_inbox", () => coordinator.PurgeOrphanInboxAsync(["TestHandler"], cancellationToken));
    await _stepAsync("sweep_handled_ledger", () => coordinator.SweepHandledLedgerAsync(_now, TimeSpan.FromDays(1), cancellationToken));
    await _stepAsync("sweep_operational_retention", () => coordinator.SweepOperationalRetentionAsync(
      new Dictionary<Whizbang.Core.Workers.OperationalCategory, TimeSpan>(), 1000, cancellationToken));
    await _stepAsync("prune_ancient_ephemeral_pointers", () => coordinator.PruneAncientEphemeralPointersAsync(cancellationToken));
    await _stepAsync("ephemeral_pairs_needing_snapshot", () => coordinator.GetEphemeralPairsNeedingSnapshotAsync(cancellationToken));
    await _stepAsync("notify_scheduled_retry_due", () => coordinator.NotifyScheduledRetryDueAsync(cancellationToken));
    await _stepAsync("queue_index_bloat", () => coordinator.GetQueueIndexBloatAsync(cancellationToken));
    await _stepAsync("tables_needing_rewrite", () => coordinator.GetTablesNeedingRewriteAsync(cancellationToken));
    await _stepAsync("pending_reclamation", () => _sqlAsync(connection,
      "SELECT count(*) FROM wh_pending_reclamation(1000) p, LATERAL (SELECT 1) x", cancellationToken));
    await _stepAsync("ephemeral_history_walk_remaining", () => _sqlAsync(connection,
      "SELECT count(*) FROM wh_ephemeral_history_walk_remaining()", cancellationToken));
    await _stepAsync("compact_unsequenced_digest_changes", () => _sqlAsync(connection,
      "SELECT count(*) FROM wh_compact_unsequenced_digest_changes(1000)", cancellationToken));
  }

  /// <summary>One integrity sweep: epoch closing, verification and recheck, digests, and the ledger's claims and rechecks.</summary>
  public async Task IntegrityAsync(CancellationToken cancellationToken = default) {
    var now = _now;
    var origins = new[] { Guid.CreateVersion7() };
    string[] types = ["Test.X, Test"];
    await _stepAsync("close_digest_epochs", () => coordinator.CloseDigestEpochsAsync(60, 100, cancellationToken));
    await _stepAsync("verify_digest_epochs", () => coordinator.VerifyDigestEpochsAsync(TimeSpan.FromMinutes(1), 100, cancellationToken));
    await _stepAsync("compute_type_digests_windowed", () => coordinator.ComputeTypeDigestsWindowedAsync(
      null, types, 0, null, TimeSpan.Zero, cancellationToken));
    await _stepAsync("compute_stream_digests_windowed", () => coordinator.ComputeStreamDigestsWindowedAsync(
      null, types, 0, null, null, 100, TimeSpan.Zero, cancellationToken));
    await _stepAsync("compute_type_digests", () => coordinator.ComputeTypeDigestsAsync(null, types, TimeSpan.Zero, cancellationToken));
    await _stepAsync("compute_stream_digests", () => coordinator.ComputeStreamDigestsAsync(null, types, TimeSpan.Zero, cancellationToken));
    await _stepAsync("compute_unsequenced_received_digests", () => coordinator.ComputeUnsequencedReceivedDigestsAsync(
      origins[0], types, null, TimeSpan.Zero, cancellationToken));
    await _stepAsync("integrity_claim_repair_drain", () => coordinator.IntegrityClaimRepairDrainAsync(
      origins, now, TimeSpan.FromSeconds(30), 5, 10, cancellationToken));
    await _stepAsync("integrity_count_answer_pending", () => coordinator.IntegrityCountAnswerPendingAsync(now, 100, cancellationToken));
    await _stepAsync("integrity_ledger_summary", () => coordinator.GetIntegrityLedgerSummaryAsync(5, cancellationToken));
    await _stepAsync("integrity_seal_reading", () => coordinator.GetIntegritySealReadingAsync(
      TimeSpan.FromHours(1), TimeSpan.FromMinutes(5), now, cancellationToken));
  }

  private async Task _stepAsync(string name, Func<Task> step) {
    try {
      await step();
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      _failures.Add($"{name}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
    }
  }

  private static async Task _sqlAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand(sql, connection);
    _ = await cmd.ExecuteScalarAsync(cancellationToken);
  }

  // Seeded on a connection of its own, so the seeding's statements are not in the measured backend.
  private async Task<(Guid Stream, Guid WorkId, Guid EventId)> _seedPerspectiveWorkAsync(CancellationToken cancellationToken) {
    var stream = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var workId = Guid.CreateVersion7();
    await using var conn = new NpgsqlConnection(seedConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at, commit_sequence)
      VALUES (@e, @s, @s, 'MemoryAgg', 1, 'Test.X, Test', '{"t": "tenant-1"}'::jsonb, NOW(), (extract(epoch from clock_timestamp()) * 1000000)::bigint);
      INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@e, '{"p": 1}'::jsonb, '{"Hops": []}'::jsonb);
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES (@s, @p, NULL, 0);
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
      VALUES (@w, @s, @p, @e, 0, 0, 0, NOW());
      """, conn);
    cmd.Parameters.AddWithValue("e", eventId);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("w", workId);
    cmd.Parameters.AddWithValue("p", PERSPECTIVE);
    try {
      await cmd.ExecuteNonQueryAsync(cancellationToken);
    } catch (PostgresException ex) {
      _failures.Add($"seed_perspective_work: {ex.SqlState}: {ex.MessageText}");
    }
    return (stream, workId, eventId);
  }

  private HandlerCommitRequest _commit(Guid inboxId, IReadOnlyList<OutboxMessage> emitted) =>
    new(Guid.CreateVersion7(), _instanceId, SERVICE, HOST, 1, PARTITIONS,
      new HandlerInboxCompletion(inboxId, Status: 2), NewOutboxMessages: emitted);

  private static List<MessageHop> _hops(Guid streamId) => [
    new MessageHop {
      ServiceInstance = new ServiceInstanceInfo { ServiceName = SERVICE, InstanceId = Guid.CreateVersion7(), HostName = HOST, ProcessId = 1 },
      Topic = "memory-topic",
      StreamId = streamId.ToString(),
    },
  ];

  private static InboxMessage _inbox(Guid messageId, Guid streamId) => new() {
    MessageId = messageId,
    HandlerName = "TestHandler",
    Envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{\"p\":1}"), _hops(streamId)),
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.X, Test]], Whizbang.Core",
    MessageType = "Test.X, Test",
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = _hops(streamId) },
    Scope = new Whizbang.Core.Lenses.PerspectiveScope { TenantId = "tenant-1", UserId = "user-1" },
    StreamId = streamId,
    IsEvent = true,
  };

  private static OutboxMessage _outbox(Guid messageId, Guid streamId) => new() {
    MessageId = messageId,
    Destination = "memory-topic",
    Envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{\"k\":1}"), _hops(streamId)),
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.X, Test]], Whizbang.Core",
    MessageType = "Test.X, Test",
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = _hops(streamId) },
    Scope = new Whizbang.Core.Lenses.PerspectiveScope { TenantId = "tenant-1", UserId = "user-1" },
    StreamId = streamId,
    IsEvent = true,
  };
}
