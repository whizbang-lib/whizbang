// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

// Transitional (#2810): remove before 1.0, with ReplayOrderCatchUpStep, ReplayOrderCatchUpOptions and migration 917's objects.

/// <summary>
/// #2810, TRANSITIONAL: whether a cursor applied its stream in the replay order. The live apply folds a stream in its
/// stream order (version); a replay folds it in <see cref="ReplayEventOrder"/>'s order. Where the two differ, the row a
/// release before the ordering fixes built in arrival order is not the row a replay builds.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReplayOrderCatchUpTests.cs</tests>
internal static class ReplayOrderCatchUp {
  /// <summary>
  /// A stored event as the order reads it: its id, the service it was received from and its positions there.
  /// </summary>
  /// <param name="EventId">The event's id.</param>
  /// <param name="Origin">The service it was received from; <see cref="Guid.Empty"/> for a local event.</param>
  /// <param name="OriginSequence">Its commit sequence at that service; zero or less when it carries none.</param>
  /// <param name="OriginVersion">Its stream version at that service (#2800); null when it carries none.</param>
  internal readonly record struct StoredEvent(Guid EventId, Guid Origin, long OriginSequence, long? OriginVersion = null) {
    /// <summary>
    /// #3216: the composite it was expanded from, when it is a composite's derived child (read from the first hop it
    /// stored); null otherwise. A child without a position is placed by its composite, as the replay places it.
    /// </summary>
    public Guid? CompositeId { get; init; }
  }

  /// <summary>
  /// The first event whose place in stream order differs from its place in the replay order: the earliest out-of-place
  /// event, from which a rewind replays every misplaced one. Null when the two orders agree.
  /// </summary>
  /// <param name="inStreamOrder">The events the perspective applied, in stream order (by version).</param>
  /// <param name="rule">The stream order rule in force, read from the store (#2994).</param>
  /// <returns>The trigger a rewind starts from, or null.</returns>
  internal static Guid? FirstOutOfPlace(IReadOnlyList<StoredEvent> inStreamOrder, StreamOrderRule rule) {
    var replay = ReplayEventOrder.InOriginOrderWithinTheirSlots(
      [.. inStreamOrder], static e => e.Origin, static e => e.OriginSequence, static e => e.OriginVersion, static e => e.EventId,
      rule, static e => e.CompositeId);   // #3216: a composite's child takes its composite's place, as the replay gives it
    for (var i = 0; i < replay.Length; i++) {
      if (replay[i].EventId != inStreamOrder[i].EventId) {
        return inStreamOrder[i].EventId;
      }
    }
    return null;
  }
}
