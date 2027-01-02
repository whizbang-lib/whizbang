// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using ECommerce.InventoryWorker.Receptors;

namespace ECommerce.InventoryWorker.Tests.Receptors;

/// <summary>
/// Tests for <see cref="OrderInventoryReceptor"/>: a created order reserves inventory for each of its lines.
/// </summary>
public class OrderInventoryReceptorTests {
  private static readonly OrderId _orderId = OrderId.Parse("01234567-89ab-7def-8123-456789abcdef");
  private static readonly CustomerId _customerId = CustomerId.Parse("fedcba98-7654-7210-bedc-ba9876543210");
  private static readonly ProductId _scarf = ProductId.Parse("0198c2f0-5a10-7c3e-9b1d-2f4e6a8c0e12");
  private static readonly ProductId _beanie = ProductId.Parse("0198c2f0-5a11-7d4f-8c2e-3a5f7b9d1f23");

  [Test]
  public async Task HandleAsync_ForACreatedOrder_ReturnsOneReservationPerLineAsync() {
    var receptor = new OrderInventoryReceptor(new TestLogger<OrderInventoryReceptor>());
    var orderCreated = new OrderCreatedEvent {
      OrderId = _orderId,
      CustomerId = _customerId,
      LineItems = [
        new OrderLineItem { ProductId = _scarf, ProductName = "Team Scarf", Quantity = 2, UnitPrice = 22.99m },
        new OrderLineItem { ProductId = _beanie, ProductName = "Team Beanie", Quantity = 150, UnitPrice = 16.99m }
      ],
      TotalAmount = 2594.48m,
      CreatedAt = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc)
    };

    var commands = await receptor.HandleAsync(orderCreated);

    await Assert.That(commands.Length).IsEqualTo(2);
    await Assert.That(commands[0].OrderId).IsEqualTo(_orderId);
    await Assert.That(commands[0].ProductId).IsEqualTo(_scarf);
    await Assert.That(commands[0].Quantity).IsEqualTo(2);
    await Assert.That(commands[1].OrderId).IsEqualTo(_orderId);
    await Assert.That(commands[1].ProductId).IsEqualTo(_beanie);
    await Assert.That(commands[1].Quantity).IsEqualTo(150)
      .Because("a large line is reserved like any other: the sample refuses no quantity");
  }

  [Test]
  public async Task HandleAsync_ForAnOrderWithNoLines_ReturnsNoReservationAsync() {
    var receptor = new OrderInventoryReceptor(new TestLogger<OrderInventoryReceptor>());
    var orderCreated = new OrderCreatedEvent {
      OrderId = _orderId,
      CustomerId = _customerId,
      LineItems = [],
      TotalAmount = 0m,
      CreatedAt = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc)
    };

    var commands = await receptor.HandleAsync(orderCreated);

    await Assert.That(commands.Length).IsEqualTo(0);
  }
}
