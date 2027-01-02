// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using ECommerce.OrderService.API.Receptors;
using Microsoft.Extensions.Logging.Abstractions;

namespace ECommerce.OrderService.Tests;

/// <summary>
/// Unit tests for CreateOrderReceptor
/// </summary>
public class CreateOrderReceptorTests {
  [Test]
  public async Task CreateOrderReceptor_ValidOrder_ReturnsTheOrderCreatedEventToBeCascadedAsync() {
    // Arrange
    var logger = NullLogger<CreateOrderReceptor>.Instance;
    var receptor = new CreateOrderReceptor(logger);

    var orderId = OrderId.New();
    var customerId = CustomerId.New();
    var productId = ProductId.New();
    var command = new CreateOrderCommand {
      OrderId = orderId,
      CustomerId = customerId,
      LineItems = [
        new OrderLineItem {
          ProductId = productId,
          ProductName = "Widget",
          Quantity = 2,
          UnitPrice = 19.99m
        }
      ],
      TotalAmount = 39.98m
    };

    // Act
    var result = await receptor.HandleAsync(command);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result.OrderId).IsEqualTo(command.OrderId);
    await Assert.That(result.CustomerId).IsEqualTo(command.CustomerId);
    await Assert.That(result.LineItems).Count().IsEqualTo(1);
    await Assert.That(result.TotalAmount).IsEqualTo(39.98m);
    // The returned event is the one Whizbang cascades. The receptor takes no dispatcher, so it cannot publish a
    // second copy of it.
  }

  [Test]
  public async Task CreateOrderReceptor_NegativeTotalAmount_ThrowsInvalidOperationExceptionAsync() {
    // Arrange
    var logger = NullLogger<CreateOrderReceptor>.Instance;
    var receptor = new CreateOrderReceptor(logger);

    var command = new CreateOrderCommand {
      OrderId = OrderId.New(),
      CustomerId = CustomerId.New(),
      LineItems = [
        new OrderLineItem {
          ProductId = ProductId.New(),
          ProductName = "Widget",
          Quantity = 2,
          UnitPrice = 19.99m
        }
      ],
      TotalAmount = -10.00m  // Invalid negative amount
    };

    // Act & Assert
    await Assert.That(async () => await receptor.HandleAsync(command))
      .Throws<InvalidOperationException>()
      .WithMessage("Order total must be positive");
  }

  [Test]
  public async Task CreateOrderReceptor_ZeroTotalAmount_ThrowsInvalidOperationExceptionAsync() {
    // Arrange
    var logger = NullLogger<CreateOrderReceptor>.Instance;
    var receptor = new CreateOrderReceptor(logger);

    var command = new CreateOrderCommand {
      OrderId = OrderId.New(),
      CustomerId = CustomerId.New(),
      LineItems = [
        new OrderLineItem {
          ProductId = ProductId.New(),
          ProductName = "Widget",
          Quantity = 2,
          UnitPrice = 19.99m
        }
      ],
      TotalAmount = 0.00m  // Invalid zero amount
    };

    // Act & Assert
    await Assert.That(async () => await receptor.HandleAsync(command))
      .Throws<InvalidOperationException>()
      .WithMessage("Order total must be positive");
  }

  [Test]
  public async Task CreateOrderReceptor_EmptyLineItems_ThrowsInvalidOperationExceptionAsync() {
    // Arrange
    var logger = NullLogger<CreateOrderReceptor>.Instance;
    var receptor = new CreateOrderReceptor(logger);

    var command = new CreateOrderCommand {
      OrderId = OrderId.New(),
      CustomerId = CustomerId.New(),
      LineItems = [],  // Empty list
      TotalAmount = 39.98m
    };

    // Act & Assert
    await Assert.That(async () => await receptor.HandleAsync(command))
      .Throws<InvalidOperationException>()
      .WithMessage("Order must contain at least one item");
  }

  [Test]
  public async Task CreateOrderReceptor_ValidOrder_MapsAllPropertiesCorrectlyAsync() {
    // Arrange
    var logger = NullLogger<CreateOrderReceptor>.Instance;
    var receptor = new CreateOrderReceptor(logger);

    var orderId = OrderId.New();
    var customerId = CustomerId.New();
    var productId1 = ProductId.New();
    var productId2 = ProductId.New();
    var command = new CreateOrderCommand {
      OrderId = orderId,
      CustomerId = customerId,
      LineItems = [
        new OrderLineItem {
          ProductId = productId1,
          ProductName = "Widget",
          Quantity = 2,
          UnitPrice = 19.99m
        },
        new OrderLineItem {
          ProductId = productId2,
          ProductName = "Gadget",
          Quantity = 1,
          UnitPrice = 29.99m
        }
      ],
      TotalAmount = 69.97m
    };

    // Act
    var result = await receptor.HandleAsync(command);

    // Assert
    await Assert.That(result.OrderId).IsEqualTo(orderId);
    await Assert.That(result.CustomerId).IsEqualTo(customerId);
    await Assert.That(result.LineItems).Count().IsEqualTo(2);
    await Assert.That(result.TotalAmount).IsEqualTo(69.97m);
    await Assert.That(result.CreatedAt).IsGreaterThan(DateTime.UtcNow.AddSeconds(-5));

    // Verify first line item
    var firstItem = result.LineItems[0];
    await Assert.That(firstItem.ProductId).IsEqualTo(productId1);
    await Assert.That(firstItem.ProductName).IsEqualTo("Widget");
    await Assert.That(firstItem.Quantity).IsEqualTo(2);
    await Assert.That(firstItem.UnitPrice).IsEqualTo(19.99m);

    // Verify second line item
    var secondItem = result.LineItems[1];
    await Assert.That(secondItem.ProductId).IsEqualTo(productId2);
    await Assert.That(secondItem.ProductName).IsEqualTo("Gadget");
    await Assert.That(secondItem.Quantity).IsEqualTo(1);
    await Assert.That(secondItem.UnitPrice).IsEqualTo(29.99m);
  }
}
