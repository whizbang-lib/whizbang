// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// One batch of rows a rebuild reads and writes together, for the replays in its flow: what one row's replay read of its
/// tenant's collectives, the next row's folds without reading it again. A rebuild reads its rows' own events once for the
/// batch (<see cref="PerspectiveRebuildOptions.StreamReadBatchSize"/>), and this keeps collectives no longer than that.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#replays-hold-one-copy-of-each-collective</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBatchedWriteTests.cs:EachBatchOfARebuild_IsOneCollectiveReplayBatchAsync</tests>
internal sealed class CollectiveReplayBatch : IDisposable {
  private static readonly AsyncLocal<CollectiveReplayBatch?> _current = new();
  private readonly CollectiveReplayBatch? _outer = _current.Value;

  private CollectiveReplayBatch() { }

  /// <summary>The batch this flow replays rows of, or null for a rewind or a row replayed on its own.</summary>
  public static CollectiveReplayBatch? Current => _current.Value;

  /// <summary>What the batch's replays keep of the collectives they read; the replay applier's to fill.</summary>
  public object? Kept { get; set; }

  /// <summary>Begins a batch in this flow, until it is disposed.</summary>
  /// <returns>The batch.</returns>
  public static CollectiveReplayBatch Begin() {
    var batch = new CollectiveReplayBatch();
    _current.Value = batch;
    return batch;
  }

  /// <summary>Ends the batch and lets go of what it kept.</summary>
  public void Dispose() {
    Kept = null;
    _current.Value = _outer;
  }
}
