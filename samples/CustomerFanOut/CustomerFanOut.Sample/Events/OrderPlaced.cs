// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace CustomerFanOut.Sample.Events;

/// <summary>An order was placed for a customer: the order's own event, which sets the fan-out key.</summary>
[PinnedId("6f1d2c8a-3b4e-4a5f-9c7d-1e2f3a4b5c61")]
public sealed record OrderPlaced : IEvent {
  /// <summary>The order's stream.</summary>
  [StreamId]
  public required Guid OrderId { get; init; }

  /// <summary>The customer stream the order belongs to.</summary>
  public required Guid CustomerId { get; init; }

  /// <summary>The customer's name when the order was placed.</summary>
  public required string CustomerName { get; init; }

  /// <summary>The order's total.</summary>
  public required decimal Total { get; init; }
}
