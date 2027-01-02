// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// How a receptor declared <see cref="LongRunningAttribute"/> is run. The mode is always written out, so a declaration
/// keeps its meaning when another mode is added.
/// </summary>
/// <docs>fundamentals/receptors/long-running-receptors</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LongRunningDeclarationTests.cs</tests>
public enum LongRunningExecution {
  /// <summary>
  /// The receptor runs where it is registered, in its message's turn on its stream, and may run for the declaration's
  /// stated maximum: an inbox row keeps its lease for that long, and the handler's token is canceled at it.
  /// </summary>
  Inline = 0,
}
