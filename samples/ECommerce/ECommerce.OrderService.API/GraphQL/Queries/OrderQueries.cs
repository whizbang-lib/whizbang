// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace ECommerce.OrderService.API.GraphQL.Queries;

/// <summary>
/// GraphQL queries for order operations. [QueryType] lets HotChocolate's source generator register them.
/// </summary>
[QueryType]
public static partial class OrderQueries {
  /// <summary>
  /// Gets an order by ID
  /// </summary>
  /// <param name="orderId">The order ID</param>
  /// <returns>The order or null if not found</returns>
  public static async Task<Order?> GetOrderAsync(string orderId) {
    // TODO: Implement actual order retrieval from data store
    // For now, return a sample order
    await Task.Delay(10); // Simulate async operation

    return new Order {
      OrderId = orderId,
      CustomerId = "0198c2f0-5a0f-7b2d-8a0c-1e3d5f7a9b01",
      TotalAmount = 99.99m,
      Status = "Pending"
    };
  }

  /// <summary>
  /// Lists all orders
  /// </summary>
  /// <returns>List of orders</returns>
  public static async Task<List<Order>> ListOrdersAsync() {
    // TODO: Implement actual order list retrieval from data store
    // For now, return sample orders (their ids are UUIDv7, like every id the sample mints)
    await Task.Delay(10); // Simulate async operation

    return [
      new Order {
        OrderId = "0198c2f0-5a20-7a11-8f01-4b6d8f0a2c31",
        CustomerId = "0198c2f0-5a0f-7b2d-8a0c-1e3d5f7a9b01",
        TotalAmount = 99.99m,
        Status = "Pending"
      },
      new Order {
        OrderId = "0198c2f0-5a21-7b22-9a12-5c7e9a1b3d42",
        CustomerId = "0198c2f0-5a0e-7c3e-9b1d-2f4e6a8c0e02",
        TotalAmount = 149.99m,
        Status = "Shipped"
      }
    ];
  }
}

/// <summary>
/// Order type for GraphQL
/// </summary>
public record Order {
  public required string OrderId { get; init; }
  public required string CustomerId { get; init; }
  public decimal TotalAmount { get; init; }
  public required string Status { get; init; }
}
