// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Storefront.Api.Contracts;

/// <summary>
/// Command/request representing an e-commerce cart promo discount operation to perform.
/// </summary>
public sealed record ApplyDiscount(Guid CartId, decimal Subtotal, string PromoCode);

/// <summary>
/// Strongly typed result returned from performing an <see cref="ApplyDiscount"/> request.
/// </summary>
public sealed record DiscountApplied(
    Guid CartId,
    decimal Subtotal,
    decimal Discount,
    decimal Total);
