// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace ECommerce.InventoryWorker.Receptors;

/// <summary>
/// Handles UpdateProductCommand and returns ProductUpdatedEvent, which Whizbang cascades.
/// </summary>
public class UpdateProductReceptor(ILogger<UpdateProductReceptor> logger) : IReceptor<UpdateProductCommand, ProductUpdatedEvent> {
  public ValueTask<ProductUpdatedEvent> HandleAsync(
    UpdateProductCommand message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation(
      "Updating product {ProductId}",
      message.ProductId);

    // Returned, not published: the returned event is the cascade.
    return ValueTask.FromResult(new ProductUpdatedEvent {
      ProductId = message.ProductId,
      Name = message.Name,
      Description = message.Description,
      Price = message.Price,
      ImageUrl = message.ImageUrl,
      UpdatedAt = DateTime.UtcNow
    });
  }
}
