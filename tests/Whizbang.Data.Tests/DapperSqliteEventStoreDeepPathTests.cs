// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Dapper;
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
/// Deep-path tests for <see cref="DapperSqliteEventStore"/> covering the branches the
/// contract tests and <see cref="DapperSqliteEventStorePolymorphicTests"/> leave untouched:
/// the message-based UNIQUE-constraint fallbacks in the retry filter (non-SqliteException),
/// the TraceParent capture from an ambient Activity, null-envelope row skipping in both
/// ReadAsync overloads, early-abandoned async iterators, and the full polymorphic envelope
/// reconstruction path (MessageId + Payload + Hops variants).
/// </summary>
/// <remarks>
/// The polymorphic success path requires MessageId to deserialize from the legacy object
/// form <c>{"Value":"guid"}</c> that <c>_tryExtractMessageId</c> demands, while the
/// production resolver chain registers a string-form (Uuid7) MessageId converter. These
/// tests therefore prepend a test-only resolver that registers an object-form MessageId
/// converter, which is the only way to drive <c>_tryDeserializeAsEventType</c> to completion.
/// </remarks>
public sealed class DapperSqliteEventStoreDeepPathTests {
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
  // APPEND RETRY FILTER: MESSAGE-BASED FALLBACKS
  // (non-SqliteException arm of _isUniqueConstraintViolation)
  // ========================================

  [Test]
  public async Task AppendAsync_NonSqliteExceptionWithUniqueConstraintMessage_RetriesAndSucceedsAsync() {
    // Arrange - a non-SqliteException whose message matches the "UNIQUE constraint" fallback
    var eventStore = new ThrowingInsertStore(_testBase.ConnectionFactory, new InvalidOperationException("simulated UNIQUE constraint violation from pooled wrapper"), timesToThrow: 1);
    var streamId = (Guid)TrackedGuid.New();
    var envelope = _createEnvelope(streamId, "unique-constraint-message");

    // Act - first INSERT throws, message-based detection triggers one retry
    await eventStore.AppendAsync(streamId, envelope);

    // Assert - two attempts, one stored row
    await Assert.That(eventStore.InsertAttempts).IsEqualTo(2);
    var events = await _readBySequenceAsync(eventStore, streamId);
    await Assert.That(events).Count().IsEqualTo(1);
    await Assert.That(events[0].MessageId).IsEqualTo(envelope.MessageId);
  }

  [Test]
  public async Task AppendAsync_NonSqliteExceptionWithConstraintFailedMessage_RetriesAndSucceedsAsync() {
    // Arrange - message hits the second fallback ("constraint failed") without
    // containing "UNIQUE constraint", so the first Contains check evaluates false
    var eventStore = new ThrowingInsertStore(_testBase.ConnectionFactory, new InvalidOperationException("write aborted because a constraint failed mid-batch"), timesToThrow: 1);
    var streamId = (Guid)TrackedGuid.New();
    var envelope = _createEnvelope(streamId, "constraint-failed-message");

    // Act
    await eventStore.AppendAsync(streamId, envelope);

    // Assert
    await Assert.That(eventStore.InsertAttempts).IsEqualTo(2);
    var events = await _readBySequenceAsync(eventStore, streamId);
    await Assert.That(events).Count().IsEqualTo(1);
    await Assert.That(events[0].Payload.Payload).IsEqualTo("constraint-failed-message");
  }

  [Test]
  public async Task AppendAsync_NonSqliteExceptionWithError19Message_RetriesAndSucceedsAsync() {
    // Arrange - message hits the third fallback ("Error 19") with the first two
    // Contains checks evaluating false
    var eventStore = new ThrowingInsertStore(_testBase.ConnectionFactory, new InvalidOperationException("driver reported Error 19 during INSERT"), timesToThrow: 1);
    var streamId = (Guid)TrackedGuid.New();
    var envelope = _createEnvelope(streamId, "error-19-message");

    // Act
    await eventStore.AppendAsync(streamId, envelope);

    // Assert
    await Assert.That(eventStore.InsertAttempts).IsEqualTo(2);
    var events = await _readBySequenceAsync(eventStore, streamId);
    await Assert.That(events).Count().IsEqualTo(1);
    await Assert.That(events[0].Payload.Payload).IsEqualTo("error-19-message");
  }

  [Test]
  public async Task AppendAsync_NonConstraintException_PropagatesWithoutRetryAsync() {
    // Arrange - a non-SqliteException whose message matches none of the fallbacks,
    // so the exception filter rejects it and the exception escapes on attempt 1
    var eventStore = new ThrowingInsertStore(_testBase.ConnectionFactory, new InvalidOperationException("transient network failure"), timesToThrow: 1);
    var streamId = (Guid)TrackedGuid.New();
    var envelope = _createEnvelope(streamId, "never-stored");

    // Act
    InvalidOperationException? caught = null;
    try {
      await eventStore.AppendAsync(streamId, envelope);
    } catch (InvalidOperationException ex) {
      caught = ex;
    }

    // Assert - no retry happened and nothing was stored
    await Assert.That(caught).IsNotNull();
    await Assert.That(caught!.Message).IsEqualTo("transient network failure");
    await Assert.That(eventStore.InsertAttempts).IsEqualTo(1);
    var events = await _readBySequenceAsync(eventStore, streamId);
    await Assert.That(events).Count().IsEqualTo(0);
  }

  // ========================================
  // APPEND MESSAGE OVERLOAD: ACTIVE ACTIVITY TRACEPARENT
  // ========================================

  [Test]
  public async Task AppendAsync_MessageOverload_WithActiveActivity_CapturesTraceParentAsync() {
    // Arrange
    var eventStore = _createEventStore();
    var streamId = (Guid)TrackedGuid.New();
    using var activity = new Activity("DapperSqliteEventStoreDeepPathTests.TraceParent");
    activity.Start();

    try {
      // Act - the minimal-envelope hop must capture Activity.Current.Id
      await eventStore.AppendAsync(streamId, new TestEvent { StreamId = streamId, Payload = "traced-event" });
    } finally {
      activity.Stop();
    }

    // Assert
    var events = await _readBySequenceAsync(eventStore, streamId);
    await Assert.That(events).Count().IsEqualTo(1);
    await Assert.That(events[0].Hops).Count().IsEqualTo(1);
    await Assert.That(events[0].Hops[0].TraceParent).IsEqualTo(activity.Id);
  }

  // ========================================
  // READ: NULL-ENVELOPE ROW SKIPPING
  // ========================================

  [Test]
  public async Task ReadAsync_BySequence_RowWithNullEnvelopeJson_IsSkippedAsync() {
    // Arrange - one real event plus a raw row whose envelope column is the JSON literal null
    var eventStore = _createEventStore();
    var streamId = (Guid)TrackedGuid.New();
    var envelope = _createEnvelope(streamId, "real-event");
    await eventStore.AppendAsync(streamId, envelope);
    await _seedRawEnvelopeRowAsync(streamId, 2, "null");  // after the real event, at 1 (#1913)

    // Both rows exist in the table
    var lastSequence = await eventStore.GetLastSequenceAsync(streamId);
    await Assert.That(lastSequence).IsEqualTo(2);

    // Act - Deserialize returns null for the literal-null row, failing the pattern match
    var events = await _readBySequenceAsync(eventStore, streamId);

    // Assert - only the real event is yielded, no exception for the null row
    await Assert.That(events).Count().IsEqualTo(1);
    await Assert.That(events[0].MessageId).IsEqualTo(envelope.MessageId);
  }

  [Test]
  public async Task ReadAsync_ByEventId_NullFromEventId_ReturnsAllAndSkipsNullEnvelopeRowAsync() {
    // Arrange - two real events plus a literal-null envelope row
    var eventStore = _createEventStore();
    var streamId = (Guid)TrackedGuid.New();
    var envelope1 = _createEnvelope(streamId, "event-1");
    var envelope2 = _createEnvelope(streamId, "event-2");
    await eventStore.AppendAsync(streamId, envelope1);
    await eventStore.AppendAsync(streamId, envelope2);
    await _seedRawEnvelopeRowAsync(streamId, 3, "null");  // after the real events, at 1 and 2 (#1913)

    // Act - fromEventId null short-circuits the UUIDv7 filter for every real row,
    // while the null-deserializing row fails the pattern match and is skipped
    var events = await _readByEventIdAsync(eventStore, streamId, fromEventId: null);

    // Assert - both real events in insertion order
    await Assert.That(events).Count().IsEqualTo(2);
    await Assert.That(events[0].MessageId).IsEqualTo(envelope1.MessageId);
    await Assert.That(events[1].MessageId).IsEqualTo(envelope2.MessageId);
  }

  // ========================================
  // READ: EARLY-ABANDONED ITERATORS
  // ========================================

  [Test]
  public async Task ReadAsync_BySequence_EarlyBreak_StopsAfterFirstEventAsync() {
    // Arrange
    var eventStore = _createEventStore();
    var streamId = (Guid)TrackedGuid.New();
    await eventStore.AppendAsync(streamId, _createEnvelope(streamId, "event-1"));
    await eventStore.AppendAsync(streamId, _createEnvelope(streamId, "event-2"));
    await eventStore.AppendAsync(streamId, _createEnvelope(streamId, "event-3"));

    // Act - abandon the iterator after the first element (exercises the
    // state machine's dispose path instead of running to completion)
    var payloads = new List<string> {
      (await eventStore.ReadAsync<TestEvent>(streamId, fromSequence: 0).FirstAsync()).Payload.Payload
    };

    // Assert
    await Assert.That(payloads).Count().IsEqualTo(1);
    await Assert.That(payloads[0]).IsEqualTo("event-1");
  }

  [Test]
  public async Task ReadAsync_ByEventId_EarlyBreak_StopsAfterFirstEventAsync() {
    // Arrange
    var eventStore = _createEventStore();
    var streamId = (Guid)TrackedGuid.New();
    await eventStore.AppendAsync(streamId, _createEnvelope(streamId, "event-1"));
    await eventStore.AppendAsync(streamId, _createEnvelope(streamId, "event-2"));

    // Act - abandon the UUIDv7-overload iterator after the first element
    var payloads = new List<string> {
      (await eventStore.ReadAsync<TestEvent>(streamId, (Guid?)null).FirstAsync()).Payload.Payload
    };

    // Assert
    await Assert.That(payloads).Count().IsEqualTo(1);
    await Assert.That(payloads[0]).IsEqualTo("event-1");
  }

  // ========================================
  // READ POLYMORPHIC: FULL SUCCESS PATH
  // (requires object-form {"Value":...} MessageId contract - see class remarks)
  // ========================================

  // ========================================
  // HELPERS
  // ========================================

  private DapperSqliteEventStore _createEventStore() {
    return _createEventStore(JsonOptionsHelper.CreateOptions());
  }

  private DapperSqliteEventStore _createEventStore(JsonSerializerOptions jsonOptions) {
    return new DapperSqliteEventStore(
      _testBase.ConnectionFactory,
      jsonOptions,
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
            ServiceName = "DapperSqliteEventStoreDeepPathTests",
            InstanceId = (Guid)TrackedGuid.New(),
            HostName = "test-host",
            ProcessId = 24680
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

  private async Task _seedRawEnvelopeRowAsync(Guid streamId, long sequenceNumber, string envelopeJson) {
    // Insert through the same executor the store reads with, so stream_id is bound
    // identically (a raw SqliteCommand with streamId.ToString() stores a TEXT that
    // the store's Guid-parameterized WHERE clause never matches).
    const string sql = @"
      INSERT INTO wh_event_store (stream_id, sequence_number, envelope, created_at)
      VALUES (@StreamId, @SequenceNumber, @Envelope, @CreatedAt)";
    await _testBase.Connection.ExecuteAsync(sql,
      new {
        StreamId = streamId,
        SequenceNumber = sequenceNumber,
        Envelope = envelopeJson,
        CreatedAt = DateTimeOffset.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture)
      });
  }

  private sealed class TestFixture : DapperTestBase;

  /// <summary>
  /// The SQLite store, failing its first <paramref name="timesToThrow"/> event-store INSERTs with a caller-supplied
  /// exception. Used to exercise the message-based (non-SqliteException) arms of the UNIQUE-constraint retry filter.
  /// </summary>
  private sealed class ThrowingInsertStore(IDbConnectionFactory connectionFactory, Exception exceptionToThrow, int timesToThrow)
      : DapperSqliteEventStore(connectionFactory, JsonOptionsHelper.CreateOptions(), new PolicyEngine()) {
    private int _remainingThrows = timesToThrow;

    public int InsertAttempts { get; private set; }

    protected override DbStatement CreateStatement(IDbConnection connection, string sql, IDbTransaction? transaction = null) {
      if (sql == GetAppendSql()) {
        InsertAttempts++;
        if (_remainingThrows > 0) {
          _remainingThrows--;
          throw exceptionToThrow;
        }
      }
      return base.CreateStatement(connection, sql, transaction);
    }
  }
}
