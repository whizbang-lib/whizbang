// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace CustomerFanOut.Sample.Models;

/// <summary>
/// One order, as the order service reads it: its own events set every field, and the customer's events change the
/// copied customer fields of every order of that customer.
/// </summary>
public sealed record OrderSummary {
  /// <summary>The order's stream.</summary>
  [StreamId]
  public Guid OrderId { get; init; }

  /// <summary>
  /// The fan-out key: the customer stream this order belongs to. A physical field with an index, so a customer event
  /// finds its orders by the column, live and on a rebuild. Only the order's own events set it.
  /// </summary>
  [PhysicalField]
  [Indexed]
  public Guid CustomerId { get; init; }

  /// <summary>The customer's name, copied when the order was placed and kept current by the customer's renames.</summary>
  public string CustomerName { get; init; } = "";

  /// <summary>Set when the customer is deleted. The order stays: an order outlives its customer.</summary>
  public bool CustomerDeleted { get; init; }

  /// <summary>The order's total.</summary>
  public decimal Total { get; init; }
}
