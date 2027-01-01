// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using CustomerFanOut.Sample.Events;
using CustomerFanOut.Sample.Models;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;

namespace CustomerFanOut.Sample.Perspectives;

/// <summary>
/// The order summary: folded from each order's own stream, and changed by the customer's events through two fan-outs.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Targets"/> names the key column, and nothing else: the orders whose <see cref="OrderSummary.CustomerId"/>
/// is the customer event's stream id, in the event's tenant. Each fan-out <c>Apply</c> returns setters only, so a
/// customer's delete marks the orders and never removes them. The generator registers both fan-outs; the EF Core
/// Postgres driver applies them live as one set-based update, and a rebuild or rewind folds them into each order in
/// commit order.
/// </para>
/// </remarks>
[PinnedId("6f1d2c8a-3b4e-4a5f-9c7d-1e2f3a4b5c60")]
public sealed class OrderSummaryProjection
    : IPerspectiveFor<OrderSummary, OrderPlaced>,
      IPerspectiveFanOutFor<OrderSummary, CustomerRenamed>,
      IPerspectiveFanOutFor<OrderSummary, CustomerDeleted> {

  /// <summary>The orders a customer event targets: those whose <c>CustomerId</c> is the event's stream id.</summary>
  public static FanOutKey<OrderSummary> Targets => FanOut.By<OrderSummary>(o => o.CustomerId);

  /// <summary>The order's own event: it sets the key, which only the order's own events do.</summary>
  /// <param name="currentData">The order before the event.</param>
  /// <param name="event">The event.</param>
  /// <returns>The order.</returns>
  public OrderSummary Apply(OrderSummary currentData, OrderPlaced @event) => currentData with {
    OrderId = @event.OrderId,
    CustomerId = @event.CustomerId,
    CustomerName = @event.CustomerName,
    Total = @event.Total,
  };

  /// <summary>Every order of the customer takes the new name.</summary>
  /// <param name="eventData">The customer's rename.</param>
  /// <returns>The setters the set-based update makes.</returns>
  public ICollectiveSpec<OrderSummary> Apply(CustomerRenamed eventData) =>
    new CollectiveSpec<OrderSummary>(s => s.SetProperty(o => o.CustomerName, eventData.Name));

  /// <summary>Every order of the customer is marked; none is removed, because a fan-out never purges.</summary>
  /// <param name="eventData">The customer's delete.</param>
  /// <returns>The setters the set-based update makes.</returns>
  public ICollectiveSpec<OrderSummary> Apply(CustomerDeleted eventData) =>
    new CollectiveSpec<OrderSummary>(s => s.SetProperty(o => o.CustomerDeleted, true));
}
