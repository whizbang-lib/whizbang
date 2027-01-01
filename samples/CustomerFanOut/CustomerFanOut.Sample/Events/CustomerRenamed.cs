// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace CustomerFanOut.Sample.Events;

/// <summary>
/// A customer was renamed: an event of the customer's stream, written by the customer service as it always was. The
/// order perspective fans it out to the customer's orders; the producer writes nothing new for it.
/// </summary>
[PinnedId("6f1d2c8a-3b4e-4a5f-9c7d-1e2f3a4b5c62")]
public sealed record CustomerRenamed : IEvent {
  /// <summary>The customer's stream: the key value of the orders it targets.</summary>
  [StreamId]
  public required Guid CustomerId { get; init; }

  /// <summary>The new name.</summary>
  public required string Name { get; init; }
}
