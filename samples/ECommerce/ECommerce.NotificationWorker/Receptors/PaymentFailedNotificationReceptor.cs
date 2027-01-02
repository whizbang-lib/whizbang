// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Whizbang.Core;

namespace ECommerce.NotificationWorker.Receptors;

/// <summary>
/// Reacts to PaymentFailedEvent from the payment worker: tells the customer the payment was declined, and why.
/// </summary>
/// <remarks>
/// The receptor returns SendNotificationCommand, which Whizbang cascades to <see cref="SendNotificationReceptor"/>.
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade</docs>
public class PaymentFailedNotificationReceptor(ILogger<PaymentFailedNotificationReceptor> logger) : IReceptor<PaymentFailedEvent, SendNotificationCommand> {
  public ValueTask<SendNotificationCommand> HandleAsync(
    PaymentFailedEvent message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation("Payment failed for order {OrderId}, notifying customer {CustomerId}", message.OrderId, message.CustomerId);

    return ValueTask.FromResult(new SendNotificationCommand {
      CustomerId = message.CustomerId,
      Subject = "Your payment was declined",
      Message = $"The payment for order {message.OrderId} was declined: {message.Reason}.",
      Type = NotificationType.Email
    });
  }
}
