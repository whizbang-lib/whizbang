// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// An answer that finds its events stored by another answer to the same deficit heals the bucket (#2897): it is never
/// marked as one repair cannot change.
/// </summary>
/// <remarks>
/// Two answers can carry the same missing events: a deficit asked for twice, or a commit that failed and was retried
/// while another answer landed. The first stores the events; the second commits, finds every event present, and was
/// judged to have changed nothing, so the bucket was marked unhealable and a warning logged although the repair had
/// filled it. An event this service first received after the deficit was recorded shows the gap was being filled, so
/// the bucket is healed instead. An event received before the deficit was recorded is no such evidence, and a bucket
/// whose events all were stays a true "cannot change".
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/995_AnAnswerFindingAnotherAnswersEventsIsHealed.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#an-answer-heals-a-gap-another-answer-filled</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityAnswerStoredByAnotherAnswerSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.OrderPlaced, Upstream.Contracts";

  // Fixed instants, not the host clock: the ledger functions take the caller's clock. The deficit is recorded at _t0,
  // before anything the test stores through the inbox arrives.
  private static readonly DateTimeOffset _t0 = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _cooldown = TimeSpan.FromMinutes(60);
  private static readonly TimeSpan _answerTimeout = TimeSpan.FromMinutes(180);
  private readonly List<WorkCoordinationDbContext> _contexts = [];

  // ===== The commit-time answer =====

  [Test]
  public async Task RecordBundleAnswer_ASecondAnswerFindingTheEventsTheFirstStored_HealsTheBucket_AndMarksNothingAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerInstanceAsync(conn, instance);
    var key = _key(origin, stream, await _normalizedTypeAsync(conn));
    await _reportAsync(coordinator, key, _t0);
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [key], null, null, _t0.AddSeconds(1), _answerTimeout);
    var missing = TrackedGuid.New().Value;

    // The first answer's child is stored, its answer recorded, and the child copied into the event store.
    await _storeAsync(_message(missing, stream, origin, 7));
    var first = await coordinator.IntegrityRecordBundleAnswerAsync(origin, [missing], [7], _t0.AddMinutes(5));
    await _leaseAsync(conn, instance, missing);
    await _emitInboxChainAsync(conn, instance);
    // The second answer carries the same event: a duplicate here, and present at its commit.
    await _storeAsync(_message(missing, stream, origin, 7));
    var second = await coordinator.IntegrityRecordBundleAnswerAsync(origin, [missing], [7], _t0.AddMinutes(6));

    await Assert.That(first!.Absent).IsEqualTo(1).Because("precondition: the first answer brought the missing event");
    await Assert.That(second!.AllPresent).IsTrue().Because("precondition: the second answer found the event stored");
    await Assert.That(second.MarkedUnchanged).IsEmpty()
      .Because("the event is present only because the first answer stored it: repair changed this bucket");
    await Assert.That(second.Healed).IsEquivalentTo([key]);
    await Assert.That(await _rowCountAsync(conn, stream)).IsEqualTo(0L).Because("a healed row is removed, never marked");
  }

  [Test]
  public async Task RecordBundleAnswer_TwoAnswersCommittedConcurrently_HealTheBucket_AndNeitherMarksItAsync() {
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerInstanceAsync(conn, instance);
    var key = _key(origin, stream, await _normalizedTypeAsync(conn));
    await _reportAsync(_coordinator(), key, _t0);
    _ = await _coordinator().IntegrityMarkAnswerPendingAsync(origin, [key], null, null, _t0.AddSeconds(1), _answerTimeout);
    var missing = TrackedGuid.New().Value;

    // Both answers' children are stored at once; one stores the event, the other is its duplicate.
    await Task.WhenAll(
      _coordinator().StoreInboxMessagesAsync([_message(missing, stream, origin, 7)], partitionCount: 100),
      _coordinator().StoreInboxMessagesAsync([_message(missing, stream, origin, 7)], partitionCount: 100));
    await _leaseAsync(conn, instance, missing);
    await _emitInboxChainAsync(conn, instance);
    // Both answers are then recorded at once, each finding the event present.
    var answers = await Task.WhenAll(
      _coordinator().IntegrityRecordBundleAnswerAsync(origin, [missing], [7], _t0.AddMinutes(5)),
      _coordinator().IntegrityRecordBundleAnswerAsync(origin, [missing], [7], _t0.AddMinutes(5)));

    await Assert.That(answers.All(a => a!.AllPresent)).IsTrue().Because("precondition: both answers found the event stored");
    await Assert.That(answers.SelectMany(a => a!.MarkedUnchanged)).IsEmpty()
      .Because("neither answer may mark a bucket the other answer's event filled");
    await Assert.That(answers.SelectMany(a => a!.Healed)).IsEquivalentTo([key])
      .Because("the bucket is healed once, by whichever answer took its row first");
    await Assert.That(await _rowCountAsync(conn, stream)).IsEqualTo(0L);
  }

  [Test]
  public async Task RecordBundleAnswer_EventsReceivedBeforeTheDeficitWasRecorded_StillMarkTheBucketUnchangedAsync() {
    // A true "cannot change": every event the answer carries was here before the comparison found the deficit.
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var key = _key(origin, stream, await _normalizedTypeAsync(conn));
    var held = await _storeEventAsync(conn, stream, origin, originSequence: 4, receivedAt: _t0.AddDays(-1));
    await _reportAsync(coordinator, key, _t0);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(origin, [held], [4], _t0.AddMinutes(5));

    await Assert.That(answer!.MarkedUnchanged).IsEquivalentTo([key])
      .Because("the event was received before the deficit was recorded: the answer found the store as the comparison did");
    await Assert.That(answer.Healed).IsEmpty();
  }

  // ===== The reconcile's mark =====

  [Test]
  public async Task MarkUnhealableBatch_ABucketWhoseEventAnAnswerStoredAfterTheDeficit_IsNotMarkedAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var key = _key(origin, stream, await _normalizedTypeAsync(conn));
    await _reportAsync(coordinator, key, _t0);
    var filled = await _storeEventAsync(conn, stream, origin, originSequence: 7, receivedAt: _t0.AddMinutes(1));

    var marked = await coordinator.IntegrityMarkUnhealableBatchAsync(
      origin, [key], new RedeliveryAnswerWindow(null, null), [filled], _t0.AddMinutes(5));

    await Assert.That(marked).IsEmpty()
      .Because("the bucket's event arrived after the deficit was recorded, so the reconcile does not judge it unchanged");
    await Assert.That(await _scalarAsync<bool>(conn,
      "SELECT unhealable_at IS NULL FROM wh_integrity_ledger WHERE stream_id = $1", stream)).IsTrue();
  }

  [Test]
  public async Task MarkUnhealableBatch_ABucketWhoseEventsAllPredateTheDeficit_IsMarkedAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var key = _key(origin, stream, await _normalizedTypeAsync(conn));
    var held = await _storeEventAsync(conn, stream, origin, originSequence: 4, receivedAt: _t0.AddDays(-1));
    await _reportAsync(coordinator, key, _t0);

    var marked = await coordinator.IntegrityMarkUnhealableBatchAsync(
      origin, [key], new RedeliveryAnswerWindow(null, null), [held], _t0.AddMinutes(5));

    await Assert.That(marked).IsEquivalentTo([key]).Because("a true 'cannot change' is still marked by the reconcile");
  }

  // ===== Helpers =====

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private static IntegrityRepairLedger.DivergenceKey _key(Guid origin, Guid stream, string eventType) =>
    new(origin, null, eventType, stream);

  private static async Task _reportAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, DateTimeOffset at) {
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId,
      [new IntegrityReportObservation(key, OriginLo: 11, OriginHi: 21, LocalLo: 0, LocalHi: 0, IsDeficit: true, DeficitEvents: 1)],
      at, _cooldown) ?? throw new InvalidOperationException("the report batch failed");
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static InboxMessage _message(Guid messageId, Guid streamId, Guid origin, long sequence) => new() {
    MessageId = messageId,
    HandlerName = "OrderPlacedHandler",
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("""{"reference":"R-1"}"""),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    EnvelopeType = EnvelopeTypeNameHelper.Format(MESSAGE_TYPE),
    StreamId = streamId,
    IsEvent = true,
    Flags = EventFlags.None,
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    MessageType = MESSAGE_TYPE,
    SourceServiceId = origin,
    SourceCommitSequence = sequence,
    Priority = 250,
    RestoreIfMissing = true,
  };

  private async Task _storeAsync(params InboxMessage[] messages) =>
    await _coordinator().StoreInboxMessagesAsync(messages, partitionCount: 100);

  /// <summary>
  /// An event stored as the emit chain stores a received one, with the deduplication entry its arrival left at
  /// <paramref name="receivedAt"/>.
  /// </summary>
  private static async Task<Guid> _storeEventAsync(
      NpgsqlConnection conn, Guid stream, Guid origin, long originSequence, DateTimeOffset receivedAt) {
    var eventId = TrackedGuid.New().Value;
    await using var cmd = conn.CreateCommand();
    // One statement: positional parameters bind to a single statement.
    cmd.CommandText = """
      WITH stored AS (
        INSERT INTO wh_event_store
          (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
           origin_service_id, origin_commit_sequence)
        VALUES ($1, $2, $2, 'Upstream', normalize_event_type($3), 1, nextval('wh_commit_seq'), 0, $6, $4, $5)
        RETURNING event_id
      )
      INSERT INTO wh_message_deduplication (message_id, first_seen_at, observation_count) SELECT event_id, $6, 1 FROM stored
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = eventId });
    cmd.Parameters.Add(new NpgsqlParameter { Value = stream });
    cmd.Parameters.Add(new NpgsqlParameter { Value = MESSAGE_TYPE });
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    cmd.Parameters.Add(new NpgsqlParameter { Value = originSequence });
    cmd.Parameters.Add(new NpgsqlParameter { Value = receivedAt, NpgsqlDbType = NpgsqlDbType.TimestampTz });
    await cmd.ExecuteNonQueryAsync();
    return eventId;
  }

  private static Task<string> _normalizedTypeAsync(NpgsqlConnection conn) =>
    _scalarAsync<string>(conn, "SELECT normalize_event_type($1)", MESSAGE_TYPE);

  private static async Task _registerInstanceAsync(NpgsqlConnection conn, Guid instanceId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES ($1, 'repair-svc', 'repair-host', 1, NOW(), NOW(), '{}'::jsonb)
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = instanceId });
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _leaseAsync(NpgsqlConnection conn, Guid instanceId, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      UPDATE wh_inbox_state
      SET instance_id = $1, lease_expiry = NOW() + INTERVAL '5 minutes', attempts = attempts + 1
      WHERE message_id = $2
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = instanceId });
    cmd.Parameters.Add(new NpgsqlParameter { Value = messageId });
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _emitInboxChainAsync(NpgsqlConnection conn, Guid instanceId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT _emit_event_store_chain_for_inbox($1, NOW() + INTERVAL '5 minutes', NOW(), 10000)";
    cmd.Parameters.Add(new NpgsqlParameter { Value = instanceId });
    await cmd.ExecuteScalarAsync();
  }

  private static Task<long> _rowCountAsync(NpgsqlConnection conn, Guid stream) =>
    _scalarAsync<long>(conn, "SELECT COUNT(*) FROM wh_integrity_ledger WHERE stream_id = $1", stream);

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }
}
