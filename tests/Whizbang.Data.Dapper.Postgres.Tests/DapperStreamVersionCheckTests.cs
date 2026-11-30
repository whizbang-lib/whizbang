// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Policies;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Dapper.Postgres.Tests.Generated;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Optimistic concurrency on appends through the Dapper driver (#2659): the coordinator sends the version an awaited
/// event's unit of work read, and turns the store's refusal into <see cref="StreamVersionConflictException"/>, as the EF
/// Core driver does.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
/// <docs>fundamentals/event-store/optimistic-concurrency</docs>
public class DapperStreamVersionCheckTests : PostgresTestBase {
  [Test]
  public async Task StoreOutboxMessagesAsync_AnAwaitedEventNamingTheHeadItRead_IsStoredAsync() {
    var stream = (Guid)TrackedGuid.New();
    await _build().StoreOutboxMessagesAsync([_event(stream)], partitionCount: 10000);
    var checkedEvent = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 1 };

    await _build().StoreOutboxMessagesAsync([checkedEvent], partitionCount: 10000);

    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L, 2L]);
  }

  [Test]
  public async Task StoreOutboxMessagesAsync_AnAwaitedEventNamingAnOlderVersion_ThrowsAndStoresNothingAsync() {
    var stream = (Guid)TrackedGuid.New();
    await _build().StoreOutboxMessagesAsync([_event(stream), _event(stream)], partitionCount: 10000);
    var stale = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 1 };

    var thrown = await Assert.That(async () => await _build().StoreOutboxMessagesAsync([stale], partitionCount: 10000))
      .Throws<StreamVersionConflictException>();

    await Assert.That(thrown!.StreamId).IsEqualTo(stream);
    await Assert.That(thrown.ExpectedVersion).IsEqualTo(1L);
    await Assert.That(thrown.ActualVersion).IsEqualTo(2L);
    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L, 2L]);
  }

  [Test]
  public async Task StoreOutboxMessagesAsync_TwoWritesNamingTheSameVersion_ExactlyOneIsStoredAsync() {
    var stream = (Guid)TrackedGuid.New();
    await _build().StoreOutboxMessagesAsync([_event(stream)], partitionCount: 10000);
    var first = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 1 };
    var second = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 1 };

    var outcomes = await Task.WhenAll(_outcomeAsync(first), _outcomeAsync(second));

    await Assert.That(outcomes.Count(o => o is null)).IsEqualTo(1);
    await Assert.That(outcomes.Count(o => o is StreamVersionConflictException)).IsEqualTo(1);
    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L, 2L]);
  }

  [Test]
  public async Task StoreOutboxMessagesAsync_AStreamOnlyItsLedgerRowRecords_ReadThenAppended_IsStoredAsync() {
    var stream = (Guid)TrackedGuid.New();
    await _ledgerOnlyAsync(stream, lastVersion: 5);
    IEventStore events = _eventStore();
    var head = await events.GetStreamHeadAsync(stream);
    var checkedEvent = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = head };

    await _build().StoreOutboxMessagesAsync([checkedEvent], partitionCount: 10000);

    await Assert.That(head).IsEqualTo(0L);
    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L]);
  }

  [Test]
  public async Task StoreOutboxMessagesAsync_AStreamOnlyItsLedgerRowRecords_AStaleReadOfIt_StillConflictsAsync() {
    var stream = (Guid)TrackedGuid.New();
    await _ledgerOnlyAsync(stream, lastVersion: 5);
    IEventStore events = _eventStore();
    var head = await events.GetStreamHeadAsync(stream);
    await _build().StoreOutboxMessagesAsync([_event(stream)], partitionCount: 10000);
    var stale = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = head };

    var thrown = await Assert.That(async () => await _build().StoreOutboxMessagesAsync([stale], partitionCount: 10000))
      .Throws<StreamVersionConflictException>();

    await Assert.That(thrown!.ExpectedVersion).IsEqualTo(0L);
    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L]);
  }

  private DapperPostgresEventStore _eventStore() {
    var jsonOptions = JsonOptionsHelper.CreateOptions();
    return new DapperPostgresEventStore(
      ConnectionFactory,
      Executor,
      jsonOptions,
      new EventEnvelopeJsonbAdapter(jsonOptions),
      new JsonbSizeValidator(NullLogger<JsonbSizeValidator>.Instance),
      new PolicyEngine(),
      null,
      NullLogger<DapperPostgresEventStore>.Instance);
  }

  private async Task _ledgerOnlyAsync(Guid stream, long lastVersion) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.ExecuteAsync("""
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state)
      VALUES (@stream, 'Test.Account', NOW(), date_trunc('hour', NOW()), @lastVersion, 'Active')
      """, new { stream, lastVersion });
  }

  private DapperWorkCoordinator _build() =>
    new(ConnectionString, new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default },
      NullLogger<DapperWorkCoordinator>.Instance);

  private async Task<Exception?> _outcomeAsync(OutboxMessage message) {
    try {
      await _build().StoreOutboxMessagesAsync([message], partitionCount: 10000);
      return null;
    } catch (StreamVersionConflictException conflict) {
      return conflict;
    }
  }

  private async Task<List<long>> _versionsAsync(Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    var versions = await conn.QueryAsync<long>(
      "SELECT version::bigint FROM wh_event_store WHERE stream_id = @stream ORDER BY version", new { stream });
    return [.. versions];
  }

  private static OutboxMessage _event(Guid streamId) {
    var messageId = (Guid)TrackedGuid.New();
    return new OutboxMessage {
      MessageId = messageId,
      Destination = "version-topic",
      Envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{\"k\":1}"), []),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.Deposited, Test]], Whizbang.Core",
      MessageType = "Test.Deposited, Test",
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
      StreamId = streamId,
      IsEvent = true,
    };
  }
}
