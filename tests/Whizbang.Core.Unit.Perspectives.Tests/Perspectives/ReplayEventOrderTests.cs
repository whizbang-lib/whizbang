// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The order a replay folds a stream in (#1331). Each test builds a batch whose ids disagree with the order it
/// should come back in, so a comparator that fell back to id order would fail it.
/// </summary>
public class ReplayEventOrderTests {
  private sealed record ProbeEvent : IEvent;

  private static readonly Guid _originA = Guid.Parse("0199a000-0000-7000-8000-00000000000a");
  private static readonly Guid _originB = Guid.Parse("0199a000-0000-7000-8000-00000000000b");

  // Ascending ids: _id(1) < _id(2) < _id(3).
  private static MessageId _id(int n) => MessageId.From(Guid.Parse($"0199b000-0000-7000-8000-{n:D12}"));

  private static MessageEnvelope<IEvent> _event(int id, long? local = null, Guid origin = default, long source = 0) =>
    new(_id(id), new ProbeEvent(), []) {
      LocalCommitSequence = local,
      SourceServiceId = origin,
      SourceCommitSequence = source
    };

  private static async Task _assertOrderAsync(IReadOnlyList<MessageEnvelope<IEvent>> ordered, params int[] ids) {
    await Assert.That(ordered.Select(e => e.MessageId).ToArray()).IsEquivalentTo(ids.Select(_id).ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  private static MessageEnvelope<IEvent> _versioned(int id, long version, long? local) =>
    new(_id(id), new ProbeEvent(), []) { LocalStreamVersion = version, LocalCommitSequence = local };

  [Test]
  public async Task Order_WhenCommitSequencesRunBackwardAgainstVersions_FollowsTheStreamsVersionsAsync() {
    // #1352: rows stamped after the fact carry commit sequences unrelated to the order the stream was written in.
    // The live apply folded them by version; a replay by commit sequence applies the stream's last event first.
    var ordered = ReplayEventOrder.Order([
      _versioned(1, version: 43, local: 352_375),
      _versioned(2, version: 59, local: 331_052),
      _versioned(3, version: 118, local: 48_585),
      _versioned(4, version: 120, local: 41_817)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 2, 3, 4);
  }

  [Test]
  public async Task Order_WhenEveryCommitSequenceRunsBackward_FollowsTheVersionsAcrossALongStreamAsync() {
    // Ten events stamped in exactly the reverse of the order they were written: the worst case, end to end.
    var batch = Enumerable.Range(1, 10).Select(i => _versioned(i, version: i, local: 1_000 - i)).Reverse().ToArray();

    var ordered = ReplayEventOrder.Order(batch, StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10);
  }

  [Test]
  public async Task Order_WhenEventsComeFromDifferentOrigins_FollowsTheVersionsNotTheCommitSequencesAsync() {
    // Origin order needs one origin; with two, the stream's own versions decide, not the local stamps.
    var ordered = ReplayEventOrder.Order([
      new(_id(1), new ProbeEvent(), []) { LocalStreamVersion = 1, LocalCommitSequence = 90, SourceServiceId = _originA, SourceCommitSequence = 1 },
      new(_id(2), new ProbeEvent(), []) { LocalStreamVersion = 2, LocalCommitSequence = 10, SourceServiceId = _originB, SourceCommitSequence = 2 }], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 2);
  }

  [Test]
  public async Task Order_WhenSomeEventsAreUnstampedButAllHaveVersions_FollowsTheVersionsAsync() {
    // The stamper lagging no longer degrades a replay to id order: the version does not depend on it.
    var ordered = ReplayEventOrder.Order([
      _versioned(3, version: 1, local: null),
      _versioned(1, version: 2, local: 50),
      _versioned(2, version: 3, local: null)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 3, 1, 2);
  }

  [Test]
  public async Task Order_GivesTheSameResultForEveryArrangementOfTheBatchAsync() {
    MessageEnvelope<IEvent>[] batch = [
      _versioned(4, version: 1, local: 40), _versioned(2, version: 2, local: 10),
      _versioned(3, version: 3, local: 30), _versioned(1, version: 4, local: 20)];
    int[][] arrangements = [[0, 1, 2, 3], [3, 2, 1, 0], [2, 0, 3, 1], [1, 3, 0, 2]];

    foreach (var arrangement in arrangements) {
      var ordered = ReplayEventOrder.Order([.. arrangement.Select(i => batch[i])], StreamOrderRule.SequenceFirst);
      await _assertOrderAsync(ordered, 4, 2, 3, 1);
    }
  }

  [Test]
  public async Task Order_WhenOneOriginStampsEveryEvent_FollowsOriginOrderOverVersionOrderAsync() {
    // A reconciled straggler is appended last here (the highest version) but belongs in its origin slot.
    var ordered = ReplayEventOrder.Order([
      new(_id(1), new ProbeEvent(), []) { LocalStreamVersion = 1, SourceServiceId = _originA, SourceCommitSequence = 5 },
      new(_id(2), new ProbeEvent(), []) { LocalStreamVersion = 2, SourceServiceId = _originA, SourceCommitSequence = 6 },
      new(_id(3), new ProbeEvent(), []) { LocalStreamVersion = 3, SourceServiceId = _originA, SourceCommitSequence = 4 }], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 3, 1, 2);
  }

  [Test]
  public async Task Order_WhenAnEventHasNoVersion_FallsBackToCommitOrderAsync() {
    // A partial mix would interleave two orderings, as with commit sequences below.
    var ordered = ReplayEventOrder.Order([
      _versioned(1, version: 2, local: 11),
      new(_id(2), new ProbeEvent(), []) { LocalCommitSequence = 10 }], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 2, 1);
  }

  [Test]
  public async Task Order_WhenEveryEventIsStamped_FollowsCommitOrderNotIdsAsync() {
    // The #1331 shape: the event committed first carries the highest id.
    var ordered = ReplayEventOrder.Order([_event(3, local: 10), _event(1, local: 11), _event(2, local: 12)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 3, 1, 2);
  }

  [Test]
  public async Task Order_WhenOneOriginStampsEveryEvent_FollowsOriginOrderOverLocalOrderAsync() {
    // A reconciled straggler: first at its origin, last to arrive here.
    var ordered = ReplayEventOrder.Order([
      _event(1, local: 20, origin: _originA, source: 5),
      _event(2, local: 21, origin: _originA, source: 6),
      _event(3, local: 22, origin: _originA, source: 4)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 3, 1, 2);
  }

  [Test]
  public async Task Order_WhenOriginsDiffer_FollowsCommitOrderAsync() {
    var ordered = ReplayEventOrder.Order([
      _event(1, local: 31, origin: _originA, source: 1),
      _event(2, local: 30, origin: _originB, source: 9)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 2, 1);
  }

  /// <summary>
  /// An event of the origin with no origin position (a redelivery that lost it) is still the origin's (#2379): it is
  /// placed among the origin's events by its id, which the origin minted in order, not left in its arrival slot.
  /// </summary>
  [Test]
  public async Task Order_WhenAnEventHasNoOriginSequence_TakesItsPlaceInTheOriginByIdAsync() {
    var ordered = ReplayEventOrder.Order([
      _event(1, local: 41, origin: _originA, source: 1),
      _event(2, local: 40, origin: _originA, source: 0)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 2);
  }

  /// <summary>
  /// The deployed shape of #2379: the origin produced three Started events (ids 1 to 3) and then Completed (id 4). The
  /// consumer stored Completed first, then the Started events redelivered from a dead letter, two of which lost their
  /// origin position. The replay folds the producer's order.
  /// </summary>
  [Test]
  public async Task Order_OneOriginsEventsWithNoOriginPosition_TakeTheirPlacesByIdAsync() {
    var ordered = ReplayEventOrder.Order([
      _event(4, local: 100, origin: _originA, source: 50),
      _event(1, local: 200, origin: _originA, source: 20),
      _event(2, local: 300, origin: _originA, source: 0),
      _event(3, local: 301, origin: _originA, source: 0)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 2, 3, 4);
  }

  /// <summary>
  /// The merge keeps the origin's positions among the positioned events and the ids among the unpositioned ones, and
  /// places an unpositioned event before the first positioned event whose id sorts after its own (#2379).
  /// </summary>
  [Test]
  public async Task Order_UnpositionedEventsOfAnOrigin_MergeByIdAmongItsPositionedOnesAsync() {
    var ordered = ReplayEventOrder.Order([
      _event(5, local: 1, origin: _originA, source: 0),
      _event(2, local: 2, origin: _originA, source: 9),
      _event(4, local: 3, origin: _originA, source: 3),
      _event(1, local: 4, origin: _originA, source: 0),
      _event(6, local: 5)], StreamOrderRule.SequenceFirst);

    // Positioned by origin position: 4 (3), then 2 (9). Unpositioned by id: 1, 5. Merged on the id: 1 < 4, then 4, 2,
    // then 5. The local event keeps its slot.
    await _assertOrderAsync(ordered, 1, 4, 2, 5, 6);
  }

  [Test]
  public async Task Order_WhenAnyEventIsUnstamped_FallsBackToIdOrderAsync() {
    // A partial mix would interleave two orderings, so the whole batch takes id order.
    var ordered = ReplayEventOrder.Order([_event(3, local: 1), _event(2), _event(1, local: 2)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 2, 3);
  }

  [Test]
  public async Task Order_WhenCommitSequencesTie_BreaksOnTheIdAsync() {
    var ordered = ReplayEventOrder.Order([_event(2, local: 7), _event(1, local: 7)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 2);
  }

  [Test]
  public async Task Order_WhenOriginSequencesTie_BreaksOnTheIdAsync() {
    var ordered = ReplayEventOrder.Order([
      _event(2, local: 1, origin: _originA, source: 3),
      _event(1, local: 2, origin: _originA, source: 3)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 2);
  }

  // ===== #2257: a stream holding events of more than one origin, or origin events and local ones =====

  [Test]
  public async Task Order_WhenAnOriginsEventsArriveOutOfOrderAmongLocalEvents_PutsThemInOriginOrderInTheirSlotsAsync() {
    // The update the origin committed before its delete arrived after it. Local events keep their places; the origin's
    // two events swap into origin order within the places they hold.
    var ordered = ReplayEventOrder.Order([
      _event(1, local: 10),                                     // local
      _event(2, local: 11, origin: _originA, source: 8),        // the delete, committed second at the origin
      _event(3, local: 12),                                     // local
      _event(4, local: 13, origin: _originA, source: 7)], StreamOrderRule.SequenceFirst);      // the update, committed first, arrived last

    await _assertOrderAsync(ordered, 1, 4, 3, 2);
  }

  [Test]
  public async Task Order_WhenTwoOriginsInterleave_EachFollowsItsOwnOriginOrder_AndTheInterleavingIsArrivalAsync() {
    var ordered = ReplayEventOrder.Order([
      _event(1, local: 20, origin: _originA, source: 6),
      _event(2, local: 21, origin: _originB, source: 3),
      _event(3, local: 22, origin: _originA, source: 5),
      _event(4, local: 23, origin: _originB, source: 2),
      _event(5, local: 24, origin: _originA, source: 4)], StreamOrderRule.SequenceFirst);

    // A's slots (1st, 3rd, 5th) take A's events by origin sequence (5, 3, 1); B's slots (2nd, 4th) take 4 then 2.
    await _assertOrderAsync(ordered, 5, 4, 3, 2, 1);
  }

  [Test]
  public async Task Order_WhenStreamVersionsDecideTheLocalOrder_OriginEventsStillTakeOriginOrderInTheirSlotsAsync() {
    var ordered = ReplayEventOrder.Order([
      new(_id(1), new ProbeEvent(), []) { LocalStreamVersion = 1 },
      new(_id(2), new ProbeEvent(), []) { LocalStreamVersion = 2, SourceServiceId = _originA, SourceCommitSequence = 9 },
      new(_id(3), new ProbeEvent(), []) { LocalStreamVersion = 3, SourceServiceId = _originA, SourceCommitSequence = 4 }], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 3, 2);
  }

  [Test]
  public async Task Order_AMixedStream_GivesTheSameResultForEveryArrangementOfTheBatchAsync() {
    MessageEnvelope<IEvent>[] batch = [
      _event(1, local: 10),
      _event(2, local: 11, origin: _originA, source: 8),
      _event(3, local: 12, origin: _originB, source: 1),
      _event(4, local: 13, origin: _originA, source: 7)];
    int[][] arrangements = [[0, 1, 2, 3], [3, 2, 1, 0], [2, 0, 3, 1], [1, 3, 0, 2]];

    foreach (var arrangement in arrangements) {
      var ordered = ReplayEventOrder.Order([.. arrangement.Select(i => batch[i])], StreamOrderRule.SequenceFirst);
      await _assertOrderAsync(ordered, 1, 4, 3, 2);
    }
  }

  [Test]
  public async Task Order_WhenOneOriginsSequencesTieInAMixedStream_BreaksOnTheIdAsync() {
    var ordered = ReplayEventOrder.Order([
      _event(9, local: 1),
      _event(2, local: 2, origin: _originA, source: 3),
      _event(1, local: 3, origin: _originA, source: 3)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 9, 1, 2);
  }

  [Test]
  public async Task Order_WithOneEvent_ReturnsTheSameBatchAsync() {
    IReadOnlyList<MessageEnvelope<IEvent>> batch = [_event(1)];

    await Assert.That(ReplayEventOrder.Order(batch, StreamOrderRule.SequenceFirst)).IsSameReferenceAs(batch);
  }

  [Test]
  public async Task Order_WithNoBatch_ThrowsAsync() {
    await Assert.That(() => ReplayEventOrder.Order(null!, StreamOrderRule.SequenceFirst)).Throws<ArgumentNullException>();
  }
}
