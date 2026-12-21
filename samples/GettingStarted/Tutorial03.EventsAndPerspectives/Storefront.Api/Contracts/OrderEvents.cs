// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Storefront.Api.Perspectives;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Dispatch;

namespace Storefront.Api.Contracts;

/// <summary>Write-side command placing a new storefront order.</summary>
public sealed record PlaceOrderCommand(Guid OrderId, string Customer, decimal Total);

/// <summary>Write-side command marking an existing storefront order as shipped.</summary>
public sealed record ShipOrderCommand(Guid OrderId, DateTimeOffset ShippedAt);

/// <summary>Immediate receipt returned to the caller after a write command succeeds.</summary>
public sealed record OrderReceipt(Guid OrderId, string Status);

/// <summary>Domain event emitted when an order is created.</summary>
[PinnedId("7f1e3c4a-9b28-4d6e-8c12-1a4b5d6e7f01")]
[DefaultRouting(DispatchModes.Local)]
public sealed record OrderPlacedEvent(
    [property: StreamId] Guid OrderId,
    string Customer,
    decimal Total) : IEvent;

/// <summary>Domain event emitted when an existing order ships.</summary>
[PinnedId("9b2d4e6f-1a38-4c7d-9e23-2b5c6e7f8a02")]
[DefaultRouting(DispatchModes.Local)]
public sealed record OrderShippedEvent(
    [property: StreamId] Guid OrderId,
    DateTimeOffset ShippedAt) : IEvent;

[JsonSerializable(typeof(PlaceOrderCommand))]
[JsonSerializable(typeof(ShipOrderCommand))]
[JsonSerializable(typeof(OrderReceipt))]
[JsonSerializable(typeof(OrderSummaryView))]
internal sealed partial class StorefrontJsonContext : JsonSerializerContext;
