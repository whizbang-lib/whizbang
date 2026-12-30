// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Default implementation of <see cref="IWorkChannelWriter"/>: raises each signal to its subscribers.
/// Registered as singleton - shared between dispatcher/strategy and background worker.
/// </summary>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkChannelWriterCoverageTests.cs</tests>
public class WorkChannelWriter : IWorkChannelWriter {
  /// <inheritdoc />
  public event Action? OnNewWorkAvailable;

  /// <inheritdoc />
  public void SignalNewWorkAvailable() => OnNewWorkAvailable?.Invoke();

  /// <inheritdoc />
  public event Action? OnNewPerspectiveWorkAvailable;

  /// <inheritdoc />
  public void SignalNewPerspectiveWorkAvailable() => OnNewPerspectiveWorkAvailable?.Invoke();
}
