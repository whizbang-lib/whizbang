// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2668: an origin's seal advances through matched history up to, but never past, the lowest discrepancy repair gave up
/// on (exhausted or unhealable). A window that starts at the seal and holds such a gap does not match, so before this the
/// seal stayed at the window's start however much of it matched. Now, when the gap's floor lies above the seal and inside
/// that window, the consumer asks the origin for the window from the seal to the floor; that window is compared like any
/// other, and a match advances the seal to the floor. Nothing is sealed that a compare did not prove.
/// </summary>
/// <docs>resilience/stream-integrity#a-seal-advances-below-a-gap</docs>
public partial class IntegrityManifestReceptorTests {
  private static RequestIntegrityManifest? _askBelowGap(CaptureTransport transport) =>
    _requests(transport).SingleOrDefault(r => r.Level == ManifestLevel.Types && r.UntilSequence is not null);

  /// <summary>#2865: with no gap to aim at, a window that did not match is halved from the seal.</summary>
  private static (long?, long?) _firstHalf(CaptureTransport transport) =>
    _askBelowGap(transport) is { } ask ? (ask.SinceSequence, ask.UntilSequence) : (null, null);

  [Test]
  public async Task ManifestReceptor_AWindowHoldingAGapRepairGaveUpOn_AsksForTheHistoryBelowIt_AndSealsOnlyThatFarAsync() {
    // The seal is at 0. The window [0, 1100) holds a discrepancy repair gave up on, found in the positions after 300,
    // so the window does not match and, before #2668, the seal stayed at 0 for good.
    var (coordinator, transport, receptor) = _consumer(seal: 0, local: [_typeDigest("Contracts.TypeX", 99, 98, 4)]);
    coordinator.UnresolvedFloor = 300;

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 1, since: 0));

    await Assert.That(coordinator.SealAdvancedTo).IsNull().Because("the window holding the gap did not match");
    await Assert.That(coordinator.UnresolvedFloorBudgets).IsEquivalentTo([8])
      .Because("a row at the default repair budget of 8 attempts counts as given up on");
    var below = _askBelowGap(transport);
    await Assert.That(below).IsNotNull().Because("the history below the gap is asked for on its own, so it can be sealed");
    await Assert.That((below!.SinceSequence, below.UntilSequence)).IsEqualTo((0L, (long?)300L))
      .Because("the window starts at the seal and ends at the gap's floor, never past it");
    await Assert.That(below.Windowed).IsTrue();
    await Assert.That(below.EventTypes).Contains("Contracts.TypeX").Because("the whole consumed surface, as the audit asks");
    await Assert.That(below.WindowNumber).IsEqualTo(new StreamIntegrityOptions().MaxAuditWindowsPerAudit)
      .Because("the walk already goes on from the window that did not match; this ask never starts a second one");
    await Assert.That(transport.Published.Single(p => _tryDeserializeRequest(p.Envelope) is { UntilSequence: 300 }).Envelope.Target)
      .IsEqualTo("origin-svc").Because("directed to the origin, as every integrity ask is");

    // The origin answers [0, 300), and it matches: the seal advances to the gap's floor.
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 41, 42, 3)], ComputedThrough = 300 };
    await receptor.HandleAsync(_cappedAnswer(
      coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 3)], capped: false, windowNumber: below.WindowNumber, since: 0, through: 300));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(300L).Because("matched history below the gap is sealed");
    coordinator.Seal = 300;

    // A matched window above the gap never moves the seal past it.
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 41, 42, 5)], ComputedThrough = 2_100 };
    await receptor.HandleAsync(_cappedAnswer(
      coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 2, since: 1_100, through: 2_100));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(300L).Because("the seal never passes a gap repair gave up on");
  }

  [Test]
  [Arguments(0L, 0L)]
  [Arguments(100L, 100L)]
  [Arguments(100L, 40L)]
  public async Task ManifestReceptor_AGapAtTheSeal_KeepsTheSealWhereItIs_AndAsksNothingBelowItAsync(long seal, long floor) {
    // A gap at the very start of what is unsealed (or one compared over the whole history, which counts as 0) leaves
    // nothing below it to seal: the operator repairs it or excludes it.
    var (coordinator, transport, receptor) = _consumer(seal: seal, local: [_typeDigest("Contracts.TypeX", 99, 98, 4)]);
    coordinator.UnresolvedFloor = floor;

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 1, since: seal));

    await Assert.That(coordinator.SealAdvancedTo).IsNull();
    await Assert.That(_askBelowGap(transport)).IsNull().Because("there is no history between the seal and the gap");
  }

  [Test]
  [Arguments(1_100L)]
  [Arguments(5_000L)]
  public async Task ManifestReceptor_AGapAtOrAboveTheWindowsEnd_AsksForTheWindowsFirstHalf_NotTheGapAsync(long floor) {
    // The window does not match for a reason below the gap: that difference is repaired like any other, and narrowing
    // the window to the gap would ask for the same window again. #2865: the window's first half is asked for instead.
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 99, 98, 4)]);
    coordinator.UnresolvedFloor = floor;

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 1));

    await Assert.That(_firstHalf(transport)).IsEqualTo(((long?)100L, (long?)600L));
  }

  [Test]
  public async Task ManifestReceptor_NoGapRepairGaveUpOn_HalvesTheWindow_AndTheWindowIsRepairedAsBeforeAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 99, 98, 4)]);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 1));

    await Assert.That(coordinator.SealAdvancedTo).IsNull();
    await Assert.That(_firstHalf(transport)).IsEqualTo(((long?)100L, (long?)600L))
      .Because("#2865: with no gap to aim at, the window's first half is asked for, so a proven prefix can seal");
    await Assert.That(_requests(transport).Any(r => r.Level == ManifestLevel.Streams)).IsTrue()
      .Because("the window drills down and repairs as before");
  }

  [Test]
  public async Task ManifestReceptor_AGapThatWasHealed_LetsTheNextWindowSealPastWhereItWasAsync() {
    // The gap at 300 held the seal there; once repaired (or re-armed and then repaired) nothing pins it, and the window
    // from the seal matches and seals as any clean window does.
    var (coordinator, transport, receptor) = _consumer(seal: 300, local: [_typeDigest("Contracts.TypeX", 41, 42, 5)]);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], since: 300));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(1_100L);
    await Assert.That(_askBelowGap(transport)).IsNull();
  }

  [Test]
  public async Task ManifestReceptor_ASweepWindowFromBelowTheSeal_AsksFromTheSealToTheGapAsync() {
    // A sweep reaches back below the seal; the history it re-verified there is already sealed, so the ask starts at the
    // seal, where a match can advance it.
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 99, 98, 4)]);
    coordinator.UnresolvedFloor = 500;

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 1, since: 0));

    var below = _askBelowGap(transport);
    await Assert.That((below?.SinceSequence, below?.UntilSequence)).IsEqualTo(((long?)100L, (long?)500L));
  }

  [Test]
  public async Task ManifestReceptor_AWindowStartingAboveTheSeal_AsksNothingBelowTheGapAsync() {
    // The history between the seal and this window has not matched in this compare; it is the window that starts at the
    // seal that decides how far the seal may go.
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 99, 98, 4)]);
    coordinator.UnresolvedFloor = 1_500;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 99, 98, 4)], ComputedThrough = 2_100 };

    await receptor.HandleAsync(_cappedAnswer(
      coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 2, since: 1_100, through: 2_100));

    await Assert.That(_askBelowGap(transport)).IsNull();
    await Assert.That(coordinator.UnresolvedFloorBudgets).IsEmpty().Because("the ledger is not read for a window it cannot seal");
  }

  [Test]
  public async Task ManifestReceptor_AMultiChunkWindowHoldingAGap_AsksNothingBelowItAsync() {
    // Every chunk arrives on its own; asking from each would ask once per chunk. The next audit's window asks again.
    var (coordinator, transport, receptor) = _consumer(seal: 0, local: [_typeDigest("Contracts.TypeX", 99, 98, 4)]);
    coordinator.UnresolvedFloor = 300;

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], since: 0, chunks: 2));

    await Assert.That(_askBelowGap(transport)).IsNull();
  }

  [Test]
  public async Task ManifestReceptor_AGapBelowWhichNothingCanBeAsked_WithoutTheOriginsAddress_AsksNothingAsync() {
    var (coordinator, transport, receptor) = _consumer(
      seal: 0, local: [_typeDigest("Contracts.TypeX", 99, 98, 4)], originTopicKnown: false);
    coordinator.UnresolvedFloor = 300;

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], since: 0));

    await Assert.That(coordinator.UnresolvedFloorBudgets).IsEquivalentTo([8]);
    await Assert.That(_askBelowGap(transport)).IsNull()
      .Because("directed or not at all: the origin's next checkpoint teaches its address, and the next audit asks again");
  }
}
