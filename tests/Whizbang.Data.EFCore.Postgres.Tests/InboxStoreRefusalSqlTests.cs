// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2871 on the EF Core driver: a delivery holding a message the SQL store refuses (a type name longer than its column)
/// fails as one statement with a data-exception SQLSTATE in the chain, which is what the consumer's fallback reads.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class InboxStoreRefusalSqlTests : EFCoreTestBase {
  private const string ENVELOPE_TYPE = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.Deposited, Test]], Whizbang.Core";

  [Test]
  public async Task AMessageWhoseTypeNameIsTooLong_FailsTheWholeCall_WithADataExceptionInTheChainAsync() {
    var stream = (Guid)TrackedGuid.New();
    var good1 = _received(stream, "Test.Deposited, Test");
    var bad = _received(stream, "Test." + new string('X', 600) + ", Test");
    var good2 = _received(stream, "Test.Withdrawn, Test");
    await using var context = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions());

    Exception? failure = null;
    try {
      await coordinator.StoreInboxMessagesAsync([good1, bad, good2], partitionCount: 100);
    } catch (Exception ex) {
      failure = ex;
    }

    // What the consumer's fallback (InboxStoreIsolation) relies on from this driver: the refusal is a SQLSTATE of the
    // data exception class somewhere in the chain, so it is told from a transient or a schema failure, and the call is
    // all or nothing, so the store of the delivery's other messages is left to the fallback.
    await Assert.That(failure).IsNotNull();
    var states = new List<string?>();
    for (var e = failure; e is not null; e = e.InnerException) {
      if (e is System.Data.Common.DbException db) {
        states.Add(db.SqlState);
      }
    }
    await Assert.That(states).Contains("22001");
    await Assert.That(await _countAsync(good1.MessageId, good2.MessageId, bad.MessageId)).IsEqualTo(0L);

    // The same driver stores the other messages once the refused one is left out.
    await coordinator.StoreInboxMessagesAsync([good1, good2], partitionCount: 100);
    await Assert.That(await _countAsync(good1.MessageId, good2.MessageId)).IsEqualTo(2L);
  }

  private async Task<long> _countAsync(params Guid[] ids) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM wh_inbox WHERE message_id = ANY(@ids)";
    command.Parameters.AddWithValue(nameof(ids), ids);
    return (long)(await command.ExecuteScalarAsync())!;
  }

  private static InboxMessage _received(Guid streamId, string type) {
    var messageId = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{\"k\":1}"), []);
    return new InboxMessage {
      MessageId = messageId,
      HandlerName = "ProbeHandler",
      Envelope = envelope,
      EnvelopeType = ENVELOPE_TYPE,
      MessageType = type,
      StreamId = streamId,
      IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
    };
  }
}
