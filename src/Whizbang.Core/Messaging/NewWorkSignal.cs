// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Default implementation of <see cref="INewWorkSignal"/>: raises the signal to its subscribers.
/// Registered as singleton - shared between dispatcher/strategy and background worker.
/// </summary>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/NewWorkSignalCoverageTests.cs</tests>
public class NewWorkSignal : INewWorkSignal {
  /// <inheritdoc />
  public event Action? OnNewWorkAvailable;

  /// <inheritdoc />
  public void SignalNewWorkAvailable() => OnNewWorkAvailable?.Invoke();
}
