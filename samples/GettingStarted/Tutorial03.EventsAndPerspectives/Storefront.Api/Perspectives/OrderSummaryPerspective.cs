// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Storefront.Api.Contracts;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;

namespace Storefront.Api.Perspectives;

/// <summary>Query-optimized read model tailored for storefront order status endpoints.</summary>
public sealed record OrderSummaryView {
  [StreamId]
  public Guid OrderId { get; init; }
  public string Customer { get; init; } = "";
  public decimal Total { get; init; }
  public string Status { get; init; } = "";
  public DateTimeOffset? ShippedAt { get; init; }
}

/// <summary>Pure projection folding order lifecycle events into <see cref="OrderSummaryView"/>.</summary>
[PinnedId("4a6c8e01-2b3d-4f5a-9c7e-3d8f1a2b4c03")]
public sealed class OrderSummaryPerspective :
    IPerspectiveFor<OrderSummaryView, OrderPlacedEvent>,
    IPerspectiveFor<OrderSummaryView, OrderShippedEvent> {
  public OrderSummaryView Apply(OrderSummaryView currentData, OrderPlacedEvent @event) =>
    currentData with {
      OrderId = @event.OrderId,
      Customer = @event.Customer,
      Total = @event.Total,
      Status = "Placed",
    };

  [MustExist]
  public OrderSummaryView Apply(OrderSummaryView currentData, OrderShippedEvent @event) =>
    currentData with {
      Status = "Shipped",
      ShippedAt = @event.ShippedAt,
    };
}
