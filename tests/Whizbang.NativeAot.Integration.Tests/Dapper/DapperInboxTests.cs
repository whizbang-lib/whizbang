// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Postgres;
using Whizbang.NativeAot.Integration.Tests.Infrastructure;

namespace Whizbang.NativeAot.Integration.Tests.Dapper;

/// <summary>
/// The Dapper PostgreSQL driver's inbox under native AOT (#3136): received messages stored through its work coordinator,
/// counted as work for the receiving instance, and a redelivery read back as an observation. Each is a statement
/// Dapper.AOT generates, with a row, an array and a scalar crossing it.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
public class DapperInboxTests {
  private const int PARTITIONS = 2;

  [Test]
  public async Task ReceivedMessages_AreStoredAsWork_AndARedeliveryIsObservedAsync(CancellationToken cancellationToken) {
    await using var database = await NativePostgres.CreateDatabaseAsync(cancellationToken);
    // The schema, without a host: no background worker claims or drains what the test stores while it reads it back.
    await new PostgresSchemaInitializer(database.ConnectionString).InitializeSchemaAsync(cancellationToken);
    IWorkCoordinator coordinator = new DapperWorkCoordinator(database.ConnectionString, JsonContextRegistry.CreateCombinedOptions());
    var instance = Guid.CreateVersion7();
    var repeated = _message();

    var first = await coordinator.StoreInboxMessagesForInstanceAsync([repeated], PARTITIONS, instance, readObservations: true, cancellationToken);
    var second = await coordinator.StoreInboxMessagesForInstanceAsync([repeated, _message()], PARTITIONS, instance, readObservations: true, cancellationToken);

    await Assert.That(first.WorkForInstance).IsEqualTo(1);
    await Assert.That(first.Observations).IsEmpty();
    await Assert.That(second.WorkForInstance).IsEqualTo(1).Because("the redelivery is not new work; the fresh message is");
    await Assert.That(second.Observations.Count).IsEqualTo(1);
    await Assert.That(second.Observations[0].MessageId).IsEqualTo(repeated.MessageId);
  }

  private static InboxMessage _message() {
    var messageId = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{\"p\":1}"), []);
    return new InboxMessage {
      MessageId = messageId,
      HandlerName = "NativeInboxHandler",
      Envelope = envelope,
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Native.Received, Native]], Whizbang.Core",
      MessageType = "Native.Received, Native",
      StreamId = (Guid)TrackedGuid.New(),
      IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    };
  }
}
