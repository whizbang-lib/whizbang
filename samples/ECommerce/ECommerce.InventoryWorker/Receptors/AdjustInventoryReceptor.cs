// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace ECommerce.InventoryWorker.Receptors;

/// <summary>
/// Handles AdjustInventoryCommand and returns InventoryAdjustedEvent, which Whizbang cascades.
/// </summary>
public class AdjustInventoryReceptor(ILogger<AdjustInventoryReceptor> logger) : IReceptor<AdjustInventoryCommand, InventoryAdjustedEvent> {

  public ValueTask<InventoryAdjustedEvent> HandleAsync(
    AdjustInventoryCommand message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation(
      "Adjusting inventory for product {ProductId} by {QuantityChange} (Reason: {Reason})",
      message.ProductId,
      message.QuantityChange,
      message.Reason);

    // Note: For now, NewTotalQuantity equals QuantityChange since we don't have state tracking yet
    // Returned, not published: the returned event is the cascade.
    return ValueTask.FromResult(new InventoryAdjustedEvent {
      ProductId = message.ProductId,
      QuantityChange = message.QuantityChange,
      NewTotalQuantity = message.QuantityChange,
      Reason = message.Reason,
      AdjustedAt = DateTime.UtcNow
    });
  }
}
