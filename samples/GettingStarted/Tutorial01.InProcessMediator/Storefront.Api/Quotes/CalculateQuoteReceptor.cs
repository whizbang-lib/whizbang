// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Storefront.Api.Contracts;
using Whizbang.Core;

namespace Storefront.Api.Quotes;

/// <summary>
/// Ties the <see cref="CalculateQuote"/> request and <see cref="QuoteCalculated"/> result together.
/// Whizbang triggers <see cref="HandleAsync"/> in memory whenever a matching quote command arrives.
/// </summary>
public sealed class CalculateQuoteReceptor : IReceptor<CalculateQuote, QuoteCalculated> {
  public ValueTask<QuoteCalculated> HandleAsync(
      CalculateQuote message,
      CancellationToken cancellationToken = default) {
    var discount = string.Equals(
        message.PromoCode,
        "WELCOME10",
        StringComparison.OrdinalIgnoreCase)
      ? message.Subtotal * 0.10m
      : 0m;

    return ValueTask.FromResult(new QuoteCalculated(
      message.CustomerId,
      message.Subtotal,
      discount,
      message.Subtotal - discount));
  }
}
