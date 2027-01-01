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
/// #2994: under <see cref="StreamOrderRule.VersionFirst"/>, within one origin's stream two events that both carry an
/// origin stream version are ordered by it, whatever their commit sequences say. Commit sequences stamped before the
/// stamper followed a stream's versions can be inverted within a stream (the creating event with a higher sequence than a
/// later update), and folding by them applied the update before the event that creates its row. The commit sequence
/// decides only when either event lacks a version, and the id stays the last tie-break.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order</docs>
public class ReplayEventOrderVersionFirstTests {
  private sealed record Created(string Value) : IEvent;

  private sealed record Updated(string Value) : IEvent;

  private static readonly Guid _origin = Guid.Parse("0199a000-0000-7000-8000-00000000000a");
  private static readonly Guid _otherOrigin = Guid.Parse("0199a000-0000-7000-8000-00000000000b");

  // Ascending ids: _id(1) < _id(2) < _id(3).
  private static Guid _id(int n) => Guid.Parse($"0199b000-0000-7000-8000-{n:D12}");

  private static MessageEnvelope<IEvent> _event(
      int id, long local, long sequence = 0, long? version = null, Guid? origin = null, IEvent? payload = null) =>
    new(MessageId.From(_id(id)), payload ?? new Updated($"u{id}"), []) {
      LocalStreamVersion = local,
      SourceServiceId = origin ?? _origin,
      SourceCommitSequence = sequence,
      SourceStreamVersion = version,
    };

  private static async Task _assertOrderAsync(IReadOnlyList<MessageEnvelope<IEvent>> ordered, params int[] ids) =>
    await Assert.That(ordered.Select(e => e.MessageId.Value).ToArray())
      .IsEquivalentTo(ids.Select(_id).ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);

  // The shape reported in #2994: the creating event at origin version 1 carries the higher commit sequence, the update at
  // version 49 the lower, and the receiver stored the update first.
  private static List<MessageEnvelope<IEvent>> _retroactivelyStampedStream() => [
    _event(2, local: 47, sequence: 298_355, version: 49, payload: new Updated("the update's value")),
    _event(1, local: 98, sequence: 306_060, version: 1, payload: new Created("the creating value")),
  ];

  // A read model that ignores an update for a stream with no row, as a perspective does.
  private static string? _fold(IEnumerable<MessageEnvelope<IEvent>> events) {
    string? row = null;
    foreach (var payload in events.Select(e => e.Payload)) {
      row = payload switch {
        Created created => created.Value,
        Updated updated when row is not null => updated.Value,
        _ => row,
      };
    }
    return row;
  }

  [Test]
  public async Task Order_ACreatingEventStampedAfterItsUpdate_ReplaysFirst_ByItsOriginVersionAsync() {
    var ordered = ReplayEventOrder.Order(_retroactivelyStampedStream(), StreamOrderRule.VersionFirst);

    await _assertOrderAsync(ordered, 1, 2);
  }

  [Test]
  public async Task Order_ACreatingEventStampedAfterItsUpdate_ARowThatDropsUpdatesWithoutARow_EndsWithTheUpdatesValueAsync() {
    var stream = _retroactivelyStampedStream();

    await Assert.That(_fold(ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst))).IsEqualTo("the update's value");
    await Assert.That(_fold(ReplayEventOrder.Order(stream, StreamOrderRule.SequenceFirst))).IsEqualTo("the creating value")
      .Because("precondition: rule 1 folds the update first and drops it, which is the defect");
  }

  [Test]
  public async Task Order_AStreamWhoseEventsCarryNoOriginVersions_StillOrdersByTheOriginsSequenceAsync() {
    // No version on any event: rule 1's order, unchanged, the unsequenced event placed by its id (#2379).
    List<MessageEnvelope<IEvent>> stream = [
      _event(1, local: 1, sequence: 30),
      _event(2, local: 2, sequence: 10),
      _event(4, local: 3, sequence: 20),
      _event(3, local: 4)];

    var ordered = ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst);

    await _assertOrderAsync(ordered, 2, 3, 4, 1);
    await Assert.That(ordered.Select(e => e.MessageId).ToArray())
      .IsEquivalentTo(ReplayEventOrder.Order(stream, StreamOrderRule.SequenceFirst).Select(e => e.MessageId).ToArray(),
        TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task Order_OverManyRandomStreamsWithNoVersions_BothRulesAgreeAsync() {
    var rng = new Random(2994);
    for (var round = 0; round < 300; round++) {
      var count = rng.Next(2, 12);
      var ids = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
      var stream = Enumerable.Range(0, count)
        .Select(i => _event(ids[i], local: i + 1, sequence: rng.Next(3) > 0 ? rng.Next(1, 40) : 0))
        .ToList();

      await Assert.That(ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst).Select(e => e.MessageId).ToArray())
        .IsEquivalentTo(ReplayEventOrder.Order(stream, StreamOrderRule.SequenceFirst).Select(e => e.MessageId).ToArray(),
          TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because($"round {round}");
    }
  }

  [Test]
  public async Task Order_AMixedStream_VersionedEventsInVersionOrder_TheOthersPlacedAmongThemByTheirSequenceAsync() {
    // The versioned events are the backbone, in version order: 5 (v1), 2 (v2), 6 (v3), whatever their sequences.
    // 3 (sequence 15, no version) goes before the first backbone event with a higher sequence: 5 (sequence 40).
    // 4 (sequence 45, no version) precedes none of them and goes last.
    // 1 (no sequence, no version) is placed among the events without a version by its id (before 3), and against the
    // backbone by its id: before 5, the first backbone event whose id sorts above its own.
    List<MessageEnvelope<IEvent>> stream = [
      _event(6, local: 1, sequence: 30, version: 3),
      _event(4, local: 2, sequence: 45),
      _event(3, local: 3, sequence: 15),
      _event(2, local: 4, sequence: 10, version: 2),
      _event(1, local: 5),
      _event(5, local: 6, sequence: 40, version: 1)];

    var ordered = ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst);

    await _assertOrderAsync(ordered, 1, 3, 5, 2, 6, 4);
  }

  [Test]
  public async Task Order_AMixedStream_IsOneTotalOrder_WhateverOrderItIsReadInAsync() {
    var rng = new Random(29940);
    for (var round = 0; round < 200; round++) {
      var stream = _randomStream(rng, origins: 1);
      var expected = ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst).Select(e => e.MessageId).ToArray();

      var readInAnotherOrder = stream.OrderBy(_ => rng.Next()).ToList();

      await Assert.That(ReplayEventOrder.Order(readInAnotherOrder, StreamOrderRule.VersionFirst).Select(e => e.MessageId).ToArray())
        .IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because($"round {round}");
    }
  }

  [Test]
  public async Task Order_TwoOriginsOnOneStream_KeepTheirInterleaving_EachInItsOwnVersionOrderAsync() {
    // Slots, in local order: A, B, A, B. Each origin's events are dealt into its own slots in its own version order; no
    // version of one origin places an event of the other.
    List<MessageEnvelope<IEvent>> stream = [
      _event(1, local: 1, sequence: 50, version: 2),
      _event(2, local: 2, sequence: 5, version: 9, origin: _otherOrigin),
      _event(3, local: 3, sequence: 20, version: 1),
      _event(4, local: 4, sequence: 7, version: 3, origin: _otherOrigin)];

    var ordered = ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst);

    await _assertOrderAsync(ordered, 3, 4, 1, 2);
    await Assert.That(ordered.Select(e => e.SourceServiceId).ToArray())
      .IsEquivalentTo([_origin, _otherOrigin, _origin, _otherOrigin], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the interleaving between origins is the arrival order, unchanged");
  }

  [Test]
  public async Task Order_OverManyRandomStreams_TwoOriginsKeepTheSlotsRuleOneGivesThemAsync() {
    var rng = new Random(29941);
    for (var round = 0; round < 200; round++) {
      var stream = _randomStream(rng, origins: 2);

      var byVersion = ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst).Select(e => e.SourceServiceId).ToArray();
      var bySequence = ReplayEventOrder.Order(stream, StreamOrderRule.SequenceFirst).Select(e => e.SourceServiceId).ToArray();

      await Assert.That(byVersion).IsEquivalentTo(bySequence, TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because($"round {round}: which origin holds each place does not depend on the rule");
    }
  }

  [Test]
  public async Task Order_AVersionOfZeroOrLess_IsNoVersion_SoTheSequenceDecidesAsync() {
    List<MessageEnvelope<IEvent>> stream = [
      _event(1, local: 1, sequence: 20, version: 0),
      _event(2, local: 2, sequence: 10, version: -3)];

    await _assertOrderAsync(ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst), 2, 1);
  }

  [Test]
  public async Task Order_TwoEventsOfOneVersion_BreakTheTieOnTheIdAsync() {
    List<MessageEnvelope<IEvent>> stream = [
      _event(2, local: 1, sequence: 10, version: 4),
      _event(1, local: 2, sequence: 20, version: 4)];

    await _assertOrderAsync(ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst), 1, 2);
  }

  [Test]
  public async Task Order_AVersionedEventWithNoSequence_PlacesAnUnversionedOneByItsIdAsync() {
    // The backbone event carries no commit sequence, so nothing positional compares it with the event without a
    // version: the id decides, as it does under rule 1.
    List<MessageEnvelope<IEvent>> stream = [
      _event(2, local: 1, version: 1),
      _event(1, local: 2, sequence: 90),
      _event(3, local: 3, sequence: 5)];

    await _assertOrderAsync(ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst), 1, 2, 3);
  }

  /// <summary>
  /// The rule, stated once as it reads and checked against the replay over many random streams, with nothing shared with
  /// the replay: the versioned events in (version, id) order; an event without a version before the first of them it
  /// precedes (by sequence when both carry one, by id otherwise), after them all when it precedes none; events without a
  /// version keep rule 1's order among themselves.
  /// </summary>
  [Test]
  public async Task Order_OverManyRandomStreams_EqualsTheRuleAsWrittenAsync() {
    var rng = new Random(29942);
    for (var round = 0; round < 500; round++) {
      var stream = _randomStream(rng, origins: 1);

      var ordered = ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst);

      await Assert.That(ordered.Select(e => e.MessageId.Value).ToArray())
        .IsEquivalentTo(_ruleAsWritten(stream).Select(e => e.MessageId.Value).ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because($"round {round}");
    }
  }

  [Test]
  public async Task Order_OverManyRandomStreams_TwoVersionedEventsOfAnOriginAreAlwaysInVersionOrderAsync() {
    var rng = new Random(29943);
    for (var round = 0; round < 300; round++) {
      var stream = _randomStream(rng, origins: 2);

      var ordered = ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst);

      foreach (var origin in new[] { _origin, _otherOrigin }) {
        var versions = ordered.Where(e => e.SourceServiceId == origin && e.SourceStreamVersion is > 0)
          .Select(e => e.SourceStreamVersion!.Value).ToList();
        await Assert.That(versions).IsEquivalentTo(versions.Order().ToList(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
          .Because($"round {round}");
      }
    }
  }

  // Random streams whose sequences are unrelated to their versions (retroactive stamps), some events versioned and some
  // not, some unsequenced, ids in an order of their own.
  private static List<MessageEnvelope<IEvent>> _randomStream(Random rng, int origins) {
    var count = rng.Next(2, 12);
    var ids = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
    var versions = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
    var stream = new List<MessageEnvelope<IEvent>>();
    for (var i = 0; i < count; i++) {
      stream.Add(_event(ids[i], local: i + 1,
        sequence: rng.Next(4) > 0 ? rng.Next(1, 60) : 0,
        version: rng.Next(3) > 0 ? versions[i] : null,
        origin: origins > 1 && rng.Next(2) == 0 ? _otherOrigin : _origin));
    }
    return stream;
  }

  private static List<MessageEnvelope<IEvent>> _ruleAsWritten(List<MessageEnvelope<IEvent>> events) {
    static string text(MessageEnvelope<IEvent> e) => e.MessageId.Value.ToString("D");
    var backbone = events.Where(e => e.SourceStreamVersion is > 0)
      .OrderBy(e => e.SourceStreamVersion!.Value).ThenBy(text, StringComparer.Ordinal).ToList();
    if (backbone.Count == 0) {
      return [.. ReplayEventOrder.Order(events, StreamOrderRule.SequenceFirst)];
    }
    // Rule 1's order of the events without a version, read from rule 1 itself over them alone.
    var others = ReplayEventOrder.Order(
      [.. events.Where(e => e.SourceStreamVersion is not > 0)], StreamOrderRule.SequenceFirst).ToList();
    bool precedes(MessageEnvelope<IEvent> other, MessageEnvelope<IEvent> versioned) =>
      other.SourceCommitSequence > 0 && versioned.SourceCommitSequence > 0
        ? other.SourceCommitSequence < versioned.SourceCommitSequence
        : string.CompareOrdinal(text(other), text(versioned)) < 0;
    var result = new List<MessageEnvelope<IEvent>>();
    for (var place = 0; place <= backbone.Count; place++) {
      result.AddRange(others.Where(o => {
        var first = backbone.FindIndex(b => precedes(o, b));
        return (first < 0 ? backbone.Count : first) == place;
      }));
      if (place < backbone.Count) {
        result.Add(backbone[place]);
      }
    }
    return result;
  }
}
