// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using ECommerce.Contracts.Lenses;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace ECommerce.InventoryWorker.Receptors;

/// <summary>
/// Handles RestockInventoryCommand and returns InventoryRestockedEvent, which Whizbang cascades.
/// Reads the product's inventory through IStreamModel, which folds every event committed to the product's stream onto
/// the stored row, so a restock sent right after the product was created, or right after another restock, computes its
/// total from the stream's latest events without waiting for the perspective to apply them.
/// </summary>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
public class RestockInventoryReceptor(
  IStreamModel<InventoryLevelDto> inventory,
  ILogger<RestockInventoryReceptor> logger) : IReceptor<RestockInventoryCommand, InventoryRestockedEvent> {
  public async ValueTask<InventoryRestockedEvent> HandleAsync(
    RestockInventoryCommand message,
    CancellationToken cancellationToken = default) {

    // The inventory as of every event of the product's stream, applied or not
    var currentInventory = await inventory.GetAsync(message.ProductId, cancellationToken);

    // Calculate new total quantity (current + added)
    // If inventory doesn't exist yet, start from 0 (defensive - should have been initialized by ProductCreatedEvent)
    var currentQuantity = currentInventory?.Quantity ?? 0;
    var newTotalQuantity = currentQuantity + message.QuantityToAdd;

    logger.LogInformation(
      "Restocking: Product {ProductId} current={Current}, adding={Adding}, new total={NewTotal}",
      message.ProductId,
      currentQuantity,
      message.QuantityToAdd,
      newTotalQuantity);

    // Returned, not published: the returned event is the cascade.
    return new InventoryRestockedEvent {
      ProductId = message.ProductId,
      QuantityAdded = message.QuantityToAdd,
      NewTotalQuantity = newTotalQuantity,
      RestockedAt = DateTime.UtcNow
    };
  }
}
