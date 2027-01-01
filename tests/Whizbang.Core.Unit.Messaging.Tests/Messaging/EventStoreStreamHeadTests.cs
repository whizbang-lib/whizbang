// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// <see cref="IEventStore.GetStreamHeadAsync"/> (#2659): the head an append's optimistic-concurrency check reads. A store
/// with no such check answers its last sequence, and 0 for an empty stream; a decorator forwards it to the store it wraps,
/// so a store that reads the head its check reads is never bypassed.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/IEventStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ForwardingEventStoreDecorator.cs</code-under-test>
/// <docs>fundamentals/event-store/optimistic-concurrency#the-head</docs>
public class EventStoreStreamHeadTests {
  [Test]
  public async Task GetStreamHeadAsync_ByDefault_IsTheLastSequence_AndZeroForAnEmptyStreamAsync() {
    IEventStore store = new InMemoryEventStore();
    var stream = TrackedGuid.New().Value;

    var empty = await store.GetStreamHeadAsync(stream);
    await store.AppendAsync(stream, _envelope());
    await store.AppendAsync(stream, _envelope());
    var last = await store.GetLastSequenceAsync(stream);

    await Assert.That(empty).IsEqualTo(0L).Because("the -1 an empty stream's last sequence answers is not a version");
    await Assert.That(await store.GetStreamHeadAsync(stream)).IsEqualTo(last);
  }

  [Test]
  public async Task GetStreamHeadAsync_ThroughADecorator_IsTheWrappedStoresHeadAsync() {
    IEventStore decorated = new PassThrough(new FixedHead(42));

    await Assert.That(await decorated.GetStreamHeadAsync(TrackedGuid.New().Value)).IsEqualTo(42L);
  }

  private static MessageEnvelope<string> _envelope() => new() {
    MessageId = MessageId.New(),
    Payload = "e",
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
  };

  private sealed class PassThrough(IEventStore inner) : ForwardingEventStoreDecorator(inner);

  private sealed class FixedHead(long head) : ForwardingEventStoreDecorator(new InMemoryEventStore()) {
    public override Task<long> GetStreamHeadAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      Task.FromResult(head);
  }
}
