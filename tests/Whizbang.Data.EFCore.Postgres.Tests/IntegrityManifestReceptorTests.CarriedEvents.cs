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
/// #3265: a type-level window short by events this service cut before it knew their origin positions. Their removal is
/// parked at epoch -1, which no window counts, and the store no longer holds them, so the held fold alone reads the bucket as
/// short. When the events it carries unplaced could be what the window lacks, the bucket is sent to the held-subset search,
/// which considers them beside the held ones; when they could not, it stays a plain mismatch.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-carried-event-the-origin-cannot-position-is-placed-by-its-digest</docs>
public partial class IntegrityManifestReceptorTests {
  [Test]
  public async Task WindowedType_EventsCarriedUnplacedThatCompleteTheWindow_AreSearchedForAndPlaced_AndTheSealAdvancesAsync() {
    var (coordinator, transport, _, receptor) = _heldFixture();
    coordinator.Seal = 100;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 0x1, 0x1, 1)], ComputedThrough = 300 };
    // Nothing held in the store: the one event the window lacks was cut, and is carried unplaced.
    coordinator.CarriedDigests = [_typeDigest("Contracts.TypeX", 0x6, 0x6, 1)];
    coordinator.SubsetOutcomes = [new HeldSubsetOutcome("tenant-a", "Contracts.TypeX", "placed", 1)];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest("Contracts.TypeX", 0x7, 0x7, 2)], ManifestLevel.Types)));

    await Assert.That(coordinator.CarriedAsks.Single()).IsEquivalentTo(["Contracts.TypeX"])
      .Because("the carried events are read for the bucket that disagrees");
    var (since, until, buckets, _, _, _) = coordinator.SubsetSearches.Single();
    await Assert.That((since, until)).IsEqualTo((100L, 300L));
    await Assert.That(buckets.Select(b => (b.EventType, b.DigestLo, b.EventCount))).IsEquivalentTo([("Contracts.TypeX", 0x7L, 2)]);
    await Assert.That(coordinator.HeldPlacements).IsEmpty()
      .Because("the all-or-none placement places held store rows only: carried events go to the search, which proves them too");
    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(300L).Because("the placed carried event proves the bucket");
    await Assert.That(transport.Published).IsEmpty().Because("nothing to drill into");
  }

  [Test]
  public async Task WindowedType_HeldAndCarriedEventsCoveringMoreThanTheDeficit_AreSearchedOnce_AndNoMatchIsAMismatchAsync() {
    var (coordinator, _, _, receptor) = _heldFixture();
    coordinator.Seal = 100;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 0x1, 0x1, 1)], ComputedThrough = 300 };
    coordinator.UnsequencedDigests = [_typeDigest("Contracts.TypeX", 0x2, 0x2, 1)];
    coordinator.CarriedDigests = [_typeDigest("Contracts.TypeX", 0xC, 0xC, 2)];
    coordinator.SubsetOutcomes = [new HeldSubsetOutcome("tenant-a", "Contracts.TypeX", "no-match", 0)];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest("Contracts.TypeX", 0x7, 0x7, 2)], ManifestLevel.Types)));

    await Assert.That(coordinator.SubsetSearches.Count).IsEqualTo(1).Because("the bucket is searched once, held and carried events together");
    await Assert.That(coordinator.SealAdvancedTo).IsNull().Because("nothing the search proved: the bucket stays a mismatch");
  }

  [Test]
  public async Task WindowedType_EventsCarriedUnplacedThatCannotCoverTheDeficit_LeaveAPlainMismatch_UnsearchedAsync() {
    var (coordinator, _, _, receptor) = _heldFixture();
    coordinator.Seal = 100;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 0x1, 0x1, 1)], ComputedThrough = 300 };
    coordinator.CarriedDigests = [_typeDigest("Contracts.TypeX", 0x6, 0x6, 1), _typeDigest("Contracts.TypeY", 0x6, 0x6, 1)];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest("Contracts.TypeX", 0x7, 0x7, 3)], ManifestLevel.Types)));

    await Assert.That(coordinator.SubsetSearches).IsEmpty().Because("one carried event cannot be the two the window lacks");
    await Assert.That(coordinator.SealAdvancedTo).IsNull();
  }

  [Test]
  public async Task WindowedType_ABucketThatIsNotShort_IsNotSearchedForCarriedEvents_WhateverTheyFoldToAsync() {
    var (coordinator, _, _, receptor) = _heldFixture();
    coordinator.Seal = 100;
    // As many events placed here as the origin counts, with another digest: nothing is missing for a carried one to be.
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 0x1, 0x1, 2)], ComputedThrough = 300 };
    coordinator.CarriedDigests = [_typeDigest("Contracts.TypeX", 0x6, 0x6, 1)];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest("Contracts.TypeX", 0x7, 0x7, 2)], ManifestLevel.Types)));

    await Assert.That(coordinator.CarriedAsks.Count).IsEqualTo(1);
    await Assert.That(coordinator.SubsetSearches).IsEmpty().Because("a bucket that is not short has no deficit for a subset to explain");
    await Assert.That(coordinator.SealAdvancedTo).IsNull();
  }

  [Test]
  public async Task WindowedType_EveryBucketMatching_ReadsNoCarriedEvents_AndAnUnwindowedCompareNeverDoesAsync() {
    var (coordinator, _, _, receptor) = _heldFixture();
    coordinator.Seal = 100;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 0x7, 0x7, 2)], ComputedThrough = 300 };
    coordinator.CarriedDigests = [_typeDigest("Contracts.TypeX", 0x6, 0x6, 1)];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_typeDigest("Contracts.TypeX", 0x7, 0x7, 2)], ManifestLevel.Types)));
    await receptor.HandleAsync(_manifest(coordinator, [_typeDigest("Contracts.TypeX", 0x7, 0x7, 3)], ManifestLevel.Types));

    await Assert.That(coordinator.CarriedAsks).IsEmpty()
      .Because("a matching window has nothing for them to complete, and only a windowed fold leaves them out");
  }
}
