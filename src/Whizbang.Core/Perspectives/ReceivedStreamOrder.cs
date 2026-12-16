// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// One stored event of a stream, as the received-stream re-sequence reads it (#1629): what places it in its stream and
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
}

/// <summary>One event the re-sequence moves: from the version it is stored at to the version its origin's order gives it.</summary>
/// <param name="EventId">The event.</param>
/// <param name="FromVersion">The version it is stored at.</param>
/// <param name="ToVersion">The version it takes.</param>
/// <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReceivedStreamOrderTests.cs</tests>
public sealed record ResequencedEvent(Guid EventId, long FromVersion, long ToVersion);

/// <summary>
/// The stored order a received stream should have (#1629): each origin's events in that origin's order, dealt into the
/// versions that origin's events already hold; local events, and the interleaving of different origins, stay where they
/// are stored.
/// </summary>
/// <remarks>
/// <para>
/// Before #1607 a receiver could store one producer stream's events out of the producer's order (an initializer after
/// the field events it initializes). Replay folds origin order within each origin's slots (<see cref="ReplayEventOrder"/>),
/// but everything that reads a stream by version (a store read from a version, a rewind floor, a superseding comparison
/// without origin sequences, a driver whose reads carry no origin) still sees the stored order. The re-sequence stores
/// the order a replay folds, so after it, folding the stream in version order and folding it in replay order are the
/// same fold.
/// </para>
/// <para>
/// This is the rule's C# rendering, dealt through <see cref="ReplayEventOrder"/>. The Postgres re-sequence plans with the
/// rule's one SQL implementation, <c>wh_received_stream_order</c>, which its window marks a stream by too, so a marked
/// stream is always one the plan moves (#3132); a property test over generated streams holds this method and that
/// function to the same moves.
/// </para>
/// <para>
/// The versions are only permuted, never added or removed: the set a stream holds, its first and last version and its
/// length are unchanged, so an append that waits on the stream's lock lands where it would have.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReceivedStreamOrderTests.cs</tests>
public static class ReceivedStreamOrder {
  /// <summary>
  /// The moves that put <paramref name="stream"/> in its origins' order, by version; none for a stream already in it.
  /// </summary>
  /// <param name="stream">Every stored event of one stream, in any order.</param>
  /// <param name="rule">The stream order rule in force, read from the store the stream is in (#2994).</param>
  /// <returns>The events whose version changes, by their new version.</returns>
  /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
  public static IReadOnlyList<ResequencedEvent> Resequence(IReadOnlyList<StoredStreamEvent> stream, StreamOrderRule rule) {
    ArgumentNullException.ThrowIfNull(stream);
    var stored = stream.OrderBy(e => e.Version).ToArray();
    var ordered = ReplayEventOrder.InOriginOrderWithinTheirSlots(
      (StoredStreamEvent[])stored.Clone(), e => e.OriginServiceId, e => e.OriginCommitSequence, e => e.OriginStreamVersion, e => e.EventId,
      rule);
    var moves = new List<ResequencedEvent>();
    for (var slot = 0; slot < stored.Length; slot++) {
      if (ordered[slot].EventId != stored[slot].EventId) {
        moves.Add(new ResequencedEvent(ordered[slot].EventId, ordered[slot].Version, stored[slot].Version));
      }
    }
    return moves;
  }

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
      rule);
    var after = ReplayEventOrder.InOriginOrderWithinTheirSlots(
      filled, e => e.OriginServiceId, e => e.OriginCommitSequence, e => e.OriginStreamVersion, e => e.EventId, rule);
    for (var slot = 0; slot < stored.Length; slot++) {
      if (before[slot].EventId != after[slot].EventId) {
        return stored[slot];
      }
    }
    return null;
  }
}
