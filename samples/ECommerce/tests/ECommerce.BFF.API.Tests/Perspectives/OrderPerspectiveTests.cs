// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.BFF.API.Lenses;
using ECommerce.BFF.API.Perspectives;
using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;

namespace ECommerce.BFF.API.Tests.Perspectives;

/// <summary>
/// The order read model the order endpoints read (#3143): the order as created, then its payment and its shipment.
/// </summary>
public class OrderPerspectiveTests {
  private static readonly OrderId _orderId = OrderId.Parse("01234567-89ab-7def-0123-456789abcdef");
  private static readonly CustomerId _customerId = CustomerId.Parse("fedcba98-7654-7210-fedc-ba9876543210");
  private static readonly DateTime _createdAt = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);
  private readonly OrderPerspective _perspective = new();

  [Test]
  public async Task OrderCreated_BuildsTheOrderFromItsLineItemsAsync() {
    var order = _perspective.Apply(_empty(), _created());

    await Assert.That(order.OrderId).IsEqualTo(_orderId);
    await Assert.That(order.CustomerId).IsEqualTo(_customerId);
    await Assert.That(order.Status).IsEqualTo(OrderStatuses.CREATED);
    await Assert.That(order.PaymentStatus).IsEqualTo(PaymentStatuses.PENDING);
    await Assert.That(order.TotalAmount).IsEqualTo(70m);
    await Assert.That(order.ItemCount).IsEqualTo(3);
    await Assert.That(order.CreatedAt).IsEqualTo(_createdAt);
    await Assert.That(order.UpdatedAt).IsEqualTo(_createdAt);
    await Assert.That(order.LineItems).Count().IsEqualTo(2);
    await Assert.That(order.LineItems[0].Price).IsEqualTo(20m);
  }

  [Test]
  public async Task PaymentThenShipment_MovesTheOrderAlongAsync() {
    var order = _perspective.Apply(_empty(), _created());
    order = _perspective.Apply(order, _paid());
    await Assert.That(order.Status).IsEqualTo(OrderStatuses.PAID);
    await Assert.That(order.PaymentStatus).IsEqualTo(PaymentStatuses.PAID);

    order = _perspective.Apply(order, new ShipmentCreatedEvent { OrderId = _orderId.ToString(), CustomerId = _customerId.ToString(), ShipmentId = "ship-1", TrackingNumber = "track-1" });

    await Assert.That(order.Status).IsEqualTo(OrderStatuses.SHIPPED);
    await Assert.That(order.ShipmentId).IsEqualTo("ship-1");
    await Assert.That(order.TrackingNumber).IsEqualTo("track-1");
    await Assert.That(order.TotalAmount).IsEqualTo(70m).Because("later events keep what the order's own event wrote");
  }

  [Test]
  public async Task PaymentFailed_MarksTheOrderAsync() {
    var order = _perspective.Apply(_perspective.Apply(_empty(), _created()),
      new PaymentFailedEvent { OrderId = _orderId.ToString(), CustomerId = _customerId.ToString(), Reason = "declined" });

    await Assert.That(order.Status).IsEqualTo(OrderStatuses.PAYMENT_FAILED);
    await Assert.That(order.PaymentStatus).IsEqualTo(PaymentStatuses.FAILED);
  }

  [Test]
  public async Task PaymentBeforeTheOrder_StartsIt_AndTheOrderKeepsThePaymentAsync() {
    var order = _perspective.Apply(_empty(), _paid());
    await Assert.That(order.OrderId).IsEqualTo(_orderId);
    await Assert.That(order.CustomerId).IsEqualTo(_customerId);

    order = _perspective.Apply(order, _created());

    await Assert.That(order.Status).IsEqualTo(OrderStatuses.PAID);
    await Assert.That(order.PaymentStatus).IsEqualTo(PaymentStatuses.PAID);
    await Assert.That(order.TotalAmount).IsEqualTo(70m);
  }

  [Test]
  public async Task PaymentAfterTheShipment_KeepsTheShippedStatusAsync() {
    var shipped = _perspective.Apply(_perspective.Apply(_empty(), _created()),
      new ShipmentCreatedEvent { OrderId = _orderId.ToString(), CustomerId = _customerId.ToString(), ShipmentId = "ship-1", TrackingNumber = "track-1" });

    var order = _perspective.Apply(shipped, _paid());

    await Assert.That(order.Status).IsEqualTo(OrderStatuses.SHIPPED);
    await Assert.That(order.PaymentStatus).IsEqualTo(PaymentStatuses.PAID);
  }

  [Test]
  public async Task ShipmentBeforeTheOrder_KeepsTheShippedStatusWhenTheOrderArrivesAsync() {
    var order = _perspective.Apply(_empty(), new ShipmentCreatedEvent { OrderId = _orderId.ToString(), CustomerId = _customerId.ToString(), ShipmentId = "s", TrackingNumber = "t" });

    order = _perspective.Apply(order, _created());

    await Assert.That(order.Status).IsEqualTo(OrderStatuses.SHIPPED);
    await Assert.That(order.ShipmentId).IsEqualTo("s");
    await Assert.That(order.CustomerId).IsEqualTo(_customerId);
  }

  [Test]
  public async Task AReplayedOrderCreated_KeepsALaterUpdatedAtAsync() {
    var later = _createdAt.AddHours(1);
    var order = _perspective.Apply(_empty() with { UpdatedAt = later }, _created());

    await Assert.That(order.UpdatedAt).IsEqualTo(later);
  }

  /// <summary>What the generated runner hands a stream with no row: the stream's order id, and nothing else.</summary>
  private static OrderReadModel _empty() => new() { OrderId = _orderId, CustomerId = default!, Status = default! };

  private static OrderCreatedEvent _created() => new() {
    OrderId = _orderId,
    CustomerId = _customerId,
    TotalAmount = 70m,
    CreatedAt = _createdAt,
    LineItems = [
      new OrderLineItem { ProductId = ProductId.Parse("01234567-89ab-7def-0123-000000000001"), ProductName = "Widget", Quantity = 2, UnitPrice = 20m },
      new OrderLineItem { ProductId = ProductId.Parse("01234567-89ab-7def-0123-000000000002"), ProductName = "Gadget", Quantity = 1, UnitPrice = 30m },
    ],
  };

  private static PaymentProcessedEvent _paid() => new() {
    OrderId = _orderId.ToString(),
    CustomerId = _customerId.ToString(),
    Amount = 70m,
    TransactionId = "txn-1",
  };
}
