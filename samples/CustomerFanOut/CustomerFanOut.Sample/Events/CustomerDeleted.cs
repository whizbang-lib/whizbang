// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace CustomerFanOut.Sample.Events;

/// <summary>A customer was deleted: the order perspective marks the customer's orders and removes none.</summary>
[PinnedId("6f1d2c8a-3b4e-4a5f-9c7d-1e2f3a4b5c63")]
public sealed record CustomerDeleted : IEvent {
  /// <summary>The customer's stream: the key value of the orders it targets.</summary>
  [StreamId]
  public required Guid CustomerId { get; init; }
}
