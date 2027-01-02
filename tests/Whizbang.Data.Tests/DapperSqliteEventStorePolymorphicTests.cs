// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Policies;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Dapper.Sqlite;
using Whizbang.Testing.Contracts;

namespace Whizbang.Data.Tests;

#pragma warning disable CA1707, IDE1006

/// <summary>
/// Targeted tests for <see cref="DapperSqliteEventStore"/> covering the paths the
/// shared contract tests skip on SQLite: the message-overload AppendAsync (minimal
/// envelope creation), the UNIQUE-constraint retry loop, the UUIDv7-based ReadAsync
/// overload, and the reads of several types it refuses.
/// </summary>
public sealed class DapperSqliteEventStorePolymorphicTests {
  private DapperTestBase _testBase = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    _testBase = new TestFixture();
    await _testBase.SetupAsync();
  }

  [After(Test)]
  public void Cleanup() {
    _testBase?.Cleanup();
  }

  // ========================================
  // APPEND: MESSAGE OVERLOAD (MINIMAL ENVELOPE)
  // ========================================

  [Test]
  public async Task AppendAsync_MessageOverload_StoresEventWithMinimalEnvelopeAsync() {
    // Arrange
    var eventStore = _createEventStore();
    var streamId = Guid.NewGuid();
    var message = new TestEvent { StreamId = streamId, Payload = "minimal-envelope-event" };

    // Act - raw message overload creates the envelope internally
    await eventStore.AppendAsync(streamId, message);

    // Assert - read back and verify the store-generated envelope shape
    var events = await _readBySequenceAsync(eventStore, streamId);
    await Assert.That(events).Count().IsEqualTo(1);

    var stored = events[0];
    await Assert.That(stored.Payload.StreamId).IsEqualTo(streamId);
    await Assert.That(stored.Payload.Payload).IsEqualTo("minimal-envelope-event");
    await Assert.That(stored.MessageId.Value).IsNotEqualTo(Guid.Empty);
    await Assert.That(stored.MessageId.Value.Version).IsEqualTo(7);
    await Assert.That(stored.Hops).Count().IsEqualTo(1);
    await Assert.That(stored.Hops[0].ServiceInstance.ServiceName).IsEqualTo("Unknown");
    await Assert.That(stored.Hops[0].ServiceInstance.InstanceId).IsEqualTo(Guid.Empty);
    await Assert.That(stored.DispatchContext.Mode).IsEqualTo(DispatchModes.Local);
    await Assert.That(stored.DispatchContext.Source).IsEqualTo(MessageSource.Local);
  }

  [Test]
  public async Task AppendAsync_MessageOverload_WithNullMessage_ShouldThrowAsync() {
    // Arrange
    var eventStore = _createEventStore();
    var streamId = Guid.NewGuid();

    // Act & Assert - cast to TestEvent selects the raw-message overload
    await Assert.That(() => eventStore.AppendAsync(streamId, (TestEvent)null!))
      .ThrowsExactly<ArgumentNullException>();
  }

  [Test]
  public async Task AppendAsync_MessageOverload_GeneratesUniqueMessageIdsAsync() {
    // Arrange
    var eventStore = _createEventStore();
    var streamId = Guid.NewGuid();

    // Act
    await eventStore.AppendAsync(streamId, new TestEvent { StreamId = streamId, Payload = "first" });
    await eventStore.AppendAsync(streamId, new TestEvent { StreamId = streamId, Payload = "second" });

    // Assert - each append creates its own envelope with a fresh MessageId
    var events = await _readBySequenceAsync(eventStore, streamId);
    await Assert.That(events).Count().IsEqualTo(2);
    await Assert.That(events[0].MessageId).IsNotEqualTo(events[1].MessageId);
    await Assert.That(events[0].Payload.Payload).IsEqualTo("first");
    await Assert.That(events[1].Payload.Payload).IsEqualTo("second");
  }

  // ========================================
  // APPEND: UNIQUE CONSTRAINT RETRY
  // ========================================

  [Test]
  public async Task AppendAsync_UniqueConstraintViolation_RetriesWithNextSequenceNumberAsync() {
    // Arrange - a simulated concurrent writer injects a competing row with the same sequence number
    // immediately before the store's own INSERT, forcing one UNIQUE violation
    var eventStore = new ConflictInjectingStore(_testBase.ConnectionFactory, conflictsToInject: 1);
    var streamId = Guid.NewGuid();
    var envelope = _createEnvelope(streamId, "retried-event");

    // Act - must succeed on the second attempt with the next sequence number
    await eventStore.AppendAsync(streamId, envelope);

    // Assert - two INSERT attempts were made (failed + retried)
    await Assert.That(eventStore.EventStoreInsertAttempts).IsEqualTo(2);

    // Both rows exist: the injected conflict row at sequence 1 (a new stream starts at 1, #1913) and the retried row at 2
    var events = await _readBySequenceAsync(eventStore, streamId);
    await Assert.That(events).Count().IsEqualTo(2);
    await Assert.That(events[0].MessageId).IsEqualTo(envelope.MessageId);
    await Assert.That(events[1].MessageId).IsEqualTo(envelope.MessageId);

    var lastSequence = await eventStore.GetLastSequenceAsync(streamId);
    await Assert.That(lastSequence).IsEqualTo(2);
  }

  [Test]
  public async Task AppendAsync_UniqueConstraintViolationsExhaustRetries_ThrowsInvalidOperationExceptionAsync() {
    // Arrange - every attempt collides, so all 10 retries are exhausted
    var eventStore = new ConflictInjectingStore(_testBase.ConnectionFactory, conflictsToInject: int.MaxValue);
    var streamId = Guid.NewGuid();
    var envelope = _createEnvelope(streamId, "never-lands");

    // Act
    InvalidOperationException? caught = null;
    try {
      await eventStore.AppendAsync(streamId, envelope);
    } catch (InvalidOperationException ex) {
      caught = ex;
    }

    // Assert - retries exhausted with the last SqliteException preserved as inner
    await Assert.That(caught).IsNotNull();
    await Assert.That(caught!.Message).Contains("after 10 attempts");
    await Assert.That(caught.InnerException is SqliteException).IsTrue();
    await Assert.That(eventStore.EventStoreInsertAttempts).IsEqualTo(10);
  }

  // ========================================
  // READ: UUIDv7 fromEventId OVERLOAD
  // ========================================

  [Test]
  public async Task ReadAsync_ByEventId_FromMidStream_ReturnsOnlyLaterEventsInOrderAsync() {
    // Arrange - MessageId.New() is monotonic UUIDv7, so append order == id order
    var eventStore = _createEventStore();
    var streamId = Guid.NewGuid();
    var envelope1 = _createEnvelope(streamId, "event-1");
    var envelope2 = _createEnvelope(streamId, "event-2");
    var envelope3 = _createEnvelope(streamId, "event-3");

    await eventStore.AppendAsync(streamId, envelope1);
    await eventStore.AppendAsync(streamId, envelope2);
    await eventStore.AppendAsync(streamId, envelope3);

    // Act - read strictly after the first event's id
    var events = await _readByEventIdAsync(eventStore, streamId, envelope1.MessageId.Value);

    // Assert - only the two later events, in order
    await Assert.That(events).Count().IsEqualTo(2);
    await Assert.That(events[0].MessageId).IsEqualTo(envelope2.MessageId);
    await Assert.That(events[0].Payload.Payload).IsEqualTo("event-2");
    await Assert.That(events[1].MessageId).IsEqualTo(envelope3.MessageId);
    await Assert.That(events[1].Payload.Payload).IsEqualTo("event-3");
  }

  [Test]
  public async Task ReadAsync_ByEventId_FromLastEvent_ReturnsEmptyAsync() {
    // Arrange
    var eventStore = _createEventStore();
    var streamId = Guid.NewGuid();
    var envelope1 = _createEnvelope(streamId, "event-1");
    var envelope2 = _createEnvelope(streamId, "event-2");

    await eventStore.AppendAsync(streamId, envelope1);
    await eventStore.AppendAsync(streamId, envelope2);

    // Act - nothing exists after the last event's id
    var events = await _readByEventIdAsync(eventStore, streamId, envelope2.MessageId.Value);

    // Assert
    await Assert.That(events).Count().IsEqualTo(0);
  }

  // ========================================
  // HOPS + METADATA ROUND-TRIP
  // ========================================

  [Test]
  public async Task AppendAndReadAsync_HopsAndMetadata_RoundTripWithFullFidelityAsync() {
    // Arrange
    var eventStore = _createEventStore();
    var streamId = Guid.NewGuid();
    var correlationId = CorrelationId.New();
    var instanceId = Guid.NewGuid();
    var timestamp = new DateTimeOffset(2026, 3, 14, 9, 26, 53, 589, TimeSpan.Zero);

    using var metadataDoc = JsonDocument.Parse("""{"tag":"gold","attempt":3}""");
    var metadata = new Dictionary<string, JsonElement> {
      ["tag"] = metadataDoc.RootElement.GetProperty("tag").Clone(),
      ["attempt"] = metadataDoc.RootElement.GetProperty("attempt").Clone()
    };

    var envelope = new MessageEnvelope<TestEvent> {
      MessageId = MessageId.New(),
      Payload = new TestEvent { StreamId = streamId, Payload = "hop-fidelity" },
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          CorrelationId = correlationId,
          ServiceInstance = new ServiceInstanceInfo {
            ServiceName = "PolymorphicTests",
            InstanceId = instanceId,
            HostName = "test-host",
            ProcessId = 4242
          },
          Timestamp = timestamp,
          Topic = "orders-topic",
          StreamId = streamId.ToString(),
          PartitionIndex = 7,
          SequenceNumber = 99,
          ExecutionStrategy = "SerialExecutor",
          Metadata = metadata,
          Duration = TimeSpan.FromMilliseconds(125),
          TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox }
    };

    // Act
    await eventStore.AppendAsync(streamId, envelope);
    var events = await _readBySequenceAsync(eventStore, streamId);

    // Assert - envelope-level fidelity
    await Assert.That(events).Count().IsEqualTo(1);
    var stored = events[0];
    await Assert.That(stored.MessageId).IsEqualTo(envelope.MessageId);
    await Assert.That(stored.DispatchContext.Mode).IsEqualTo(DispatchModes.Outbox);
    await Assert.That(stored.DispatchContext.Source).IsEqualTo(MessageSource.Outbox);
    await Assert.That(stored.Hops).Count().IsEqualTo(1);

    // Hop-level fidelity
    var storedHop = stored.Hops[0];
    await Assert.That(storedHop.Type).IsEqualTo(HopType.Current);
    await Assert.That(storedHop.CorrelationId!.Value.Value).IsEqualTo(correlationId.Value);
    await Assert.That(storedHop.ServiceInstance.ServiceName).IsEqualTo("PolymorphicTests");
    await Assert.That(storedHop.ServiceInstance.InstanceId).IsEqualTo(instanceId);
    await Assert.That(storedHop.ServiceInstance.HostName).IsEqualTo("test-host");
    await Assert.That(storedHop.ServiceInstance.ProcessId).IsEqualTo(4242);
    await Assert.That(storedHop.Timestamp).IsEqualTo(timestamp);
    await Assert.That(storedHop.Topic).IsEqualTo("orders-topic");
    await Assert.That(storedHop.StreamId).IsEqualTo(streamId.ToString());
    await Assert.That(storedHop.PartitionIndex).IsEqualTo(7);
    await Assert.That(storedHop.SequenceNumber).IsEqualTo(99);
    await Assert.That(storedHop.ExecutionStrategy).IsEqualTo("SerialExecutor");
    await Assert.That(storedHop.Duration).IsEqualTo(TimeSpan.FromMilliseconds(125));
    await Assert.That(storedHop.TraceParent).IsEqualTo("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");

    // Metadata fidelity
    await Assert.That(storedHop.Metadata).IsNotNull();
    await Assert.That(storedHop.Metadata!["tag"].GetString()).IsEqualTo("gold");
    await Assert.That(storedHop.Metadata!["attempt"].GetInt32()).IsEqualTo(3);
  }

  [Test]
  public async Task HasStreamEventsBefore_WithoutAnOverride_AnswersNoHistoryAsync() {
    var store = _createEventStore();
    var streamId = Guid.NewGuid();

    await Assert.That(await store.HasStreamEventsBeforeAsync(streamId, Guid.CreateVersion7())).IsFalse()
      .Because("a driver that does not implement the history probe reports no history, so resurrection stays off rather than guessing");
    await Assert.That(await store.HasStreamEventsBeforeAsync(streamId, Guid.CreateVersion7(), [typeof(object)])).IsFalse();
  }

  // ========================================
  // READS OF SEVERAL TYPES
  // ========================================

  /// <summary>
  /// This store keeps no type name beside an event, so it can't say which of several types one is, and it used to answer a
  /// stream it had written with no events. Every such read says so instead, before anything is enumerated.
  /// </summary>
  [Test]
  public async Task AReadOfSeveralTypes_IsRefused_WithWhatToDoInsteadAsync() {
    var eventStore = _createEventStore();
    var streamId = Guid.NewGuid();
    await eventStore.AppendAsync(streamId, _createEnvelope(streamId, "stored"));
    Type[] types = [typeof(TestEvent), typeof(TestResponse)];

    await Assert.That(() => eventStore.ReadPolymorphicAsync(streamId, null, types)).ThrowsExactly<NotSupportedException>().WithMessageMatching("*ReadAsync*PostgreSQL*");
    await Assert.That(() => eventStore.DeserializeStreamEvents([], types)).ThrowsExactly<NotSupportedException>().WithMessageMatching("*ReadAsync*PostgreSQL*");
    await Assert.That(async () => await eventStore.GetEventsBetweenPolymorphicAsync(streamId, null, Guid.NewGuid(), types)).ThrowsExactly<NotSupportedException>();
    await Assert.That(async () => await eventStore.GetEventsBetweenAsync<TestEvent>(streamId, null, Guid.NewGuid())).ThrowsExactly<NotSupportedException>();
  }

  // ========================================
  // HELPERS
  // ========================================

  private DapperSqliteEventStore _createEventStore() {
    return new DapperSqliteEventStore(
      _testBase.ConnectionFactory,
      JsonOptionsHelper.CreateOptions(),
      new PolicyEngine());
  }

  private static MessageEnvelope<TestEvent> _createEnvelope(Guid streamId, string payload) {
    return new MessageEnvelope<TestEvent> {
      MessageId = MessageId.New(),
      Payload = new TestEvent { StreamId = streamId, Payload = payload },
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          ServiceInstance = new ServiceInstanceInfo {
            ServiceName = "DapperSqliteEventStorePolymorphicTests",
            InstanceId = Guid.NewGuid(),
            HostName = "test-host",
            ProcessId = 12345
          }
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
  }

  private static async Task<List<MessageEnvelope<TestEvent>>> _readBySequenceAsync(
    DapperSqliteEventStore eventStore, Guid streamId) {
    var events = new List<MessageEnvelope<TestEvent>>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId, fromSequence: 0)) {
      events.Add(evt);
    }
    return events;
  }

  private static async Task<List<MessageEnvelope<TestEvent>>> _readByEventIdAsync(
    DapperSqliteEventStore eventStore, Guid streamId, Guid? fromEventId) {
    var events = new List<MessageEnvelope<TestEvent>>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId, fromEventId)) {
      events.Add(evt);
    }
    return events;
  }

  private sealed class TestFixture : DapperTestBase;

  /// <summary>
  /// The SQLite store with a simulated concurrent writer: its event-store INSERT runs twice in one command, so the first
  /// run claims the sequence number (and stays, as a concurrent writer's row would) and the store's own run hits the
  /// UNIQUE constraint and enters its retry loop.
  /// </summary>
  private sealed class ConflictInjectingStore(IDbConnectionFactory connectionFactory, int conflictsToInject)
      : DapperSqliteEventStore(connectionFactory, JsonOptionsHelper.CreateOptions(), new PolicyEngine()) {
    private int _remainingConflicts = conflictsToInject;

    public int EventStoreInsertAttempts { get; private set; }

    protected override DbStatement CreateStatement(IDbConnection connection, string sql, IDbTransaction? transaction = null) {
      if (sql == GetAppendSql()) {
        EventStoreInsertAttempts++;
        if (_remainingConflicts > 0) {
          _remainingConflicts--;
          sql = sql + ";" + sql;
        }
      }
      return base.CreateStatement(connection, sql, transaction);
    }
  }
}
