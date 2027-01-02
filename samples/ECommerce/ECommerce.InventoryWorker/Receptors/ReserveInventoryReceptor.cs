// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace ECommerce.InventoryWorker.Receptors;

/// <summary>
/// Handles ReserveInventoryCommand and returns InventoryReservedEvent, which Whizbang cascades.
/// </summary>
public class ReserveInventoryReceptor(ILogger<ReserveInventoryReceptor> logger) : IReceptor<ReserveInventoryCommand, InventoryReservedEvent> {
  public ValueTask<InventoryReservedEvent> HandleAsync(
    ReserveInventoryCommand message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation(
      "Reserving {Quantity} units of product {ProductId} for order {OrderId}",
      message.Quantity,
      message.ProductId,
      message.OrderId);

    // Check inventory availability (business logic would go here)
    // In a real system, this would query a database

    // Returned, not published: the returned event is the cascade.
    return ValueTask.FromResult(new InventoryReservedEvent {
      OrderId = message.OrderId.Value.ToString(),
      ProductId = message.ProductId.Value,
      Quantity = message.Quantity,
      ReservedAt = DateTime.UtcNow
    });
  }
}
