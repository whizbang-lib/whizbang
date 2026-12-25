// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Settings of every perspective rebuild, whatever its mode, bound from <c>Whizbang:Perspectives:Rebuild</c>.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#batched-reads</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBatchedReadTests.cs:PerspectiveRebuildOptions_ReadsAHundredStreamsPerBatch_ByDefaultAsync</tests>
/// <tests>tests/Whizbang.Core.Tests/Configuration/ProcessWideOptionsBindingTests.cs:PerspectiveRebuildOptions_EveryKeyBindsAsync</tests>
public class PerspectiveRebuildOptions {
  /// <summary>
  /// How many streams a rebuild reads the events of with one read (#2513). The streams are read a batch at a time, each
  /// stream's events in its own order, and folded one by one from that read. 1 reads each stream on its own, as a
  /// rebuild did before; a value below 1 is taken as 1. Default 100.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#batched-reads</docs>
  public int StreamReadBatchSize { get; set; } = 100;

  /// <summary>
  /// How many folded events a rebuild in place holds, over the rows of one batch, before it writes the rows it has folded
  /// and goes on with the rest of the batch. A row's fold holds the stream's events and the collectives folded among them
  /// until the row is written. A row that alone folds more is written on its own. Default 20,000; zero or less writes each
  /// batch's rows together whatever they hold.
  /// </summary>
  /// <remarks>
  /// Collectives applied before stamping fold into every row, so a batch of rows of a tenant with many of them would
  /// otherwise hold them once for each row.
  /// </remarks>
  /// <docs>fundamentals/perspectives/rebuild#batched-writes</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBatchedWriteTests.cs:Rebuild_InPlace_WritesTheRowsItFolded_OnceTheyHoldTheMostEventsAsync</tests>
  public int MaxFoldedEventsHeld { get; set; } = 20_000;

  /// <summary>
  /// How long a rebuild in place of a strict perspective (<see cref="PerspectiveOrderGuarantee.NeverShowsStaleOrder"/>)
  /// holds each batch of streams it rewrites (#2788, <see cref="IPerspectiveRebuildHolds"/>). The hold is released when
  /// the batch's cursors are written; this bounds how long a worker waits on a rebuild that stopped. A batch that takes
  /// longer loses its hold, and its streams fail rather than write over a worker that resumed. Default 2 minutes.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
  public TimeSpan StrictHoldTimeout { get; set; } = TimeSpan.FromMinutes(2);
}
