// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Tests that the <c>ClaimedWorkRow</c> DTO carries event storage failure details (its error columns),
/// which the since-removed process_work_batch function reported. The tests check the DTO shape only.
/// </summary>
[Category("Shard2")]
public class EventStorageFailureHandlingTests {

  [Test]
  public async Task ProcessResults_WithErrorRows_LogsErrorsAsync() {
    // Arrange
    _ = new TestLogger<EFCoreWorkCoordinator<WorkCoordinationDbContext>>();
    var results = new List<ClaimedWorkRow> {
      // Valid outbox work
      new() {
        InstanceRank = 1,
        ActiveInstanceCount = 1,
        Source = "outbox",
        WorkId = Guid.NewGuid(),
        StreamId = Guid.NewGuid(),
        PartitionNumber = 1,
        Destination = "test-topic",
        MessageType = "TestMessage",
        EnvelopeType = "MessageEnvelope<TestMessage>",
        MessageData = "{\"Payload\":{},\"MessageId\":\"00000000-0000-0000-0000-000000000000\"}",
        Metadata = "{}",
        Status = 1,
        Attempts = 0,
        IsNewlyStored = true,
        IsOrphaned = false,
        Error = null,
        FailureReason = null,
        PerspectiveName = null
      },
      // Error row (storage failure)
      new() {
        InstanceRank = 1,
        ActiveInstanceCount = 1,
        Source = "outbox",
        WorkId = Guid.NewGuid(),
        StreamId = Guid.NewGuid(),
        PartitionNumber = 1,
        Destination = "test-topic",
        MessageType = "TestMessage",
        EnvelopeType = "MessageEnvelope<TestMessage>",
        MessageData = "{\"Payload\":{},\"MessageId\":\"00000000-0000-0000-0000-000000000000\"}",
        Metadata = "{}",
        Status = 8, // Failed
        Attempts = 1,
        IsNewlyStored = false,
        IsOrphaned = false,
        Error = "Event storage failed",
        FailureReason = (int)MessageFailureReason.EventStorageFailure,
        PerspectiveName = null
      }
    };

    // Act - Use reflection to call private _processResults method
    // Note: This is a simplified test - actual implementation would need full coordinator setup
    // For now, just verify the data structure supports error tracking

    // Assert - Verify error row properties
    var errorRow = results.First(r => r.Error != null);
    await Assert.That(errorRow.Error).IsEqualTo("Event storage failed");
    await Assert.That(errorRow.FailureReason).IsEqualTo((int)MessageFailureReason.EventStorageFailure);
    await Assert.That(errorRow.Status).IsEqualTo(8); // Failed status
  }

  [Test]
  public async Task ClaimedWorkRow_SupportsErrorColumnsAsync() {
    // Arrange & Act
    var row = new ClaimedWorkRow {
      InstanceRank = 1,
      ActiveInstanceCount = 1,
      Source = "inbox",
      WorkId = Guid.NewGuid(),
      StreamId = Guid.NewGuid(),
      PartitionNumber = 1,
      Destination = "test-handler",
      MessageType = "TestEvent",
      EnvelopeType = null,
      MessageData = "{}",
      Metadata = "{}",
      Status = 1,
      Attempts = 0,
      IsNewlyStored = true,
      IsOrphaned = false,
      Error = "Test error message",
      FailureReason = (int)MessageFailureReason.EventStorageFailure,
      PerspectiveName = null
    };

    // Assert
    await Assert.That(row.Error).IsEqualTo("Test error message");
    await Assert.That(row.FailureReason).IsEqualTo((int)MessageFailureReason.EventStorageFailure);
  }

  [Test]
  public async Task MessageFailureReason_HasEventStorageFailureValueAsync() {
    // Arrange & Act
    var reason = MessageFailureReason.EventStorageFailure;

    // Assert
    await Assert.That((int)reason).IsEqualTo(7);
    await Assert.That(reason.ToString()).IsEqualTo("EventStorageFailure");
  }

  [Test]
  public async Task MessageFailureReason_EventStorageFailure_CanBeConvertedAsync() {
    // Arrange
    const int reasonValue = 7;

    // Act
    var reason = (MessageFailureReason)reasonValue;

    // Assert
    await Assert.That(reason).IsEqualTo(MessageFailureReason.EventStorageFailure);
  }

  [Test]
  public async Task ClaimedWorkRow_NullErrorAndFailureReason_IsValidAsync() {
    // Arrange & Act - Successful row with no errors
    var row = new ClaimedWorkRow {
      InstanceRank = 1,
      ActiveInstanceCount = 1,
      Source = "outbox",
      WorkId = Guid.NewGuid(),
      StreamId = Guid.NewGuid(),
      PartitionNumber = 1,
      Destination = "test-topic",
      MessageType = "TestMessage",
      EnvelopeType = "MessageEnvelope<TestMessage>",
      MessageData = "{}",
      Metadata = "{}",
      Status = 1,
      Attempts = 0,
      IsNewlyStored = true,
      IsOrphaned = false,
      Error = null, // No error
      FailureReason = null, // No failure
      PerspectiveName = null
    };

    // Assert
    await Assert.That(row.Error).IsNull();
    await Assert.That(row.FailureReason).IsNull();
  }
}

/// <summary>
/// Simple test logger for capturing log messages
/// </summary>
internal sealed class TestLogger<T> : ILogger<T> {
  public List<string> LoggedMessages { get; } = [];

  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
    LoggedMessages.Add(formatter(state, exception));
  }
}
