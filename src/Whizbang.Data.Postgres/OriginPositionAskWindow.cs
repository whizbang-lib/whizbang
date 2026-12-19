// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// #3217: the position walk's requests sent and not yet applied, counted on the maintainer.
/// </summary>
internal sealed class OriginPositionAskWindow {
  /// <summary>The requests waiting for their answers to be filled.</summary>
  public int Count { get; }
}
