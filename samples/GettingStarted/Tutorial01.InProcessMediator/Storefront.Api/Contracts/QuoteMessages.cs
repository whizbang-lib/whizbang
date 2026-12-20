// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;

namespace Storefront.Api.Contracts;

/// <summary>
/// Command/request representing an e-commerce cart quote calculation to perform.
/// </summary>
public sealed record CalculateQuote(Guid CustomerId, decimal Subtotal, string PromoCode);

/// <summary>
/// Strongly typed result returned from performing a <see cref="CalculateQuote"/> request.
/// </summary>
public sealed record QuoteCalculated(
    Guid CustomerId,
    decimal Subtotal,
    decimal Discount,
    decimal Total);

[JsonSerializable(typeof(CalculateQuote))]
[JsonSerializable(typeof(QuoteCalculated))]
internal sealed partial class StorefrontJsonContext : JsonSerializerContext;
