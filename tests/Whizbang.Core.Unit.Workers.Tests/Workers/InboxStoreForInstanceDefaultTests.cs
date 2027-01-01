// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A coordinator that does not count claimable work stores as before and reports that it cannot say (#2958), so the
/// transport consumer still wakes its claim loop for every delivery it stores.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/IWorkCoordinator.cs</code-under-test>
[Category("Workers")]
public class InboxStoreForInstanceDefaultTests {
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task TheDefault_StoresAsBefore_AndCannotSayWhetherItMadeWorkAsync(bool readObservations) {
    var coordinator = new NoOpWorkCoordinator();
    var message = _message();

    var report = await ((IWorkCoordinator)coordinator).StoreInboxMessagesForInstanceAsync(
      [message], partitionCount: 2, instanceId: Guid.CreateVersion7(), readObservations);

    await Assert.That(coordinator.StoredMessages.Select(m => m.MessageId)).IsEquivalentTo([message.MessageId]);
    await Assert.That(report.WorkForInstance).IsNull().Because("null is read as work, so the claim loop wakes as before");
    await Assert.That(report.Observations).IsEmpty();
  }

  private static InboxMessage _message() {
    var messageId = (Guid)TrackedGuid.New();
    return new InboxMessage {
      MessageId = messageId,
      HandlerName = "Handler",
      Envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{}"), []),
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.X, Test]], Whizbang.Core",
      MessageType = "Test.X, Test",
      StreamId = (Guid)TrackedGuid.New(),
      IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    };
  }
}
