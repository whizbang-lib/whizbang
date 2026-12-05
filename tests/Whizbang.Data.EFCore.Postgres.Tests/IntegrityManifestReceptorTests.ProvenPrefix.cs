// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2865: a seal advances through the longest fully proven prefix of a window, not only when the whole window matches.
/// A position is proven when a type-level compare of a window that holds it, starting at or below the seal and answered
/// in one chunk, found every roll-up equal on both sides. A window that does not match holds its first unproven position
/// somewhere in it; the consumer asks the origin for the first half of the window from the seal (or, when a discrepancy
/// repair gave up on lies inside it, for the part below that), and keeps halving: a match seals that part and narrows the
/// rest, a mismatch narrows the part it asked for. Each answer is one compare like any other, so nothing is sealed that a
/// compare did not prove, and the seal ends exactly at the first unproven position.
/// </summary>
/// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
public partial class IntegrityManifestReceptorTests {
  private static readonly StreamDigest _origin5 = _typeDigest("Contracts.TypeX", 41, 42, 5);
  private static readonly StreamDigest _short4 = _typeDigest("Contracts.TypeX", 99, 98, 4);

  private static List<RequestIntegrityManifest> _narrowingAsks(CaptureTransport transport) =>
    [.. _requests(transport).Where(r => r.Level == ManifestLevel.Types && r.NarrowingUntil is not null)];

  private static IntegrityManifest _narrowedAnswer(
      AuditCoordinator coordinator, StreamDigest origin, long since, long through, long narrowingUntil, bool shortened = false) =>
    _cappedAnswer(coordinator, [origin], capped: shortened, windowNumber: new StreamIntegrityOptions().MaxAuditWindowsPerAudit,
      since: since, through: through) with { NarrowingUntil = narrowingUntil, Shortened = shortened };

  [Test]
  public async Task ManifestReceptor_AWindowThatDoesNotMatch_AsksForItsFirstHalfFromTheSealAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_short4]);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_origin5], windowNumber: 1, since: 100, through: 1_100));

    await Assert.That(coordinator.SealAdvancedTo).IsNull().Because("the window as a whole did not match");
    var ask = _narrowingAsks(transport).Single();
    await Assert.That((ask.SinceSequence, ask.UntilSequence, ask.NarrowingUntil)).IsEqualTo((100L, (long?)600L, (long?)1_100L))
      .Because("the first unproven position lies in [100, 1100); its first half is asked for on its own");
    await Assert.That(ask.Windowed).IsTrue();
    await Assert.That(ask.ConsumerSealedThrough).IsEqualTo(100L).Because("#2816: the ask carries the seal the consumer holds");
    await Assert.That(ask.WindowNumber).IsEqualTo(new StreamIntegrityOptions().MaxAuditWindowsPerAudit)
      .Because("the walk already goes on from the window that did not match; an older origin's answer never starts another");
    await Assert.That(ask.EventTypes).Contains("Contracts.TypeX").Because("the whole consumed surface, as the audit asks");
  }

  [Test]
  public async Task ManifestReceptor_ANarrowedWindowThatMatches_SealsIt_AndNarrowsTheRestAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_origin5]);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_origin5], ComputedThrough = 600 };

    await receptor.HandleAsync(_narrowedAnswer(coordinator, _origin5, since: 100, through: 600, narrowingUntil: 1_100));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(600L).Because("every position below 600 is proven");
    var ask = _narrowingAsks(transport).Single();
    await Assert.That((ask.SinceSequence, ask.UntilSequence, ask.NarrowingUntil)).IsEqualTo((600L, (long?)850L, (long?)1_100L))
      .Because("the first unproven position now lies in [600, 1100); its first half is asked for next");
    await Assert.That(_requests(transport).Count).IsEqualTo(1).Because("a narrowed window never walks on");
    await Assert.That(coordinator.CompareOutcomes.Any(o => o.FullMatch)).IsFalse()
      .Because("the window above the seal did not match in full, so the next audit must still ask");
    await Assert.That(coordinator.TypeLaneHeals).IsEmpty()
      .Because("only the prefix matched: a gap recorded above it is not proven closed");
  }

  [Test]
  public async Task ManifestReceptor_ANarrowedWindowThatDoesNotMatch_HalvesItAgain_AndAsksForNoRepairAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_short4]);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_short4], ComputedThrough = 600 };

    await receptor.HandleAsync(_narrowedAnswer(coordinator, _origin5, since: 100, through: 600, narrowingUntil: 1_100));

    await Assert.That(coordinator.SealAdvancedTo).IsNull();
    var ask = _narrowingAsks(transport).Single();
    await Assert.That((ask.SinceSequence, ask.UntilSequence, ask.NarrowingUntil)).IsEqualTo((100L, (long?)350L, (long?)600L))
      .Because("the first unproven position lies below 600 now");
    await Assert.That(_requests(transport).Count).IsEqualTo(1)
      .Because("the window that did not match already drills down and repairs; a part of it asks for nothing again");
  }

  [Test]
  [Arguments(0L)]
  [Arguments(1L)]
  [Arguments(7L)]
  [Arguments(8L)]
  [Arguments(13L)]
  [Arguments(15L)]
  public async Task ManifestReceptor_NarrowingAWindow_SealsExactlyThroughTheLastPositionBeforeTheFirstUnprovenOneAsync(long firstUnproven) {
    // The origin's history [0, 16) differs from this service's first at firstUnproven: a window [0, m) matches exactly
    // when m <= firstUnproven. Each ask is answered as the origin would, and the seal moves only as the answers prove.
    var (coordinator, transport, receptor) = _consumer(seal: 0, local: [_short4]);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_short4], ComputedThrough = 16 };

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_origin5], capped: false, windowNumber: 1, since: 0, through: 16));
    var answered = 0;
    while (_narrowingAsks(transport).Count > answered) {
      var ask = _narrowingAsks(transport)[answered++];
      var end = ask.UntilSequence!.Value;
      var local = end <= firstUnproven ? _origin5 : _short4;
      coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [local], ComputedThrough = end };
      await receptor.HandleAsync(_narrowedAnswer(coordinator, _origin5, ask.SinceSequence, end, ask.NarrowingUntil!.Value));
      if (coordinator.SealAdvancedTo is long advanced) {
        coordinator.Seal = advanced;
      }
    }

    await Assert.That(coordinator.Seal).IsEqualTo(firstUnproven)
      .Because("sealed through N means every position below N is proven, and the first unproven position is not");
    await Assert.That(answered).IsLessThanOrEqualTo(4).Because("halving a window of 16 positions takes at most four asks");
  }

  [Test]
  public async Task ManifestReceptor_ANarrowedWindowThatReachesAGapRepairGaveUpOn_StopsThereAsync() {
    // The narrowed window [0, 300) ends at the floor of a discrepancy repair gave up on, and matches: the first unproven
    // position is the gap's, so nothing more is asked; the operator repairs or excludes it.
    var (coordinator, transport, receptor) = _consumer(seal: 0, local: [_origin5]);
    coordinator.UnresolvedFloor = 300;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_origin5], ComputedThrough = 300 };

    await receptor.HandleAsync(_narrowedAnswer(coordinator, _origin5, since: 0, through: 300, narrowingUntil: 1_100));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(300L);
    await Assert.That(_narrowingAsks(transport)).IsEmpty();
  }

  [Test]
  public async Task ManifestReceptor_AGapRepairGaveUpOnInsideTheRestOfTheRange_IsWhereTheNextNarrowedWindowEndsAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_origin5]);
    coordinator.UnresolvedFloor = 700;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_origin5], ComputedThrough = 600 };

    await receptor.HandleAsync(_narrowedAnswer(coordinator, _origin5, since: 100, through: 600, narrowingUntil: 1_100));

    var ask = _narrowingAsks(transport).Single();
    await Assert.That((ask.SinceSequence, ask.UntilSequence)).IsEqualTo((600L, (long?)700L))
      .Because("the history below the gap is the likeliest to match, so it is asked for whole");
  }

  [Test]
  public async Task ManifestReceptor_AShortenedNarrowedAnswerThatMatches_SealsWhatItCovered_AndNeverWalksOnAsync() {
    // The origin shortened [100, 600) to fit one chunk and answered [100, 400): a capped answer, which would walk on.
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_origin5]);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_origin5], ComputedThrough = 400 };

    await receptor.HandleAsync(_narrowedAnswer(coordinator, _origin5, since: 100, through: 400, narrowingUntil: 1_100, shortened: true));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(400L);
    var ask = _requests(transport).Single();
    await Assert.That((ask.SinceSequence, ask.UntilSequence, ask.NarrowingUntil)).IsEqualTo((400L, (long?)750L, (long?)1_100L));
  }

  [Test]
  public async Task ManifestReceptor_AQuietAnswerOverWhatThisServiceHolds_IsNotProven_AndIsNarrowedAsync() {
    // The origin holds nothing of the consumed surface in [100, 1100); this service holds a type there that it reports.
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_short4]);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [], capped: false, windowNumber: 1, since: 100, through: 1_100));

    await Assert.That(coordinator.SealAdvancedTo).IsNull();
    var ask = _narrowingAsks(transport).Single();
    await Assert.That((ask.SinceSequence, ask.UntilSequence)).IsEqualTo((100L, (long?)600L));
  }

  [Test]
  public async Task ManifestReceptor_AnUnmatchedWindowOfOnePosition_AsksNothingMoreAsync() {
    // [100, 101) does not match: position 100 is the first unproven one, and the seal stays there.
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_short4]);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_short4], ComputedThrough = 101 };

    await receptor.HandleAsync(_narrowedAnswer(coordinator, _origin5, since: 100, through: 101, narrowingUntil: 600));

    await Assert.That(coordinator.SealAdvancedTo).IsNull();
    await Assert.That(_requests(transport)).IsEmpty();
    await Assert.That(coordinator.UnresolvedFloorBudgets).IsEmpty().Because("there is nothing left to narrow, so nothing is read");
  }

  [Test]
  public async Task ManifestReceptor_AnUnmatchedWindowThatEndsAtOrBelowTheSeal_AsksNothingAsync() {
    // A sweep re-checked [0, 1100), all of it already sealed: there is nothing above the seal in it to narrow.
    var (coordinator, transport, receptor) = _consumer(seal: 1_100, local: [_short4]);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_origin5], capped: false, windowNumber: 1, since: 0, through: 1_100));

    await Assert.That(_narrowingAsks(transport)).IsEmpty();
    await Assert.That(coordinator.UnresolvedFloorBudgets).IsEmpty();
  }

  [Test]
  public async Task ManifestReceptor_ANarrowedAnswerBelowWhichTheSealFell_SealsNothing_AndAsksNothingAsync() {
    // The origin's history was rewritten meanwhile and the seal fell to 50: the answer for [100, 600) proves nothing of
    // [50, 100), so it neither seals nor narrows.
    var (coordinator, transport, receptor) = _consumer(seal: 50, local: [_origin5]);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_origin5], ComputedThrough = 600 };

    await receptor.HandleAsync(_narrowedAnswer(coordinator, _origin5, since: 100, through: 600, narrowingUntil: 1_100));

    await Assert.That(coordinator.SealAdvancedTo).IsNull();
    await Assert.That(_requests(transport)).IsEmpty();
  }

  [Test]
  public async Task ManifestReceptor_ANarrowedWindowThatMatchesWithoutTheOriginsAddress_SealsIt_AndAsksNothingAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_origin5], originTopicKnown: false);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_origin5], ComputedThrough = 600 };

    await receptor.HandleAsync(_narrowedAnswer(coordinator, _origin5, since: 100, through: 600, narrowingUntil: 1_100));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(600L);
    await Assert.That(_requests(transport)).IsEmpty()
      .Because("directed or not at all: the next audit narrows again once a checkpoint teaches the address");
  }

  [Test]
  public async Task RequestReceptor_ANarrowedAsk_IsEchoed_AndRecordsTheSealItCarriesAsync() {
    var (coordinator, transport) = await _answerAsync(
      _windowedAsk(since: 100, until: 600) with {
        NarrowingUntil = 1_100,
        ConsumerSealedThrough = 100,
        WindowNumber = new StreamIntegrityOptions().MaxAuditWindowsPerAudit,
      },
      computedThrough: 600);

    var answer = _deserializeManifest(transport.Published.Single().Envelope);
    await Assert.That(answer.NarrowingUntil).IsEqualTo(1_100L);
    await Assert.That(coordinator.ConsumerSealsRecorded).IsEquivalentTo([("auditor-svc", 100L)])
      .Because("#2816: a narrowed ask starts at the seal and carries it, so the recorded seal is the proven prefix");
  }

  [Test]
  public async Task RequestReceptor_AnAskThatNarrowsNothing_EchoesNothingAsync() {
    var (_, transport) = await _answerAsync(_windowedAsk(since: 100), computedThrough: 1_100);

    await Assert.That(_deserializeManifest(transport.Published.Single().Envelope).NarrowingUntil).IsNull();
  }
}
