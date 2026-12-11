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
/// #3051: while the seal stops at a window that cannot verify, the audit still reaches every gap above it. A window that
/// verifies on its own above the seal is kept beside it, against the generation it was verified under; the walk goes on
/// where the store says (past kept history, and past a window that did not seal from where the last audit's walk stopped);
/// a walk that spends its budget leaves where it stopped, and one that reaches the origin's settled head starts the next
/// walk over above the seal.
/// </summary>
public partial class IntegrityManifestReceptorTests {
  private const long ANSWER_GENERATION = 7;

  [Test]
  public async Task ManifestReceptor_AWindowVerifiedAboveTheSeal_IsKeptBesideIt_AndTheSealHoldsAsync() {
    var (coordinator, _, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 41, 42, 5)]);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 41, 42, 5)], ComputedThrough = 2_100 };

    await receptor.HandleAsync(_cappedAnswer(
      coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 2, since: 1_100, through: 2_100) with {
      OriginGeneration = ANSWER_GENERATION,
    });

    await Assert.That(coordinator.SealAdvancedTo).IsNull()
      .Because("the seal claims everything below it verified, and [100, 1100) is not");
    await Assert.That(coordinator.KeptRanges).IsEquivalentTo([(ANSWER_GENERATION, 1_100L, 2_100L)])
      .Because("the window verified on its own, so no later walk needs to ask for it while the seal is stuck below it");
  }

  [Test]
  public async Task ManifestReceptor_AWindowVerifiedAboveTheSeal_FromAnOriginWithoutAGeneration_IsNotKeptAsync() {
    var (coordinator, _, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 41, 42, 5)]);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 41, 42, 5)], ComputedThrough = 2_100 };

    await receptor.HandleAsync(_cappedAnswer(
      coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 2, since: 1_100, through: 2_100));

    await Assert.That(coordinator.KeptRanges).IsEmpty()
      .Because("without a generation nothing says a later rewrite did not reach the window");
  }

  [Test]
  public async Task ManifestReceptor_AWindowAboveTheSealThatDoesNotMatch_IsNotKeptAsync() {
    var (coordinator, _, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 41, 42, 3)]);
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest("Contracts.TypeX", 41, 42, 3)], ComputedThrough = 2_100 };

    await receptor.HandleAsync(_cappedAnswer(
      coordinator, [_typeDigest("Contracts.TypeX", 77, 78, 5)], windowNumber: 2, since: 1_100, through: 2_100) with {
      OriginGeneration = ANSWER_GENERATION,
    });

    await Assert.That(coordinator.KeptRanges).IsEmpty();
  }

  /// <summary>
  /// #3051: an advance that reaches a kept range takes it, so the seal ends past the window advanced through. Every
  /// per-stream ledger row below where the seal ended is proven closed by that advance, the kept ranges' too, so they heal
  /// now, not on the next advance.
  /// </summary>
  [Test]
  public async Task ManifestReceptor_AnAdvanceThatTakesKeptRanges_HealsTheRowsBelowWhereTheSealEndedAsync() {
    var (coordinator, _, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 41, 42, 5)]);
    coordinator.SealAfterAdvance = 5_000;   // [100, 1100) matched, and the seal took the range kept above it

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)]));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(1_100L);
    await Assert.That(coordinator.HealedStreamRowsThrough).IsEquivalentTo([5_000L])
      .Because("the rows inside the kept range the seal took are below the seal now, and proven closed");
  }

  [Test]
  public async Task ManifestReceptor_AWalkPastAStuckWindow_GoesOnWhereTheStoreSaysAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 99, 98, 5)]);
    coordinator.WalkFrom = 5_000;

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 1));

    var next = _requests(transport).Single(r => r.Level == ManifestLevel.Types && r.NarrowingUntil is null);
    await Assert.That(next.SinceSequence).IsEqualTo(5_000L)
      .Because("past kept history, and from where the last audit's walk stopped, so a blocker never spends the whole budget");
    await Assert.That(next.WindowNumber).IsEqualTo(2);
  }

  [Test]
  public async Task ManifestReceptor_AWalkThatSpendsItsBudget_LeavesWhereItStoppedAsync() {
    var (coordinator, transport, receptor) = _consumer(
      seal: 100, local: [_typeDigest("Contracts.TypeX", 99, 98, 5)], options: new StreamIntegrityOptions { MaxAuditWindowsPerAudit = 2 });

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], windowNumber: 2));

    await Assert.That(_requests(transport).Where(r => r.Level == ManifestLevel.Types && r.NarrowingUntil is null)).IsEmpty()
      .Because("the budget is spent: the stuck window still drills down and narrows, and the walk asks for no next window");
    await Assert.That(coordinator.WalkStops).IsEquivalentTo([(long?)1_100L])
      .Because("the next audit's walk past the stuck window goes on from here, not from the window above the seal again");
  }

  [Test]
  public async Task ManifestReceptor_AWalkThatReachesTheHead_StartsTheNextOneOverAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 41, 42, 5)]);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], capped: false));

    await Assert.That(_requests(transport)).IsEmpty();
    await Assert.That(coordinator.WalkStops).IsEquivalentTo([(long?)null])
      .Because("everything above the seal was reached: the next walk past a stuck window starts over above the seal");
  }

  [Test]
  public async Task ManifestReceptor_ANarrowedOrMultiChunkAnswer_LeavesTheCursorAloneAsync() {
    var (coordinator, _, receptor) = _consumer(seal: 100, local: [_typeDigest("Contracts.TypeX", 41, 42, 5)]);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], capped: false, chunks: 2));
    await receptor.HandleAsync(_cappedAnswer(coordinator, [_typeDigest("Contracts.TypeX", 41, 42, 5)], capped: false) with {
      NarrowingUntil = 1_100,
    });

    await Assert.That(coordinator.WalkStops).IsEmpty()
      .Because("neither is the walk's own answer");
  }
}
