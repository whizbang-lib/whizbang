// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.NotificationWorker.Receptors;
using Microsoft.Extensions.Logging.Abstractions;

namespace ECommerce.NotificationWorker.Tests;

/// <summary>
/// Tests for <see cref="SendNotificationReceptor"/>.
/// </summary>
public class SendNotificationReceptorTests {
  [Test]
  public async Task HandleAsync_SendsNotification_ReturnsNotificationSentEventToBeCascadedAsync() {
    // Arrange: the receptor takes no dispatcher, so it cannot publish a second copy of the event it returns
    var receptor = new SendNotificationReceptor(NullLogger<SendNotificationReceptor>.Instance);

    var command = new SendNotificationCommand {
      CustomerId = "customer-123",
      Subject = "Order Confirmation",
      Message = "Your order has been confirmed.",
      Type = NotificationType.Email
    };

    // Act
    var result = await receptor.HandleAsync(command, CancellationToken.None);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result.CustomerId).IsEqualTo("customer-123");
    await Assert.That(result.Subject).IsEqualTo("Order Confirmation");
    await Assert.That(result.Type).IsEqualTo(NotificationType.Email);
  }

  [Test]
  public async Task HandleAsync_KeepsTheNotificationTypeAsync() {
    var receptor = new SendNotificationReceptor(NullLogger<SendNotificationReceptor>.Instance);

    var command = new SendNotificationCommand {
      CustomerId = "customer-456",
      Subject = "Shipping Update",
      Message = "Your order has shipped.",
      Type = NotificationType.Sms
    };

    var result = await receptor.HandleAsync(command, CancellationToken.None);

    await Assert.That(result.CustomerId).IsEqualTo("customer-456");
    await Assert.That(result.Type).IsEqualTo(NotificationType.Sms);
  }
}
