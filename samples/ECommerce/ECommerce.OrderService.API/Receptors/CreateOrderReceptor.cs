// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Whizbang.Core;

namespace ECommerce.OrderService.API.Receptors;

/// <summary>
/// Handles CreateOrderCommand and returns OrderCreatedEvent.
/// </summary>
/// <remarks>
/// Returning the event is what emits it: Whizbang cascades a receptor's returned messages, storing the event and
/// sending it to the other services. The receptor takes no dispatcher, because publishing the event as well would
/// store and deliver a second copy of it.
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade</docs>
public class CreateOrderReceptor(ILogger<CreateOrderReceptor> logger) : IReceptor<CreateOrderCommand, OrderCreatedEvent> {

  public ValueTask<OrderCreatedEvent> HandleAsync(
    CreateOrderCommand message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation(
      "Processing order {OrderId} for customer {CustomerId} with {ItemCount} items",
      message.OrderId,
      message.CustomerId,
      message.LineItems.Count);

    // Validate order (business logic would go here)
    if (message.TotalAmount <= 0) {
      throw new InvalidOperationException("Order total must be positive");
    }

    if (message.LineItems.Count == 0) {
      throw new InvalidOperationException("Order must contain at least one item");
    }

    var orderCreated = new OrderCreatedEvent {
      OrderId = message.OrderId,
      CustomerId = message.CustomerId,
      LineItems = message.LineItems,
      TotalAmount = message.TotalAmount,
      CreatedAt = DateTime.UtcNow
    };

    logger.LogInformation("Order {OrderId} created", message.OrderId);

    // Returned, not published: the cascade stores it and sends it to the payment, inventory and notification workers.
    return ValueTask.FromResult(orderCreated);
  }
}
