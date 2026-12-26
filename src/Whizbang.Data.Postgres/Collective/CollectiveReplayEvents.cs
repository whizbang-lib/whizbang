// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The collectives the replays of one process hold, one copy each, and the bound on how many replays read them at a time.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why.</strong> A replay folds every collective its row's tenant applied to the model, so it reads them all, and a
/// store hands each read its own copy. Replays hold what they read until their rows are written: a rebuild a batch of rows,
/// the workers one row for each rewind they run at once. So a tenant's collectives were held once per replay, and their
/// hops, most of what a collective weighs, with them.
/// </para>
/// <para>
/// <strong>One copy.</strong> <see cref="Share"/> gives a replay's envelope the payload and the hops another replay
/// holds of the same collective. The envelope itself, its positions and its receptor records stay the replay's own, read
/// from the store as before, so no replay sees another's and the order a replay folds in never depends on what is held. A
/// payload whose values a row could change in place stays the replay's own too (<see cref="CollectiveSetterValues"/>), as
/// the compiled specs keep it (#3055); its hops are shared. A collective's id names one immutable payload, and copies are
/// kept per model, since a payload one model's setters may share another's may not.
/// </para>
/// <para>
/// <strong>Nothing kept.</strong> Copies are held weakly: the last replay that lets one go lets the process collect it. So
/// it needs no capacity and no expiry, and keeps no erased or purged event.
/// </para>
/// <para>
/// <strong>Bounded reads.</strong> A read makes a copy before it can share one, so replays starting together would still
/// each hold everything at once. At most <see cref="CollectiveDefaults.MaxConcurrentReplayCollectiveReads"/> of them read
/// at a time, <see cref="CollectiveDefaults.ReplayCollectiveReadBatchSize"/> collective streams each.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events#replays-hold-one-copy-of-each-collective</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayEventsTests.cs</tests>
internal sealed class CollectiveReplayEvents {
  /// <summary>How many entries are kept before those no replay holds are first removed.</summary>
  internal const int SWEEP_AT = 4096;

  private readonly Lock _gate = new();
  private readonly Dictionary<(Type Model, Guid EventId), Entry> _entries = [];
  // Keeps a copy as long as a replay holds what it was given: the shared payload, or, when the payload is the replay's
  // own, the replay's envelope. The entry itself holds the copy weakly.
  private readonly ConditionalWeakTable<object, Copy> _held = [];
  private readonly SemaphoreSlim? _reads;
  private readonly int _batchSize;
  private int _sweepAt = SWEEP_AT;

  /// <summary>Creates the shared copies of one host.</summary>
  /// <param name="defaults">The host's collective defaults, which bound the reads.</param>
  public CollectiveReplayEvents(CollectiveDefaults defaults) {
    ArgumentNullException.ThrowIfNull(defaults);
    _batchSize = Math.Max(1, defaults.ReplayCollectiveReadBatchSize);
    _reads = defaults.MaxConcurrentReplayCollectiveReads > 0
      ? new SemaphoreSlim(defaults.MaxConcurrentReplayCollectiveReads, defaults.MaxConcurrentReplayCollectiveReads)
      : null;
  }

  /// <summary>How many entries are kept.</summary>
  internal int Count {
    get {
      lock (_gate) {
        return _entries.Count;
      }
    }
  }

  /// <summary>
  /// Reads <paramref name="streamIds"/> through <paramref name="read"/>, a batch at a time and in order, each batch in this
  /// replay's turn. Between batches the turn is given up, so a replay with many streams does not keep another waiting.
  /// </summary>
  /// <param name="streamIds">The collective streams the replay reads.</param>
  /// <param name="read">Reads one batch and shares what it read (<see cref="Share"/>).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  public async Task ReadInTurnAsync(
      IReadOnlyList<Guid> streamIds, Func<IReadOnlyList<Guid>, Task> read, CancellationToken cancellationToken) {
    foreach (var batch in streamIds.Chunk(_batchSize)) {
      if (_reads is null) {
        await read(batch).ConfigureAwait(false);
        continue;
      }
      await _reads.WaitAsync(cancellationToken).ConfigureAwait(false);
      try {
        await read(batch).ConfigureAwait(false);
      } finally {
        _reads.Release();
      }
    }
  }

  /// <summary>
  /// Gives <paramref name="read"/> the hops another replay of <paramref name="model"/> holds of the same collective, and
  /// its payload when a payload may be shared, or keeps what was read for the next replay when none does.
  /// </summary>
  /// <param name="model">The model being replayed.</param>
  /// <param name="read">The collective as this replay read it.</param>
  /// <param name="sharesValues">Whether every value the model's handlers set from the payload is immutable; asked once for
  /// a collective, however many replays read it, while its entry is kept.</param>
  /// <returns>True when the envelope now holds a payload another replay holds too.</returns>
  public bool Share(Type model, MessageEnvelope<IEvent> read, Func<IEvent, bool> sharesValues) {
    var key = (model, read.MessageId.Value);
    var (copy, known) = _find(key);
    // Asked outside the lock: it runs the model's handlers. Two replays may both ask, and the first to keep its copy wins.
    copy ??= _keep(key, read, known ?? sharesValues(read.Payload));
    var another = copy.Payload is not null && !ReferenceEquals(copy.Payload, read.Payload);
    read.Payload = copy.Payload ?? read.Payload;
    // The list stays the envelope's own, so a hop added to it is this replay's alone; the hops in it are immutable.
    read.Hops.Clear();
    read.Hops.AddRange(copy.Hops);
    _held.TryAdd(copy.Payload is null ? read : read.Payload, copy);
    return another;
  }

  /// <summary>Whether the payload of a collective a replay of <paramref name="model"/> read is one its replays share.</summary>
  /// <param name="model">The model.</param>
  /// <param name="collectiveId">The collective's event id.</param>
  /// <returns>True when it is.</returns>
  public bool SharesPayload(Type model, Guid collectiveId) => _find((model, collectiveId)).SharesValues == true;

  private (Copy? Copy, bool? SharesValues) _find((Type, Guid) key) {
    lock (_gate) {
      if (!_entries.TryGetValue(key, out var entry)) {
        return (null, null);
      }
      return (entry.Copy.TryGetTarget(out var copy) ? copy : null, entry.SharesValues);
    }
  }

  // Keeps what a replay read as the copy for the next ones, or returns the one a replay that read it meanwhile kept.
  private Copy _keep((Type, Guid) key, MessageEnvelope<IEvent> read, bool sharesValues) {
    // A payload that stays each replay's own is not kept here, or it would live as long as any replay's envelope.
    var copy = new Copy(sharesValues ? read.Payload : null, [.. read.Hops]);
    lock (_gate) {
      if (!_entries.TryGetValue(key, out var entry)) {
        _sweep();
        _entries[key] = new Entry(new WeakReference<Copy>(copy), sharesValues);
        return copy;
      }
      if (entry.Copy.TryGetTarget(out var held)) {
        return held;
      }
      entry.Copy.SetTarget(copy);
      return copy;
    }
  }

  // Removes the entries of copies no replay holds, each time the entries have doubled since the last time, so an entry
  // costs a constant amount of sweeping however many are kept.
  private void _sweep() {
    if (_entries.Count < _sweepAt) {
      return;
    }
    foreach (var (key, _) in _entries.Where(static e => !e.Value.Copy.TryGetTarget(out _)).ToList()) {
      _entries.Remove(key);
    }
    _sweepAt = Math.Max(SWEEP_AT, _entries.Count * 2);
  }

  /// <summary>One copy of a collective: its payload, or null when each replay keeps its own, and its hops.</summary>
  private sealed record Copy(IEvent? Payload, MessageHop[] Hops);

  /// <summary>A collective's copy, held weakly, and whether its payload may be shared, remembered past the copy.</summary>
  private sealed record Entry(WeakReference<Copy> Copy, bool SharesValues);
}
