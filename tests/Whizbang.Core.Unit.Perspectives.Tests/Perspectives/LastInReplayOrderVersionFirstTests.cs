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
/// #2994: the last event of a read under <see cref="StreamOrderRule.VersionFirst"/>, found without keeping the read. It
/// is checked against <see cref="ReplayEventOrder.Order"/> itself: whenever it names an event, that event is the one a
/// full replay folds last, and it declines to name one only where the events kept cannot decide it.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#overwrite-only</docs>
public class LastInReplayOrderVersionFirstTests {
  private sealed record Probe : IEvent;

  private static readonly Guid _origin = Guid.Parse("0199a000-0000-7000-8000-00000000000a");

  private static Guid _id(int n) => Guid.Parse($"0199b000-0000-7000-8000-{n:D12}");

  private static MessageEnvelope<IEvent> _event(int id, long local, long sequence = 0, long? version = null) =>
    new(MessageId.From(_id(id)), new Probe(), []) {
      LocalStreamVersion = local,
      LocalCommitSequence = local,
      SourceServiceId = _origin,
      SourceCommitSequence = sequence,
      SourceStreamVersion = version,
    };

  private static LastInReplayOrder _read(IEnumerable<MessageEnvelope<IEvent>> events, Func<MessageEnvelope<IEvent>, bool>? alsoTrack = null) {
    var read = new LastInReplayOrder(StreamOrderRule.VersionFirst, alsoTrack);
    foreach (var e in events) {
      read.Offer(e);
    }
    return read;
  }

  [Test]
  public async Task Last_ACreatingEventStampedAfterItsUpdate_IsTheUpdate_TheHighestOriginVersionAsync() {
    var read = _read([
      _event(2, local: 47, sequence: 298_355, version: 49),
      _event(1, local: 98, sequence: 306_060, version: 1)]);

    await Assert.That(read.Last!.MessageId.Value).IsEqualTo(_id(2));
  }

  [Test]
  public async Task Last_AStreamWithNoOriginVersions_IsRuleOnesLastEventAsync() {
    MessageEnvelope<IEvent>[] stream = [_event(1, local: 1, sequence: 20), _event(2, local: 2, sequence: 30), _event(3, local: 3, sequence: 10)];

    await Assert.That(_read(stream).Last!.MessageId.Value).IsEqualTo(_id(2));
  }

  [Test]
  public async Task Last_EveryUnversionedEventPrecedesAVersionedOne_IsTheHighestVersionAsync() {
    // History without versions (sequences 5 and 7, and one with no sequence whose id sorts below a versioned id), then
    // versioned events with higher sequences.
    var read = _read([
      _event(3, local: 1, sequence: 5),
      _event(1, local: 2),
      _event(2, local: 3, sequence: 7),
      _event(5, local: 4, sequence: 40, version: 2),
      _event(4, local: 5, sequence: 50, version: 1)]);

    await Assert.That(read.Last!.MessageId.Value).IsEqualTo(_id(5));
  }

  [Test]
  public async Task Last_AnUnversionedEventThatMayFollowTheVersionedOnes_IsNotDecided_SoTheCallerFoldsInFullAsync() {
    // The event without a version carries a sequence above every versioned one: it follows them, and which event is
    // last then depends on the whole stream.
    var sequenced = _read([_event(1, local: 1, sequence: 10, version: 1), _event(2, local: 2, sequence: 90)]);
    // An unsequenced one whose id sorts above every versioned id follows them too.
    var unsequenced = _read([_event(1, local: 1, sequence: 10, version: 1), _event(2, local: 2)]);

    await Assert.That(sequenced.Last).IsNull();
    await Assert.That(sequenced.Count).IsEqualTo(2);
    await Assert.That(unsequenced.Last).IsNull();
  }

  [Test]
  public async Task LastMatching_IsTheLastMatchingEvent_InVersionOrderAsync() {
    var read = _read([
      _event(3, local: 1, sequence: 30, version: 1),
      _event(2, local: 2, sequence: 20, version: 2),
      _event(1, local: 3, sequence: 10, version: 3)],
      alsoTrack: e => e.MessageId.Value != _id(1));

    await Assert.That(read.Last!.MessageId.Value).IsEqualTo(_id(1));
    await Assert.That(read.LastMatching!.MessageId.Value).IsEqualTo(_id(2));
  }

  [Test]
  public async Task OverManyRandomStreams_WhenItNamesAnEvent_ItIsTheOneAFullReplayFoldsLastAsync() {
    var rng = new Random(29945);
    var (named, declined) = (0, 0);
    for (var round = 0; round < 600; round++) {
      var count = rng.Next(1, 10);
      var ids = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
      var versions = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
      var versionedShare = rng.Next(4);
      var stream = Enumerable.Range(0, count)
        .Select(i => _event(ids[i], local: i + 1,
          sequence: rng.Next(4) > 0 ? rng.Next(1, 60) : 0,
          version: rng.Next(3) < versionedShare ? versions[i] : null))
        .ToList();

      var last = _read(stream).Last;
      var replayed = ReplayEventOrder.Order(stream, StreamOrderRule.VersionFirst)[^1];

      if (last is null) {
        declined++;
        await Assert.That(stream.Any(e => e.SourceStreamVersion is null) && stream.Any(e => e.SourceStreamVersion is not null)).IsTrue()
          .Because($"round {round}: it declines only for a stream that mixes versioned and unversioned events");
      } else {
        named++;
        await Assert.That(last.MessageId.Value).IsEqualTo(replayed.MessageId.Value).Because($"round {round}");
      }
    }
    await Assert.That(named).IsGreaterThan(200).Because("a check that mostly declines proves nothing");
    await Assert.That(declined).IsGreaterThan(0).Because("the mixed streams it cannot decide are among the cases");
  }
}
