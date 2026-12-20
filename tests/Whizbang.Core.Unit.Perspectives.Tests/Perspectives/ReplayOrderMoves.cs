// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The moves that store a received stream in the replay's order: each slot whose event
/// <c>ReplayEventOrder.InOriginOrderWithinTheirSlots</c> changes, from the version the event is stored at to the slot's.
/// The re-sequence plans the same moves in SQL (<c>wh_received_stream_order</c>, #3132), which a property test holds to
/// this order.
/// </summary>
internal static class ReplayOrderMoves {
  public static List<ResequencedEvent> Of(IReadOnlyList<StoredStreamEvent> stream, StreamOrderRule rule) {
    var stored = stream.OrderBy(e => e.Version).ToArray();
    var ordered = ReplayEventOrder.InOriginOrderWithinTheirSlots(
      (StoredStreamEvent[])stored.Clone(), e => e.OriginServiceId, e => e.OriginCommitSequence, e => e.OriginStreamVersion,
      e => e.EventId, rule, e => e.CompositeId);
    return [.. stored
      .Select((slot, i) => (Event: ordered[i], Slot: slot))
      .Where(x => x.Event.EventId != x.Slot.EventId)
      .Select(x => new ResequencedEvent(x.Event.EventId, x.Event.Version, x.Slot.Version))];
  }
}
