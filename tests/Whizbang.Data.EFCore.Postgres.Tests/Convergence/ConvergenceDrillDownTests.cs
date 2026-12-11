// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The drill-down that names no stream (#3034, #3037), as a finding of its own: a pair that did not seal, whose consumer
/// drilled down to stream level in the run's last cycles while nothing named a stream in any of them. The type-level fold
/// mismatched, the stream-level fold found nothing to name, and nothing more will be asked.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#liveness-findings</docs>
[Category("Unit")]
[Category("Shard5")]
public class ConvergenceDrillDownTests {
  private static readonly ConvergenceRunner.DrillDownTally _drilledNothingNamed = new(DrillDowns: 1, Named: 0);
  private static readonly ConvergenceRunner.DrillDownTally _quiet = new(DrillDowns: 0, Named: 0);

  [Test]
  public async Task AStoppedPair_ThatDrilledDownAndNamedNothing_IsFlaggedAsync() {
    await Assert.That(ConvergenceRunner.DrillDownTally.NamedNoStream([_quiet, _drilledNothingNamed, _quiet], sealedToHead: false))
      .IsTrue().Because("the type fold mismatched and the drill-down named no stream: nothing more is asked");
  }

  [Test]
  public async Task ASealedPair_IsNotFlagged_WhateverItsLastCyclesAskedAsync() {
    await Assert.That(ConvergenceRunner.DrillDownTally.NamedNoStream([_drilledNothingNamed], sealedToHead: true))
      .IsFalse().Because("a drill-down over a window above the sealable head does not hold the seal");
  }

  [Test]
  public async Task AStoppedPair_ThatNeverDrilledDown_IsNotFlaggedAsync() {
    await Assert.That(ConvergenceRunner.DrillDownTally.NamedNoStream([_quiet, _quiet, _quiet], sealedToHead: false))
      .IsFalse().Because("without a drill-down the type folds were not found to mismatch in the last cycles");
  }

  [Test]
  public async Task AStoppedPair_WhoseDrillDownNamedAStream_IsNotFlaggedAsync() {
    await Assert.That(ConvergenceRunner.DrillDownTally.NamedNoStream(
        [_drilledNothingNamed, new ConvergenceRunner.DrillDownTally(DrillDowns: 0, Named: 1), _quiet], sealedToHead: false))
      .IsFalse().Because("a repair, a position ask or a whole-stream ask named something: the drill-down did its work");
  }
}
