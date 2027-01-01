// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas;

/// <summary>What a cancel decided.</summary>
/// <docs>fundamentals/sagas/closing-the-books#canceling-a-run</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_Repeated_IsAlreadyCanceledAsync</tests>
public enum SagaCancelStatus {
  /// <summary>This cancel decided the run's ending: it will not commit, and it closes once its items are quiet.</summary>
  Canceled = 0,

  /// <summary>A cancel had already decided the run's ending; nothing changed.</summary>
  AlreadyCanceled = 1,

  /// <summary>Another ending (a completion or a fail fast) won first; nothing changed.</summary>
  AlreadyFinal = 2,
}

/// <summary>The answer <c>CancelSagaAsync</c> gives its caller.</summary>
/// <param name="Status">What the cancel decided.</param>
/// <param name="FinalStatus">
/// The ending that won: <see cref="SagaStatus.Canceled"/> for a cancel, otherwise the ending that beat it, or
/// <see langword="null"/> when its claim's holder cannot be read.
/// </param>
/// <param name="IsClosed">Whether the run's books are already closed.</param>
/// <docs>fundamentals/sagas/closing-the-books#canceling-a-run</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_CommittedRun_IsAlreadyFinalAsync</tests>
public sealed record SagaCancelResult(SagaCancelStatus Status, SagaStatus? FinalStatus, bool IsClosed);
