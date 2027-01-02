// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// The in-process signal that newly stored work is ready: the strategies raise it after a flush, and the claim loop
/// wakes on it instead of waiting for its next poll.
/// Implementations are typically singleton and shared between the strategy and worker layers.
/// </summary>
/// <remarks>
/// No work travels through this type. It once also carried claimed outbox rows to the channel-based outbox publisher,
/// which is removed (#3397); outbox rows are published per stream by <c>OutboxDrainWorker</c>, which is fed stream
/// ids through <see cref="IOutboxDrainChannel"/>. It once also declared a perspective signal that nothing raised,
/// removed with it; the perspective worker wakes on its channels and on the perspective NOTIFY signal.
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
}
