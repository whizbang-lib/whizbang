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

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The reads a handling carries end with it (#2944): work a receptor started that outlives the handling, or a unit of
/// work nested in one that already released its writes, never names a stream version the ended handling read. These
/// tests run that work on another flow of control, so they are Component tests; the single-flow ones stay in
/// <c>StreamReadsTests</c>.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/StreamReads.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/DispatchOutboxCollector.cs</code-under-test>
/// <docs>fundamentals/event-store/optimistic-concurrency#how-the-version-travels</docs>
public class StreamReadsComponentTests {
  private static readonly Guid _stream = TrackedGuid.New().Value;

  [Test]
  public async Task Stamped_InWorkThatOutlivedTheHandling_NamesNoVersionTheHandlingReadAsync(CancellationToken cancellationToken) {
    // #2944: work a receptor started carries the handling's reads after the handling ended; a write it makes later is
    // not the handling's first event on the stream, so it must not expect the version the handling read.
    var handlingEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var reads = StreamReads.Begin();
    StreamReads.Current!.Observe(_stream, 4);
    var detached = Task.Run(async () => {
      await handlingEnded.Task;
      return StreamReads.Stamped(_event(_stream));
    }, CancellationToken.None);
    reads.Dispose();
    handlingEnded.SetResult();

    var stamped = await detached.WaitAsync(cancellationToken);

    await Assert.That(stamped.ExpectedStreamVersion).IsNull();
  }

  [Test]
  public async Task Current_InWorkThatOutlivedTheHandling_IsNoneAndBeginOpensItsOwnAsync(CancellationToken cancellationToken) {
    var handlingEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var reads = StreamReads.Begin();
    var ended = StreamReads.Current;
    var detached = Task.Run(async () => {
      await handlingEnded.Task;
      var current = StreamReads.Current;
      using (StreamReads.Begin()) {
        return (Current: current, Opened: StreamReads.Current);
      }
    }, CancellationToken.None);
    reads.Dispose();
    handlingEnded.SetResult();

    var (current, opened) = await detached.WaitAsync(cancellationToken);

    await Assert.That(current).IsNull().Because("the handling is over, so nothing carries a read to an append");
    await Assert.That(opened).IsNotNull();
    await Assert.That(opened).IsNotSameReferenceAs(ended).Because("a handling in that work opens its own reads, never joins the ended ones");
  }

  [Test]
  public async Task Observe_InAUnitNestedInAReleasedOne_NamesTheOpenUnitsEventNotTheReleasedOneAsync(CancellationToken cancellationToken) {
    // #2944: the released unit's event was already written; only what the open work still holds can name the read
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var nestedOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var outer = DispatchOutboxCollector.BeginCollecting();
    outer.Collector.Add(_event(_stream));
    DispatchOutboxCollector? nestedCollector = null;
    var detached = Task.Run(async () => {
      using var reads = StreamReads.Begin();
      using var nested = DispatchOutboxCollector.BeginCollecting();
      nestedCollector = nested.Collector;
      nested.Collector.Add(_event(_stream));
      nestedOpen.SetResult();
      await released.Task;
      StreamReads.Current!.Observe(_stream, 4);
    }, CancellationToken.None);
    await nestedOpen.Task.WaitAsync(cancellationToken);
    outer.Dispose();
    released.SetResult();
    await detached.WaitAsync(cancellationToken);

    await Assert.That(outer.Collector.Collected[0].ExpectedStreamVersion).IsNull();
    await Assert.That(nestedCollector!.Collected[0].ExpectedStreamVersion).IsEqualTo(4L);
  }


  private static OutboxMessage _event(Guid streamId) => new() {
    MessageId = (Guid)TrackedGuid.New(),
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[TestApp.E, TestApp]], Whizbang.Core",
    MessageType = "TestApp.E, TestApp",
    StreamId = streamId,
    IsEvent = true,
  };
}
