// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Policies;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Testing.Contracts;

/// <summary>
/// Test event with StreamId for stream ID inference.
/// </summary>
public record TestEvent : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required string Payload { get; init; }
}

/// <summary>
/// Contract tests for IEventStore interface.
/// All implementations of IEventStore must pass these tests.
/// </summary>
[Category("Messaging")]
public abstract class EventStoreContractTests {
  private const string EVENT_1_PAYLOAD = "event-1";
  private const string EVENT_2_PAYLOAD = "event-2";
  private const string EVENT_3_PAYLOAD = "event-3";

  /// <summary>
  /// Derived test classes must provide a factory method to create an IEventStore instance.
  /// </summary>
  protected abstract Task<IEventStore> CreateEventStoreAsync();

  [Test]
  public async Task AppendAsync_ShouldStoreEventAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();
    var envelope = _createTestEnvelope(streamId, EVENT_1_PAYLOAD);

    // Act
    await eventStore.AppendAsync(streamId, envelope);

    // Assert - Read back the event
    var events = new List<IMessageEnvelope>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId, fromSequence: 0)) {
      events.Add(evt);
    }
    await Assert.That(events).Count().IsEqualTo(1);
    await Assert.That(events[0].MessageId).IsEqualTo(envelope.MessageId);
  }

  [Test]
  public async Task AppendAsync_WithNullEnvelope_ShouldThrowAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();

    // Act & Assert - explicitly cast to MessageEnvelope<TestEvent> to disambiguate overload
    await Assert.That(() => eventStore.AppendAsync(streamId, (MessageEnvelope<TestEvent>)null!))
      .ThrowsExactly<ArgumentNullException>();
  }

  [Test]
  public async Task ReadAsync_FromEmptyStream_ShouldReturnEmptyAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();

    // Act + Assert - enumerate the reader directly. Accumulating into a list would put the
    // "add an event" statement in a loop body that an empty stream can never enter: code no
    // implementation of this contract can execute, and a red line in every derived suite.
    // Asking the enumerator for its first element says the same thing and can run.
    await using var reader = eventStore.ReadAsync<TestEvent>(streamId, fromSequence: 0).GetAsyncEnumerator();
    await Assert.That(await reader.MoveNextAsync()).IsFalse();
  }

  [Test]
  public async Task ReadAsync_ShouldReturnEventsInOrderAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();
    var envelope1 = _createTestEnvelope(streamId, EVENT_1_PAYLOAD);
    var envelope2 = _createTestEnvelope(streamId, EVENT_2_PAYLOAD);
    var envelope3 = _createTestEnvelope(streamId, EVENT_3_PAYLOAD);

    await eventStore.AppendAsync(streamId, envelope1);
    await eventStore.AppendAsync(streamId, envelope2);
    await eventStore.AppendAsync(streamId, envelope3);

    // Act
    var events = new List<IMessageEnvelope>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId, fromSequence: 0)) {
      events.Add(evt);
    }

    // Assert
    await Assert.That(events).Count().IsEqualTo(3);
    await Assert.That(events[0].MessageId).IsEqualTo(envelope1.MessageId);
    await Assert.That(events[1].MessageId).IsEqualTo(envelope2.MessageId);
    await Assert.That(events[2].MessageId).IsEqualTo(envelope3.MessageId);
  }

  [Test]
  public async Task ReadAsync_FromMiddle_ShouldReturnSubsetAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();
    await eventStore.AppendAsync(streamId, _createTestEnvelope(streamId, EVENT_1_PAYLOAD));
    await eventStore.AppendAsync(streamId, _createTestEnvelope(streamId, EVENT_2_PAYLOAD));
    var envelope3 = _createTestEnvelope(streamId, EVENT_3_PAYLOAD);
    await eventStore.AppendAsync(streamId, envelope3);

    // Act - Read from sequence 3 (third event; a new stream starts at 1, #1913)
    var events = new List<IMessageEnvelope>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId, fromSequence: 3)) {
      events.Add(evt);
    }

    // Assert
    await Assert.That(events).Count().IsEqualTo(1);
    await Assert.That(events[0].MessageId).IsEqualTo(envelope3.MessageId);
  }

  [Test]
  public async Task GetLastSequenceAsync_EmptyStream_ShouldReturnMinusOneAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();

    // Act
    var lastSequence = await eventStore.GetLastSequenceAsync(streamId);

    // Assert
    await Assert.That(lastSequence).IsEqualTo(-1);
  }

  [Test]
  public async Task GetLastSequenceAsync_AfterAppends_ShouldReturnCorrectSequenceAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();
    await eventStore.AppendAsync(streamId, _createTestEnvelope(streamId, EVENT_1_PAYLOAD));
    await eventStore.AppendAsync(streamId, _createTestEnvelope(streamId, EVENT_2_PAYLOAD));
    await eventStore.AppendAsync(streamId, _createTestEnvelope(streamId, EVENT_3_PAYLOAD));

    // Act
    var lastSequence = await eventStore.GetLastSequenceAsync(streamId);

    // Assert - Last sequence should be 3: a new stream is numbered 1, 2, 3 (#1913)
    await Assert.That(lastSequence).IsEqualTo(3);
  }

  /// <summary>
  /// A new stream starts at version 1 on every write path (#1913): a direct append numbers a stream as the outbox and
  /// inbox paths always have, so a stream's first event is at version 1 whichever path wrote it.
  /// </summary>
  [Test]
  public async Task AppendAsync_ANewStream_StartsAtVersionOneAsync() {
    var eventStore = await CreateEventStoreAsync();
    var streamId = (Guid)TrackedGuid.New();

    await eventStore.AppendAsync(streamId, _createTestEnvelope(streamId, EVENT_1_PAYLOAD));

    await Assert.That(await eventStore.GetLastSequenceAsync(streamId)).IsEqualTo(1)
      .Because("a new stream's first event is at version 1 on every write path (#1913)");
  }

  [Test]
  public async Task AppendAsync_DifferentStreams_ShouldBeIndependentAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId1 = Guid.NewGuid();
    var streamId2 = Guid.NewGuid();
    var envelope1 = _createTestEnvelope(streamId1, "stream-1-event");
    var envelope2 = _createTestEnvelope(streamId2, "stream-2-event");

    await eventStore.AppendAsync(streamId1, envelope1);
    await eventStore.AppendAsync(streamId2, envelope2);

    // Act
    var stream1Events = new List<IMessageEnvelope>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId1, fromSequence: 0)) {
      stream1Events.Add(evt);
    }

    var stream2Events = new List<IMessageEnvelope>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId2, fromSequence: 0)) {
      stream2Events.Add(evt);
    }

    // Assert
    await Assert.That(stream1Events).Count().IsEqualTo(1);
    await Assert.That(stream2Events).Count().IsEqualTo(1);
    await Assert.That(stream1Events[0].MessageId).IsEqualTo(envelope1.MessageId);
    await Assert.That(stream2Events[0].MessageId).IsEqualTo(envelope2.MessageId);
  }

  [Test]
  public virtual async Task AppendAsync_ConcurrentAppends_ShouldBeThreadSafeAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();
    var envelopes = Enumerable.Range(0, 10).Select(i => _createTestEnvelope(streamId, $"event-{i}")).ToList();

    // Act - Concurrent appends
    var tasks = envelopes.Select(env =>
      Task.Run(async () => await eventStore.AppendAsync(streamId, env)));
    await Task.WhenAll(tasks);

    // Assert
    var events = new List<IMessageEnvelope>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId, fromSequence: 0)) {
      events.Add(evt);
    }
    await Assert.That(events).Count().IsEqualTo(10);
  }

  // ========================================
  // EVENT ID BASED READ TESTS
  // ========================================

  [Test]
  public async Task ReadAsync_ByEventId_FromNull_ShouldReturnAllEventsAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();
    await eventStore.AppendAsync(streamId, _createTestEnvelope(streamId, EVENT_1_PAYLOAD));
    await eventStore.AppendAsync(streamId, _createTestEnvelope(streamId, EVENT_2_PAYLOAD));
    await eventStore.AppendAsync(streamId, _createTestEnvelope(streamId, EVENT_3_PAYLOAD));

    // Act - Read with null fromEventId
    var events = new List<IMessageEnvelope>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId, fromEventId: null)) {
      events.Add(evt);
    }

    // Assert
    await Assert.That(events).Count().IsEqualTo(3);
  }

  [Test]
  public async Task ReadAsync_ByEventId_FromSpecificEvent_ShouldReturnEventsAfterItAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();
    var envelope1 = _createTestEnvelope(streamId, EVENT_1_PAYLOAD);
    var envelope2 = _createTestEnvelope(streamId, EVENT_2_PAYLOAD);
    var envelope3 = _createTestEnvelope(streamId, EVENT_3_PAYLOAD);

    await eventStore.AppendAsync(streamId, envelope1);
    await eventStore.AppendAsync(streamId, envelope2);
    await eventStore.AppendAsync(streamId, envelope3);

    // Act - Read from after envelope1
    var events = new List<IMessageEnvelope>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId, fromEventId: envelope1.MessageId.Value)) {
      events.Add(evt);
    }

    // Assert - Should return events after envelope1
    await Assert.That(events).Count().IsGreaterThanOrEqualTo(1);
  }

  /// <summary>
  /// #2801: a stream is read in the order it was written, and "after an event" is after that event's place in it, never
  /// after its id. An id is identity: ids derived inside one cascade sort by a hash, so here every id sorts against the
  /// order the events were appended in.
  /// </summary>
  [Test]
  public async Task ReadAsync_ByEventId_ReadsTheStreamInTheOrderItWasWritten_WhateverTheIdsAsync() {
    var eventStore = await CreateEventStoreAsync();
    var streamId = (Guid)TrackedGuid.New();
    var ids = Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7()).OrderDescending().ToArray();
    var envelopes = ids.Select(id => _withId(_createTestEnvelope(streamId, EVENT_1_PAYLOAD), id)).ToArray();
    foreach (var envelope in envelopes) {
      await eventStore.AppendAsync(streamId, envelope);
    }

    var all = new List<Guid>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId, fromEventId: null)) {
      all.Add(evt.MessageId.Value);
    }
    var afterFirst = new List<Guid>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId, fromEventId: ids[0])) {
      afterFirst.Add(evt.MessageId.Value);
    }

    await Assert.That(string.Join(",", all)).IsEqualTo(string.Join(",", ids))
      .Because("the order the stream was written in; the ids sort the other way");
    await Assert.That(string.Join(",", afterFirst)).IsEqualTo(string.Join(",", ids[1..]))
      .Because("after the first event is the two written after it, though both ids sort below its own");
  }

  private static MessageEnvelope<TestEvent> _withId(MessageEnvelope<TestEvent> envelope, Guid id) => new() {
    MessageId = MessageId.From(id),
    Payload = envelope.Payload,
    Hops = envelope.Hops,
    DispatchContext = envelope.DispatchContext,
  };

  [Test]
  public async Task ReadAsync_ByEventId_EmptyStream_ShouldReturnEmptyAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();

    // Act + Assert - enumerate the reader directly. Accumulating into a list would put the
    // "add an event" statement in a loop body that an empty stream can never enter: code no
    // implementation of this contract can execute, and a red line in every derived suite.
    // Asking the enumerator for its first element says the same thing and can run.
    await using var reader = eventStore.ReadAsync<TestEvent>(streamId, fromEventId: null).GetAsyncEnumerator();
    await Assert.That(await reader.MoveNextAsync()).IsFalse();
  }

  // ========================================
  // POLYMORPHIC READ TESTS
  // ========================================

  [Test]
  public virtual async Task ReadPolymorphicAsync_ShouldReturnIEventEnvelopesAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();

    await eventStore.AppendAsync(streamId, _createTestEnvelope(streamId, EVENT_1_PAYLOAD));
    await eventStore.AppendAsync(streamId, _createTestEnvelope(streamId, EVENT_2_PAYLOAD));

    // Act
    var eventTypes = new List<Type> { typeof(TestEvent) };
    var events = new List<IMessageEnvelope>();
    await foreach (var evt in eventStore.ReadPolymorphicAsync(streamId, fromEventId: null, eventTypes)) {
      events.Add(evt);
    }

    // Assert
    await Assert.That(events).Count().IsEqualTo(2);
  }

  [Test]
  public virtual async Task ReadPolymorphicAsync_EmptyStream_ShouldReturnEmptyAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();

    var eventTypes = new List<Type> { typeof(TestEvent) };

    // Act + Assert - enumerate the reader directly. Accumulating into a list would put the
    // "add an event" statement in a loop body that an empty stream can never enter: code no
    // implementation of this contract can execute, and a red line in every derived suite.
    // Asking the enumerator for its first element says the same thing and can run.
    await using var reader = eventStore.ReadPolymorphicAsync(streamId, fromEventId: null, eventTypes).GetAsyncEnumerator();
    await Assert.That(await reader.MoveNextAsync()).IsFalse();
  }

  // ========================================
  // GET EVENTS BETWEEN TESTS
  // ========================================

  [Test]
  public virtual async Task GetEventsBetweenAsync_ShouldReturnEventsInRangeAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();
    var envelope1 = _createTestEnvelope(streamId, EVENT_1_PAYLOAD);
    var envelope2 = _createTestEnvelope(streamId, EVENT_2_PAYLOAD);
    var envelope3 = _createTestEnvelope(streamId, EVENT_3_PAYLOAD);

    await eventStore.AppendAsync(streamId, envelope1);
    await eventStore.AppendAsync(streamId, envelope2);
    await eventStore.AppendAsync(streamId, envelope3);

    // Act - Get events up to envelope2
    var events = await eventStore.GetEventsBetweenAsync<TestEvent>(
      streamId,
      afterEventId: null,
      upToEventId: envelope2.MessageId.Value);

    // Assert - Should return events up to and including envelope2
    await Assert.That(events).Count().IsGreaterThanOrEqualTo(1);
  }

  [Test]
  public virtual async Task GetEventsBetweenAsync_EmptyStream_ShouldReturnEmptyListAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();

    // Act
    var events = await eventStore.GetEventsBetweenAsync<TestEvent>(
      streamId,
      afterEventId: null,
      upToEventId: Guid.NewGuid());

    // Assert
    await Assert.That(events).Count().IsEqualTo(0);
  }

  [Test]
  public virtual async Task GetEventsBetweenPolymorphicAsync_ShouldReturnIEventEnvelopesAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();
    var envelope1 = _createTestEnvelope(streamId, EVENT_1_PAYLOAD);
    var envelope2 = _createTestEnvelope(streamId, EVENT_2_PAYLOAD);

    await eventStore.AppendAsync(streamId, envelope1);
    await eventStore.AppendAsync(streamId, envelope2);

    // Act
    var eventTypes = new List<Type> { typeof(TestEvent) };
    var events = await eventStore.GetEventsBetweenPolymorphicAsync(
      streamId,
      afterEventId: null,
      upToEventId: envelope2.MessageId.Value,
      eventTypes);

    // Assert
    await Assert.That(events).Count().IsGreaterThanOrEqualTo(1);
  }

  [Test]
  public virtual async Task GetEventsBetweenPolymorphicAsync_EmptyStream_ShouldReturnEmptyListAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();

    // Act
    var eventTypes = new List<Type> { typeof(TestEvent) };
    var events = await eventStore.GetEventsBetweenPolymorphicAsync(
      streamId,
      afterEventId: null,
      upToEventId: Guid.NewGuid(),
      eventTypes);

    // Assert
    await Assert.That(events).Count().IsEqualTo(0);
  }

  [Test]
  public virtual async Task GetEventsBetweenPolymorphicAsync_WithNullEventTypes_ShouldThrowAsync() {
    // Arrange
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.NewGuid();

    // Act & Assert
    await Assert.That(async () => await eventStore.GetEventsBetweenPolymorphicAsync(
      streamId,
      afterEventId: null,
      upToEventId: Guid.NewGuid(),
      eventTypes: null!))
      .ThrowsExactly<ArgumentNullException>();
  }

  /// <summary>
  /// Helper method to create a test message envelope with TestEvent payload.
  /// </summary>
  private static MessageEnvelope<TestEvent> _createTestEnvelope(Guid aggregateId, string payload) {
    var envelope = new MessageEnvelope<TestEvent> {
      MessageId = MessageId.New(),
      Payload = new TestEvent {
        StreamId = aggregateId,
        Payload = payload
      },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Add the first hop (dispatch hop)
    envelope.AddHop(new MessageHop {
      Type = HopType.Current,
      ServiceInstance = new ServiceInstanceInfo {
        ServiceName = "EventStoreContractTests",
        InstanceId = Guid.NewGuid(),
        HostName = "test-host",
        ProcessId = 12345
      }
    });

    return envelope;
  }
}
