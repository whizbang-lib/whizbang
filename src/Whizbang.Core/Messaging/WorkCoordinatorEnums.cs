// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Flags passed to a work coordinator strategy flush (<see cref="IWorkCoordinatorStrategy.FlushAsync"/>).
/// Multiple flags can be combined using bitwise OR.
/// </summary>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ScopedWorkCoordinatorStrategyTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Messaging/IntervalWorkCoordinatorStrategyTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ImmediateWorkCoordinatorStrategyTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Messaging/OrderedStreamProcessorTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs</tests>
[Flags]
public enum WorkBatchOptions {
  /// <summary>
  /// No special flags.
  /// </summary>
  /// <tests>No tests found</tests>
  None = 0,

  /// <summary>
  /// This work item was just stored in this call (new message).
  /// Indicates immediate processing path vs. orphaned work recovery.
  /// </summary>
  NewlyStored = 1 << 0,

  /// <summary>
  /// This work item was claimed from another failed instance (orphaned work).
  /// Indicates lease expired and work was reassigned.
  /// </summary>
  Orphaned = 1 << 1,

  /// <summary>
  /// Debug mode enabled - completed messages will be kept instead of deleted.
  /// Useful for development and troubleshooting.
  /// </summary>
  /// <tests>No tests found</tests>
  DebugMode = 1 << 2,

  /// <summary>
  /// This message was also written to the event store.
  /// Only applicable for events (implements IEvent).
  /// </summary>
  /// <tests>No tests found</tests>
  FromEventStore = 1 << 3,

  /// <summary>
  /// High priority message - should be processed before normal messages.
  /// Future enhancement for priority queuing.
  /// </summary>
  /// <tests>No tests found</tests>
  HighPriority = 1 << 4,

  /// <summary>
  /// This message is being retried after a previous failure.
  /// Indicates retry path vs. first-time processing.
  /// </summary>
  /// <tests>No tests found</tests>
  RetryAfterFailure = 1 << 5,

  /// <summary>
  /// Asked the removed process_work_batch call to skip claiming orphaned inbox messages.
  /// A flush no longer claims anything (<c>claim_work</c> is owned by <c>ClaimWorker</c>),
  /// so the strategies still pass this flag but nothing reads it.
  /// </summary>
  /// <docs>messaging/work-coordinator#skip-inbox-claiming</docs>
  SkipInboxClaiming = 1 << 6

  // Bits 7-31 reserved for future use
}

/// <summary>
/// Flags tracking which stages of message processing have been completed.
/// Multiple flags can be combined using bitwise OR to track partial completion.
/// This enables retrying only failed stages instead of the entire pipeline.
/// </summary>
/// <tests>tests/Whizbang.Core.Component.Tests/Messaging/OrderedStreamProcessorTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs</tests>
[Flags]
public enum MessageProcessingStatus {
  /// <summary>
  /// No processing stages completed.
  /// </summary>
  /// <tests>No tests found</tests>
  None = 0,

  /// <summary>
  /// Message has been persisted to inbox/outbox table.
  /// First stage of any message processing.
  /// </summary>
  Stored = 1 << 0,

  /// <summary>
  /// Event has been written to the event store (events only).
  /// Occurs during outbox storage (before publishing) or inbox storage (on receipt).
  /// </summary>
  EventStored = 1 << 1,

  /// <summary>
  /// Message has been successfully published to transport (outbox only).
  /// Indicates message left this service via Service Bus/transport.
  /// For outbox messages, this means the message is fully completed and can be deleted.
  /// </summary>
  Published = 1 << 2,

  /// <summary>
  /// The outbox drain has taken the row up to deliver it (outbox only, #3410). Set for a schedule occurrence before its
  /// first delivery, by <see cref="IWorkCoordinator.TakeUpOccurrenceAsync"/>: an occurrence a fire has just stored is
  /// leased to the instance that fired it, and until this is set a cancel of its schedule removes it. It says a delivery
  /// began, not that one is under way; it stays on the row across retries.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#canceling-a-schedule</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageProcessingStatusTests.cs:MessageProcessingStatus_DeliveryStarted_IsTheFourthBitAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:TakeUp_OfAnOccurrenceTheInstanceHolds_MarksIt_AndAnswersTrue_HoweverOftenAsync</tests>
  DeliveryStarted = 1 << 3,

  // Bits 4-14 reserved for future pipeline stages

  /// <summary>
  /// Message processing failed at some stage.
  /// Combined with other flags to indicate which stages succeeded before failure.
  /// For example: (Stored | EventStored | Failed) means storage succeeded but publishing failed.
  /// </summary>
  Failed = 1 << 15

  // Note: perspective processing is tracked separately in wh_perspective_cursors, so perspectives catch up
  // by replaying from the event store.
}
