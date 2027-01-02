// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Whizbang.Core;

namespace ECommerce.NotificationWorker.Receptors;

/// <summary>
/// Reacts to ShipmentCreatedEvent from the shipping worker: tells the customer the order is on its way.
/// </summary>
/// <remarks>
/// The receptor returns SendNotificationCommand, which Whizbang cascades to <see cref="SendNotificationReceptor"/>.
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade</docs>
public class ShipmentNotificationReceptor(ILogger<ShipmentNotificationReceptor> logger) : IReceptor<ShipmentCreatedEvent, SendNotificationCommand> {
  public ValueTask<SendNotificationCommand> HandleAsync(
    ShipmentCreatedEvent message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation("Shipment {ShipmentId} created for order {OrderId}, notifying customer {CustomerId}", message.ShipmentId, message.OrderId, message.CustomerId);

    return ValueTask.FromResult(new SendNotificationCommand {
      CustomerId = message.CustomerId,
      Subject = "Your order has shipped",
      Message = $"Shipment {message.ShipmentId} for order {message.OrderId} is on its way. Tracking number: {message.TrackingNumber}.",
      Type = NotificationType.Email
    });
  }
}
