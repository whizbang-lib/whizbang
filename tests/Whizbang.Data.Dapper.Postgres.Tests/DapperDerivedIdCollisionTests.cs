// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Postgres.Tests.Generated;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// A derived id that collides through the Dapper driver (#2832): the coordinator sends each copy's derivation fingerprint
/// inside its envelope, and turns the store's refusal of an awaited write into <see cref="DerivedIdCollisionException"/>,
/// as the EF Core driver does. A retry with the same fingerprint stays a silent no-op.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
public class DapperDerivedIdCollisionTests : PostgresTestBase {
  [Test]
  public async Task StoreOutboxMessagesAsync_AnAwaitedCollision_ThrowsNamingBothEmissionsAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _build().StoreOutboxMessagesAsync([_event(stream, id, "Test.Deposited, Test", 7)], partitionCount: 10000);

    var thrown = await Assert.That(async () => await _build().StoreOutboxMessagesAsync(
      [_event(stream, id, "Test.Withdrawn, Test", 8) with { RaiseOnMixedStream = true }], partitionCount: 10000))
      .Throws<DerivedIdCollisionException>();

    await Assert.That(thrown!.MessageId).IsEqualTo(id);
    await Assert.That(thrown.StoredFingerprint).IsEqualTo(7);
    await Assert.That(thrown.RefusedFingerprint).IsEqualTo(8);
  }

  [Test]
  public async Task StoreOutboxMessagesAsync_ARetryWithTheSameFingerprint_IsASilentNoOpAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _build().StoreOutboxMessagesAsync([_event(stream, id, "Test.Deposited, Test", 7)], partitionCount: 10000);

    await _build().StoreOutboxMessagesAsync(
      [_event(stream, id, "Test.Deposited, Test", 7) with { RaiseOnMixedStream = true }], partitionCount: 10000);

    await using var conn = new NpgsqlConnection(ConnectionString);
    var fingerprint = await conn.ExecuteScalarAsync<int?>(
      "SELECT derivation_fingerprint FROM wh_event_store WHERE event_id = @id", new { id });
    await Assert.That(fingerprint).IsEqualTo(7).Because("the Dapper driver's envelope carries the fingerprint to the store");
  }

  [Test]
  public async Task StoreOutboxMessagesAsync_ABackgroundCollision_IsCountedOnceAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _build().StoreOutboxMessagesAsync([_event(stream, id, "Test.Deposited, Test", 7)], partitionCount: 10000);
    var metrics = _metrics();
    using var collisions = new CollisionObserver(metrics);

    await _build(metrics).StoreOutboxMessagesAsync([_event(stream, id, "Test.Withdrawn, Test", 8)], partitionCount: 10000);

    await Assert.That(collisions.ByStore()).IsEquivalentTo(new[] { ("outbox", 1L) });
  }

  [Test]
  public async Task StoreInboxMessagesAsync_ACollidingDelivery_IsCountedOnceAsync() {
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _build().StoreInboxMessagesAsync([_received(stream, id, "Test.Deposited, Test", 7)], partitionCount: 100);
    var metrics = _metrics();
    using var collisions = new CollisionObserver(metrics);

    await _build(metrics).StoreInboxMessagesAsync([_received(stream, id, "Test.Withdrawn, Test", 8)], partitionCount: 100);
    _ = await _build(metrics).StoreInboxMessagesWithObservationsAsync([_received(stream, id, "Test.Withdrawn, Test", 9)], partitionCount: 100);

    await Assert.That(collisions.ByStore()).IsEquivalentTo(new[] { ("inbox", 2L) });
  }

  [Test]
  public async Task ClaimWorkAsync_TheInboxCopyRefusingACollision_IsCountedOnceAsync() {
    // The inbox's copy into the event store runs inside the claim; its refusal reaches the claiming caller as a notice.
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    await _build().StoreOutboxMessagesAsync([_event(stream, id, "Test.Deposited, Test", 7)], partitionCount: 10000);
    await _build().StoreInboxMessagesAsync([_received(stream, id, "Test.Withdrawn, Test", 8)], partitionCount: 100);
    var instance = (Guid)TrackedGuid.New();
    await using (var connection = new NpgsqlConnection(ConnectionString)) {
      // Published: this coordinator's claim hands over perspective streams only, so no outbox or inbox row may be left to it.
      await connection.ExecuteAsync("DELETE FROM wh_outbox WHERE message_id = @id", new { id });
      await connection.ExecuteAsync(
        "INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata) "
        + "VALUES (@instance, 'test', 'test-host', 1, NOW(), NOW(), '{}'::jsonb)", new { instance });
    }
    var metrics = _metrics();
    using var collisions = new CollisionObserver(metrics);

    _ = await _build(metrics).ClaimWorkAsync(new ClaimWorkRequest(instance, "test", "test-host", 1, MaxStreams: 1000));

    await Assert.That(collisions.ByStore()).IsEquivalentTo(new[] { ("inbox_event_store", 1L) });
  }

  private static WorkCoordinatorMetrics _metrics() => new(new WhizbangMetrics(
    meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

  private static InboxMessage _received(Guid streamId, Guid messageId, string type, int fingerprint) {
    var envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{\"k\":1}"), []) {
      DerivationFingerprint = fingerprint,
    };
    return new InboxMessage {
      MessageId = messageId,
      HandlerName = "ProbeHandler",
      Envelope = envelope,
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.Deposited, Test]], Whizbang.Core",
      MessageType = type,
      StreamId = streamId,
      IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
    };
  }

  /// <summary>Reads the collision counter's running totals per store.</summary>
  private sealed class CollisionObserver : IDisposable {
    private readonly MeterListener _listener = new();
    private readonly List<(long Value, string? Store)> _cells = [];

    public CollisionObserver(WorkCoordinatorMetrics metrics) {
      _listener.InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter, metrics.DerivedIdCollisions.Meter) && instrument.Name == "whizbang.derived_ids.collisions") {
          l.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
        string? store = null;
        foreach (var tag in tags) {
          if (tag.Key == WorkCoordinatorMetrics.STORE_TAG) {
            store = tag.Value as string;
          }
        }
        lock (_cells) { _cells.Add((value, store)); }
      });
      _listener.Start();
    }

    public List<(string, long)> ByStore() {
      lock (_cells) { _cells.Clear(); }
      _listener.RecordObservableInstruments();
      lock (_cells) { return [.. _cells.Where(c => c.Value > 0).Select(c => (c.Store ?? "", c.Value))]; }
    }

    public void Dispose() => _listener.Dispose();
  }

  private DapperWorkCoordinator _build() =>
    new(ConnectionString, new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default },
      NullLogger<DapperWorkCoordinator>.Instance);

  private DapperWorkCoordinator _build(WorkCoordinatorMetrics metrics) =>
    new(ConnectionString, new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default },
      NullLogger<DapperWorkCoordinator>.Instance, metrics: metrics);

  private static OutboxMessage _event(Guid streamId, Guid messageId, string type, int fingerprint) => new() {
    MessageId = messageId,
    Destination = "collision-topic",
    Envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{\"k\":1}"), []) {
      DerivationFingerprint = fingerprint,
    },
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.Deposited, Test]], Whizbang.Core",
    MessageType = type,
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    StreamId = streamId,
    IsEvent = true,
  };
}
