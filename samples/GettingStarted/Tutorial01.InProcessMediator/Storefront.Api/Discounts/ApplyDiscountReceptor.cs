// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Storefront.Api.Contracts;
using Whizbang.Core;

namespace Storefront.Api.Discounts;

/// <summary>
/// Ties the <see cref="ApplyDiscount"/> request and <see cref="DiscountApplied"/> result together.
/// Whizbang triggers <see cref="HandleAsync"/> in memory whenever a matching discount command arrives.
/// </summary>
public sealed class ApplyDiscountReceptor : IReceptor<ApplyDiscount, DiscountApplied> {
  public ValueTask<DiscountApplied> HandleAsync(
      ApplyDiscount message,
      CancellationToken cancellationToken = default) {
    var discount = string.Equals(
        message.PromoCode,
        "WELCOME10",
        StringComparison.OrdinalIgnoreCase)
      ? message.Subtotal * 0.10m
      : 0m;

    return ValueTask.FromResult(new DiscountApplied(
      message.CartId,
      message.Subtotal,
      discount,
      message.Subtotal - discount));
  }
}
