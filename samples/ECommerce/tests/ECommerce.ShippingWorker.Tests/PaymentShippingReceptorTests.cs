// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Events;
using ECommerce.ShippingWorker.Receptors;
using Microsoft.Extensions.Logging.Abstractions;

namespace ECommerce.ShippingWorker.Tests;

/// <summary>
/// Tests for <see cref="PaymentShippingReceptor"/>: a processed payment starts the order's shipment.
/// </summary>
public class PaymentShippingReceptorTests {
  [Test]
  public async Task HandleAsync_ForAProcessedPayment_ReturnsTheShipmentCommandToBeCascadedAsync() {
    // The receptor takes no dispatcher, so it cannot send a second copy of the command it returns
    var receptor = new PaymentShippingReceptor(NullLogger<PaymentShippingReceptor>.Instance);
    var paymentProcessed = new PaymentProcessedEvent {
      OrderId = "order-123",
      CustomerId = "customer-123",
      Amount = 45.98m,
      TransactionId = "TXN-1"
    };

    var command = await receptor.HandleAsync(paymentProcessed);

    await Assert.That(command.OrderId).IsEqualTo("order-123");
    await Assert.That(command.CustomerId).IsEqualTo("customer-123");
    await Assert.That(command.ShippingAddress).IsNotEmpty();
  }
}
