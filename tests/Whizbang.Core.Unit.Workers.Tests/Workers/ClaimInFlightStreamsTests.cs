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
/// #3218: whether a claim offered nothing but streams that were in flight on the empty claim before it, which is a
/// stream coming back once its drain ended and not work a doorbell should have announced.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/ClaimInFlightStreams.cs</code-under-test>
public class ClaimInFlightStreamsTests {
  private static readonly Guid _outbox = TrackedGuid.New().Value;
  private static readonly Guid _inbox = TrackedGuid.New().Value;
  private static readonly Guid _perspective = TrackedGuid.New().Value;
  private static readonly ClaimInFlightStreams _inFlight = new([_outbox], [_inbox], [_perspective]);

  [Test]
  public async Task EveryStreamOfEveryQueueInFlight_OnlyReoffersAsync() =>
    await Assert.That(_inFlight.OnlyReoffers(_batch(outbox: [_outbox], inbox: [_inbox], perspective: [_perspective]))).IsTrue();

  [Test]
  public async Task MessageLevelOutboxWork_IsNotOnlyAReofferAsync() {
    var batch = _batch(perspective: [_perspective]) with { OutboxWork = [_outboxWork()] };

    await Assert.That(_inFlight.OnlyReoffers(batch)).IsFalse();
  }

  [Test]
  public async Task MessageLevelInboxWork_IsNotOnlyAReofferAsync() {
    var batch = _batch(perspective: [_perspective]) with { InboxWork = [InboxDispatchUnitHarness.Work()] };

    await Assert.That(_inFlight.OnlyReoffers(batch)).IsFalse();
  }

  [Test]
  public async Task AnOutboxStreamNotInFlight_IsNotOnlyAReofferAsync() =>
    await Assert.That(_inFlight.OnlyReoffers(_batch(outbox: [TrackedGuid.New().Value]))).IsFalse();

  [Test]
  public async Task AnInboxStreamNotInFlight_IsNotOnlyAReofferAsync() =>
    await Assert.That(_inFlight.OnlyReoffers(_batch(inbox: [_inbox, TrackedGuid.New().Value]))).IsFalse();

  [Test]
  public async Task APerspectiveStreamNotInFlight_IsNotOnlyAReofferAsync() =>
    await Assert.That(_inFlight.OnlyReoffers(_batch(perspective: [TrackedGuid.New().Value]))).IsFalse();

  [Test]
  public async Task AStreamInFlightOnAnotherQueueOnly_IsNotOnlyAReofferAsync() =>
    await Assert.That(_inFlight.OnlyReoffers(_batch(outbox: [_perspective]))).IsFalse()
      .Because("one stream id can name a stream in more than one queue; in flight on one says nothing of the other");

  [Test]
  public async Task AQueueWithNothingInFlight_ReofferingAStream_IsNotOnlyAReofferAsync() =>
    await Assert.That(default(ClaimInFlightStreams).OnlyReoffers(_batch(perspective: [_perspective]))).IsFalse();

  private static WorkBatch _batch(List<Guid>? outbox = null, List<Guid>? inbox = null, List<Guid>? perspective = null) => new() {
    OutboxWork = [],
    InboxWork = [],
    PerspectiveWork = [],
    OutboxStreamIds = outbox ?? [],
    InboxStreamIds = inbox ?? [],
    PerspectiveStreamIds = perspective ?? [],
  };

  private static OutboxWork _outboxWork() {
    var id = TrackedGuid.New().Value;
    return new OutboxWork {
      MessageId = id,
      StreamId = _outbox,
      Destination = "test-topic",
      MessageType = "TestMessage",
      EnvelopeType = "MessageEnvelope",
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonElement.Parse("{}"),
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
        Hops = [],
      },
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
    };
  }
}
