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
/// #2994: the received-stream re-sequence stores a stream by the rule the replay folds it by. Under
/// <see cref="StreamOrderRule.VersionFirst"/> a stream whose creating event was stamped after its update is stored with
/// the creating event first, and over every stream the stored order after a re-sequence is the order a replay folds.
/// </summary>
/// <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
public class ReceivedStreamOrderVersionFirstTests {
  private sealed record ProbeEvent : IEvent;

  private static readonly Guid _originA = Guid.Parse("0199a000-0000-7000-8000-00000000000a");
  private static readonly Guid _originB = Guid.Parse("0199a000-0000-7000-8000-00000000000b");

  private static Guid _id(int n) => Guid.Parse($"0199b000-0000-7000-8000-{n:D12}");

  private static StoredStreamEvent _from(Guid origin, int id, long version, long sequence = 0, long? originVersion = null) =>
    new(_id(id), version, origin, sequence) { OriginStreamVersion = originVersion };

  private static Guid[] _storedOrderAfter(IReadOnlyList<StoredStreamEvent> stream, IReadOnlyList<ResequencedEvent> moves) {
    var to = moves.ToDictionary(m => m.EventId, m => m.ToVersion);
    return [.. stream.OrderBy(e => to.TryGetValue(e.EventId, out var v) ? v : e.Version).Select(e => e.EventId)];
  }

  private static MessageEnvelope<IEvent> _envelope(StoredStreamEvent e) =>
    new(MessageId.From(e.EventId), new ProbeEvent(), []) {
      LocalStreamVersion = e.Version,
      SourceServiceId = e.OriginServiceId,
      SourceCommitSequence = e.OriginCommitSequence,
      SourceStreamVersion = e.OriginStreamVersion,
    };

  [Test]
  public async Task Resequence_ACreatingEventStampedAfterItsUpdate_IsStoredFirst_ByItsOriginVersionAsync() {
    // The reported shape: the update stored at version 47, the creating event at 98.
    StoredStreamEvent[] stream = [
      _from(_originA, 2, version: 47, sequence: 298_355, originVersion: 49),
      _from(_originA, 1, version: 98, sequence: 306_060, originVersion: 1)];

    var moves = ReplayOrderMoves.Of(stream, StreamOrderRule.VersionFirst);

    await Assert.That(moves).IsEquivalentTo([
      new ResequencedEvent(_id(1), FromVersion: 98, ToVersion: 47),
      new ResequencedEvent(_id(2), FromVersion: 47, ToVersion: 98)]);
  }

  [Test]
  public async Task Resequence_ACreatingEventStampedAfterItsUpdate_UnderRuleOne_MovesNothingAsync() {
    // Rule 1 confirms the stored order, which is why the re-sequence could not repair it.
    StoredStreamEvent[] stream = [
      _from(_originA, 2, version: 47, sequence: 298_355, originVersion: 49),
      _from(_originA, 1, version: 98, sequence: 306_060, originVersion: 1)];

    await Assert.That(ReplayOrderMoves.Of(stream, StreamOrderRule.SequenceFirst)).IsEmpty();
  }

  [Test]
  public async Task Resequence_AStreamWithNoOriginVersions_MovesWhatRuleOneMovesAsync() {
    StoredStreamEvent[] stream = [
      _from(_originA, 3, version: 1, sequence: 30),
      _from(_originA, 1, version: 2, sequence: 10),
      _from(_originA, 2, version: 3, sequence: 20)];

    await Assert.That(ReplayOrderMoves.Of(stream, StreamOrderRule.VersionFirst))
      .IsEquivalentTo(ReplayOrderMoves.Of(stream, StreamOrderRule.SequenceFirst));
  }

  [Test]
  [Arguments(StreamOrderRule.SequenceFirst)]
  [Arguments(StreamOrderRule.VersionFirst)]
  public async Task OverManyRandomStreams_TheStoredOrderAfterAResequence_IsTheOrderAReplayFoldsAsync(StreamOrderRule rule) {
    var rng = new Random(29944);
    for (var round = 0; round < 400; round++) {
      var count = rng.Next(2, 12);
      var ids = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
      var versions = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
      var stream = Enumerable.Range(0, count).Select(i => {
        var origin = rng.Next(4) switch { 0 => Guid.Empty, 1 => _originB, _ => _originA };
        if (origin == Guid.Empty) {
          return new StoredStreamEvent(_id(ids[i]), i + 1, Guid.Empty, 0);
        }
        long sequence = rng.Next(4) > 0 ? rng.Next(1, 60) : 0;
        long? originVersion = rng.Next(3) > 0 ? versions[i] : null;
        return _from(origin, ids[i], version: i + 1, sequence, originVersion);
      }).ToArray();

      var stored = _storedOrderAfter(stream, ReplayOrderMoves.Of(stream, rule));
      var replayed = ReplayEventOrder.Order([.. stream.Select(_envelope)], rule).Select(e => e.MessageId.Value).ToArray();

      await Assert.That(stored).IsEquivalentTo(replayed, TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because($"round {round}: the re-sequence stores by the replay's own rule ({rule})");
    }
  }

  /// <summary>
  /// #3250: the shape of the streams a deployment held. One origin, every event positioned with no ties, some events
  /// versioned and some not, and the versioned events' commit sequences out of order when read by version. Planning the
  /// stream, storing the plan, and planning again moves nothing: the plan is a fixed point of itself.
  /// </summary>
  [Test]
  public async Task Resequence_AMixedStreamWhoseVersionedEventsAreOutOfCommitOrder_PlannedAgainAfterItsPlan_MovesNothingAsync() {
    // Versions 1 to 6 carry sequences 311845, 309043, 316944, 320496, 315933, 310039; the unversioned events fall
    // between, before and after them. Stored in commit order, as the deployment's held streams mostly were.
    (long Sequence, long? OriginVersion)[] shape = [
      (308_000, null), (309_043, 2), (309_500, null), (310_039, 6), (310_500, null), (311_845, 1), (312_000, null),
      (315_933, 5), (316_000, null), (316_944, 3), (318_000, null), (320_496, 4), (321_000, null), (330_000, null)];
    var stream = shape.Select((e, i) => _from(_originA, id: i + 1, version: i + 1, e.Sequence, e.OriginVersion)).ToArray();

    var first = ReplayOrderMoves.Of(stream, StreamOrderRule.VersionFirst);
    var again = ReplayOrderMoves.Of(_applied(stream, first), StreamOrderRule.VersionFirst);

    await Assert.That(first).IsNotEmpty().Because("precondition: the stream stored in commit order is out of rule 2's order");
    await Assert.That(again).IsEmpty().Because("a stream stored in the plan's order is in the plan's order");
  }

  /// <summary>
  /// #3250: the plan is a fixed point over generated streams that mix versioned and unversioned events of one or two
  /// origins and local events, with versions whose commit sequences run in any order: a second plan of the planned
  /// stream moves nothing, under either rule.
  /// </summary>
  [Test]
  [Arguments(StreamOrderRule.SequenceFirst)]
  [Arguments(StreamOrderRule.VersionFirst)]
  public async Task OverManyRandomStreams_PlanningThePlannedOrderAgain_MovesNothingAsync(StreamOrderRule rule) {
    var rng = new Random(3250);
    var moved = 0;
    for (var round = 0; round < 400; round++) {
      var count = rng.Next(2, 16);
      var ids = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
      var versions = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
      var sequences = Enumerable.Range(1, count).Select(n => (long)n * 10).OrderBy(_ => rng.Next()).ToArray();
      var stream = Enumerable.Range(0, count).Select(i => {
        var origin = rng.Next(6) switch { 0 => Guid.Empty, 1 => _originB, _ => _originA };
        if (origin == Guid.Empty) {
          return new StoredStreamEvent(_id(ids[i]), i + 1, Guid.Empty, 0);
        }
        var sequence = rng.Next(8) > 0 ? sequences[i] : 0;
        long? originVersion = rng.Next(2) > 0 ? versions[i] : null;
        return _from(origin, ids[i], version: i + 1, sequence, originVersion);
      }).ToArray();

      var first = ReplayOrderMoves.Of(stream, rule);
      moved += first.Count > 0 ? 1 : 0;
      var again = ReplayOrderMoves.Of(_applied(stream, first), rule);

      await Assert.That(again).IsEmpty().Because($"round {round}: the planned order is planned again as it is ({rule})");
    }
    await Assert.That(moved).IsGreaterThan(200).Because("a fixed-point check over streams already in order proves nothing");
  }

  // The stream as stored after its plan: each moved event at its new version.
  private static StoredStreamEvent[] _applied(IReadOnlyList<StoredStreamEvent> stream, IReadOnlyList<ResequencedEvent> moves) {
    var to = moves.ToDictionary(m => m.EventId, m => m.ToVersion);
    return [.. stream.Select(e => to.TryGetValue(e.EventId, out var v) ? e with { Version = v } : e)];
  }

  [Test]
  public async Task FirstSlotTheFillChanges_UnderVersionFirst_AFillThatLeavesTheVersionOrder_ChangesNothingAsync() {
    // Both events carry a version, so their order is the version order before and after the sequence is filled.
    StoredStreamEvent[] stream = [
      _from(_originA, 2, version: 1, sequence: 0, originVersion: 1),
      _from(_originA, 1, version: 2, sequence: 5, originVersion: 2)];
    var fills = new Dictionary<Guid, long> { [_id(2)] = 9 };

    await Assert.That(ReceivedStreamOrder.FirstSlotTheFillChanges(stream, fills, StreamOrderRule.VersionFirst)).IsNull();
    await Assert.That(ReceivedStreamOrder.FillChangesTheOrder(stream, fills, StreamOrderRule.VersionFirst)).IsFalse();
    await Assert.That(ReceivedStreamOrder.FillChangesTheOrder(stream, fills, StreamOrderRule.SequenceFirst)).IsTrue()
      .Because("precondition: under rule 1 the filled sequence 9 places the first event after the second (sequence 5)");
  }
}
