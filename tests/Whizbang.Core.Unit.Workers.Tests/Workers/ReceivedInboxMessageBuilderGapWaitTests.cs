// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The inbox row of a received order-critical event says what it waits for (#1627): the producer's predecessor and the
/// longest the event may wait for it, decided on receive by <see cref="SequenceGapWaitPolicy"/>. The row of an event
/// whose predecessor this service does not consume, of the normal flow, or of an older producer waits for nothing.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/ReceivedInboxMessageBuilder.cs</code-under-test>
public class ReceivedInboxMessageBuilderGapWaitTests {
  private const string CONSUMED = "Orders.OrderCreated, Orders";
  private const string HELD = "Orders.OrderShipped, Orders";

  private sealed class Catalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [];
  }

  private sealed class Consumers : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) => messageType == CONSUMED;
  }

  private static readonly SequenceGapWaitPolicy _policy = new(new WhizbangCoreOptions(), new Catalog(), new Consumers());

  private static InboxMessage _build(long? predecessor, string? predecessorType, SequenceGapWaitPolicy? policy) {
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("""{"orderId":"0b6e3c1d-2f4a-4e5b-8c7d-6a5b4c3d2e1f"}"""),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      SourceServiceId = Guid.Parse("8a1f6f7e-4a52-4c0e-9d5b-2f0d3c1b9a11"),
      SourceCommitSequence = 42,
      PredecessorCommitSequence = predecessor,
      PredecessorType = predecessorType,
    };
    return ReceivedInboxMessageBuilder.Build(
      new ReceivedInboxMessageBuilder.ReceivedEnvelope(envelope, envelope, "MessageEnvelope`1[[" + HELD + "]], Whizbang.Core", HELD, IsEvent: false),
      priority: 150, guardSite: "test", eventMarkerResolver: null, ephemeralModeResolver: null, gapWait: policy);
  }

  [Test]
  public async Task AConsumedPredecessor_IsWaitedFor_ForTheGapWaitAsync() {
    var row = _build(41, CONSUMED, _policy);

    await Assert.That(row.PredecessorCommitSequence).IsEqualTo(41L);
    await Assert.That(row.PredecessorWaitMilliseconds).IsEqualTo(30_000);
  }

  [Test]
  public async Task APredecessorThisServiceDoesNotConsume_TheNormalFlow_AndNoPolicy_WaitForNothingAsync() {
    foreach (var row in new[] {
      _build(41, "Billing.InvoiceDrafted, Billing", _policy),
      _build(null, null, _policy),
      _build(41, CONSUMED, null),
    }) {
      await Assert.That(row.PredecessorCommitSequence).IsNull();
      await Assert.That(row.PredecessorWaitMilliseconds).IsNull();
    }
  }
}
