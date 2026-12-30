// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// A receptor's long-running declaration as the registry carries it (<see cref="ReceptorInfo.LongRunning"/>): what
/// <see cref="LongRunningAttribute"/> says on a compiled receptor, and what a runtime registration states through
/// <see cref="IReceptorRegistry.Register{TMessage}(IReceptor{TMessage}, LifecycleStage, LongRunningDeclaration)"/>.
/// </summary>
/// <remarks>
/// The maximum is always positive: "no maximum" cannot be declared, so a handler that never returns is still canceled
/// and its message retried.
/// </remarks>
/// <docs>fundamentals/receptors/long-running-receptors</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LongRunningDeclarationTests.cs</tests>
public sealed record LongRunningDeclaration {
  /// <summary>Creates a declaration.</summary>
  /// <param name="execution">How the receptor is run.</param>
  /// <param name="maxDuration">The longest the receptor may run; above zero.</param>
  /// <exception cref="ArgumentOutOfRangeException">The mode does not exist, or the maximum is not positive.</exception>
  public LongRunningDeclaration(LongRunningExecution execution, TimeSpan maxDuration) {
    if (execution != LongRunningExecution.Inline) {
      throw new ArgumentOutOfRangeException(nameof(execution), execution, "The long-running execution mode is not one this version knows.");
    }
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxDuration, TimeSpan.Zero);
    Execution = execution;
    MaxDuration = maxDuration;
  }

  /// <summary>How the receptor is run.</summary>
  public LongRunningExecution Execution { get; }

  /// <summary>The longest the receptor may run.</summary>
  public TimeSpan MaxDuration { get; }

  /// <summary>A receptor that runs where it is registered, for up to <paramref name="maxDuration"/>.</summary>
  /// <param name="maxDuration">The longest the receptor may run; above zero.</param>
  /// <returns>The declaration.</returns>
  public static LongRunningDeclaration Inline(TimeSpan maxDuration) => new(LongRunningExecution.Inline, maxDuration);
}
