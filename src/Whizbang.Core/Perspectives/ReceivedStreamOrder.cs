// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// One stored event of a stream, as the origin-position fill reads it (#2544): what places it in its stream and
/// in its origin's order, and nothing else.
/// </summary>
/// <param name="EventId">The event.</param>
/// <param name="Version">The version it is stored at.</param>
/// <param name="OriginServiceId">The service it was received from; <see cref="Guid.Empty"/> for a local event.</param>
/// <param name="OriginCommitSequence">Its position at that service; zero when it carries none.</param>
/// <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReceivedStreamOrderTests.cs</tests>
public readonly record struct StoredStreamEvent(Guid EventId, long Version, Guid OriginServiceId, long OriginCommitSequence) {
  /// <summary>
  /// Its stream version at that service (#2800), which places it among its origin's events when it carries no commit
  /// sequence; null when the origin sent none (an older producer, or history from before versions).
  /// </summary>
  /// <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
  public long? OriginStreamVersion { get; init; }

  /// <summary>
  /// #3216: the composite it was expanded from, when it is a composite's derived child (the message its first hop names,
  /// whose child id it is); null otherwise. A child without a position is placed by its composite's id, never its own.
  /// </summary>
  /// <docs>fundamentals/event-store/origin-version-order#composite-children</docs>
  public Guid? CompositeId { get; init; }
}

/// <summary>One event the re-sequence moves: from the version it is stored at to the version its origin's order gives it.</summary>
/// <param name="EventId">The event.</param>
/// <param name="FromVersion">The version it is stored at.</param>
/// <param name="ToVersion">The version it takes.</param>
/// <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReceivedStreamOrderTests.cs</tests>
public sealed record ResequencedEvent(Guid EventId, long FromVersion, long ToVersion);

/// <summary>
/// Where filling a received stream's missing origin positions changes the order a replay folds it in (#2544, #2571).
/// The order is the replay's own (<see cref="ReplayEventOrder"/>): each origin's events dealt, in that origin's order,
/// into the versions that origin's events hold; local events, and the interleaving of different origins, stay where they
/// are stored.
/// </summary>
/// <remarks>
/// <para>
/// The received-stream re-sequence (#1629) stores a stream in that same order. It plans in SQL, with the order's one SQL
/// implementation, <c>wh_received_stream_order</c>, which its window marks a stream by too, so a marked stream is always
/// one the plan moves (#3132); a property test over generated streams holds that function to
/// <see cref="ReplayEventOrder"/>. Its moves are <see cref="ResequencedEvent"/>s, and the versions are only permuted,
/// never added or removed.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReceivedStreamOrderTests.cs</tests>
public static class ReceivedStreamOrder {
  /// <summary>
  /// Whether filling missing origin positions changes the order a replay folds <paramref name="stream"/> in (#2544). An
  /// event of an origin with no position is placed among that origin's events by its id; once its position is known it
  /// is placed by the position, which can put it elsewhere. Only then has a perspective that applied the stream applied
  /// it in an order the replay no longer gives, and only then does the stream need a rewind.
  /// </summary>
  /// <param name="stream">Every stored event of one stream that the fill's origin produced (other origins' and local
  /// events keep their places either way), in any order.</param>
  /// <param name="fills">The positions to fill, by event id. A fill for an event that already has a position is ignored:
  /// a position is never overwritten.</param>
  /// <param name="rule">The stream order rule in force, read from the store the stream is in (#2994).</param>
  /// <returns>True when the replay order before the fill differs from the order after it.</returns>
  /// <exception cref="ArgumentNullException">An argument is null.</exception>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReceivedStreamOrderTests.cs</tests>
  public static bool FillChangesTheOrder(IReadOnlyList<StoredStreamEvent> stream, IReadOnlyDictionary<Guid, long> fills, StreamOrderRule rule) =>
    FirstSlotTheFillChanges(stream, fills, rule) is not null;

  /// <summary>
  /// Where filling missing origin positions first changes the order a replay folds <paramref name="stream"/> in (#2571):
  /// the stored event at the first version whose slot the replay fills with a different event after the fill than
  /// before it, or null when the fill changes nothing.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A perspective replays only the event types it handles, and the id merge that places an unpositioned event among
  /// its origin's positioned ones is not stable under taking a subset: a fill can reorder a whole stream and leave one
  /// perspective's events in the same order, or leave the whole stream in order and reorder one perspective's events.
  /// So the caller passes one perspective's events, never the whole stream, and gets that perspective's answer.
  /// </para>
  /// <para>
  /// Every slot below the returned version folds the same event before and after the fill, so a fold held by a snapshot
  /// below it is still the replay's fold: the rewind starts at this version and keeps the snapshots below it. The slots
  /// from it on hold the same events in another order.
  /// </para>
  /// </remarks>
  /// <param name="stream">The stored events of one stream that the fill's origin produced and one perspective reads
  /// (other origins' and local events keep their places either way), in any order.</param>
  /// <param name="fills">The positions to fill, by event id. A fill for an event that already has a position is ignored:
  /// a position is never overwritten.</param>
  /// <param name="rule">The stream order rule in force, read from the store the stream is in (#2994).</param>
  /// <returns>The event stored at the first version whose replayed event the fill changes; null when the replay order
  /// before the fill equals the order after it.</returns>
  /// <exception cref="ArgumentNullException">An argument is null.</exception>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReceivedStreamOrderTests.cs</tests>
  public static StoredStreamEvent? FirstSlotTheFillChanges(
      IReadOnlyList<StoredStreamEvent> stream, IReadOnlyDictionary<Guid, long> fills, StreamOrderRule rule) {
    ArgumentNullException.ThrowIfNull(stream);
    ArgumentNullException.ThrowIfNull(fills);
    var stored = stream.OrderBy(e => e.Version).ToArray();
    var filled = stored
      .Select(e => e.OriginCommitSequence <= 0 && fills.TryGetValue(e.EventId, out var position) && position > 0
        ? e with { OriginCommitSequence = position }
        : e)
      .ToArray();
    // Both are dealt in place, into copies: stored keeps the version order the slots are read from.
    var before = ReplayEventOrder.InOriginOrderWithinTheirSlots(
      (StoredStreamEvent[])stored.Clone(), e => e.OriginServiceId, e => e.OriginCommitSequence, e => e.OriginStreamVersion, e => e.EventId,
      rule, e => e.CompositeId);
    var after = ReplayEventOrder.InOriginOrderWithinTheirSlots(
      filled, e => e.OriginServiceId, e => e.OriginCommitSequence, e => e.OriginStreamVersion, e => e.EventId, rule,
      e => e.CompositeId);
    for (var slot = 0; slot < stored.Length; slot++) {
      if (before[slot].EventId != after[slot].EventId) {
        return stored[slot];
      }
    }
    return null;
  }
}
