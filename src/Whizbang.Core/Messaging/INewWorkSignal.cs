// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// The in-process signals that newly stored work is ready: the strategies raise them after a flush, and the claim
/// loop and the perspective worker wake on them instead of waiting for their next poll.
/// Implementations are typically singleton and shared between the strategy and worker layers.
/// </summary>
/// <remarks>
/// No work travels through this type. It once also carried claimed outbox rows to the channel-based outbox publisher,
/// which is removed (#3397); outbox rows are published per stream by <c>OutboxDrainWorker</c>, which is fed stream
/// ids through <see cref="IOutboxDrainChannel"/>.
/// </remarks>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/NewWorkSignalCoverageTests.cs</tests>
/// <docs>messaging/outbox-pattern</docs>
public interface INewWorkSignal {
  /// <summary>
  /// Event raised when new outbox or inbox work has been stored and is ready for processing.
  /// The claim loop subscribes to claim immediately.
  /// </summary>
  /// <docs>operations/workers/process-work-batch-lease-semantics#adaptive-poll-interval</docs>
  event Action? OnNewWorkAvailable;

  /// <summary>
  /// Fires <see cref="OnNewWorkAvailable"/> to wake the claim loop immediately.
  /// Called by strategies after flushing new messages to the database.
  /// </summary>
  void SignalNewWorkAvailable();

  /// <summary>
  /// Event raised when new perspective events have been stored and are ready for processing.
  /// The perspective worker subscribes to wake its processing loop immediately.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#immediate-poll</docs>
  event Action? OnNewPerspectiveWorkAvailable;

  /// <summary>
  /// Fires <see cref="OnNewPerspectiveWorkAvailable"/> to wake the perspective worker immediately.
  /// Called by strategies after flushing new perspective events to the database.
  /// </summary>
  void SignalNewPerspectiveWorkAvailable();
}
