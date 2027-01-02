// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace ECommerce.InventoryWorker.Receptors;

/// <summary>
/// Handles DeleteProductCommand and returns ProductDeletedEvent, which Whizbang cascades.
/// </summary>
public class DeleteProductReceptor(ILogger<DeleteProductReceptor> logger) : IReceptor<DeleteProductCommand, ProductDeletedEvent> {
  public ValueTask<ProductDeletedEvent> HandleAsync(
    DeleteProductCommand message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation(
      "Deleting product {ProductId}",
      message.ProductId);

    // Returned, not published: the returned event is the cascade.
    return ValueTask.FromResult(new ProductDeletedEvent {
      ProductId = message.ProductId,
      DeletedAt = DateTime.UtcNow
    });
  }
}
