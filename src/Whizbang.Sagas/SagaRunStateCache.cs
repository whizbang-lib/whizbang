// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas;

/// <summary>
/// What the refusal gate last learned about each run: a final or closed answer for good (finality never reverts), an
/// open answer until a given moment. Bounded: past its capacity the least recently used run is forgotten, which costs
/// one more claim read the next time that run is asked about.
/// </summary>
/// <remarks>
/// One per <see cref="SagaOptions"/>, so every saga service a host's container builds shares it, while a host built
/// beside it in the same process keeps its own.
/// </remarks>
/// <param name="capacity">How many runs it remembers.</param>
/// <tests>tests/Whizbang.Sagas.Tests/SagaRefusalTests.cs:GateRead_OpenRun_IsCachedForTheTtl_FinalRunForGoodAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/SagaRefusalTests.cs:RunStateCache_PastItsCapacity_ForgetsTheLeastRecentlyUsedRunAsync</tests>
internal sealed class SagaRunStateCache(int capacity = SagaRunStateCache.DEFAULT_CAPACITY) {

  /// <summary>How many runs a cache remembers by default.</summary>
  public const int DEFAULT_CAPACITY = 10_000;

  private readonly Lock _lock = new();
  private readonly Dictionary<(string SagaName, Guid SagaId), LinkedListNode<Entry>> _entries = [];
  private readonly LinkedList<Entry> _byUse = new();

  private sealed record Entry((string SagaName, Guid SagaId) Key, SagaRunState State, DateTimeOffset? Until);

  /// <summary>The state remembered for a run, or <see langword="null"/> when none is remembered or it went stale.</summary>
  public SagaRunState? TryGet(string sagaName, Guid sagaId, DateTimeOffset now) {
    lock (_lock) {
      if (!_entries.TryGetValue((sagaName, sagaId), out var node)) {
        return null;
      }
      if (node.Value.Until is { } until && now >= until) {
        _remove(node);
        return null;
      }
      _byUse.Remove(node);
      _byUse.AddFirst(node);
      return node.Value.State;
    }
  }

  /// <summary>
  /// Remembers a run's state: until <paramref name="until"/>, or for good when it is <see langword="null"/>. A run
  /// remembered as final or closed never goes back to an earlier state.
  /// </summary>
  public void Set(string sagaName, Guid sagaId, SagaRunState state, DateTimeOffset? until) {
    var key = (sagaName, sagaId);
    lock (_lock) {
      if (_entries.TryGetValue(key, out var existing)) {
        if (existing.Value.State >= SagaRunState.Final && existing.Value.State >= state) {
          return;
        }
        _remove(existing);
      }
      _entries[key] = _byUse.AddFirst(new Entry(key, state, until));
      if (_entries.Count > capacity) {
        _remove(_byUse.Last!);
      }
    }
  }

  private void _remove(LinkedListNode<Entry> node) {
    _byUse.Remove(node);
    _entries.Remove(node.Value.Key);
  }
}
