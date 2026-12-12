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
/// #2800: an origin's events are placed by positions the origin assigned, never by their ids while a position exists.
/// The precedence within one origin is its commit sequence, then its stream version (an event published before its
/// stamp carries the version and no sequence), then the id, the last resort for history from before positions and for
/// an older producer that sends no version. Each case is arranged so the ids sort against the expected order.
/// </summary>
/// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
public class ReplayEventOrderOriginVersionTests {
  private sealed record ProbeEvent : IEvent;

  private static readonly Guid _origin = Guid.Parse("0199a000-0000-7000-8000-00000000000a");
  private static readonly Guid _otherOrigin = Guid.Parse("0199a000-0000-7000-8000-00000000000b");

  // Ascending ids: _id(1) < _id(2) < _id(3).
  private static Guid _id(int n) => Guid.Parse($"0199b000-0000-7000-8000-{n:D12}");

  private static MessageEnvelope<IEvent> _event(int id, long local, long sequence = 0, long? version = null, Guid? origin = null) =>
    new(MessageId.From(_id(id)), new ProbeEvent(), []) {
      LocalStreamVersion = local,
      SourceServiceId = origin ?? _origin,
      SourceCommitSequence = sequence,
      SourceStreamVersion = version,
    };

  private static async Task _assertOrderAsync(IReadOnlyList<MessageEnvelope<IEvent>> ordered, params int[] ids) =>
    await Assert.That(ordered.Select(e => e.MessageId.Value).ToArray())
      .IsEquivalentTo(ids.Select(_id).ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);

  [Test]
  public async Task Order_EventsPublishedBeforeTheirStamp_ArePlacedByTheirOriginVersion_NoIdInvolvedAsync() {
    // A cascade's events published at once (SequenceIntegrity.None): no commit sequence, ids in hash order, received in
    // an order of their own. The origin version is the order the origin wrote them in.
    var ordered = ReplayEventOrder.Order([
      _event(1, local: 1, version: 3),
      _event(3, local: 2, version: 1),
      _event(2, local: 3, version: 2)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 3, 2, 1);
  }

  [Test]
  public async Task Order_AnEventPublishedAheadOfItsStreamsEarlierEvents_TakesItsPlaceAmongThemByVersionAsync() {
    // The origin wrote v1 (stamped 10), v2 (published before its stamp), v3 (stamped 12). The unpositioned one's id
    // sorts after both of the others, so by id it would be placed last.
    var ordered = ReplayEventOrder.Order([
      _event(9, local: 1, version: 2),
      _event(2, local: 2, sequence: 12, version: 3),
      _event(1, local: 3, sequence: 10, version: 1)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 9, 2);
  }

  [Test]
  public async Task Order_WhenPositionsDisagreeWithIds_PositionsWinAsync() {
    // Sequences first, versions for the unstamped, and every id sorting the opposite way.
    var ordered = ReplayEventOrder.Order([
      _event(1, local: 1, sequence: 40, version: 4),
      _event(2, local: 2, version: 3),
      _event(3, local: 3, sequence: 20, version: 2),
      _event(4, local: 4, version: 1)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 4, 3, 2, 1);
  }

  [Test]
  public async Task Order_AnOlderProducersEventWithoutAVersion_StillOrdersByIdAsync() {
    // No version on any event: the replay of #2379, unchanged. The unpositioned event goes before the first positioned
    // event whose id sorts after its own.
    var ordered = ReplayEventOrder.Order([
      _event(5, local: 1),
      _event(2, local: 2, sequence: 9),
      _event(4, local: 3, sequence: 3),
      _event(1, local: 4)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 4, 2, 5);
  }

  [Test]
  public async Task Order_AVersionedEventAmongHistoryWithoutVersions_IsPlacedByIdAgainstThatHistoryAsync() {
    // History from before versions: positioned, no version. A versioned unstamped event is compared with it by id, the
    // only order the two share, and with the versioned positioned event by version.
    var ordered = ReplayEventOrder.Order([
      _event(7, local: 1, version: 5),
      _event(3, local: 2, sequence: 1),
      _event(8, local: 3, sequence: 2),
      _event(6, local: 4, sequence: 3, version: 6)], StreamOrderRule.SequenceFirst);

    // 7 against 3: id 7 > 3, not before it; against 8: 7 < 8, before it.
    await _assertOrderAsync(ordered, 3, 7, 8, 6);
  }

  [Test]
  public async Task Order_UnpositionedEventsBeforeTheSamePositionedEvent_PutThoseWithoutAVersionFirst_ThenByVersionAsync() {
    // After every positioned event: an older producer's event (no version) and two versioned ones. History without a
    // version goes first; the versioned events follow in version order, whatever their ids.
    var ordered = ReplayEventOrder.Order([
      _event(9, local: 1, version: 7),
      _event(8, local: 2, version: 8),
      _event(2, local: 3),
      _event(1, local: 4, sequence: 1, version: 6)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 2, 9, 8);
  }

  [Test]
  public async Task Order_AnotherOriginsVersions_NeverPlaceThisOriginsEventsAsync() {
    // Versions number one origin's stream; two origins keep their arrival slots, each dealt in its own version order.
    var ordered = ReplayEventOrder.Order([
      _event(1, local: 1, version: 2),
      _event(2, local: 2, version: 9, origin: _otherOrigin),
      _event(3, local: 3, version: 1),
      _event(4, local: 4, version: 8, origin: _otherOrigin)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 3, 4, 1, 2);
  }

  [Test]
  public async Task Order_AVersionOfZeroOrLess_IsNoVersion_SoTheIdPlacesTheEventAsync() {
    // A version is positive; zero is what a wire without one reads as in a non-nullable field, so it places nothing.
    // With version 0 read as a version, 2 would precede 1 (0 < 5); read as none, the ids place it after 1.
    var ordered = ReplayEventOrder.Order([
      _event(2, local: 1, version: 0),
      _event(1, local: 2, sequence: 4, version: 5)], StreamOrderRule.SequenceFirst);

    await _assertOrderAsync(ordered, 1, 2);
  }

  /// <summary>
  /// The rule, stated once as it reads and checked against the replay over many random batches: within one origin an
  /// unpositioned event goes before the first positioned event (by sequence, then id) it precedes, where it precedes a
  /// positioned event by version when both carry one and by id otherwise; events before the same positioned event go
  /// unpositioned first, those without a version first, then by version, then by id.
  /// </summary>
  [Test]
  public async Task Order_OverManyRandomBatches_EqualsTheRuleAsWrittenAsync() {
    var rng = new Random(2800);
    for (var round = 0; round < 500; round++) {
      var count = rng.Next(2, 12);
      var ids = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
      var versions = Enumerable.Range(1, count).ToArray();
      var batch = new List<MessageEnvelope<IEvent>>();
      for (var i = 0; i < count; i++) {
        // The origin wrote version i + 1; its stamp runs with its versions (one origin's stream, stamped in version order).
        var stamped = rng.Next(3) > 0;
        var versioned = rng.Next(4) > 0;
        batch.Add(_event(ids[i], local: i + 1, sequence: stamped ? 100 + (versions[i] * 3) : 0,
          version: versioned ? versions[i] : null));
      }
      var arrival = batch.OrderBy(_ => rng.Next()).Select((e, slot) => _withLocal(e, slot + 1)).ToList();

      var expected = _ruleAsWritten(arrival);
      var ordered = ReplayEventOrder.Order(arrival, StreamOrderRule.SequenceFirst);

      await Assert.That(ordered.Select(e => e.MessageId.Value).ToArray())
        .IsEquivalentTo(expected.Select(e => e.MessageId.Value).ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because($"round {round}");
    }
  }

  private static MessageEnvelope<IEvent> _withLocal(MessageEnvelope<IEvent> e, long local) =>
    new(e.MessageId, e.Payload, []) {
      LocalStreamVersion = local,
      SourceServiceId = e.SourceServiceId,
      SourceCommitSequence = e.SourceCommitSequence,
      SourceStreamVersion = e.SourceStreamVersion,
    };

  // One origin: the rule as the docs state it, by a pairwise search and a sort, with nothing shared with the replay.
  private static List<MessageEnvelope<IEvent>> _ruleAsWritten(List<MessageEnvelope<IEvent>> events) {
    static string text(MessageEnvelope<IEvent> e) => e.MessageId.Value.ToString("D");
    var positioned = events.Where(e => e.SourceCommitSequence > 0)
      .OrderBy(e => e.SourceCommitSequence).ThenBy(text, StringComparer.Ordinal).ToList();
    bool precedes(MessageEnvelope<IEvent> u, MessageEnvelope<IEvent> p) =>
      u.SourceStreamVersion is { } uv && p.SourceStreamVersion is { } pv
        ? uv < pv
        : string.CompareOrdinal(text(u), text(p)) < 0;
    int key(MessageEnvelope<IEvent> e) {
      if (e.SourceCommitSequence > 0) {
        return positioned.IndexOf(e);
      }
      var first = positioned.FindIndex(p => precedes(e, p));
      return first < 0 ? positioned.Count : first;
    }
    return [.. events
      .OrderBy(key)
      .ThenBy(e => e.SourceCommitSequence > 0)
      .ThenBy(e => e.SourceStreamVersion.HasValue)
      .ThenBy(e => e.SourceStreamVersion ?? 0)
      .ThenBy(text, StringComparer.Ordinal)];
  }
}
