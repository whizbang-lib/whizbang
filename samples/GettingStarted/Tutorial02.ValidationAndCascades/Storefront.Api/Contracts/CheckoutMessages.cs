// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Dispatch;

namespace Storefront.Api.Contracts;

/// <summary>
/// Command/request representing an e-commerce checkout cart submission.
/// </summary>
public sealed record SubmitCartCommand(Guid CartId, int ItemCount, decimal Total);

/// <summary>
/// Strongly typed receipt returned immediately to the caller once the cart is accepted.
/// </summary>
public sealed record CartAcceptedReceipt(Guid CartId, DateTimeOffset AcceptedAt);

/// <summary>
/// Business refusal payload serialized for HTTP clients when a guard refuses checkout.
/// </summary>
public sealed record CartRefusedResponse(string Code, string Reason);

/// <summary>
/// Domain event auto-cascaded in-process when <see cref="SubmitCartCommand"/> succeeds.
/// Removing <see cref="DispatchModes.Local"/> later lets the same event flow through an outbox and broker.
/// </summary>
[PinnedId("e8c4b110-9c2d-4f1a-8e33-4a9b61c2d002")]
[DefaultRouting(DispatchModes.Local)]
public sealed record CartSubmittedEvent(
    [property: StreamId] Guid CartId,
    int ItemCount,
    decimal Total) : IEvent;

[JsonSerializable(typeof(SubmitCartCommand))]
[JsonSerializable(typeof(CartAcceptedReceipt))]
[JsonSerializable(typeof(CartRefusedResponse))]
internal sealed partial class StorefrontJsonContext : JsonSerializerContext;
