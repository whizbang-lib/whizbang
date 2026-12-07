// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2865: narrowing a window that did not match stops at the first unproven position, which is the seal. Until that
/// position is repaired every audit found the same window unmatched, and narrowed it again with about log2 of its width
/// in asks. The position is now pinned, with this service's fold of it: the origin's settled history below its head does
/// not change without a new generation (which lowers the seal), so while the seal and that fold are as they were, and the
/// pin is younger than the audit's maximum skip, the next audit asks nothing more. When the fold moved, or the pin aged
/// out, the pinned position is asked alone first.
/// </summary>
/// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
public partial class IntegrityManifestReceptorTests {
  private static readonly DateTimeOffset _pinNow = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task ManifestReceptor_NarrowingThatStopsAtTheSeal_PinsIt_WithThisServicesFoldOfThePositionAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_short4], clock: new FakeTimeProvider(_pinNow));
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_short4], ComputedThrough = 101 };

    await receptor.HandleAsync(_narrowedAnswer(coordinator, _origin5, since: 100, through: 101, narrowingUntil: 600));

    await Assert.That(coordinator.SealPinsRecorded).IsEquivalentTo([new IntegritySealPin(100, 99, 98, 4, 0, 0, 0, _pinNow)])
      .Because("the pin keeps the seal it stopped at and what this service holds at that one position");
    await Assert.That(coordinator.WindowedTypeUntilsSeen[^1]).IsEqualTo(101L).Because("the fold covers the one position");
    await Assert.That(_requests(transport)).IsEmpty();
  }

  [Test]
  public async Task ManifestReceptor_AWindowStoppedAtAPinThatStillHolds_IsNotNarrowedAgainAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_short4], clock: new FakeTimeProvider(_pinNow));
    coordinator.SealPin = new IntegritySealPin(100, 99, 98, 4, 0, 0, 0, _pinNow.AddMinutes(-59));

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_origin5], windowNumber: 1, since: 100, through: 1_100));

    await Assert.That(_narrowingAsks(transport)).IsEmpty()
      .Because("nothing this service holds at the pinned position changed, and the origin's settled history cannot");
    await Assert.That(_requests(transport).Any(r => r.Level == ManifestLevel.Streams)).IsTrue()
      .Because("the window still drills down and repairs as before; only the narrowing is spared");
  }

  [Test]
  [Arguments(1L, 2L, 3L, 59)]    // a repair landed, a position was filled or an event was excluded there
  [Arguments(99L, 98L, 4L, 60)]  // nothing moved, but the pin is as old as the maximum skip
  public async Task ManifestReceptor_APinWhosePositionMovedOrAgedOut_AsksThatPositionAloneAsync(long lo, long hi, long count, int ageMinutes) {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_short4], clock: new FakeTimeProvider(_pinNow));
    coordinator.SealPin = new IntegritySealPin(100, lo, hi, count, 0, 0, 0, _pinNow.AddMinutes(-ageMinutes));

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_origin5], windowNumber: 1, since: 100, through: 1_100));

    var ask = _narrowingAsks(transport).Single();
    await Assert.That((ask.SinceSequence, ask.UntilSequence, ask.NarrowingUntil)).IsEqualTo((100L, (long?)101L, (long?)1_100L))
      .Because("the pinned position is the likeliest to have changed: one ask, and a match narrows the rest from there");
  }

  [Test]
  public async Task ManifestReceptor_WithNoMaximumSkip_APinNeverHolds_AndThePositionIsAskedEveryAuditAsync() {
    var (coordinator, transport, receptor) = _consumer(
      seal: 100, local: [_short4], options: new StreamIntegrityOptions { MaxAskSkipMinutes = 0 }, clock: new FakeTimeProvider(_pinNow));
    coordinator.SealPin = new IntegritySealPin(100, 99, 98, 4, 0, 0, 0, _pinNow);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_origin5], windowNumber: 1, since: 100, through: 1_100));

    await Assert.That(_narrowingAsks(transport).Single().UntilSequence).IsEqualTo(101L);
  }

  [Test]
  public async Task ManifestReceptor_APinAtAnotherSeal_IsIgnored_AndTheWindowIsHalvedAsync() {
    // The seal moved since (an older instance advanced it, or a rewrite lowered it): the pin says nothing of this seal.
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_short4], clock: new FakeTimeProvider(_pinNow));
    coordinator.SealPin = new IntegritySealPin(50, 99, 98, 4, 0, 0, 0, _pinNow);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_origin5], windowNumber: 1, since: 100, through: 1_100));

    await Assert.That(_narrowingAsks(transport).Single().UntilSequence).IsEqualTo(600L);
  }

  [Test]
  public async Task ManifestReceptor_APinWhoseFoldCannotBeRead_IsAskedAgain_AndNoneIsKeptWithoutOneAsync() {
    // The engine folds the audit windows but not a single position (null): a pin is never trusted, and never written.
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_short4], clock: new FakeTimeProvider(_pinNow));
    coordinator.WindowedTypeFor = (since, until) => until - since == 1
      ? null
      : new WindowedDigestResult { Digests = [_short4], ComputedThrough = until!.Value };
    coordinator.SealPin = new IntegritySealPin(100, 99, 98, 4, 0, 0, 0, _pinNow);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_origin5], windowNumber: 1, since: 100, through: 1_100));

    await Assert.That(_narrowingAsks(transport).Single().UntilSequence).IsEqualTo(101L);

    // A narrowed part [100, 600) that matches seals through 600, where one position is left of the range: it would be
    // pinned, but its fold cannot be read, so nothing is kept.
    var (other, _, otherReceptor) = _consumer(seal: 100, local: [_origin5], clock: new FakeTimeProvider(_pinNow));
    other.WindowedTypeFor = (since, until) => until - since == 1
      ? null
      : new WindowedDigestResult { Digests = [_origin5], ComputedThrough = until!.Value };
    await otherReceptor.HandleAsync(_narrowedAnswer(other, _origin5, since: 100, through: 600, narrowingUntil: 601));

    await Assert.That(other.SealAdvancedTo).IsEqualTo(600L);
    await Assert.That(other.SealPinsRecorded).IsEmpty();
  }
}
