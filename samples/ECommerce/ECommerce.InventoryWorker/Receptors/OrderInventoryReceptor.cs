// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace ECommerce.InventoryWorker.Receptors;

/// <summary>
/// Reacts to OrderCreatedEvent from the order service: reserves inventory for each line of the order.
/// </summary>
/// <remarks>
/// The receptor returns one ReserveInventoryCommand per line. Whizbang cascades returned commands as it does returned
/// events, so each one reaches <see cref="ReserveInventoryReceptor"/>, which answers with InventoryReservedEvent.
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade</docs>
public class OrderInventoryReceptor(ILogger<OrderInventoryReceptor> logger) : IReceptor<OrderCreatedEvent, ReserveInventoryCommand[]> {
  public ValueTask<ReserveInventoryCommand[]> HandleAsync(
    OrderCreatedEvent message,
    CancellationToken cancellationToken = default) {

    logger.LogInformation(
      "Order {OrderId} created, reserving inventory for its {LineCount} lines",
      message.OrderId,
      message.LineItems.Count);

    return ValueTask.FromResult<ReserveInventoryCommand[]>([.. message.LineItems.Select(line => new ReserveInventoryCommand {
      OrderId = message.OrderId,
      ProductId = line.ProductId,
      Quantity = line.Quantity
    })]);
  }
}
