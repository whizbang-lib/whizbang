// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using ECommerce.PaymentWorker.Receptors;
using Microsoft.Extensions.Logging.Abstractions;

namespace ECommerce.PaymentWorker.Tests;

/// <summary>
/// Tests for <see cref="OrderPaymentReceptor"/>: a created order starts its payment.
/// </summary>
public class OrderPaymentReceptorTests {
  private static readonly OrderId _orderId = OrderId.Parse("01234567-89ab-7def-8123-456789abcdef");
  private static readonly CustomerId _customerId = CustomerId.Parse("fedcba98-7654-7210-bedc-ba9876543210");
  private static readonly ProductId _productId = ProductId.Parse("0198c2f0-5a10-7c3e-9b1d-2f4e6a8c0e12");

  [Test]
  public async Task HandleAsync_ForACreatedOrder_ReturnsThePaymentCommandForItsTotalAsync() {
    var receptor = new OrderPaymentReceptor(NullLogger<OrderPaymentReceptor>.Instance);
    var orderCreated = new OrderCreatedEvent {
      OrderId = _orderId,
      CustomerId = _customerId,
      LineItems = [new OrderLineItem { ProductId = _productId, ProductName = "Team Scarf", Quantity = 2, UnitPrice = 22.99m }],
      TotalAmount = 45.98m,
      CreatedAt = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc)
    };

    var command = await receptor.HandleAsync(orderCreated);

    await Assert.That(command.OrderId).IsEqualTo("01234567-89ab-7def-8123-456789abcdef");
    await Assert.That(command.CustomerId).IsEqualTo("fedcba98-7654-7210-bedc-ba9876543210");
    await Assert.That(command.Amount).IsEqualTo(45.98m);
  }
}
