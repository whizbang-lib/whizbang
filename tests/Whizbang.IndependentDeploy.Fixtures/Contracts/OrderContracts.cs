// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.IndependentDeploy.Contracts;

// One contracts assembly, built twice: LATER is the build a service gets when it is deployed after these changes were
// made, and the build without it is what a service that was not deployed still runs. Each type shows one kind of change.

/// <summary>Where an order stands.</summary>
public enum OrderStatus {
  /// <summary>Placed.</summary>
  Placed = 0,
#if LATER
  /// <summary>Held: a member the earlier build does not have.</summary>
  Held = 1,
#endif
}

/// <summary>A delivery address, nested in a message.</summary>
public sealed record Address {
  /// <summary>The street.</summary>
  public required string Street { get; init; }
#if LATER
  /// <summary>A field added inside a nested type.</summary>
  public string? Unit { get; init; }
#else
  /// <summary>A field the later build renamed to Unit, inside a nested type.</summary>
  public string? Suite { get; init; }
#endif
}

/// <summary>How an order is paid.</summary>
[JsonPolymorphic]
[JsonDerivedType(typeof(CardPayment), "card")]
#if LATER
[JsonDerivedType(typeof(TransferPayment), "transfer")]
#endif
public abstract record Payment;

/// <summary>Paid by card.</summary>
public sealed record CardPayment : Payment {
  /// <summary>The last four digits.</summary>
  public string? LastFour { get; init; }
}

#if LATER
/// <summary>Paid by bank transfer: a derived type the earlier build does not have.</summary>
public sealed record TransferPayment : Payment {
  /// <summary>The transfer's reference.</summary>
  public string? Reference { get; init; }
}
#endif

/// <summary>The control: both builds define it alike.</summary>
public sealed record Unchanged([property: StreamId] Guid OrderId, string Customer) : IEvent;

/// <summary>The later build adds an optional field.</summary>
public sealed record OptionalFieldAdded : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
#if LATER
  /// <summary>Added, optional.</summary>
  public string? Note { get; init; }
#endif
}

/// <summary>The later build adds a required field.</summary>
public sealed record RequiredFieldAdded : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
#if LATER
  /// <summary>Added, required.</summary>
  public required string Region { get; init; }
#endif
}

/// <summary>The later build removes a required field.</summary>
public sealed record RequiredFieldRemoved : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
#if !LATER
  /// <summary>Removed in the later build.</summary>
  public required string LegacyCode { get; init; }
#endif
}

/// <summary>The later build renames a field.</summary>
public sealed record FieldRenamed : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
#if LATER
  /// <summary>The new name.</summary>
  public string? BuyerName { get; init; }
#else
  /// <summary>The old name.</summary>
  public string? CustomerName { get; init; }
#endif
}

/// <summary>The later build changes a number to text.</summary>
public sealed record FieldTypeChanged : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
#if LATER
  /// <summary>Now text.</summary>
  public string? Quantity { get; init; }
#else
  /// <summary>A whole number.</summary>
  public int Quantity { get; init; }
#endif
}

/// <summary>The later build widens a whole number to a decimal.</summary>
public sealed record FieldWidened : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
#if LATER
  /// <summary>Now a decimal.</summary>
  public decimal Amount { get; init; }
#else
  /// <summary>A whole number.</summary>
  public int Amount { get; init; }
#endif
}

/// <summary>The later build sends an enum member the earlier one lacks.</summary>
public sealed record EnumMemberAdded : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
  /// <summary>The status.</summary>
  public OrderStatus Status { get; init; }
}

/// <summary>The later build renames a field of a nested type.</summary>
public sealed record NestedFieldRenamed : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
  /// <summary>The address.</summary>
  public Address? ShipTo { get; init; }
}

/// <summary>The later build sends a derived type the earlier one lacks.</summary>
public sealed record DerivedTypeAdded : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
  /// <summary>The payment.</summary>
  public Payment? Payment { get; init; }
}

/// <summary>A command, with an optional field added.</summary>
public sealed record CommandOptionalFieldAdded : ICommand {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
#if LATER
  /// <summary>Added, optional.</summary>
  public string? Note { get; init; }
#endif
}

#if LATER
/// <summary>A message type the earlier build does not have.</summary>
public sealed record MessageAdded : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
}

/// <summary>The type the earlier build calls MessageBeforeRename, kept one identity by its pin.</summary>
[PinnedId("0f0a4d3e-6c1b-4f0e-9d53-6d5a8f0b7c11")]
public sealed record MessageAfterRename : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
}
#else
/// <summary>The type the later build calls MessageAfterRename.</summary>
[PinnedId("0f0a4d3e-6c1b-4f0e-9d53-6d5a8f0b7c11")]
public sealed record MessageBeforeRename : IEvent {
  /// <summary>The order.</summary>
  [StreamId] public Guid OrderId { get; init; }
}
#endif
