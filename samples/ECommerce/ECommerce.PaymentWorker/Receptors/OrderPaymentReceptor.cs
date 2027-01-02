// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace ECommerce.PaymentWorker.Receptors;

/// <summary>
/// Reacts to OrderCreatedEvent from the order service: starts the order's payment.
/// </summary>
/// <remarks>
/// The receptor returns ProcessPaymentCommand. Whizbang cascades a returned command as it does a returned event, so it
/// reaches <see cref="ProcessPaymentReceptor"/>, which answers with PaymentProcessedEvent or PaymentFailedEvent.
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade</docs>
public class OrderPaymentReceptor(ILogger<OrderPaymentReceptor> logger) : IReceptor<OrderCreatedEvent, ProcessPaymentCommand> {
  public ValueTask<ProcessPaymentCommand> HandleAsync(
    OrderCreatedEvent message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation(
      "Order {OrderId} created, taking payment of ${Amount}",
      message.OrderId,
      message.TotalAmount);

    return ValueTask.FromResult(new ProcessPaymentCommand {
      OrderId = message.OrderId.Value.ToString(),
      CustomerId = message.CustomerId.Value.ToString(),
      Amount = message.TotalAmount
    });
  }
}
