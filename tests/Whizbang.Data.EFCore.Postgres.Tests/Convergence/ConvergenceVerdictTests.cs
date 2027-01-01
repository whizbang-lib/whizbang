// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The verdict's "sealed over a difference" (#3014): a seal covers the positions below it, so a blocker below the seal is a
/// seal over a difference, and so is, on a sealed pair, a blocker the census could not position, which the seal may have
/// passed. A blocker the census positioned at or above the seal was not passed by it: on a pair sealed to the origin's
/// sealable head it lies in history no epoch has closed over yet.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#the-verdict</docs>
[Category("Unit")]
[Category("Shard5")]
public class ConvergenceVerdictTests {
  private static CensusItem _blocker(long? position) =>
    new(BlockerKind.LegacyChildPlacedUnderItsLegacyId, TrackedGuid.New().Value, TrackedGuid.New().Value, "Contracts.TypeX, Contracts", position, "");

  private static PairCensus _census(long seal, long sealable, params CensusItem[] blockers) =>
    new(seal, sealable, sealable + 4, [.. blockers.Where(b => b.Position is not long p || p >= seal)],
      [.. blockers.Where(b => b.Position is long p && p < seal)], []);

  [Test]
  public async Task APositionedBlockerAtOrAboveTheSeal_OfASealedPair_IsNotSealedOverAsync() {
    var verdict = ConvergenceVerdict.Of(_census(seal: 13, sealable: 10, _blocker(13), _blocker(14)), LivenessFinding.None);

    await Assert.That(verdict.SealedOverDifference).IsFalse()
      .Because("the seal proves the positions below 13; 13 and 14 lie above it, in an epoch not closed yet");
    await Assert.That(verdict.Outcome).IsEqualTo(ConvergenceOutcome.Sealed);
  }

  [Test]
  public async Task AnUnpositionedBlocker_OfASealedPair_IsSealedOverAsync() {
    var verdict = ConvergenceVerdict.Of(_census(seal: 53, sealable: 50, _blocker(null)), LivenessFinding.None);

    await Assert.That(verdict.SealedOverDifference).IsTrue()
      .Because("nobody positioned, placed or excluded it, so the seal may have passed it (#3014)");
  }

  [Test]
  public async Task ABlockerBelowTheSeal_IsSealedOver_WhetherOrNotThePairIsSealedAsync() {
    await Assert.That(ConvergenceVerdict.Of(_census(seal: 30, sealable: 50, _blocker(12)), LivenessFinding.None).SealedOverDifference)
      .IsTrue();
    await Assert.That(ConvergenceVerdict.Of(_census(seal: 53, sealable: 50, _blocker(12)), LivenessFinding.None).SealedOverDifference)
      .IsTrue();
  }

  [Test]
  public async Task AStoppedPair_NamesItsFirstBlocker_AndIsNotSealedOverByAnUnpositionedOneAsync() {
    var verdict = ConvergenceVerdict.Of(_census(seal: 20, sealable: 40, _blocker(null), _blocker(23)), LivenessFinding.RepeatedAsk);

    await Assert.That(verdict).IsEqualTo(new ConvergenceVerdict(
      ConvergenceOutcome.Stopped, BlockerKind.LegacyChildPlacedUnderItsLegacyId, LivenessFinding.RepeatedAsk, false));
  }

  private static ConvergenceVerdict _stoppedAt(BlockerKind kind) => new(ConvergenceOutcome.Stopped, kind, LivenessFinding.None, false);

  /// <summary>
  /// Round 11 (#3067): with both sides on this release, the origin names a placed child's id and the consumer asks for it,
  /// so a stop at a legacy child placed under its own id is no accepted end, even for a capability that accepts a stop at
  /// a named blocker. Only a run with an earlier release on one side may stop there.
  /// </summary>
  [Test]
  public async Task AStopAtALegacyChildPlacedUnderItsLegacyId_IsAcceptedOnlyWithAnEarlierReleaseOnASideAsync() {
    var stopped = _stoppedAt(BlockerKind.LegacyChildPlacedUnderItsLegacyId);

    await Assert.That(new Tenants().Accepts(stopped)).IsFalse()
      .Because("both sides run this release: the re-ask must resolve the child and the pair must seal");
    await Assert.That(new EarlierReleasePeer("origin").Accepts(stopped)).IsTrue()
      .Because("an earlier origin names no id, so the consumer cannot resolve the child");
    await Assert.That(new EarlierReleasePeer("consumer").Accepts(stopped)).IsTrue()
      .Because("an earlier consumer never learns that its origin names ids, so it never asks");
  }

  [Test]
  public async Task AStopAtAnotherNamedBlocker_IsStillAccepted_AndAnUnexplainedOneNeverAsync() {
    await Assert.That(new Tenants().Accepts(_stoppedAt(BlockerKind.NeverReceived))).IsTrue();
    await Assert.That(new Tenants().Accepts(_stoppedAt(BlockerKind.Unexplained))).IsFalse();
    await Assert.That(new EarlierReleasePeer("origin").Accepts(_stoppedAt(BlockerKind.Unexplained))).IsFalse();
    await Assert.That(new Tenants().Accepts(ConvergenceVerdict.Converges)).IsTrue();
  }
}
