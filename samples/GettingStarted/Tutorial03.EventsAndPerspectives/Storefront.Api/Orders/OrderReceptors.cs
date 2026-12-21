// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Storefront.Api.Contracts;
using Whizbang.Core;

namespace Storefront.Api.Orders;

/// <summary>Validates new order totals and emits <see cref="OrderPlacedEvent"/>.</summary>
public sealed class PlaceOrderReceptor : IReceptor<PlaceOrderCommand, (OrderReceipt, OrderPlacedEvent)> {
  public ValueTask<(OrderReceipt, OrderPlacedEvent)> HandleAsync(
      PlaceOrderCommand message,
      CancellationToken cancellationToken = default) {
    if (message.Total <= 0m) {
      throw new CommandRefusedException("invalid-total", "Order total must be greater than zero.");
    }

    var receipt = new OrderReceipt(message.OrderId, "Placed");
    var evt = new OrderPlacedEvent(message.OrderId, message.Customer, message.Total);
    return ValueTask.FromResult((receipt, evt));
  }
}

/// <summary>Records shipment and emits <see cref="OrderShippedEvent"/>.</summary>
public sealed class ShipOrderReceptor : IReceptor<ShipOrderCommand, (OrderReceipt, OrderShippedEvent)> {
  public ValueTask<(OrderReceipt, OrderShippedEvent)> HandleAsync(
      ShipOrderCommand message,
      CancellationToken cancellationToken = default) {
    if (message.OrderId == Guid.Empty) {
      throw new CommandRefusedException("invalid-order-id", "OrderId is required.");
    }

    var receipt = new OrderReceipt(message.OrderId, "Shipped");
    var evt = new OrderShippedEvent(message.OrderId, message.ShippedAt);
    return ValueTask.FromResult((receipt, evt));
  }
}
