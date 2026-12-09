// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// #2927: the epoch grid of a service's own lane: its epochs are <paramref name="Width"/> positions wide, and the history
/// below <paramref name="SealedEnd"/> (a multiple of the width) is sealed into them. A sealed epoch keeps the digest of
/// everything it held, including what a cut later removed; the events still stored do not. So over sealed history a window
/// that starts or ends inside an epoch would fold that part from the stored events alone, and read short against a service
/// that still holds what was cut. A window over sealed history is aligned to the grid instead: it starts on the boundary at
/// or below its start, and ends on a boundary, so every epoch it touches is folded whole. Above the sealed end nothing has
/// been cut (a cut waits for the seal), and a window there is kept exact.
/// </summary>
/// <param name="Width">The epoch width, at least 1.</param>
/// <param name="SealedEnd">The exclusive end of the sealed history, a positive multiple of <paramref name="Width"/>.</param>
/// <docs>resilience/stream-integrity#a-window-over-cut-history-follows-the-epochs</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityEpochGridTests.cs</tests>
public sealed record IntegrityEpochGrid(long Width, long SealedEnd) {
  /// <summary>The aligned start of a window starting at <paramref name="since"/>: the epoch boundary at or below it
  /// inside the sealed history, <paramref name="since"/> itself above it.</summary>
  /// <param name="since">The asked start.</param>
  /// <returns>The start to fold from.</returns>
  public long AlignStart(long since) => since < SealedEnd ? since - (since % Width) : since;

  /// <summary>
  /// The aligned end of a window from <paramref name="start"/> (already aligned) to <paramref name="until"/>: unchanged on
  /// a boundary or at or above the sealed end; otherwise the boundary below it, or, when that is not past the start, the
  /// boundary above it, so the window is never empty and never narrower than one epoch.
  /// </summary>
  /// <param name="start">The aligned start.</param>
  /// <param name="until">The asked exclusive end.</param>
  /// <returns>The end to fold to.</returns>
  public long AlignEnd(long start, long until) {
    if (until >= SealedEnd || until % Width == 0) {
      return until;
    }
    var below = until - (until % Width);
    return below > start ? below : below + Width;
  }

  /// <summary>Whether the range <c>[from, until)</c> lies inside one sealed epoch: no aligned window can narrow it.</summary>
  /// <param name="from">The range's start.</param>
  /// <param name="until">The range's exclusive end.</param>
  /// <returns>True when narrowing it would ask the same epoch again.</returns>
  public bool IsWithinOneEpoch(long from, long until) => from < SealedEnd && until <= from - (from % Width) + Width;
}
