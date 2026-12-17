// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The moves that store a received stream in the order a replay folds it (<see cref="ReplayEventOrder.Order"/>): each
/// slot whose event the replay's order changes, from the version the event is stored at to the slot's. The C# side of the
/// tests that hold the re-sequence's SQL (<c>wh_received_stream_order</c>, #3132) to the replay's order.
/// </summary>
internal static class ReplayOrderMoves {
  public static List<ResequencedEvent> Of(IReadOnlyList<StoredStreamEvent> stream, StreamOrderRule rule) {
    var stored = stream.OrderBy(e => e.Version).ToArray();
    var versionOf = stored.ToDictionary(e => e.EventId, e => e.Version);
    var replayed = ReplayEventOrder.Order([.. stored.Select(_envelope)], rule);
    return [.. stored
      .Select((slot, i) => (EventId: replayed[i].MessageId.Value, Slot: slot))
      .Where(x => x.EventId != x.Slot.EventId)
      .Select(x => new ResequencedEvent(x.EventId, versionOf[x.EventId], x.Slot.Version))];
  }

  private sealed record ProbeEvent : IEvent;

  // A stored event as a replay reads it: its version here, and its origin's positions.
  private static MessageEnvelope<IEvent> _envelope(StoredStreamEvent e) =>
    new(MessageId.From(e.EventId), new ProbeEvent(), []) {
      LocalStreamVersion = e.Version,
      SourceServiceId = e.OriginServiceId,
      SourceCommitSequence = e.OriginCommitSequence,
      SourceStreamVersion = e.OriginStreamVersion,
    };
}
