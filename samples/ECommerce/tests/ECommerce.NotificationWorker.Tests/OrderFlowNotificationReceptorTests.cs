// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using ECommerce.NotificationWorker.Receptors;
using Microsoft.Extensions.Logging.Abstractions;

namespace ECommerce.NotificationWorker.Tests;

/// <summary>
/// Tests for the receptors that turn the order flow's events into notifications to the customer:
/// <see cref="OrderNotificationReceptor"/>, <see cref="PaymentFailedNotificationReceptor"/> and
/// <see cref="ShipmentNotificationReceptor"/>.
/// </summary>
public class OrderFlowNotificationReceptorTests {
  private const string ORDER_ID = "01234567-89ab-7def-8123-456789abcdef";
  private const string CUSTOMER_ID = "fedcba98-7654-7210-bedc-ba9876543210";

  [Test]
  public async Task OrderCreated_ReturnsAnOrderReceivedEmailToTheCustomerAsync() {
    var receptor = new OrderNotificationReceptor(NullLogger<OrderNotificationReceptor>.Instance);
    var orderCreated = new OrderCreatedEvent {
      OrderId = OrderId.Parse(ORDER_ID),
      CustomerId = CustomerId.Parse(CUSTOMER_ID),
      LineItems = [
        new OrderLineItem {
          ProductId = ProductId.Parse("0198c2f0-5a10-7c3e-9b1d-2f4e6a8c0e12"),
          ProductName = "Team Scarf",
          Quantity = 2,
          UnitPrice = 22.99m
        }
      ],
      TotalAmount = 45.98m,
      CreatedAt = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc)
    };

    var command = await receptor.HandleAsync(orderCreated);

    await Assert.That(command.CustomerId).IsEqualTo(CUSTOMER_ID);
    await Assert.That(command.Type).IsEqualTo(NotificationType.Email);
    await Assert.That(command.Subject).IsEqualTo("We received your order");
    await Assert.That(command.Message).Contains(ORDER_ID);
    await Assert.That(command.Message).Contains("45.98");
  }

  [Test]
  public async Task PaymentFailed_ReturnsAPaymentDeclinedEmailWithTheReasonAsync() {
    var receptor = new PaymentFailedNotificationReceptor(NullLogger<PaymentFailedNotificationReceptor>.Instance);
    var paymentFailed = new PaymentFailedEvent { OrderId = ORDER_ID, CustomerId = CUSTOMER_ID, Reason = "Insufficient funds" };

    var command = await receptor.HandleAsync(paymentFailed);

    await Assert.That(command.CustomerId).IsEqualTo(CUSTOMER_ID);
    await Assert.That(command.Type).IsEqualTo(NotificationType.Email);
    await Assert.That(command.Subject).IsEqualTo("Your payment was declined");
    await Assert.That(command.Message).Contains(ORDER_ID);
    await Assert.That(command.Message).Contains("Insufficient funds");
  }

  [Test]
  public async Task ShipmentCreated_ReturnsAShippedEmailWithTheTrackingNumberAsync() {
    var receptor = new ShipmentNotificationReceptor(NullLogger<ShipmentNotificationReceptor>.Instance);
    var shipmentCreated = new ShipmentCreatedEvent {
      OrderId = ORDER_ID,
      CustomerId = CUSTOMER_ID,
      ShipmentId = "SHIP-1",
      TrackingNumber = "TRK123456"
    };

    var command = await receptor.HandleAsync(shipmentCreated);

    await Assert.That(command.CustomerId).IsEqualTo(CUSTOMER_ID);
    await Assert.That(command.Type).IsEqualTo(NotificationType.Email);
    await Assert.That(command.Subject).IsEqualTo("Your order has shipped");
    await Assert.That(command.Message).Contains("SHIP-1");
    await Assert.That(command.Message).Contains("TRK123456");
  }
}
