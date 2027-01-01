// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Sample event for testing event store functionality.
/// </summary>
public record OrderCreatedEvent : IEvent {
  [StreamId]
  public required Guid OrderId { get; init; }
  public required string CustomerName { get; init; }
}

/// <summary>
/// Second sample event for testing polymorphic event loading.
/// </summary>
public record OrderShippedEvent : IEvent {
  [StreamId]
  public required Guid OrderId { get; init; }
  public required string TrackingNumber { get; init; }
}

/// <summary>
/// Tests for EFCoreEventStore.
/// Verifies append-only event storage with stream-based organization and sequence numbers.
/// Uses PostgreSQL Testcontainers for real database testing with JsonDocument support.
/// Target: 100% branch coverage.
/// </summary>
[Category("Shard5")]
public class EFCoreEventStoreTests : EFCoreTestBase {
  [Test]
  public async Task AppendAsync_WithValidEnvelope_AppendsEventToStreamAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var envelope = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent {
        OrderId = Guid.NewGuid(),
        CustomerName = "John Doe"
      },
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          Timestamp = DateTime.UtcNow,
          ServiceInstance = new ServiceInstanceInfo {
            InstanceId = Guid.NewGuid(),
            ServiceName = "test-service",
            HostName = "test-host",
            ProcessId = 123
          }
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    await eventStore.AppendAsync(streamId, envelope);

    // Assert
    var events = await context.Set<EventStoreRecord>().ToListAsync();
    await Assert.That(events).Count().IsEqualTo(1);
    await Assert.That(events[0].StreamId).IsEqualTo(streamId);
  }

  [Test]
  public async Task AppendAsync_WithMultipleEvents_AssignsSequentialSequenceNumbersAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();

    // Act - Append three events
    for (int i = 0; i < 3; i++) {
      var envelope = new MessageEnvelope<OrderCreatedEvent> {
        MessageId = MessageId.New(),
        Payload = new OrderCreatedEvent {
          OrderId = Guid.NewGuid(),
          CustomerName = $"Customer {i}"
        },
        Hops = [
          new MessageHop {
            Type = HopType.Current,
            Timestamp = DateTime.UtcNow,
            ServiceInstance = new ServiceInstanceInfo {
              InstanceId = Guid.NewGuid(),
              ServiceName = "test-service",
              HostName = "test-host",
              ProcessId = 123
            }
          }
        ],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      await eventStore.AppendAsync(streamId, envelope);
    }

    // Assert
    var events = await context.Set<EventStoreRecord>()
      .Where(e => e.StreamId == streamId)
      .OrderBy(e => e.Version)
      .ToListAsync();

    await Assert.That(events).Count().IsEqualTo(3);
    // A new stream starts at version 1 on every write path (#1913).
    await Assert.That(events[0].Version).IsEqualTo(1);
    await Assert.That(events[1].Version).IsEqualTo(2);
    await Assert.That(events[2].Version).IsEqualTo(3);
  }

  [Test]
  public async Task ReadAsync_WithExistingEvents_ReturnsEventsInSequenceOrderAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();

    // Append events
    for (int i = 0; i < 3; i++) {
      var envelope = new MessageEnvelope<OrderCreatedEvent> {
        MessageId = MessageId.New(),
        Payload = new OrderCreatedEvent {
          OrderId = Guid.NewGuid(),
          CustomerName = $"Customer {i}"
        },
        Hops = [
          new MessageHop {
            Type = HopType.Current,
            Timestamp = DateTime.UtcNow,
            ServiceInstance = new ServiceInstanceInfo {
              InstanceId = Guid.NewGuid(),
              ServiceName = "test-service",
              HostName = "test-host",
              ProcessId = 123
            }
          }
        ],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      await eventStore.AppendAsync(streamId, envelope);
    }

    // Act
    var events = new List<MessageEnvelope<OrderCreatedEvent>>();
    await foreach (var evt in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromSequence: 0)) {
      events.Add(evt);
    }

    // Assert
    await Assert.That(events).Count().IsEqualTo(3);
    await Assert.That(events[0].Payload.CustomerName).IsEqualTo("Customer 0");
    await Assert.That(events[1].Payload.CustomerName).IsEqualTo("Customer 1");
    await Assert.That(events[2].Payload.CustomerName).IsEqualTo("Customer 2");
  }

  [Test]
  public async Task GetLastSequenceAsync_WithEmptyStream_ReturnsMinusOneAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();

    // Act
    var lastSequence = await eventStore.GetLastSequenceAsync(streamId);

    // Assert
    await Assert.That(lastSequence).IsEqualTo(-1);
  }

  /// <summary>
  /// #2837: a rewind tells the store up to which version it judged the stream. The stream's last version counts an event not
  /// stamped yet, and the replay reads it too, so none is passed over as judged.
  /// </summary>
  [Test]
  public async Task AnUnstampedEvent_CountsInTheLastVersion_AndIsReadByAReplayAsync() {
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var streamId = Guid.CreateVersion7();
    var ids = new List<MessageId>();
    for (var i = 0; i < 3; i++) {
      ids.Add(MessageId.New());
      await eventStore.AppendAsync(streamId, new MessageEnvelope<OrderCreatedEvent> {
        MessageId = ids[i],
        Payload = new OrderCreatedEvent { OrderId = streamId, CustomerName = $"Customer {i}" },
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      });
    }
    await context.Database.ExecuteSqlRawAsync("UPDATE wh_event_store SET commit_sequence = NULL WHERE event_id = {0}", ids[2].Value);

    var read = new List<MessageId>();
    await foreach (var envelope in eventStore.ReadPolymorphicAsync(streamId, null, [typeof(OrderCreatedEvent)])) {
      read.Add(envelope.MessageId);
    }

    await Assert.That(read).IsEquivalentTo(ids);
    await Assert.That(await eventStore.GetLastSequenceAsync(streamId)).IsEqualTo(3L);
  }

  [Test]
  public async Task GetLastSequenceAsync_WithExistingEvents_ReturnsHighestSequenceAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();

    // Append events
    for (int i = 0; i < 5; i++) {
      var envelope = new MessageEnvelope<OrderCreatedEvent> {
        MessageId = MessageId.New(),
        Payload = new OrderCreatedEvent {
          OrderId = Guid.NewGuid(),
          CustomerName = $"Customer {i}"
        },
        Hops = [
          new MessageHop {
            Type = HopType.Current,
            Timestamp = DateTime.UtcNow,
            ServiceInstance = new ServiceInstanceInfo {
              InstanceId = Guid.NewGuid(),
              ServiceName = "test-service",
              HostName = "test-host",
              ProcessId = 123
            }
          }
        ],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      await eventStore.AppendAsync(streamId, envelope);
    }

    // Act
    var lastSequence = await eventStore.GetLastSequenceAsync(streamId);

    // Assert - five events on a new stream run 1..5 (#1913)
    await Assert.That(lastSequence).IsEqualTo(5);
  }

  /// <summary>
  /// Tests that GetEventsBetweenAsync returns events between two checkpoint positions (exclusive start, inclusive end).
  /// This method is used by lifecycle receptors to load events that were just processed by a perspective.
  /// </summary>
  [Test]
  public async Task GetEventsBetweenAsync_WithEventsInRange_ReturnsEventsBetweenCheckpointsAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var eventIds = new List<Guid>();

    // Append 5 events
    for (int i = 0; i < 5; i++) {
      var envelope = new MessageEnvelope<OrderCreatedEvent> {
        MessageId = MessageId.New(),
        Payload = new OrderCreatedEvent {
          OrderId = Guid.NewGuid(),
          CustomerName = $"Customer {i}"
        },
        Hops = [
          new MessageHop {
            Type = HopType.Current,
            Timestamp = DateTime.UtcNow,
            ServiceInstance = new ServiceInstanceInfo {
              InstanceId = Guid.NewGuid(),
              ServiceName = "test-service",
              HostName = "test-host",
              ProcessId = 123
            }
          }
        ],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      await eventStore.AppendAsync(streamId, envelope);
      eventIds.Add(envelope.MessageId.Value);
    }

    // Act - Get events between checkpoint 1 (exclusive) and checkpoint 3 (inclusive)
    // Should return events at indices 2 and 3
    var events = await eventStore.GetEventsBetweenAsync<OrderCreatedEvent>(
      streamId,
      afterEventId: eventIds[1],  // Exclusive
      upToEventId: eventIds[3],   // Inclusive
      CancellationToken.None
    );

    // Assert
    await Assert.That(events.Count).IsEqualTo(2);
    await Assert.That(events[0].MessageId.Value).IsEqualTo(eventIds[2]);
    await Assert.That(events[1].MessageId.Value).IsEqualTo(eventIds[3]);
  }

  /// <summary>
  /// Tests that GetEventsBetweenAsync with null afterEventId returns events from start.
  /// </summary>
  [Test]
  public async Task GetEventsBetweenAsync_NullAfterEventId_ReturnsFromStartAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var eventIds = new List<Guid>();

    // Append 3 events
    for (int i = 0; i < 3; i++) {
      var envelope = new MessageEnvelope<OrderCreatedEvent> {
        MessageId = MessageId.New(),
        Payload = new OrderCreatedEvent {
          OrderId = Guid.NewGuid(),
          CustomerName = $"Customer {i}"
        },
        Hops = [
          new MessageHop {
            Type = HopType.Current,
            Timestamp = DateTime.UtcNow,
            ServiceInstance = new ServiceInstanceInfo {
              InstanceId = Guid.NewGuid(),
              ServiceName = "test-service",
              HostName = "test-host",
              ProcessId = 123
            }
          }
        ],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      await eventStore.AppendAsync(streamId, envelope);
      eventIds.Add(envelope.MessageId.Value);
    }

    // Act - Get events from start (null) up to event 1 (inclusive)
    var events = await eventStore.GetEventsBetweenAsync<OrderCreatedEvent>(
      streamId,
      afterEventId: null,         // Start from beginning
      upToEventId: eventIds[1],   // Inclusive
      CancellationToken.None
    );

    // Assert - Should return first 2 events (indices 0 and 1)
    await Assert.That(events.Count).IsEqualTo(2);
    await Assert.That(events[0].MessageId.Value).IsEqualTo(eventIds[0]);
    await Assert.That(events[1].MessageId.Value).IsEqualTo(eventIds[1]);
  }

  /// <summary>
  /// Tests that GetEventsBetweenAsync returns empty list when no events in range.
  /// </summary>
  [Test]
  public async Task GetEventsBetweenAsync_NoEventsInRange_ReturnsEmptyListAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();

    // Append 2 events
    var firstEvent = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent {
        OrderId = Guid.NewGuid(),
        CustomerName = "Customer 0"
      },
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          Timestamp = DateTime.UtcNow,
          ServiceInstance = new ServiceInstanceInfo {
            InstanceId = Guid.NewGuid(),
            ServiceName = "test-service",
            HostName = "test-host",
            ProcessId = 123
          }
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, firstEvent);

    // Act - Query for events between same checkpoint (no events in range)
    var events = await eventStore.GetEventsBetweenAsync<OrderCreatedEvent>(
      streamId,
      afterEventId: firstEvent.MessageId.Value,
      upToEventId: firstEvent.MessageId.Value,
      CancellationToken.None
    );

    // Assert
    await Assert.That(events.Count).IsEqualTo(0);
  }

  /// <summary>
  /// Tests that GetEventsBetweenAsync returns events in UUID v7 order (time-ordered).
  /// </summary>
  [Test]
  public async Task GetEventsBetweenAsync_MultipleEvents_ReturnsInUuidV7OrderAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var eventIds = new List<Guid>();

    // Append 4 events with small delays to ensure UUID v7 ordering
    for (int i = 0; i < 4; i++) {
      var envelope = new MessageEnvelope<OrderCreatedEvent> {
        MessageId = MessageId.New(),
        Payload = new OrderCreatedEvent {
          OrderId = Guid.NewGuid(),
          CustomerName = $"Customer {i}"
        },
        Hops = [
          new MessageHop {
            Type = HopType.Current,
            Timestamp = DateTime.UtcNow,
            ServiceInstance = new ServiceInstanceInfo {
              InstanceId = Guid.NewGuid(),
              ServiceName = "test-service",
              HostName = "test-host",
              ProcessId = 123
            }
          }
        ],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      await eventStore.AppendAsync(streamId, envelope);
      eventIds.Add(envelope.MessageId.Value);
      await Task.Delay(1); // Small delay to ensure UUID v7 time ordering
    }

    // Act - Get all events between first and last
    var events = await eventStore.GetEventsBetweenAsync<OrderCreatedEvent>(
      streamId,
      afterEventId: eventIds[0],
      upToEventId: eventIds[3],
      CancellationToken.None
    );

    // Assert - Events should be in time order (UUID v7)
    await Assert.That(events.Count).IsEqualTo(3);
    await Assert.That(events[0].MessageId.Value).IsEqualTo(eventIds[1]);
    await Assert.That(events[1].MessageId.Value).IsEqualTo(eventIds[2]);
    await Assert.That(events[2].MessageId.Value).IsEqualTo(eventIds[3]);

    // Verify UUID v7 time ordering (each ID should be >= previous)
    for (int i = 1; i < events.Count; i++) {
      await Assert.That(events[i].MessageId.Value).IsGreaterThanOrEqualTo(events[i - 1].MessageId.Value);
    }
  }

  /// <summary>
  /// Tests that GetEventsBetweenPolymorphicAsync returns mixed event types between two checkpoint positions.
  /// This method is used by lifecycle receptors to load events that were just processed by a perspective
  /// when the perspective handles multiple event types.
  /// </summary>
  [Test]
  public async Task GetEventsBetweenPolymorphicAsync_WithMixedEventTypes_ReturnsAllEventsAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var orderId = Guid.NewGuid();
    var eventIds = new List<Guid>();

    // Append mixed events: Created, Shipped, Created, Shipped, Created
    var events = new List<IEvent> {
      new OrderCreatedEvent { OrderId = orderId, CustomerName = "Customer 1" },
      new OrderShippedEvent { OrderId = orderId, TrackingNumber = "TRACK001" },
      new OrderCreatedEvent { OrderId = orderId, CustomerName = "Customer 2" },
      new OrderShippedEvent { OrderId = orderId, TrackingNumber = "TRACK002" },
      new OrderCreatedEvent { OrderId = orderId, CustomerName = "Customer 3" }
    };

    foreach (var evt in events) {
      var envelope = evt switch {
        OrderCreatedEvent created => new MessageEnvelope<OrderCreatedEvent> {
          MessageId = MessageId.New(),
          Payload = created,
          DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
          Hops = [CreateTestHop()]
        } as object,
        OrderShippedEvent shipped => new MessageEnvelope<OrderShippedEvent> {
          MessageId = MessageId.New(),
          Payload = shipped,
          DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
          Hops = [CreateTestHop()]
        } as object,
        _ => throw new InvalidOperationException("Unknown event type")
      };

      if (envelope is MessageEnvelope<OrderCreatedEvent> createdEnv) {
        await eventStore.AppendAsync(streamId, createdEnv);
        eventIds.Add(createdEnv.MessageId.Value);
      } else if (envelope is MessageEnvelope<OrderShippedEvent> shippedEnv) {
        await eventStore.AppendAsync(streamId, shippedEnv);
        eventIds.Add(shippedEnv.MessageId.Value);
      }
    }

    // Act - Get events between indices 1 and 3 (Shipped, Created, Shipped)
    var eventTypes = new List<Type> { typeof(OrderCreatedEvent), typeof(OrderShippedEvent) };
    var resultEvents = await eventStore.GetEventsBetweenPolymorphicAsync(
      streamId,
      afterEventId: eventIds[0],  // Exclusive (OrderCreated)
      upToEventId: eventIds[3],   // Inclusive (OrderShipped)
      eventTypes,
      CancellationToken.None
    );

    // Assert
    await Assert.That(resultEvents.Count).IsEqualTo(3);
    await Assert.That(resultEvents[0].Payload).IsTypeOf<OrderShippedEvent>();
    await Assert.That(resultEvents[1].Payload).IsTypeOf<OrderCreatedEvent>();
    await Assert.That(resultEvents[2].Payload).IsTypeOf<OrderShippedEvent>();

    // Verify concrete values
    var shippedEvent1 = (OrderShippedEvent)resultEvents[0].Payload;
    await Assert.That(shippedEvent1.TrackingNumber).IsEqualTo("TRACK001");

    var createdEvent2 = (OrderCreatedEvent)resultEvents[1].Payload;
    await Assert.That(createdEvent2.CustomerName).IsEqualTo("Customer 2");
  }

  /// <summary>
  /// Tests that GetEventsBetweenPolymorphicAsync with null afterEventId returns events from start.
  /// </summary>
  [Test]
  public async Task GetEventsBetweenPolymorphicAsync_NullAfterEventId_ReturnsFromStartAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var orderId = Guid.NewGuid();
    var eventIds = new List<Guid>();

    // Append 3 mixed events
    var created1 = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent { OrderId = orderId, CustomerName = "Customer 1" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, created1);
    eventIds.Add(created1.MessageId.Value);

    var shipped1 = new MessageEnvelope<OrderShippedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderShippedEvent { OrderId = orderId, TrackingNumber = "TRACK001" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, shipped1);
    eventIds.Add(shipped1.MessageId.Value);

    // Act - Query from start
    var eventTypes = new List<Type> { typeof(OrderCreatedEvent), typeof(OrderShippedEvent) };
    var events = await eventStore.GetEventsBetweenPolymorphicAsync(
      streamId,
      afterEventId: null,         // Start from beginning
      upToEventId: eventIds[1],   // Inclusive
      eventTypes,
      CancellationToken.None
    );

    // Assert
    await Assert.That(events.Count).IsEqualTo(2);
    await Assert.That(events[0].Payload).IsTypeOf<OrderCreatedEvent>();
    await Assert.That(events[1].Payload).IsTypeOf<OrderShippedEvent>();
  }

  /// <summary>
  /// Tests that GetEventsBetweenPolymorphicAsync returns empty list when no events in range.
  /// </summary>
  [Test]
  public async Task GetEventsBetweenPolymorphicAsync_NoEventsInRange_ReturnsEmptyListAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var firstEvent = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent {
        OrderId = Guid.NewGuid(),
        CustomerName = "Customer 0"
      },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, firstEvent);

    // Act - Query for events between same checkpoint (no events in range)
    var eventTypes = new List<Type> { typeof(OrderCreatedEvent), typeof(OrderShippedEvent) };
    var events = await eventStore.GetEventsBetweenPolymorphicAsync(
      streamId,
      afterEventId: firstEvent.MessageId.Value,
      upToEventId: firstEvent.MessageId.Value,
      eventTypes,
      CancellationToken.None
    );

    // Assert
    await Assert.That(events.Count).IsEqualTo(0);
  }

  /// <summary>
  /// Tests that GetEventsBetweenPolymorphicAsync skips events whose type is not in provided list.
  /// This is by design - a perspective doesn't need all events from a stream.
  /// </summary>
  [Test]
  public async Task GetEventsBetweenPolymorphicAsync_UnknownEventType_SkipsUnknownEventsAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();

    // Append a Created event
    var created = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent { OrderId = Guid.NewGuid(), CustomerName = "Test" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, created);

    // Append a Shipped event
    var shipped = new MessageEnvelope<OrderShippedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderShippedEvent { OrderId = Guid.NewGuid(), TrackingNumber = "TRACK001" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, shipped);

    // Act - Query with only OrderCreatedEvent type (missing OrderShippedEvent)
    var eventTypes = new List<Type> { typeof(OrderCreatedEvent) };

    var result = await eventStore.GetEventsBetweenPolymorphicAsync(
      streamId,
      afterEventId: null,
      upToEventId: shipped.MessageId.Value,
      eventTypes,
      CancellationToken.None
    );

    // Assert - Should only return the OrderCreatedEvent, skipping the OrderShippedEvent
    await Assert.That(result).Count().IsEqualTo(1);
    await Assert.That(result[0].Payload).IsTypeOf<OrderCreatedEvent>();
    await Assert.That(result[0].MessageId).IsEqualTo(created.MessageId);
  }

  private static MessageHop CreateTestHop() => new() {
    Type = HopType.Current,
    Timestamp = DateTime.UtcNow,
    ServiceInstance = new ServiceInstanceInfo {
      InstanceId = Guid.NewGuid(),
      ServiceName = "test-service",
      HostName = "test-host",
      ProcessId = 123
    }
  };

  // === Scope Restoration Tests ===

  [Test]
  [Category("Integration")]
  public async Task ReadPolymorphicAsync_WithScopeColumn_RestoresScopeToFirstHopAsync() {
    // Arrange: Insert event with scope column populated but hops without scope
    await using var context = CreateDbContext();
    var streamId = Guid.NewGuid();
    var messageId = MessageId.New();
    Guid eventId = messageId;

    var record = new EventStoreRecord {
      Id = eventId,
      StreamId = streamId,
      AggregateId = streamId,
      AggregateType = "TestAggregate",
      Version = 1,
      EventType = TypeNameFormatter.Format(typeof(OrderCreatedEvent)),
      EventData = System.Text.Json.JsonElement.Parse(
        $"{{\"OrderId\":\"{streamId}\",\"CustomerName\":\"Test\"}}"),
      Metadata = new EnvelopeMetadata {
        MessageId = messageId,
        Hops = [CreateTestHop()]
      },
      Scope = new PerspectiveScope {
        TenantId = "tenant-abc",
        UserId = "user-xyz",
        CustomerId = "cust-123",
        OrganizationId = "org-456"
      },
      CreatedAt = DateTime.UtcNow
    };

    context.Set<EventStoreRecord>().Add(record);
    // Full split (078): the body lives in wh_event_body — seed it alongside the pointer.
    context.Set<EventBodyRecord>().Add(new EventBodyRecord { EventId = record.Id, EventData = record.EventData!.Value, Metadata = record.Metadata! });
    await context.SaveChangesAsync();
    context.ChangeTracker.Clear();

    // Act: Read back via ReadPolymorphicAsync
    await using var readContext = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(readContext);

    var envelopes = new List<MessageEnvelope<IEvent>>();
    await foreach (var env in eventStore.ReadPolymorphicAsync(
        streamId, null, [typeof(OrderCreatedEvent)])) {
      envelopes.Add(env);
    }

    // Assert: Scope should be restored on first hop
    await Assert.That(envelopes).Count().IsEqualTo(1);

    var envelope = envelopes[0];
    await Assert.That(envelope.Hops).Count().IsEqualTo(1);
    await Assert.That(envelope.Hops[0].Scope).IsNotNull();

    // Verify scope values via ScopeDelta.ApplyTo
    var scopeContext = envelope.Hops[0].Scope!.ApplyTo(null);
    await Assert.That(scopeContext.Scope.TenantId).IsEqualTo("tenant-abc");
    await Assert.That(scopeContext.Scope.UserId).IsEqualTo("user-xyz");
    await Assert.That(scopeContext.Scope.CustomerId).IsEqualTo("cust-123");
    await Assert.That(scopeContext.Scope.OrganizationId).IsEqualTo("org-456");
  }

  [Test]
  [Category("Integration")]
  public async Task ReadPolymorphicAsync_WithScopeAlreadyInHops_DoesNotOverwriteAsync() {
    // Arrange: Insert event with scope in BOTH the scope column and hops
    await using var context = CreateDbContext();
    var streamId = Guid.NewGuid();
    var messageId = MessageId.New();
    Guid eventId = messageId;

    var existingScope = ScopeDelta.FromPerspectiveScope(new PerspectiveScope {
      TenantId = "original-tenant"
    });

    var hop = CreateTestHop() with { Scope = existingScope };

    var record = new EventStoreRecord {
      Id = eventId,
      StreamId = streamId,
      AggregateId = streamId,
      AggregateType = "TestAggregate",
      Version = 1,
      EventType = TypeNameFormatter.Format(typeof(OrderCreatedEvent)),
      EventData = System.Text.Json.JsonElement.Parse(
        $"{{\"OrderId\":\"{streamId}\",\"CustomerName\":\"Test\"}}"),
      Metadata = new EnvelopeMetadata {
        MessageId = messageId,
        Hops = [hop]
      },
      Scope = new PerspectiveScope {
        TenantId = "column-tenant"
      },
      CreatedAt = DateTime.UtcNow
    };

    context.Set<EventStoreRecord>().Add(record);
    // Full split (078): the body lives in wh_event_body — seed it alongside the pointer.
    context.Set<EventBodyRecord>().Add(new EventBodyRecord { EventId = record.Id, EventData = record.EventData!.Value, Metadata = record.Metadata! });
    await context.SaveChangesAsync();
    context.ChangeTracker.Clear();

    // Act
    await using var readContext = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(readContext);

    var envelopes = new List<MessageEnvelope<IEvent>>();
    await foreach (var env in eventStore.ReadPolymorphicAsync(
        streamId, null, [typeof(OrderCreatedEvent)])) {
      envelopes.Add(env);
    }

    // Assert: Original hop scope should be preserved (not overwritten by column scope)
    await Assert.That(envelopes).Count().IsEqualTo(1);

    var envelope = envelopes[0];
    var scopeContext = envelope.Hops[0].Scope!.ApplyTo(null);
    await Assert.That(scopeContext.Scope.TenantId).IsEqualTo("original-tenant");
  }

  [Test]
  [Category("Integration")]
  public async Task ReadPolymorphicAsync_WithNullScopeColumn_ReturnsEnvelopeWithoutScopeAsync() {
    // Arrange: Insert event with null scope column (backward compat with old data)
    await using var context = CreateDbContext();
    var streamId = Guid.NewGuid();
    var messageId = MessageId.New();
    Guid eventId = messageId;

    var record = new EventStoreRecord {
      Id = eventId,
      StreamId = streamId,
      AggregateId = streamId,
      AggregateType = "TestAggregate",
      Version = 1,
      EventType = TypeNameFormatter.Format(typeof(OrderCreatedEvent)),
      EventData = System.Text.Json.JsonElement.Parse(
        $"{{\"OrderId\":\"{streamId}\",\"CustomerName\":\"Test\"}}"),
      Metadata = new EnvelopeMetadata {
        MessageId = messageId,
        Hops = [CreateTestHop()]
      },
      Scope = null,
      CreatedAt = DateTime.UtcNow
    };

    context.Set<EventStoreRecord>().Add(record);
    // Full split (078): the body lives in wh_event_body — seed it alongside the pointer.
    context.Set<EventBodyRecord>().Add(new EventBodyRecord { EventId = record.Id, EventData = record.EventData!.Value, Metadata = record.Metadata! });
    await context.SaveChangesAsync();
    context.ChangeTracker.Clear();

    // Act
    await using var readContext = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(readContext);

    var envelopes = new List<MessageEnvelope<IEvent>>();
    await foreach (var env in eventStore.ReadPolymorphicAsync(
        streamId, null, [typeof(OrderCreatedEvent)])) {
      envelopes.Add(env);
    }

    // Assert: No scope injected, hop scope remains null
    await Assert.That(envelopes).Count().IsEqualTo(1);
    await Assert.That(envelopes[0].Hops[0].Scope).IsNull();
  }

  // === Constructor Tests ===

  [Test]
  public async Task Constructor_WithNullContext_ThrowsArgumentNullExceptionAsync() {
    // Act & Assert
    EFCoreEventStore<WorkCoordinationDbContext> action() => new(null!);
    await Assert.That(action).ThrowsExactly<ArgumentNullException>();
  }

  [Test]
  public async Task Constructor_WithNullJsonOptions_UsesDefaultOptionsAsync() {
    // Arrange & Act
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context, jsonOptions: null);

    // Assert - should work without error (uses default options)
    var streamId = Guid.NewGuid();
    var lastSeq = await eventStore.GetLastSequenceAsync(streamId);
    await Assert.That(lastSeq).IsEqualTo(-1);
  }

  // === AppendAsync Null Argument Tests ===

  [Test]
  public async Task AppendAsync_WithNullEnvelope_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    // Act & Assert
    Task action() => eventStore.AppendAsync<OrderCreatedEvent>(Guid.NewGuid(), (MessageEnvelope<OrderCreatedEvent>)null!);
    await Assert.That(action).ThrowsExactly<ArgumentNullException>();
  }

  [Test]
  public async Task AppendAsync_WithNullMessage_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    // Act & Assert
    Task action() => eventStore.AppendAsync<OrderCreatedEvent>(Guid.NewGuid(), (OrderCreatedEvent)null!);
    await Assert.That(action).ThrowsExactly<ArgumentNullException>();
  }

  // === AppendAsync Raw Message Overload Tests ===

  [Test]
  public async Task AppendAsync_WithRawMessage_CreatesEnvelopeAndAppendsAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var message = new OrderCreatedEvent {
      OrderId = Guid.NewGuid(),
      CustomerName = "Jane Doe"
    };

    // Act
    await eventStore.AppendAsync(streamId, message);

    // Assert
    var records = await context.Set<EventStoreRecord>().Where(e => e.StreamId == streamId).ToListAsync();
    await Assert.That(records).Count().IsEqualTo(1);
    await Assert.That(records[0].StreamId).IsEqualTo(streamId);
    await Assert.That(records[0].Version).IsEqualTo(1);  // a new stream starts at version 1 (#1913)
  }

  [Test]
  public async Task AppendAsync_WithRawMessage_CreatesMinimalEnvelopeWithHopAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var message = new OrderCreatedEvent {
      OrderId = Guid.NewGuid(),
      CustomerName = "Jane Doe"
    };

    // Act
    await eventStore.AppendAsync(streamId, message);

    // Assert - metadata should have at least one hop. Full split (#13b4-2): the metadata lives on
    // the wh_event_body row; the pointer's inline columns are NULL.
    var pointer = await context.Set<EventStoreRecord>().SingleAsync(e => e.StreamId == streamId);
    var body = await context.Set<EventBodyRecord>().SingleAsync(b => b.EventId == pointer.Id);
    await Assert.That(body.Metadata.Hops).Count().IsEqualTo(1);
    await Assert.That(body.Metadata.Hops[0].ServiceInstance.ServiceName).IsEqualTo("Unknown");
  }

  // === AppendAsync with Null Hops Tests ===

  [Test]
  public async Task AppendAsync_WithNullHopsInEnvelope_CoalescesToEmptyListAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var envelope = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent {
        OrderId = Guid.NewGuid(),
        CustomerName = "No Hops"
      },
      Hops = null!,
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    await eventStore.AppendAsync(streamId, envelope);

    // Assert — full split (#13b4-2): the metadata lives on the wh_event_body row.
    var pointer = await context.Set<EventStoreRecord>().SingleAsync(e => e.StreamId == streamId);
    var body = await context.Set<EventBodyRecord>().SingleAsync(b => b.EventId == pointer.Id);
    await Assert.That(body.Metadata.Hops).Count().IsEqualTo(0);
  }

  // === ReadAsync by EventId Overload Tests ===

  [Test]
  public async Task ReadAsync_ByEventId_WithNullFromEventId_ReturnsAllEventsAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();

    for (int i = 0; i < 3; i++) {
      var envelope = new MessageEnvelope<OrderCreatedEvent> {
        MessageId = MessageId.New(),
        Payload = new OrderCreatedEvent {
          OrderId = Guid.NewGuid(),
          CustomerName = $"Customer {i}"
        },
        Hops = [CreateTestHop()],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      await eventStore.AppendAsync(streamId, envelope);
    }

    // Act
    var events = new List<MessageEnvelope<OrderCreatedEvent>>();
    await foreach (var evt in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromEventId: null)) {
      events.Add(evt);
    }

    // Assert
    await Assert.That(events).Count().IsEqualTo(3);
    await Assert.That(events[0].Payload.CustomerName).IsEqualTo("Customer 0");
    await Assert.That(events[1].Payload.CustomerName).IsEqualTo("Customer 1");
    await Assert.That(events[2].Payload.CustomerName).IsEqualTo("Customer 2");
  }

  [Test]
  public async Task ReadAsync_ByEventId_WithFromEventId_ReturnsEventsAfterIdAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var eventIds = new List<Guid>();

    for (int i = 0; i < 3; i++) {
      var envelope = new MessageEnvelope<OrderCreatedEvent> {
        MessageId = MessageId.New(),
        Payload = new OrderCreatedEvent {
          OrderId = Guid.NewGuid(),
          CustomerName = $"Customer {i}"
        },
        Hops = [CreateTestHop()],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      await eventStore.AppendAsync(streamId, envelope);
      eventIds.Add(envelope.MessageId.Value);
    }

    // Act - Read starting after the first event
    var events = new List<MessageEnvelope<OrderCreatedEvent>>();
    await foreach (var evt in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromEventId: eventIds[0])) {
      events.Add(evt);
    }

    // Assert - should only return events after the first one
    await Assert.That(events).Count().IsEqualTo(2);
    await Assert.That(events[0].Payload.CustomerName).IsEqualTo("Customer 1");
    await Assert.That(events[1].Payload.CustomerName).IsEqualTo("Customer 2");
  }

  [Test]
  public async Task ReadAsync_ByEventId_WithNoEventsAfterEventId_ReturnsEmptyAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var envelope = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent {
        OrderId = Guid.NewGuid(),
        CustomerName = "Only Event"
      },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, envelope);

    // Act - Read starting after the only event
    var events = new List<MessageEnvelope<OrderCreatedEvent>>();
    await foreach (var evt in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromEventId: envelope.MessageId.Value)) {
      events.Add(evt);
    }

    // Assert
    await Assert.That(events).Count().IsEqualTo(0);
  }

  // === ReadAsync by Sequence - Partial Read Tests ===

  [Test]
  public async Task ReadAsync_FromMiddleSequence_ReturnsSubsetOfEventsAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();

    for (int i = 0; i < 5; i++) {
      var envelope = new MessageEnvelope<OrderCreatedEvent> {
        MessageId = MessageId.New(),
        Payload = new OrderCreatedEvent {
          OrderId = Guid.NewGuid(),
          CustomerName = $"Customer {i}"
        },
        Hops = [CreateTestHop()],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      await eventStore.AppendAsync(streamId, envelope);
    }

    // Act - Read from sequence 4 onwards (a new stream starts at 1, #1913)
    var events = new List<MessageEnvelope<OrderCreatedEvent>>();
    await foreach (var evt in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromSequence: 4)) {
      events.Add(evt);
    }

    // Assert - Should return events at sequence 4 and 5
    await Assert.That(events).Count().IsEqualTo(2);
    await Assert.That(events[0].Payload.CustomerName).IsEqualTo("Customer 3");
    await Assert.That(events[1].Payload.CustomerName).IsEqualTo("Customer 4");
  }

  // === ReadPolymorphicAsync Tests ===

  [Test]
  [Category("Integration")]
  public async Task ReadPolymorphicAsync_WithFromEventId_ReturnsEventsAfterIdAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var eventIds = new List<Guid>();

    var created = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent { OrderId = streamId, CustomerName = "Customer 1" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, created);
    eventIds.Add(created.MessageId.Value);

    var shipped = new MessageEnvelope<OrderShippedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderShippedEvent { OrderId = streamId, TrackingNumber = "TRACK001" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, shipped);
    eventIds.Add(shipped.MessageId.Value);

    // Act - Read after first event
    var envelopes = new List<MessageEnvelope<IEvent>>();
    await foreach (var env in eventStore.ReadPolymorphicAsync(
        streamId, fromEventId: eventIds[0], [typeof(OrderCreatedEvent), typeof(OrderShippedEvent)])) {
      envelopes.Add(env);
    }

    // Assert - only the shipped event should be returned
    await Assert.That(envelopes).Count().IsEqualTo(1);
    await Assert.That(envelopes[0].Payload).IsTypeOf<OrderShippedEvent>();
  }

  [Test]
  [Category("Integration")]
  public async Task ReadPolymorphicAsync_WithUnknownEventType_SkipsUnknownEventsAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();

    var created = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent { OrderId = streamId, CustomerName = "Customer 1" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, created);

    var shipped = new MessageEnvelope<OrderShippedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderShippedEvent { OrderId = streamId, TrackingNumber = "TRACK001" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, shipped);

    // Act - Only request OrderCreatedEvent type, not OrderShippedEvent
    var envelopes = new List<MessageEnvelope<IEvent>>();
    await foreach (var env in eventStore.ReadPolymorphicAsync(
        streamId, null, [typeof(OrderCreatedEvent)])) {
      envelopes.Add(env);
    }

    // Assert - should skip the shipped event
    await Assert.That(envelopes).Count().IsEqualTo(1);
    await Assert.That(envelopes[0].Payload).IsTypeOf<OrderCreatedEvent>();
  }

  // === GetEventsBetweenAsync with Guid.Empty Tests ===

  [Test]
  public async Task GetEventsBetweenAsync_WithGuidEmptyUpToEventId_ReturnsAllEventsInStreamAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();

    for (int i = 0; i < 3; i++) {
      var envelope = new MessageEnvelope<OrderCreatedEvent> {
        MessageId = MessageId.New(),
        Payload = new OrderCreatedEvent {
          OrderId = Guid.NewGuid(),
          CustomerName = $"Customer {i}"
        },
        Hops = [CreateTestHop()],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      await eventStore.AppendAsync(streamId, envelope);
    }

    // Act - Use Guid.Empty to mean "no upper bound"
    var events = await eventStore.GetEventsBetweenAsync<OrderCreatedEvent>(
      streamId,
      afterEventId: null,
      upToEventId: Guid.Empty,
      CancellationToken.None
    );

    // Assert - Should return all events (no upper bound)
    await Assert.That(events.Count).IsEqualTo(3);
  }

  // === GetEventsBetweenPolymorphicAsync Additional Tests ===

  [Test]
  public async Task GetEventsBetweenPolymorphicAsync_WithNullEventTypes_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    // Act & Assert
    await Assert.That(async () => await eventStore.GetEventsBetweenPolymorphicAsync(
      Guid.NewGuid(),
      afterEventId: null,
      upToEventId: Guid.NewGuid(),
      eventTypes: null!,
      CancellationToken.None
    )).ThrowsExactly<ArgumentNullException>();
  }

  [Test]
  public async Task GetEventsBetweenPolymorphicAsync_WithGuidEmptyUpToEventId_ReturnsAllEventsAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();

    var created = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent { OrderId = streamId, CustomerName = "Customer 1" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, created);

    var shipped = new MessageEnvelope<OrderShippedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderShippedEvent { OrderId = streamId, TrackingNumber = "TRACK001" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    await eventStore.AppendAsync(streamId, shipped);

    // Act - Use Guid.Empty to mean "no upper bound"
    var eventTypes = new List<Type> { typeof(OrderCreatedEvent), typeof(OrderShippedEvent) };
    var events = await eventStore.GetEventsBetweenPolymorphicAsync(
      streamId,
      afterEventId: null,
      upToEventId: Guid.Empty,
      eventTypes,
      CancellationToken.None
    );

    // Assert - Should return all events (no upper bound filter)
    await Assert.That(events.Count).IsEqualTo(2);
  }

  // === Scope Restoration Edge Case Tests ===

  [Test]
  [Category("Integration")]
  public async Task ReadAsync_BySequence_WithScopeColumn_RestoresScopeToFirstHopAsync() {
    // Arrange: Insert event with scope column populated but hops without scope
    await using var context = CreateDbContext();
    var streamId = Guid.NewGuid();
    var messageId = MessageId.New();
    Guid eventId = messageId;

    var record = new EventStoreRecord {
      Id = eventId,
      StreamId = streamId,
      AggregateId = streamId,
      AggregateType = "TestAggregate",
      Version = 1,
      EventType = TypeNameFormatter.Format(typeof(OrderCreatedEvent)),
      EventData = System.Text.Json.JsonElement.Parse(
        $"{{\"OrderId\":\"{streamId}\",\"CustomerName\":\"Test\"}}"),
      Metadata = new EnvelopeMetadata {
        MessageId = messageId,
        Hops = [CreateTestHop()]
      },
      Scope = new PerspectiveScope {
        TenantId = "tenant-scope-test"
      },
      CreatedAt = DateTime.UtcNow
    };

    context.Set<EventStoreRecord>().Add(record);
    // Full split (078): the body lives in wh_event_body — seed it alongside the pointer.
    context.Set<EventBodyRecord>().Add(new EventBodyRecord { EventId = record.Id, EventData = record.EventData!.Value, Metadata = record.Metadata! });
    await context.SaveChangesAsync();
    context.ChangeTracker.Clear();

    // Act: Read back via sequence-based ReadAsync
    await using var readContext = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(readContext);

    var envelopes = new List<MessageEnvelope<OrderCreatedEvent>>();
    await foreach (var env in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromSequence: 0)) {
      envelopes.Add(env);
    }

    // Assert: Scope should be restored on first hop
    await Assert.That(envelopes).Count().IsEqualTo(1);
    await Assert.That(envelopes[0].Hops[0].Scope).IsNotNull();
    var scopeContext = envelopes[0].Hops[0].Scope!.ApplyTo(null);
    await Assert.That(scopeContext.Scope.TenantId).IsEqualTo("tenant-scope-test");
  }

  [Test]
  [Category("Integration")]
  public async Task ReadAsync_ByEventId_WithScopeColumn_RestoresScopeToFirstHopAsync() {
    // Arrange: Insert event with scope column populated but hops without scope
    await using var context = CreateDbContext();
    var streamId = Guid.NewGuid();
    var messageId = MessageId.New();
    Guid eventId = messageId;

    var record = new EventStoreRecord {
      Id = eventId,
      StreamId = streamId,
      AggregateId = streamId,
      AggregateType = "TestAggregate",
      Version = 1,
      EventType = TypeNameFormatter.Format(typeof(OrderCreatedEvent)),
      EventData = System.Text.Json.JsonElement.Parse(
        $"{{\"OrderId\":\"{streamId}\",\"CustomerName\":\"Test\"}}"),
      Metadata = new EnvelopeMetadata {
        MessageId = messageId,
        Hops = [CreateTestHop()]
      },
      Scope = new PerspectiveScope {
        TenantId = "tenant-eventid-test"
      },
      CreatedAt = DateTime.UtcNow
    };

    context.Set<EventStoreRecord>().Add(record);
    // Full split (078): the body lives in wh_event_body — seed it alongside the pointer.
    context.Set<EventBodyRecord>().Add(new EventBodyRecord { EventId = record.Id, EventData = record.EventData!.Value, Metadata = record.Metadata! });
    await context.SaveChangesAsync();
    context.ChangeTracker.Clear();

    // Act: Read back via eventId-based ReadAsync
    await using var readContext = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(readContext);

    var envelopes = new List<MessageEnvelope<OrderCreatedEvent>>();
    await foreach (var env in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromEventId: null)) {
      envelopes.Add(env);
    }

    // Assert: Scope should be restored on first hop
    await Assert.That(envelopes).Count().IsEqualTo(1);
    await Assert.That(envelopes[0].Hops[0].Scope).IsNotNull();
    var scopeContext = envelopes[0].Hops[0].Scope!.ApplyTo(null);
    await Assert.That(scopeContext.Scope.TenantId).IsEqualTo("tenant-eventid-test");
  }

  [Test]
  [Category("Integration")]
  public async Task RestoreScopeInHops_WithEmptyHopsList_SynthesizesAHopCarryingTheScopeAsync() {
    // Arrange: Insert event with scope column but empty hops list
    await using var context = CreateDbContext();
    var streamId = Guid.NewGuid();
    var messageId = MessageId.New();
    Guid eventId = messageId;

    var record = new EventStoreRecord {
      Id = eventId,
      StreamId = streamId,
      AggregateId = streamId,
      AggregateType = "TestAggregate",
      Version = 1,
      EventType = TypeNameFormatter.Format(typeof(OrderCreatedEvent)),
      EventData = System.Text.Json.JsonElement.Parse(
        $"{{\"OrderId\":\"{streamId}\",\"CustomerName\":\"Test\"}}"),
      Metadata = new EnvelopeMetadata {
        MessageId = messageId,
        Hops = []
      },
      Scope = new PerspectiveScope {
        TenantId = "tenant-abc"
      },
      CreatedAt = DateTime.UtcNow
    };

    context.Set<EventStoreRecord>().Add(record);
    // Full split (078): the body lives in wh_event_body — seed it alongside the pointer.
    context.Set<EventBodyRecord>().Add(new EventBodyRecord { EventId = record.Id, EventData = record.EventData!.Value, Metadata = record.Metadata! });
    await context.SaveChangesAsync();
    context.ChangeTracker.Clear();

    // Act
    await using var readContext = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(readContext);

    var envelopes = new List<MessageEnvelope<IEvent>>();
    await foreach (var env in eventStore.ReadPolymorphicAsync(
        streamId, null, [typeof(OrderCreatedEvent)])) {
      envelopes.Add(env);
    }

    // Assert: the persisted scope is carried on a synthesized hop.
    //
    // This assertion was INVERTED deliberately. It previously required empty hops to stay empty,
    // described as "scope column ignored when no hops to attach to" — a statement of what the code
    // did, with no reason given for why it should. Production showed the cost: an event read back
    // from the store has no envelope metadata (the row keeps scope in a column and no hops), so the
    // scope was read, deserialized and then dropped. GetCurrentScope() walks hops, so it returned
    // null, and a perspective requiring a security context threw on every replayed event — a retry
    // that could not succeed, ten times per event, then a permanent park. One deployment parked
    // thousands of events while its projection silently stopped converging.
    //
    // Restoring the scope onto a synthesized hop invents no authority: an event with no stored
    // scope still yields none, which the sibling test below pins.
    await Assert.That(envelopes).Count().IsEqualTo(1);
    await Assert.That(envelopes[0].Hops).Count().IsEqualTo(1);
    await Assert.That(envelopes[0].GetCurrentScope()).IsNotNull();
    await Assert.That(envelopes[0].Hops[0].Scope!.ApplyTo(null).Scope.TenantId).IsEqualTo("tenant-abc");
  }

  [Test]
  [Category("Integration")]
  public async Task RestoreScopeInHops_WithEmptyScopeFields_DoesNotInjectScopeAsync() {
    // Arrange: Insert event with scope column that has all-null fields
    await using var context = CreateDbContext();
    var streamId = Guid.NewGuid();
    var messageId = MessageId.New();
    Guid eventId = messageId;

    var record = new EventStoreRecord {
      Id = eventId,
      StreamId = streamId,
      AggregateId = streamId,
      AggregateType = "TestAggregate",
      Version = 1,
      EventType = TypeNameFormatter.Format(typeof(OrderCreatedEvent)),
      EventData = System.Text.Json.JsonElement.Parse(
        $"{{\"OrderId\":\"{streamId}\",\"CustomerName\":\"Test\"}}"),
      Metadata = new EnvelopeMetadata {
        MessageId = messageId,
        Hops = [CreateTestHop()]
      },
      Scope = new PerspectiveScope {
        // All fields null/empty - ScopeDelta.FromPerspectiveScope will return null
      },
      CreatedAt = DateTime.UtcNow
    };

    context.Set<EventStoreRecord>().Add(record);
    // Full split (078): the body lives in wh_event_body — seed it alongside the pointer.
    context.Set<EventBodyRecord>().Add(new EventBodyRecord { EventId = record.Id, EventData = record.EventData!.Value, Metadata = record.Metadata! });
    await context.SaveChangesAsync();
    context.ChangeTracker.Clear();

    // Act
    await using var readContext = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(readContext);

    var envelopes = new List<MessageEnvelope<IEvent>>();
    await foreach (var env in eventStore.ReadPolymorphicAsync(
        streamId, null, [typeof(OrderCreatedEvent)])) {
      envelopes.Add(env);
    }

    // Assert: Scope should remain null because ScopeDelta.FromPerspectiveScope returns null for empty scope
    await Assert.That(envelopes).Count().IsEqualTo(1);
    await Assert.That(envelopes[0].Hops[0].Scope).IsNull();
  }

  // === ReadAsync Uses record.Id as MessageId Tests ===

  [Test]
  [Category("Integration")]
  public async Task ReadAsync_BySequence_UsesRecordIdAsMessageIdAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var envelope = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent {
        OrderId = Guid.NewGuid(),
        CustomerName = "Test"
      },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    await eventStore.AppendAsync(streamId, envelope);

    // Act
    var events = new List<MessageEnvelope<OrderCreatedEvent>>();
    await foreach (var evt in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromSequence: 0)) {
      events.Add(evt);
    }

    // Assert - MessageId should match the record.Id (which is envelope.MessageId.Value)
    await Assert.That(events).Count().IsEqualTo(1);
    await Assert.That(events[0].MessageId).IsEqualTo(envelope.MessageId);
  }

  [Test]
  [Category("Integration")]
  public async Task ReadAsync_ByEventId_UsesRecordIdAsMessageIdAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var envelope = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent {
        OrderId = Guid.NewGuid(),
        CustomerName = "Test"
      },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    await eventStore.AppendAsync(streamId, envelope);

    // Act
    var events = new List<MessageEnvelope<OrderCreatedEvent>>();
    await foreach (var evt in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromEventId: null)) {
      events.Add(evt);
    }

    // Assert - MessageId should match the record.Id
    await Assert.That(events).Count().IsEqualTo(1);
    await Assert.That(events[0].MessageId).IsEqualTo(envelope.MessageId);
  }

  // === GetEventsBetweenAsync Scope Restoration Tests ===

  [Test]
  [Category("Integration")]
  public async Task GetEventsBetweenAsync_WithScopeColumn_RestoresScopeAsync() {
    // Arrange: Insert event with scope column
    await using var context = CreateDbContext();
    var streamId = Guid.NewGuid();
    var messageId = MessageId.New();
    Guid eventId = messageId;

    var record = new EventStoreRecord {
      Id = eventId,
      StreamId = streamId,
      AggregateId = streamId,
      AggregateType = "TestAggregate",
      Version = 1,
      EventType = TypeNameFormatter.Format(typeof(OrderCreatedEvent)),
      EventData = System.Text.Json.JsonElement.Parse(
        $"{{\"OrderId\":\"{streamId}\",\"CustomerName\":\"Test\"}}"),
      Metadata = new EnvelopeMetadata {
        MessageId = messageId,
        Hops = [CreateTestHop()]
      },
      Scope = new PerspectiveScope {
        TenantId = "tenant-between-test"
      },
      CreatedAt = DateTime.UtcNow
    };

    context.Set<EventStoreRecord>().Add(record);
    // Full split (078): the body lives in wh_event_body — seed it alongside the pointer.
    context.Set<EventBodyRecord>().Add(new EventBodyRecord { EventId = record.Id, EventData = record.EventData!.Value, Metadata = record.Metadata! });
    await context.SaveChangesAsync();
    context.ChangeTracker.Clear();

    // Act
    await using var readContext = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(readContext);

    var events = await eventStore.GetEventsBetweenAsync<OrderCreatedEvent>(
      streamId,
      afterEventId: null,
      upToEventId: eventId,
      CancellationToken.None
    );

    // Assert
    await Assert.That(events.Count).IsEqualTo(1);
    await Assert.That(events[0].Hops[0].Scope).IsNotNull();
    var scopeContext = events[0].Hops[0].Scope!.ApplyTo(null);
    await Assert.That(scopeContext.Scope.TenantId).IsEqualTo("tenant-between-test");
  }

  // === ReadAsync from empty stream Tests ===

  [Test]
  public async Task ReadAsync_BySequence_FromEmptyStream_ReturnsEmptyAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    // Act
    var events = new List<MessageEnvelope<OrderCreatedEvent>>();
    await foreach (var evt in eventStore.ReadAsync<OrderCreatedEvent>(Guid.NewGuid(), fromSequence: 0)) {
      events.Add(evt);
    }

    // Assert
    await Assert.That(events).Count().IsEqualTo(0);
  }

  [Test]
  public async Task ReadAsync_ByEventId_FromEmptyStream_ReturnsEmptyAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    // Act
    var events = new List<MessageEnvelope<OrderCreatedEvent>>();
    await foreach (var evt in eventStore.ReadAsync<OrderCreatedEvent>(Guid.NewGuid(), fromEventId: null)) {
      events.Add(evt);
    }

    // Assert
    await Assert.That(events).Count().IsEqualTo(0);
  }

  [Test]
  [Category("Integration")]
  public async Task ReadPolymorphicAsync_FromEmptyStream_ReturnsEmptyAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    // Act
    var envelopes = new List<MessageEnvelope<IEvent>>();
    await foreach (var env in eventStore.ReadPolymorphicAsync(
        Guid.NewGuid(), null, [typeof(OrderCreatedEvent)])) {
      envelopes.Add(env);
    }

    // Assert
    await Assert.That(envelopes).Count().IsEqualTo(0);
  }

  // === EventType Format Tests ===

  [Test]
  public async Task AppendAsync_SetsEventTypeUsingTypeNameFormatterAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var envelope = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent {
        OrderId = Guid.NewGuid(),
        CustomerName = "Test"
      },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    await eventStore.AppendAsync(streamId, envelope);

    // Assert - EventType should match TypeNameFormatter format
    var record = await context.Set<EventStoreRecord>().SingleAsync(e => e.StreamId == streamId);
    var expectedTypeName = TypeNameFormatter.Format(typeof(OrderCreatedEvent));
    await Assert.That(record.EventType).IsEqualTo(expectedTypeName);
  }

  [Test]
  public async Task AppendAsync_SetsAggregateTypeToClrFullNameAsync() {
    // aggregate_type is the CLR full type name (no assembly, '+'-nested) via the shared formatter —
    // IDENTICAL to what DapperPostgresEventStore writes and to the no-assembly clr_type_name family
    // IEventTypeRenameTool keys on. Lock the format so it never drifts back to a bare/assembly-qualified form.
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var envelope = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent { OrderId = Guid.NewGuid(), CustomerName = "Test" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    await eventStore.AppendAsync(streamId, envelope);

    var record = await context.Set<EventStoreRecord>().SingleAsync(e => e.StreamId == streamId);
    await Assert.That(record.AggregateType).IsEqualTo(TypeNameFormatter.FormatClrTypeName(typeof(OrderCreatedEvent)));
    await Assert.That(record.AggregateType).IsEqualTo(typeof(OrderCreatedEvent).FullName);
  }

  [Test]
  public async Task AppendAsync_SetsAggregateIdToStreamIdAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var envelope = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent {
        OrderId = Guid.NewGuid(),
        CustomerName = "Test"
      },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    await eventStore.AppendAsync(streamId, envelope);

    // Assert - AggregateId should equal StreamId for backwards compatibility
    var record = await context.Set<EventStoreRecord>().SingleAsync(e => e.StreamId == streamId);
    await Assert.That(record.AggregateId).IsEqualTo(streamId);
  }

  [Test]
  public async Task AppendAsync_SetsRecordIdToMessageIdValueAsync() {
    // Arrange
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);

    var streamId = Guid.NewGuid();
    var messageId = MessageId.New();
    var envelope = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = messageId,
      Payload = new OrderCreatedEvent {
        OrderId = Guid.NewGuid(),
        CustomerName = "Test"
      },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    await eventStore.AppendAsync(streamId, envelope);

    // Assert - Record Id should match the envelope's MessageId
    var record = await context.Set<EventStoreRecord>().SingleAsync(e => e.StreamId == streamId);
    await Assert.That(record.Id).IsEqualTo(messageId.Value);
  }

  /// <summary>
  /// The rewind's origin-order slotting keys on the envelope's origin identity — a replay read
  /// that drops it silently demotes every single-origin stream to local-commit order, which
  /// re-applies a reconciled straggler LAST (its local sequence is arrival-fresh) instead of
  /// slotting it at its origin position.
  /// </summary>
  [Test]
  public async Task ReadPolymorphicAsync_CarriesOriginIdentityFromTheRowAsync() {
    await using var context = CreateDbContext();
    var streamId = Guid.NewGuid();
    var messageId = MessageId.New();
    var originId = Guid.NewGuid();

    var record = new EventStoreRecord {
      Id = messageId.Value,
      StreamId = streamId,
      AggregateId = streamId,
      AggregateType = "TestAggregate",
      Version = 1,
      EventType = TypeNameFormatter.Format(typeof(OrderCreatedEvent)),
      EventData = System.Text.Json.JsonElement.Parse(
        $"{{\"OrderId\":\"{streamId}\",\"CustomerName\":\"Origin\"}}"),
      Metadata = new EnvelopeMetadata { MessageId = messageId, Hops = [CreateTestHop()] },
      CreatedAt = DateTime.UtcNow,
      OriginServiceId = originId,
      OriginCommitSequence = 4242,
    };
    context.Set<EventStoreRecord>().Add(record);
    context.Set<EventBodyRecord>().Add(new EventBodyRecord {
      EventId = record.Id,
      EventData = record.EventData!.Value,
      Metadata = record.Metadata!,
    });
    await context.SaveChangesAsync();
    context.ChangeTracker.Clear();

    await using var readContext = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(readContext);
    var envelopes = new List<MessageEnvelope<IEvent>>();
    await foreach (var env in eventStore.ReadPolymorphicAsync(streamId, null, [typeof(OrderCreatedEvent)])) {
      envelopes.Add(env);
    }

    await Assert.That(envelopes).Count().IsEqualTo(1);
    await Assert.That(envelopes[0].SourceServiceId).IsEqualTo(originId)
      .Because("the row's origin_service_id must ride the replay envelope — origin-order "
               + "slotting is scoped to a single origin's sequence space");
    await Assert.That(envelopes[0].SourceCommitSequence).IsEqualTo(4242L)
      .Because("the row's origin_commit_sequence is the event's true position in its stream");
  }

  /// <summary>
  /// #2800: the version the origin appended a received event at rides the replay read beside its origin sequence, so a
  /// rewind places an event received before its origin stamped it by that version.
  /// </summary>
  [Test]
  public async Task ReadPolymorphicAsync_CarriesTheOriginStreamVersionFromTheRowAsync() {
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var streamId = Guid.NewGuid();
    var versioned = new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.New(),
      Payload = new OrderCreatedEvent { OrderId = streamId, CustomerName = "Versioned" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    };
    await eventStore.AppendAsync(streamId, versioned);
    await context.Database.ExecuteSqlRawAsync(
      "UPDATE wh_event_store SET origin_service_id = {0}, origin_stream_version = 17 WHERE event_id = {1}",
      Guid.NewGuid(), versioned.MessageId.Value);

    await using var readContext = CreateDbContext();
    var envelopes = new List<MessageEnvelope<IEvent>>();
    await foreach (var env in new EFCoreEventStore<WorkCoordinationDbContext>(readContext)
        .ReadPolymorphicAsync(streamId, null, [typeof(OrderCreatedEvent)])) {
      envelopes.Add(env);
    }

    await Assert.That(envelopes.Single().SourceStreamVersion).IsEqualTo(17L)
      .Because("the replay places an event that arrived before its origin's stamp by this version");
  }

  /// <summary>
  /// #2801: the typed read after an event reads the stream in the order it was written and starts after that event's
  /// place in it, never after its id; here every id sorts against the order the events were appended in.
  /// </summary>
  [Test]
  public async Task ReadAsync_ByEventId_ReadsTheStreamInTheOrderItWasWritten_WhateverTheIdsAsync() {
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var streamId = Guid.NewGuid();
    var ids = Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7()).OrderDescending().ToArray();
    foreach (var id in ids) {
      await eventStore.AppendAsync(streamId, new MessageEnvelope<OrderCreatedEvent> {
        MessageId = MessageId.From(id),
        Payload = new OrderCreatedEvent { OrderId = streamId, CustomerName = "Ordered" },
        Hops = [CreateTestHop()],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      });
    }

    var all = new List<Guid>();
    await foreach (var env in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromEventId: null)) {
      all.Add(env.MessageId.Value);
    }
    var afterFirst = new List<Guid>();
    await foreach (var env in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromEventId: ids[0])) {
      afterFirst.Add(env.MessageId.Value);
    }
    var afterSecond = new List<Guid>();
    await foreach (var env in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromEventId: ids[1])) {
      afterSecond.Add(env.MessageId.Value);
    }

    await Assert.That(all).IsEquivalentTo(ids, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(afterFirst).IsEquivalentTo(ids[1..], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("after the first event is the two written after it, though both ids sort below its own");
    await Assert.That(afterSecond).IsEquivalentTo([ids[2]], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  /// <summary>#2801: an anchor the stream does not hold has no place in it, so the read keeps its id rule for it.</summary>
  [Test]
  public async Task ReadAsync_ByEventId_AfterAnEventTheStreamDoesNotHold_ReadsAfterItsIdAsync() {
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var streamId = Guid.NewGuid();
    // Guid.CreateVersion7 orders only by millisecond, so the anchor is minted at a fixed earlier instant: its id sorts first.
    var before = Guid.CreateVersion7(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    var stored = Guid.CreateVersion7();
    await eventStore.AppendAsync(streamId, new MessageEnvelope<OrderCreatedEvent> {
      MessageId = MessageId.From(stored),
      Payload = new OrderCreatedEvent { OrderId = streamId, CustomerName = "Stored" },
      Hops = [CreateTestHop()],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    });

    var read = new List<Guid>();
    await foreach (var env in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromEventId: before)) {
      read.Add(env.MessageId.Value);
    }

    await Assert.That(read).IsEquivalentTo([stored]);
  }

  // === Raw-message append: the hop carries the ambient trace ===

  [Test]
  public async Task AppendAsync_WithRawMessage_UnderAnActivity_StampsItsTraceParentOnTheHopAsync() {
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var streamId = Guid.NewGuid();
    using var activity = new System.Diagnostics.Activity("event-store-append")
      .SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C)
      .Start();

    await eventStore.AppendAsync(streamId, new OrderCreatedEvent { OrderId = streamId, CustomerName = "Traced" });

    var pointer = await context.Set<EventStoreRecord>().SingleAsync(e => e.StreamId == streamId);
    var body = await context.Set<EventBodyRecord>().SingleAsync(b => b.EventId == pointer.Id);
    await Assert.That(body.Metadata.Hops[0].TraceParent).IsEqualTo(activity.Id)
      .Because("an event appended inside a trace must carry that trace, or the event's history loses its cause");
  }

  [Test]
  public async Task AppendAsync_WithRawMessage_OutsideAnyActivity_LeavesTheTraceParentEmptyAsync() {
    await using var context = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var streamId = Guid.NewGuid();
    System.Diagnostics.Activity.Current = null;

    await eventStore.AppendAsync(streamId, new OrderCreatedEvent { OrderId = streamId, CustomerName = "Untraced" });

    var pointer = await context.Set<EventStoreRecord>().SingleAsync(e => e.StreamId == streamId);
    var body = await context.Set<EventBodyRecord>().SingleAsync(b => b.EventId == pointer.Id);
    await Assert.That(body.Metadata.Hops[0].TraceParent).IsNull();
  }

  // === A payload stored as JSON null is refused on every read path ===

  private async Task<(Guid StreamId, Guid EventId)> _seedJsonNullPayloadAsync() {
    await using var context = CreateDbContext();
    var streamId = Guid.NewGuid();
    var messageId = MessageId.New();
    var nullPayload = System.Text.Json.JsonElement.Parse("null");
    var record = new EventStoreRecord {
      Id = messageId.Value,
      StreamId = streamId,
      AggregateId = streamId,
      AggregateType = "TestAggregate",
      Version = 1,
      EventType = TypeNameFormatter.Format(typeof(OrderCreatedEvent)),
      EventData = nullPayload,
      Metadata = new EnvelopeMetadata { MessageId = messageId, Hops = [CreateTestHop()] },
      CreatedAt = DateTime.UtcNow,
    };
    context.Set<EventStoreRecord>().Add(record);
    context.Set<EventBodyRecord>().Add(new EventBodyRecord {
      EventId = record.Id,
      EventData = nullPayload,
      Metadata = record.Metadata!,
    });
    await context.SaveChangesAsync();
    return (streamId, messageId.Value);
  }

  [Test]
  public async Task ReadAsync_WhenAStoredPayloadIsJsonNull_ThrowsNamingTheEventAsync() {
    var (streamId, eventId) = await _seedJsonNullPayloadAsync();
    await using var readContext = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(readContext);

    var thrown = await Assert.That(async () => {
      await foreach (var _ in eventStore.ReadAsync<OrderCreatedEvent>(streamId, fromSequence: 0)) {
        // Draining is the read; the row must be refused rather than yielded as a null event.
      }
    }).Throws<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains(eventId.ToString());
    await Assert.That(thrown.Message).Contains("JSON null");
  }

  [Test]
  public async Task ReadPolymorphicAsync_WhenAStoredPayloadIsJsonNull_ThrowsNamingTheEventAsync() {
    var (streamId, eventId) = await _seedJsonNullPayloadAsync();
    await using var readContext = CreateDbContext();
    var eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(readContext);

    var thrown = await Assert.That(async () => {
      await foreach (var _ in eventStore.ReadPolymorphicAsync(streamId, null, [typeof(OrderCreatedEvent)])) {
        // Draining is the read.
      }
    }).Throws<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains(eventId.ToString());
  }

  /// <summary>
  /// The batched read of a claimed set-based batch (#2246): every stream's events read with at most two statements (one
  /// for the streams read from their start, one for the rest), each stream answered exactly as its own polymorphic read
  /// answers it, from the earliest position it is asked from.
  /// </summary>
  [Test]
  public async Task ReadPolymorphicManyAsync_ReadsEveryStreamAsThePerStreamReadDoesAsync() {
    await using var context = CreateDbContext();
    IEventStore eventStore = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    async Task<List<Guid>> appendAsync(Guid stream, params bool[] created) {
      var ids = new List<Guid>();
      foreach (var isCreated in created) {
        var id = MessageId.New();
        if (isCreated) {
          await eventStore.AppendAsync(stream, new MessageEnvelope<OrderCreatedEvent> {
            MessageId = id,
            Payload = new OrderCreatedEvent { OrderId = stream, CustomerName = "c" },
            DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
            Hops = [CreateTestHop()],
          });
        } else {
          await eventStore.AppendAsync(stream, new MessageEnvelope<OrderShippedEvent> {
            MessageId = id,
            Payload = new OrderShippedEvent { OrderId = stream, TrackingNumber = "t" },
            DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
            Hops = [CreateTestHop()],
          });
        }
        ids.Add(id.Value);
      }
      return ids;
    }
    var (whole, laterFirst, earlierFirst, nullLast, empty) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    var wholeIds = await appendAsync(whole, true, false, true);
    var laterIds = await appendAsync(laterFirst, true, true, true);
    var earlierIds = await appendAsync(earlierFirst, true, true, true);
    var nullIds = await appendAsync(nullLast, true, true);
    (Guid StreamId, Guid? FromEventId)[] asked = [
      (whole, null), (whole, wholeIds[0]),
      (laterFirst, laterIds[1]), (laterFirst, laterIds[0]),
      (earlierFirst, earlierIds[0]), (earlierFirst, earlierIds[1]),
      (nullLast, nullIds[0]), (nullLast, null),
      (empty, null),
    ];
    // Each stream from the earliest position it is asked from; a type not asked for is left out, as the per-stream read
    // leaves it out.
    var earliest = new Dictionary<Guid, Guid?> {
      [whole] = null,
      [laterFirst] = laterIds[0],
      [earlierFirst] = earlierIds[0],
      [nullLast] = null,
      [empty] = null,
    };
    Type[] types = [typeof(OrderCreatedEvent)];
    var perStream = new Dictionary<Guid, List<Guid>>();
    foreach (var (stream, from) in earliest) {
      var ids = new List<Guid>();
      await foreach (var envelope in eventStore.ReadPolymorphicAsync(stream, from, types)) {
        ids.Add(envelope.MessageId.Value);
      }
      perStream[stream] = ids;
    }

    using var statements = new Perspectives.NpgsqlStatementLog(ConnectionString);
    var read = await eventStore.ReadPolymorphicManyAsync(asked, types);

    await Assert.That(read!.Keys).IsEquivalentTo(earliest.Keys);
    foreach (var (stream, ids) in perStream) {
      await Assert.That(read[stream].Select(e => e.MessageId.Value)).IsEquivalentTo(ids, TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because("each stream is answered as its own read answers it, in its order");
    }
    await Assert.That(read[whole].Select(e => e.MessageId.Value)).IsEquivalentTo([wholeIds[0], wholeIds[2]]);
    await Assert.That(read[laterFirst].Select(e => e.MessageId.Value)).IsEquivalentTo(laterIds.Skip(1));
    await Assert.That(read[empty]).IsEmpty();
    await Assert.That(read[whole][0].IsFirstInLocalStream).IsTrue();
    await Assert.That(statements.Matching("wh_event_store").Count).IsEqualTo(2)
      .Because("the streams read from their start take one statement and the rest one more");
    await Assert.That(await eventStore.ReadPolymorphicManyAsync([(empty, null)], types)).IsNotNull();
    await Assert.That(async () => await eventStore.ReadPolymorphicManyAsync(null!, types)).Throws<ArgumentNullException>();
    await Assert.That(async () => await eventStore.ReadPolymorphicManyAsync(asked, null!)).Throws<ArgumentNullException>();
  }

}
