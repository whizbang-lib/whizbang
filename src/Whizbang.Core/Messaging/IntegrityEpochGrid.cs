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
  /// <summary>
  /// The epoch a position falls in on a lane <paramref name="width"/> positions wide (#3157): the position divided by the
  /// width, truncated. The one C# statement of the grid with <see cref="EpochStart"/>; SQL asks <c>wh_epoch_of</c>, held
  /// to this by <c>EpochGridAgreementTests</c>, and <c>EpochGridGuardTests</c> fails on the grid written anywhere else.
  /// </summary>
  /// <param name="position">The position.</param>
  /// <param name="width">The lane's epoch width, at least 1.</param>
  /// <returns>The epoch.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityEpochGridTests.cs:EpochOf_AndEpochStart_MapAPositionToItsEpochAndBackAsync</tests>
  public static long EpochOf(long position, long width) => position / width;

  /// <summary>The first position of epoch <paramref name="epoch"/> on a lane <paramref name="width"/> positions wide (#3157):
  /// the epoch times the width. SQL asks <c>wh_epoch_start</c>.</summary>
  /// <param name="epoch">The epoch.</param>
  /// <param name="width">The lane's epoch width, at least 1.</param>
  /// <returns>The epoch's first position.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityEpochGridTests.cs:EpochOf_AndEpochStart_MapAPositionToItsEpochAndBackAsync</tests>
  public static long EpochStart(long epoch, long width) => epoch * width;

  /// <summary>The aligned start of a window starting at <paramref name="since"/>: the epoch boundary at or below it
  /// inside the sealed history, <paramref name="since"/> itself above it.</summary>
  /// <param name="since">The asked start.</param>
  /// <returns>The start to fold from.</returns>
  public long AlignStart(long since) => since < SealedEnd ? EpochStart(EpochOf(since, Width), Width) : since;

  /// <summary>
  /// The aligned end of a window from <paramref name="start"/> (already aligned) to <paramref name="until"/>: unchanged on
  /// a boundary or at or above the sealed end; otherwise the boundary below it, or, when that is not past the start, the
  /// boundary above it, so the window is never empty and never narrower than one epoch.
  /// </summary>
  /// <param name="start">The aligned start.</param>
  /// <param name="until">The asked exclusive end.</param>
  /// <returns>The end to fold to.</returns>
  public long AlignEnd(long start, long until) {
    var epoch = EpochOf(until, Width);
    var below = EpochStart(epoch, Width);
    if (until >= SealedEnd || until == below) {
      return until;
    }
    return below > start ? below : EpochStart(epoch + 1, Width);
  }

  /// <summary>Whether the range <c>[from, until)</c> lies inside one sealed epoch: no aligned window can narrow it.</summary>
  /// <param name="from">The range's start.</param>
  /// <param name="until">The range's exclusive end.</param>
  /// <returns>True when narrowing it would ask the same epoch again.</returns>
  public bool IsWithinOneEpoch(long from, long until) => from < SealedEnd && until <= EpochStart(EpochOf(from, Width) + 1, Width);
}
