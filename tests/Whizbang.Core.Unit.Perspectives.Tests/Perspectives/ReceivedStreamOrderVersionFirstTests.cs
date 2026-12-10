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

    var moves = ReceivedStreamOrder.Resequence(stream, StreamOrderRule.VersionFirst);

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

    await Assert.That(ReceivedStreamOrder.Resequence(stream, StreamOrderRule.SequenceFirst)).IsEmpty();
  }

  [Test]
  public async Task Resequence_AStreamWithNoOriginVersions_MovesWhatRuleOneMovesAsync() {
    StoredStreamEvent[] stream = [
      _from(_originA, 3, version: 1, sequence: 30),
      _from(_originA, 1, version: 2, sequence: 10),
      _from(_originA, 2, version: 3, sequence: 20)];

    await Assert.That(ReceivedStreamOrder.Resequence(stream, StreamOrderRule.VersionFirst))
      .IsEquivalentTo(ReceivedStreamOrder.Resequence(stream, StreamOrderRule.SequenceFirst));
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

      var stored = _storedOrderAfter(stream, ReceivedStreamOrder.Resequence(stream, rule));
      var replayed = ReplayEventOrder.Order([.. stream.Select(_envelope)], rule).Select(e => e.MessageId.Value).ToArray();

      await Assert.That(stored).IsEquivalentTo(replayed, TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because($"round {round}: the re-sequence stores by the replay's own rule ({rule})");
    }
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
