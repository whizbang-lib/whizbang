// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Whizbang.Core;

namespace ECommerce.NotificationWorker.Receptors;

/// <summary>
/// Handles SendNotificationCommand and returns NotificationSentEvent, which Whizbang cascades.
/// </summary>
public class SendNotificationReceptor(ILogger<SendNotificationReceptor> logger) : IReceptor<SendNotificationCommand, NotificationSentEvent> {

  public async ValueTask<NotificationSentEvent> HandleAsync(
    SendNotificationCommand message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation(
      "Sending {NotificationType} notification to customer {CustomerId}: {Subject}",
      message.Type,
      message.CustomerId,
      message.Subject);

    // Send the notification (business logic would go here)
    // In a real system, this would call an email/SMS/push notification service

    // Simulate sending delay
    await Task.Delay(100, cancellationToken);

    logger.LogInformation(
      "Notification sent to customer {CustomerId}",
      message.CustomerId);

    // Returned, not published: the returned event is the cascade.
    return new NotificationSentEvent {
      CustomerId = message.CustomerId,
      Subject = message.Subject,
      Type = message.Type,
      SentAt = DateTime.UtcNow
    };
  }
}
