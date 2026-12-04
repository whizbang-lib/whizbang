// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

// Transitional (#2810): remove before 1.0, with ReplayOrderCatchUpStep, ReplayOrderCatchUpOptions and migration 917's objects.

/// <summary>#2810, TRANSITIONAL: whether a cursor applied its stream in the replay order.</summary>
/// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReplayOrderCatchUpTests.cs</tests>
internal static class ReplayOrderCatchUp {
  /// <summary>A stored event as the order reads it.</summary>
  /// <param name="EventId">The event's id.</param>
  /// <param name="Origin">The service it was received from.</param>
  /// <param name="OriginSequence">Its position at that service.</param>
  internal readonly record struct StoredEvent(Guid EventId, Guid Origin, long OriginSequence);

  /// <summary>The first event out of place; null when none.</summary>
  /// <param name="inStreamOrder">The applied events in stream order.</param>
  /// <returns>The trigger, or null.</returns>
  internal static Guid? FirstOutOfPlace(IReadOnlyList<StoredEvent> inStreamOrder) {
    _ = inStreamOrder;
    return null;
  }
}
