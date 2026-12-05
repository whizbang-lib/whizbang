// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode.Fleet;

/// <summary>
/// Handles a framework message the control topic carries besides the operating mode's own (#2847: the consumer
/// directory's advertisements). The control-topic worker reads a message of <see cref="MessageType"/> and hands it
/// here; a message no handler and no operating-mode type claims is logged and ignored.
/// </summary>
/// <docs>messaging/addressed-delivery#the-advertisement</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Addressing/ConsumerDirectoryWorkerTests.cs</tests>
public interface IControlTopicMessageHandler {
  /// <summary>The payload type this handler takes.</summary>
  Type MessageType { get; }

  /// <summary>Handles one message of <see cref="MessageType"/>.</summary>
  /// <param name="message">The message.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  Task HandleAsync(object message, CancellationToken cancellationToken);
}
