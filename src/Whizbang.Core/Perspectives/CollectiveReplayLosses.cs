// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;

namespace Whizbang.Core.Perspectives;

/// <summary>How a rebuild ended (<see cref="RebuildResult.Outcome"/>).</summary>
/// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
public enum RebuildOutcome {
  /// <summary>The rebuild completed and left nothing out.</summary>
  Completed = 0,

  /// <summary>The rebuild completed, but left out collectives whose payload is gone (<see cref="RebuildResult.RecordedLosses"/>).</summary>
  CompletedWithRecordedLosses = 1,

  /// <summary>The rebuild failed (<see cref="RebuildResult.Error"/>).</summary>
  Failed = 2,
}

/// <summary>
/// A collective a replay could not fold because its payload is gone (#3031): it was applied before stamping, so no stamp
/// says which rows it reached, and its stream was later archived and its archive deleted, or purged, by an operator.
/// </summary>
/// <param name="ApplyId">The apply's id.</param>
/// <param name="CollectiveId">The collective's event id.</param>
/// <param name="EntryKey">The handler whose apply it was.</param>
/// <param name="Tenant">The tenant the apply recorded, or null when the release that applied it recorded none.</param>
/// <param name="ModelName">The model the replay rebuilt, by its CLR name.</param>
/// <docs>fundamentals/messaging/collective-events#a-collective-whose-payload-is-gone</docs>
public sealed record CollectiveLoss(long ApplyId, Guid CollectiveId, string EntryKey, string? Tenant, string ModelName);

/// <summary>
/// The losses the replays in this flow met (#3031), collected for a caller that reports them, as a rebuild does. A replay
/// records each loss it meets; a flow that began no collection records nowhere, and the loss is still recorded on its apply,
/// alerted and counted.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-collective-whose-payload-is-gone</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayLossesTests.cs</tests>
public static class CollectiveReplayLosses {
  private static readonly AsyncLocal<Recorder?> _current = new();

  /// <summary>Begins collecting the losses of this flow's replays until the collection is disposed.</summary>
  /// <returns>The collection.</returns>
  public static Recorder Begin() {
    var collection = new Recorder(_current.Value);
    _current.Value = collection;
    return collection;
  }

  /// <summary>Records <paramref name="loss"/> in this flow's collection, if one was begun.</summary>
  /// <param name="loss">The loss.</param>
  public static void Record(CollectiveLoss loss) {
    ArgumentNullException.ThrowIfNull(loss);
    _current.Value?.Add(loss);
  }

  /// <summary>The losses one flow collected, each apply once, in the order first met.</summary>
  public sealed class Recorder : IDisposable {
    private readonly Recorder? _outer;
    private readonly Lock _lock = new();
    private ImmutableList<CollectiveLoss> _losses = [];
    private readonly HashSet<long> _applies = [];

    internal Recorder(Recorder? outer) => _outer = outer;

    /// <summary>The losses collected. A list once read does not change: a later loss is in the next read.</summary>
    public IReadOnlyList<CollectiveLoss> Losses {
      get {
        lock (_lock) {
          return _losses;
        }
      }
    }

    // Recorded here and in every collection this one is nested in: a stream of a rebuild run reports to the run too.
    internal void Add(CollectiveLoss loss) {
      lock (_lock) {
        if (_applies.Add(loss.ApplyId)) {
          _losses = _losses.Add(loss);
        }
      }
      _outer?.Add(loss);
    }

    /// <summary>Stops collecting: this flow records into the collection it had before.</summary>
    public void Dispose() => _current.Value = _outer;
  }
}
