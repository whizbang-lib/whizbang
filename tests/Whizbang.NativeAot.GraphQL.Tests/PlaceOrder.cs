// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Transports.Mutations;

namespace Whizbang.NativeAot.GraphQL.Tests;

/// <summary>What the <c>placeOrder</c> mutation answers.</summary>
public sealed class PlaceOrderResult {
  /// <summary>The order's status, as the receptor set it.</summary>
  public required string Status { get; init; }

  /// <summary>The customer the receptor read from the command.</summary>
  public required string CustomerId { get; init; }

  /// <summary>The quantity the receptor read from the command.</summary>
  public required int Quantity { get; init; }
}

/// <summary>
/// A command Whizbang's GraphQL generator turns into the <c>placeOrder</c> mutation, registered with the generated
/// <c>AddWhizbangMutations()</c>: the field is declared through the descriptor and resolved by a generated delegate.
/// </summary>
[CommandEndpoint<PlaceOrderCommand, PlaceOrderResult>(GraphQLMutation = "placeOrder")]
public sealed class PlaceOrderCommand : ICommand {
  /// <summary>The customer placing the order.</summary>
  public required string CustomerId { get; init; }

  /// <summary>How many to order.</summary>
  public required int Quantity { get; init; }
}

/// <summary>Handles <see cref="PlaceOrderCommand"/>, reached through the generated dispatcher, and records the command.</summary>
public sealed class PlaceOrderReceptor : IReceptor<PlaceOrderCommand, PlaceOrderResult> {
  /// <summary>The last command a receptor handled.</summary>
  internal static PlaceOrderCommand? LastCommand { get; set; }

  /// <inheritdoc />
  public ValueTask<PlaceOrderResult> HandleAsync(PlaceOrderCommand message, CancellationToken cancellationToken = default) {
    LastCommand = message;
    return ValueTask.FromResult(new PlaceOrderResult { Status = "placed", CustomerId = message.CustomerId, Quantity = message.Quantity });
  }
}
