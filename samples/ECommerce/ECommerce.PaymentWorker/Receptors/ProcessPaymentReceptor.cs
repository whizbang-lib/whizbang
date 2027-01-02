// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using ECommerce.PaymentWorker.Payments;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace ECommerce.PaymentWorker.Receptors;

/// <summary>
/// Handles ProcessPaymentCommand and returns the payment's outcome: PaymentProcessedEvent or PaymentFailedEvent.
/// </summary>
/// <remarks>
/// A declined payment is an outcome of the order, not a fault of the service, so it is returned as an event like a
/// successful one and the command is handled once either way. Whizbang cascades whichever event is returned; the
/// receptor publishes nothing itself.
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade</docs>
public class ProcessPaymentReceptor(IPaymentGateway gateway, ILogger<ProcessPaymentReceptor> logger) : IReceptor<ProcessPaymentCommand, IEvent> {

  public async ValueTask<IEvent> HandleAsync(
    ProcessPaymentCommand message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation(
      "Processing payment of ${Amount} for customer {CustomerId} and order {OrderId}",
      message.Amount,
      message.CustomerId,
      message.OrderId);

    var authorization = await gateway.AuthorizeAsync(message, cancellationToken);

    if (authorization.TransactionId is { } transactionId) {
      logger.LogInformation(
        "Payment processed successfully for order {OrderId} with transaction {TransactionId}",
        message.OrderId,
        transactionId);

      return new PaymentProcessedEvent {
        OrderId = message.OrderId,
        CustomerId = message.CustomerId,
        Amount = message.Amount,
        TransactionId = transactionId
      };
    }

    var reason = authorization.DeclineReason ?? "Declined";
    logger.LogWarning(
      "Payment failed for order {OrderId}: {Reason}",
      message.OrderId,
      reason);

    return new PaymentFailedEvent {
      OrderId = message.OrderId,
      CustomerId = message.CustomerId,
      Reason = reason
    };
  }
}
