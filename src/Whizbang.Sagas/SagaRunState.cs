// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas;

/// <summary>Where a saga run stands.</summary>
public enum SagaRunState {
  /// <summary>Open.</summary>
  Open = 0,

  /// <summary>Stalled.</summary>
  Stalled = 1,

  /// <summary>Final.</summary>
  Final = 2,

  /// <summary>Closed.</summary>
  Closed = 3,
}
