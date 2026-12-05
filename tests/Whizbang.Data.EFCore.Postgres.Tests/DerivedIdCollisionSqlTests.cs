// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

#pragma warning disable CA1707 // Test method names use underscores by convention.

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A derived id that collides is refused, never silently deduplicated (#2832, migrations 927 and 928). Every store that
/// absorbs a second copy of an id (the outbox, the outbox's copy into the event store, the inbox's deduplication and the
/// inbox's copy into the event store) compares the fingerprint of the inputs each copy was derived from, and only when
/// the insert actually conflicts. The same fingerprint is a retry and stays a silent no-op; a copy without one (a minted
/// id, an older producer) is deduplicated as before; a different one is refused: raised to a caller that awaits the
/// write, dead-lettered (reason <see cref="MessageFailureReason.DerivedIdCollision"/>) where nobody does.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/927_ADerivedIdCollisionIsRefusedAtTheOutbox.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/928_ADerivedIdCollisionIsRefusedAtTheInbox.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DerivedIdCollisionRefusal.cs</code-under-test>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
[Category("Integration")]
[Category("Shard2")]
public class DerivedIdCollisionSqlTests : EFCoreTestBase {
  private const string FIRST_TYPE = "Probe.Contracts.Deposited, Probe.Contracts";
  private const string SECOND_TYPE = "Probe.Contracts.Withdrawn, Probe.Contracts";
  private const string TOPIC = "collision-topic";

  // ===== the outbox: the first copy is still pending =====

  [Test]
  public async Task Outbox_ARetryWithTheSameFingerprint_IsASilentNoOpAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream, id, FIRST_TYPE, 7)]);

    await _storeAsync([_event(stream, id, FIRST_TYPE, 7, awaited: true)]);

    await Assert.That(await _outboxTypeAsync(id)).IsEqualTo(FIRST_TYPE);
    await Assert.That(await _deadLetterAsync(id)).IsNull();
  }

  [Test]
  public async Task Outbox_AnAwaitedCollision_RaisesNamingBothEmissions_AndStoresNothingOfTheWriteAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream, id, FIRST_TYPE, 7)]);
    var neighbor = _event((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), FIRST_TYPE, 1, awaited: true);

    var thrown = await Assert.That(async () => await _storeAsync([_event(stream, id, SECOND_TYPE, 8, awaited: true), neighbor]))
      .Throws<DerivedIdCollisionException>();

    await Assert.That(thrown!.MessageId).IsEqualTo(id);
    await Assert.That(thrown.StoredMessageType).IsEqualTo(FIRST_TYPE);
    await Assert.That(thrown.RefusedMessageType).IsEqualTo(SECOND_TYPE);
    await Assert.That(thrown.StoredFingerprint).IsEqualTo(7);
    await Assert.That(thrown.RefusedFingerprint).IsEqualTo(8);
    await Assert.That(await _outboxTypeAsync(id)).IsEqualTo(FIRST_TYPE).Because("the first emission is untouched");
    await Assert.That(await _outboxTypeAsync(neighbor.MessageId)).IsNull()
      .Because("an awaited write is all or nothing: its caller sees the refusal and nothing of the write is kept");
  }

  [Test]
  public async Task Outbox_ACollisionNobodyAwaits_IsDeadLettered_AndTheRestOfTheWriteIsStoredAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream, id, FIRST_TYPE, 7)]);
    var neighbor = _event((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), FIRST_TYPE, 1);

    await _storeAsync([_event(stream, id, SECOND_TYPE, 8), neighbor]);

    var deadLetter = await _deadLetterAsync(id);
    await Assert.That(deadLetter).IsNotNull().Because("a background write cannot raise; the refused emission is kept for review");
    await Assert.That(deadLetter!.SourceTable).IsEqualTo("wh_outbox");
    await Assert.That(deadLetter.FailureReason).IsEqualTo((int)MessageFailureReason.DerivedIdCollision);
    await Assert.That(deadLetter.ErrorText).Contains(FIRST_TYPE);
    await Assert.That(deadLetter.ErrorText).Contains(SECOND_TYPE);
    await Assert.That(deadLetter.MessageType).IsEqualTo(SECOND_TYPE).Because("the dead letter holds the refused emission, not the stored one");
    await Assert.That(await _outboxTypeAsync(id)).IsEqualTo(FIRST_TYPE);
    await Assert.That(await _outboxTypeAsync(neighbor.MessageId)).IsEqualTo(FIRST_TYPE);
  }

  [Test]
  public async Task Outbox_AStoredCopyWithoutAFingerprint_IsDeduplicatedAsBefore_TheRollingDeployCaseAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream, id, FIRST_TYPE, fingerprint: null)]);

    await _storeAsync([_event(stream, id, SECOND_TYPE, 8, awaited: true)]);

    await Assert.That(await _outboxTypeAsync(id)).IsEqualTo(FIRST_TYPE);
    await Assert.That(await _deadLetterAsync(id)).IsNull();
  }

  [Test]
  public async Task Outbox_AnIncomingCopyWithoutAFingerprint_IsDeduplicatedAsBeforeAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream, id, FIRST_TYPE, 7)]);

    await _storeAsync([_event(stream, id, SECOND_TYPE, fingerprint: null, awaited: true)]);

    await Assert.That(await _outboxTypeAsync(id)).IsEqualTo(FIRST_TYPE);
    await Assert.That(await _deadLetterAsync(id)).IsNull();
  }

  // ===== the outbox's copy into the event store: the first copy was published and left the outbox =====

  [Test]
  public async Task EventStore_KeepsTheFingerprintOfEachEventWrittenHere_AndNoneForAMintedOneAsync() {
    var stream = (Guid)TrackedGuid.New();
    var derived = (Guid)TrackedGuid.New();
    var minted = (Guid)TrackedGuid.New();

    await _storeAsync([_event(stream, derived, FIRST_TYPE, 7), _event(stream, minted, FIRST_TYPE, fingerprint: null)]);

    await Assert.That(await _storedFingerprintAsync(derived)).IsEqualTo(7);
    await Assert.That(await _storedFingerprintAsync(minted)).IsNull();
  }

  [Test]
  public async Task EventStore_ARetryAfterThePublish_IsASilentNoOpAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream, id, FIRST_TYPE, 7)]);
    await _deleteOutboxAsync(id);

    await _storeAsync([_event(stream, id, FIRST_TYPE, 7, awaited: true)]);

    await Assert.That(await _eventTypesAsync(stream)).IsEquivalentTo([FIRST_TYPE]);
    await Assert.That(await _deadLetterAsync(id)).IsNull();
  }

  [Test]
  public async Task EventStore_AnAwaitedCollisionAfterThePublish_RaisesAndStoresNothingAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream, id, FIRST_TYPE, 7)]);
    await _deleteOutboxAsync(id);

    var thrown = await Assert.That(async () => await _storeAsync([_event(stream, id, SECOND_TYPE, 8, awaited: true)]))
      .Throws<DerivedIdCollisionException>();

    await Assert.That(thrown!.StoredMessageType).Contains("Probe.Contracts.Deposited");
    await Assert.That(thrown.RefusedFingerprint).IsEqualTo(8);
    await Assert.That(await _outboxTypeAsync(id)).IsNull().Because("the refused write rolled back, so nothing is published");
    await Assert.That(await _deadLetterAsync(id)).IsNull();
  }

  [Test]
  public async Task EventStore_ACollisionAfterThePublishNobodyAwaits_DeadLettersItsOutboxRow_AndStoresTheRestAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream, id, FIRST_TYPE, 7)]);
    await _deleteOutboxAsync(id);
    var neighbor = _event(stream, (Guid)TrackedGuid.New(), FIRST_TYPE, 1);

    await _storeAsync([_event(stream, id, SECOND_TYPE, 8), neighbor]);

    var deadLetter = await _deadLetterAsync(id);
    await Assert.That(deadLetter).IsNotNull();
    await Assert.That(deadLetter!.FailureReason).IsEqualTo((int)MessageFailureReason.DerivedIdCollision);
    await Assert.That(deadLetter.MessageType).IsEqualTo(SECOND_TYPE);
    await Assert.That(await _outboxTypeAsync(id)).IsNull().Because("the refused emission must never be published under the id");
    await Assert.That(await _eventTypesAsync(stream)).IsEquivalentTo([FIRST_TYPE, FIRST_TYPE]);
  }

  [Test]
  public async Task EventStore_AStoredEventWithoutAFingerprint_IsDeduplicatedAsBeforeAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream, id, FIRST_TYPE, fingerprint: null)]);
    await _deleteOutboxAsync(id);

    await _storeAsync([_event(stream, id, SECOND_TYPE, 8, awaited: true)]);

    await Assert.That(await _eventTypesAsync(stream)).IsEquivalentTo([FIRST_TYPE]);
    await Assert.That(await _deadLetterAsync(id)).IsNull();
  }

  // ===== the inbox's deduplication =====

  [Test]
  public async Task Inbox_ARedeliveryWithTheSameFingerprint_IsCountedAndSilentAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _receiveAsync([_received(stream, id, FIRST_TYPE, 7)]);

    await _receiveAsync([_received(stream, id, FIRST_TYPE, 7)]);

    await Assert.That(await _observationsAsync(id)).IsEqualTo(2);
    await Assert.That(await _deadLetterAsync(id)).IsNull();
  }

  [Test]
  public async Task Inbox_ADifferentEmissionUnderASeenId_IsDeadLettered_AndTheRestOfTheDeliveryIsStoredAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _receiveAsync([_received(stream, id, FIRST_TYPE, 7)]);
    var neighbor = _received(stream, (Guid)TrackedGuid.New(), FIRST_TYPE, 1);

    await _receiveAsync([_received(stream, id, SECOND_TYPE, 8), neighbor]);

    var deadLetter = await _deadLetterAsync(id);
    await Assert.That(deadLetter).IsNotNull().Because("a delivery is never awaited; a refusal that raised would refuse every neighbor too");
    await Assert.That(deadLetter!.SourceTable).IsEqualTo("wh_inbox");
    await Assert.That(deadLetter.FailureReason).IsEqualTo((int)MessageFailureReason.DerivedIdCollision);
    await Assert.That(deadLetter.MessageType).IsEqualTo(SECOND_TYPE);
    await Assert.That(deadLetter.ErrorText).Contains(FIRST_TYPE);
    await Assert.That(await _inboxTypeAsync(id)).IsEqualTo(FIRST_TYPE);
    await Assert.That(await _inboxTypeAsync(neighbor.MessageId)).IsEqualTo(FIRST_TYPE);
  }

  [Test]
  public async Task Inbox_AFirstArrivalWithoutAFingerprint_IsDeduplicatedAsBeforeAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _receiveAsync([_received(stream, id, FIRST_TYPE, fingerprint: null)]);

    await _receiveAsync([_received(stream, id, SECOND_TYPE, 8)]);

    await Assert.That(await _observationsAsync(id)).IsEqualTo(2);
    await Assert.That(await _deadLetterAsync(id)).IsNull();
  }

  [Test]
  public async Task Inbox_ARedeliveryWithoutAFingerprint_IsDeduplicatedAsBeforeAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _receiveAsync([_received(stream, id, FIRST_TYPE, 7)]);

    await _receiveAsync([_received(stream, id, SECOND_TYPE, fingerprint: null)]);

    await Assert.That(await _deadLetterAsync(id)).IsNull();
  }

  // ===== the inbox's copy into the event store =====

  [Test]
  public async Task InboxChain_AReceivedEventCollidingWithAnEventWrittenHere_IsDeadLetteredAndCompleted_TheStoreUntouchedAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream, id, FIRST_TYPE, 7)]);
    var neighbor = _received(stream, (Guid)TrackedGuid.New(), FIRST_TYPE, 1);

    await _receiveAndCopyAsync(_received(stream, id, SECOND_TYPE, 8), neighbor);

    var deadLetter = await _deadLetterAsync(id);
    await Assert.That(deadLetter).IsNotNull();
    await Assert.That(deadLetter!.SourceTable).IsEqualTo("wh_inbox");
    await Assert.That(deadLetter.FailureReason).IsEqualTo((int)MessageFailureReason.DerivedIdCollision);
    await Assert.That(await _inboxRowIsCompletedAsync(id)).IsTrue().Because("a refused row is never dispatched as if it were stored");
    await Assert.That(await _eventTypesAsync(stream)).IsEquivalentTo([FIRST_TYPE, FIRST_TYPE])
      .Because("the event written here is kept, and the neighbor is copied as before");
  }

  [Test]
  public async Task InboxChain_AReceivedCopyOfAnEventAlreadyStored_WithTheSameFingerprint_IsStampedAsBeforeAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream, id, FIRST_TYPE, 7)]);

    await _receiveAndCopyAsync(_received(stream, id, FIRST_TYPE, 7));

    await Assert.That(await _deadLetterAsync(id)).IsNull();
    await Assert.That(await _inboxRowIsCompletedAsync(id)).IsFalse().Because("the copy is a duplicate; the row is still handled");
    await Assert.That(await _eventTypesAsync(stream)).IsEquivalentTo([FIRST_TYPE]);
  }

  [Test]
  public async Task InboxChain_AReceivedEvent_IsStoredWithItsFingerprintAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();

    await _receiveAndCopyAsync(_received(stream, id, FIRST_TYPE, 9));

    await Assert.That(await _storedFingerprintAsync(id)).IsEqualTo(9);
  }

  // ---------------------------------------------------------------------------------------------

  private static MessageEnvelope<JsonElement> _envelope(Guid id, int? fingerprint) => new() {
    MessageId = MessageId.From(id),
    Payload = JsonSerializer.SerializeToElement(new { probe = true }),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    DerivationFingerprint = fingerprint,
  };

  private static OutboxMessage _event(Guid stream, Guid id, string type, int? fingerprint, bool awaited = false) =>
    CreateTestOutboxMessage(id, TOPIC, stream, isEvent: true) with {
      MessageType = type,
      Envelope = _envelope(id, fingerprint),
      RaiseOnMixedStream = awaited,
    };

  private static InboxMessage _received(Guid stream, Guid id, string type, int? fingerprint) {
    var envelope = _envelope(id, fingerprint);
    return new InboxMessage {
      MessageId = id,
      HandlerName = "ProbeHandler",
      Envelope = envelope,
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
      MessageType = type,
      StreamId = stream,
      IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
    };
  }

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext dbContext) =>
    new(dbContext, JsonContextRegistry.CreateCombinedOptions());

  private async Task _storeAsync(OutboxMessage[] messages) {
    await using var dbContext = CreateDbContext();
    await _coordinator(dbContext).StoreOutboxMessagesAsync(messages, partitionCount: 10000);
  }

  private async Task _receiveAsync(InboxMessage[] messages) {
    await using var dbContext = CreateDbContext();
    await _coordinator(dbContext).StoreInboxMessagesAsync(messages, partitionCount: 100);
  }

  // Stores the rows in the inbox, leases them to one instance and runs the claim's emit chain over them.
  private async Task _receiveAndCopyAsync(params InboxMessage[] rows) {
    await _receiveAsync(rows);
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var instanceId = (Guid)TrackedGuid.New();
    await using (var lease = conn.CreateCommand()) {
      lease.CommandText = "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)";
      lease.Parameters.AddWithValue("inst", instanceId);
      lease.Parameters.AddWithValue("ids", rows.Select(r => r.MessageId).ToArray());
      if (await lease.ExecuteNonQueryAsync() != rows.Length) {
        throw new InvalidOperationException("the received rows were not all stored in the inbox; the probe proves nothing");
      }
    }
    await using var emit = conn.CreateCommand();
    emit.CommandText = "SELECT _emit_event_store_chain_for_inbox(@inst, NOW() + INTERVAL '5 minutes', NOW(), 4)";
    emit.Parameters.AddWithValue("inst", instanceId);
    _ = await emit.ExecuteScalarAsync();
  }

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext dbContext) {
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync();
    }
    return conn;
  }

  private async Task<object?> _scalarAsync(string sql, Guid id) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue(nameof(id), id);
    var value = await cmd.ExecuteScalarAsync();
    return value is DBNull ? null : value;
  }

  private async Task _deleteOutboxAsync(Guid id) =>
    _ = await _scalarAsync("WITH d AS (DELETE FROM wh_outbox WHERE message_id = @id RETURNING 1) SELECT count(*) FROM d", id);

  private async Task<string?> _outboxTypeAsync(Guid id) =>
    (string?)await _scalarAsync("SELECT message_type FROM wh_outbox WHERE message_id = @id", id);

  private async Task<string?> _inboxTypeAsync(Guid id) =>
    (string?)await _scalarAsync("SELECT message_type FROM wh_inbox WHERE message_id = @id", id);

  private async Task<int?> _storedFingerprintAsync(Guid id) =>
    (int?)await _scalarAsync("SELECT derivation_fingerprint FROM wh_event_store WHERE event_id = @id", id);

  private async Task<int?> _observationsAsync(Guid id) =>
    (int?)await _scalarAsync("SELECT observation_count FROM wh_message_deduplication WHERE message_id = @id", id);

  private async Task<bool> _inboxRowIsCompletedAsync(Guid id) =>
    (long)(await _scalarAsync("SELECT count(*) FROM wh_inbox_state WHERE message_id = @id AND processed_at IS NULL", id))! == 0L;

  private async Task<List<string>> _eventTypesAsync(Guid stream) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_type FROM wh_event_store WHERE stream_id = @stream ORDER BY version";
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    var types = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      types.Add(reader.GetString(0));
    }
    return types;
  }

  private sealed record DeadLetterRow(string SourceTable, int FailureReason, string ErrorText, string? MessageType);

  private async Task<DeadLetterRow?> _deadLetterAsync(Guid sourceId) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT source_table, failure_reason, error_text, message_type FROM wh_dead_letters WHERE source_id = @id";
    cmd.Parameters.AddWithValue("id", sourceId);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      return null;
    }
    return new DeadLetterRow(reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3));
  }
}
