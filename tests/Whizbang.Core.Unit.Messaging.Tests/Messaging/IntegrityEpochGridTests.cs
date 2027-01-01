// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2927: a window over the history an origin sealed into epochs is aligned to the epoch grid, so each epoch it touches is
/// folded whole (a sealed epoch keeps what a cut removed; the stored events do not). Above the sealed end a window is kept
/// exact. The grid here is the scaled real one: width 10, sealed through 90 (a consumer seal of 16 against a width of
/// 100,000 on the live rows reads as 1 here).
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityEpochGrid.cs</code-under-test>
[Category("Core")]
[Category("Messaging")]
public class IntegrityEpochGridTests {
  private static readonly IntegrityEpochGrid _grid = new(10, 90);

  [Test]
  [Arguments(1L, 0L)]     // the real shape: a seal inside the first epoch starts the window at its boundary
  [Arguments(16L, 10L)]
  [Arguments(20L, 20L)]   // already on a boundary
  [Arguments(89L, 80L)]   // the last sealed epoch
  [Arguments(90L, 90L)]   // at the sealed end: nothing sealed above, kept exact
  [Arguments(93L, 93L)]
  public async Task AlignStart_InsideTheSealedHistory_IsTheBoundaryAtOrBelow_AndAboveItIsExactAsync(long since, long expected) {
    await Assert.That(_grid.AlignStart(since)).IsEqualTo(expected);
  }

  [Test]
  [Arguments(0L, 51L, 50L)]    // a capped window ends on the boundary below
  [Arguments(0L, 50L, 50L)]    // already on a boundary
  [Arguments(0L, 5L, 10L)]     // no boundary past the start below it: the one above, never an empty window
  [Arguments(80L, 85L, 90L)]   // the boundary above is the sealed end at most
  [Arguments(0L, 90L, 90L)]    // at the sealed end
  [Arguments(0L, 94L, 94L)]    // past it: the settled head, kept exact
  public async Task AlignEnd_InsideTheSealedHistory_EndsOnABoundary_NeverNarrowerThanOneEpochAsync(long start, long until, long expected) {
    await Assert.That(_grid.AlignEnd(start, until)).IsEqualTo(expected);
  }

  [Test]
  [Arguments(1L, 10L, true)]     // inside the first epoch: no aligned window narrows it
  [Arguments(16L, 20L, true)]
  [Arguments(16L, 21L, false)]   // reaches into the next epoch: the boundary at 20 splits it
  [Arguments(0L, 50L, false)]
  [Arguments(91L, 92L, false)]   // above the sealed end, windows are exact
  public async Task IsWithinOneEpoch_IsTrueOnlyForARangeInsideOneSealedEpochAsync(long from, long until, bool expected) {
    await Assert.That(_grid.IsWithinOneEpoch(from, until)).IsEqualTo(expected);
  }

  // #3157: the grid's two operations, which the alignment above reads and SQL's wh_epoch_of and wh_epoch_start mirror.
  [Test]
  [Arguments(0L, 10L, 0L, 0L)]
  [Arguments(9L, 10L, 0L, 0L)]     // the last position of the first epoch
  [Arguments(10L, 10L, 1L, 10L)]   // a boundary is the first position of its epoch
  [Arguments(16L, 10L, 1L, 10L)]
  [Arguments(-1L, 10L, 0L, 0L)]    // the no-position mark: truncating division, as SQL's integer division
  [Arguments(250L, 100L, 2L, 200L)]
  public async Task EpochOf_AndEpochStart_MapAPositionToItsEpochAndBackAsync(long position, long width, long epoch, long start) {
    await Assert.That(IntegrityEpochGrid.EpochOf(position, width)).IsEqualTo(epoch);
    await Assert.That(IntegrityEpochGrid.EpochStart(epoch, width)).IsEqualTo(start);
  }
}
