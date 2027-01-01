// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.Workers;

/// <summary>
/// Thread-safe in-memory cache of perspective cursor positions.
/// Eliminates redundant GetPerspectiveCursorAsync DB calls in drain mode.
/// Updated after each successful RunWithEventsAsync. Invalidated on rewind/rebuild.
/// </summary>
/// <remarks>
/// <para>Keys use (StreamId, PerspectiveName) where PerspectiveName is normalized via TypeNameFormatter.Format.
/// Strong-typed generic methods provide compile-time safety at call sites.
/// String-keyed methods available for internal use where perspective name is already known.</para>
/// <para>Activity-triggered eviction: every access (read or write) stamps the stream's last-activity
/// timestamp; on every access (throttled by <see cref="PerspectiveStreamAffinityOptions.SweepInterval"/>)
/// the cache evicts entries for streams idle longer than
/// <see cref="PerspectiveStreamAffinityOptions.IdleEvictionWindow"/>. On eviction, the cache raises
/// <see cref="OnStreamsEvicted"/> with the evicted stream IDs so paired caches (e.g. the per-stream
/// affinity gate dictionary in <see cref="PerspectiveWorker"/>) can drop their own entries for the
/// same streams without each running its own time-based sweep.</para>
/// </remarks>
public sealed class PerspectiveCursorCache {
  private readonly ConcurrentDictionary<(Guid StreamId, string PerspectiveName), Guid?> _cache = new();

  /// <summary>
  /// Slice 26 — parallel commit_sequence cache. Populated by drain-mode worker alongside
  /// the event_id cache. Inversion detection prefers commit_sequence comparison when both
  /// the cached cursor and the incoming events have it populated; falls back to event_id
  /// when either is missing (e.g., stamper hasn't caught up, or rows pre-date slice 26).
  /// </summary>
  private readonly ConcurrentDictionary<(Guid StreamId, string PerspectiveName), long?> _commitSeqCache = new();

  /// <summary>
  /// #1361 — the events a completed rewind was run for, per (stream, perspective). The rewind applied them, so
  /// a pending work row for one of them afterwards (its own, not flushed yet, or the same event delivered again
  /// under a new row) is not a new inversion. Kept across later rewinds, which replay them too; forgotten with
  /// the stream.
  /// </summary>
  private readonly ConcurrentDictionary<(Guid StreamId, string PerspectiveName), HashSet<Guid>> _replayed = new();

  /// <summary>
  /// #2366: the commit-sequence frontier the last completed replay of each (stream, perspective) read through. Unlike
  /// <see cref="_replayed"/> it is also stored on the cursor, so a cold cache (restart, eviction) reads it back.
  /// </summary>
  private readonly ConcurrentDictionary<(Guid StreamId, string PerspectiveName), long> _replayedThrough = new();

  /// <summary>
  /// #3350: what each completed replay of a (stream, perspective) read past the cursor it started from. An event in one of
  /// these ranges that no rewind was run for was stored while the replay ran: applied, but not handled by any drain yet.
  /// </summary>
  private readonly ConcurrentDictionary<(Guid StreamId, string PerspectiveName), ReplayedRange[]> _replayedPastCursor = new();

  /// <summary>One replay's reach past its cursor: commit sequences above <paramref name="After"/>, up to <paramref name="Through"/>.</summary>
  private readonly record struct ReplayedRange(long After, long Through, Type? PerspectiveType);

  /// <summary>The most replays whose reach is remembered per (stream, perspective); past it the oldest is forgotten.</summary>
  internal const int MAX_REPLAYED_RANGES_PER_PAIR = 16;

  /// <summary>#2366: the rewind the stored cursor asks for (its RewindRequired trigger), as the cursor was last read.</summary>
  private readonly ConcurrentDictionary<(Guid StreamId, string PerspectiveName), Guid> _rewindRequests = new();

  /// <summary>#2788: the cursor generation each (stream, perspective) held when its cursor was last read.</summary>
  private readonly ConcurrentDictionary<(Guid StreamId, string PerspectiveName), long> _generations = new();
  private readonly ConcurrentDictionary<(Guid StreamId, string PerspectiveName), byte> _heldByRebuild = new();

  /// <summary>The most events remembered per (stream, perspective); past it the set starts over.</summary>
  internal const int MAX_REPLAYED_EVENTS_PER_PAIR = 4096;

  /// <summary>
  /// Per-stream last-activity tick. Updated on every read/write that touches the cache;
  /// drives the activity-triggered sweep. Per-stream (not per-(stream, perspective)) so
  /// the eviction notification is naturally stream-scoped — matches how downstream
  /// subscribers (the affinity-gate dict) think about lifecycle.
  /// </summary>
  private readonly ConcurrentDictionary<Guid, long> _streamLastActivityTicks = new();

  private readonly PerspectiveStreamAffinityOptions _options;
  private readonly TimeProvider _timeProvider;
  private long _lastSweepTicks;

  /// <summary>
  /// Raised after a sweep evicts entries for one or more streams. The list contains every
  /// stream id that had at least one (stream, perspective) entry removed during this sweep,
  /// deduplicated. Subscribers should be cheap and non-throwing; the cache logs and continues
  /// on subscriber exceptions so a faulty hook can't break the eviction pass.
  /// </summary>
  public event Action<IReadOnlyList<Guid>>? OnStreamsEvicted;

  /// <summary>
  /// Default constructor — wire defaults for <see cref="PerspectiveStreamAffinityOptions"/>.
  /// Preserves the historical no-arg construction used by <see cref="PerspectiveWorker"/>.
  /// </summary>
  public PerspectiveCursorCache() : this(new PerspectiveStreamAffinityOptions(), TimeProvider.System) { }

  /// <summary>
  /// Constructor accepting a shared <see cref="PerspectiveStreamAffinityOptions"/> instance.
  /// The intent is one options instance per PerspectiveWorker, shared between the cursor
  /// cache and the affinity-gate dict so both honor the same idle/sweep tuning.
  /// </summary>
  public PerspectiveCursorCache(PerspectiveStreamAffinityOptions options) : this(options, TimeProvider.System) { }

  /// <summary>
  /// Test-friendly constructor accepting a <see cref="TimeProvider"/>. Production callers
  /// use the parameterless or options-only overloads above (both wire
  /// <see cref="TimeProvider.System"/>); tests inject a fake time provider so eviction
  /// behavior can be exercised deterministically without wall-clock <c>Task.Delay</c>.
  /// </summary>
  public PerspectiveCursorCache(PerspectiveStreamAffinityOptions options, TimeProvider timeProvider) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(timeProvider);
    _options = options;
    _timeProvider = timeProvider;
    _lastSweepTicks = _timeProvider.GetUtcNow().Ticks;
  }

  /// <summary>Number of cached cursor entries.</summary>
  public int Count => _cache.Count;

  /// <summary>
  /// Gets the cached cursor position for a (stream, perspective) pair.
  /// </summary>
  /// <typeparam name="TPerspective">The perspective type (compile-time safe).</typeparam>
  /// <param name="streamId">Stream to look up.</param>
  /// <param name="lastEventId">The cached last processed event ID, or null if not cached.</param>
  /// <returns>True if the cursor was cached; false if a DB lookup is needed.</returns>
  public bool TryGet<TPerspective>(Guid streamId, out Guid? lastEventId) {
    _touch(streamId);
    return _cache.TryGetValue((streamId, TypeNameFormatter.Format(typeof(TPerspective))), out lastEventId);
  }

  /// <summary>
  /// Gets the cached cursor position by perspective name string.
  /// </summary>
  public bool TryGet(Guid streamId, string perspectiveName, out Guid? lastEventId) {
    _touch(streamId);
    return _cache.TryGetValue((streamId, perspectiveName), out lastEventId);
  }

  /// <summary>
  /// Sets the cached cursor position after a successful perspective run.
  /// </summary>
  /// <typeparam name="TPerspective">The perspective type (compile-time safe).</typeparam>
  public void Set<TPerspective>(Guid streamId, Guid? lastEventId) {
    _touch(streamId);
    _cache[(streamId, TypeNameFormatter.Format(typeof(TPerspective)))] = lastEventId;
  }

  /// <summary>
  /// Sets the cached cursor position by perspective name string.
  /// </summary>
  public void Set(Guid streamId, string perspectiveName, Guid? lastEventId) {
    _touch(streamId);
    _cache[(streamId, perspectiveName)] = lastEventId;
  }

  /// <summary>
  /// Invalidates a single (stream, perspective) cache entry.
  /// Called when a perspective rewind is triggered.
  /// </summary>
  /// <typeparam name="TPerspective">The perspective type to invalidate.</typeparam>
  public void Invalidate<TPerspective>(Guid streamId) {
    _cache.TryRemove((streamId, TypeNameFormatter.Format(typeof(TPerspective))), out _);
  }

  /// <summary>
  /// Invalidates a single (stream, perspective) cache entry by name.
  /// </summary>
  public void Invalidate(Guid streamId, string perspectiveName) {
    _cache.TryRemove((streamId, perspectiveName), out _);
    _commitSeqCache.TryRemove((streamId, perspectiveName), out _);
    // The rewind that invalidates the pair is the one the stored flag asked for.
    _rewindRequests.TryRemove((streamId, perspectiveName), out _);
    _generations.TryRemove((streamId, perspectiveName), out _);
    _heldByRebuild.TryRemove((streamId, perspectiveName), out _);
  }

  /// <summary>
  /// #2366: records the commit-sequence frontier a completed replay of (stream, perspective) read through. Never lowered:
  /// an event stamped at or below it stays applied.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <param name="commitSequence">The replay's frontier.</param>
  /// <docs>fundamentals/perspectives/rewind#one-order-for-a-stream</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheReplayedThroughTests.cs</tests>
  public void RecordReplayedThrough(Guid streamId, string perspectiveName, long commitSequence) {
    _touch(streamId);
    _replayedThrough.AddOrUpdate((streamId, perspectiveName), commitSequence, (_, held) => Math.Max(held, commitSequence));
  }

  /// <summary>
  /// #2366: whether a completed replay of (stream, perspective) read the event stamped at <paramref name="commitSequence"/>.
  /// False for an unstamped event: no frontier can say it was read.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <param name="commitSequence">The event's commit sequence, or null when it is not stamped yet.</param>
  /// <returns>True when a completed replay read through the event.</returns>
  /// <docs>fundamentals/perspectives/rewind#one-order-for-a-stream</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheReplayedThroughTests.cs</tests>
  public bool WasReplayedThrough(Guid streamId, string perspectiveName, long? commitSequence) =>
    commitSequence is long seq
      && _replayedThrough.TryGetValue((streamId, perspectiveName), out var through)
      && seq <= through;

  /// <summary>
  /// #3350: records that a completed replay which started from a cursor at <paramref name="cursorBefore"/> read through
  /// <paramref name="through"/>. A replay that reached nothing past its cursor records nothing.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <param name="cursorBefore">The cursor's commit sequence before the replay; null when it had none.</param>
  /// <param name="through">The replay's frontier.</param>
  /// <param name="perspectiveType">The perspective's type, for the stage that is still owed.</param>
  /// <docs>fundamentals/perspectives/rewind#a-rewind-covers-what-it-replayed</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheReplayedThroughTests.cs</tests>
  internal void RecordReplayedPastCursor(Guid streamId, string perspectiveName, long? cursorBefore, long through, Type? perspectiveType) {
    var range = new ReplayedRange(cursorBefore ?? long.MinValue, through, perspectiveType);
    if (range.After >= range.Through) {
      return;
    }
    _touch(streamId);
    _replayedPastCursor.AddOrUpdate(
      (streamId, perspectiveName),
      static (_, added) => [added],
      static (_, held, added) => [.. held.TakeLast(MAX_REPLAYED_RANGES_PER_PAIR - 1), added],
      range);
  }

  /// <summary>
  /// #3350: whether a replay applied the event while no drain has handled it: it lies in what a replay read past its cursor,
  /// and no rewind was run for it. Its stage has not fired; <see cref="MarkReplayed"/> it once it has.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <param name="eventId">The event.</param>
  /// <param name="commitSequence">The event's commit sequence, or null when it is not stamped yet.</param>
  /// <param name="perspectiveType">The perspective's type, as the replay reported it.</param>
  /// <returns>True when the event's stage is still owed.</returns>
  /// <docs>fundamentals/perspectives/rewind#a-rewind-covers-what-it-replayed</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheReplayedThroughTests.cs</tests>
  internal bool WasStoredDuringAReplay(
      Guid streamId, string perspectiveName, Guid eventId, long? commitSequence, out Type? perspectiveType) {
    perspectiveType = null;
    if (commitSequence is not long seq
        || !_replayedPastCursor.TryGetValue((streamId, perspectiveName), out var ranges)
        || WasReplayed(streamId, perspectiveName, eventId)) {
      return false;
    }
    foreach (var range in ranges) {
      if (seq > range.After && seq <= range.Through) {
        perspectiveType = range.PerspectiveType;
        return true;
      }
    }
    return false;
  }

  /// <summary>
  /// #2366: records the rewind the stored cursor asks for: its RewindRequired trigger, or none.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <param name="triggerEventId">The flag's trigger; null when the cursor is not flagged.</param>
  /// <docs>fundamentals/perspectives/rewind#one-order-for-a-stream</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheReplayedThroughTests.cs</tests>
  public void SetRewindRequest(Guid streamId, string perspectiveName, Guid? triggerEventId) {
    _touch(streamId);
    if (triggerEventId is Guid trigger) {
      _rewindRequests[(streamId, perspectiveName)] = trigger;
    } else {
      _rewindRequests.TryRemove((streamId, perspectiveName), out _);
    }
  }

  /// <summary>
  /// #2366: the trigger of the rewind the stored cursor asked for when it was last read, if it asked for one.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <param name="triggerEventId">The flag's trigger.</param>
  /// <returns>True when the cursor is flagged for a rewind.</returns>
  /// <docs>fundamentals/perspectives/rewind#one-order-for-a-stream</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheReplayedThroughTests.cs</tests>
  public bool TryGetRewindRequest(Guid streamId, string perspectiveName, out Guid triggerEventId) =>
    _rewindRequests.TryGetValue((streamId, perspectiveName), out triggerEventId);

  /// <summary>
  /// #2788: records the generation the stored cursor had when it was read (0 for a pair with no cursor).
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <param name="generation">The cursor's generation.</param>
  /// <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheGenerationTests.cs</tests>
  public void SetGeneration(Guid streamId, string perspectiveName, long generation) {
    _touch(streamId);
    _generations[(streamId, perspectiveName)] = generation;
  }

  /// <summary>
  /// #2788: the generation recorded when the pair's cursor was last read; 0 when none was recorded (no cursor, or a
  /// driver that does not read one).
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <returns>The generation.</returns>
  /// <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheGenerationTests.cs</tests>
  public long GenerationOf(Guid streamId, string perspectiveName) =>
    _generations.TryGetValue((streamId, perspectiveName), out var generation) ? generation : 0;

  /// <summary>
  /// #2788: records whether a rebuild of a strict perspective held the pair's cursor when it was read; the drain leaves
  /// a held pair, and reads its cursor again on the next lap.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <param name="held">Whether the read cursor was held.</param>
  /// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheRebuildHoldTests.cs</tests>
  public void SetHeldByRebuild(Guid streamId, string perspectiveName, bool held) {
    if (held) {
      _touch(streamId);
      _heldByRebuild[(streamId, perspectiveName)] = 0;
    } else {
      _heldByRebuild.TryRemove((streamId, perspectiveName), out _);
    }
  }

  /// <summary>#2788: whether the pair's cursor was held by a rebuild when it was last read.</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <returns>True while the last read said held.</returns>
  /// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheRebuildHoldTests.cs</tests>
  public bool IsHeldByRebuild(Guid streamId, string perspectiveName) => _heldByRebuild.ContainsKey((streamId, perspectiveName));

  /// <summary>
  /// #1361 — records that a completed rewind applied <paramref name="eventIds"/> for (stream, perspective).
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <param name="eventIds">The events the rewind was run for.</param>
  /// <docs>fundamentals/perspectives/rewind#a-rewind-covers-what-it-replayed</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheReplayedThroughTests.cs</tests>
  public void MarkReplayed(Guid streamId, string perspectiveName, IEnumerable<Guid> eventIds) {
    ArgumentNullException.ThrowIfNull(eventIds);
    _touch(streamId);
    var set = _replayed.GetOrAdd((streamId, perspectiveName), _ => []);
    lock (set) {
      foreach (var eventId in eventIds) {
        if (set.Count >= MAX_REPLAYED_EVENTS_PER_PAIR) {
          set.Clear();
        }
        _ = set.Add(eventId);
      }
    }
  }

  /// <summary>
  /// #1361 — whether a completed rewind already applied <paramref name="eventId"/> for (stream, perspective).
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <param name="eventId">The event.</param>
  /// <returns>True when a completed rewind was run for this event.</returns>
  /// <docs>fundamentals/perspectives/rewind#a-rewind-covers-what-it-replayed</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCursorCacheReplayedThroughTests.cs</tests>
  public bool WasReplayed(Guid streamId, string perspectiveName, Guid eventId) {
    if (!_replayed.TryGetValue((streamId, perspectiveName), out var set)) {
      return false;
    }
    lock (set) {
      return set.Contains(eventId);
    }
  }

  /// <summary>
  /// Slice 26 — gets the cached commit_sequence cursor for a (stream, perspective) pair.
  /// </summary>
  /// <param name="streamId">Stream to look up.</param>
  /// <param name="perspectiveName">Perspective name (already normalized via TypeNameFormatter).</param>
  /// <param name="lastCommitSequence">The cached last applied commit_sequence, or null if not cached.</param>
  /// <returns>True if a commit_sequence cursor was cached; false if not.</returns>
  public bool TryGetCommitSequence(Guid streamId, string perspectiveName, out long? lastCommitSequence) {
    _touch(streamId);
    return _commitSeqCache.TryGetValue((streamId, perspectiveName), out lastCommitSequence);
  }

  /// <summary>
  /// Slice 26 — sets the cached commit_sequence cursor. Called alongside <see cref="Set(Guid,string,Guid?)"/>
  /// after a successful apply when the event has a known commit_sequence stamp.
  /// </summary>
  public void SetCommitSequence(Guid streamId, string perspectiveName, long? lastCommitSequence) {
    _touch(streamId);
    _commitSeqCache[(streamId, perspectiveName)] = lastCommitSequence;
  }

  /// <summary>
  /// Invalidates ALL cached cursors for a stream (all perspectives).
  /// Called when a stream is rebuilt or all its perspectives need reprocessing.
  /// </summary>
  public void InvalidateStream(Guid streamId) {
    var keysToRemove = _cache.Keys.Where(k => k.StreamId == streamId).ToList();
    foreach (var key in keysToRemove) {
      _cache.TryRemove(key, out _);
      _commitSeqCache.TryRemove(key, out _);
    }
    _removeReplayed(streamId);
    _streamLastActivityTicks.TryRemove(streamId, out _);
  }

  private void _removeReplayed(Guid streamId) {
    foreach (var key in _replayed.Keys.Where(k => k.StreamId == streamId).ToList()) {
      _replayed.TryRemove(key, out _);
    }
    foreach (var key in _replayedThrough.Keys.Where(k => k.StreamId == streamId).ToList()) {
      _replayedThrough.TryRemove(key, out _);
    }
    foreach (var key in _replayedPastCursor.Keys.Where(k => k.StreamId == streamId).ToList()) {
      _replayedPastCursor.TryRemove(key, out _);
    }
    foreach (var key in _rewindRequests.Keys.Where(k => k.StreamId == streamId).ToList()) {
      _rewindRequests.TryRemove(key, out _);
    }
    foreach (var key in _generations.Keys.Where(k => k.StreamId == streamId).ToList()) {
      _generations.TryRemove(key, out _);
    }
    foreach (var key in _heldByRebuild.Keys.Where(k => k.StreamId == streamId).ToList()) {
      _heldByRebuild.TryRemove(key, out _);
    }
  }

  /// <summary>
  /// Checks if ANY cursor for this stream is cached.
  /// Used by drain mode to skip batch cursor fetch for streams already in cache.
  /// </summary>
  public bool HasStream(Guid streamId) {
    return _cache.Keys.Any(k => k.StreamId == streamId);
  }

  /// <summary>
  /// Clears all cached cursors. Called on full rebuild or worker restart.
  /// </summary>
  public void Clear() {
    _cache.Clear();
    _commitSeqCache.Clear();
    _replayed.Clear();
    _replayedThrough.Clear();
    _replayedPastCursor.Clear();
    _rewindRequests.Clear();
    _generations.Clear();
    _heldByRebuild.Clear();
    _streamLastActivityTicks.Clear();
  }

  /// <summary>
  /// Test helper — runs the sweep immediately regardless of throttle state, returns the
  /// stream ids that were evicted. Production code relies on the activity-triggered path.
  /// </summary>
  public IReadOnlyList<Guid> RunSweepNowForTests() => _sweepCore();

  /// <summary>
  /// Stamps the stream's last-activity tick and triggers a sweep if at least
  /// <see cref="PerspectiveStreamAffinityOptions.SweepInterval"/> has elapsed since the
  /// previous one.
  /// </summary>
  private void _touch(Guid streamId) {
    var nowTicks = _timeProvider.GetUtcNow().Ticks;
    _streamLastActivityTicks[streamId] = nowTicks;
    _sweepIfDue(nowTicks);
  }

  private void _sweepIfDue(long nowTicks) {
    var prevSweepTicks = Interlocked.Read(ref _lastSweepTicks);
    if (nowTicks - prevSweepTicks < _options.SweepInterval.Ticks) {
      return;
    }
    SweepIfRaceWon(nowTicks, prevSweepTicks);
  }

  /// <summary>
  /// Performs the sweep only for the caller that wins the interval. Internal rather than private
  /// so the losing side can be driven with a stale expected value instead of a real race.
  /// </summary>
  internal void SweepIfRaceWon(long nowTicks, long prevSweepTicks) {
    // Single CAS so only one releaser performs the sweep per interval.
    if (Interlocked.CompareExchange(ref _lastSweepTicks, nowTicks, prevSweepTicks) != prevSweepTicks) {
      return;
    }
    var evicted = _sweepCore();
    if (evicted.Count > 0) {
      _raiseEvicted(evicted);
    }
  }

  /// <summary>
  /// Walks per-stream last-activity and removes (stream, perspective) entries for any
  /// stream idle for longer than <see cref="PerspectiveStreamAffinityOptions.IdleEvictionWindow"/>.
  /// Returns the deduplicated set of evicted stream ids.
  /// </summary>
  private List<Guid> _sweepCore() {
    var nowTicks = _timeProvider.GetUtcNow().Ticks;
    var idleCutoffTicks = nowTicks - _options.IdleEvictionWindow.Ticks;
    var evictedStreams = new List<Guid>();
    foreach (var (streamId, lastActivity) in _streamLastActivityTicks) {
      if (lastActivity > idleCutoffTicks) {
        continue;
      }
      // Defensive re-read: a racing _touch between the foreach pickup and here means we
      // should NOT evict this stream — the subsequent acquire/access already moved the
      // activity tick forward, so the stream is fresh again.
      if (_streamLastActivityTicks.TryGetValue(streamId, out var liveActivity) && liveActivity > idleCutoffTicks) {
        continue;
      }
      _streamLastActivityTicks.TryRemove(streamId, out _);
      var keysToRemove = _cache.Keys.Where(k => k.StreamId == streamId).ToList();
      foreach (var key in keysToRemove) {
        _cache.TryRemove(key, out _);
        _commitSeqCache.TryRemove(key, out _);
      }
      _removeReplayed(streamId);
      evictedStreams.Add(streamId);
    }
    return evictedStreams;
  }

  private void _raiseEvicted(IReadOnlyList<Guid> evicted) {
    var handler = OnStreamsEvicted;
    if (handler is null) {
      return;
    }
    // Snapshot subscriber list to keep the invocation lock-free; each subscriber is invoked
    // independently with try/catch so a faulty hook can't break the eviction pass for others.
    foreach (var subscriber in handler.GetInvocationList().Cast<Action<IReadOnlyList<Guid>>>()) {
      try {
        subscriber(evicted);
      } catch {
        // Subscriber threw — swallow so other subscribers + the cache itself stay healthy.
        // The cache has no ILogger today; surface logging in a follow-up if subscribers
        // turn out to need diagnostics on hook failures.
      }
    }
  }
}
