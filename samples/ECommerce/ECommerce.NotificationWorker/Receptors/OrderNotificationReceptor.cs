// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Whizbang.Core;

namespace ECommerce.NotificationWorker.Receptors;

/// <summary>
/// Reacts to OrderCreatedEvent from the order service: tells the customer the order was received.
/// </summary>
/// <remarks>
/// The receptor returns SendNotificationCommand, which Whizbang cascades to <see cref="SendNotificationReceptor"/>.
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade</docs>
public class OrderNotificationReceptor(ILogger<OrderNotificationReceptor> logger) : IReceptor<OrderCreatedEvent, SendNotificationCommand> {
  public ValueTask<SendNotificationCommand> HandleAsync(
    OrderCreatedEvent message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation("Order {OrderId} created, notifying customer {CustomerId}", message.OrderId, message.CustomerId);

    return ValueTask.FromResult(new SendNotificationCommand {
      CustomerId = message.CustomerId.Value.ToString(),
      Subject = "We received your order",
      Message = string.Create(CultureInfo.InvariantCulture, $"Order {message.OrderId.Value} for ${message.TotalAmount:0.00} was received."),
      Type = NotificationType.Email
    });
  }
}
