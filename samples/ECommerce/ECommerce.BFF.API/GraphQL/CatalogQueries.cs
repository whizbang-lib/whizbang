// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.BFF.API.Lenses;
using ECommerce.Contracts.Lenses;

namespace ECommerce.BFF.API.GraphQL;

/// <summary>
/// GraphQL lookups of one product and one product's inventory. The filtered, sorted and paged catalog fields
/// (<c>products</c>, <c>inventory</c>) are generated lens fields (<see cref="IProductCatalogGraphQLLens"/>,
/// <see cref="IInventoryGraphQLLens"/>), so they run on the service's query engine.
/// </summary>
[QueryType]
public static partial class CatalogQueries {
  /// <summary>A product by its id, or null when it does not exist or is deleted.</summary>
  public static async Task<ProductDto?> GetProductAsync(
    Guid productId,
    [Service] IProductCatalogLens productLens,
    CancellationToken cancellationToken) {
    return await productLens.GetByIdAsync(productId, cancellationToken);
  }

  /// <summary>A product's inventory level, or null when it has none.</summary>
  public static async Task<InventoryLevelDto?> GetProductInventoryAsync(
    Guid productId,
    [Service] IInventoryLevelsLens inventoryLens,
    CancellationToken cancellationToken) {
    return await inventoryLens.GetByProductIdAsync(productId, cancellationToken);
  }
}
