// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas;

/// <summary>
/// Where a saga run stands, from its claims, as <c>BaseSagaService.GetRunStateAsync</c> reads them.
/// </summary>
/// <docs>fundamentals/sagas/closing-the-books#run-state</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:GetRunState_IsReadFromTheRunsClaimsInOneCallAsync</tests>
public enum SagaRunState {
  /// <summary>No ending decided; the run is in progress.</summary>
  Open = 0,

  /// <summary>The watchdog's stall limit was reached and no ending is decided yet.</summary>
  Stalled = 1,

  /// <summary>The ending is decided under the finality claim; the books are not closed yet.</summary>
  Final = 2,

  /// <summary>The books are closed: the closing event is published and the closed claim held.</summary>
  Closed = 3,
}
