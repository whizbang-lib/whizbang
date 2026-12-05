// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The inbox row of a received event carries the version its origin appended it at (#2800), so the store can place an
/// event that arrived before its origin stamped it. An older producer's event carries none, and neither does its row.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/ReceivedInboxMessageBuilder.cs</code-under-test>
public class ReceivedInboxMessageBuilderOriginVersionTests {
  private const string TYPE = "Orders.OrderShipped, Orders";

  private static InboxMessage _build(long? version) {
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("""{"orderId":"0b6e3c1d-2f4a-4e5b-8c7d-6a5b4c3d2e1f"}"""),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      SourceServiceId = Guid.Parse("8a1f6f7e-4a52-4c0e-9d5b-2f0d3c1b9a11"),
      SourceStreamVersion = version,
    };
    return ReceivedInboxMessageBuilder.Build(
      new ReceivedInboxMessageBuilder.ReceivedEnvelope(envelope, envelope, "MessageEnvelope`1[[" + TYPE + "]], Whizbang.Core", TYPE, IsEvent: false),
      priority: 150, guardSite: "test", eventMarkerResolver: null, ephemeralModeResolver: null);
  }

  [Test]
  public async Task AnEventPublishedBeforeItsStamp_KeepsItsOriginVersionOnItsRowAsync() {
    var row = _build(12);

    await Assert.That(row.SourceCommitSequence).IsEqualTo(0L).Because("precondition: it arrived without a commit sequence");
    await Assert.That(row.SourceStreamVersion).IsEqualTo(12L);
  }

  [Test]
  public async Task AnOlderProducersEvent_HasNoOriginVersionOnItsRowAsync() {
    await Assert.That(_build(null).SourceStreamVersion).IsNull();
  }
}
