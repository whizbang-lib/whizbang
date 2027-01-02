// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace ECommerce.ShippingWorker.Receptors;

/// <summary>
/// Handles PaymentProcessedEvent DIRECTLY and returns CreateShipmentCommand.
/// This demonstrates that EVENTS can have RECEPTORS (not just perspectives!)
/// </summary>
/// <remarks>
/// Returning the command is what dispatches it: Whizbang cascades a returned command to
/// <see cref="CreateShipmentReceptor"/>. Sending it through the dispatcher as well would create the shipment twice.
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade</docs>
public class PaymentShippingReceptor(ILogger<PaymentShippingReceptor> logger) : IReceptor<PaymentProcessedEvent, CreateShipmentCommand> {

  public ValueTask<CreateShipmentCommand> HandleAsync(
    PaymentProcessedEvent message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation(
      "Payment processed for order {OrderId}, initiating shipment creation",
      message.OrderId);

    // In a real system, would look up shipping address from order
    return ValueTask.FromResult(new CreateShipmentCommand {
      OrderId = message.OrderId,
      CustomerId = message.CustomerId,
      ShippingAddress = "123 Main St, City, State 12345"
    });
  }
}
