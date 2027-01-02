// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace ECommerce.ShippingWorker.Receptors;

/// <summary>
/// Handles CreateShipmentCommand and returns ShipmentCreatedEvent, which Whizbang cascades.
/// </summary>
public class CreateShipmentReceptor(ILogger<CreateShipmentReceptor> logger) : IReceptor<CreateShipmentCommand, ShipmentCreatedEvent> {

  public ValueTask<ShipmentCreatedEvent> HandleAsync(
    CreateShipmentCommand message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation(
      "Creating shipment for order {OrderId} to address: {Address}",
      message.OrderId,
      message.ShippingAddress);

    // Simulate shipment creation
    // In a real system, this would integrate with a shipping provider API
    var shipmentCreated = new ShipmentCreatedEvent {
      OrderId = message.OrderId,
      CustomerId = message.CustomerId,
      ShipmentId = $"SHIP-{Guid.CreateVersion7():N}",
      TrackingNumber = $"TRK{Random.Shared.Next(100000, 999999)}"
    };

    logger.LogInformation(
      "Shipment created for order {OrderId} with tracking number {TrackingNumber}",
      message.OrderId,
      shipmentCreated.TrackingNumber);

    // Returned, not published: the returned event is the cascade.
    return ValueTask.FromResult(shipmentCreated);
  }
}
