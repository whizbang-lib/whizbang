// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Storefront.Api.Contracts;
using Whizbang.Core;

namespace Storefront.Api.Checkout;

/// <summary>
/// Refuses invalid carts immediately with <see cref="CommandRefusedException"/> before
/// returning a tuple containing the HTTP receipt and local domain event.
/// </summary>
public sealed class SubmitCartReceptor(CartCheckoutLog? log = null)
    : IReceptor<SubmitCartCommand, (CartAcceptedReceipt, CartSubmittedEvent)> {
  public ValueTask<(CartAcceptedReceipt, CartSubmittedEvent)> HandleAsync(
      SubmitCartCommand message,
      CancellationToken cancellationToken = default) {
    if (message.ItemCount <= 0) {
      throw new CommandRefusedException("empty-cart", "Cannot submit an empty cart.");
    }

    if (message.Total < 0m) {
      throw new CommandRefusedException("invalid-total", "Cart total cannot be negative.");
    }

    log?.RecordCheckoutExecution(message.CartId);

    var accepted = new CartAcceptedReceipt(message.CartId, DateTimeOffset.UtcNow);
    var evt = new CartSubmittedEvent(message.CartId, message.ItemCount, message.Total);
    return ValueTask.FromResult((accepted, evt));
  }
}
