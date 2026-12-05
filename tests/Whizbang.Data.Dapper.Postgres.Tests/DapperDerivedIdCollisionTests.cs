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

  private DapperWorkCoordinator _build() =>
    new(ConnectionString, new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default },
      NullLogger<DapperWorkCoordinator>.Instance);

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
