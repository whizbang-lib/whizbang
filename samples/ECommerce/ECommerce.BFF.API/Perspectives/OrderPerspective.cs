// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.BFF.API.Lenses;
using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;

namespace ECommerce.BFF.API.Perspectives;

/// <summary>
/// Materializes an order's events into the <see cref="OrderReadModel"/> the order endpoints read through
/// <see cref="OrderLens"/>: the order as created, then its payment and its shipment.
/// Pure functions - no I/O, no side effects, deterministic.
/// </summary>
/// <remarks>
/// The payment and shipping events come from their own services, so one can be applied before the order's own event.
/// The runner hands a stream with no row an empty model (its order id set, no status), never null, so each Apply
/// writes only what its event knows, and the order's own event keeps a status a later event already moved on.
/// </remarks>
[PinnedId("6c0f2a51-8d3e-4b7a-9e14-2f5d8c3b1a07")]
public class OrderPerspective :
  IPerspectiveFor<OrderReadModel, OrderCreatedEvent, PaymentProcessedEvent, PaymentFailedEvent, ShipmentCreatedEvent> {

  /// <summary>The order as created: its customer, total and line items.</summary>
  public OrderReadModel Apply(OrderReadModel currentData, OrderCreatedEvent @event) {
    List<LineItemReadModel> lineItems = [.. @event.LineItems.Select(static item => new LineItemReadModel {
      ProductId = item.ProductId.ToString(),
      ProductName = item.ProductName,
      Quantity = item.Quantity,
      Price = item.UnitPrice,
    })];

    return currentData with {
      OrderId = @event.OrderId,
      CustomerId = @event.CustomerId,
      // A payment or shipment applied first already moved the status on; creation does not move it back.
      Status = currentData.Status ?? OrderStatuses.CREATED,
      TotalAmount = @event.TotalAmount,
      CreatedAt = @event.CreatedAt,
      UpdatedAt = currentData.UpdatedAt > @event.CreatedAt ? currentData.UpdatedAt : @event.CreatedAt,
      ItemCount = lineItems.Sum(static item => item.Quantity),
      PaymentStatus = currentData.PaymentStatus ?? PaymentStatuses.PENDING,
      LineItems = lineItems,
    };
  }

  /// <summary>The payment went through.</summary>
  public OrderReadModel Apply(OrderReadModel currentData, PaymentProcessedEvent @event) =>
    currentData with {
      CustomerId = CustomerId.Parse(@event.CustomerId),
      // A shipment applied first is further along than the payment.
      Status = currentData.ShipmentId is null ? OrderStatuses.PAID : currentData.Status,
      PaymentStatus = PaymentStatuses.PAID,
    };

  /// <summary>The payment was declined.</summary>
  public OrderReadModel Apply(OrderReadModel currentData, PaymentFailedEvent @event) =>
    currentData with {
      CustomerId = CustomerId.Parse(@event.CustomerId),
      Status = OrderStatuses.PAYMENT_FAILED,
      PaymentStatus = PaymentStatuses.FAILED,
    };

  /// <summary>The order shipped.</summary>
  public OrderReadModel Apply(OrderReadModel currentData, ShipmentCreatedEvent @event) =>
    currentData with {
      Status = OrderStatuses.SHIPPED,
      ShipmentId = @event.ShipmentId,
      TrackingNumber = @event.TrackingNumber,
    };
}

/// <summary>The order statuses <see cref="OrderPerspective"/> writes and the status endpoints filter by.</summary>
public static class OrderStatuses {
  /// <summary>Created, not yet paid.</summary>
  public const string CREATED = "Created";

  /// <summary>Paid, not yet shipped.</summary>
  public const string PAID = "Paid";

  /// <summary>The payment was declined.</summary>
  public const string PAYMENT_FAILED = "PaymentFailed";

  /// <summary>Shipped.</summary>
  public const string SHIPPED = "Shipped";
}

/// <summary>The payment statuses <see cref="OrderPerspective"/> writes.</summary>
public static class PaymentStatuses {
  /// <summary>No payment event yet.</summary>
  public const string PENDING = "Pending";

  /// <summary>The payment went through.</summary>
  public const string PAID = "Paid";

  /// <summary>The payment was declined.</summary>
  public const string FAILED = "Failed";
}
