// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2871 on the Dapper driver: a delivery holding a message the SQL store refuses (a type name longer than its column)
/// fails as one statement, and the store's fallback finds that message and stores the rest.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/InboxStoreIsolation.cs</code-under-test>
public class DapperInboxStoreRefusalTests : PostgresTestBase {
  [Test]
  public async Task AMessageWhoseTypeNameIsTooLong_IsRefused_AndTheRestStoredAsync() {
    var stream = (Guid)TrackedGuid.New();
    var good1 = _received(stream, "Test.Deposited, Test");
    var bad = _received(stream, "Test." + new string('X', 600) + ", Test");
    var good2 = _received(stream, "Test.Withdrawn, Test");
    var coordinator = _build();

    var outcome = await InboxStoreIsolation.StoreAsync(
      async (messages, ct) => {
        await coordinator.StoreInboxMessagesAsync(messages, partitionCount: 100, ct);
        return [];
      },
      [good1, bad, good2],
      CancellationToken.None);

    await Assert.That(outcome.Refused.Select(r => r.Message.MessageId)).IsEquivalentTo([bad.MessageId]);
    await Assert.That(InboxStoreIsolation.IsElementRefusal(outcome.Refused[0].Error)).IsTrue()
      .Because("PostgreSQL's value-too-long error (SQLSTATE 22001) is about the message, not the database");
    await using var conn = new NpgsqlConnection(ConnectionString);
    var stored = (await conn.QueryAsync<Guid>(
      "SELECT message_id FROM wh_inbox WHERE message_id = ANY(@ids) ORDER BY arrival_position",
      new { ids = new[] { good1.MessageId, bad.MessageId, good2.MessageId } })).ToArray();
    await Assert.That(stored).IsEquivalentTo([good1.MessageId, good2.MessageId], CollectionOrdering.Matching);
  }

  private DapperWorkCoordinator _build() =>
    new(ConnectionString, new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default },
      NullLogger<DapperWorkCoordinator>.Instance);

  private static InboxMessage _received(Guid streamId, string type) {
    var messageId = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{\"k\":1}"), []);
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
}
